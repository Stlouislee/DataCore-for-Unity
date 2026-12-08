using System;
using System.Numerics;
using System.Security.Cryptography;

namespace AroAro.DataCore.Security
{
    /// <summary>
    /// Ed25519 signatures (RFC 8032 §5.1), in managed code with no native dependency, so the same
    /// check runs on every platform (IL2CPP, WebGL). Used to verify signed content manifests
    /// (<see cref="AroAro.DataCore.Workspaces.ContentUpdater"/>, DX decision D7).
    /// <para>
    /// <see cref="Verify"/> handles only public data. <see cref="Sign"/> is for build machines and CI
    /// (signing manifests); it is not constant-time, so do not sign on devices an attacker can time.
    /// </para>
    /// </summary>
    public static class Ed25519
    {
        public const int PublicKeySize = 32, SeedSize = 32, SignatureSize = 64;

        private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
        private static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        private static readonly BigInteger D = Mod(-121665 * Inv(121666));
        private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
        private static readonly Point G = BasePoint();

        private readonly struct Point
        {
            public readonly BigInteger X, Y, Z, T;
            public Point(BigInteger x, BigInteger y, BigInteger z, BigInteger t) { X = x; Y = y; Z = z; T = t; }
        }

        /// <summary>True when <paramref name="signature"/> is a valid Ed25519 signature of <paramref name="message"/> by <paramref name="publicKey"/>.</summary>
        public static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
        {
            if (publicKey == null || publicKey.Length != PublicKeySize || signature == null || signature.Length != SignatureSize) return false;
            message ??= Array.Empty<byte>();
            if (!Decompress(publicKey, out var a) || IsSmallOrder(a)) return false;   // weak keys verify forgeries
            var rs = Slice(signature, 0, 32);
            if (!Decompress(rs, out var r) || IsSmallOrder(r)) return false;          // as libsodium: no small-order R
            var s = FromLittleEndian(Slice(signature, 32, 32));
            if (s >= L) return false;                                   // malleability: S must be reduced
            var h = HashModL(rs, publicKey, message);
            return Equal(Multiply(s, G), Add(r, Multiply(h, a)));
        }

        /// <summary>
        /// True for a usable public key: 32 bytes, a canonical encoding of a curve point, and not of small order.
        /// The identity and the other small-order points (an all-zero placeholder, for instance) are refused:
        /// with them anyone can produce signatures that verify.
        /// </summary>
        public static bool IsValidPublicKey(byte[] publicKey)
            => publicKey != null && publicKey.Length == PublicKeySize && Decompress(publicKey, out var a) && !IsSmallOrder(a);

        /// <summary>The public key of a 32-byte private seed.</summary>
        public static byte[] PublicKeyFromSeed(byte[] seed)
        {
            Expand(seed, out var a, out _);
            return Compress(Multiply(a, G));
        }

        /// <summary>Signs a message with a 32-byte private seed (deterministic, RFC 8032). For build machines and CI.</summary>
        public static byte[] Sign(byte[] seed, byte[] message)
        {
            message ??= Array.Empty<byte>();
            Expand(seed, out var a, out var prefix);
            var publicKey = Compress(Multiply(a, G));
            var r = HashModL(prefix, message);
            var rs = Compress(Multiply(r, G));
            var h = HashModL(rs, publicKey, message);
            var s = Mod(r + h * a, L);
            var sig = new byte[SignatureSize];
            Buffer.BlockCopy(rs, 0, sig, 0, 32);
            Buffer.BlockCopy(ToLittleEndian(s), 0, sig, 32, 32);
            return sig;
        }

        // ── Field and group arithmetic (RFC 8032 §6) ─────────────────────

        private static BigInteger Mod(BigInteger x) => Mod(x, P);
        private static BigInteger Mod(BigInteger x, BigInteger m) { var r = BigInteger.Remainder(x, m); return r.Sign < 0 ? r + m : r; }
        private static BigInteger Inv(BigInteger x) => BigInteger.ModPow(Mod(x), P - 2, P);

        private static Point Add(Point p, Point q)
        {
            var a = Mod((p.Y - p.X) * (q.Y - q.X));
            var b = Mod((p.Y + p.X) * (q.Y + q.X));
            var c = Mod(2 * p.T * q.T * D);
            var d = Mod(2 * p.Z * q.Z);
            BigInteger e = b - a, f = d - c, g = d + c, h = b + a;
            return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
        }

        private static Point Multiply(BigInteger s, Point p)
        {
            var q = new Point(0, 1, 1, 0);
            while (s > 0)
            {
                if (!s.IsEven) q = Add(q, p);
                p = Add(p, p);
                s >>= 1;
            }
            return q;
        }

        /// <summary>[8]P is the identity: P is one of the eight small-order points.</summary>
        private static bool IsSmallOrder(Point p)
        {
            var q = Add(p, p);          // [2]P
            q = Add(q, q);              // [4]P
            q = Add(q, q);              // [8]P
            return Mod(q.X).IsZero && Mod(q.Y - q.Z).IsZero;
        }

        private static bool Equal(Point p, Point q)
            => Mod(p.X * q.Z - q.X * p.Z).IsZero && Mod(p.Y * q.Z - q.Y * p.Z).IsZero;

        private static bool RecoverX(BigInteger y, bool sign, out BigInteger x)
        {
            x = 0;
            if (y >= P) return false;                                   // non-canonical encoding
            var x2 = Mod((y * y - 1) * Inv(D * y * y + 1));
            if (x2.IsZero) return !sign;
            x = BigInteger.ModPow(x2, (P + 3) / 8, P);
            if (!Mod(x * x - x2).IsZero) x = Mod(x * SqrtM1);
            if (!Mod(x * x - x2).IsZero) return false;
            if (!x.IsEven != sign) x = P - x;
            return true;
        }

        private static Point BasePoint()
        {
            var y = Mod(4 * Inv(5));
            RecoverX(y, false, out var x);
            return new Point(x, y, 1, Mod(x * y));
        }

        private static byte[] Compress(Point p)
        {
            var zi = Inv(p.Z);
            var x = Mod(p.X * zi); var y = Mod(p.Y * zi);
            var b = ToLittleEndian(y);
            if (!x.IsEven) b[31] |= 0x80;
            return b;
        }

        private static bool Decompress(byte[] s, out Point p)
        {
            p = default;
            var b = (byte[])s.Clone();
            bool sign = (b[31] & 0x80) != 0;
            b[31] &= 0x7F;
            var y = FromLittleEndian(b);
            if (!RecoverX(y, sign, out var x)) return false;
            p = new Point(x, y, 1, Mod(x * y));
            return true;
        }

        private static void Expand(byte[] seed, out BigInteger a, out byte[] prefix)
        {
            if (seed == null || seed.Length != SeedSize) throw new ArgumentException("An Ed25519 private seed is 32 bytes.", nameof(seed));
            byte[] h;
            using (var sha = SHA512.Create()) h = sha.ComputeHash(seed);
            var lo = Slice(h, 0, 32);
            lo[0] &= 248; lo[31] &= 127; lo[31] |= 64;                   // clamp (RFC 8032 §5.1.5)
            a = FromLittleEndian(lo);
            prefix = Slice(h, 32, 32);
        }

        private static BigInteger HashModL(params byte[][] parts)
        {
            using (var sha = SHA512.Create())
            {
                foreach (var part in parts) sha.TransformBlock(part, 0, part.Length, null, 0);
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return Mod(FromLittleEndian(sha.Hash), L);
            }
        }

        private static byte[] Slice(byte[] b, int offset, int count) { var r = new byte[count]; Buffer.BlockCopy(b, offset, r, 0, count); return r; }

        private static BigInteger FromLittleEndian(byte[] b)
        {
            var u = new byte[b.Length + 1];                              // trailing zero: unsigned
            Buffer.BlockCopy(b, 0, u, 0, b.Length);
            return new BigInteger(u);
        }

        private static byte[] ToLittleEndian(BigInteger v)
        {
            var raw = v.ToByteArray();
            var r = new byte[32];
            Buffer.BlockCopy(raw, 0, r, 0, Math.Min(32, raw.Length));
            return r;
        }
    }
}

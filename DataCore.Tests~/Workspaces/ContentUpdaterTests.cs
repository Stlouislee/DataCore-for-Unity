using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Workspaces;
using DataCore.Tests.Connectivity;
using Xunit;

namespace DataCore.Tests.Workspaces;

/// <summary>CHECKLIST P10 G: 10G-03 (ContentUpdater.CheckAsync/ApplyAsync), with signed manifests (DX D7).</summary>
public class ContentUpdaterTests
{
    private static readonly byte[] Seed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();      // test key only
    private static readonly byte[] PublicKey = Ed25519.PublicKeyFromSeed(Seed);
    private const string Url = "https://cdn.example.test/content/manifest.json";

    /// <summary>A CDN serving files by URL; files can be corrupted, and the connection can drop after N requests.</summary>
    private sealed class Cdn
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public int? FailAfter;
        public int Requests;
        public readonly FakeNetwork Net = new();
        public Cdn()
        {
            Net.Handler = req =>
            {
                Requests++;
                if (FailAfter.HasValue && Requests > FailAfter.Value) throw new System.IO.IOException("connection dropped");
                return Files.TryGetValue(req.Url, out var b) ? new NetworkResponse { StatusCode = 200, Body = b } : new NetworkResponse { StatusCode = 404 };
            };
        }

        /// <summary>Publishes content files and a manifest (signed with <paramref name="seed"/>, or unsigned).</summary>
        public void Publish(string version, IReadOnlyDictionary<string, string> files, byte[] seed = null)
        {
            var entries = new List<string>();
            foreach (var kv in files)
            {
                var bytes = Encoding.UTF8.GetBytes(kv.Value);
                Files["https://cdn.example.test/content/" + kv.Key] = bytes;
                entries.Add($"{{\"path\":\"{kv.Key}\",\"sha256\":\"{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}\",\"bytes\":{bytes.Length},\"kind\":\"data\"}}");
            }
            var manifest = Encoding.UTF8.GetBytes($"{{\"format_version\":1,\"content_version\":\"{version}\",\"files\":[{string.Join(",", entries)}]}}");
            Files[Url] = seed == null ? manifest : ContentUpdater.SignManifest(manifest, seed);
        }
    }

    private static DataContext Context(InMemoryFileSystem fs, Cdn cdn)
        => DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: fs, network: cdn.Net) });

    private static ContentUpdateOptions Trusting() => new() { TrustedKeys = new[] { PublicKey } };

    private static readonly Dictionary<string, string> V1 = new() { ["cities.csv"] = "id,name\n1,Oslo\n", ["defs/views.json"] = "{\"views\":[]}" };
    private static readonly Dictionary<string, string> V2 = new() { ["cities.csv"] = "id,name\n1,Oslo\n2,Lima\n", ["defs/views.json"] = "{\"views\":[1]}" };

    [Fact]
    public async Task Signed_Update_Is_Checked_Applied_And_Its_Version_Recorded()
    {
        var fs = new InMemoryFileSystem();
        var cdn = new Cdn();
        cdn.Publish("2026.12", V1, Seed);
        using var ctx = Context(fs, cdn);
        Assert.Null(ContentUpdater.Installed(ctx));

        var update = await ContentUpdater.CheckAsync(ctx, Url, Trusting());
        Assert.True(update.IsAvailable);
        Assert.True(update.IsSigned);
        Assert.Equal(0, update.SignedBy);
        Assert.Equal("2026.12", update.ContentVersion);
        Assert.Null(update.InstalledVersion);
        Assert.Equal(2, update.Manifest.Files.Count);

        InstalledContent seen = null;
        var o = Trusting();
        o.Install = (c, ct) => { seen = c; return Task.CompletedTask; };
        var result = await ContentUpdater.ApplyAsync(ctx, update, o);
        Assert.Equal(2, result.Downloaded);
        Assert.True(result.Changed);
        Assert.Equal("2026.12", seen.Version);
        Assert.True(fs.Exists(seen.Directory + "/defs/views.json"));

        var installed = ContentUpdater.Installed(ctx);
        Assert.Equal("2026.12", installed.Version);
        Assert.Equal(new[] { "cities.csv", "defs/views.json" }, installed.Files);
        Assert.False((await ContentUpdater.CheckAsync(ctx, Url, Trusting())).IsAvailable);   // up to date

        // Next version replaces it; the old version's files are removed.
        cdn.Publish("2027.1", V2, Seed);
        var next = await ContentUpdater.CheckAsync(ctx, Url, Trusting());
        Assert.True(next.IsAvailable);
        Assert.Equal("2026.12", next.InstalledVersion);
        await ContentUpdater.ApplyAsync(ctx, next, Trusting());
        Assert.Equal("2027.1", ContentUpdater.Installed(ctx).Version);
        Assert.False(fs.Exists(installed.Directory + "/cities.csv"));
        using var r = new System.IO.StreamReader(fs.OpenRead(ContentUpdater.Installed(ctx).Directory + "/cities.csv"));
        Assert.Contains("Lima", r.ReadToEnd());
    }

    [Fact]
    public async Task Hash_Mismatch_Is_Refused_And_Nothing_Is_Recorded()
    {
        var fs = new InMemoryFileSystem();
        var cdn = new Cdn();
        cdn.Publish("1.0", V1, Seed);
        cdn.Files["https://cdn.example.test/content/cities.csv"] = Encoding.UTF8.GetBytes("id,name\n1,Osl0\n");   // same size, different bytes
        using var ctx = Context(fs, cdn);
        var update = await ContentUpdater.CheckAsync(ctx, Url, Trusting());
        var ex = await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.ApplyAsync(ctx, update, Trusting()));
        Assert.Equal("hash_mismatch", ex.Reason);
        Assert.Null(ContentUpdater.Installed(ctx));
        Assert.DoesNotContain(fs.Files, f => f.EndsWith("cities.csv"));

        cdn.Files["https://cdn.example.test/content/cities.csv"] = Encoding.UTF8.GetBytes("truncated");
        Assert.Equal("size_mismatch", (await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.ApplyAsync(ctx, update, Trusting()))).Reason);
    }

    [Fact]
    public async Task Unsigned_Or_Wrongly_Signed_Manifests_Are_Refused_By_Default()
    {
        var fs = new InMemoryFileSystem();
        var cdn = new Cdn();
        using var ctx = Context(fs, cdn);

        cdn.Publish("1.0", V1);                                                   // unsigned
        Assert.Equal("unsigned", (await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(ctx, Url, Trusting()))).Reason);
        var allowed = Trusting(); allowed.AllowUnsigned = true;                    // explicit opt-in only
        var u = await ContentUpdater.CheckAsync(ctx, Url, allowed);
        Assert.False(u.IsSigned);

        cdn.Publish("1.0", V1, Enumerable.Repeat((byte)9, 32).ToArray());        // signed by an unknown key
        Assert.Equal("bad_signature", (await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(ctx, Url, allowed))).Reason);
        Assert.Equal("bad_signature", (await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(ctx, Url))).Reason);   // no trusted keys

        // A signed manifest whose payload was altered (e.g. a hash swapped) fails verification.
        cdn.Publish("1.0", V1, Seed);
        var doc = AroAro.DataCore.Serialization.JsonNode.Parse(Encoding.UTF8.GetString(cdn.Files[Url]));
        var payload = Encoding.UTF8.GetString(Convert.FromBase64String(doc.GetString("payload"))).Replace("\"1.0\"", "\"9.9\"");
        doc.Set("payload", Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)));
        cdn.Files[Url] = Encoding.UTF8.GetBytes(doc.ToJson());
        Assert.Equal("bad_signature", (await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(ctx, Url, Trusting()))).Reason);
    }

    [Fact]
    public async Task Interrupted_Apply_Resumes_Without_Downloading_Verified_Files_Again()
    {
        var fs = new InMemoryFileSystem();
        var cdn = new Cdn();
        cdn.Publish("3", V1, Seed);
        using var ctx = Context(fs, cdn);
        var update = await ContentUpdater.CheckAsync(ctx, Url, Trusting());
        cdn.FailAfter = cdn.Requests + 1;                                         // first file arrives, then the connection drops
        await Assert.ThrowsAsync<System.IO.IOException>(() => ContentUpdater.ApplyAsync(ctx, update, Trusting()));
        Assert.Null(ContentUpdater.Installed(ctx));

        cdn.FailAfter = null;
        var result = await ContentUpdater.ApplyAsync(ctx, update, Trusting());
        Assert.Equal(1, result.Reused);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal("3", ContentUpdater.Installed(ctx).Version);
    }

    [Fact]
    public async Task Downgrades_And_Unsafe_Paths_Are_Refused()
    {
        var fs = new InMemoryFileSystem();
        var cdn = new Cdn();
        using var ctx = Context(fs, cdn);
        cdn.Publish("2.0", V1, Seed);
        await ContentUpdater.ApplyAsync(ctx, await ContentUpdater.CheckAsync(ctx, Url, Trusting()), Trusting());

        cdn.Publish("1.9", V1, Seed);                                             // a replayed older, validly signed manifest
        var old = await ContentUpdater.CheckAsync(ctx, Url, Trusting());
        Assert.True(old.IsDowngrade);
        Assert.False(old.IsAvailable);
        Assert.Equal("downgrade", (await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.ApplyAsync(ctx, old, Trusting()))).Reason);
        Assert.Equal("2.0", ContentUpdater.Installed(ctx).Version);

        cdn.Publish("2.1", new Dictionary<string, string> { ["../escape.txt"] = "x" }, Seed);
        Assert.Equal("unsafe_path", (await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(ctx, Url, Trusting()))).Reason);
    }

    // ── Review of #189 ─────────────────────────────────────────

    private static readonly string[] SmallOrder =
    {
        "0100000000000000000000000000000000000000000000000000000000000000", "ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
        "0000000000000000000000000000000000000000000000000000000000000000", "0000000000000000000000000000000000000000000000000000000000000080",
        "c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a", "c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac03fa",
        "26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc05", "26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc85",
    };

    [Fact]
    public async Task Weak_Trusted_Keys_Are_Refused_And_A_Forged_Manifest_Is_Not_Installed()
    {
        var fs = new InMemoryFileSystem();
        var cdn = new Cdn();
        using var ctx = Context(fs, cdn);
        var zeroKey = new byte[32];                                                  // an all-zero placeholder left in config
        var identity = new byte[32]; identity[0] = 1;

        // The reviewer's forgery: S = 0 and a small-order R; the payload is padded until [0]B == R + [h]A holds for the zero key.
        byte[] payload = null, sig = null;
        for (int pad = 0; pad < 500 && sig == null; pad++)
        {
            var p = Encoding.UTF8.GetBytes("{\"content_version\":\"9999\",\"files\":[]}" + new string(' ', pad));
            foreach (var r in SmallOrder)
                if (ForgeryHolds(zeroKey, p, Convert.FromHexString(r))) { payload = p; sig = Convert.FromHexString(r).Concat(new byte[32]).ToArray(); break; }
        }
        Assert.NotNull(sig);                                                         // the forgery exists mathematically ...
        Assert.False(Ed25519.Verify(zeroKey, payload, sig));                        // ... and Verify refuses it
        cdn.Files[Url] = Encoding.UTF8.GetBytes($"{{\"format\":\"datacore-signed-manifest\",\"version\":1,\"payload\":\"{Convert.ToBase64String(payload)}\",\"signature\":\"{Convert.ToBase64String(sig)}\"}}");

        foreach (var weak in new[] { zeroKey, identity, Convert.FromHexString(SmallOrder[4]), new byte[31] })
        {
            var o = new ContentUpdateOptions { TrustedKeys = new[] { PublicKey, weak } };
            var ex = await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(ctx, Url, o));
            Assert.Equal("bad_key", ex.Reason);
            Assert.Contains("TrustedKeys[1]", ex.Message);
        }
        Assert.Equal("bad_signature", (await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(ctx, Url, Trusting()))).Reason);
        Assert.Null(ContentUpdater.Installed(ctx));
    }

    /// <summary>The cofactorless equation [0]B == R + [h]A, computed independently of the library (for the zero key, A has order 4).</summary>
    private static bool ForgeryHolds(byte[] key, byte[] payload, byte[] r)
    {
        // For a small-order A and small-order R the equation reduces to R == -[h]A; checking the library's
        // decision on the unguarded equation is what the guard changes, so reproduce it with h mod 8.
        var h = new System.Numerics.BigInteger(SHA512.HashData(r.Concat(key).Concat(payload).ToArray()).Concat(new byte[] { 0 }).ToArray());
        var l = System.Numerics.BigInteger.Pow(2, 252) + System.Numerics.BigInteger.Parse("27742317777372353535851937790883648493");
        h %= l;
        // A = zero key = (sqrt(-1), 0) has order 4: [k]A for k mod 4 = 0..3 is O, A, (0,-1), -A.
        // -[h]A must equal R: R is identity when h ≡ 0 (mod 4), (0,-1) when h ≡ 2 (mod 4).
        var k = (int)(h % 4);
        var identity = new byte[32]; identity[0] = 1;
        var minusOne = Convert.FromHexString("ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f");
        return (k == 0 && r.SequenceEqual(identity)) || (k == 2 && r.SequenceEqual(minusOne));
    }

    [Fact]
    public async Task A_Tampered_Installed_Record_Cannot_Delete_Files_Outside_Root()
    {
        var fs = new InMemoryFileSystem();
        fs.Write("secrets/save.dat", Encoding.UTF8.GetBytes("player save"));
        fs.Write("datacore/other/keep.dat", Encoding.UTF8.GetBytes("keep"));
        var cdn = new Cdn();
        using var ctx = Context(fs, cdn);

        // Files escaping the version directory.
        fs.Write("datacore/content/installed.json", Encoding.UTF8.GetBytes(
            "{\"content_version\":\"1\",\"directory\":\"datacore/content/1\",\"applied_at\":\"2026-01-01T00:00:00Z\",\"files\":[\"../../../secrets/save.dat\"]}"));
        cdn.Publish("2", V1, Seed);
        await ContentUpdater.ApplyAsync(ctx, await ContentUpdater.CheckAsync(ctx, Url, Trusting()), Trusting());
        Assert.True(fs.Exists("secrets/save.dat"));
        Assert.Equal("2", ContentUpdater.Installed(ctx).Version);

        // A directory outside Root.
        fs.Write("datacore/content/installed.json", Encoding.UTF8.GetBytes(
            "{\"content_version\":\"2\",\"directory\":\"datacore/other\",\"applied_at\":\"2026-01-01T00:00:00Z\",\"files\":[\"keep.dat\"]}"));
        cdn.Publish("3", V2, Seed);
        await ContentUpdater.ApplyAsync(ctx, await ContentUpdater.CheckAsync(ctx, Url, Trusting()), Trusting());
        Assert.True(fs.Exists("datacore/other/keep.dat"));
        Assert.Equal("3", ContentUpdater.Installed(ctx).Version);
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("manifest.document.json")]
    [InlineData("MANIFEST.json")]
    public async Task Reserved_Names_Cannot_Be_Content_Files(string name)
    {
        var fs = new InMemoryFileSystem();
        var cdn = new Cdn();
        using var ctx = Context(fs, cdn);
        cdn.Publish("2", new Dictionary<string, string> { [name] = "real content" }, Seed);
        var ex = await Assert.ThrowsAsync<ContentUpdateException>(() => ContentUpdater.CheckAsync(ctx, Url, Trusting()));
        Assert.Equal("unsafe_path", ex.Reason);
    }
}

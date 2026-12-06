using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Models
{
    using Query = AroAro.DataCore.Plan.Query;

    public enum GeometryKind { Point, LineString, Polygon, MultiPoint, MultiLineString, MultiPolygon }

    /// <summary>Axis-aligned bounds (SPEC §5.1 Bounds).</summary>
    public readonly struct Bounds : IEquatable<Bounds>
    {
        public Bounds(double minX, double minY, double maxX, double maxY) { MinX = minX; MinY = minY; MaxX = maxX; MaxY = maxY; }
        public double MinX { get; }
        public double MinY { get; }
        public double MaxX { get; }
        public double MaxY { get; }
        public bool Intersects(Bounds o) => MinX <= o.MaxX && o.MinX <= MaxX && MinY <= o.MaxY && o.MinY <= MaxY;
        public bool Contains(Bounds o) => MinX <= o.MinX && MinY <= o.MinY && MaxX >= o.MaxX && MaxY >= o.MaxY;
        public Bounds Union(Bounds o) => new Bounds(Math.Min(MinX, o.MinX), Math.Min(MinY, o.MinY), Math.Max(MaxX, o.MaxX), Math.Max(MaxY, o.MaxY));
        public Geometry ToPolygon(string crs = null) => Geometry.Polygon(new[] { new[] { new Coordinate(MinX, MinY), new Coordinate(MaxX, MinY), new Coordinate(MaxX, MaxY), new Coordinate(MinX, MaxY), new Coordinate(MinX, MinY) } }, crs);
        public bool Equals(Bounds o) => MinX == o.MinX && MinY == o.MinY && MaxX == o.MaxX && MaxY == o.MaxY;
        public override bool Equals(object obj) => obj is Bounds b && Equals(b);
        public override int GetHashCode() => HashCode.Combine(MinX, MinY, MaxX, MaxY);
        public override string ToString() => FormattableString.Invariant($"[{MinX}, {MinY}, {MaxX}, {MaxY}]");
    }

    /// <summary>
    /// A geometry value (SPEC §5.1 Spatial, §5.2 Geometry): coordinates in a CRS. Immutable;
    /// equality is structural. Parts: a point is one ring of one coordinate; a line one ring;
    /// a polygon is shell + holes; multi-geometries hold several of those.
    /// </summary>
    public sealed class Geometry : IEquatable<Geometry>
    {
        private Geometry(GeometryKind kind, IReadOnlyList<IReadOnlyList<IReadOnlyList<Coordinate>>> parts, string crs)
        {
            Kind = kind; Parts = parts; Crs = crs;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var c in Coordinates) { minX = Math.Min(minX, c.X); minY = Math.Min(minY, c.Y); maxX = Math.Max(maxX, c.X); maxY = Math.Max(maxY, c.Y); }
            Bounds = new Bounds(minX, minY, maxX, maxY);
        }

        public GeometryKind Kind { get; }

        /// <summary>Polygons (or lines/points) → rings → coordinates.</summary>
        public IReadOnlyList<IReadOnlyList<IReadOnlyList<Coordinate>>> Parts { get; }

        /// <summary>Coordinate reference system, e.g. <c>EPSG:4326</c> (lon/lat). Null: unspecified planar.</summary>
        public string Crs { get; }
        public Bounds Bounds { get; }
        public IEnumerable<Coordinate> Coordinates => Parts.SelectMany(p => p.SelectMany(r => r));

        public static Geometry Point(double x, double y, string crs = null) => new Geometry(GeometryKind.Point, new[] { new[] { new[] { new Coordinate(x, y) } } }, crs);
        public static Geometry Point(Coordinate c, string crs = null) => new Geometry(GeometryKind.Point, new[] { new[] { new[] { c } } }, crs);
        public static Geometry LineString(IEnumerable<Coordinate> points, string crs = null)
        {
            var p = points.ToArray();
            if (p.Length < 2) throw new ArgumentException("A line needs at least two points.");
            return new Geometry(GeometryKind.LineString, new[] { new[] { p } }, crs);
        }

        /// <summary>Shell first, then holes; rings are closed automatically.</summary>
        public static Geometry Polygon(IEnumerable<IEnumerable<Coordinate>> rings, string crs = null)
            => new Geometry(GeometryKind.Polygon, new[] { rings.Select(Close).ToArray() }, crs);

        public static Geometry Multi(GeometryKind kind, IEnumerable<Geometry> members, string crs = null)
        {
            var list = members.ToList();
            var expected = kind == GeometryKind.MultiPoint ? GeometryKind.Point : kind == GeometryKind.MultiLineString ? GeometryKind.LineString : GeometryKind.Polygon;
            if (list.Any(m => m.Kind != expected)) throw new ArgumentException($"{kind} holds {expected}s.");
            return new Geometry(kind, list.SelectMany(m => m.Parts).ToArray(), crs ?? list.FirstOrDefault()?.Crs);
        }

        private static IReadOnlyList<Coordinate> Close(IEnumerable<Coordinate> ring)
        {
            var r = ring.ToList();
            if (r.Count < 3) throw new ArgumentException("A polygon ring needs at least three points.");
            if (!r[0].Equals(r[r.Count - 1])) r.Add(r[0]);
            return r;
        }

        public Geometry WithCrs(string crs) => new Geometry(Kind, Parts, crs);
        internal Geometry Map(Func<Coordinate, Coordinate> f, string crs)
            => new Geometry(Kind, Parts.Select(p => (IReadOnlyList<IReadOnlyList<Coordinate>>)p.Select(r => (IReadOnlyList<Coordinate>)r.Select(f).ToArray()).ToArray()).ToArray(), crs);

        public double X => Kind == GeometryKind.Point ? Parts[0][0][0].X : throw new InvalidOperationException("Not a point.");
        public double Y => Kind == GeometryKind.Point ? Parts[0][0][0].Y : throw new InvalidOperationException("Not a point.");

        // ── GeoJSON / WKT ──────────────────────────────────────────

        public JsonNode ToGeoJson()
        {
            JsonNode C(Coordinate c) { var a = JsonNode.Array().Add(JsonNode.From(c.X)).Add(JsonNode.From(c.Y)); if (c.Z.HasValue) a.Add(JsonNode.From(c.Z.Value)); return a; }
            JsonNode Ring(IReadOnlyList<Coordinate> r) => JsonNode.Array(r.Select(C));
            JsonNode coords;
            switch (Kind)
            {
                case GeometryKind.Point: coords = C(Parts[0][0][0]); break;
                case GeometryKind.LineString: coords = Ring(Parts[0][0]); break;
                case GeometryKind.Polygon: coords = JsonNode.Array(Parts[0].Select(Ring)); break;
                case GeometryKind.MultiPoint: coords = JsonNode.Array(Parts.Select(p => C(p[0][0]))); break;
                case GeometryKind.MultiLineString: coords = JsonNode.Array(Parts.Select(p => Ring(p[0]))); break;
                default: coords = JsonNode.Array(Parts.Select(p => JsonNode.Array(p.Select(Ring)))); break;
            }
            var o = JsonNode.Object().Set("type", Kind.ToString()).Set("coordinates", coords);
            if (Crs != null) o.Set("crs", Crs);
            return o;
        }

        public static Geometry FromGeoJson(JsonNode n, string defaultCrs = null)
        {
            var type = n.Required("type").AsString();
            var crs = n.GetString("crs") ?? defaultCrs;
            var c = n.Required("coordinates");
            Coordinate P(JsonNode a) => new Coordinate(a.Items[0].AsDouble(), a.Items[1].AsDouble(), a.Items.Count > 2 ? a.Items[2].AsDouble() : (double?)null);
            IEnumerable<Coordinate> R(JsonNode a) => a.Items.Select(P);
            switch (type)
            {
                case "Point": return Point(P(c), crs);
                case "LineString": return LineString(R(c), crs);
                case "Polygon": return Polygon(c.Items.Select(R), crs);
                case "MultiPoint": return Multi(GeometryKind.MultiPoint, c.Items.Select(p => Point(P(p))), crs);
                case "MultiLineString": return Multi(GeometryKind.MultiLineString, c.Items.Select(l => LineString(R(l))), crs);
                case "MultiPolygon": return Multi(GeometryKind.MultiPolygon, c.Items.Select(pg => Polygon(pg.Items.Select(R))), crs);
                default: throw new FormatException($"Unsupported geometry type '{type}'.");
            }
        }

        public string ToWkt()
        {
            string C(Coordinate c) => FormattableString.Invariant($"{c.X} {c.Y}") + (c.Z.HasValue ? " " + c.Z.Value.ToString(CultureInfo.InvariantCulture) : "");
            string Ring(IReadOnlyList<Coordinate> r) => "(" + string.Join(", ", r.Select(C)) + ")";
            string Poly(IReadOnlyList<IReadOnlyList<Coordinate>> p) => "(" + string.Join(", ", p.Select(Ring)) + ")";
            switch (Kind)
            {
                case GeometryKind.Point: return "POINT (" + C(Parts[0][0][0]) + ")";
                case GeometryKind.LineString: return "LINESTRING " + Ring(Parts[0][0]);
                case GeometryKind.Polygon: return "POLYGON " + Poly(Parts[0]);
                case GeometryKind.MultiPoint: return "MULTIPOINT (" + string.Join(", ", Parts.Select(p => "(" + C(p[0][0]) + ")")) + ")";
                case GeometryKind.MultiLineString: return "MULTILINESTRING (" + string.Join(", ", Parts.Select(p => Ring(p[0]))) + ")";
                default: return "MULTIPOLYGON (" + string.Join(", ", Parts.Select(Poly)) + ")";
            }
        }

        public override string ToString() => (Crs != null ? "SRID=" + Crs + ";" : "") + ToWkt();
        public bool Equals(Geometry o) => o != null && Kind == o.Kind && CrsTransforms.Norm(Crs) == CrsTransforms.Norm(o.Crs) && Parts.Count == o.Parts.Count
            && Parts.Zip(o.Parts, (p, q) => p.Count == q.Count && p.Zip(q, (r1, r2) => r1.SequenceEqual(r2)).All(x => x)).All(x => x);
        public override bool Equals(object obj) => obj is Geometry g && Equals(g);
        public override int GetHashCode() => HashCode.Combine(Kind, CrsTransforms.Norm(Crs), Bounds);
    }

    /// <summary>Coordinate reference system transforms (SPEC §7.1 重投影). EPSG:4326 ↔ EPSG:3857 built in; register others.</summary>
    public static class CrsTransforms
    {
        private const double R = 6378137.0;
        private static readonly Dictionary<(string, string), Func<Coordinate, Coordinate>> Transforms = new Dictionary<(string, string), Func<Coordinate, Coordinate>>
        {
            [("EPSG:4326", "EPSG:3857")] = c => new Coordinate(R * c.X * Math.PI / 180, R * Math.Log(Math.Tan(Math.PI / 4 + c.Y * Math.PI / 360)), c.Z),
            [("EPSG:3857", "EPSG:4326")] = c => new Coordinate(c.X / R * 180 / Math.PI, (2 * Math.Atan(Math.Exp(c.Y / R)) - Math.PI / 2) * 180 / Math.PI, c.Z)
        };

        public static void Register(string from, string to, Func<Coordinate, Coordinate> transform)
        {
            lock (Transforms) Transforms[(Norm(from), Norm(to))] = transform ?? throw new ArgumentNullException(nameof(transform));
        }

        /// <summary>
        /// Canonical spelling: <c>EPSG:n</c> for EPSG codes in any common form (<c>epsg:4326</c>,
        /// <c>urn:ogc:def:crs:EPSG::4326</c>, <c>http://www.opengis.net/def/crs/EPSG/0/4326</c>), and
        /// OGC CRS84 / WGS84 as EPSG:4326 (same datum; DataCore orders coordinates x = longitude).
        /// </summary>
        public static string Norm(string crs)
        {
            if (crs == null) return null;
            var u = crs.Trim().ToUpperInvariant();
            if (u.EndsWith("CRS84") || u == "WGS84" || u == "WGS 84") return "EPSG:4326";
            var m = System.Text.RegularExpressions.Regex.Match(u, @"EPSG(?::+|/0/|/)(\d+)$");
            if (m.Success) return "EPSG:" + m.Groups[1].Value;
            return u == "EPSG:900913" ? "EPSG:3857" : u;
        }

        public static Geometry Transform(Geometry g, string to)
        {
            string from = Norm(g.Crs), target = Norm(to);
            if (from == target) return g;
            if (from == null) throw new InvalidOperationException("The geometry has no CRS; set one before transforming.");
            Func<Coordinate, Coordinate> f;
            lock (Transforms) if (!Transforms.TryGetValue((from, target), out f)) throw new CapabilityNotSupportedException("crs-transform", $"no transform from {from} to {target} is registered.");
            return g.Map(f, target);
        }

        public static bool IsGeographic(string crs) => Norm(crs) == "EPSG:4326";
    }

    /// <summary>Planar and geographic geometry algorithms.</summary>
    public static class SpatialOps
    {
        /// <summary>Both geometries must share a CRS; spatial operations never mix them silently (SPEC §7.1).</summary>
        public static void RequireSameCrs(Geometry a, Geometry b)
        {
            if (CrsTransforms.Norm(a.Crs) != CrsTransforms.Norm(b.Crs))
                throw new QueryExecutionException($"Geometries are in different coordinate systems ({a.Crs ?? "none"} and {b.Crs ?? "none"}); transform one with st_transform first.");
        }

        public static bool Intersects(Geometry a, Geometry b)
        {
            RequireSameCrs(a, b);
            if (!a.Bounds.Intersects(b.Bounds)) return false;
            foreach (var p in Polygons(a)) if (b.Coordinates.Any(c => InPolygon(c, p))) return true;
            foreach (var p in Polygons(b)) if (a.Coordinates.Any(c => InPolygon(c, p))) return true;
            var sa = Segments(a).ToList(); var sb = Segments(b).ToList();
            if (sa.Any(x => sb.Any(y => SegmentsCross(x.A, x.B, y.A, y.B)))) return true;
            // Points against points/lines.
            return a.Coordinates.Any(c => b.Coordinates.Any(d => c.X == d.X && c.Y == d.Y)) || PointsOn(a, sb) || PointsOn(b, sa);
        }

        /// <summary>
        /// True when every point of <paramref name="a"/> lies in <paramref name="b"/> (its boundary counts as
        /// inside): vertices, every stretch of every edge between crossings of b's boundary, and — for
        /// polygons — no hole of b inside a.
        /// </summary>
        public static bool Within(Geometry a, Geometry b)
        {
            RequireSameCrs(a, b);
            if (!b.Bounds.Contains(a.Bounds)) return false;
            var polys = Polygons(b).ToList();
            var bSegs = Segments(b).ToList();
            if (polys.Count == 0 && bSegs.Count == 0) return a.Coordinates.All(c => b.Coordinates.Any(d => d.X == c.X && d.Y == c.Y));
            Func<Coordinate, bool> inB = polys.Count > 0
                ? (Func<Coordinate, bool>)(c => polys.Any(p => InPolygon(c, p)))
                : c => bSegs.Any(s => PointSegment(c, s.A, s.B, false) < 1e-9);
            if (!a.Coordinates.All(inB)) return false;
            // Edges: split each at every place b's boundary (or b's vertices) meets it; each piece's midpoint must be in b.
            foreach (var (p, q) in Segments(a))
            {
                var ts = new List<double> { 0, 1 };
                foreach (var (c, d) in bSegs)
                {
                    foreach (var t in Crossings(p, q, c, d)) ts.Add(t);
                }
                ts.Sort();
                for (int i = 0; i + 1 < ts.Count; i++)
                {
                    if (ts[i + 1] - ts[i] < 1e-12) continue;
                    double m = (ts[i] + ts[i + 1]) / 2;
                    if (!inB(new Coordinate(p.X + m * (q.X - p.X), p.Y + m * (q.Y - p.Y)))) return false;
                }
            }
            // A polygon that covers a hole of b is not within b (its edges can all be in b while the hole is inside it).
            var aPolys = Polygons(a).ToList();
            if (aPolys.Count > 0)
                foreach (var hole in polys.SelectMany(pg => pg.Skip(1)))
                {
                    var probe = InteriorPoint(hole);
                    if (probe.HasValue && aPolys.Any(pg => InPolygon(probe.Value, pg))) return false;
                }
            return true;
        }

        /// <summary>Parameters along p→q where segment c→d touches it (crossing points and overlapping end points).</summary>
        private static IEnumerable<double> Crossings(Coordinate p, Coordinate q, Coordinate c, Coordinate d)
        {
            double rx = q.X - p.X, ry = q.Y - p.Y, sx = d.X - c.X, sy = d.Y - c.Y;
            double den = rx * sy - ry * sx, len2 = rx * rx + ry * ry;
            if (len2 == 0) yield break;
            if (Math.Abs(den) > 1e-15)
            {
                double t = ((c.X - p.X) * sy - (c.Y - p.Y) * sx) / den, u = ((c.X - p.X) * ry - (c.Y - p.Y) * rx) / den;
                if (t >= -1e-12 && t <= 1 + 1e-12 && u >= -1e-12 && u <= 1 + 1e-12) yield return Math.Max(0, Math.Min(1, t));
                yield break;
            }
            // Parallel: where the other segment's ends project, if collinear.
            foreach (var e in new[] { c, d })
            {
                if (PointSegment(e, p, q, false) > 1e-12) continue;
                yield return Math.Max(0, Math.Min(1, ((e.X - p.X) * rx + (e.Y - p.Y) * ry) / len2));
            }
        }

        /// <summary>A point strictly inside a ring (scan line through the middle of its height).</summary>
        private static Coordinate? InteriorPoint(IReadOnlyList<Coordinate> ring)
        {
            var ys = ring.Select(c => c.Y).Distinct().OrderBy(y => y).ToList();
            if (ys.Count < 2) return null;
            int k = 0; for (int i = 1; i + 1 < ys.Count; i++) if (ys[i + 1] - ys[i] > ys[k + 1] - ys[k]) k = i;
            double y = (ys[k] + ys[k + 1]) / 2;
            var xs = new List<double>();
            for (int i = 0; i + 1 < ring.Count; i++)
            {
                var a = ring[i]; var b = ring[i + 1];
                if ((a.Y > y) != (b.Y > y)) xs.Add(a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
            }
            xs.Sort();
            return xs.Count >= 2 ? new Coordinate((xs[0] + xs[1]) / 2, y) : (Coordinate?)null;
        }

        /// <summary>Distance: planar units for projected/unspecified CRS, metres (haversine) for EPSG:4326.</summary>
        public static double Distance(Geometry a, Geometry b)
        {
            RequireSameCrs(a, b);
            if (Intersects(a, b)) return 0;
            bool geo = CrsTransforms.IsGeographic(a.Crs);
            double best = double.MaxValue;
            var sa = Segments(a).ToList(); var sb = Segments(b).ToList();
            foreach (var c in a.Coordinates) { foreach (var d in b.Coordinates) best = Math.Min(best, D(c, d, geo)); foreach (var s in sb) best = Math.Min(best, PointSegment(c, s.A, s.B, geo)); }
            foreach (var c in b.Coordinates) foreach (var s in sa) best = Math.Min(best, PointSegment(c, s.A, s.B, geo));
            return best;
        }

        /// <summary>Area: planar units² for projected/unspecified CRS, square metres (spherical) for EPSG:4326 — like <see cref="Length"/> and <see cref="Distance"/>.</summary>
        public static double Area(Geometry g)
        {
            Func<IReadOnlyList<Coordinate>, double> ring = CrsTransforms.IsGeographic(g.Crs) ? (Func<IReadOnlyList<Coordinate>, double>)SphericalRing : Ring;
            double sum = 0;
            foreach (var p in Polygons(g)) sum += Math.Abs(ring(p[0])) - p.Skip(1).Sum(h => Math.Abs(ring(h)));
            return sum;
        }

        /// <summary>Signed area of a lon/lat ring on the sphere (m²), R²/2·Σ(λ₂−λ₁)(2+sinφ₁+sinφ₂).</summary>
        private static double SphericalRing(IReadOnlyList<Coordinate> r)
        {
            const double R = 6371008.8, rad = Math.PI / 180;
            double s = 0;
            for (int i = 0; i + 1 < r.Count; i++) s += (r[i + 1].X - r[i].X) * rad * (2 + Math.Sin(r[i].Y * rad) + Math.Sin(r[i + 1].Y * rad));
            return s * R * R / 2;
        }

        public static double Length(Geometry g) => Segments(g).Sum(s => D(s.A, s.B, CrsTransforms.IsGeographic(g.Crs)));

        /// <summary>Centre of mass: area-weighted for polygons (holes subtracted), length-weighted for lines, the mean for points.</summary>
        public static Coordinate Centroid(Geometry g)
        {
            double ax = 0, ay = 0, area = 0;
            foreach (var p in Polygons(g))
                for (int k = 0; k < p.Count; k++)
                {
                    var r = p[k];
                    double ra = Ring(r), sign = (k == 0 ? 1 : -1) * Math.Sign(ra);   // shell adds, holes subtract, whatever the winding
                    if (ra == 0) continue;
                    double cx = 0, cy = 0;
                    for (int i = 0; i + 1 < r.Count; i++) { double f = r[i].X * r[i + 1].Y - r[i + 1].X * r[i].Y; cx += (r[i].X + r[i + 1].X) * f; cy += (r[i].Y + r[i + 1].Y) * f; }
                    // cx/(6·ra) is the ring's centroid; weight by its (signed) area.
                    ax += sign * cx / 6; ay += sign * cy / 6; area += sign * ra;
                }
            if (Math.Abs(area) > 0) return new Coordinate(ax / area, ay / area);
            double lx = 0, ly = 0, len = 0;
            foreach (var (a, b) in Segments(g)) { double l = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)); lx += l * (a.X + b.X) / 2; ly += l * (a.Y + b.Y) / 2; len += l; }
            if (len > 0) return new Coordinate(lx / len, ly / len);
            var cs = g.Coordinates.ToList();
            return new Coordinate(cs.Average(c => c.X), cs.Average(c => c.Y));
        }

        internal static double Haversine(Coordinate a, Coordinate b)
        {
            const double R = 6371008.8;
            double la1 = a.Y * Math.PI / 180, la2 = b.Y * Math.PI / 180, dla = la2 - la1, dlo = (b.X - a.X) * Math.PI / 180;
            double h = Math.Sin(dla / 2) * Math.Sin(dla / 2) + Math.Cos(la1) * Math.Cos(la2) * Math.Sin(dlo / 2) * Math.Sin(dlo / 2);
            return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(h)));
        }

        private static double D(Coordinate a, Coordinate b, bool geo) => geo ? Haversine(a, b) : Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        private static double PointSegment(Coordinate p, Coordinate a, Coordinate b, bool geo)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, len = dx * dx + dy * dy;
            double t = len == 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len));
            return D(p, new Coordinate(a.X + t * dx, a.Y + t * dy), geo);
        }

        private static double Ring(IReadOnlyList<Coordinate> r)
        {
            double s = 0;
            for (int i = 0; i + 1 < r.Count; i++) s += r[i].X * r[i + 1].Y - r[i + 1].X * r[i].Y;
            return s / 2;
        }

        private static IEnumerable<IReadOnlyList<IReadOnlyList<Coordinate>>> Polygons(Geometry g)
            => g.Kind == GeometryKind.Polygon || g.Kind == GeometryKind.MultiPolygon ? g.Parts : Enumerable.Empty<IReadOnlyList<IReadOnlyList<Coordinate>>>();

        private static IEnumerable<(Coordinate A, Coordinate B)> Segments(Geometry g)
        {
            if (g.Kind == GeometryKind.Point || g.Kind == GeometryKind.MultiPoint) yield break;
            foreach (var p in g.Parts) foreach (var r in p) for (int i = 0; i + 1 < r.Count; i++) yield return (r[i], r[i + 1]);
        }

        private static bool PointsOn(Geometry g, List<(Coordinate A, Coordinate B)> segs)
            => (g.Kind == GeometryKind.Point || g.Kind == GeometryKind.MultiPoint) && g.Coordinates.Any(c => segs.Any(s => PointSegment(c, s.A, s.B, false) < 1e-12));

        /// <summary>Even-odd point in polygon (shell minus holes); points on the boundary count as inside.</summary>
        private static bool InPolygon(Coordinate p, IReadOnlyList<IReadOnlyList<Coordinate>> poly)
        {
            bool Inside(IReadOnlyList<Coordinate> r)
            {
                bool inside = false;
                for (int i = 0, j = r.Count - 1; i < r.Count; j = i++)
                {
                    if (PointSegment(p, r[i], r[j], false) < 1e-12) return true;
                    if ((r[i].Y > p.Y) != (r[j].Y > p.Y) && p.X < (r[j].X - r[i].X) * (p.Y - r[i].Y) / (r[j].Y - r[i].Y) + r[i].X) inside = !inside;
                }
                return inside;
            }
            return Inside(poly[0]) && !poly.Skip(1).Any(h => Inside(h) && !OnRing(h));
            bool OnRing(IReadOnlyList<Coordinate> r) { for (int i = 0; i + 1 < r.Count; i++) if (PointSegment(p, r[i], r[i + 1], false) < 1e-12) return true; return false; }
        }

        private static bool SegmentsCross(Coordinate p1, Coordinate p2, Coordinate p3, Coordinate p4)
        {
            double O(Coordinate a, Coordinate b, Coordinate c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            double d1 = O(p3, p4, p1), d2 = O(p3, p4, p2), d3 = O(p1, p2, p3), d4 = O(p1, p2, p4);
            if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0))) return true;
            bool On(Coordinate a, Coordinate b, Coordinate c) => Math.Min(a.X, b.X) <= c.X && c.X <= Math.Max(a.X, b.X) && Math.Min(a.Y, b.Y) <= c.Y && c.Y <= Math.Max(a.Y, b.Y);
            return (d1 == 0 && On(p3, p4, p1)) || (d2 == 0 && On(p3, p4, p2)) || (d3 == 0 && On(p1, p2, p3)) || (d4 == 0 && On(p1, p2, p4));
        }
    }

    /// <summary>The built-in geometry type: <see cref="Geometry"/> values, GeoJSON on the wire.</summary>
    public sealed class GeometryTypeProvider : IDataTypeProvider
    {
        public string Name => "geometry";
        public string Version => "1.0.0";

        public bool TryNormalize(object value, out object result, out string error)
        {
            error = null;
            switch (value)
            {
                case Geometry g: result = g; return true;
                case Coordinate c: result = Geometry.Point(c); return true;
                case string s when s.TrimStart().StartsWith("{"):
                    try { result = Geometry.FromGeoJson(JsonNode.Parse(s)); return true; }
                    catch (Exception ex) when (ex is FormatException || ex is ArgumentException || ex is KeyNotFoundException) { result = null; error = ex.Message; return false; }
                default: result = null; error = $"{value?.GetType().Name ?? "null"} is not a geometry."; return false;
            }
        }

        public JsonNode ToJson(object value) => ((Geometry)value).ToGeoJson();
        public object FromJson(JsonNode node) => Geometry.FromGeoJson(node);
    }
}

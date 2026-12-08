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
}

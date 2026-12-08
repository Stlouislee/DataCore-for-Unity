using System;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Workspaces;

/// <summary>CHECKLIST 10B-02: <c>ContentManifest</c> (Build, Verify, JSON).</summary>
public class ContentManifestTests
{
    private static InMemoryFileSystem Content()
    {
        var fs = new InMemoryFileSystem();
        fs.Write("DataCore/cities.csv", Encoding.UTF8.GetBytes("id,name\n1,Oslo\n"));
        fs.Write("DataCore/tables/big.parquet", Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray());
        fs.Write("DataCore/defs.json", Encoding.UTF8.GetBytes("{}"));
        fs.Write("DataCore/cities.csv.meta", Encoding.UTF8.GetBytes("guid: x"));          // Unity's, never content
        fs.Write("DataCore/manifest.json", Encoding.UTF8.GetBytes("{}"));                // the manifest itself
        fs.Write("other.txt", Encoding.UTF8.GetBytes("not content"));
        return fs;
    }

    [Fact]
    public void Build_Lists_Every_File_Under_The_Root_With_Size_Hash_And_Kind()
    {
        var m = ContentManifest.Build(Content(), "DataCore", "2026.12");
        Assert.Equal("2026.12", m.ContentVersion);
        Assert.Equal(new[] { "cities.csv", "defs.json", "tables/big.parquet" }, m.Files.Select(f => f.Path).ToArray());
        var big = m.Find("tables/big.parquet");
        Assert.Equal(5000, big.Bytes);
        Assert.Equal("parquet", big.Kind);
        Assert.Equal(ContentManifest.Sha256Hex(Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray()), big.Sha256);
        Assert.Equal(64, big.Sha256.Length);
        Assert.Equal(m.Files.Sum(f => f.Bytes), m.TotalBytes);
        Assert.Empty(m.Verify(Content(), "DataCore"));
    }

    [Fact]
    public void Build_Walks_Real_Directories_And_Mounts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-manifest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "DataCore", "a", "b"));
            File.WriteAllText(Path.Combine(dir, "DataCore", "a", "b", "deep.csv"), "x\n1\n");
            File.WriteAllText(Path.Combine(dir, "DataCore", "top.jsonl"), "{\"x\":1}\n");
            var managed = ContentManifest.Build(new ManagedFileSystem(dir), "DataCore", "1");
            Assert.Equal(new[] { "a/b/deep.csv", "top.jsonl" }, managed.Files.Select(f => f.Path).ToArray());

            var mounted = new MountedFileSystem(null).Mount("shipped", new ManagedFileSystem(Path.Combine(dir, "DataCore")), readOnly: true);
            var viaMount = ContentManifest.Build(mounted, "shipped:/", "1");
            Assert.Equal(managed.ToJson().ToJson(), viaMount.ToJson().ToJson());
            Assert.Empty(viaMount.Verify(mounted, "shipped:/"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Verify_Reports_A_File_With_One_Byte_Changed()
    {
        var fs = Content();
        var m = ContentManifest.Build(fs, "DataCore", "1");
        var bytes = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        bytes[2500] ^= 0x01;                                                                // same size, one byte different
        fs.Write("DataCore/tables/big.parquet", bytes);
        Assert.Equal(new[] { "tables/big.parquet" }, m.Verify(fs, "DataCore").ToArray());
    }

    [Fact]
    public void Verify_Reports_Missing_And_Resized_Files()
    {
        var fs = Content();
        var m = ContentManifest.Build(fs, "DataCore", "1");
        fs.Delete("DataCore/defs.json");
        fs.Write("DataCore/cities.csv", Encoding.UTF8.GetBytes("id,name\n1,Oslo\n2,Rome\n"));
        Assert.Equal(new[] { "cities.csv", "defs.json" }, m.Verify(fs, "DataCore").ToArray());
    }

    [Fact]
    public void Json_Round_Trips_And_Is_Stable()
    {
        var m = ContentManifest.Build(Content(), "DataCore", "2026.12", p => p.EndsWith(".parquet") ? new[] { "android", "ios" } : null);
        var text = m.ToJson().ToJson(indented: true);
        var back = ContentManifest.Parse(text);
        Assert.Equal(text, back.ToJson().ToJson(indented: true));
        Assert.Equal(new[] { "android", "ios" }, back.Find("tables/big.parquet").Platforms.ToArray());
        Assert.Empty(back.Find("cities.csv").Platforms);
        Assert.Equal(ContentManifest.FormatVersion, (int)JsonNode.Parse(text).GetInt64("format"));
        Assert.Throws<FormatException>(() => ContentManifest.Parse("{\"format\": 99, \"files\": []}"));
        Assert.Null(back.Find("../x"));
    }

    [Fact]
    public void The_Content_Updater_Reads_The_Same_Manifest()                         // one manifest format for shipping and updating (K2, K14)
    {
        var m = ContentManifest.Build(Content(), "DataCore", "2026.12");
        var read = ContentManifestJson.Instance.Read(Encoding.UTF8.GetBytes(m.ToString()));
        Assert.Equal("2026.12", read.ContentVersion);
        Assert.Equal(m.Files.Select(f => (f.Path, f.Sha256, f.Bytes)), read.Files.Select(f => (f.Path, f.Sha256, f.Bytes)));
    }

    // ── review of PR #191 ──

    private const string Hash = "47bfc5b402d02e3c3fa980db88cc1ff4cd2b3251ae72b71170c884957cf82d8f";

    [Theory]
    [InlineData("./C:/Windows/evil.dll")]
    [InlineData("x/../C:/Windows/evil.dll")]
    [InlineData("../evil.dll")]
    [InlineData("\\\\\\\\?\\\\C:\\\\evil.dll")]
    [InlineData("//server/share/evil.dll")]
    [InlineData("a/b:stream")]
    public void Parse_Refuses_Entry_Paths_Outside_The_Root(string path)                 // a server-controlled manifest cannot aim the cache elsewhere
    {
        var json = $"{{\"contentVersion\":\"1\",\"files\":[{{\"path\":\"{path}\",\"bytes\":1,\"sha256\":\"{Hash}\"}}]}}";
        Assert.Throws<FormatException>(() => ContentManifest.Parse(json));
    }

    [Fact]
    public void Parse_Refuses_Entries_Without_A_Valid_Hash_Or_Size()
    {
        Assert.Throws<FormatException>(() => ContentManifest.Parse("{\"contentVersion\":\"1\",\"files\":[{\"path\":\"a.csv\",\"bytes\":1}]}"));
        Assert.Throws<FormatException>(() => ContentManifest.Parse("{\"contentVersion\":\"1\",\"files\":[{\"path\":\"a.csv\",\"bytes\":1,\"sha256\":\"xyz\"}]}"));
        Assert.Throws<FormatException>(() => ContentManifest.Parse($"{{\"contentVersion\":\"1\",\"files\":[{{\"path\":\"a.csv\",\"sha256\":\"{Hash}\"}}]}}"));
        Assert.Throws<FormatException>(() => ContentManifest.Parse(
            $"{{\"contentVersion\":\"1\",\"files\":[{{\"path\":\"A.csv\",\"bytes\":1,\"sha256\":\"{Hash}\"}},{{\"path\":\"a.csv\",\"bytes\":1,\"sha256\":\"{Hash}\"}}]}}"));
    }

    [Fact]
    public void Every_Written_Manifest_Has_A_Version_The_Updater_Reads()
    {
        var m = ContentManifest.Build(Content(), "DataCore", null);
        Assert.StartsWith("sha256:", m.ContentVersion);
        Assert.Equal(m.ContentVersion, ContentManifest.Build(Content(), "DataCore", null).ContentVersion);    // stable
        var read = ContentManifestJson.Instance.Read(Encoding.UTF8.GetBytes(m.ToString()));
        Assert.Equal(m.ContentVersion, read.ContentVersion);
        Assert.All(read.Files, f => Assert.Equal(64, f.Sha256.Length));
        var empty = new ContentManifest();                                                    // even one built by hand
        Assert.NotNull(ContentManifestJson.Instance.Read(Encoding.UTF8.GetBytes(empty.ToString())).ContentVersion);
    }

    [Fact]
    public void Build_Skips_The_Manifest_In_Any_Case_And_Refuses_Case_Only_Differences()
    {
        var fs = Content();
        fs.Write("DataCore/MANIFEST.JSON", Encoding.UTF8.GetBytes("{}"));
        Assert.DoesNotContain(ContentManifest.Build(fs, "DataCore", "1").Files, f => f.Path.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
        fs.Write("DataCore/Cities.csv", Encoding.UTF8.GetBytes("x"));
        var e = Assert.Throws<ArgumentException>(() => ContentManifest.Build(fs, "DataCore", "1"));
        Assert.Contains("only in case", e.Message);
    }

    [Fact]
    public void Build_Does_Not_Follow_Directory_Links()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-manifest-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "DataCore", "real"));
            File.WriteAllText(Path.Combine(dir, "DataCore", "real", "a.csv"), "x\n1\n");
            try { Directory.CreateSymbolicLink(Path.Combine(dir, "DataCore", "loop"), Path.Combine(dir, "DataCore")); }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { return; }   // no symlink rights (Windows without developer mode)
            var m = ContentManifest.Build(new ManagedFileSystem(dir), "DataCore", "1");
            Assert.Equal(new[] { "real/a.csv" }, m.Files.Select(f => f.Path).ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Build_Stops_At_The_Depth_Guard()
    {
        var fs = new InMemoryFileSystem();
        fs.Write("r/" + string.Join("/", Enumerable.Repeat("d", ContentManifest.MaxDepth + 2)) + "/f.txt", new byte[] { 1 });
        Assert.Throws<InvalidOperationException>(() => ContentManifest.Build(fs, "r", "1"));
    }

    [Fact]
    public void Entries_Match_Bytes_By_Size_And_Hash()
    {
        var m = ContentManifest.Build(Content(), "DataCore", "1");
        var csv = Encoding.UTF8.GetBytes("id,name\n1,Oslo\n");
        Assert.True(ContentManifest.Matches(m.Find("cities.csv"), csv));
        csv[0] = (byte)'I';
        Assert.False(ContentManifest.Matches(m.Find("cities.csv"), csv));
    }
}

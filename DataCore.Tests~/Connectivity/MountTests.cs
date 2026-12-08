using System;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>CHECKLIST 10B-01: mounts (<c>MountedFileSystem</c>, <c>ReadOnlyFileSystem</c>, <c>DataLocation</c>) and the file connector on <c>shipped:</c>.</summary>
public class MountTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-mount-" + Guid.NewGuid().ToString("N"));

    public MountTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "shipped", "tables"));
        Directory.CreateDirectory(Path.Combine(_dir, "persistent"));
        File.WriteAllText(Path.Combine(_dir, "shipped", "tables", "cities.csv"), "id,name,pop\n1,Oslo,700\n2,Lima,9000\n3,Kyiv,2900\n");
        File.WriteAllText(Path.Combine(_dir, "secret.txt"), "outside the mount");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private MountedFileSystem Mounts() => new MountedFileSystem(new ManagedFileSystem(Path.Combine(_dir, "persistent")))
        .Mount(DataLocation.Shipped, new ManagedFileSystem(Path.Combine(_dir, "shipped")), readOnly: true);

    [Theory]
    [InlineData("shipped:/tables/a.csv", "shipped", "tables/a.csv")]
    [InlineData("shipped:tables/./a.csv", "shipped", "tables/a.csv")]
    [InlineData("SHIPPED:\\tables\\x\\..\\a.csv", "shipped", "tables/a.csv")]
    [InlineData("persistent:/", "persistent", "")]
    [InlineData("C:\\data\\a.csv", null, "C:\\data\\a.csv")]          // a drive letter is not a mount
    [InlineData("/var/data/a.csv", null, "/var/data/a.csv")]
    [InlineData("https://example.com/a.csv", null, "https://example.com/a.csv")]   // URLs are not mounts
    [InlineData("relative/a.csv", null, "relative/a.csv")]
    public void Locations_Parse_Into_Mount_And_Path(string location, string mount, string path)
    {
        var (m, p) = DataLocation.Parse(location);
        Assert.Equal(mount, m);
        Assert.Equal(path, p);
    }

    [Fact]
    public void Locations_Format_Combine_And_Say_Whether_They_Need_A_File_System()
    {
        Assert.Equal("shipped:/a/b.csv", DataLocation.Format("shipped", "/a//b.csv"));
        Assert.Equal("shipped:/data/x.csv", DataLocation.Combine("shipped:/data", "x.csv"));
        Assert.Equal("dir/x.csv", DataLocation.Combine("dir/", "x.csv"));
        Assert.False(DataLocation.NeedsFileSystem("shipped:/data"));
        Assert.False(DataLocation.NeedsFileSystem("memory:/"));
        Assert.True(DataLocation.NeedsFileSystem("persistent:/x"));
        Assert.True(DataLocation.NeedsFileSystem("C:/x"));
        Assert.True(DataLocation.NeedsFileSystem(null));
        Assert.Throws<AccessDeniedException>(() => DataLocation.Parse("shipped:/../secret.txt"));
        Assert.Throws<ArgumentException>(() => DataLocation.Format("x", "a"));
    }

    [Fact]
    public void Mounted_Content_Is_Read_Through_Its_Prefix_And_Plain_Paths_Go_To_The_Default()
    {
        var fs = Mounts();
        Assert.True(fs.Exists("shipped:/tables/cities.csv"));
        using (var r = new StreamReader(fs.OpenRead("shipped:/tables/cities.csv"))) Assert.StartsWith("id,name,pop", r.ReadToEnd());
        Assert.Equal(new[] { "shipped:/tables/cities.csv" }, fs.List("shipped:/tables").ToArray());
        Assert.Equal(new[] { "tables" }, fs.ListDirectories("shipped:/").ToArray());
        Assert.Equal("shipped:/tables/cities.csv", fs.Resolve("shipped:tables/cities.csv"));

        using (var w = new StreamWriter(fs.OpenWrite("notes/a.txt"))) w.Write("hello");             // default mount = persistent
        Assert.True(File.Exists(Path.Combine(_dir, "persistent", "notes", "a.txt")));
        Assert.True(fs.Exists("persistent:/notes/a.txt"));
        Assert.Equal(new[] { "persistent", "shipped" }, fs.Mounts.ToArray());
        Assert.True(fs.TryGetMount("shipped", out var shipped) && shipped is ReadOnlyFileSystem);
        Assert.True(fs.Unmount("shipped"));
        var e = Assert.Throws<CapabilityNotSupportedException>(() => fs.Exists("shipped:/tables/cities.csv"));
        Assert.Contains("ShippedContent.MountAsync", e.Message);
    }

    [Fact]
    public void Read_Only_Mounts_Refuse_Writes_And_Deletes()
    {
        var fs = Mounts();
        Assert.Throws<AccessDeniedException>(() => fs.OpenWrite("shipped:/tables/new.csv"));
        Assert.Throws<AccessDeniedException>(() => fs.Delete("shipped:/tables/cities.csv"));
        Assert.True(File.Exists(Path.Combine(_dir, "shipped", "tables", "cities.csv")));
        Assert.False(File.Exists(Path.Combine(_dir, "shipped", "tables", "new.csv")));
        var ro = new ReadOnlyFileSystem(new InMemoryFileSystem());
        Assert.Throws<AccessDeniedException>(() => ro.OpenWrite("a.txt"));
    }

    [Theory]
    [InlineData("shipped:/../secret.txt")]
    [InlineData("shipped:/tables/../../secret.txt")]
    [InlineData("shipped:..\\secret.txt")]
    [InlineData("persistent:/../secret.txt")]
    public void Dot_Dot_Escapes_From_A_Mount_Are_Refused(string location)
    {
        var fs = Mounts();
        Assert.Throws<AccessDeniedException>(() => fs.OpenRead(location));
        Assert.Throws<AccessDeniedException>(() => fs.Exists(location));
    }

    [Fact]
    public void Absolute_Paths_And_Escapes_Are_Refused_By_Read_Only_File_Systems()
    {
        var ro = new ReadOnlyFileSystem(new ManagedFileSystem(Path.Combine(_dir, "shipped")));
        var secret = Path.Combine(_dir, "secret.txt");
        Assert.Throws<AccessDeniedException>(() => ro.OpenRead(secret));                     // C:\…\secret.txt or /tmp/…/secret.txt
        Assert.Throws<AccessDeniedException>(() => ro.OpenRead("/etc/passwd"));
        Assert.Throws<AccessDeniedException>(() => ro.OpenRead("\\\\server\\share\\x"));
        Assert.Throws<AccessDeniedException>(() => ro.OpenRead("../secret.txt"));
        Assert.Throws<AccessDeniedException>(() => ro.Exists("tables/../../secret.txt"));
        Assert.True(ro.Exists("tables/../tables/cities.csv"));                               // .. inside the root is fine
        Assert.Equal(new[] { "tables/cities.csv" }, ro.List("tables").ToArray());           // relative, so they open again here
        // After a mount prefix an absolute path cannot leave the mount either: a drive path is refused, and
        // "/x" means the mount's own root, so the file outside is never reached.
        var ex = Record.Exception(() => Mounts().OpenRead("shipped:" + secret).Dispose());
        Assert.True(ex is AccessDeniedException || ex is FileNotFoundException || ex is DirectoryNotFoundException, ex?.ToString() ?? "read a file outside the mount");
    }

    [Fact]
    public void Without_A_Default_Mount_Only_Mounted_Locations_Are_Readable()
    {
        var mem = new InMemoryFileSystem();
        mem.Write("a.csv", Encoding.UTF8.GetBytes("x\n1\n"));
        var fs = new MountedFileSystem(null).Mount("shipped", mem, readOnly: true);
        Assert.True(fs.Exists("shipped:/a.csv"));
        var e = Assert.Throws<CapabilityNotSupportedException>(() => fs.Exists("a.csv"));
        Assert.Equal(PlatformRequirement.FileSystem, e.Capability);
        Assert.Equal(new[] { "shipped" }, fs.Mounts.ToArray());
        Assert.Throws<ArgumentException>(() => fs.Mount("persistent", mem));
    }

    [Fact]
    public void The_File_Connector_Reads_Shipped_Content_With_Its_Existing_Root_Option()
    {
        using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: Mounts()) });
        var options = SourceOptions.Import();
        options.Connection["root"] = "shipped:/tables";
        options.Dataset = "cities.csv";
        ctx.Sources.Register("cities", new FileConnector(), options);
        var r = ctx.Queries.Execute(Query.From("cities").Where("pop", CompareOp.Greater, 1000).OrderBy("id").Plan);
        Assert.Equal(new object[] { "Lima", "Kyiv" }, r.Column("name").ToArray());

        var c = new FileConnector();
        ctx.Sources.TestAsync(c, options.Connection).GetAwaiter().GetResult();          // the Connection Manager path: attach, connect, discover
        Assert.Empty(c.Requires);
        var discovered = ctx.Sources.DiscoverAsync(c).GetAwaiter().GetResult();
        Assert.Equal("cities", Assert.Single(discovered).Dataset.Name);
    }

    [Fact]
    public void The_File_Connector_Requires_A_File_System_Only_For_Plain_And_Persistent_Roots()
    {
        foreach (var (root, needs) in new[] { ("shipped:/data", false), ("memory:/", false), ("persistent:/data", true), ("C:/data", true), ((string)null, true) })
        {
            var c = new FileConnector();
            var o = new ConnectionOptions();
            if (root != null) o["root"] = root;
            c.ConnectAsync(o, default).GetAwaiter().GetResult();
            Assert.Equal(needs, c.Requires.Contains(PlatformRequirement.FileSystem));
        }
    }

    [Fact]
    public void The_Validator_Accepts_A_Shipped_File_Source_On_WebGL_And_Still_Flags_Plain_Paths()
    {
        var fs = new MountedFileSystem(null).Mount("shipped", new ManagedFileSystem(Path.Combine(_dir, "shipped")), readOnly: true);
        var webgl = new DataPlatform(PlatformValidator.WebGL, fileSystem: fs);
        using var ctx = DataContext.Create(new DataContextOptions { Platform = webgl });
        var shipped = SourceOptions.Import();
        shipped.Connection["root"] = "shipped:/tables";
        shipped.Dataset = "cities.csv";
        ctx.Sources.Register("cities", new FileConnector(), shipped);
        Assert.Equal(3, ctx.Datasets.GetTable("cities").Count);
        Assert.DoesNotContain(PlatformValidator.Validate(ctx, PlatformValidator.WebGL), i => i.Severity == PlatformIssueSeverity.Error);

        var local = new SourceOptions();
        local.Connection["root"] = Path.Combine(_dir, "persistent");
        ctx.Sources.Register("local", new FileConnector(), local);
        var issue = Assert.Single(PlatformValidator.Validate(ctx, PlatformValidator.WebGL), i => i.Severity == PlatformIssueSeverity.Error);
        Assert.Equal("local", issue.Name);
    }
}

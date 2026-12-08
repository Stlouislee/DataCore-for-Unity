using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>Regression tests for the review of PR #191 (10B): path escapes, WebGL file-system checks, unmounted prefixes.</summary>
public class MountReviewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-mount-review-" + Guid.NewGuid().ToString("N"));
    private string Secret => Path.Combine(_dir, "secret.txt");

    public MountReviewTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "root", "x"));
        File.WriteAllText(Secret, "outside");
        File.WriteAllText(Path.Combine(_dir, "root", "x", "in.txt"), "inside");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    /// <summary>Drive-letter, device and UNC forms that only become absolute after '.', '..' and empty segments go.</summary>
    public static TheoryData<string> Escapes => new()
    {
        "./C:/x", "x/../C:/x", ".\\C:\\x", "\\\\?\\C:\\x", "//server/share/x", "a/./../C:/x", "x/C:/y", "x/file.txt:stream", "...", "x/....",
    };

    // ── 1 (HIGH): escapes that normalise to an absolute path ──

    [Theory, MemberData(nameof(Escapes))]
    public void Normalisation_Refuses_Paths_That_Become_Absolute_After_Normalising(string path)
    {
        Assert.Throws<AccessDeniedException>(() => DataLocation.NormalizeRelative(path));
        Assert.Throws<AccessDeniedException>(() => DataLocation.Parse("shipped:" + path));
    }

    [Theory, MemberData(nameof(Escapes))]
    public void Read_Only_File_Systems_Refuse_Them(string path)
    {
        var ro = new ReadOnlyFileSystem(new ManagedFileSystem(Path.Combine(_dir, "root")));
        Assert.Throws<AccessDeniedException>(() => ro.Exists(path));
        Assert.Throws<AccessDeniedException>(() => ro.OpenRead(path).Dispose());
    }

    [Theory, MemberData(nameof(Escapes))]
    public void Writable_Mounts_And_Persistent_Refuse_Them(string path)
    {
        var fs = new MountedFileSystem(new ManagedFileSystem(Path.Combine(_dir, "root")))
            .Mount("scratch", new ManagedFileSystem(Path.Combine(_dir, "root")));
        Assert.Throws<AccessDeniedException>(() => fs.OpenWrite("scratch:" + path).Dispose());
        Assert.Throws<AccessDeniedException>(() => fs.Delete("scratch:" + path));
        Assert.Throws<AccessDeniedException>(() => fs.OpenWrite("persistent:" + path).Dispose());
        Assert.Throws<AccessDeniedException>(() => fs.Resolve("persistent:" + path));
        Assert.Equal("outside", File.ReadAllText(Secret));
    }

    [Fact]
    public void The_Real_Secret_Is_Not_Reachable_Through_A_Drive_Path_After_Dot_Segments()
    {
        // On Windows "./C:/…/secret.txt" used to normalise to "C:/…/secret.txt", which Path.Combine treats as absolute.
        var secret = Secret.Replace('\\', '/');
        var ro = new ReadOnlyFileSystem(new ManagedFileSystem(Path.Combine(_dir, "root")));
        var ex = Record.Exception(() => ro.OpenRead("./" + secret).Dispose());
        Assert.True(ex is AccessDeniedException || ex is FileNotFoundException || ex is DirectoryNotFoundException, ex?.ToString() ?? "read the secret");
        Assert.True(ro.Exists("x/in.txt"));                                                     // ordinary paths still work
    }

    [Fact]
    public void A_Confined_Managed_File_System_Never_Resolves_Outside_Its_Root()
    {
        var fs = new ManagedFileSystem(Path.Combine(_dir, "root"), confined: true);
        Assert.Throws<AccessDeniedException>(() => fs.Resolve("../secret.txt"));
        Assert.Throws<AccessDeniedException>(() => fs.Resolve(Secret));
        Assert.Throws<AccessDeniedException>(() => fs.OpenRead(Secret).Dispose());
        Assert.Equal(Path.Combine(_dir, "root", "x", "in.txt"), fs.Resolve("x/in.txt"));
        Assert.True(fs.IsInside(fs.Root));
        Assert.False(fs.IsInside(_dir));
        Assert.False(fs.IsInside(Path.Combine(_dir, "root-sibling", "a")));                    // a prefix of the name is not inside
        Assert.Equal(Secret, new ManagedFileSystem(Path.Combine(_dir, "root")).Resolve(Secret)); // unconfined keeps its old meaning
    }

    // ── 3 (MEDIUM): optional readers on a WebGL-shaped platform ──

    [Fact]
    public async Task Content_Updates_Work_On_A_WebGL_Platform_Whose_File_System_Is_Mounts_Only()
    {
        var files = new InMemoryFileSystem();
        files.Write("cities.csv", Encoding.UTF8.GetBytes("id\n1\n"));
        var manifest = ContentManifest.Build(files, "", "2026.12");
        var net = new FakeNetwork
        {
            Handler = r => r.Url.EndsWith("manifest.json") ? FakeNetwork.Json(manifest.ToString())
                : new NetworkResponse { StatusCode = 200, Body = Encoding.UTF8.GetBytes("id\n1\n") }
        };
        var webgl = new DataPlatform(PlatformValidator.WebGL, fileSystem: new MountedFileSystem(null), network: net);
        using var ctx = DataContext.Create(new DataContextOptions { Platform = webgl });
        Assert.Null(ContentUpdater.Installed(ctx));                                            // threw CapabilityNotSupported before
        var update = await ContentUpdater.CheckAsync(ctx, "https://cdn.example.test/c/manifest.json", new ContentUpdateOptions { AllowUnsigned = true });
        Assert.True(update.IsAvailable);
        Assert.Equal("2026.12", update.ContentVersion);
        Assert.True(DataLocation.IsReachable(webgl, "shipped:/x"));
        Assert.False(DataLocation.IsReachable(webgl, "datacore/content"));
    }

    // ── 4 (LOW): a mount prefix on a host without mounts ──

    [Fact]
    public void A_Shipped_Root_On_A_Host_Without_Mounts_Says_How_To_Mount()
    {
        using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(Path.Combine(_dir, "root"))) });
        var o = SourceOptions.Import();
        o.Connection["root"] = "shipped:/x";
        o.Dataset = "in.txt";
        var e = Assert.Throws<CapabilityNotSupportedException>(() => ctx.Sources.Register("s", new FileConnector(), o));
        Assert.Contains("ShippedContent.MountAsync", e.Message);
        Assert.Equal("mount:shipped", e.Capability);
    }

    // ── 5 (LOW): unknown prefixes are not content mounts ──

    [Fact]
    public void Unknown_Prefixes_Need_A_File_System_And_Are_Flagged_On_WebGL()
    {
        Assert.True(DataLocation.NeedsFileSystem("ab:data"));
        Assert.False(DataLocation.NeedsFileSystem("shipped:/data"));
        Assert.False(DataLocation.IsContentMount("persistent"));
        var c = new FileConnector();
        var o = new ConnectionOptions(); o["root"] = "zz-unknown:data";
        c.ConnectAsync(o, default).GetAwaiter().GetResult();
        Assert.Contains(PlatformRequirement.FileSystem, c.Requires);

        // A name becomes a content mount once registered (Mount registers it), e.g. for a TextAsset mount.
        DataLocation.RegisterContentMount("review-assets");
        Assert.False(DataLocation.NeedsFileSystem("review-assets:/x"));
        new MountedFileSystem(null).Mount("review-mounted", new InMemoryFileSystem());
        Assert.False(DataLocation.NeedsFileSystem("review-mounted:/x"));
    }
}

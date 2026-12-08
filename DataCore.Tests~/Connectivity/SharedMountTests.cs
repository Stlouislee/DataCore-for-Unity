using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>
/// <c>MountedFileSystem.WithDefault</c>: a host that installs a new platform keeps the named mounts of the old one
/// (Unity's <c>UnityHostBootstrap.InstallHost</c> after <c>ShippedContent.MountAsync</c>).
/// </summary>
public class SharedMountTests
{
    private static InMemoryFileSystem Content(string path, string text)
    {
        var fs = new InMemoryFileSystem();
        using (var w = new StreamWriter(fs.OpenWrite(path))) w.Write(text);
        return fs;
    }

    private static string Read(IFileSystem fs, string location)
    {
        using var r = new StreamReader(fs.OpenRead(location), Encoding.UTF8);
        return r.ReadToEnd();
    }

    [Fact]
    public void WithDefault_Keeps_The_Mounts_And_Changes_Only_The_Default()
    {
        var oldDefault = Content("a.txt", "old");
        var newDefault = Content("a.txt", "new");
        var before = new MountedFileSystem(oldDefault).Mount("shipped", Content("notes.csv", "id\n1\n"), readOnly: true);
        var after = before.WithDefault(newDefault);

        Assert.True(after.SharesMountsWith(before) && before.SharesMountsWith(after));
        Assert.False(new MountedFileSystem(newDefault).SharesMountsWith(before));
        Assert.Same(newDefault, after.Default);
        Assert.Equal(new[] { "persistent", "shipped" }, after.Mounts.ToArray());
        Assert.Equal("id\n1\n", Read(after, "shipped:/notes.csv"));
        Assert.Equal("new", Read(after, "a.txt"));                            // plain paths and persistent: go to the new default
        Assert.Equal("new", Read(after, "persistent:/a.txt"));
        Assert.Equal("old", Read(before, "a.txt"));
        Assert.True(after.TryGetMount("shipped", out var a) && before.TryGetMount("shipped", out var b) && ReferenceEquals(a, b));

        Assert.Null(before.WithDefault(null).Default);                        // WebGL: no default mount
        Assert.Equal(new[] { "shipped" }, before.WithDefault(null).Mounts.ToArray());
    }

    [Fact]
    public void Mounting_Or_Unmounting_On_Either_Is_Seen_By_Both()
    {
        var before = new MountedFileSystem(null);
        var after = before.WithDefault(new InMemoryFileSystem());

        after.Mount("shipped", Content("x.txt", "late"));                     // mounted after the new platform was installed
        Assert.Equal("late", Read(before, "shipped:/x.txt"));                 // a context holding the old platform reads it
        before.Mount("shared-review", Content("y.txt", "y"));
        Assert.Equal("y", Read(after, "shared-review:/y.txt"));

        Assert.True(before.Unmount("shipped"));
        Assert.False(after.TryGetMount("shipped", out _));
        Assert.Throws<CapabilityNotSupportedException>(() => after.OpenRead("shipped:/x.txt"));
        Assert.False(after.Unmount("shipped"));
    }

    [Fact]
    public void Contexts_On_The_Old_And_The_New_Platform_Both_Read_Shipped()
    {
        var shipped = Content("tables/notes.csv", "id,note\n1,first\n2,second\n");
        var oldFs = new MountedFileSystem(new InMemoryFileSystem()).Mount("shipped", shipped, readOnly: true);
        var oldPlatform = new DataPlatform(fileSystem: oldFs);
        var newPlatform = new DataPlatform(fileSystem: oldFs.WithDefault(new InMemoryFileSystem()));

        foreach (var platform in new IDataPlatform[] { oldPlatform, newPlatform })
        {
            using var ctx = DataContext.Create(new DataContextOptions { Platform = platform });
            var options = SourceOptions.Import();
            options.Connection["root"] = "shipped:/tables";
            options.Dataset = "notes.csv";
            ctx.Sources.Register("notes", new FileConnector(), options);
            Assert.Equal(2, ctx.Datasets.GetTable("notes").Count);
        }
    }
}

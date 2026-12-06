using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>CHECKLIST 6-24, 19-04: Synchronization mode — tracked local edits, written back only on an explicit, permitted command.</summary>
public class WriteBackTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-wb-" + Guid.NewGuid().ToString("N"));
    private readonly DataContext _ctx;
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    public WriteBackTests()
    {
        Directory.CreateDirectory(_dir);
        _ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(_dir)) });
    }

    public void Dispose() { _ctx.Dispose(); SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public async Task Files_Are_Written_Back_On_Command_Only()
    {
        File.WriteAllText(Path.Combine(_dir, "stock.csv"), "id,qty\n1,5\n2,7\n");
        var src = _ctx.Sources.Register("stock", new FileConnector(), new SourceOptions { Mode = SourceMode.Synchronization, Dataset = "stock.csv", Key = new[] { "id" }, AllowWrite = true });
        var t = _ctx.Datasets.GetTable("stock");
        Assert.Equal(0, src.PendingChanges);                                          // the import itself is not a local change
        t.Patch(1, R(("qty", 4L)));
        t.Insert(R(("id", 3L), ("qty", 1L)));
        t.Insert(R(("id", 4L), ("qty", 9L)));
        t.Delete(4L);                                                                  // added and removed locally: nothing to send
        Assert.Equal(2, src.PendingChanges);
        Assert.DoesNotContain("4", File.ReadAllText(Path.Combine(_dir, "stock.csv")).Split('\n')[1]);   // not written yet
        await src.PushChangesAsync();
        Assert.Equal(0, src.PendingChanges);
        var lines = File.ReadAllLines(Path.Combine(_dir, "stock.csv"));
        Assert.Contains("1,4", lines);
        Assert.Contains("3,1", lines);
    }

    [Fact]
    public async Task Write_Back_Needs_AllowWrite_And_Permission_And_Keeps_What_Was_Refused()
    {
        var cs = $"Data Source={Path.Combine(_dir, "db.sqlite")}";
        using (var c = new SqliteConnection(cs))
        {
            c.Open();
            var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO items VALUES (1, 'a');";
            cmd.ExecuteNonQuery();
        }
        var src = _ctx.Sources.Register("items", new SqlConnector(() => new SqliteConnection(cs), SqlDialect.Sqlite),
            new SourceOptions { Mode = SourceMode.Synchronization, Dataset = "items", Key = new[] { "id" }, AllowWrite = true });
        var t = _ctx.Datasets.GetTable("items");
        t.Insert(R(("id", 2L), ("name", "b")));
        t.Patch(1L, R(("name", "A")));

        _ctx.Security.AddPolicy(new RolePolicy().GrantAll("application").Grant("viewer", DataAction.Read));
        using (_ctx.Security.As(new DataPrincipal("v", new[] { "viewer" })))
            await Assert.ThrowsAsync<AccessDeniedException>(() => src.PushChangesAsync());
        Assert.Equal(2, src.PendingChanges);

        // SQL sources take appends only: the new row goes, the update is refused and stays pending.
        await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => src.PushChangesAsync());
        Assert.Equal(1, src.PendingChanges);
        using (var c = new SqliteConnection(cs))
        {
            c.Open();
            var cmd = c.CreateCommand(); cmd.CommandText = "SELECT name FROM items WHERE id = 2";
            Assert.Equal("b", cmd.ExecuteScalar());
        }
        Assert.Contains(_ctx.Security.AuditLog, e => e.Action == DataAction.WriteBack && e.Allowed);

        var ro = _ctx.Sources.Register("items_ro", new SqlConnector(() => new SqliteConnection(cs), SqlDialect.Sqlite),
            new SourceOptions { Mode = SourceMode.Synchronization, Dataset = "items", Target = "items2", Key = new[] { "id" } });
        _ctx.Datasets.GetTable("items2").Insert(R(("id", 9L), ("name", "z")));
        await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => ro.PushChangesAsync());   // AllowWrite not set
    }
}

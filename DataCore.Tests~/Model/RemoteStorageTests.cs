using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;
using DataCore.Tests.Connectivity;
using Xunit;

namespace DataCore.Tests.Model;

/// <summary>A storage service reached over (fake) HTTP.</summary>
internal sealed class RemoteStore
{
    public readonly StorageServer Server = new();
    public readonly FakeNetwork Net = new();
    public RemoteStore()
    {
        Net.Handler = req =>
        {
            var (status, body) = Server.Handle(req.Method, req.Url.Substring("https://store".Length), req.Body == null ? null : Encoding.UTF8.GetString(req.Body),
                req.Headers.TryGetValue("Authorization", out var a) ? a : null);
            return FakeNetwork.Json(body, status);
        };
    }
    public RemoteStorageProvider Provider(string token = null)
    {
        var o = new ConnectionOptions(); o["url"] = "https://store";
        ICredentialStore creds = null;
        if (token != null) { var c = new InMemoryCredentialStore(); c.Set("store", token); creds = c; o.CredentialKey = "store"; o["auth"] = "bearer"; }
        return new RemoteStorageProvider(o, Net, creds);
    }
}

/// <summary>CHECKLIST 12.1-05: the remote provider passes the storage contract.</summary>
public sealed class RemoteStorageContractTests : StorageContractTests
{
    private readonly RemoteStore _remote = new();
    protected override IStorageProvider NewProvider() => _remote.Provider();
}

public class RemoteStorageTests
{
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void Two_Contexts_Share_A_Store_And_Concurrent_Writes_Are_Detected()
    {
        var remote = new RemoteStore();
        using var a = DataContext.Create(new DataContextOptions { Storage = remote.Provider() });
        a.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("v", DataType.Int32).Build()).Insert(R(("id", 1), ("v", 1)));
        using var b = DataContext.Create(new DataContextOptions { Storage = remote.Provider() });
        Assert.Equal(1, b.Datasets.GetTable("t").Find(1)["v"]);                         // shared
        a.Datasets.GetTable("t").Patch(1, R(("v", 2)));
        var ex = Assert.Throws<StorageConflictException>(() => b.Datasets.GetTable("t").Patch(1, R(("v", 3))));   // b's copy is stale
        Assert.Equal("storage_conflict", ex.Code);
        Assert.Equal(1, b.Datasets.GetTable("t").Find(1)["v"]);                         // nothing half-applied locally
        using var c = DataContext.Create(new DataContextOptions { Storage = remote.Provider() });
        Assert.Equal(2, c.Datasets.GetTable("t").Find(1)["v"]);
        // Other datasets are independent: b can still write them.
        b.Datasets.CreateTable("u", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(R(("id", 1)));
        var copy = new StorageServer(); copy.Import(JsonNode.Parse(remote.Server.Export().ToJson()));
        Assert.Contains("\"u\"", copy.Export().ToJson());
    }

    [Fact]
    public void The_Service_Authorizes_Each_Caller()
    {
        var remote = new RemoteStore();
        remote.Server.IdentityProvider = new TokenIdentityProvider().Add("w", new DataPrincipal("writer", new[] { "w" })).Add("r", new DataPrincipal("reader", new[] { "r" }));
        remote.Server.Policies.Add(new RolePolicy().Grant("w", DataAction.Read).Grant("w", DataAction.Write).Grant("w", DataAction.Create).Grant("r", DataAction.Read));
        using (var w = DataContext.Create(new DataContextOptions { Storage = remote.Provider("w") }))
            w.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(R(("id", 1)));
        using var r = DataContext.Create(new DataContextOptions { Storage = remote.Provider("r") });
        Assert.Equal(1, r.Datasets.GetTable("t").Count);
        Assert.ThrowsAny<AccessDeniedException>(() => r.Datasets.GetTable("t").Insert(R(("id", 2))));
        Assert.ThrowsAny<AccessDeniedException>(() => DataContext.Create(new DataContextOptions { Storage = remote.Provider("bad") }));
    }
}

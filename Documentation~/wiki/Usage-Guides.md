# Usage Guides

Every recipe here runs in `DataCore.Tests~/Docs/WikiSnippetTests.cs`. The namespaces used are:

- `AroAro.DataCore.Model`, `.Plan`, `.Compute`, `.Connectivity`, `.Workspaces`
- `.Streaming`, `.Sync`, `.Security`, `.Quality`, `.Serialization`

## Import a file, or keep a reference

```csharp
using var dc = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(folder)) });

// Copy into a local table (keyed, so later refreshes can upsert)
dc.Sources.Register("sales", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "sales.csv", Key = new[] { "id" } });

// Or query the file in place
dc.Sources.Register("sales_live", new FileConnector(), new SourceOptions { Mode = SourceMode.Reference, Dataset = "sales.csv" });
```

- **Formats**: CSV, TSV, JSON, JSONL, GeoJSON (geometries), GraphML (graphs), Excel, Parquet, and Arrow IPC
  (call `dc.UseRuntimeConnectivity()` first).
- **Other connectors**: `HttpConnector` (paging, auth, retry, incremental reads), `SqlConnector` (any
  ADO.NET provider, with pushdown) and `GatewayConnector` (another DataCore over HTTP, with remote
  execution).
- **Secrets** go in the platform's `ICredentialStore`. The source settings hold only the key.
- **Files shipped in the build** (StreamingAssets) are not plain files on Android or WebGL. Read them through the
  `shipped:` mount: set the connection's `root` to `shipped:/` after `ShippedContent.MountAsync()`. To load shipped
  content into a persistent context once, use a seed. See [Shipped and Runtime Data](Shipped-And-Runtime-Data.md).

In a scene, a **DataSourceComponent** does the same.

## Connect a SQL database

```csharp
// connect: () => new NpgsqlConnection(cs), MySqlConnection, SqlConnection or SqliteConnection
// dialect: SqlDialect.PostgreSql, .MySql, .SqlServer or .Sqlite
var options = new ConnectionOptions { Timeout = TimeSpan.FromSeconds(30) };   // becomes DbCommand.CommandTimeout
options["version_field"] = "version";                                         // optimistic concurrency on write-back
var orders = dc.Sources.Register("orders", new SqlConnector(connect, dialect), new SourceOptions
{
    Mode = SourceMode.Synchronization, Dataset = "orders", Key = new[] { "id" }, AllowWrite = true, Connection = options
});
dc.Datasets.GetTable("orders").Patch(1L, new Dictionary<string, object> { ["qty"] = 5L });
await orders.PushChangesAsync();   // one database transaction; WriteConflictException if the row changed meanwhile
```

- **Modes**:
  - `Reference` queries the table in place. Filters (`=`, `<>`, `<`, `>`, `IN`, `IS NULL`,
    `AND`/`OR`/`NOT`) and limits run in the database; everything else runs locally with the same results.
  - `Import` copies the table.
  - `Synchronization` imports it and writes local inserts, updates and deletes back on
    `PushChangesAsync`, all or nothing.
- **Concurrency**: with `version_field` set (a numeric column, or a SQL Server `rowversion`), updates and
  deletes only apply if the row still has the version that was read. Deletes are checked too. After a push
  the local rows take the new versions, so the next edit does not raise a false conflict.
- **Generated columns** are never written: identity, computed, `GENERATED ALWAYS` and rowversion columns.
  New rows get their values from the database; refresh to see them.
- **Safe SQL**: every value is a parameter and every identifier is quoted for the dialect.
- **String filters** run in the database only where it compares like DataCore (ordinal, case-sensitive,
  no padding):
  - PostgreSQL: `text` and `varchar` only. `char(n)` pads, `citext` ignores case, and enums have no
    `= text` operator.
  - SQLite: with `COLLATE BINARY`, so `NOCASE` and `RTRIM` columns compare ordinally.
  - MySQL and SQL Server default to case-insensitive collations, so DataCore filters strings itself there.
- **Paging** is ordered by the primary key, or by every column when there is none, after the
  `cursor_field` if one is set. Pages never skip or repeat rows. `page_size` must be positive.
- **Timestamps without a time zone** (`timestamp`, `datetime`, `datetime2`) hold UTC wall-clock values.
  They are written and compared that way whatever the session time zone. MySQL connections run with
  `time_zone = '+00:00'` (`SqlDialect.SessionSetup`), so `TIMESTAMP` columns convert nothing.
- **Discovery** reads tables, columns, nullability, primary keys and foreign keys from
  `information_schema` (SQLite: `pragma_table_info`, `pragma_foreign_key_list`).
- **Types**: `SqlDialect.ColumnType(type)` gives the native column type for each DataCore type.
  - **Refused with `CapabilityNotSupportedException`, never converted silently**: types without a
    faithful counterpart (lists, structs, geometry; durations outside PostgreSQL; decimals in SQLite DDL).
  - **Unreadable native types** are refused by column name: arrays, PostGIS and other spatial types,
    `hstore`, `sql_variant`. Read other fields, or expose the column through a view that casts it.
  - **Text-like types**: PostgreSQL enums and `citext` read as String. JSON columns read as text with
    `SemanticType == "json"`.
  - **Decimals**: `DECIMAL(p,s)` columns refuse a value with more than `s` decimal places or more than
    `p − s` integer digits (`ConstraintViolationException`). The database would otherwise round or reject
    it. When reading, values with more digits than .NET's decimal (28–29) are rounded to the nearest
    decimal. Values beyond ±7.9e28 are refused with an error that names the column.
  - **SQLite** follows its type-affinity rules:
    - Any type name containing `INT` reads as Int64. `BOOL`/`BIT` read as Bool, `DATE` as Date,
      `DATETIME`/`TIMESTAMP` as Timestamp, `UUID` as Uuid, `DECIMAL`/`NUMERIC` as Decimal.
    - `CHAR`/`CLOB`/`TEXT` names read as String, `BLOB` as Binary, `REAL`/`FLOA`/`DOUB` as Float64.
    - Columns with no declared type, or another numeric-affinity name such as `NUM`, are typed from the
      values they store.
- **Cancellation** calls `DbCommand.Cancel` on the running statement.

### Which driver

The package ships no database driver: add one to your project.

| Database | Driver (NuGet) | Desktop, Android, iOS (IL2CPP) | WebGL |
| --- | --- | --- | --- |
| PostgreSQL | Npgsql | Yes | Use the Gateway |
| MySQL / MariaDB | MySqlConnector | Yes | Use the Gateway |
| SQL Server | Microsoft.Data.SqlClient | Windows and Linux desktop; on mobile prefer the Gateway | Use the Gateway |
| SQLite | Microsoft.Data.Sqlite (with a native SQLite for each platform) | Yes | Not available |

**IL2CPP notes**:
- Drivers are .NET Standard 2.0/2.1 assemblies. Put them under `Assets/Plugins` with their dependencies,
  and add a `link.xml` that preserves the driver assembly. The managed code stripper removes types the
  drivers only reach through reflection, for example type handlers and encoding providers.
- Avoid driver features that generate code at run time. Npgsql's dynamic JSON and record mapping is an
  example: AOT platforms cannot run it.
- Microsoft.Data.SqlClient loads native SNI libraries and parts of `System.Security`. Many Unity
  targets lack them.
- Mobile networks drop connections: keep commands short, set `ConnectionOptions.Timeout`, and make
  refreshes idempotent.

**Use the Gateway** (`GatewayConnector` against a `GatewayServer` next to the database) when:
- the platform cannot open raw sockets (WebGL), or the driver does not work there;
- you cannot ship database credentials to the client;
- the database sits behind a firewall;
- many clients would otherwise each hold a connection.

The Gateway runs whole plans at the source and checks every caller itself.

**Graph databases** (Neo4j, Neptune and others) are reached only through the Gateway. They have no
common ADO.NET-style API, their query languages (Cypher, Gremlin, SPARQL) do not map onto DataCore's
filter pushdown, and their drivers depend on runtime features that IL2CPP and WebGL builds lack. A
server-side adapter can translate a whole graph plan and return nodes and edges. The client then stays
driver-free.

## Query: builder, SQL or JSON

```csharp
var byRegion = Query.From("sales").GroupBy("region").Aggregate(Agg.Sum("amount", "total")).OrderBy("region");
var a = dc.Queries.Execute(byRegion.Plan);
var b = dc.Queries.ExecuteSql("SELECT region, SUM(amount) AS total FROM sales GROUP BY region ORDER BY region");
var c = dc.Queries.Execute(PlanNode.FromJson(JsonNode.Parse(byRegion.Plan.ToJsonText())));
Console.WriteLine(dc.Queries.Explain(byRegion.Plan));
var diagnosis = dc.Queries.Diagnose(byRegion.Plan);       // plan, per-operator timings, or the error and where
```

Large results:

- `dc.Queries.Stream(plan).Batches()` or `.ColumnBatches()` stream the result in chunks.
- `QueryOptions` sets limits such as `MaxResultRows` and `MaxScannedRows`.

Other entry points:

- **Graphs**: `Query.Neighbors(graph, start, direction, …)` and `Query.ShortestPath(…)`.
- **Spatial functions** (`st_within`, `st_distance`, …), **JSON paths**, **text search** and **vector
  similarity** are ordinary functions inside expressions.
- **Substrait**: `Substrait.ToSubstrait(dc, plan)`.

## React to changes

```csharp
var minKm = dc.Parameters.Create("min-km", 5.0);
var byCity = dc.Views.Define("by-city", Query.From("trips")
    .Where(new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("km"), new ParameterExpr("min-km")))
    .GroupBy("city").Aggregate(Agg.Sum("km", "total")).Plan);
using var sub = byCity.Subscribe(result => Console.WriteLine($"{result.Count} cities"));
minKm.Value = 1.0;

var picked = dc.Selections.Create("picked");
var pickedTrips = dc.Views.Define("picked-trips", Query.From("trips").WhereIn("id", picked).Plan);
picked.SetIds(2);
```

- Subscribers are called after each recompute. Pass `onMainThread: true` (`view.Subscribe(handler, onMainThread: true)`), or use
  **DataViewComponent**, which delivers on the main thread within the frame budget.
- Use `dc.Views.Batch()` to apply many changes and recompute once.
- `context.Changes.Subscribe` delivers raw change sets. Values are masked if the subscriber may not read them.

## Run operators, build dataflows

```csharp
dc.Operators.Register(new Doubler());                // your IDataOperator (see below)
var job = dc.Jobs.Run("double_values", new Dictionary<string, OperatorInput> { ["input"] = "m" },
    new Dictionary<string, object> { ["field"] = "v" });
job.Changed += j => Console.WriteLine($"{j.Status} {j.Progress:P0}");
var output = (await job.Task).Table("output");

// The same operator as a reactive dataflow step
var doubled = dc.Views.Define("doubled", new ComputeNode("double_values",
    new Dictionary<string, PlanNode> { ["input"] = new ScanNode("m") }, JsonNode.Parse("{\"field\":\"v\"}")));
```

Writing an operator:

```csharp
sealed class Doubler : OperatorBase
{
    public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
    {
        Name = "double_values", Domain = "example", Description = "Doubles a numeric field.",
        Inputs = new[] { new PortDescriptor("input", PortKind.Table) },
        Outputs = new[] { new PortDescriptor("output", PortKind.Table) },
        Parameters = new[] { new OperatorParameter("field", DataType.String, "Numeric field", true) }
    };

    // Needed to be used inside queries and views: the output schema before running.
    public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> inputs, IReadOnlyDictionary<string, object> p) => inputs["input"];

    protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
    {
        var t = c.Table("input");
        int i = t.Index(c.Param<string>("field"));
        var rows = t.Rows.Select(r => { var x = (object[])r.Clone(); if (x[i] != null) x[i] = TypeRules.ToDouble(x[i]) * 2; return x; }).ToList();
        return OperatorResult.Single("output", new RowSet(t.Schema, rows));
    }
}
```

Running options:

- `ExecutionOptions` sets the backend, memory budget, whether remote execution is allowed, and the seed.
- Operators on other processes or services plug in as `IOperatorExecutor` compute providers.

## Heavy compute on WebGL

In a WebGL player, C# runs as WebAssembly on the browser's main thread: there are no threads, and
managed code cannot move into a Web Worker. DataCore keeps heavy work from freezing frames in two ways.

**Sliced operators.** The heavy built-in operators — `pagerank`, `label_propagation`,
`betweenness_centrality`, `connected_components`, `kmeans`, `linear_regression`,
`logistic_regression`, `linear_program` (simplex), `resample`, `spatial_cluster` and `nearest` — are
written as a sequence of short steps. Where the platform has no threads, their jobs run on the frame
loop a few steps per frame, within `DataCoreFrameLoop.Budget` (2 ms by default). Nothing changes in
your code: `Progress`, `Changed` and `Cancel()` work as usual, and the results are identical to a run
in one go. `ExecutionOptions.Cooperative = true` asks for the same on other platforms (for example, to
keep a job on Unity's main thread).

Your own operators can do the same: derive from `SlicedOperatorBase` and yield `null` whenever
`c.Slicer` says the slice is used up (`Tick()` in tight loops, `Due` after bigger units of work):

```csharp
sealed class SlowSum : SlicedOperatorBase
{
    public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
    {
        Name = "slow_sum", Inputs = new[] { new PortDescriptor("input", PortKind.Table) },
        Outputs = new[] { new PortDescriptor("output", PortKind.Table) },
        Parameters = new[] { new OperatorParameter("field", DataType.String, required: true) }
    };

    protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
    {
        var t = c.Table("input");
        int i = t.Index(c.Param<string>("field"));
        double sum = 0;
        for (int r = 0; r < t.Count; r++)
        {
            if (t.Rows[r][i] != null) sum += TypeRules.ToDouble(t.Rows[r][i]);
            if (c.Slicer.Tick()) { c.Report((double)r / t.Count); yield return null; }   // the frame may end here
        }
        var schema = Schema.Builder().Add("sum", DataType.Float64).Build();
        yield return OperatorResult.Single("output", new RowSet(schema, new List<object[]> { new object[] { sum } }));
    }
}
```

`job.Slices` and `job.LongestSlice` show how a sliced job kept to the budget.

**Web Workers.** `WebWorkerExecutor` (Unity integration) runs operators written in JavaScript or
WebAssembly in Web Workers. Inputs and outputs travel as Arrow IPC, the reply completes the job's task
through a callback, a failure becomes an `OperatorException`, and cancelling a job terminates its
worker. The worker only gets copies, so the executor counts as isolated (untrusted operators may run
there).

```csharp
var workers = new WebWorkerExecutor();
workers.Define("DataCore.register('echo', function (inputs, params) { return { outputs: { output: inputs.input } }; });");
// or: workers.ImportScript("https://example.com/my-operators.js");
var dc = DataContext.Create(new DataContextOptions { Platform = ArrowWorkerExecutor.WithCompute(DataPlatform.Current, workers) });
workers.Declare(dc, new OperatorDescriptor
{
    Name = "echo", Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table) }
});
var job = dc.Jobs.Run("echo", new Dictionary<string, OperatorInput> { ["input"] = "orders" });
```

In a worker, a table input is a `Uint8Array` with an Arrow IPC stream (graphs: `{ nodes, edges, key }`),
and an operator returns `{ outputs: { port: arrowIpcBytes }, metrics: { … } }` or a promise of it.

**DuckDB-Wasm.** Queries can run in DuckDB-Wasm inside a worker. The package does not ship DuckDB:
point the executor at a build of `@duckdb/duckdb-wasm` (a CDN or your own server).
`DuckDbExecutionProvider` translates the query IR to DuckDB SQL (`DuckDbSql`), sends copies of the
scanned tables as Arrow, and returns the same rows, in the same order, as the managed engine.

```csharp
workers.UseDuckDb("https://cdn.jsdelivr.net/npm/@duckdb/duckdb-wasm@1.32.0/+esm");
var duck = new DuckDbExecutionProvider(dc, workers);
var rows = await duck.QueryAsync(Query.From("orders").GroupBy("customer").Aggregate(Agg.Sum("amount", "total")));
```

- Without threads a synchronous query cannot wait for a worker, so on WebGL use `QueryAsync`. On
  platforms with threads you can also `dc.Queries.RegisterProvider(duck)`, and the engine hands it
  every plan it can translate.
- Plans it cannot translate with the same meaning are refused with the reason (`duck.Compile(...)`)
  and stay in the managed engine: windows, set operations, timestamps, masked fields, and anything
  where DuckDB answers differently — ordering or comparing text with `<`/`>`, `min`/`max` of text
  (DuckDB orders UTF-8 bytes, .NET UTF-16 code units), `lower`, `upper` and `length` (case mapping,
  code points), `LIKE` with `_`, modulo of floats, and comparing integers with floats (DuckDB compares
  as `DOUBLE`). Text equality, grouping, `IN`, substring tests and `LIKE '%…%'` are translated.
  Floating-point sums can differ from the managed engine's compensated sums in the last digits.
- `ProviderConformance` holds the query corpus used to check a provider against the managed engine.

## What-if analysis in a workspace

```csharp
var ws = dc.Workspaces.Fork("raise");
ws.Checkpoint("before");
ws.Context.Datasets.GetTable("people").Patch(1, new Dictionary<string, object> { ["salary"] = 110m });
Console.WriteLine(ws.CompareToBase().Summary);
ws.Rollback("before");
```

- `ws.Publish(approve, options)` merges the workspace back. Conflicts are handled field by field, with
  policies.
- `ws.ComputeAsync(op, parameters)` runs an operator on the workspace's own data.
- `ws.SaveAsync()` saves the workspace.

## Save and move projects

```csharp
DataProject.Save(dc, "City.dcproject");              // a readable folder; DataProject.Open to load
byte[] archive = ProjectExchange.Pack(dc);           // one zip, e.g. to send to another device
using var elsewhere = ProjectExchange.Unpack(archive);
```

Projects keep their sources: connector, options, mode and credential key (never a secret: URL user info and
token-like options are left out and reported). **Opening a project never connects**: sources are registered
with their settings but do not read anything or use a credential until you connect them — a project you
received decides where a stored credential would be sent, so check it first. Data the project holds (imports)
is there right away; views over unconnected sources are defined once they connect. What cannot be restored
(no such connector here, e.g. `sql` without code registration) is reported and kept for the next save; the
overload without `problems` throws `ProjectRestoreException` instead:

```csharp
using var city = DataProject.Open("City.dcproject", fs, options, out var problems);
foreach (var p in problems) Console.WriteLine(p);    // e.g. "connection 'orders': connector 'sql': … needs a connection factory"
foreach (var s in city.Sources.All) Console.WriteLine($"{s.Name} → {s.Options.Connection["url"] ?? s.Options.Dataset}");
await city.Sources.ConnectAllAsync();                // explicit: connects, reads, uses credentials

// Version control and shipping: same content → same bytes; only what you choose.
DataProject.Save(dc, "City.dcproject", fileSystem: fs, options: new ProjectSaveOptions { Deterministic = true });
byte[] seed = ProjectExchange.Pack(dc, "seed", new ProjectSaveOptions
{
    Deterministic = true, Datasets = d => d.Name == "cities", IncludeWorkspaces = false, IncludeLineage = false
});
```

Connector types come from `context.Connectors`. `DataDefinitions.Apply` and `DataProject.Open` look there
first (then in `DataDefinitions.ConnectorFactories`); register a configured connector under the same name to
replace a built-in one, e.g. `dc.Connectors.Register("sql", () => new SqlConnector(factory, SqlDialect.PostgreSql))`.
`dc.Connectors.Describe(name).Options` lists the connection properties each type reads.

## Live data with streams

```csharp
var ticks = dc.Streams.Create("ticks", Schema.Builder().Add("sensor", DataType.String).Add("at", DataType.Timestamp).Add("v", DataType.Float64).Build(),
    new StreamOptions { EventTimeField = "at", Retention = TimeSpan.FromHours(1) });
ticks.TryAppend(new Dictionary<string, object> { ["sensor"] = "s1", ["at"] = DateTimeOffset.UtcNow, ["v"] = 1.5 });
ticks.Process();                                     // also runs by itself on the scheduler
```

Stream options:

- `KeyField`: keep only the latest state per key.
- `EventIdField`: de-duplicate events.
- `AllowedLateness`: how late an event may arrive.
- `MaxRows`: row limit.
- `Overflow`: backpressure, drop-oldest or coalesce.
- `PublishInterval`: how often results are published.

`StreamReplay.ReplayAsync` replays recorded history into a stream.

### Feed a stream from MQTT

DataCore has its own MQTT 3.1.1 client (QoS 0 and 1; no third-party library). Call
`dc.UseRuntimeConnectivity()` to install it, then connect a stream to a topic:

```csharp
dc.UseRuntimeConnectivity();                         // mqtt://, mqtts://, mqtt+ws://, mqtt+wss://
dc.Platform.Credentials.Set("plant-broker", password);   // the secret stays in the credential store

var temps = dc.Streams.Create("temps", Schema.Builder().Add("machine", DataType.String).Add("temp", DataType.Float64).Add("at", DataType.Timestamp).Build(),
    new StreamOptions { EventTimeField = "at", KeyField = "machine", Overflow = OverflowPolicy.DropOldest, Capacity = 5000 });
var feed = new StreamFeedOptions { Topic = "plant/+/temp", PublishTopic = "plant/setpoints", AllowPublish = true };
feed.Connection["endpoint"] = "mqtts://broker.example.com";
feed.Connection["client_id"] = "hmi-01";             // a stable id keeps a persistent session
feed.Connection["username"] = "hmi";
feed.Connection.CredentialKey = "plant-broker";
StreamFeed live = await temps.ConnectAsync(feed);

// Write-back: needs AllowPublish and the WriteBack permission; audited.
await live.PublishAsync(new Dictionary<string, object> { ["machine"] = "m1", ["temp"] = 65.0 });
```

- **Payloads**: each message is one JSON object or an array of them. Fields map to the stream's
  schema. The event-time field is the event's own time, and the key gives the latest state per key.
- **Overflow**: messages go through the stream's `Overflow` policy like local events. A broker cannot
  be slowed down, so under `Backpressure` a full buffer refuses messages. They are counted in
  `StreamFeed.Refused` and `Stats.Rejected`.
- **Connection**: the client sends a keep-alive ping on the platform scheduler (no threads of its own,
  so it works in WebGL). After a lost connection it reconnects with backoff. It subscribes again when
  the broker kept no session, and resends unacknowledged QoS 1 messages. A QoS 1 duplicate (DUP, same
  identifier, topic and payload) is acknowledged but delivered once.
- **Liveness**: a connection on which nothing arrives for 1.5 × keep-alive is treated as dead, even
  while the client is still sending. Writes time out (`WriteTimeout`), and so does a write-back
  (`ConnectionOptions.Timeout`, default 30 s), so nothing waits forever on a broker that is down.
- **Only current subscriptions are delivered.** A persistent session may still hold old filters or
  queued messages; those are acknowledged but not delivered. Subscribing or unsubscribing while
  offline is sent on the next connect.
- **Refused credentials** (CONNACK 4 or 5), a subscription refused after a reconnect (SUBACK 0x80) and
  configuration errors (a missing credential, a password without `username`) stop a subscription
  with state `Failed` instead of retrying. Refusals are reported as `AccessDeniedException` (`access_denied`).
- **One subscription per `client_id`**: a second live subscription on a connector with a fixed
  `client_id` is refused, because the two would take the broker session from each other. Use one
  connector, each with its own id, per subscription.
- **Properties**:
  - `client_id`, `clean_session`, `username`, `keep_alive` (seconds).
  - `qos` (subscribe, default 1), `publish_qos` (default 1), `retain`.
  - `will_topic`, `will_payload`, `will_qos`, `will_retain`.
  - `connect_timeout`, `retry_interval` (seconds).
  - `tls_server_name`; `tls_allow_untrusted` (tests only).
- **WebGL**: the browser has no TCP. Use `mqtt+wss://`. `DataContextBehaviour` installs the browser
  WebSocket (`UseBrowserWebSockets`), which also carries `ws://` and `wss://` message sources.
- **Without a stream**: `MqttTransport.CreateClient(endpoint, properties)` gives an `MqttClient` for
  direct publish and subscribe. The same topics also work as a `messages` source
  (`SourceMode.LiveSubscription`).

### OPC UA through the Gateway

The package has no OPC UA stack: OPC UA's security policies, certificates and binary encoding belong
on a server. Run a bridge next to a DataCore Gateway, using any OPC UA client library. Clients then
use only `GatewayConnector` and streams:

| OPC UA (bridge, server side) | DataCore (client) |
|---|---|
| Browse the address space → table `opcua_nodes` (`node_id` key, `browse_path`, `data_type`, `writable`, `value`, `source_timestamp`), served by `GatewayServer` | `GatewayConnector`: `DiscoverAsync`, queries with filters run at the gateway |
| Monitored items → one message per data change on `opcua/values/{node}`: `{node_id, value, status, source_timestamp}` | `DataStream` with `EventTimeField = "source_timestamp"`, `KeyField = "node_id"`, fed by `ConnectAsync` |
| Messages on `opcua/write` → OPC UA Write; the status code is published on `opcua/write-results` | `StreamFeed.PublishAsync` (needs `AllowPublish` and the WriteBack permission) |

- **Message transport**: the bridge publishes on whatever the gateway exposes. Clients connect with
  the matching endpoint (`mqtts://`, `mqtt+wss://` or `wss://`).
- **Authorization**: the bridge checks every write itself, using node access levels and its own
  policy. It reports refusals such as `BadNotWritable`, so client-side policy is never the only
  protection.
- **Example**: `DataCore.Tests~/Connectivity/OpcUaGatewayTests.cs` runs this with a simulated OPC UA
  server and proves browse, subscribe and write.

## Sync across devices

```csharp
var service = new SyncServer();                      // or new HttpSyncProvider(options, network)
dc.Sync.Track("people", service, new SyncOptions { Conflicts = ConflictPolicy.Merge });
SyncResult r = await dc.Sync.SyncAsync("people");    // Status "offline" when the service is unreachable
```

- Edits made offline are kept and sent later.
- An interrupted pull resumes where it stopped.
- Conflicts held under `ConflictPolicy.Reject` are listed by `dc.Sync.Conflicts(...)` and ended with
  `dc.Sync.Resolve(...)`.
- `dc.Sync.SyncArtifactsAsync` syncs artifacts.
- A workspace syncs through `ws.Context.Sync` under its own remote name.

## Secure data

```csharp
dc.Security.AddPolicy(new RolePolicy()
    .Grant("analyst", DataAction.Read)
    .Grant("hr", DataAction.Read).Grant("hr", DataAction.ReadSensitive)
    .GrantAll("application"));
using (dc.Security.As(new DataPrincipal("ana", new[] { "analyst" })))
{
    var rows = dc.Queries.Execute(Query.From("people").Plan);   // salary (a Sensitive field) is null for analysts
}
Console.WriteLine(dc.Security.AuditLog.Count);
```

- Mark fields with `FieldRoles.Sensitive`.
- Sign callers in with an `IIdentityProvider`: `dc.Security.SignIn(token)`.
- Require isolated execution for operators you don't trust: `dc.Security.RequireIsolationForUntrusted = true`.
- Give servers such as `GatewayServer`, `SyncServer` and `StorageServer` their own identity provider and
  policies.

## Profile and validate

```csharp
var profile = dc.Profiles.Get("people");             // ProfileOptions { SampleSize = n } for large data
dc.Validation.Add(ValidationRule.Range("people", "salary", min: 0m));
var report = dc.Validation.Run();                    // issues also land in the "_validation" table
```

## Give agents the same tools

`new AgentToolbox(dc, new AgentToolOptions { AllowMutation = true })` exposes 40 tools. Groups include:

- discovery and schema;
- query, validate and explain;
- operators and jobs;
- parameters and selections;
- data changes;
- workspaces;
- lineage, versions and artifacts.

`McpServer` serves them over MCP (stdio) and `HttpApiAdapter` over HTTP. Agents act as a principal like
anyone else, so policies, masking and audit apply to them too.

## Drive ECS entities from a view

Install `com.unity.entities` (1.0 or newer) and the optional `AroAro.DataCore.Entities` assembly compiles
(namespace `AroAro.DataCore.Ecs`). A sync keeps one entity per view row, identified by a key field:

```csharp
public struct Machine : IComponentData { public float Temperature; public int Line; }
public struct Hot : IComponentData { }   // a tag your systems query

var map = new EntityFieldMap<Machine>()
    .Float("temperature", (ref Machine m, float v) => m.Temperature = v)
    .Int("line", (ref Machine m, int v) => m.Line = v);
var hot = dc.Views.Define("hot", Query.From("machines").Where("temperature", CompareOp.Greater, 60.0).Plan);
var sync = new DataViewEntitySync<Machine>(world, dc, hot, "machine_id", map,
    new EntitySyncOptions { ExtraComponents = new[] { ComponentType.ReadWrite<Hot>() } });

var selection = dc.Selections.Create("picked");
var picked = new EntitySelectionSync<DataSelected>(sync, selection);

// each frame, on the main thread (or DataCoreEntitySyncSystem.Register(sync) then Register(picked)):
sync.Update();     // EntitySyncStats: Mode, Created, Updated, Destroyed, Elapsed
picked.Update();
```

- **Updates.** New rows create entities, removed rows (deleted, or filtered out) destroy them, and only
  rows whose component value changed are written. Entities are created and destroyed in batches; values
  are written through an `EntityCommandBuffer` played back once per full comparison or per change set.
  Extra components get default values (so do not add `LocalTransform` this way without setting it: its
  default scale is 0). An entity destroyed outside the sync, or stripped of the mapped component, is
  re-created when its row is next written or on the next full comparison.
- **Change sets or full comparison.** The sync follows a table's change sets, evaluating only the changed
  records, when the view scans one table (not a view, named query, source or graph) under filters,
  projections and computed fields that use only the row (no parameters, selections, subqueries,
  non-deterministic functions or qualified columns), and the key field is the table's single primary key
  or a unique field, passed through unchanged (`sync.FollowsChangeSets`). Any other view is compared with
  the entities by key on each new result (a duplicate key: the last row wins). Replacements, schema
  changes, version gaps and more than `MaxPendingChangeSets` waiting change sets fall back to a full
  comparison; a result older than what is already applied is never applied.
  `EntitySyncOptions.UseChangeSets = false` forces the full comparison.
- **Selections.** `EntitySelectionSync<TTag>` tags the entities of selected rows (graph selections: their
  node ids; predicate, range and composite selections are evaluated over the view's current rows). When
  your systems add or remove the tag, a point or empty selection becomes the tagged keys and a graph
  selection gets them as node ids, keeping its edge ids; ids without an entity stay selected. Predicate,
  range and composite selections are not converted into id lists: they stay as they are and the tags are
  put back to match them. The sync remembers what it wrote on each side, per entity, so its own changes
  are not read back and an entity re-created for a selected row is tagged again. If both sides changed
  between two updates, the selection wins.
- **`DataCoreEntitySyncSystem`** updates the syncs registered for its world each frame; a sync that throws
  is logged and the others still run; disposed syncs are refused and dropped; registrations end with the
  world and on domain reload.
- Disposing a sync ends its subscriptions and, by default, destroys its entities.

## Use the editor

**Window → DataCore → Studio** (or any tool under **Window → DataCore**). Pick a live context while
playing, open a project, open a storage file (a LiteDB file pulled from a device), or start a scratch
context. Contexts the editor opens (`EditorDataContexts.OpenScratch/OpenProject/OpenStorage`) survive
script reloads and editor restarts: they are snapshotted under `Library/DataCore`; a project folder changes
only when you save it.

**Project → Save** writes the context as a DataProject: datasets, saved queries, dataflows, schemas and
connections (sources with their credential keys; secrets never). Tick *Deterministic* for version control.
**Project → Export definitions** writes a JSON file (no data) that the runtime loads with
`DataDefinitions.Parse(json).Apply(context)`.

**Connections** lists every connector type registered in the context (`context.Connectors`) and builds the
form from its option descriptors. Test, Discover, Preview, Register, Refresh and Connect run in the background
with progress and Cancel; the editor never waits on the network. Opened projects and reloaded contexts never
connect by themselves: **Connect sources** does it when you choose. A secret typed there goes to the platform's credential
store — in the editor `EditorCredentialStore` (this user's EditorPrefs, per project, not encrypted), so it
survives reloads and never lands in `Assets/` or `ProjectSettings/`. In Play mode, what the running app sets
stays in memory. In CI or on a server, `new EnvironmentCredentialStore()`
reads key `orders-api` from `DATACORE_SECRET_ORDERS_API`.

**Data that ships with the app** is covered in [Shipped and Runtime Data](Shipped-And-Runtime-Data.md):

- the data file importer and `DataAsset`;
- the `DataContextBehaviour` Content list with its Inspector (checks for a build target, Open in Studio);
- Project Settings → DataCore, the build hook and `DataContentCli`.

A project folder saved under `Assets/` is not shipped by itself. Pack it, or declare it as content on
`shipped:/…`, so the build places it in StreamingAssets.

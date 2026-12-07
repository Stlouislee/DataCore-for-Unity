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

In a scene, a **DataSourceComponent** does the same.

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
- Plans it cannot translate with the same meaning (windows, set operations, timestamps, masked fields,
  functions whose semantics differ, …) are refused with the reason (`duck.Compile(...)`) and stay in
  the managed engine. Floating-point sums can differ from the managed engine's compensated sums in the
  last digits.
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

## Use the editor

**Window → DataCore → Studio** (or any tool under **Window → DataCore**). Pick a live context while
playing, open a project, or start a scratch context. Saved queries, dataflows, schemas and connections
end up in the project. **Project → Export definitions** writes a JSON file that the runtime loads with
`DataDefinitions.Parse(json).Apply(context)`.

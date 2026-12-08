# AroAro DataCore (Unity Package)

[![GitHub](https://img.shields.io/badge/GitHub-Repository-blue)](https://github.com/Stlouislee/DataCore-for-Unity)

A **cross-platform, multi-model, reactive data application runtime for Unity**.

Besides each app's own logic and visuals, a data app needs the same plumbing every time: getting data,
organizing it, querying and computing, keeping state, linking views and selections, persistence, and
integration with services and AI agents. DataCore provides that plumbing, so each app doesn't build its
own data system. It works the same in the Unity editor, in players on desktop, mobile, XR and WebGL, and
in plain .NET (servers, tools, tests).

## What it gives you

| Area | What you get |
| --- | --- |
| Data | Tables and graphs with typed schemas (keys, constraints, units, roles); time series, spatial (GeoJSON, CRS), JSON documents, vectors, tensors, assets; transactions and versions |
| Sources | Files (CSV, TSV, JSON, JSONL, GeoJSON, GraphML, Excel, Arrow IPC, Parquet), HTTP APIs, SQL databases (PostgreSQL, MySQL, SQL Server, SQLite), MQTT 3.1.1 (also over WebSocket on WebGL), a DataCore gateway (e.g. for OPC UA), message streams; import, reference, cached, scheduled, live and write-back modes |
| Queries | A serializable query IR (filter, join, aggregate, window, pivot, graph traversal, spatial and text functions…) built from C#, SQL or JSON; validated, explained, profiled, pushed down to sources; Substrait export/import. A columnar engine (typed column chunks) runs them, spilling sorts, group-bys and joins to disk past a memory budget; DuckDB-Wasm can run them on WebGL |
| Computation | Operators with typed inputs and outputs (statistics, ML, time series, spatial, graph, optimization, simulation) run as jobs with progress, cancellation and provenance; extensible. Without threads (WebGL) heavy operators run in frame-budgeted slices or in Web Workers |
| Reactivity | Parameters, selections and views form a dependency graph: change data, a parameter or a selection and the dependent views update (incrementally where possible); linked views by stable entity identity |
| Analysis | Workspaces (fork, checkpoint, compare, merge), sessions, portable DataProjects, version pins, lineage, artifacts; data profiles and validation |
| Unity | Components for contexts, views, bindings (transform, material, visibility…), selections, parameters, sources, streams, operators, workspaces; UI Toolkit data sources; optional ECS integration (views → entities, selections ↔ tag components) when `com.unity.entities` is installed |
| Sharing | Cross-device sync (offline, delta, resumable, conflict rules), remote and browser storage, project exchange between platforms |
| Security | Principals, role policies, masked sensitive fields, audit log, controlled export and write-back, isolated execution for untrusted operators |
| Agents | The same operations as tools for AI agents: in C#, over MCP, or over HTTP |
| Editor | DataCore Studio: explorer, connection manager, schema designer, inspectors, profiler, query builder and debugger, dataflow designer, workspace manager, runtime monitor, platform validator, project manager |

## Installation

### Method 1: Git URL (Recommended)

In Unity: **Window → Package Manager → + → Add package from git URL...** and enter:

```
https://github.com/Stlouislee/DataCore-for-Unity.git
```

### Method 2: Manifest.json

Add to your `Packages/manifest.json`:

```json
{
  "dependencies": {
    "com.aroaro.datacore": "https://github.com/Stlouislee/DataCore-for-Unity.git"
  }
}
```

### Requirements

- Unity 2021.3 or newer (tested on Unity 6000.4).
- The package depends on the built-in `com.unity.modules.unitywebrequest` module, which Unity adds for you.
- UI Toolkit data sources are compiled when `com.unity.modules.uielements` is present (Unity 2023.2 or newer).

### Bundled libraries

Precompiled DLLs in `Runtime/Plugins` are available as soon as the package is installed:

- **LiteDB.dll**: the embedded database storage provider.
- **Microsoft.Data.Analysis.dll**: DataFrame interop.
- **Apache.Arrow.dll**: Arrow IPC files.
- **Microsoft.ML.DataView.dll**, **System.Collections.Immutable.dll**: needed by the two above.

Don't delete the transitive ones. Missing them fails at runtime with a `TypeLoadException`, not at
compile time.

## Quick start

```csharp
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Workspaces;

using var dc = DataContext.Create();

// 1. Data with a schema
var trips = dc.Datasets.CreateTable("trips", Schema.Builder()
    .Key("id", DataType.Int32)
    .Add("city", DataType.String)
    .Add("km", DataType.Float64)
    .Build());
trips.Insert(new Dictionary<string, object> { ["id"] = 1, ["city"] = "Oslo", ["km"] = 12.5 });
trips.Insert(new Dictionary<string, object> { ["id"] = 2, ["city"] = "Rome", ["km"] = 3.0 });

// 2. Queries are data (IR): run, explain, save, send to an agent
var longTrips = Query.From("trips").Where("km", CompareOp.Greater, 5.0).OrderBy("id");
QueryResult rows = dc.Queries.Execute(longTrips.Plan);
string json = longTrips.Plan.ToJsonText();

// 3. Reactive views follow data, parameters and selections
var minKm = dc.Parameters.Create("min-km", 5.0);
var byCity = dc.Views.Define("by-city", Query.From("trips")
    .Where(new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("km"), new ParameterExpr("min-km")))
    .GroupBy("city").Aggregate(Agg.Sum("km", "total")).Plan);
using var sub = byCity.Subscribe(result => Console.WriteLine($"{result.Count} cities"));
minKm.Value = 1.0;                                   // the view recomputes; subscribers are told

var picked = dc.Selections.Create("picked");
var pickedTrips = dc.Views.Define("picked-trips", Query.From("trips").WhereIn("id", picked).Plan);
picked.SetIds(2);                                    // linked views follow the selection

// 4. Operators run as jobs (progress, cancellation, provenance)
var stats = await dc.Jobs.Run("describe", new Dictionary<string, OperatorInput> { ["input"] = "trips" }).Task;

// 5. What-if analysis in a workspace, without touching the original
var whatIf = dc.Workspaces.Fork("what-if");
whatIf.Context.Datasets.GetTable("trips").Patch(1, new Dictionary<string, object> { ["km"] = 99.0 });
Console.WriteLine(whatIf.CompareToBase().Summary);

// 6. Save everything as a portable project
DataProject.Save(dc, "City.dcproject");
```

This exact code runs in the test suite (`DataCore.Tests~/Docs/ReadmeSnippetTests.cs`).

### In a scene

Add a **DataContextBehaviour** with Scene, Application or Component scope, then build on it:

- **DataSourceComponent** connects a file, API or database.
- **DataViewComponent** keeps a query's result current, with UnityEvents for results and row counts.
- **DataPropertyBinding** and **DataEntityBinding** map fields to transforms, materials and visibility.
- **DataSelectionBinding** and **DataParameterBinding** connect UI to selections and parameters.
- **DataStreamComponent** and **DataOperatorComponent** handle live data and computation.

Components find the nearest context up the hierarchy, and none of them is required: everything is also
available from C#.

### Agents

```csharp
var tools = new AgentToolbox(dc);                    // list_datasets, get_schema, execute_query, run_operator, set_selection, … (40 tools)
var result = tools.Invoke("list_datasets", JsonNode.Object());
```

`McpServer` and `HttpApiAdapter` (in `Runtime/AgentAdapters`, opt-in) expose the same tools over MCP and
HTTP. `AgentToolOptions` decides what agents may do; changing data is off by default. On top of that,
the context's security policies apply to agents as to anyone else.

### Editor

**Window → DataCore → Studio** opens the editor tools on a live context (play mode) or a project opened in
the editor. Every tool has a programmatic API, for example `DataBrowser`, `DataDefinitions`,
`PlatformValidator`, `context.Queries.Diagnose` and `context.Diagnostics.Snapshot()`. Queries, schemas,
dataflows and connections authored in the Studio load at runtime through `DataProject.Open` or
`DataDefinitions.Apply`.

## Documentation

| Document | Contents |
| --- | --- |
| [Wiki: Home](Documentation~/wiki/Home.md) | Guides: concepts, usage, shipped and runtime data, API map, examples, performance, troubleshooting |
| [Architecture](Documentation~/Architecture.md) | Modules, execution model, platform matrix, security boundaries, what DataCore does not own |
| [Target spec](Documentation~/target/SPEC.md) and [checklist](Documentation~/target/CHECKLIST.md) | The full product design and the item-by-item acceptance record, with the tests that prove each item |
| [CHANGELOG](CHANGELOG.md) | Changes per version, including migration notes |

## Migrating from the 0.11 API

`DataCoreStore`, `IDataStore`, `ITabularDataset`, `IGraphDataset` and `DataCoreEventManager` still work but
have been obsolete since 0.12.0. Use `DataContext` (`context.Datasets`, `context.Queries`,
`context.Changes`) instead. Existing fluent queries can be moved onto the new engine with
`table.AsTabularQuery()` and `graph.AsGraphQuery()`. See the 0.12.0 migration notes in the CHANGELOG.

## Testing

- **Headless:** `DOTNET_ROLL_FORWARD=Major dotnet test DataCore.Tests~/DataCore.Tests.csproj -c Release`.
- **Unity:** `Tools~/unity-test.sh PlayMode` and `Tools~/unity-test.sh EditMode`.

## License

See [LICENSE.md](LICENSE.md).

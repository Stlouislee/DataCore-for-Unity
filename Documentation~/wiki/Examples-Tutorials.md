# Examples & Tutorials

Every example here is a test you can read, run and copy from.

## Tutorial: a city traffic app (SPEC §22)

`DataCore.Tests~/Connectivity/CityTrafficExampleTests.cs` builds the app the spec describes:

1. **Sources.** Roads, live traffic and incidents are registered as sources (connectors fed with sample data).
2. **Interaction state.** The `time-range` parameter and the `selected-roads` selection hold what the user picked.
3. **Views:**
   - `current-traffic`: the traffic in the time range, joined to roads;
   - `congestion`: computed from it by an operator (`trafficView.Compute(...)`);
   - `selected-incidents`: follows the selection.
4. **Subscriptions.** The road visuals, the congestion chart and the incident panel each subscribe to a view.
5. **Interaction.** Selecting roads updates the linked incident view. Moving the time range recomputes
   traffic and congestion, and nothing else.
6. **What-if.** `dc.Workspaces.Fork("current-city")` creates a workspace. `ComputeAsync("TrafficSimulation",
   new { ClosedRoad = "road-001" })` runs a simulation in it, and `SaveAsync()` saves it, without
   touching the live data.

Run it with:

```
DOTNET_ROLL_FORWARD=Major dotnet test DataCore.Tests~/DataCore.Tests.csproj -c Release --filter CityTrafficExample
```

## Scenarios (SPEC §22 table)

`DataCore.Tests~/Scenarios/ScenarioTests.cs` has one end-to-end test per application type:

| Scenario | Shows |
| --- | --- |
| Business analytics | A file source joined with a table, metrics, drill-down, CSV export through the agent tools |
| Industrial digital twin | A plant graph, machine state, a telemetry stream, history replay |
| Financial risk | Exact decimals, a guarantee network, stress scenarios in a workspace, report lineage |
| Scientific research | Tensors, a parameterized pipeline of views and k-means, reproducible runs |
| Geographic | `st_within`, EPSG:4326 to 3857, entity locations, grid aggregation |
| Education | A slider parameter driving an experiment view, a record of the learner's selections |
| Simulation | Checkpoints, SIR scenarios as a job, scenario comparison, rollback |
| AI data app | Agent discovery and queries, an agent-created workspace, an agent's selection driving the user's view |
| Mobile | A local copy, offline queries, incremental sync |
| Immersive analytics | Spatial brushing, entity selection, linked table and chart views |

## Smaller examples, by topic

| Topic | Test file |
| --- | --- |
| The README quick start, and every recipe in the Usage Guides | `Docs/ReadmeSnippetTests.cs`, `Docs/WikiSnippetTests.cs` |
| Queries (joins, windows, graph traversal, SQL) | `Plan/QueryTests.cs` |
| Reactive views, incremental updates, selections | `Reactive/*` |
| Operators and jobs | `Compute/*` |
| Connectors, write-back, Parquet | `Connectivity/*` |
| Spatial, documents, tensors, entities, profiles, validation | `Models/*` |
| Workspaces, projects, lineage | `Workspaces/*` |
| Sync, security | `Sync/SyncTests.cs`, `Security/*` |
| Third-party extensions; cross-platform projects | `Acceptance/AcceptanceTests.cs` |
| Unity components (PlayMode); editor tools (EditMode) | `Tests/Runtime/*`, `Tests/Editor/*` |

## Sample data

`context.Samples` lists the built-in sample datasets (`anscombe`, `sensor-network`) and others you register,
and `context.Samples.Load(name)` loads one into a context.

The California Housing CSV (304 KB) is not part of the package's runtime files any more, so it is not in your
builds. To use it, import the **California Housing** sample (**Package Manager → Aroaro DataCore → Samples**,
from `Samples~/CaliforniaHousing`). It lands in a `Resources` folder, where `CaliforniaHousingDataset` loads it on
demand. You can also pass your own copy with `CaliforniaHousingDataset.UseCsv`. Without either it uses a 10-row
fallback and logs a warning.

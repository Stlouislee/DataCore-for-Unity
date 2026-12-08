# AroAro DataCore for Unity

DataCore is a **cross-platform, multi-model, reactive data application runtime for Unity**. It handles
getting, organizing, querying, computing, linking, persisting and sharing data, so a Unity app only has
to add its own logic, visuals and interaction.

It runs the same way in the editor, in players (desktop, mobile, XR, WebGL) and in plain .NET (tools,
servers, tests).

## Pages

| Page | Read it for |
| --- | --- |
| [Installation](Installation.md) | Adding the package, requirements, bundled libraries, the first context in a scene |
| [Core Concepts](Core-Concepts.md) | Contexts, datasets and schemas, the query IR, views, parameters, selections, operators, workspaces, projects, sources, security and sync, and how they fit together |
| [Usage Guides](Usage-Guides.md) | Task recipes: import and connect data, query, react to changes, compute, analyse in workspaces, stream, sync, secure, profile and validate, use agents and the editor |
| [Shipped and Runtime Data](Shipped-And-Runtime-Data.md) | Data that ships with the build and data the app gets at run time: mounts, shipped content per platform, manifests, seeds where the user's data wins, content plans, checks and secrets, the build hook and CLI, snapshots, signed updates; code-only, editor-first and CI workflows |
| [API Reference](API-Reference.md) | Where each type lives and its main members |
| [Examples & Tutorials](Examples-Tutorials.md) | The city-traffic walkthrough and runnable scenario examples |
| [Performance](Performance-Optimization.md) | Pushdown, indexes, streaming, column batches, incremental views, frame budget, measured figures |
| [Troubleshooting](Troubleshooting.md) | Error codes and what to do about them |

For the design itself, see [Architecture](../Architecture.md) (modules, platform matrix, security
boundaries, what DataCore leaves to apps) and the [target spec](../target/SPEC.md) with its
[acceptance checklist](../target/CHECKLIST.md).

## Thirty seconds of code

```csharp
using var dc = DataContext.Create();
dc.Sources.Register("sales", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "sales.csv", Key = new[] { "id" } });

var region = dc.Selections.Create("region");
var totals = dc.Views.Define("totals", Query.From("sales").WhereIn("region", region)
    .GroupBy("region").Aggregate(Agg.Sum("amount", "total")).Plan);

totals.Subscribe(result => chart.Show(result));      // updates when the data or the selection changes
region.SetIds("North");
```

The code in these pages runs as tests: see `DataCore.Tests~/Docs/`.

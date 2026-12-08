# Core Concepts

## DataContext

A `DataContext` is one isolated data environment: datasets, queries, views, parameters, selections,
sources, streams, jobs, workspaces, security and sync. An app can run several side by side; each
workspace is a context too. Create it with `DataContext.Create(options)`:

- `Storage`: in-memory (default), `FileStorageProvider`, `LiteDbStorageProvider`, `RemoteStorageProvider`,
  `BrowserStorageProvider`, or your own `IStorageProvider`.
- `Platform`: scheduler, file system, network, compute backends and credentials. The Unity host provides
  one for each platform.

`DataContext.Live` lists the open contexts; monitors and the editor attach to them.

## Datasets, schemas and values

- **Tables** (`DataTable`) and **graphs** (`DataGraph`: typed nodes; edges with ids, types and properties,
  multi-edges allowed) live in `context.Datasets`.
- A **Schema** declares fields and their properties:
  - type;
  - nullability, primary key (repeat `Key(...)` for a composite key), unique and indexed;
  - unit, CRS, semantic type and description;
  - roles: event time, entity id, measure, dimension, geometry, sensitive;
  - foreign keys.
- **Types**:
  - booleans, integers, floats and exact decimals;
  - strings and categoricals;
  - dates, times, timestamps and durations;
  - UUIDs and entity ids;
  - coordinates and geometries;
  - binary data and blob references;
  - lists, maps and structs;
  - tensors.

  Values are normalized on write, so `1` and `1L` mean the same thing.
- **Writes**: `Insert`, `Upsert`, `Patch`, `Delete`, `Replace` and their batch forms, in transactions
  (`context.BeginTransaction()`) across datasets. Every commit raises the dataset's **version** and emits
  a change set on `context.Changes`.
- **Data models** are readings of tables: time series, spatial, document, tensor and asset.
  `context.Entity(type, id)` gathers one entity's attributes, graph neighbours, history and locations
  across datasets through identity mappings (`context.Identity`).

## Queries are data

A query is a tree of plan nodes (the **IR**):

- scan, filter, project, extend, aggregate, sort, limit and distinct;
- join (inner, left, right, full, semi, anti) and set operations;
- window, pivot, unpivot, sample and explode;
- graph neighbours, shortest path and pattern matching;
- operator steps (`ComputeNode`).

You can build one in three ways:

- the fluent C# builder: `Query.From("t").Where(...).GroupBy(...)…`;
- SQL: `context.Queries.ParseSql`;
- JSON: `PlanNode.FromJson`.

The same IR is also what the editor's Query Builder and the agent tools produce. It can be:

- **validated**: `context.Queries.Validate`;
- **explained**: `Explain`;
- **run**: `Execute`, `ExecuteAsync` or `Stream` (batches, typed column batches);
- **diagnosed**: `Diagnose`, which returns the plan, per-operator timings and errors with their path;
- **saved**: `SaveNamed`;
- **sent elsewhere**: as JSON, or as Substrait (`Substrait.ToSubstrait`).

Filters and limits are pushed down to sources and indexes when they mean the same thing there.

## Reactivity: parameters, selections, views

- **Parameters** (`context.Parameters`) are typed, constrained values: thresholds, time ranges, choices.
- **Selections** (`context.Selections`) hold what the user picked. A selection can be:
  - points (ids);
  - ranges;
  - predicates;
  - graph nodes and edges;
  - spatial areas;
  - compositions of other selections.

  Each change remembers its source.
- **Views** (`context.Views.Define(name, plan, policy)`) are named query results that stay current:
  - They depend on datasets, other views, parameters and selections.
  - A change marks dependants stale; they recompute once, incrementally for appends where possible.
  - A result from older inputs never overwrites a newer one.
  - Refresh policies: auto, manual, on demand, every interval.

DataCore is a continuously running dependency graph, not a script that re-runs from the top.

## Operators and jobs

An operator (`IDataOperator`, or `OperatorBase` to start from) has a descriptor with these parts:

- typed input and output ports (tables, graphs, scalars, tensors);
- typed parameters;
- backends (managed, GPU, remote);
- cost;
- determinism;
- side effects.

There are 33 built-ins, covering statistics, data processing, machine learning, time series, spatial,
documents, cross-model links, graph algorithms, optimization and simulation. `context.Operators.List()`
lists them.

- **As jobs**, operators run with progress, cancellation, memory budgets, backend choice and recorded
  provenance (`context.Jobs.Run`).
- **Inside queries and views**, they run as `ComputeNode` steps, which is how dataflows are built.

## Workspaces, sessions, projects

- **Workspaces** (`context.Workspaces.Fork/Create`) are isolated copies for what-if analysis:
  - checkpoint, rollback, compare to base, and publish (merge back, with conflict rules);
  - they share the base's security.
- **Sessions** are runtime-only working state.
- **DataProjects** (`DataProject.Save/Open`, `.dcproject`) save everything durable in a readable folder:
  schemas, data, queries, dataflows, parameters, selections, sources (without secrets), workspaces,
  version pins, lineage and artifacts.

  The format is version 2, and format-1 projects open. Opening a project never connects its sources: they are
  registered detached until `context.Sources.ConnectAllAsync()`.

  `ProjectExchange.Pack/Unpack` moves a project as one zip between devices and platforms.
- **Shipped content and seeds**: `shipped:/…` locations, `ShippedContent.MountAsync`, `DataSeed.ApplyAsync` and
  `DataContentPlan` put data from the build into a context, without overwriting the user's data. See
  [Shipped and Runtime Data](Shipped-And-Runtime-Data.md).

## Sources and streams

- **Sources** (`context.Sources.Register(name, connector, options)`) connect files, HTTP APIs, SQL
  databases or a DataCore gateway. Each source uses one mode:
  - `Import`;
  - `Reference` (queried in place);
  - `CachedReference`;
  - `ScheduledRefresh`;
  - `LiveSubscription`;
  - `Synchronization` (local edits written back only by `PushChangesAsync`, with permission).

  Connectors declare their capabilities: paging, pushdown, incremental reads, subscriptions, writes.
- **Streams** (`context.Streams.Create`) take events into a table with:
  - event, processing and presentation time;
  - de-duplication;
  - lateness;
  - retention and row limits;
  - overflow policies.

## Quality and provenance

- **Profiles** (`context.Profiles.Get`): per-field statistics and graph statistics, exact or sampled,
  cached per version.
- **Validation** (`context.Validation`): schema checks, foreign keys, rules (range, pattern, allowed
  values, unique, expressions), unit and CRS consistency. Issues are written to a queryable table.
- **Lineage** (`context.Lineage`): which datasets and versions, query, operator, parameters, seed and
  environment produced each result. **Versions** can be pinned, and **artifacts** saved.

## Security and sync

- **Security** (`context.Security`) has these parts:
  - principals and identity providers;
  - role policies over datasets, fields, operations, write-back and workspaces;
  - sensitive fields, masked for readers who lack the right;
  - an audit log;
  - isolated execution for untrusted operators.

  The client is never the trust boundary for shared data: services authorize every request themselves.
  See [Architecture §6](../Architecture.md).
- **Sync** (`context.Sync`) connects datasets to any `ISyncProvider`:
  - offline edits;
  - delta and resumable transfer;
  - conflict detection, resolved by reject, merge, local-wins, remote-wins or custom rules;
  - partial sync of datasets, workspaces and artifacts.

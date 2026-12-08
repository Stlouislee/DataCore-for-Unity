# DataCore architecture, platforms and security

This is the reference for how DataCore is put together, what it guarantees on each platform, where its
security boundaries are, and what it deliberately leaves to applications. The full target is
`Documentation~/target/SPEC.md`; progress is tracked item by item in `Documentation~/target/CHECKLIST.md`.

## 1. What a Data App gets from DataCore (SPEC §1)

| Data App capability | Where it lives | Entry point |
| --- | --- | --- |
| Understand and access data | Catalog, Metadata, Profiling, Connectors | `context.Catalog`, `context.Sources`, `context.Profiles` |
| Map data to an interactive environment | Unity components and bindings | `DataContextBehaviour`, `DataPropertyBinding`, `IDataBindingAdapter` |
| Query and compute continuously as users act | Query IR, operators, reactive views | `context.Queries`, `context.Jobs`, `context.Views` |
| Change data, create datasets and analysis scenarios | Datasets, transactions, workspaces | `context.Datasets`, `context.Workspaces` |
| React to external change | Live sources, streams | `SourceMode.LiveSubscription`, `context.Streams` |
| Save, restore, share and exchange results | Projects, artifacts, sync | `DataProject`, `ProjectExchange`, `context.Sync` |
| Offer data operations to people, components and agents | Agent tools, MCP, HTTP | `AgentToolbox`, `McpServer`, `HttpApiAdapter` |

## 2. Execution model (SPEC §2)

DataCore keeps a **continuously running reactive dependency graph** (Shiny-style), not a script that
re-runs from the top (Streamlit-style). Views declare what they read (datasets, other views, parameters,
selections). A change marks only the dependent views stale. Each view recomputes once, lazily or on its
refresh policy, and increments where it can. A result computed from older inputs never replaces a newer
one: results carry the global `DataStamp`.

## 3. API first (SPEC §3)

Every module is usable from plain C#: no scene, component or DataCore UI is required. `DataContext.Create()`
works in tests, command-line tools and servers. The Unity components and the Editor studio are layers over
the same public API. Each editor tool's operations are also an API: `DataBrowser`, `DataDefinitions`,
`SchemaDesign`, `PlatformValidator`, `context.Queries.Diagnose`, `context.Diagnostics.Snapshot()`,
`context.Sources.TestAsync/DiscoverAsync/PreviewSchemaAsync` and `DataProject`/`ProjectExchange`.

**Observability.** `context.Diagnostics.Snapshot()` gives subscriptions, views (state, rows, computes, time,
cached bytes), jobs, sources and streams, updates per minute per dataset, memory estimates, query timings
(p50/p95/max, slowest) and recent structured events. `ToJson()` returns all of it as structured data.
`DataContext.Live` lists open contexts.

## 4. Modules and dependencies (SPEC §21)

| Logical module | Namespace / folder |
| --- | --- |
| Core: types, schema, identity, dataset, snapshot, change set | `AroAro.DataCore.Model` (`Runtime/Core/Model`) |
| Models: tabular, graph, temporal, spatial, document, tensor, asset | `Model`, `Models`, `Streaming` |
| Catalog, metadata, profiling, validation, provenance | `Model` (catalog), `Quality`, `Provenance` |
| Query: expressions, logical plan, optimizer, execution (columnar chunks, spill to disk) | `Plan` |
| Computation: operators, algorithms, registry, jobs | `Compute`, `Algorithms` (legacy) |
| Reactive: views, parameters, dependency tracking, frame scheduling | `Reactive` |
| Interaction: selection, entity mapping, cross filter | `Reactive` (selections), `Model` (identity), `Models.CrossModel` |
| Streaming, workspace, session, project, versioning | `Streaming`, `Workspaces`, `Provenance` |
| Synchronization | `Sync` |
| Security | `Security` |
| Providers: connectors, storage, compute, transport, serialization | `Connectivity`, `Model` (storage), `Platform`, `Serialization`; LiteDB in `Runtime/LiteDb` |
| Platform: managed, desktop, mobile, web | `Platform`, `Runtime/Composition` (managed I/O), `Runtime/Unity/Platform` |
| Unity: components, binding, lifecycle, native collections | `Runtime/Unity` |
| ECS integration (optional; compiles only with `com.unity.entities`) | `Runtime/Entities` (`AroAro.DataCore.Ecs`) |
| Integration: agent, MCP, HTTP | `Agent` (Core), `Runtime/AgentAdapters` |
| Editor | `Editor` (DataCore Studio) |
| Tests | `DataCore.Tests~` (headless), `Tests/Runtime` (PlayMode), `Tests/Editor` (EditMode) |

Dependencies point inward: Editor, Unity integration and agent adapters use the runtime, and the runtime
uses the Core contracts. Storage, compute and connector providers implement those contracts. Architecture
tests enforce this:

- Core references no engine, LiteDB or AI SDK.
- Core's IL avoids threads, raw file and network I/O, and reflection.
- Providers do not reference Unity.

Every storage provider (in-memory, file, LiteDB, remote) passes the same contract test suite.

## 5. Platforms (SPEC §17)

The API and data semantics are the same everywhere; implementations are swapped per platform. The
`PlatformValidator` lists what a context uses that a target cannot run, and what to use instead. Errors
are reported as `CapabilityNotSupportedException` (code `capability_not_supported`) when the capability is
first needed, never as a silent change of behaviour.

| Capability | Desktop | Mobile / native XR | WebGL |
| --- | --- | --- | --- |
| Data models, queries, reactive views | local | local | local |
| Async work | thread pool | thread pool (per device) | cooperative, frame-budgeted (`DataCoreFrameLoop`), or remote |
| Persistence | `FileStorageProvider`, LiteDB | app sandbox (`Application.persistentDataPath`) | `BrowserStorageProvider` (IndexedDB, flushed per commit); `InMemoryFileSystem` |
| HTTP | `UnityWebRequestTransport` / `HttpClientTransport` | `UnityWebRequestTransport` | `UnityWebRequestTransport` (CORS and the browser's rules apply) |
| Raw protocols (SQL drivers, MQTT over TCP, SSE via sockets) | yes | yes | through a DataCore gateway (`GatewayConnector`, `GatewayServer`) |
| WebSocket, MQTT over WebSocket | yes | yes | the browser's WebSocket (`UseBrowserWebSockets`) |
| Heavy operators | local or remote | local or remote | frame-sliced (`ISlicedOperator`), Web Workers (`WebWorkerExecutor`), or remote (`IOperatorExecutor`) |
| Query execution | managed (columnar) | managed (columnar) | managed (columnar), or DuckDB-Wasm in a worker (`DuckDbExecutionProvider`) |
| GPU compute | compute providers declaring `gpu` | the same | where the browser exposes it |
| Projects | `DataProject.Save/Open`, `ProjectExchange.Pack/Unpack` | the same | `ProjectExchange` (in memory) |

Choosing a backend takes into account the platform, the operator's backends, the memory budget and
whether remote execution is allowed (`ExecutionOptions`). When no backend fits, the run fails with a
diagnosis.

## 6. Security boundaries (SPEC §19)

- **Who and what.** `context.Security` knows the acting principal (`As`, `SignIn` with an
  `IIdentityProvider`). `IPolicyProvider`s decide reads, sensitive-field reads, writes, creates, drops,
  exports, operator runs, write-backs and workspace management. With no policy everything is allowed. With
  policies, every one of them must allow the action.
- **Sensitive fields** (`FieldRoles.Sensitive`) are masked (null) for callers who may not read them. Filters
  and aggregates see the masked values, so they cannot be used to probe the hidden data. Sensitive values
  never appear in error messages. Exports, project saves and agent exports need export rights.
- **Where the rules follow the data.**
  - Workspaces share their base's principal, policies, isolation rules and audit log, so a fork never
    loosens access.
  - A view computes with its definer's rights. Whoever reads it needs Read on everything it read, and
    sensitive columns are masked for that reader.
  - Change-feed subscribers receive masked values when the principal they subscribed as may not read them.
  - Profiles show only counts for hidden fields. Validation reports withhold sensitive values.
  - Sync and source write-back need the right to read the sensitive fields they send.
- **Services are not fail-open.** A `GatewayServer`, `SyncServer` or `StorageServer` with policies treats
  callers without credentials as `anonymous`. `StorageServer` works out for itself which datasets a commit
  touches, checks the version and the right to write each of them, and keeps dataset names unique.
- **Write-back** to external sources happens only through an explicit command
  (`DataSource.PushChangesAsync`, `WriteAsync`). It requires `SourceOptions.AllowWrite` and the write-back
  permission, and it is audited.
- **Audit.** Writes, exports, write-backs, operator runs, workspace operations and every refusal go to
  `context.Security.AuditLog`. `ExportAudit()` turns the log into a queryable table.

### The client is not the trust boundary for remote data

A policy in a DataCore client protects that client's own context. It **does not protect shared or remote
data**: a client can be modified, and its checks bypassed. Every service that holds shared data must
authenticate and authorize each request itself. The reference services do so: `GatewayServer`,
`SyncServer` and `StorageServer` all take an `IIdentityProvider` and their own policies. DataCore sends the
caller's credential with every remote call and reports a refusal from the service as
`AccessDeniedException`, never as a network failure to retry.

### Third-party operators have no sandbox in-process

An operator running in the same process can do anything the process can: read memory, files and
credentials, and open connections. Registering an operator means trusting it. Untrusted computation must
run in isolation:

- Set `context.Security.RequireIsolationForUntrusted = true`.
- Trust in-process operators explicitly with `Security.Trust(name)`. Built-ins are always trusted.
- Every other operator then runs only on an isolated `IOperatorExecutor`: another process, or a service
  such as `GatewayOperatorExecutor`, which sends only the operator's inputs and returns its outputs.
- Inside queries, untrusted operators are refused.

## 7. What DataCore does not own (SPEC §25)

DataCore provides the data layer and the contracts between components. It does **not** provide, and
connects to instead:

| Not owned | Connected through |
| --- | --- |
| Database engines | storage providers and connectors (`IStorageProvider`, `IDataConnector`; LiteDB, SQL via ADO.NET: PostgreSQL, MySQL, SQL Server, SQLite), and optional execution providers (DuckDB-Wasm) |
| Every algorithm | `IDataOperator`, `IInferenceModel`, `IEmbeddingProvider`, `ILinearSolver`, remote executors |
| The application's whole state | DataCore holds data state (datasets, parameters, selections); UI and game state stay with the app |
| Input devices | apps turn input into selection and parameter changes |
| Charts, maps, 3D rendering | binding adapters and views feed any renderer |
| Domain physics | simulation operators are examples; real simulators plug in as operators or executors |
| LLMs and agent frameworks | agent tools, MCP and HTTP adapters; any model or framework calls them |
| A mandatory cloud | `ISyncProvider`, `IStorageProvider`, gateways — any backend; the reference servers are optional |
| Enterprise IAM | `IIdentityProvider` and `IPolicyProvider` connect to the organisation's IAM |
| Industrial protocols (OPC UA) | the DataCore Gateway bridges them; the package has no OPC UA stack |
| Domain ontologies | semantic types, identity mappings and model providers are open to domain packages |

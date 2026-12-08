# API Reference (map)

Where things live and what to reach for. XML doc comments on every public member have the details, and
your IDE shows them.

## Entry points on `DataContext` (`AroAro.DataCore.Model`)

| Member | Type | What it is |
| --- | --- | --- |
| `DataContext.Create(options)` | `DataContext` | A new isolated environment. Options: `Name`, `Storage`, `Platform`, `TypeProviders` |
| `DataContext.Live` | list | Open contexts |
| `Datasets` | `DatasetCollection` | `CreateTable`, `CreateGraph`, `GetTable`, `GetGraph`, `TryGet`, `Drop`, `All` |
| `BeginTransaction()` | `DataTransaction` | Atomic writes across datasets |
| `Changes` | `ChangeFeed` | `Subscribe(handler, dataset, onMainThread)` returns a disposable |
| `Catalog`, `Identity`, `Types` | | Discovery and metadata, entity mappings, the type resolver |
| `Queries` | `QueryEngine` | Queries: see below |
| `Views` | `ViewCollection` | `Define(name, plan, policy)`, `TryGet`, `All`, `Batch()` |
| `Parameters` / `Selections` | | `Create`, `TryGet`, `All` |
| `Operators` / `Jobs` | `OperatorRegistry` / `JobService` | `Register`, `List`, `Alias` / `Run`, `RunAndWait`, `All` |
| `Sources` / `Streams` / `Formats` / `Transports` | | Connectors and formats; `TestAsync`, `DiscoverAsync` and `PreviewSchemaAsync` for checking a connection |
| `Workspaces` / `Sessions` | | `Fork`, `Create`, `Remove`, `Compare` |
| `Lineage`, `Versions`, `Artifacts` | | Provenance, version pins, saved outputs |
| `Profiles` / `Validation` | | `Get(dataset, options)` / `Add(rule)`, `Run(dataset)` |
| `Models`, `Assets`, `Entity(type, id)` | | Data-model readings, asset access, the cross-model entity view |
| `Security` | `DataSecurity` | `AddPolicy`, `As`, `SignIn`, `AuditLog`, `ExportAudit`, `RequireIsolationForUntrusted`, `Trust` |
| `Sync` | `DataSync` | `Track`, `SyncAsync`, `SyncAllAsync`, `Pending`, `Conflicts`, `Resolve`, `SyncArtifactsAsync` |
| `Diagnostics` | `DataDiagnostics` | `Snapshot()` (views, jobs, update rates, memory, query p50/p95, events), `Views()`, `Events` |
| `Extensions` | `ExtensionRegistry` | Every registered provider, by extension point |
| `StorageInfo`, `Platform` | | What stores the data; the platform services in use |

## Data (`AroAro.DataCore.Model`)

- `Schema`, `Schema.Builder()` (`Key`, `Add`, `PrimaryKey`, `ForeignKey`), `Field` (`WithRole`,
  `WithUnit`, `WithCrs`, `AsUnique`, `AsIndexed`), `FieldRoles`, `DataType`.
- `DataTable`: `Insert`, `InsertMany`, `Upsert`, `Patch`, `Delete`, `DeleteWhere`, `Replace`, `Find`,
  `FindBy`, `Records`, `Count`, `Version`, `Migrate`.
- `DataGraph`: `AddNode`, `AddEdge`, `GetNode`, `EdgesOf`, `Neighbors`, `Nodes`, `NodeCount`, `EdgeCount`.
- Storage providers:
  - `InMemoryStorageProvider`, `FileStorageProvider`, `RemoteStorageProvider` with `StorageServer`;
  - `LiteDbStorageProvider` (LiteDb assembly);
  - `BrowserStorageProvider` (Unity assembly);
  - your own `IStorageProvider`.

## Queries (`AroAro.DataCore.Plan`)

- `Query`: `From`, `Of`, `Values`, `Neighbors`, `ShortestPath`; then `Where`, `WhereIn` (values,
  subquery, selection), `Select`, `Extend`, `GroupBy(…).Aggregate(…)`, `OrderBy`, `Limit`, `Skip`,
  `Join`, `Union`, `Sample`, `Explode`, `.Plan`.
- `Agg`: `Count`, `Sum`, `Mean`, `Min`, `Max`, `Median`, `StdDev`, `Variance`, `CountDistinct`.
- Expressions: `ColumnExpr`, `LiteralExpr`, `ParameterExpr`, `BinaryExpr`, `UnaryExpr`, `CallExpr`,
  `CaseExpr`, `CastExpr`, `InExpr`.
- `QueryEngine`:
  - running: `Execute`, `ExecuteAsync`, `ExecuteSql`, `ParseSql`, `Stream` (`Batches`, `ColumnBatches`);
  - checking: `Validate`, `Explain`, `Diagnose` (returns a `QueryDiagnosis` with `Profile` and `Hotspots`);
  - saving and extending: `Materialize`, `SaveNamed`, `NamedQueries`, `RegisterSource`, `RegisterProvider`, `Functions`.
- `QueryResult`: `Schema`, `Rows`, `Count`, `[row, field]`, `Column<T>`, `ToDictionaries`, `Explain()`,
  `Profile()`, `DatasetVersions`.
- `QueryOptions`: `MaxResultRows`, `MaxScannedRows`, `AllowPushdown`, `AllowRemoteExecution`, `Cancellation`,
  `Columnar` (default on), `MemoryBudgetMB` (spill past it).
- Columns: `ColumnBatch` (`FromColumns`, `Longs`, `Doubles`, `Decimals`, `Bools`, `Values`, `IsNull`, `ToRows`),
  `IColumnarQuerySource`, `QueryEngine.ColumnCacheBytes`.
- `Substrait.ToSubstrait` / `FromSubstrait`.
- Legacy front-ends: `table.AsTabularQuery()` and `graph.AsGraphQuery()` build IR plans.

## Computation (`AroAro.DataCore.Compute`)

- `IDataOperator`, `OperatorBase`, `OperatorDescriptor`, `PortDescriptor`, `OperatorParameter`,
  `OperatorResult`, `OperatorValue`, `RowSet`.
- `OperatorInput`: a dataset name, a query, or a value.
- `DataJob`: `Status`, `Progress`, `Task`, `Wait()`, `Cancel()`, `Changed`, `Provenance`, `Slices`, `LongestSlice`.
- `ExecutionOptions`: `Backend`, `MemoryBudgetMB`, `AllowRemoteExecution`, `Seed`, `Cooperative`.
- Sliced operators (frame-loop execution without threads): `ISlicedOperator`, `SlicedOperatorBase`, `OperatorSlicer`.
- Extension interfaces: `IInferenceModel`, `IEmbeddingProvider`, `ILinearSolver` (register with `InferenceModels`).

## Reactive (`AroAro.DataCore.Reactive`)

- `DataView`: `Result`, `Subscribe`, `SubscribeUpdates`, `State`, `Dependencies`, `Refresh`.
- `RefreshPolicy`: `Auto`, `Manual`, `OnDemand`, `Every`.
- `DataParameter`: `Value`, `AllowedValues`, `Minimum`, `Maximum`.
- `DataSelection`: `SetIds`, `Add`, `Remove`, `Clear`, ranges and predicates, `SetSpatial`, `History`.
- `DataCoreFrameLoop`: `Budget`, `Pump`, `Post`, `Run`.
- `IDataBindingAdapter`, `BindingAdapters`, `ValueMapping`.

## Connectivity, streaming, workspaces

- Connectivity (`AroAro.DataCore.Connectivity`):
  - connectors: `FileConnector`, `HttpConnector`, `SqlConnector` with `SqlDialect`, `GatewayConnector`
    with `GatewayServer`, `GatewayOperatorExecutor`;
  - `SourceOptions`, `SourceMode`, `DataSource.RefreshAsync`, `DataSource.PushChangesAsync`;
  - offline data: `SourceOptions.Fallback` and `SourceOptions.PersistentCache` (snapshot files served when
    the source is unreachable), `ConnectionState.ServingFallback`, `ConnectionStatus.DataTime`, `DataSource.DataTime`;
  - snapshots: `SourceSnapshot.CaptureAsync` (a source's current data as a file plus a `.snapshot.json`
    sidecar), `SourceSnapshot.ReadInfo`, `SnapshotInfo`;
  - formats: `IDataFormatProvider`, `FormatRegistry` (`new FormatRegistry()` holds the built-ins without a context;
    `ForPath`, `TryForPath`, `Register`), `FormatOptions`, `ParquetFormat`; `ArrowIpcFormat` (Runtime assembly) reads
    the Arrow IPC stream and file (Feather v2) formats;
  - data files: `DataFileProbe.Probe` → `ProbeResult` (`Format`, `Schema`, `Rows`, `Sample`, `Issues`, `FailedValues`,
    `IsGraph`, `EdgeSchema`, `Edges`, `EdgeSample`, `Bytes`, `Readable`): a file's schema, rows, first rows and problems
    without a context; `DataFiles.Read` (typed to `FormatOptions.Schema` for every format), `DataFiles.Load` (into a
    keyed table, or a graph; `out problems`), `DataFiles.Write`; `DataFileWriteBack.Write` and `WriteBackRefusedException`
    (lossless write-back or a refusal); `XlsxFormat.MaxColumns`, `XlsxFormat.MaxPartBytes`;
  - messaging: `IDataTransport`, `InMemoryBroker`.
- Streaming (`AroAro.DataCore.Streaming`): `DataStream`, `StreamOptions`, `StreamReplay`, `TimeRange`.
- Workspaces (`AroAro.DataCore.Workspaces`):
  - `Workspace` and `MergeOptions`: `Checkpoint`, `Rollback`, `CompareToBase`, `Publish`, `ComputeAsync`, `SaveAsync`;
  - `DataProject`: `Save` (with `ProjectSaveOptions`), `Open` (with `out problems`); projects keep sources (format 2);
  - `ProjectExchange`: `Pack`, `Unpack` and their async forms;
  - `InMemoryFileSystem`;
  - content updates: `ContentUpdater.CheckAsync`, `ApplyAsync`, `Installed`, `SignManifest`, with
    `ContentUpdateOptions` (`TrustedKeys`, `AllowUnsigned` (no protection against tampering when set), `Root`, `Install` …), `ContentUpdate`,
    `ContentApplyResult`, `InstalledContent`, `ContentUpdateException` (`Reason`), and the manifest contract
    `IContentManifestReader` / `ContentManifestJson`, `ContentUpdateManifest`, `ContentUpdateFile`.
  - `ContentManifest` (`Build`, `Verify`, `Find`, `Matches`, `Fingerprint`, `MaxDepth`, `ToJson`/`FromJson`/`Parse`, `DefaultFileName`
    `manifest.json`) and `ContentEntry` (`Path`, `Bytes`, `Sha256`, `Kind`, `Platforms`): the files of shipped
    content with sizes and SHA-256.
  - seeding (DX K4): `DataSeed.ApplyAsync`, `Recorded`, `Records`, `Forget`, `Installer` (a `ContentUpdateOptions.Install`
    step), `RecordDataset`, `BaselineDataset`; `ContentSource` (`Project`, `Archive`, `Definitions`, `File`, `Detect`,
    `Named`, `GetFingerprint`) and `ContentKind`; `SeedOptions` (`Policy`, `ContentVersion`, `Merge`, `MigrateSchemas`,
    `KeepBaseline`, `Force`, `ConnectSources`, `Connectors`), `SeedPolicy` (`IfMissing`, `Replace`, `UpgradeMerge`);
    `SeedReport` (`Status`, `Datasets`, `Conflicts`, `Migrations`, `Problems`, `Created`/`Updated`/`Skipped`),
    `SeedDatasetReport`, `SeedAction`, `SeedMigration`, `SeedStatus`, `SeedRecord`, `SeedException`.
  - content plans (DX K7): `DataContentPlan` (`Steps`, `Policy`, `ContentVersion`, `ConnectSources`, `Add`, `RunAsync(context, options | resolve)`,
    `ToContentSet`, `IsAsset`, `AssetMount` (`asset:/…`, content the host carries), `ToJson`/`FromJson`/`Parse`; JSON format
    `datacore-content-plan`), `ContentStep` (`Item` (a `ContentItem`), `Policy`, `Key`, `Name`), `ContentPlanRunOptions`
    (`FileSystem`, `SourceFileSystem`, `Resolve`, `Policy`, `Force`, `ConnectSources`, `Connectors`, `Platform`, `BatchViews`),
    `ContentPlanReport` (`Steps`, `Succeeded`, `Problems`, `Seeds`), `ContentStepReport` (`Index`, `Status`, `Seed`, `Problems`, `Note`),
    `ContentStepStatus` (`Applied`, `Unchanged`, `Skipped`, `Failed`).
  - internal datasets: `DatasetNames.IsInternal` / `IsHidden` / `InternalPrefix` (`AroAro.DataCore.Model`), `ProjectSaveOptions.IncludeInternal`.

## Models, quality, provenance

- Models (`AroAro.DataCore.Models`): `Geometry`, `CrsTransforms`, `SpatialOps`, `Tensor`, `TimeSeries`,
  `IDataModelProvider`, `EntityView`.
- Quality (`AroAro.DataCore.Quality`): `DataProfile`, `ProfileOptions`, `IDataProfiler`, `ValidationRule`,
  `IDataValidator`, `ValidationReport`.
- Provenance (`AroAro.DataCore.Provenance`): `LineageRecord`, version pins, `DataArtifact`.

## Security and sync

- Security (`AroAro.DataCore.Security`): `DataPrincipal`, `IIdentityProvider`, `TokenIdentityProvider`,
  `IPolicyProvider`, `RolePolicy`, `DataAction`, `AccessDeniedException`, `AuditEntry`, `Ed25519`
  (`Verify`, `Sign`, `PublicKeyFromSeed`, `IsValidPublicKey`; managed, RFC 8032; small-order keys and R refused).
- Sync (`AroAro.DataCore.Sync`): `ISyncProvider`, `IArtifactSyncProvider`, `SyncServer`, `HttpSyncProvider`,
  `SyncOptions`, `ConflictPolicy`, `SyncResolution`, `SyncResult`.

## Platform and tooling

- Platform (`AroAro.DataCore.Platform`):
  - `IDataPlatform` and `DataPlatform`, `PlatformCapabilities`;
  - `IDataScheduler`, `IFileSystem`, `INetworkTransport`, `ICredentialStore`;
  - compute: `IComputeProvider`, `IOperatorExecutor`;
  - `IPlatformRequirements`;
  - mounts: `DataLocation` (`mount:/path` locations: `Persistent`, `Shipped`, `Memory`; `Parse`, `Format`,
    `Combine`, `NeedsFileSystem`, `IsContentMount`, `RegisterContentMount`, `IsReachable`, `RequireResolvable`), `MountedFileSystem` (`Mount`, `Unmount`, `TryGetMount`, `Mounts`, `Default`),
    `ReadOnlyFileSystem`, `IDirectoryListing`. `FileConnector`'s `root` accepts a location (`shipped:/data`).
- Platform implementations:
  - `ManagedFileSystem` (`confined: true` keeps every path inside `Root`; `IsInside`) and `HttpClientTransport` (Runtime assembly);
  - `UnityWebRequestTransport` and `UnityHostBootstrap` (Unity assembly; installs a `MountedFileSystem` over
    `persistentDataPath`);
  - shipped content (Unity assembly): `ShippedContent` (`MountAsync`, `IsMounted`, `Current`, `Unmount`),
    `ShippedContentOptions` (`Root`, `Materialize`, `MemoryLimitBytes`, `Preload`, `SimulatePlatform`, `Source`,
    `CachePath`, `VerifyHashes`, `MountName`, `Install`), `Materialize` (`Auto`, `Direct`, `Memory`,
    `PersistentCache`), `ShippedFileSystem` (`Mode`, `Manifest`, `CopiedFiles`, `NotLoaded`, `LoadAsync`),
    `TextAssetFileSystem`.
- Workers and DuckDB:
  - `WorkerFrame`, `IWorkerChannel`, `ArrowWorkerExecutor` (Runtime assembly): operators in another
    runtime over Arrow IPC;
  - `WebWorkerExecutor` (Unity assembly, WebGL): Web Workers, `Define`, `ImportScript`, `UseDuckDb`;
  - `DuckDbSql`, `DuckDbExecutionProvider` (`QueryAsync`), `ProviderConformance` (Runtime assembly).
- Tooling (`AroAro.DataCore.Tooling`): `PlatformValidator`, `DataBrowser` (pages, search, graph node
  views, `ParseValue`), `DataDefinitions`, `SchemaDesign`.
  - content checks: `ContentSet` (`Items`, `ContentVersion`, `Add`, `Merge`, `ToJson`/`FromJson`/`Parse`; JSON
    format `datacore-content`), `ContentItem` (`Location`, `Source`, `Kind`, `Dataset`, `Format`, `Platforms`,
    `AllowFields`, `IgnoreSecretRules`, `ReadPath`, `AppliesTo`), `ContentKinds` (`Data`, `Definitions`, `Pack`, `Project`, `File`);
    `ContentValidator` (`Validate(ContentSet, IFileSystem, PlatformCapabilities, options)`,
    `Validate(DataDefinitions, target, options)`, `Validate(ContentManifest, fs, root, target, options)`,
    `ScanSecrets`, `ScanText`, `CheckSchemas`, `CheckBudget`, `KindOf`, `LooksLikeSecretField`, `LooksLikeCredential`, `RedactText`),
    `ContentBudget` (`MaxTotalBytes`, `MaxFileBytes`, `MaxInMemoryBytes`, `Severity`, `For`, `Unlimited`),
    `ContentValidationOptions` (`Budget`, `Published`, `Credentials`, `Connectors`, `MaxReadBytes`). Issues are
    `PlatformIssue`s of kind `location`, `budget`, `format`, `connection`, `secret`, `credential`, `sensitive`, `schema`.
- Build integration (Editor assembly, `AroAro.DataCore.Editor`): `DataContentBuild` (`Prepare`, `Cleanup`,
  `CleanupLast`, `Recover`/`Recovery`, `RootProblem`, `MarkerFileName`, `OwnerBuild`/`OwnerCli`/`OwnerApi`, `Validate`, `Declared`, `Register`/`Unregister`, `AddProvider`, `CapabilitiesFor`, `ProjectPath`),
  `DataContentBuildOptions` (`Content`, `Level`, `ContentVersion`, `Root`, `ProjectPath`, `StreamingAssetsPath`,
  `Budget`, `Published`, `Credentials`, `Connectors`, `ReportPath`, `FromSettings`), `PlacedFile`, `DataContentBuildReport`
  (`Owner`, `UsedExisting`, `CleanupProblems`, `Issues`, `Manifest`, `PlacedFiles`, `CreatedDirectories`, `Skipped`, `Failed`, `CleanedUp`, `Summary`,
  `ToJson`/`FromJson`), `ContentValidationLevel` (`Off`, `Warn`, `Error`), `DataContentSettings` (Project
  Settings → DataCore, `ProjectSettings/DataCoreContent.asset`), `DataContentCli` (`Run` for `-executeMethod`,
  `ExecuteAsync`; `validate`, `prepare`, `cleanup`, `pack`, `snapshot`), `PlatformChecks` (`Run`, `Draw`),
  `PlatformCheck`; `DataContentBuild.BuildRoots` / `ShippedDataAssets` and `DataContentBuildOptions.DataAssets` (data assets
  shipped with the content). Menu `Tools/DataCore/Validate Content`.
  - component content: `ComponentContent` (`InScenes([scenePaths])`, `From(scene)`: the plans of `DataContextBehaviour`s in the
    build's scenes, declared to `DataContentBuild` through a provider; `OpenInStudioAsync(component, show)`, `ContextName`),
    `DataContextBehaviourEditor` (the component's Inspector: `Validate(component, targetIndex)`, `Checks`, `ImportPlan`).

## Agents and Unity

- Agents (`AroAro.DataCore.Agent`): `AgentToolbox`, `AgentToolOptions`, `AgentTool`. The
  `AroAro.DataCore.AgentAdapters` assembly adds `McpServer` and `HttpApiAdapter`.
- Unity (`AroAro.DataCore.UnityIntegration`):
  - `DataContextBehaviour`, `DataViewComponent`, `DataSourceComponent`, `DataStreamComponent`,
    `DataOperatorComponent`, `DataWorkspaceComponent`, `DataBatchExport`;
  - `DataContextBehaviour` content and storage (DX K7): `Storage` (`DataStorageMode`: `Auto`, `Memory`, `LiteDb`, `Browser`),
    `EffectiveStorage`, `ResolveStorage(mode, storageFile, platform)`, `StorageNote`; `Content` (`DataContentEntry`: `asset`,
    `location`, `source`, `kind` (`ContentEntryKind`), `dataset`, `key`, `policy` (`ContentEntryPolicy`), `platforms`, `format`),
    `SeedPolicy`, `ContentVersion`, `ConnectSources`, `Plan` (get/set a `DataContentPlan`), `HasContent`, `ToContentSet`,
    `ContentStatus` (`DataContentStatus`: `NotLoaded`, `Loading`, `Ready`, `Failed`), `Ready` (a `Task`, never faults),
    `onReady`, `onContentFailed`, `ContentReport`, `ContentProblems`, `IsLoadingContent`, `ReloadContentAsync(ContentReload)` (`KeepUserData` default, `Replace` destructive),
    `RunPlanAsync(context, options)`; `DataCoreBehaviour.WaitForContent(resume)` / `ContextComponent` (components that show
    data wait for the content);
  - bindings: `DataPropertyBinding`, `DataEntityBinding`, `DataSelectionBinding`, `DataParameterBinding`;
  - `NativeArrayConnector`, UI Toolkit data sources;
  - data assets: `DataAsset` (`Format`, `Schema`, `EdgeSchema`, `Key`, `Options`, `Ship`, `ShipIsAutomatic`, `ShippedPath`,
    `ShippedLocation`, `Rows`, `Sample`, `Issues`, `FailedValues`, `Sha256`, `OpenRead`, `OpenShipped`, `LoadInto`, `ToContentSource`),
    `ShipMode` (`Embedded`, `StreamingAssets`, `None`).
- ECS (`AroAro.DataCore.Ecs`, assembly `AroAro.DataCore.Entities`, only with `com.unity.entities`):
  - `EntityFieldMap<T>` (typed field → `IComponentData` setters: `Float`, `Double`, `Int`, `Long`, `Bool`; `Template`);
  - `DataViewEntitySync<T>` (`Update()` → `EntitySyncStats`, `TryGetEntity`, `TryGetKey`, `Entities`,
    `FollowsChangeSets`, `Resync`, `MembershipVersion`, `ContentVersion`), `EntitySyncOptions`
    (`ExtraComponents`, `UseChangeSets`, `MaxPendingChangeSets`, `DestroyEntitiesOnDispose`);
  - `EntitySelectionSync<TTag>` with the `DataSelected` tag; `DataCoreEntitySyncSystem.Register(sync)` / `Unregister` / `RegisteredCount(world)`.
- Editor (`AroAro.DataCore.Editor.Studio`): `DataCoreStudio` (`Open(tool)`, `ToolNames`, `SelectDataset`), `DataInspectorWindow`.
- Data files in the editor (`AroAro.DataCore.Editor`): `DataFileImporter` (ScriptedImporter for `.parquet`, `.parq`,
  `.arrow`, `.arrows`, `.feather`, `.jsonl`, `.ndjson`, `.geojson`, `.graphml`; settings `format`, `encoding`, `delimiter`,
  `hasHeader`, `sheet`, `key`, `typeOverrides`, `shipAs`, `shippedPath`; `MaxProbeBytes`), `DataShipSetting`,
  `DataTypeOverride`, `DataFileImport` (`UseFor(path, enable)` turns the importer on for `.csv`/`.tsv`/`.json`/`.xlsx`
  files or folders, `IsUsedFor`), `DataAssets` (`FindAll`, `ShippedToStreamingAssets([buildRoots])` →
  `DataAssetShipEntry` (with `Reason`), the build step's ship list; `DefaultBuildRoots`, `OpenInEditor`, `OpenInStudio`,
  `SourceOf`), `DataEdits` (`Patch`, `Insert`, `Delete`, `Edit`: table edits as undo steps; `WriteBack(table, asset)`).

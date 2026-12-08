## Unreleased

### Fixes
- `UnityHostBootstrap.InstallHost()` keeps the mounts of the platform it replaces: the new `MountedFileSystem` shares
  the old one's named mounts (new `MountedFileSystem.WithDefault`, `SharesMountsWith`), so `shipped:` and app mounts
  stay, `ShippedContent.IsMounted` stays true, and contexts created before and after read the same mounts. In the
  editor, the Play mode hook no longer replaces a credential store the app set itself (`EnteredPlayMode` comes after
  `BeforeSceneLoad`, Awake, Start and the first Update); only the editor's own store is wrapped in a `PlayModeCredentialStore`.
  - `InstallHost()` adopts the mounts of whatever `MountedFileSystem` `DataPlatform.Current` has, including one a test
    or another host installed; for a platform with no mounts use `DataPlatform.Current = UnityHostBootstrap.CreatePlatform()`.
  - Sessions do not share mounts: the player start, and in the editor each start and end of Play mode, install a
    platform with no mounts and clear `ShippedContent.Current` (with or without a domain reload), so Play mode
    content does not leak into the Studio or the next session.
  - A credential store set in edit mode is kept in Play mode too; if it is an `EditorCredentialStore` it is wrapped in a
    `PlayModeCredentialStore`, so runtime writes stay in memory. A store set while playing is replaced by the editor's
    store when Play mode ends.

### Documentation (P10 H)
- Wiki: new page *Shipped and Runtime Data* (随包数据与运行时数据): the capabilities (mounts, `ShippedContent`, manifests,
  seeds and their policies, content plans, `ContentValidator` and the secret rules, credential stores, snapshots and
  fallback, signed content updates, DataProject 2, editor contexts) and how they compose into code-only, editor-first
  and CI workflows, with platform notes and known limits. Its runnable snippets are in `WikiSnippetTests`, which also
  checks that the page and the tests agree. Installation, Usage Guides, Core Concepts, Examples (the California
  Housing CSV is now the `Samples~/CaliforniaHousing` package sample, not a built-in `context.Samples` entry) and
  Troubleshooting (`source_not_connected`, `seed_blocked`, `content_update_refused`) updated.

### Content plans and the DataContextBehaviour component (P10 D)
- `DataContentPlan` (Core): an ordered list of `ContentStep`s (a `ContentItem` — location, authoring source, kind, dataset,
  format, platforms — plus seed policy, key fields and seed name), a default policy (`IfMissing`), a content version and
  `ConnectSources` (off). JSON round trip (`ToJson`/`FromJson`/`Parse`, format `datacore-content-plan`); `ToContentSet()`
  for validation and the build (F's contract). `RunAsync(context, options)` seeds each step with `DataSeed.ApplyAsync`:
  definitions first (list order), then the other steps in list order; all view updates of a run are batched into one.
  A data file whose table a definitions step declared is read with the declared types and key (also over a source's
  own schema, e.g. a DataAsset's; a different key or undeclared fields fail the step with a message naming them), and
  fills that table even under `IfMissing` when it is empty and was never seeded by that file. Two steps with the same
  seed name (e.g. `a/cities.csv` and `b/cities.csv`) are refused with a problem until one gets a `Name`. Malformed
  plan, step and content-list JSON (`ContentSet`, `ContentItem` too) throws only `FormatException`; policies are read
  by name only (numbers and undefined values are refused). Failing steps are reported in `ContentPlanReport` and do not stop the others; only
  cancellation throws. `ContentPlanRunOptions`: `FileSystem`, `SourceFileSystem` (authoring: read steps at their
  `Source`), `Resolve` (content the plan cannot read by location, e.g. host assets at `asset:/name`), `Policy`/`Force`
  overrides, `Platform` (steps for other platforms are skipped). Steps of kind `file` are skipped (shipped, not loaded).
- `DataContextBehaviour`: `storage` (`Auto` | `Memory` | `LiteDb` | `Browser`). Auto: with a storage file, LiteDB under
  `persistentDataPath`, or browser storage on WebGL; without one, memory. LiteDB set explicitly on WebGL falls back to
  browser storage with a warning (`StorageNote`). A Content list (`DataContentEntry`: a `DataAsset`, a `TextAsset` holding
  definitions, a `.dcpack` or a small data file, or a location such as `shipped:/world.dcpack`), seed policy, content
  version and `connectSources` — together a `DataContentPlan` (`Plan` get/set: export it, run it from code, or set one
  built in code). The plan runs when the component wakes up (shipped content is mounted first when a step needs it); in
  the editor steps with a project source are read there. `ContentStatus`, `Ready` (a Task that completes when loading
  ends, never faults), `onReady` (raised no earlier than Start; also with no content), `onContentFailed`, `ContentReport`,
  `ContentProblems`, `ReloadContentAsync(ContentReload mode = KeepUserData)`: by default the plan runs with its own
  policies, so the user's data wins (unchanged content writes nothing); `ContentReload.Replace` is the explicit,
  destructive option (Replace, forced: edits are lost and removed datasets come back). One run at a time: reloads
  asked for during a run are queued and coalesce into one rerun (Replace if any asked for it); `Ready`/`onReady` and
  the returned tasks complete once the last run has settled. Views update once at the end of a run. A duplicate
  (ignored) component loads nothing and opens no storage; a component destroyed while loading disposes its context
  once the cancelled run has stopped; the shared shipped-content mount is started again in a new Play mode session,
  `RunPlanAsync(context)` (the plan, with the component's assets, on any context).
- Components that show data wait for the content: `DataViewComponent`, `DataPropertyBinding` and `DataOperatorComponent`
  (run on start) attach once the plan has run (`DataCoreBehaviour.WaitForContent`), so they never show a half-loaded
  context; during a reload, attached views keep the previous content and update once at the end.
- `DataAsset.ToContentSource(dataset, key, fileSystem)`: the asset as seed content.
- Editor: a custom Inspector for `DataContextBehaviour` (storage per platform, the Content list, status and problems in
  Play mode, Reload, checks for a build target through `PlatformChecks.Run/Draw` with the component's content and the
  import issues of its assets, Open in Studio, Export/Import plan JSON). `ComponentContent` declares the plans of the
  components in the enabled build scenes to `DataContentBuild` (open scenes as they are, others read from disk only when
  the scene file or one of the prefabs it uses mentions the component), so content declared on a component ships and
  is validated. Drawing the Inspector changes nothing, the plan is rebuilt only when the component changes, and
  checks run when asked (Validate). Play mode offers "Reload content" and a labelled, confirmed "Reload, replacing user data";
  `ComponentContent.OpenInStudioAsync` runs a component's plan in a persistent scratch context (`plan:<scene>/<object>`).

### Behaviour changes — DataContextBehaviour
- Existing scenes keep working unchanged: no fields were renamed, `storage` defaults to Auto (LiteDB when a storage file
  is set, memory otherwise, as before), and with an empty Content list the context is still created on first use.
  Differences: on WebGL a set storage file now gives browser storage instead of a LiteDB file that could not open;
  `onReady` is raised at Start even without content. With content, the context is created in Awake.

### Data files: probe, importer and data assets (P10 E)
- `DataFileProbe.Probe(stream, fileName, options, formats, sampleRows = 50, key, format, types)` returns a file's
  format, schema, exact row count, first rows, `FailedValues` per field and issues (unreadable or too-large file,
  values that do not convert, missing or repeated key values, empty fields, rows with more cells than the header,
  repeated GraphML node ids, edges to missing nodes) without a context, for every built-in format. A file's content
  never makes it throw. Types are inferred from all rows; `types` applies type overrides in the same pass.
- `DataFiles.Read`/`Load`/`Write`. Text formats (CSV, TSV, Excel, JSON) are typed straight from the file's text, so
  a `string` override keeps `1.50`, `007` and `2024-01-01` as written. `Load` (and `DataAsset.LoadInto`) follow the
  probe's rules: values that do not convert load as null, rows with a missing or repeated key are left out, and the
  problems are returned (`out problems`) instead of thrown.
- `DataFileWriteBack.Write` writes edited rows back into a file losslessly or refuses (`WriteBackRefusedException`):
  CSV/TSV are patched cell by cell (untouched rows, cells, quoting, blank lines and line endings stay byte for byte;
  edited cells and new rows follow the column's style), JSON Lines line by line, and JSON/Parquet/Arrow only when
  DataCore's writer reproduces the unedited file exactly. Nested JSON, wrapper objects and the Arrow IPC file format
  are refused. Text keeps the file's encoding and byte-order mark. Every result is read back and compared first.
- Text writers (`CsvFormat`, `JsonFormat`, `JsonLinesFormat`) write in `FormatOptions.Encoding` (they always wrote
  UTF-8); a character the encoding cannot hold fails instead of becoming `?`.
- `new FormatRegistry()` gives the built-in formats without a context; `FormatRegistry.TryForPath`.
- `ArrowIpcFormat` also reads the Arrow IPC file format (`ARROW1`, Feather v2); lengths in Arrow files are checked
  against the file size before anything is allocated.
- Excel: cells beyond column XFD and workbook parts that unpack to more than `XlsxFormat.MaxPartBytes` (256 MB) are
  refused; header lookups no longer cost O(columns²).
- `DataAsset` (Unity assembly): a data file's format, settings, schema, row count, preview, issues, `FailedValues`
  and ship mode (`Embedded`, `StreamingAssets`, `None`; `ShipIsAutomatic`). `LoadInto(context[, out problems])` loads
  it at runtime without the editor. In the editor it reads the source file, so Play mode sees current data;
  `OpenShipped` reads only the shipped copy.
- `DataFileImporter` (Editor) imports `.parquet`, `.parq`, `.arrow`, `.arrows`, `.feather`, `.jsonl`, `.ndjson`,
  `.geojson` and `.graphml` as DataAssets. Unity's importer stays the default for `.csv`, `.tsv`, `.json` and `.xlsx`;
  `DataFileImport.UseFor(path, true)` (or Assets › DataCore › Import as Data File) turns the DataCore importer on per
  file or folder. Settings: format, encoding, delimiter, header, sheet, key, type overrides, "Ship as" (Auto embeds
  files up to 1 MB, else StreamingAssets), shipped path. The file is read once, streamed; files over
  `DataFileImporter.MaxProbeBytes` (1 GiB) import without a schema, with an issue. An invalid shipped path is an issue
  and the file is not shipped. The Inspector shows the schema, rows, the first 50 rows, values that do not convert,
  issues and "Open in Studio".
- `DataAssets.ShippedToStreamingAssets([buildRoots])` lists what the build places under StreamingAssets: assets set to
  StreamingAssets explicitly (also in packages), and Auto files over 1 MB in `Assets/` that the build roots (by default
  enabled scenes and Resources assets, `DataAssets.DefaultBuildRoots`) depend on. Two assets on one shipped path are refused.
- Data Inspector edits are undo steps (`DataEdits`; Edit › Undo/Redo); an undo is skipped, with a warning, when the
  table changed outside DataEdits since. "Write back" (`DataEdits.WriteBack`) uses `DataFileWriteBack`, refuses when
  the file changed on disk since it was opened or cannot be made editable (`AssetDatabase.MakeEditable`, read-only),
  replaces the file atomically and reimports it. Write-back is always explicit. Tables without a primary key can only
  be inserted into in the Inspector.

### Behaviour changes — editor
- Files with the extensions above, which Unity imported as plain files (`DefaultAsset`), are now imported as
  `DataAsset`s. A file that does not parse still imports, with its issues on the asset and a warning.

### Content validation and build integration (P10 F)
- `ContentValidator` (Core, `AroAro.DataCore.Tooling`) checks content for a target platform without running
  the app, returning the same `PlatformIssue`s as `PlatformValidator`. It reads content lists (`ContentSet` of
  `ContentItem`s: location, optional source, kind, dataset, platforms, `AllowFields`, `IgnoreSecretRules`; JSON
  `datacore-content`), definitions, packs (`.dcpack`), project folders and manifests. Rules:
  - locations: `Assets/` paths, shipped files placed in `persistent:`, sources on anything but `shipped:/` (which
    the build cannot place), a single file on the `shipped:/` root, missing files, escaping paths, protocols the
    target lacks;
  - size budgets (`ContentBudget.For`: Android 150 MB total / 64 MB in memory, WebGL 128 MB in memory; warnings
    by default);
  - formats: no reader, or the file does not parse (a `.json` that is not a table, with no kind or dataset
    declared, ships as a plain file: information only);
  - connections: connector, protocol and fallback/cache locations available on the target; `credential_key`s have
    a secret when a store is given;
  - secrets. Errors anywhere: known token formats (AWS access and secret keys, GitHub, GitLab, Slack, Google, Stripe,
    `sk-…`, JWT, PEM private keys) and URLs with user info or secret query parameters (on every target). In
    definitions, secret-named options are errors. In data files a secret-like column or member name (JSON members,
    XML attributes, YAML `name: value`, `.env` `NAME=value`, `Password = '…'`, connection-string passwords) is a
    warning, and an error only when its value also looks like a credential (16+ characters, varied, not a number,
    flag or placeholder). Items can list `AllowFields`, or skip the rules with `IgnoreSecretRules` (a reason is
    required and shown in reports). Values are never shown, only their length, and every issue redacts URL user
    info and secret query values. Binary files (Parquet, xlsx) are not scanned byte by byte (their columns are
    checked after reading), and files over `MaxReadBytes` (64 MB) are not read or scanned at all: both are
    reported as information;
  - sensitive fields shipped in the clear;
  - schema compatibility: data against its declared table; new definitions against the released ones (removed or
    retyped fields, new required fields, fields that became required), with the migration listed.
  DataCore's internal datasets (`_datacore_…`) are never checked as app content, and content declared to fill
  one is an error. Packs are unpacked only up to the read limit (entry sizes and a running total).
- `DataContentBuild.Prepare(target, options)` / `Cleanup(report)` (Editor): check the declared content, copy
  each source to its `shipped:/` location under `StreamingAssets/<Root>` (a folder on `shipped:/` fills the root),
  write `manifest.json`, check every shipped file, write `Library/DataCore/LastBuild.json` and log a one-line
  summary. At level `Error` (default) errors throw `BuildFailedException` and nothing placed is left behind;
  `Warn` logs, `Off` skips the checks. The build never damages or leaves junk in the project:
  - placements are recorded in `LastBuild.json` and in a record next to the content (`.datacore-placed.json`,
    written atomically, never in the manifest), so recovery works without `Library/`;
  - a placed file is removed only while it still has the bytes the build placed, copies of read-only
    (version-controlled) sources are made writable, and what cannot be removed is reported, kept on record and
    removed by a later cleanup; cleanup never throws and never hides the original error;
  - a failed or cancelled build is undone after it (next editor update), on editor load and at the start of
    every build, also with nothing declared, and the project's own `manifest.json` is restored;
  - files already in StreamingAssets are kept (a different file at a placed path is refused);
  - `Root` must be a relative folder (no `..`, absolute, drive or UNC paths; not empty).
  Content is declared in Project Settings → DataCore (`DataContentSettings`, `ProjectSettings/DataCoreContent.asset`:
  items or a content-list file, root, level, budget overrides, content version, released definitions; missing
  files are reported as issues), with `DataContentBuild.Register` or with `DataContentBuild.AddProvider`. The
  build hook is always registered and places nothing when nothing is declared. `DataContentBuild.Recover` undoes
  an earlier build on demand.
- Data assets (P10 E) ship with the content: `DataContentBuildOptions.DataAssets` (filled by `FromSettings` from
  `DataAssets.ShippedToStreamingAssets` over `DataContentBuild.BuildRoots`: the enabled build scenes, `Resources`
  assets and the declared content's project sources) are copied to `StreamingAssets/<Root>/<ShippedPath>` and listed in
  the manifest; assets with `FailedValues > 0` (values that load as null) are reported as warnings.
- `DataContentCli` for CI: `-executeMethod AroAro.DataCore.Editor.DataContentCli.Run validate|prepare|cleanup|pack|snapshot`
  with `--target`, `--content`, `--level`, `--root`, `--project`, `--out`, `--source` …; exit codes 0 (ok), 1 (content
  errors at level Error, or failure), 2 (usage). CI flow: `prepare`, then the build, then `cleanup`. While a CLI
  preparation is active the build hook places nothing, removes nothing and only checks that content.
- The Studio Platform tab shows context issues and content issues together (`PlatformChecks.Run/Draw`) and
  works without a context. New menu `Tools/DataCore/Validate Content`.

### Snapshots, offline fallback and content updates (P10 G)
- `SourceSnapshot.CaptureAsync(context, source, fileSystem, path, format = "parquet")` writes a registered
  source's current data to a file (Reference/CachedReference sources are read from the source; other modes
  write their local dataset) with a `<path>.snapshot.json` sidecar: schema, rows, SHA-256, capture time. It
  reads back with `FileConnector`. Capturing is an audited `Export`; sensitive fields need `ReadSensitive`.
- `SourceOptions.Fallback` and `SourceOptions.PersistentCache` name snapshot files in the platform file
  system. When the source cannot be read, a source serves its in-memory cache, else the persistent cache,
  else the fallback, and its status becomes the new `ConnectionState.ServingFallback`, with
  `ConnectionStatus.DataTime` (also `DataSource.DataTime`) saying when that data was fetched. The next
  successful read returns it to `Connected`. `StatusChanged` now fires for these transitions in every mode.
  CachedReference fills and refreshes write the persistent cache (skipped, with a diagnostic, when
  exporting the source is not allowed). An Import/ScheduledRefresh that fails keeps local data and only
  fills an empty target from the fallback. Local write errors and server refusals (`AccessDeniedException`)
  are never answered from a cache or fallback.
- Data served from a snapshot or cache is delivered in the schema queries planned against, matched by
  field name (never by position): a field the data lacks is null, an extra one is dropped, and a different
  type converts only without loss, otherwise a `DataTypeMismatchException` names the source and field. After
  recovering from a fallback-derived schema, the next query plans against the live schema.
- `ContentUpdater.CheckAsync` / `ApplyAsync` update content from a manifest URL the app supplies, through
  the platform network transport. Manifests must be Ed25519-signed by a key in
  `ContentUpdateOptions.TrustedKeys`; unsigned manifests are refused unless `AllowUnsigned` is set (DX D7).
  `AllowUnsigned` gives no protection against tampering (anyone who can alter the response can serve an
  unsigned manifest); use it only over trusted transports in development. Weak trusted keys (identity and
  other small-order points, e.g. an all-zero placeholder) are refused with reason `bad_key`, and signatures
  with a small-order R are rejected. The names `manifest.json` and `manifest.document.json` are reserved,
  and cleaning up the previous version only deletes plain relative paths inside its directory under `Root`.
  Every file's size and SHA-256 must match the signed manifest, paths must be plain relative paths, and
  older dotted-numeric versions are refused unless `AllowDowngrade`. Files are staged under
  `ContentUpdateOptions.Root`/version; an interrupted apply resumes with the verified files; the optional
  `Install` step runs before the version is recorded (`ContentUpdater.Installed`). `ContentUpdater.SignManifest`
  signs manifests in CI (the private seed comes from a secret store, never from a file).
- `AroAro.DataCore.Security.Ed25519`: managed Ed25519 (RFC 8032) verify and sign, no native dependency;
  tested against the RFC 8032 §7.1 vectors.

### Behaviour changes — sources
- `ConnectionState` has a new last member, `ServingFallback`; `switch` statements over it may need a case.
- `DataSource.StatusChanged` is now raised for Reference/CachedReference/refresh sources when they lose or
  regain the source (it was raised only by live subscriptions).
### Editor and project format (P10 A)
- **Projects keep connections** (format 2). `DataProject.Save` writes each source's connector, options, mode,
  key, timeouts, fallback/persistent cache and credential key — never a secret — to `sources/sources.json`.
  Format 1 projects open as before (migration 1 → 2; they had no connections to restore).
- **Opening a project never connects.** `DataProject.Open`, `ProjectExchange.Unpack`/`OpenAsync` and the editor
  register saved sources *detached*: no network or file access, no credential used (a project names the address
  a stored credential would be sent to). `DataSource.IsStarted` is false and the status says not connected (with
  the time of the local data for imports). Connect explicitly with `context.Sources.ConnectAllAsync()` or
  `source.StartAsync()`; data the project holds is kept, not imported again. Until then a query over a Reference
  source throws `SourceNotConnectedException` (`source_not_connected`), and views and named queries over such
  sources wait (they are defined on connect, and saved as they were).
- **Nothing is lost silently.** `DataProject.Open(path, fs, options, out problems, connectors)` reports sources,
  views and queries that cannot be restored (missing connector, dataset left out by a partial save, malformed or
  out-of-range entries) and keeps them as saved, so saving again does not drop them. The overloads without
  `problems` — `Open(path, fs, options)`, `ProjectExchange.Unpack(archive)`, `OpenAsync` — throw
  `ProjectRestoreException` listing them; `Unpack(archive, options, out problems)` is new. Views are restored in
  dependency order (a view over a later-named view used to fail to open).
- **No secrets in saved files.** Saving projects, definitions (`DataDefinitions.Capture`) and editor snapshots
  leaves out options whose descriptor marks them `Secret` or whose name looks like a secret
  (`ConnectionDefinition.LooksLikeSecretName`: password, token, api_key, key, sig …), URL user info and
  secret-named URL query parameters. `DataProject.Save` now returns what it left out (also in
  `context.Diagnostics`); `DataDefinitions.Warnings` likewise. No built-in option holds a secret value.
- `DataDefinitions.Apply`/`ApplyAsync`: a source whose target dataset already exists keeps that data (it used to
  import again and fail with "already exists"), named queries are defined after the sources they read, and any
  failure is returned as a problem, never thrown. `ApplyAsync(..., connectSources: false)` registers detached.
- Pending Synchronization edits (not yet pushed) are not saved in projects or snapshots.
- `ProjectSaveOptions`: `Deterministic` (no save timestamp, records by key, datasets by name, no `open` event
  in workspace histories on open: saving the same content gives the same bytes), `Datasets` (a subset),
  `IncludeWorkspaces`, `IncludeLineage`, `IncludeConnections`. `ProjectExchange.Pack(context, name, options)`
  (deterministic archives have fixed entry times).
- **One connector registry.** `DataDefinitions.Apply`/`ApplyAsync` and `DataProject.Open` resolve connectors
  from the argument, then `context.Connectors`, then `DataDefinitions.ConnectorFactories`, so `messages`,
  `arrays` and code-registered `sql` apply without a factory. `ConnectorRegistry.Register` now replaces a
  registration of the same name (it threw) and reports replacing a built-in type in `context.Diagnostics` (and the
  log, except for `sql`, which is meant to be replaced); `Contains`, `Describe(name)`.
- `ConnectorDescriptor.Options` (`ConnectorOptionDescriptor`: key, type, description, default, required,
  secret, choices) for every built-in connector, checked against the keys their code reads;
  `RequiresCodeRegistration` marks `sql`. `ConnectionDefinition` carries all `SourceOptions` and is the
  shared JSON shape of definitions and projects.
- **Studio**: the Connection Manager lists `context.Connectors` and builds its form from the descriptors (the
  unused `path` field is gone). Test (connect + discover), Discover, Preview, Register, Refresh and Apply
  definitions run asynchronously with progress and Cancel — before, they waited on the main thread, which
  froze the editor with `UnityWebRequest` (it completes on the main thread).
- `EditorDataContexts` (Editor): scratch, project and storage contexts that survive domain reloads and editor
  restarts (snapshots in `Library/DataCore`, written to a temporary folder and swapped in, so a failed snapshot
  keeps the previous one). Reopening never connects a source; the Studio's Connections tab offers "Connect
  sources". A context that cannot be reopened is reported once and dropped. Running Studio operations are
  cancelled before a reload. The Studio's contexts are no longer disposed with its window; "Open (import)" shows
  restore problems as a warning, and the form refuses "other options" that look like secrets.
- `EditorCredentialStore` (EditorPrefs, keyed by a hash of the project path, not encrypted) is the editor
  platform's credential store. In Play mode the platform gets a `PlayModeCredentialStore` over it: the app reads
  the editor's secrets, but its own `Set`/`Remove` stay in memory and end with Play mode (a secret typed in the
  Studio during Play mode is still kept). `EnvironmentCredentialStore` (runtime) reads `DATACORE_SECRET_<KEY>`
  (letters and digits upper-cased, anything else `_`) for CI and servers; it refuses a key whose variable another
  key already used, and `TryGet(null)` is false. `UnityHostBootstrap.Credentials` sets the store installed
  platforms get, and keeps it across `InstallHost`.
- **Breaking:** the California housing CSV moved from the package's `Runtime/.../Resources` (it went into every
  build, 304 KB) to the "California Housing" sample (`Samples~`). Import the sample from the Package Manager —
  it lands in a `Resources` folder, so `CaliforniaHousingDataset` and the legacy auto-load find it as before —
  or call `CaliforniaHousingDataset.UseCsv(textAsset)`. Without it a 10-row fallback is used.

### Mounts and shipped content (P10 B)
- Locations with a mount prefix (`shipped:/data/cities.csv`, `persistent:/…`, `memory:/…`): `DataLocation`
  (`Parse`, `Format`, `Combine`, `NeedsFileSystem`, `NormalizeRelative`). `MountedFileSystem` is an
  `IFileSystem` made of mounts (`Mount`, `Unmount`, `TryGetMount`, `Mounts`); plain paths go to its default
  mount as before. `ReadOnlyFileSystem` confines and protects another file system: writes, deletes,
  absolute, UNC and device paths, `..` above the root and any segment containing `:` (checked after
  normalising, so `./C:/x` and `x/../C:/x` are refused too) throw `AccessDeniedException`. The same rules apply
  to every named mount and to `persistent:`. `new ManagedFileSystem(root, confined: true)` adds a final check
  that every resolved path is inside its root; shipped content uses it.
- Mount names: `shipped`, `memory` and any name passed to `DataLocation.RegisterContentMount` or
  `MountedFileSystem.Mount` are content mounts (`IsContentMount`); other `name:` prefixes are plain paths.
  `DataLocation.IsReachable(platform, location)` tells optional readers whether a location can be used.
  `DataLocation.RequireResolvable` gives a "not mounted" error, with how to mount, when a host's file system
  has no mounts.
- `FileConnector` reads mounted content through its existing `root` option (`root: shipped:/data`), and
  needs the `file-system` capability only when its root is on a content mount, so a `shipped:` file source
  passes `PlatformValidator` for WebGL while an unknown prefix (`ab:data`) is still flagged.
- `ContentManifest` (`AroAro.DataCore.Workspaces`): the files of shipped content with size, SHA-256, kind,
  platforms and a content version. `Build(fs, root, version)` walks a directory, `Verify` lists missing or
  changed files, `ToJson`/`FromJson`/`Parse`; written as `manifest.json` next to the content. Every written
  manifest has a content version (the `Fingerprint` when none is given), which `ContentUpdater` reads.
  Reading refuses entries outside the root, without a SHA-256 or size, or differing only in case; `Build`
  skips the manifest in any case, does not follow directory links and stops at `MaxDepth`.
- `ShippedContent.MountAsync(options)` (Unity): mounts `StreamingAssets/DataCore` as `shipped:` on every
  platform. `Materialize`: `Direct` (desktop, editor, iOS: read in place), `Memory` (Android up to
  `MemoryLimitBytes`, default 64 MB, and WebGL: fetched with UnityWebRequest from `jar:`/HTTP),
  `PersistentCache` (Android above the limit: copied once to `persistentDataPath`, files with an unchanged
  SHA-256 are not copied again), `Auto` picks per platform. `SimulatePlatform = "android"`/`"webgl"` runs the
  device paths in the editor through `file://` URLs. Sizes and (by default) hashes are checked against the
  manifest. `ShippedFileSystem` (the result) exposes `Mode`, `Manifest`, `CopiedFiles`, `NotLoaded` and
  `LoadAsync` (Memory mode with `Preload`).
- `TextAssetFileSystem` (Unity): a read-only file system over `TextAsset`s for small content, readable on
  every platform.
- `IDirectoryListing` (optional on `IFileSystem`): `ListDirectories`; implemented by `ManagedFileSystem`,
  `InMemoryFileSystem` and the new file systems.
- `Tools~/webgl-smoke.sh` also reads shipped Parquet and CSV from StreamingAssets over HTTP and queries them
  (`SMOKE_SKIP_WORKER=true` skips the DuckDB part). New `Tools~/android-smoke.sh` builds an APK with shipped
  content, checks the content and manifest inside it and, with a device attached, runs it.

### Behaviour changes — mounts
- `UnityHostBootstrap.CreatePlatform()` installs a `MountedFileSystem` (default mount: a `ManagedFileSystem`
  on `persistentDataPath`) instead of the bare `ManagedFileSystem`. Plain paths behave as before. In WebGL the
  platform's `FileSystem` is now a `MountedFileSystem` with no default mount instead of `null`; the platform
  still reports no file system, and plain paths still fail with `capability_not_supported` when used. Code
  that tested `platform.FileSystem == null` to skip optional file work must test
  `platform.Capabilities.FileSystem` (or `DataLocation.IsReachable`) instead; `ContentUpdater.Installed` and
  the source cache and fallback (`SourceOptions.PersistentCache`, `Fallback`) now do, so they work on WebGL.
- `ContentUpdater` recognises its signed envelope only by a string `format`, so an unsigned manifest written by
  `ContentManifest` (numeric `format`) no longer fails to parse.
- `FileConnector.Requires` depends on the connector's `root` (see above).
- Android (and other non-WebGL IL2CPP) player builds no longer fail to link: `BrowserWebSocket` declared its
  jslib imports (`DataCore_Ws*`) on every platform. Found by the first Android build (`Tools~/android-smoke.sh`).
- `package.json` depends on the built-in `com.unity.modules.androidjni`: `PlatformFile` uses `AndroidJavaClass`
  in Android players, and projects without that module failed to compile for Android.
- `context.Sources.TestAsync` gives a `FileConnector` the context's formats, so a following
  `DiscoverAsync` recognises files (it threw before).

### Data seeding (P10 C)
- `DataSeed.ApplyAsync(context, ContentSource, SeedOptions)` loads content into an **existing** context
  (first launch, app update, downloaded content). `ContentSource` takes a project folder (`Project`), a
  `.dcpack` (`Archive`, from a file system, a location such as `shipped:world.dcpack`, or bytes), a
  definitions document (`Definitions`) or one data file (`File`, with optional key fields); `Detect` picks
  the kind from the path, `Named` renames it (names cannot contain `/` or `\`). Content is opened in a
  scratch context with its sources detached: seeding never connects a source or uses a credential unless
  `SeedOptions.ConnectSources`.
- The user's data wins (DX D4). `SeedPolicy.IfMissing` (default) creates datasets the context lacks;
  `Replace` replaces them; `UpgradeMerge` (explicit) is a three-way merge with the seed applied last time
  as base, the context as target and the new seed as source, reusing `MergeOptions`/`ConflictPolicy`/
  `MergeConflict`; conflicts default to `PreferTarget`. Under every policy a dataset this source seeded
  before and the user removed is not re-created (only `Replace` or `Force` re-creates it).
- Schemas merge three-way too: fields the seed added are added (unless the user removed them), fields only
  the seed converted are converted, fields the seed removed are removed only when the user has no data in
  them (otherwise a conflict), fields the user added stay, a type changed on both sides is a conflict.
  Without the previous seed's schema no field of the context is removed. Changes are reported in
  `SeedReport.Migrations`.
- Rows: rows the user deleted are not brought back. With the default `KeepBaseline`, the base is a copy of
  the seeded values in `_datacore_seed/{source}/{dataset}` (one per dataset, updated in place); without it
  the record keeps the seeded schemas and a hash of each delivered row key, so deletions are still known
  (`SeedDatasetReport.KeptDeleted`), and rows that differ are conflicts.
- All or nothing: schema changes, rows, unique values and masked fields are planned and checked in memory;
  then existing datasets, their schema changes and the merge bases are written in **one transaction**
  (new datasets are created just before it and removed again if it fails). A blocked seed (unresolved
  conflict, unconvertible value, changed key, graph schema change, a keyless table whose rows collide)
  writes and records nothing. A seed row that takes a unique value a user row holds is a conflict settled
  by policy (by default the seed's row is skipped).
- Idempotent across restarts: each source's fingerprint and the options that decide the outcome are
  recorded in the internal dataset `_datacore_seed` (`DataSeed.Recorded`, `Records`, `Forget`); an
  unchanged seed writes nothing. Project and pack fingerprints ignore what changes on every save (save
  time, project name, DataCore version, dataset ids, lineage, workspace histories).
- `SeedReport`: per dataset (`SeedDatasetReport`) the action and rows inserted, updated, deleted, kept,
  kept-deleted and conflicted; conflicts, migrations, problems, fingerprints and `Status` (`Applied`,
  `Unchanged`, `Blocked`).
- Seeding is a write under the security policy (it needs `Write` on `_datacore_seed`, `Create`/`Write` on
  the datasets it touches) and is audited (kind `seed`). Sensitive values masked for the acting principal
  are never overwritten with nothing (`SeedDatasetReport.MaskedKept`).
- `DataSeed.Installer(context, "world.dcpack", options)` is a ready-made `ContentUpdateOptions.Install`
  step: it seeds the downloaded content with its version, and a blocked seed throws `SeedException` so the
  update is not recorded as installed.
- Internal datasets: `DatasetNames.IsInternal` (prefix `_datacore_`) and `DatasetNames.IsHidden` (prefix
  `_`). Internal datasets are not saved or packed (`ProjectSaveOptions.IncludeInternal` to include them),
  not in the catalog, Studio lists or the agent `list_datasets` tool, and cannot be written, created or
  dropped through the public API (`AccessDeniedException`).

### Columnar execution (P9 A)
- The query engine runs on column chunks of 4,096 rows: typed vectors (`long`, `double`, `decimal`, `bool`,
  timestamps; boxed for other types) with a selection vector. Scans, filters, projections, distinct,
  hash aggregation (unboxed sums, counts, means, min/max, variance), hash joins and sorts use them;
  other operators run row by row through an adapter. Results are the same, value for value and type for
  type: the row-at-a-time engine stays as the reference, `QueryOptions.Columnar = false` selects it, and CI
  runs the whole suite on both.
- Semantics kept exactly: `AND`/`OR`/comparisons only evaluate their right side where the row engine
  would, and pipelines below a `LIMIT` or inside `EXISTS` run row by row, so rows past the stopping point
  are never evaluated. `EXPLAIN` and `QueryProfile.Columnar` say which operators ran in columns.
- Column vectors of unchanged datasets are cached per snapshot (`Queries.ColumnCacheBytes`, default
  256 MB; writes invalidate). Never used for masked or in-transaction reads.
- Sources can hand over columns: `IColumnarQuerySource`, `ColumnBatch.FromColumns` (typed arrays are taken
  over, not copied). Parquet files read into column batches (`FormatResult.Batches`, `DataResult.Batches`;
  rows are built only when asked for), so Reference-mode Parquet sources are scanned in columns.
- `QueryStream.ColumnBatches()` comes straight from the engine's chunks.
- With `QueryOptions.MemoryBudgetMB` set, sorts (external merge), hash aggregation (partitioned by key)
  and hash-join build sides (grace partitioning) spill to temporary files through the platform file
  system and keep the in-memory order. Without a file system (WebGL), exceeding the budget is
  `capability_not_supported`; joins without equality keys cannot partition and say so.
- Measured (`ResourceBenchmarks`): a 1,000,000-row filter + aggregate is ~4× faster and allocates ~2 bytes per
  row (the row engine ~141);
  5,000,000 rows from a columnar source ~4× faster; a 500,000-row sort under a 16 MB budget peaks at ~19 MB
  instead of ~76 MB.

- When a chunk fails, it is replayed row by row with the row engine's own expressions: rows before the
  failing one are delivered first and the error is the row engine's first error. So result caps, streams
  stopped early and multiple failing rows behave exactly as before.

### Behaviour changes — columnar execution
- `QueryOptions.MemoryBudgetMB`, which until now only bounded compute operators, also bounds sorts,
  group-bys and hash-join build sides: past it they spill to disk, or fail with `capability_not_supported`
  where there is no file system (WebGL) or the join has no equality condition.
- In RIGHT and FULL joins with `USING`, the shared field has the common type of both sides and its values are
  normalized to it (before: the left type, holding right-side values of another type).
- `ColumnBatch` typed accessors copy each column once per batch (previously the batch's own arrays).
- Columnar connectors build results with `DataResult.FromBatches(...)`; setting `FormatResult.Rows` replaces
  any batches a format read.
- Streams and cooperative (WebGL) view refreshes read ahead one chunk (4,096 rows) when the pipeline runs in
  columns, so a slice of work is coarser than before.

### Real databases, MQTT and ECS (P9 B, C, E)
- **Real databases** (`SqlConnector`, P9 9B): tested against PostgreSQL 16, MySQL 8 and SQL Server 2022
  as CI service containers, and against SQLite.
  - **Dialect presets**: `SqlDialect.PostgreSql`, `.MySql`, `.SqlServer` and `.Sqlite`, each with
    identifier quoting, a parameter prefix, paging syntax and catalog queries. Paging uses `LIMIT/OFFSET`,
    or `TOP` and `OFFSET … FETCH` on SQL Server. `SqlDialect.ColumnType(type)` gives the native column
    type for each DataCore type.
  - **Discovery** reads tables, views, columns, nullability, primary keys and foreign keys (including
    composite ones) from `information_schema`, or from the `pragma_*` functions on SQLite.
  - **Write-back** supports appends, upserts, deletes and replace. They run in one database transaction
    per request, and `PushChangesAsync` sends all of a push in one transaction
    (`ITransactionalWriteConnector`).
  - **Optimistic concurrency**: set the property `version_field`, and a write that finds the row changed
    or removed throws `WriteConflictException` (code `version_conflict`).
    - Deletes are checked against the version the row had when it was first edited locally.
    - The version can be a numeric column or a SQL Server `rowversion`.
    - After a push the local rows take the new versions (`WriteResult.Versions`), so a second edit raises
      no false conflict.
  - **Generated columns are never written**: identity, computed, `GENERATED ALWAYS` and rowversion
    columns.
  - **Cancellation and timeouts**: cancellation calls `DbCommand.Cancel` on the running statement.
    `ConnectionOptions.Timeout`, or the property `command_timeout`, sets `DbCommand.CommandTimeout`.
  - **`SqlConnector.Executing`** is raised with each command before it runs.
- **Guide**: "Connect a SQL database" in the wiki covers drivers per platform, IL2CPP notes, when to use
  the Gateway, and why graph databases go through the Gateway.
- **MQTT 3.1.1** (own implementation, no third-party library):
  - `MqttCodec`, `MqttPacketReader`, `MqttTopic` in Core: bytes only, no network. CONNECT (user name,
    password, will, clean session), PUBLISH QoS 0/1, PUBACK, SUBSCRIBE/SUBACK with `+`/`#`,
    UNSUBSCRIBE, PINGREQ/PINGRESP, DISCONNECT.
  - `MqttClient` over any `IByteChannel`:
    - Keep-alive on the platform scheduler (no threads; works on WebGL).
    - Reconnect with backoff; subscribes again when the broker kept no session; persistent sessions
      with a stable `client_id`.
    - QoS 1: resent with DUP until acknowledged, and duplicates are delivered once.
    - The password comes from `ICredentialStore`. CONNACK 4/5 and refused subscriptions raise
      `AccessDeniedException` (`access_denied`).
  - `MqttTransport`, an `IDataTransport` for `mqtt://`, `mqtts://`, `mqtt+ws://` and `mqtt+wss://`.
    `UseRuntimeConnectivity()` installs it with TCP, TLS and `ClientWebSocket` channels
    (`MqttChannels`).
- **WebGL WebSocket** (`DataCoreWebSocket.jslib`, `BrowserWebSocket`, `UseBrowserWebSockets()`,
  installed by `DataContextBehaviour` in WebGL players):
  - MQTT over `mqtt+ws://` and `mqtt+wss://`.
  - `ws://` and `wss://` message sources on WebGL.
- **Streams from live sources**: `DataStream.ConnectAsync(StreamFeedOptions)` feeds a stream from a
  topic. JSON payloads become rows with the stream's event-time field and key, and messages go through
  its `Overflow` policy. `StreamFeed.PublishAsync` writes back; it needs `AllowPublish` and the
  WriteBack permission, and is audited.
- **OPC UA through the Gateway**: documented bridge pattern (Usage-Guides). Clients use
  `GatewayConnector` and streams only; there is no OPC UA code in the package.
- **ECS integration** (optional assembly `AroAro.DataCore.Entities`, namespace `AroAro.DataCore.Ecs`;
  compiles only when `com.unity.entities` 1.0+ is installed — the package gains no dependency):
  - `DataViewEntitySync<T>`: one entity per view row, keyed by a field; typed field → component mapping
    (`EntityFieldMap<T>`); creates, writes only changed values, destroys removed rows; follows the
    table's change sets for row-by-row views of a table keyed by its unique key, compares results by
    key otherwise; never applies a result older than what it applied; re-creates entities destroyed
    outside it.
  - `EntitySelectionSync<TTag>` (default tag `DataSelected`): selection ↔ tagged entities, both ways,
    without feedback loops; graph selections stay graph selections, predicate/range/composite
    selections are not converted to id lists.
  - `DataCoreEntitySyncSystem` updates the syncs registered for its world each frame.

### Behaviour changes — databases and message sources
- SQL sources in Synchronization mode now write updates and deletes back instead of refusing them.
  A push either applies completely or not at all. Before, the appends went through and the rest was
  refused.
- Reads use the catalog schema. Columns now come back with their exact types:
  - `INTEGER` on PostgreSQL, MySQL and SQL Server reads as Int32, `REAL` as Float32.
  - `DATE` reads as Date, `TIME` as Time, `UUID`/`uniqueidentifier` as Uuid, `interval` as Duration.
  - Primary-key fields are not nullable.
  - SQLite integers stay Int64.
- Columns of a native type DataCore cannot map are refused by name: PostgreSQL arrays, spatial types,
  `sql_variant`. Before, they were read as text or failed in the driver.
- Filter values of a type the database cannot take (for example an EntityId) are no longer pushed
  down. DataCore filters those rows itself.
- **Fixed in review**:
  - **PostgreSQL `USER-DEFINED` columns no longer make the whole table unreadable.** These are enums,
    `citext`, `hstore` and the like. Enums and `citext` read as String; other user-defined types, such as
    `hstore` and PostGIS, are refused by column name.
  - **String filters are pushed down only for column types that compare like DataCore.** On PostgreSQL
    that is `text` and `varchar`. `char(n)`, `citext` and enums are filtered locally. On SQLite pushed
    comparisons use `COLLATE BINARY`, so `NOCASE` and `RTRIM` columns no longer change results.
  - **Timestamps without a time zone are no longer shifted by the session time zone**, on PostgreSQL
    `timestamp` and MySQL `TIMESTAMP`/`DATETIME`. This covers writes, reads and incremental cursors.
    MySQL connections set `time_zone = '+00:00'`.
  - **`DECIMAL(p,s)` values that do not fit are refused** instead of rounded by the database. Reading
    values wider than .NET's decimal rounds the excess fractional digits; values out of decimal's range
    are refused with an error that names the column. Before, the whole read failed.
  - **SQLite type mapping follows type affinity.** Any name containing `INT` reads as Int64, `BIT` as
    Bool, and columns with no declared type or `NUM` are typed from their stored values. Before, `BIT`
    refused the whole table.
  - **Paging always has a total order**: the primary key, or all columns, after the cursor field. Pages
    no longer lose or repeat rows on ties. `page_size` of 0 or less is refused; before, it looped forever.
  - **Unchanged upserts no longer turn into failing inserts.** Drivers that report changed rather than
    matched rows, such as MySQL with `UseAffectedRows=true`, return 0 for an unchanged row.
- `MessageConnector`:
  - Can write: each row is published as a JSON object to the dataset's topic.
  - Passes `ConnectionOptions.CredentialKey` to transports.
  - Refused credentials stop a subscription with state `Failed` instead of retrying forever.
  - Shows a self-healing transport's reconnects in its status (`IConnectionStatusSource`).
  - Configuration errors (missing credential, bad settings) stop a subscription with `Failed`.
  - A second live subscription under a fixed `client_id` is refused.
  - Writes are bounded by `ConnectionOptions.Timeout` (default 30 s).

### Tooling
- `Tools~/unity-test.sh` honours `DATACORE_UNITY_HOST` (host project directory) and
  `DATACORE_UNITY_PACKAGES` (extra host packages, e.g. `com.unity.entities@1.5.0`).

### Heavy compute on WebGL (P9 D)

- Sliced operators: `pagerank`, `label_propagation`, `betweenness_centrality`, `connected_components`,
  `kmeans`, `linear_regression`, `logistic_regression`, `linear_program` (simplex), `resample`,
  `spatial_cluster` and `nearest` run as short steps. Without threads (WebGL) their jobs run on the
  frame loop within `DataCoreFrameLoop.Budget`, with progress and cancellation; results are
  bit-identical to the previous one-go implementation.
- `ISlicedOperator`, `SlicedOperatorBase` and `OperatorSlicer` for writing your own sliced operators;
  `ExecutionOptions.Cooperative` to ask for frame-loop execution on any platform; `DataJob.Slices`
  and `DataJob.LongestSlice` diagnostics.
- `WebWorkerExecutor` (Unity, WebGL): an isolated `IOperatorExecutor` running JavaScript/WASM operators
  in Web Workers. Inputs and outputs are Arrow IPC (`WorkerFrame`); errors become `OperatorException`;
  cancelling terminates the worker. `ArrowWorkerExecutor` is the platform-independent part, for any
  `IWorkerChannel`; `ArrowWorkerExecutor.Declare` and `WithCompute` register worker operators.
- `DuckDbExecutionProvider` and `DuckDbSql`: query plans as DuckDB SQL, run in DuckDB-Wasm in a worker
  (`WebWorkerExecutor.UseDuckDb(moduleUrl)`; DuckDB is loaded from that URL, never bundled). Same rows
  and order as the managed engine; plans it cannot translate with the same meaning stay managed (text
  ordering, `lower`/`upper`/`length`, `LIKE '_'`, float modulo and integer-vs-float comparisons are
  among them). `QueryAsync` works without threads.
- `ProviderConformance`: a query corpus (with non-ASCII text, integers beyond 2^53 and empty results)
  for checking execution providers against the managed engine, and the plans a provider must decline.
- `ArrowExchange.SchemaOf(Apache.Arrow.Schema)`.
- `Tools~/webgl-smoke.sh`: builds a WebGL test scene with Unity in batch mode and runs it in headless
  Chromium (Playwright); not part of CI.

Also:
- `spatial_cluster` no longer queues points that already belong to a cluster (same clusters, less memory).
- The test project compiles loops optimized up front (`TieredCompilationQuickJitForLoops=false`) and
  references DuckDB.NET (tests only).
- `Runtime/Plugins` now ships `System.Runtime.CompilerServices.Unsafe` 6.0: without it every IL2CPP build
  (WebGL, iOS, Android) failed to link Apache.Arrow and System.Collections.Immutable.
- Sliced jobs complete their task with no synchronization context, so `ConfigureAwait(false)`
  continuations run on WebGL instead of waiting for a thread pool that is not there.

## 0.15.0 (P8 — sync, security, editor, platforms)

### New Features
- **Security** (`context.Security`, `AroAro.DataCore.Security`):
  - Principals and identity providers.
  - Role policies (`IPolicyProvider`) over datasets, fields, operations, write-back and workspaces.
  - Sensitive fields (`FieldRoles.Sensitive`): masked for callers who may not read them, never put in
    error messages; exports controlled.
  - Audit log, exportable as a table.
  - Views compute as the principal who defined them.
  - Untrusted operators run only on isolated executors (`IOperatorExecutor`, `GatewayOperatorExecutor`).
  - Gateways and services authorize every caller themselves; their refusals are reported as
    `AccessDeniedException`.
- **Sync** (`context.Sync`, `ISyncProvider`):
  - Offline edits are kept and sent later.
  - Delta and resumable pulls and pushes, committed page by page.
  - Record-level conflict detection; resolution by reject, merge, remote/local wins or custom rules.
  - Partial sync of datasets, workspaces (remote names) and artifacts.
  - `SyncServer` reference service, `HttpSyncProvider`.
- **Storage**:
  - `RemoteStorageProvider` with `StorageServer`: shared stores with optimistic per-dataset commits
    (`StorageConflictException`).
  - `BrowserStorageProvider` for WebGL (IndexedDB, flushed per commit).
  - `InMemoryFileSystem`.
  - `FileStorageProvider` is now marked persistent.
- **Platforms**:
  - Real network transports: `UnityWebRequestTransport`, installed by the Unity host on every platform
    including WebGL, and `HttpClientTransport`.
  - `PlatformValidator` with `IPlatformRequirements`: what will not run on a target, and what to use
    instead.
  - `ProjectExchange.Pack/Unpack`: projects as one zip between devices; async versions.
- **Write-back**: `SourceMode.Synchronization` tracks local edits; they go back to the source only with
  `PushChangesAsync`.
- **Editor — DataCore Studio** (`Window/DataCore/…`): Data Explorer, Connection Manager, Schema Designer,
  Data Inspector (one window per dataset), Graph Inspector, Data Profiler, Query Builder, Query Debugger,
  Dataflow Designer, Parameter, Selection and Binding Inspectors, Workspace Manager, Runtime Monitor,
  Platform Validator and Project Manager. Each tool has a programmatic API (`DataBrowser`, `DataDefinitions`,
  `SchemaDesign`, `Queries.Diagnose`, `Diagnostics.Snapshot`, `Sources.TestAsync`…).
- **Definitions** (`DataDefinitions`): schemas, queries, dataflows and connections authored in the editor,
  loaded by the runtime with `Apply`.
- **Diagnostics**:
  - Per-operator timings (`QueryResult.Profile`, EXPLAIN ANALYZE time).
  - Update rates, query p50/p95, memory estimates.
  - `RuntimeSnapshot.ToJson`.
  - `DataContext.Live`.
- **Query**:
  - Typed column batches (`QueryStream.ColumnBatches`).
  - The legacy `ITabularQuery`/`IGraphQuery` as IR front-ends (`AsTabularQuery`, `AsGraphQuery`).
  - Streams are no longer capped by `MaxResultRows` unless asked.
- **Parquet** (`ParquetFormat`, built in): read and write in managed code on every platform (flat schemas;
  PLAIN, dictionary, RLE and delta encodings; Snappy and GZIP; pages v1 and v2; decimal, date, timestamp,
  string, binary). Checked against files written by pyarrow, and pyarrow reads the files DataCore writes.
- **Substrait** (`Substrait.ToSubstrait` / `FromSubstrait`): the relational IR to and from Substrait plans
  (JSON form): read, filter, project, aggregate, sort, fetch, join and set relations, with standard function
  extensions.
- **Documentation:**
  - README and wiki rewritten for the `DataContext` API.
  - New `Documentation~/Architecture.md`: modules, platform matrix, security boundaries, non-goals.
  - The README's code and the wiki recipes run as tests (`DataCore.Tests~/Docs`).
- Integration tests for every §22 application scenario.
- Resource benchmarks: 5M-row streaming in about 7 MB; flat per-batch stream cost with retention; frame
  budget; coalesced interaction.

### Changes
- **Access rules follow the data:**
  - Workspaces share their base's principal, policies, isolation rules and audit log, so editing inside a
    workspace needs Write as it does on the base.
  - Reading a view needs Read on what the view read; sensitive columns are masked for that reader.
  - `context.Changes` subscribers get masked values when they may not read them.
  - Profiles show only counts for hidden fields, and validation reports withhold sensitive values.
  - Sync pushes and source write-back require ReadSensitive on the sensitive fields they send.
- **Services are not fail-open:**
  - `SyncServer` and `StorageServer` with policies but no identity provider treat callers as `anonymous`.
  - `StorageServer` checks each touched dataset itself: version, Write/Create/Drop rights (creating a
    dataset now needs `Create`), and unique names.
- **Sync:**
  - Edits made while a push is in flight are no longer lost; the same applies to `DataSource.PushChangesAsync`.
  - Only network failures report `offline`; other errors are thrown.
- `ColumnBatch.Values` keeps exact values; `ColumnBatch.Decimals()` is new.
- `ProjectExchange.Unpack` limits the unpacked size (`MaxUnpackedBytes`).
- `Schema.Builder().Key(...)` called twice builds a composite key (previously the second call replaced the first).
- An HTTP 401/403 from a service is an `AccessDeniedException` (was a `ConnectorException`).
- Faster value hashing and comparison (same-type fast paths): inserts are about 5× faster.

## 0.14.0 (P7 — more data models, profiling, validation)

### New Features
- **Spatial** (`AroAro.DataCore.Models`): a built-in `Geometry` type (points, lines, polygons with
  holes, multi-geometries; GeoJSON and WKT; bounds; CRS), `st_*` functions (point, distance in metres
  for EPSG:4326, intersects, within, contains, dwithin, area, length, centroid, bounds, transform),
  spatial joins through ordinary joins, CRS reprojection (EPSG:4326 ↔ 3857 built in, others
  registrable) with mismatched coordinate systems refused rather than mixed, spatial selections
  (`selection.SetSpatial(area)`), GeoJSON files as spatial datasets.
- **Documents**: `json_get`/`json_number`/`json_length`, the `explode` plan node (lists or JSON arrays),
  `flatten_json`, text search (`text_match`, `text_score`).
- **Vectors**: `cosine_similarity`, `l2_distance`, `dot_product`; Top-K via ordering and limit.
- **Tensors**: a built-in `tensor` type (shape, dtype, axes; slicing, indexing, reductions, element-wise
  ops, matmul) and `tensor_*` functions.
- **Assets**: `context.Assets` describes, opens (streaming) and reads `BlobRef`s through the platform;
  DataCore never decodes media.
- **Data models** (`context.Models`, `IDataModelProvider`): time series, spatial, document, tensor and asset
  readings of tables; `TimeSeries` helper (ranges, windows, latest).
- **Operators**: time series (`smooth`, `trend`, `anomaly_detection`, `forecast`, `asof_join`), spatial
  (`spatial_cluster`, `grid_aggregate`, `nearest`), cross-model (`table_to_graph`, `graph_to_table`),
  machine learning (`kmeans`, `logistic_regression`, `predict` with registered `IInferenceModel`s,
  `embed` with `IEmbeddingProvider`s), optimization (`linear_program`; built-in simplex, `ILinearSolver`).
- **Cross-model entities**: `context.Entity(type, id)` gathers an entity's attributes, related graph
  nodes, history and locations through explicit identity mappings; `context.EntityJoin`.
- **Profiling** (`context.Profiles`, `DataProfile`, `IDataProfiler`): numeric, categorical, text,
  temporal, spatial and graph profiles; exact or sampled (flagged); cached per version.
- **Validation** (`context.Validation`, `IDataValidator`): schema constraints, foreign keys, rules (not
  null, unique, range, pattern, allowed values, cross-field expressions), unit and CRS consistency;
  issues written to a queryable `_validation` table. Agent tools `get_profile` (full) and `validate_data`.
- **Sampling**: `Query.Sample(n, seed)` / `SampleFraction` (reproducible with a seed).
- `Dataset.LastModified`; list literals infer their element type.

## 0.13.0 (P6 — connectors and live data)

### New Features
- **Connectors** (`AroAro.DataCore.Connectivity`): `IDataConnector` (Describe, Connect, Discover,
  GetSchema, Read, Subscribe, Write — all cancellable) with declared capabilities (read, write,
  paging, pushdown, subscribe, incremental, query execution) and consistency boundary; a connector
  registry (`context.Connectors`) for third parties.
- **Sources** (`context.Sources.Register`): Import (never overwrites silently: Fail/Replace/Append/Upsert),
  Reference (read on demand; filters and limits pushed down; paged, so large remote data is never
  copied whole), Cached Reference (TTL, serves the cache offline), Scheduled Refresh, Live Subscription.
  External sources are read-only unless `AllowWrite`; their writes cannot join a DataCore transaction.
- **Built-in connectors**: files (CSV, TSV, JSON, JSONL, GeoJSON, GraphML → graphs, Excel .xlsx;
  encoding/delimiter/header options), HTTP/REST (paging styles, bearer/api-key/basic auth from the
  credential store, retry with backoff and Retry-After, incremental reads, polling subscriptions),
  the DataCore HTTP Gateway (client and transport-free `GatewayServer`; pushdown and whole plans run
  remotely as a remote engine), SQL databases through ADO.NET (`SqlConnector` + dialects: SQLite,
  PostgreSQL, MySQL, SQL Server; semantics-preserving filter pushdown, paging, guarded writes),
  messages over transports (`MessageConnector`), compute results, in-memory arrays. Runtime assembly:
  C# collections, DataFrames, Arrow IPC files, WebSocket and SSE transports (`UseRuntimeConnectivity()`).
  Unity: NativeArray columns.
- **Formats** (`context.Formats`, `IDataFormatProvider`) for reading and export.
- **Transports** (`IDataTransport`, `context.Transports`): WebSocket, SSE, and an in-process broker
  with MQTT-style topics (app, game and simulation events as a source); MQTT/OPC UA clients plug in.
- **Streams** (`context.Streams`, §10): event, processing and presentation time kept apart;
  de-duplication, allowed lateness with watermark, retention by age and count, upsert by key or
  append; overflow policies KeepAll (default), CoalesceByKey, DropOldest (counted), Backpressure;
  independent compute and publish cadences; `StreamReplay`; windows via `time_bucket`; stream–static
  and stream–stream joins through ordinary queries.
- **Time ranges**: `TimeRange` (absolute or relative such as `LastHour`), `Query.WithinTimeRange`
  (finds the event_time field by role), `in_time_range` and `time_bucket` functions.
- **Operators**: `resample` (time series to fixed intervals with fill).
- **Incremental evaluation**: views that count/sum/min/max one dataset absorb appended rows without
  recomputing; other changes recompute as before.
- **SPEC §22**: `DataCoreContext.Create()`, `view.Compute(op)`, `workspace.ComputeAsync(op, new { … })`,
  `workspace.SaveAsync()`; the example runs as written. Workspaces read their base's reference sources.
- **Unity**: `DataSourceComponent`, `DataStreamComponent`.

### Review fixes (PR #175)
- Remote execution never ships plans that depend on local state (parameters, list parameters,
  selections, subqueries); they run locally instead.
- Gateway: `limit` means rows still wanted on both sides; limit 0 and bad tokens are handled (400s,
  no endless paging). HTTP paging stops on repeated tokens and after `max_pages`.
- Incremental cursors take the field's real maximum (numbers as numbers); SQL incremental reads are
  not split into pages (no rows lost between equal cursor values); the cursor is bound with the field's
  type; paged SQL reads have a stable order; string range filters are not pushed down (collation);
  SQL writes accept appends only.
- Cached references keep the cache as offline fallback after a refresh request.
- Messages: a bad message is skipped and reported, never thrown at the publisher; undeclared
  numbers are float64; reconnects never leave two live connections. SSE connections close on dispose.
- Streams: keyed state follows the latest event time (late events do not roll it back; counted as
  `Superseded`); a bad event is counted `Invalid` while the rest of its batch is stored; text event
  times are parsed, never replaced by now; batches are applied one at a time, in order; waiting
  producers are not counted twice as rejected.
- `resample` linear fill handles leading gaps; `time_bucket` aligns to the Unix epoch; time ranges are
  `[from, to)` for absolute and relative ranges; xlsx cells without references are read in order;
  CSV columns with leading zeros stay text. `DataSourceComponent` cleans up if disabled while connecting.

## 0.12.0 (P5 — workspaces, projects, versions, lineage)

### New Features
- **Workspaces** (`context.Workspaces`, `AroAro.DataCore.Workspaces`): fork the data (or another
  workspace) into an isolated `DataContext`. Records and indexes are shared copy-on-write, so a
  fork costs no record copies; nothing a workspace does reaches the base until merged. Create,
  import, copy and drop datasets; checkpoints and rollback (as new versions, so views update);
  compare (per dataset, record and field); three-way merge with field-level conflict detection and
  a `ConflictPolicy` (`Fail`, `PreferSource`, `PreferTarget`, `Custom`); controlled publication
  with an approval hook; an operation history.
- **Sessions** (`context.Sessions.Start(user, kind)`): users, app instances or agents; open several
  workspaces, hold variables and jobs; ending a session cancels its jobs, workspaces stay.
- **DataProject** (`.dcproject`): an open, versioned directory of JSON files — manifest, schemas,
  datasets, named queries, dataflows (views), parameters, selections, entity mappings, sources,
  workspaces (with fork points and checkpoints, so they can still be merged after reopening),
  pinned versions, lineage and artifacts. Format migrations run on open; newer formats are refused.
  No Unity scene or UI state is stored.
- **FileStorageProvider**: plain JSON files through the platform `IFileSystem`; a commit switches
  the catalog last, so a crash leaves the previous state. Passes the storage contract suite.
- **Lineage** (`context.Lineage`): every operator run and materialization records sources and
  versions, query or operator (with version), parameters, times, seed, backend and environment;
  record-level mapping where an operator provides it (`deduplicate`); upstream/downstream;
  `Check` marks results that cannot be reproduced exactly (source version gone, unseeded
  non-determinism, external services). `context.Queries.Materialize` records query lineage.
- **Version pinning** (`context.Versions.Pin`): keep a dataset version; query it as `name@vN`.
- **Artifacts** (`context.Artifacts`): reports, exports, files, models and dataset references,
  kept apart from datasets, with lineage.
- **Schema migrations** (`SchemaMigration`, `DataTable.Migrate`): rename, add, drop, convert,
  compute — atomic, recorded on the dataset, serializable.
- **Simulation**: `SimulationOperator` base (scenarios → steps → trajectory) and the built-in
  `sir_epidemic` (RK4).
- **Agent tools**: workspaces (`create_workspace`, `compare_workspaces`, `merge_workspace`,
  checkpoints), provenance (`get_lineage`, `get_versions`, `pin_version`, `execution_history`),
  artifacts; every data tool takes an optional `workspace`.
- **Unity**: `DataWorkspaceComponent` — components below it work in a workspace.

### Review fixes (PR #174)
- Datasets installed with records (merged from workspaces, opened from projects) are persisted
  with their records in the same commit (no empty tables after reopening a persistent root).
- `.dcproject`: directories are named by id, never by user-chosen names (no collisions, no `..`
  escapes; ids are checked on open); parents are written before child workspaces; custom types
  are saved through the context's type resolver.
- `FileStorageProvider`: numbered catalogs — the newest complete one wins on open, so a crash while
  writing leaves the last committed state; a lock file refuses a second context on the same directory.
- Lineage keeps recording past its 10,000-record cap.
- Merge: optimistic version checks with re-planning (writes made during a merge are not lost);
  renames and description changes merge; datasets created on both sides with one name, edges left
  without their node and unique violations are reported as conflicts (`ConflictKind.Constraint`)
  instead of throwing or corrupting; the same schema change on both sides is not a conflict.
- Rollback drops datasets before restoring others (drop-and-recreate under one name works).
- Composite selections stay composite in forks; disposed workspaces leave their manager.
- `DataTable.Migrate` refuses to run inside a transaction; foreign keys follow renamed fields.
- Pins are tied to dataset identity; `remove_workspace` needs mutation rights.
- Unity: a disabled `DataWorkspaceComponent` still isolates the components below it; `removeOnDestroy`
  only removes a workspace the component created.

### Deprecated — migration from the legacy API
The legacy API is marked `[Obsolete]` and will be removed in a later major version:

| Legacy | Use instead |
| --- | --- |
| `DataCoreStore`, `IDataStore` | `DataContext.Create(new DataContextOptions { Storage = new LiteDbStorageProvider(path) })`; `context.Datasets` |
| `ITabularDataset` | `DataTable` (`context.Datasets.CreateTable(name, schema)`), `Query.From(name)` |
| `IGraphDataset` | `DataGraph` (`context.Datasets.CreateGraph`), `Query.Neighbors`, `ShortestPath`, graph operators |
| `ISession` (`CreateSession`, `PersistDataset`) | `context.Sessions.Start(...)` for runtime state; `context.Workspaces.Fork(...)` for isolated changes, then `MergeIntoBase()` to persist them |
| static `DataCoreEventManager` | `context.Changes.Subscribe(...)` — scoped to a context or workspace, disposable |
| `IAlgorithm` pipelines | still supported; wrap with `LegacyAlgorithmOperator` to use them as operators |

## 0.11.0 (P4 — operators, agent interface, Unity integration)

### New Features
- **Operators** (`AroAro.DataCore.Compute`, `context.Operators`): `IDataOperator` with a
  self-describing `OperatorDescriptor` (typed input/output ports for tables, graphs and scalars,
  parameters, cost hint, backends, platforms, determinism, side effects, incremental support),
  `Validate`, async cancellable `ExecuteAsync` and `OutputSchema`. Third-party operators register
  next to the built-ins and appear in the catalog and extension registry. Aliases
  (`community-detection` → `label_propagation`, …).
- **Built-in operators**: data processing (`deduplicate`, `fill_missing`, `normalize`, `one_hot`,
  `clean_text`), statistics (`describe`, `correlation`, `linear_regression`, `t_test` — Welch),
  graph analytics (`pagerank`, `degree_centrality`, `betweenness_centrality`,
  `connected_components`, `label_propagation`, `shortest_paths`).
- **Jobs** (`context.Jobs`): `DataJob` with status, progress, cancellation, timeout and seed;
  backend selection by `ExecutionOptions` (`PreferredBackend`, `MemoryBudgetMB`,
  `AllowRemoteExecution`, `AllowSideEffects`) that fails with `CapabilityNotSupportedException`
  rather than falling back or sending data to a remote backend; `Materialize` saves an output as a dataset.
  `context.Compute.ExecuteAsync(operatorId, input, options)` runs the SPEC §17.2 example as written.
- **Operators in plans**: the `compute` plan node runs an operator inside a query or view, so
  multi-input/multi-output operators compose with queries and update reactively.
- `LegacyAlgorithmOperator` runs existing `IAlgorithm`s as operators.
- **Agent interface** (`AroAro.DataCore.Agent`): `AgentToolbox` exposes discovery, schema,
  profile, relationships, query validate/explain/execute, operators, jobs, mutation, parameters,
  selections, materialize and export as tools with JSON Schemas, over the same public API as
  application code. Mutation is off by default; errors are structured.
- **MCP and HTTP adapters** in the separate, opt-in `AroAro.DataCore.AgentAdapters` assembly:
  `McpServer` (JSON-RPC 2.0, stdio) and `HttpApiAdapter`/`HttpApiHost` (optional bearer token,
  loopback by default). Apps without AI features need no LLM SDK, key or agent runtime.
- **Unity components** (`AroAro.DataCore.UnityIntegration`): `DataContextBehaviour` (component,
  scene or application scope; disposed with its owner), `DataViewComponent`, `DataEntityBinding`
  (stable identity; scene ↔ selection both ways), `DataPropertyBinding` (field → transform,
  material color/float via property blocks, visibility; linear, gradient, categorical mapping),
  `DataParameterBinding` and `DataSelectionBinding` (UnityEvent/uGUI wiring),
  `DataOperatorComponent`, `DataBatchExport` (NativeArray, ComputeBuffer, instancing matrices),
  UI Toolkit data sources on Unity's own runtime binding (2023.2+). `DataCoreEditorComponent.SharedContext`
  gives the application context.
- `IDataBindingAdapter` (Core) with Unity adapters for Transform, Renderer and GameObject.
- Sample datasets through the extension registry (`context.Samples`): `anscombe`, `sensor-network`.

### Review fixes (PR #173)
- Operators inside queries and views (`compute` nodes) follow the job policy: no side-effect
  operators, backend chosen under the query's `AllowRemoteExecution` (else `CapabilityNotSupportedException`),
  memory budget via `QueryOptions.MemoryBudgetMB`; parameters and fields are checked by `Validate`/`Explain`.
- Agent: read-only toolboxes cannot run operators through `execute_query`/`export_result`;
  `AllowRemoteExecution` reaches queries; `InvokeJson` never throws; `run_operator` waits at most `MaxWait`.
- MCP: non-object params/arguments → -32602; any internal failure → -32603 (the stdio loop survives).
- HTTP: a bearer token is generated unless anonymous access is chosen; requests with an Origin are
  refused and posts must be JSON; requests are served concurrently.
- Views can be operator inputs; the memory budget is checked before inputs are read (dataset and query inputs).
- Operators: `linear_regression` standardizes features (large offsets and tiny units both work);
  output schemas keep keys and roles; `normalize` ignores duplicate fields; `one_hot`, `correlation`,
  `fill_missing` and `linear_regression` validate more before running; aliases of aliases resolve;
  remote providers are recognised by `IsRemote`, not by name.
- Unity: a binding that hides its own GameObject can show it again; shared binding views are released
  with their last binding; views stay while others subscribe; `DataEntityBinding.Bind` re-follows;
  `DataOperatorComponent` replaces its output only after the new table is built and reports cancellation.

## 0.10.0 (P3 — reactive runtime)

Views that stay up to date, parameters and selections that drive them, in
`AroAro.DataCore.Reactive` (Core).

### New Features
- **`DataParameter`** (`context.Parameters`): typed, validated (allowed values, bounds,
  nullability), versioned, with change history and source. Queries reference them by name or
  by passing the parameter object (`Where("region", Equal, regionParameter)`).
- **`DataSelection`** (`context.Selections`): point, predicate, range, graph and composite
  (union/intersect/difference) selections over stable ids or conditions, with version, change
  history and source; JSON save/restore. In queries: `WhereIn(field, selection)`, `FilterBy`,
  `ExcludeBy`, `HighlightBy`, `CompareBy`, `Query.ExpandBy` (graph), `Query.DrillThrough` and
  `Query.DrillDown`. An empty selection matches everything (cross-filter default).
- **`EntityIdentity`** (`context.Identity`): entity mappings declared by schemas (field role
  `entity_id` + semantic type) or registered (`Map`, with key conversion); never inferred from
  equal values. Entity-typed selections apply through the mapping; `Resolve` finds an entity
  across datasets.
- **`DataView`** (`context.Views.Define/Create`): a stable, continuously updated query result.
  Dependencies are discovered from each run (datasets, parameters, selections, upstream views);
  changes invalidate dependents; identical definitions share one computation; views without
  subscribers compute lazily; a new computation cancels the running one and an older result
  never overwrites a newer one; the previous result stays available while stale. Refresh
  policies: auto (with debounce and throttle), manual, interval, on demand, TTL; `Views.Batch()`
  updates once after a group of commits. Views can read views; cycles are rejected —
  feedback uses `Dataflow.Iterate`.
- **Scheduling**: background computation where threads exist; cooperative, frame-sliced
  computation where they do not (WebGL). `DataCoreFrameLoop` delivers main-thread updates
  within a per-frame budget (default 2 ms); the Unity integration pumps it every frame.
- **Cache**: results count against `Views.MemoryBudgetBytes`; unsubscribed results are released
  least-recently-used first and recomputed on demand.
- **`DataDiagnostics`** (`context.Diagnostics`): query counters, view states, cache size and a
  bounded log of structured events.
- `table.Query()` returns a query bound to its context (`await query.ExecuteAsync()`); the
  `extend` and `alias` plan nodes; untyped `NULL`.

### Review fixes (PR #172)
- Every reactive input now carries a global, never-reused stamp (`DataStamp`): datasets,
  parameters, selections, entity mappings and view results. Views record the stamp of what they
  actually read (a view read as a source is captured together with its stamp), so a removed and
  re-created parameter or view of the same name, or an upstream change during a computation,
  always invalidates. `ViewUpdate.InputVersions` holds these stamps; `ViewUpdate.Sequence` orders updates.
- Invalidation flows down view chains: a subscribed view over an unsubscribed view sees data changes.
- View cycles are rejected when a view is defined (`A → B → A`), not only when they recompute on one thread.
- A view whose computation failed recomputes on any later change (its inputs are unknown).
- `MinInterval` is a trailing throttle (no starvation, no blocked thread, honoured cooperatively too).
- Shared computations are keyed by query options as well; `Define` and `Constrain` are atomic.
- Disposed views never compute or deliver again (debounce, batch end, `Refresh`, queued main-thread callbacks).
- Interval views without subscribers stay lazy; subscribed auto views with a TTL recompute when it expires.
- `Subscribe(Action<QueryResult>)` delivers every new result once, also one that is stale on arrival.
- Selections: empty operands are the identity of intersection (an unbrushed chart no longer clears
  every other chart); graph selections keep node and edge ids apart and `ExpandBy` starts only from
  nodes; entity-typed selections work on aliased scans; mapping changes invalidate views; parameter
  and selection names may not collide.

## 0.9.0 (P2 — portable queries)

A serializable query IR with a planner, a managed reference engine and pushdown, in
`AroAro.DataCore.Plan` (Core) — `context.Queries`.

### New Features
- **Query IR** (`PlanNode`, `ScalarExpr`): scan, values, filter, project (computed columns, casts),
  aggregate (count/sum/mean/min/max/variance/stddev/median/first/last, DISTINCT, custom
  aggregates), sort, limit/offset, distinct, joins (inner/left/right/full/semi/anti, ON or
  USING), union/intersect/difference (with ALL), window functions (row_number, rank,
  dense_rank, lag, lead, cumulative and rolling aggregates), pivot/unpivot, graph neighbors
  (BFS/DFS, depth range, edge type), shortest path (hops or weights), pattern matching, IN/EXISTS
  subqueries, CASE, parameters, extension operators. Plans are JSON; the compact form of the
  spec's example (`{"field":…,"op":"eq","parameter":…}`) is accepted.
- **Front ends**: fluent C# (`Query.From(…).Where(…).GroupBy(…).Aggregate(Agg.Sum(…))`, keyset
  paging with `PageAfter`/`NextCursor`) and a SQL SELECT subset (`context.Queries.ExecuteSql`).
- **Planning**: type checking against schemas, capability matching (`CapabilityNotSupported`
  when nothing can run a node), rule-based rewrites, key and index lookups, `Explain()` with
  per-operator engines and row counts.
- **Pushdown**: `IQuerySource`/`IPushdownSource`; `LiteDbQuerySource` runs filters and limits
  inside LiteDB and is verified against the managed engine. `IExecutionProvider` runs whole
  subtrees on another engine. Remote sources and providers need `AllowRemoteExecution`.
- **Safety**: result-row, scanned-row and time limits, cancellation, classified errors
  (`validation_error`, `execution_error`, `limit_exceeded`, `timeout`, `access_denied`,
  `capability_not_supported`), an `IQueryAuthorizer` hook, exact decimal arithmetic and
  integer overflow errors.
- **Results**: columnar access (`Column<T>`), batch streaming (`Stream`), async execution, dataset
  versions read, determinism flag; Arrow `RecordBatch` and IPC exchange (`ArrowExchange`, lossless).

### ⚠️ Behaviour change
- `ITabularDataset.ExecuteRaw` (raw LiteDB SQL) is disabled by default; set
  `RawQueryPolicy.Enabled = true` (or `using (RawQueryPolicy.Allow())`) to opt in.

## 0.8.0 (P1 — core data model)

A new data model in `AroAro.DataCore.Model` (Core assembly), built to the target spec. The
existing `DataCoreStore` / `ITabularDataset` API is unchanged and keeps working; it will be
deprecated once the new model covers queries and sessions (CHECKLIST 0-05).

### New Features
- **`DataContext`** — an isolated environment owning datasets, catalog, change feed,
  transactions and storage. Several contexts can run side by side and share nothing.
- **Type system** (`DataType`, `DataValues`): bool, (u)int32/64, float32/64, decimal, string,
  categorical, date, time, timestamp (UTC instants, zone metadata), duration, uuid, entity id,
  list, struct, map, coordinate, binary, blob reference, and custom types via
  `IDataTypeProvider`. Writes convert only losslessly (no int64 above 2^53 into float64, no
  decimals through double, no implicit string parsing); `DataValues.Cast` parses and formats
  explicitly. `null` is the single missing value; NaN/∞ in float fields become `null`.
- **`Schema`** with field roles (primary key, event time, …), units, semantic types, CRS,
  descriptions, sources, defaults, nullability, uniqueness, indexes, foreign keys, metadata
  and a version; JSON form follows the spec's example. `SchemaCompatibility` classifies changes.
- **`DataTable`** — records keyed by primary key (or a generated key), never by position:
  `Insert/InsertMany/Upsert/Patch/Delete/DeleteWhere/Replace/AlterSchema`, `Find`, `FindBy`,
  immutable `Snapshot()`. Batches are atomic.
- **`DataGraph`** — nodes keyed by id; edges with their own id and type, multi-edges allowed;
  removing a node removes its edges atomically.
- **Transactions** — `BeginTransaction`/`Transact`: atomic across datasets, read-your-writes,
  invisible to others until commit, optimistic conflict detection (`DataConflictException`),
  and a failed storage commit leaves memory unchanged.
- **Change sets** — every commit publishes `DataChangeSet`s (dataset, base/new version,
  operation, record changes, event time, received time, source) on the context's `Changes`
  feed; subscriptions are disposable and end with the context.
- **`DataCatalog`** — datasets and other resources with schema and metadata; search by text,
  kind, tag, semantic type, field role, metadata.
- **Storage providers** — `IStorageProvider` with `InMemoryStorageProvider` (reference) and
  `LiteDbStorageProvider` (Direct mode, works on Android/Quest); both pass the same contract
  tests, including exact round trips of every type. Records load lazily per dataset.
- **Platform** — `IDataPlatform` (capabilities, scheduler, file system, network, compute,
  credentials); the Unity integration describes the running platform. Missing services raise
  `CapabilityNotSupportedException`.
- **`ExtensionRegistry`** — extensions declare point, name, version, capabilities, platforms
  and dependencies.

## 0.7.0 (P0 — engine-independent Core)

The package is now four assemblies, so the data model and query engine can run without Unity
(servers, tools, tests) and cannot accidentally depend on LiteDB or UnityEngine.

| Assembly | Folder | Contains | References |
| --- | --- | --- | --- |
| `AroAro.DataCore.Core` | `Runtime/Core` | contracts, in-memory engine, expressions, events, platform hooks | nothing (no UnityEngine) |
| `AroAro.DataCore.LiteDb` | `Runtime/LiteDb` | LiteDB storage | Core, `LiteDB.dll` |
| `AroAro.DataCore.Runtime` | `Runtime/Composition` | `DataCoreStore`, Session/DataFrame | Core, LiteDb, DataFrame DLLs |
| `AroAro.DataCore.Unity` | `Runtime/Unity` | components, importers, samples, Unity wiring | all of the above, UnityEngine |

### ⚠️ Migration
- **Assembly references.** An asmdef that referenced `AroAro.DataCore` must now reference the
  assemblies whose types it uses — usually `AroAro.DataCore.Core` and `AroAro.DataCore.Runtime`,
  plus `AroAro.DataCore.Unity` for `DataCoreEditorComponent`, importers and samples. Unity asmdef
  references are not transitive, so referencing only `.Unity` does not expose Core types.
  Projects without asmdefs (Assembly-CSharp) need no change.
- **Session event arguments.** `SessionDatasetAddedEventArgs.Session` and the other session event
  arguments are typed `ISessionInfo` (`Id`, `Name`). Cast to `ISession` for the rest:
  `if (e.Session is ISession s) ...`.
- **Logging.** Core and LiteDB log through `DataCoreLog`. Inside Unity (edit and play mode) it goes
  to the console as before; elsewhere warnings go to standard error. Call `DataCoreLog.SetSink`
  to redirect.
- **Paths.** Relative database paths resolve against `DataCoreHost.PersistentDataPath`
  (`Application.persistentDataPath` in Unity, also in edit mode; the current directory elsewhere).
  If you create a store in your own `SubsystemRegistration` callback, call
  `UnityHostBootstrap.InstallHost()` first.

### Changes
- Async helpers run through `DataCoreScheduler` instead of `Task.Run`; on WebGL work runs inline
  and timers (the LiteDB metadata idle flush) fire from the player loop. Previously the idle-flush
  timer never fired on WebGL.
- Relative database paths are normalized (`Path.GetFullPath`).
- Architecture tests check the asmdefs and the compiled IL: Core references only the base library
  and uses no threads, file system, sockets, reflection or runtime code generation; LiteDB and
  the composition layer use no raw threads or timers.
- The headless test project builds the real assemblies (`Build~/*.csproj`, one per asmdef)
  instead of compiling sources against Unity stubs.

### Removed
- `CaliforniaHousingDatasetCacheTests` (needed Unity's `Resources`); sample datasets are rebuilt on
  the extension registry in a later phase.

## 0.6.0 (Query pushdown — filtering and grouping near the data)

Queries used to materialise every row before looking at any of them, and the indexes
`CreateIndex` created had never been used by anything. Filters and simple groupings now run
inside LiteDB when — and only when — the engine can be shown to give the same answer as the
in-memory reference.

### New Features
- **`LiteDbPredicateCompiler`** compiles a `Predicate` tree into a LiteDB `BsonExpression`, or
  declines. It targets `PredicateEvaluator`/`ValueComparison` semantics exactly: string tests go
  through an anchored, escaped `IS_MATCH` so they stay **ordinal and case-sensitive** even though
  the database collation is neither; missing values are excluded explicitly, because a BSON null
  sorts below every number and NaN below that; and numeric operands are bound as doubles so no
  comparison routes through `decimal` (which rounds to 15 digits and throws on NaN).
- **`LiteDbTabularQuery` runs its filters in the engine** when every filter on it has an
  equivalent predicate form and the compiler accepts the whole tree — otherwise it behaves
  exactly as before. `Count()` and `Any()` no longer scan and materialise the collection, and
  `Skip`/`Limit` are applied by the engine (ordered by row index, so an unordered page still
  means the same rows) when no explicit ordering has to happen first.
- **`LiteDbTabularDataset` implements `IAggregatePushdown`.** A single plain grouping key — or
  none — with `Count`, `Min` and `Max` measures compiles to LiteDB SQL. Everything else declines
  and falls back to `InMemoryAggregateQuery`: multiple keys (LiteDB accepts one group
  expression), date truncation and binning (date parts evaluate in local time, and there is no
  `FLOOR`), `Sum`/`Average`/`StdDev` (fold order and Welford), `Median` and `CountDistinct` (no
  SQL form). `HAVING`, ordering and the limit are applied to the returned groups with the
  reference's own rules.
- **Column facts are verified, not assumed.** Before compiling an ordering or text comparison the
  backend asks storage whether the column holds only doubles, or only strings — never the declared
  column type, which nothing enforces. Verdicts are cached and dropped on any write.
- **A pushed-down grouping is checked before it is returned.** Under the default collation LiteDB
  can group two ordinally different keys together, or split one key across two groups; both are
  detected from the result and discard the pushdown rather than draw a chart with the wrong bars.

### Notes
- Group order is only defined when the query asks for one. Without `OrderBy`, the pushed-down path
  returns groups in key order and the in-memory path in first-seen order.
- `WhereStartsWith` compares ordinally now, matching its documented contract and every other
  string test in the package; it used to use the current culture.

## 0.5.0 (Correctness — silent wrong answers)

Every item below previously produced a **wrong answer with no exception and no log**.
Several of them change observable behaviour; the ⚠️ entries are the ones most likely to
surprise existing users.

### Bug Fixes
- **`LiteDbTabularDataset.AddRow` / `AddRows` / `UpdateRow` never registered columns.** `_metadata.Columns`
  stayed empty, so `ColumnNames` was empty and `Query().ToDictionaries()` returned rows with **zero keys**.
  Row keys are now registered as columns with the type inferred from the value (a key first seen as `null`
  registers as `Unknown` and is upgraded when a typed value arrives).
- **`LambdaFilteredQuery` silently dropped its predicate.** `OrderBy` / `Skip` / `Limit` / `Page` / `Select`
  returned `_inner`, discarding the wrapper and therefore the lambda filter — the class's own XML-doc example
  was exactly the broken path. The wrapper now owns ordering/paging/projection and applies them *after*
  the lambda filter. Stacking `.Where(lambda)` calls no longer nests wrappers.
- **`Where(col, QueryOp.EndsWith, v)` returned ALL rows in-memory.** The `switch` had no `EndsWith` case and
  fell through to `_ => this` (i.e. "add no filter"). Every `QueryOp` member is now either implemented or
  throws `NotSupportedException` — in `TabularData.Where`, `InMemoryTabularQuery.Where`, `BsonValueComparer`
  and the in-memory graph query.
- **NaN poisoning.** A single blank CSV cell turned a column's `Sum`/`Mean`/`Min`/`Max`/`Std` into `NaN`, and
  defeated `MinMaxNormalize`'s `<`/`>` min–max scan so that `colMin` stayed at `double.MaxValue` and the
  else-branch mapped the **entire column** to `rangeMin` — silently flattening a measure to a constant.
- **`TabularData.GetNumericColumnRaw` aliasing.** The in-memory backend returned its internal array while the
  LiteDB backend returned a fresh one, so `MinMaxNormalizeAlgorithm` and `DataFrameConverter` handed live
  internal storage to a *new* dataset. Both backends now return a caller-owned snapshot.
- **In-memory graph `QueryOp.Eq`** used boxed `Equals`, so a queried `int 30` never matched a stored `double 30.0`.

### Behaviour changes (⚠️ breaking)
- ⚠️ **`Page()` is now 1-based in both backends.** It was `skip = n * size` in `TabularData` and
  `skip = (n - 1) * size` in `LiteDbTabularQuery` — the same call returned a different page depending on the
  backend. 1-based won (it matches the LiteDB backend, the editor windows and the existing tests).
  `pageNumber < 1` or `pageSize < 1` now throws `ArgumentOutOfRangeException` instead of silently paging wrong.
- ⚠️ **Equality is exact and cross-type.** LiteDB used a `< 0.0001` tolerance, so `WhereEquals("id", 1000)`
  matched a stored `1000.00005`; the in-memory backend used `Equals(boxedInt, boxedDouble)`, so
  `WhereEquals("age", 30)` **never** matched a stored `30.0`. Both now coerce to `double` and compare exactly
  (`WhereIn` too). Tolerant matching is opt-in via the new `WhereApproxEquals(column, value, epsilon)`
  extension. Two `NaN`s compare equal (NaN is the missing marker). `DateTime` equality no longer falls through
  to a string comparison, and the last-resort string fallback is now culture-invariant.
- ⚠️ **Single missing-value policy (`MissingValue`).** Missing numeric cells are `double.NaN` everywhere
  (`TabularData.ImportFromCsv` used to write `0`, which silently biased averages); missing string cells are
  `null`. **Every** aggregate — dataset-level and query-level, both backends — now skips non-finite values
  instead of propagating them, returning `0` when a column has no finite value. `AddRow` no longer coerces a
  missing numeric cell to `0.0` or a missing string cell to `""`.
- ⚠️ **`ToRowIndices` semantics unified.** It returns **dataset row indices**, aligned item-for-item with
  `ToDictionaries()`, and applies the same ordering and paging. `LambdaFilteredQuery` used to return the
  position within the filtered list (0, 1, 2 …) — feeding that to `GetRow` read unrelated rows — and
  `InMemoryTabularQuery` used to ignore `OrderBy`/`Skip`/`Limit` here while honouring them in `ToDictionaries`.
- ⚠️ **`TabularData.GetNumericColumnRaw` now allocates.** It returns a copy. Hot paths that need the old
  zero-copy behaviour can use the new, explicitly-named `TabularData.GetNumericColumnBuffer` — documented as
  aliasing the dataset's live storage.
- ⚠️ **`TabularData.AddRow`/`UpdateRow` register unseen keys as new columns** (back-filled with missing values)
  instead of silently discarding them. Column-type inference no longer treats `DateTime` as numeric.
- **`ITabularDataset` gained `int CountMissing(string column)`** — the observable counterpart of "aggregates
  skip missing values". Breaking only for code that *implements* `ITabularDataset` outside the package.
- **`QueryOp` gained `IsNull = 10` and `IsNotNull = 11`**, so `WhereIsNull`/`WhereIsNotNull` are finally
  reachable through the `QueryOp` overload. Both match a stored `null` *and* a non-finite number.

### New Features
- **Opt-in main-thread event delivery.** Every `DataCoreEventManager.Subscribe*` now takes
  `onMainThread: bool = false`. Events are raised on whatever thread mutated the data — including the
  thread-pool thread inside `AddRowsAsync`/`ImportFromCsvAsync` — and calling a Unity API from there crashes
  outright on Android/IL2CPP (Meta Quest). Passing `true` marshals the callback through the new
  `DataCoreMainThread`. `Unsubscribe*` needs no extra argument.
- **`DataCoreMainThread`** — a dependency-free dispatcher built only on `SynchronizationContext`. It captures
  the main thread via `[RuntimeInitializeOnLoadMethod]` when Unity is present. **With no player loop
  (edit mode, unit tests, headless) nothing is captured and callbacks run synchronously in place**, so
  `onMainThread: true` never drops or defers an event in those hosts. Manual hosts can call
  `Capture()` / `Pump()` / `Reset()`.
- **`MissingValue`** — the documented package-wide null policy plus NaN-skipping aggregate helpers that report
  the excluded count.
- **`ValueComparison`** — the shared, backend-independent equality/ordering rules.
- **`WhereEndsWith` and `WhereApproxEquals` extension methods** on `ITabularQuery`.
- **`MinMaxNormalize` metrics** gained `missingValues` (total) and a per-column `missingValues` detail;
  missing cells pass through to the output as `NaN` instead of being scaled.

## 0.4.1 (Phase 3 — Cleanup & Bug Fixes)

### Bug Fixes
- **CopyGraphData**: Fixed edge properties being silently dropped during session graph copy. Edge properties are now properly transferred via `GetEdgeProperties`/`AddEdge` with properties.
- **LambdaFilteredGraphQuery.ToNodeIds**: Fixed lambda predicate not being applied — the query now properly fetches node/edge properties, constructs `QueryRow`, and filters by the predicate. Added `IGraphQuery.Source` property to enable property access from wrapper queries.
- **LambdaFilteredGraphQuery.CountNodes/CountEdges**: Now returns accurate counts after applying lambda filters instead of delegating to the inner query.

### Cleanup
- **DataStoreOptions**: Marked unused properties (`AutoCreateIndexes`, `EnableCache`, `CacheSize`, `AutoSave`, `AutoSaveInterval`, `ConnectionString`) as `[Obsolete]`. Only `ReadOnly` is actively used by the LiteDB backend.
- **README**: Removed NumSharp dependency documentation and updated code examples to use direct `double[]` arrays.

## 0.4.0

### New Features
- **Async API**: Added async versions of dataset mutation and query operations for offloading LiteDB I/O from the Unity main thread
  - `IGraphDataset`: `AddNodeAsync`, `AddNodesAsync`, `GetOutNeighborsAsync`, `AddEdgeAsync`, `AddEdgesAsync`, `RemoveNodeAsync`, `ClearAsync`
  - `ITabularDataset`: `AddRowAsync`, `AddRowsAsync`, `AddNumericColumnAsync`, `AddStringColumnAsync`, `ClearAsync`
  - All async methods accept `CancellationToken` for cooperative cancellation
  - LiteDB implementations use `Task.Run()` for true background I/O and `SemaphoreSlim` for write serialization
  - In-memory implementations (`GraphData`, `TabularData`) use lightweight `Task.CompletedTask` wrapping

### Architecture
- `LiteDbGraphDataset` / `LiteDbTabularDataset`: Added `SemaphoreSlim(1,1)` write lock to prevent race conditions on concurrent async writes
- Async write pattern: `SemaphoreSlim` → `Task.Run()` → sync `lock` → release, following the `LiteDbGateway` pattern from LiteDB integration best practices

## 0.3.1

### Bug Fixes
- **Event Coverage**: Fixed issue where CSV and GraphML imports via the editor bypassed the `DatasetCreated` event. Added `DataCoreStore` overloads to importers to ensure consistent event dispatching.
- **Event Coverage**: Implemented `DatasetModified` event triggers for all dataset mutation methods (add/update/remove for rows, columns, nodes, and edges).
- **Stability**: Ensured events are raised outside of database locks to prevent deadlocks and improve performance during event processing.

## 0.3.0

### New Features
- **Algorithm Framework**: Extensible algorithm component system that runs on datasets
- **Composable Pipelines**: Chain algorithms sequentially — output of step N feeds step N+1
- **Algorithm Registry**: Central service for discovering, registering, and looking up algorithms
- **Algorithm Events**: `AlgorithmStarted`, `AlgorithmCompleted`, `PipelineCompleted` integrated into `DataCoreEventManager`

### Built-in Algorithms
- **PageRank** (Graph): Iterative power-method PageRank centrality with configurable damping factor, max iterations, and convergence tolerance
- **ConnectedComponents** (Graph): Weakly connected (BFS) and strongly connected (Tarjan's SCC) component detection
- **MinMaxNormalize** (Tabular): Min-max normalization of numeric columns to a configurable target range

### Architecture
- `IAlgorithm` / `IGraphAlgorithm` / `ITabularAlgorithm` — core contracts
- `AlgorithmBase` / `GraphAlgorithmBase` / `TabularAlgorithmBase` — template base classes with timing, validation, cancellation, and event firing
- `AlgorithmResult` — immutable result wrapper with output dataset, metrics, metadata, and duration
- `AlgorithmContext` — fluent-builder execution context with typed parameter access, cancellation tokens, and progress callbacks
- `AlgorithmPipeline` / `PipelineResult` — composable multi-step pipeline with per-step progress partitioning and aggregated metrics
- `AlgorithmRegistry` — singleton registry with auto-registered built-ins and runtime registration
- `AlgorithmParameterDescriptor` — self-describing parameters for UI integration

### Tests
- 19 new tests in `AlgorithmTest.cs` covering registry, all three algorithms, pipeline chaining, validation, and event integration

## 0.2.0

### New Features
- **Enhanced Preview System**: Inline Inspector preview and full preview window
- **Event System**: Comprehensive event system for dataset lifecycle monitoring
- **Lazy Loading**: Support for delayed dataset loading
- **Performance Optimizations**: Batch processing and streaming for large datasets

### Preview Features
- Tabular data preview with column headers and row data
- Graph data preview with node and edge details
- Scrollable interface for large datasets
- Full preview window with dedicated UI

### Event System
- DatasetCreated, DatasetDeleted, DatasetLoaded, DatasetSaved events
- DatasetModified events for row/column/node/edge changes
- DatasetQueried events for query execution
- Easy subscription model

### Performance Improvements
- Lazy loading system with DatasetMetadata
- Optimized CSV import with batch processing
- Better memory management for large datasets

## 0.1.0

- Initial package scaffold
- Tabular + graph datasets
- CRUD/query APIs
- Persistence (Arrow + dcgraph)

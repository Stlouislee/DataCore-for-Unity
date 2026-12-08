# Shipped and Runtime Data

*(随包数据与运行时数据)*

Apps have two kinds of data:

- **shipped data**, which goes out with the build: cities, exhibits, level tables, a seed for the user's own data,
  an offline snapshot of a remote source;
- **runtime data**, which the app gets or makes while it runs: HTTP, SQL, MQTT, files the user picks, the user's
  edits.

DataCore gives you **capabilities** for both, not a workflow. Each one is a C# API. The importer, the
`DataContextBehaviour` Inspector, the Studio and the build hook only call these APIs, and you can skip any of them.
Code, CI and the editor read and write the same files: data files, `.dcpack` archives, definitions JSON,
`manifest.json` and content plan JSON. So you can mix the [workflows](#putting-them-together-three-workflows) below,
or build your own.

The C# blocks run in `DataCore.Tests~/Docs/WikiSnippetTests.cs`. Blocks that start with `// Unity` need the engine,
so the tests do not run them.

## The capabilities

| Capability | API | Assembly | Also used by |
| --- | --- | --- | --- |
| Locations and mounts | `DataLocation`, `MountedFileSystem`, `ReadOnlyFileSystem` | Core | every file feature |
| Shipped content on every platform | `ShippedContent.MountAsync`, `TextAssetFileSystem` | Unity | `DataContextBehaviour` |
| Content manifest | `ContentManifest` | Core | the build, `ShippedContent`, `ContentUpdater` |
| Seeds | `DataSeed.ApplyAsync`, `ContentSource`, `SeedOptions` | Core | content plans, updates |
| Content plans | `DataContentPlan` | Core | the component's Content list |
| Data files | `DataFileProbe` (Core); `DataFileImporter`, `DataAsset` (Editor, Unity) | | the importer Inspector |
| Content checks | `ContentValidator` | Core | Inspector, Studio Platform tab, build hook, CLI |
| Build integration | `DataContentBuild.Prepare` / `Cleanup`, `DataContentSettings`, `DataContentCli` | Editor | the build hook |
| Snapshots and offline fallback | `SourceSnapshot.CaptureAsync`, `SourceOptions.Fallback` / `PersistentCache` | Core | CLI `snapshot` |
| Content updates | `ContentUpdater`, `Ed25519`, `DataSeed.Installer` | Core | |
| Editor contexts and secrets | `EditorDataContexts`, `EditorCredentialStore` (Editor); `EnvironmentCredentialStore` (Runtime) | | Studio, Open in Studio |
| Projects | `DataProject`, `ProjectExchange`, `ProjectSaveOptions` (format 2) | Core | Studio Project tab, CLI `pack` |

## Locations and mounts

A location is written `mount:/path`:

- `persistent:` is the app's writable data;
- `shipped:` is the read-only content shipped in the build;
- `memory:` is a scratch area;
- apps can mount others (`assets:`, `levels:`).

A path without a mount prefix goes to the default file system unchanged. Inside a mount, `..` that would leave its
root is refused (`AccessDeniedException`), and so are drive letters, UNC paths and `:` in a segment.

```csharp
var mounts = new MountedFileSystem(new ManagedFileSystem(appData));          // plain paths and persistent:/
mounts.Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
mounts.Mount(DataLocation.Memory, new InMemoryFileSystem());
using var app = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: mounts) });

var cities = new SourceOptions { Mode = SourceMode.Import, Dataset = "cities.csv", Key = new[] { "id" } };
cities.Connection["root"] = "shipped:/";                                     // the file connector reads the mount
app.Sources.Register("cities", new FileConnector(), cities);

var (mount, path) = DataLocation.Parse("shipped:/data/../cities.csv");     // ("shipped", "cities.csv")
```

- **In Unity**, `UnityHostBootstrap` installs a `MountedFileSystem` whose default mount is `persistentDataPath`.
  `ShippedContent.MountAsync` adds `shipped:`. In WebGL there is no default mount, so plain paths and
  `persistent:` report `capability_not_supported`.
- **Mounts with `readOnly: true`** are wrapped in a `ReadOnlyFileSystem`: writes throw `AccessDeniedException`.
- **Requirements** follow the location. A `file` source whose `root` is on a content mount (`shipped:`, `memory:`, a
  name passed to `DataLocation.RegisterContentMount`) does not need a file system, so it passes the WebGL checks.
  Plain paths and `persistent:` do need one (`DataLocation.NeedsFileSystem`).
- **Without mounts**: a `shipped:` location on a platform whose file system is not a `MountedFileSystem` fails with
  a message that tells you to mount it first.

## Shipped content on each platform

Put the content under `Assets/StreamingAssets/DataCore/` with a `manifest.json` ([below](#the-content-manifest)),
then mount it once, before you read `shipped:/` locations:

```csharp
// Unity
IFileSystem shipped = await ShippedContent.MountAsync();          // StreamingAssets/DataCore as shipped:/
await ShippedContent.MountAsync(new ShippedContentOptions { SimulatePlatform = "android" });   // the editor, read as an APK would be
```

`ShippedContentOptions` sets `Root` (default `"DataCore"`), `Materialize` (default `Auto`), `MemoryLimitBytes`
(default 64 MB), `Preload`, `SimulatePlatform`, `Source`, `CachePath`, `VerifyHashes` (default true), `MountName`
(default `shipped`) and `Install` (default true: mount on `DataPlatform.Current`). Call it from the main thread.
Contexts created before it see the mount too, because it is added to the host's `MountedFileSystem`, which they
share.

- `UnityHostBootstrap.InstallHost()` creates a new platform, but its `MountedFileSystem` shares the named mounts of
  the one it replaces (`MountedFileSystem.WithDefault`). `shipped:` and your own mounts stay, `ShippedContent.IsMounted`
  stays true, and contexts created before and after the call read the same mounts. A mount or `Unmount` made later
  is seen by all of them. So you can install your own credential store
  ([below](#secrets-keys-in-content-values-in-a-credential-store)) before or after mounting. It adopts the mounts of
  whatever `MountedFileSystem` `DataPlatform.Current` has; for a platform with no mounts, set
  `DataPlatform.Current = UnityHostBootstrap.CreatePlatform()`.
- **Each session starts without mounts.** The player start, and in the editor each start and end of Play mode, install
  a platform with no mounts and clear `ShippedContent.Current`, even without a domain reload. Mount in
  `BeforeSceneLoad` or later; mounts made then survive the editor's entry into Play mode.
- On a host whose file system is not a `MountedFileSystem`, `MountAsync` replaces `DataPlatform.Current` itself.
  Contexts created before that cannot read `shipped:`, so mount before you create contexts.

| Platform | How the content is read | What `Materialize.Auto` chooses |
| --- | --- | --- |
| Desktop, editor | StreamingAssets is a real folder, read in place | `Direct` |
| iOS | read-only folder in the app bundle | `Direct` |
| Android, Quest | inside the APK (`jar:`), through UnityWebRequest | `Memory` up to `MemoryLimitBytes` in total, `PersistentCache` above it (decision D5) |
| WebGL | same-origin HTTP | `Memory`; a warning above `MemoryLimitBytes` |

- **`PersistentCache`** copies the files to `persistentDataPath/DataCore/shipped/<Root>` on first launch and reads
  them from there, with random access to large files. On later launches a file whose SHA-256 is unchanged is not
  copied again. WebGL has no file system to cache into, so it refuses `PersistentCache`.
- **`Memory`** loads the files once. With `Preload` only those files (or folders) load while mounting; load the
  others with `ShippedFileSystem.LoadAsync` before reading them.
- **The manifest is required** wherever the folder cannot be listed: Android, WebGL and simulation.
- **Test the device paths in the editor** with `SimulatePlatform = "android"` or `"webgl"`. Content is then fetched
  through UnityWebRequest from a `file://` URL, and Auto chooses as that platform would.

### Where content goes (decision D1)

- **The default is StreamingAssets plus a manifest.** Large files stay out of managed memory, and Android
  (persistent cache) and desktop (in place) get random access.
- **Small content, under about 1 MB, can travel inside assets.** Its bytes ship in the build's assets and are
  readable synchronously everywhere, WebGL included:
  - a `DataAsset` set to "Ship as" `Embedded`. This is what "Ship as" Auto picks for files up to
    `DataAsset.EmbedLimitBytes` (1 MB);
  - a `TextAsset` in a component's Content list;
  - your own mount over TextAssets. A `.bytes` asset keeps binary files intact:

```csharp
// Unity
var assets = new TextAssetFileSystem(new Dictionary<string, TextAsset> { ["cities.csv"] = citiesAsset });
((MountedFileSystem)DataPlatform.Current.FileSystem).Mount("assets", assets);   // assets:/cities.csv
```

- **Addressables** are not a package dependency. To use them, write an `IFileSystem` over them and mount it.
- **What the checks refuse**:
  - `Assets/…` paths and absolute paths, which a player does not have;
  - shipped sources placed on `persistent:`, which is empty on a fresh install;
  - sources on a mount other than `shipped:`, because the build places files on `shipped:/` only.

## The content manifest

`ContentManifest` lists every file under a root: path, size, SHA-256, kind (from the extension), platforms, and a
content version. `ShippedContent` uses it where folders cannot be listed. `Verify` returns the files that are
missing or changed, and updaters compare versions with it. `Build` skips the manifest itself and Unity `.meta` files.
Without a content version, the version is a `Fingerprint` of the paths and hashes. The default file name is
`ContentManifest.DefaultFileName` (`manifest.json`). The [CI step](#3-ci-and-the-command-line) below writes one;
the build hook writes one for you.

## Seeds: the user's data wins

`DataSeed.ApplyAsync` loads content into an **existing** context: on first launch, after an app update, or after a
content update. It records what it applied in the internal dataset `_datacore_seed` and does nothing when the content
and options are unchanged, so you can call it on every start.

A `ContentSource` is what to load:

- `ContentSource.Project`: a `.dcproject` folder;
- `ContentSource.Archive`: a `.dcpack`, from a location or from bytes;
- `ContentSource.Definitions`: definitions JSON (schemas, queries, views, connections; no rows);
- `ContentSource.File`: one data file into one dataset;
- `ContentSource.Detect`: the kind from the path.

```csharp
using (var device = DataContext.Create(new DataContextOptions { Platform = platform, Storage = new LiteDbStorageProvider(db) }))
{
    var report = await DataSeed.ApplyAsync(device, ContentSource.Archive("shipped:/world.dcpack"), new SeedOptions { ContentVersion = "2026.12" });
    foreach (var d in report.Datasets) Console.WriteLine(d);                  // cities: Created (+2 …)
    device.Datasets.GetTable("cities").Patch(2L, new Dictionary<string, object> { ["pop"] = 215L });   // the user edits
}
using (var device = DataContext.Create(new DataContextOptions { Platform = platform, Storage = new LiteDbStorageProvider(db) }))
{
    var again = await DataSeed.ApplyAsync(device, ContentSource.Archive("shipped:/world.dcpack"), new SeedOptions { ContentVersion = "2026.12" });
    Console.WriteLine(again.Status);                                          // Unchanged: nothing written, the edit stays
```

Policies (`SeedOptions.Policy`):

- **`IfMissing`** is the default (decision D4). It creates the datasets the context does not have and has never had
  from this seed, and leaves existing ones exactly as they are.
- **`UpgradeMerge`** is a three-way merge of schemas and rows, field by field. The base is the seed applied last
  time, one side is the user's data and the other is the new seed:
  - what only the seed changed is taken;
  - what only the user changed (values, deleted rows, added fields) is kept;
  - a conflict is settled by `SeedOptions.Merge`, whose default policy is `ConflictPolicy.PreferTarget`: the user's
    value wins.
- **`Replace`** is the one destructive policy. The seed's datasets replace the context's, and seeded datasets the
  user removed come back.

```csharp
var upgrade = await DataSeed.ApplyAsync(device, ContentSource.Archive("shipped:/world.dcpack"), new SeedOptions
{
    Policy = SeedPolicy.UpgradeMerge, ContentVersion = "2027.1"           // conflicts: Merge.Policy = PreferTarget, the user's value wins
});
foreach (var c in upgrade.Conflicts) Console.WriteLine(c);
SeedRecord last = DataSeed.Recorded(device, "world");                     // version, fingerprint, time, datasets delivered
```

- **What a seed never does** (unless you use `Replace`, or `Force` for whole datasets):
  - bring back a dataset, row or field the user removed;
  - drop a field the user added or has data in;
  - overwrite a masked (sensitive) value with nothing.
- **All or nothing.** A blocked seed (`SeedStatus.Blocked`) writes nothing; `report.Problems` says why.
- **Schema changes** between seeds are migrated (`MigrateSchemas`, on by default) and listed in `report.Migrations`.
- **Merge bases.** `KeepBaseline` (on by default) keeps a copy of the seeded values as the base of the next merge.
- **Connections** a seed brings are registered detached. Set `ConnectSources` to connect them, or call
  `context.Sources.ConnectAllAsync()` later.
- **Seeding is a write.** It needs `Write` on `_datacore_seed` and on the datasets it changes, and it is audited.
- `DataSeed.Records` lists every seed record; `DataSeed.Forget` makes the next apply a first seed again.

## Content plans

A `DataContentPlan` is an ordered list of `ContentStep`s: what a context loads when it starts, and how. Each step
is a location, a kind (`ContentKinds.Definitions`, `Data`, `Pack`, `Project` or `File`), optional dataset, key,
platforms and seed policy. The plan has a default policy (`IfMissing`), a `ContentVersion` and `ConnectSources`
(off). A plan is JSON (format `datacore-content-plan`), and the `DataContextBehaviour` Content list is a plan.

```csharp
var plan = new DataContentPlan { ContentVersion = "2026.12" }
    .Add("shipped:/defs.json", ContentKinds.Definitions)
    .Add("shipped:/cities.csv", ContentKinds.Data, dataset: "cities", key: new[] { "id" });
File.WriteAllText(planFile, plan.ToString());                              // the Inspector, CI and code read the same JSON
var run = await DataContentPlan.Parse(File.ReadAllText(planFile)).RunAsync(app);
foreach (var step in run.Steps) Console.WriteLine(step);                    // definitions first, then the data, in list order
```

- **Order**: definitions steps run first, then the other steps in list order, each through `DataSeed.ApplyAsync`.
  A data file whose table a definitions step declared fills that table with the declared types, even under
  `IfMissing`, as long as the table is empty and was never seeded by that file.
- **Never throws for bad content.** Every step's outcome is in the `ContentPlanReport` (`Applied`, `Unchanged`,
  `Skipped`, `Failed`); a failed step does not stop the others. Only cancellation throws.
- **`ContentPlanRunOptions`** can override every step's `Policy` (for example `Replace` while iterating), `Force`,
  `ConnectSources`, the `FileSystem`, the `Platform` that steps are filtered by, and `Resolve` for steps the plan
  cannot read by location. `asset:/name` steps are content the host carries, such as the component's assets.
- **`plan.ToContentSet()`** gives the same items as a `ContentSet` (format `datacore-content`). This is the input of
  the checks and the build.

## Checking content for a target

`ContentValidator` checks content for a target platform without running the app. It is the second entry point of
the platform checks: `PlatformValidator` checks a live context. Both return `PlatformIssue`s. You can run it in the
editor, in CI or at runtime.

```csharp
var files = new MountedFileSystem(new ManagedFileSystem(project))
    .Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
var issues = ContentValidator.Validate(plan.ToContentSet(), files, PlatformValidator.WebGL);
foreach (var issue in issues) Console.WriteLine(issue);                     // kind, name, message, remedy; secret values are never shown
bool shippable = issues.All(i => i.Severity != PlatformIssueSeverity.Error);
```

Other entry points:

- `Validate(DataDefinitions, target, options)` checks connections only;
- `Validate(ContentManifest, files, root, target, options)` checks shipped files;
- `ScanSecrets(definitions)` and `ScanText(name, text)` scan for secrets;
- `CheckSchemas(published, current)` checks schema upgrades;
- `CheckBudget(manifest, target, budget)` checks sizes.

| Issue kind | What is checked |
| --- | --- |
| `location` | Content that cannot be reached on the target: `Assets/` and absolute paths, sources placed on `persistent:`, missing files |
| `budget` | `ContentBudget.For(target)`: Android 150 MB in all and 64 MB in memory, WebGL 128 MB in memory, others no limit. A warning by default |
| `format` | No format reads the file, or it does not parse. Files over `MaxReadBytes` (64 MB) are not read (information) |
| `connection` | A connection's connector, protocol or `Fallback` is not available on the target, with a remedy (for example, a gateway on WebGL) |
| `secret` | Secrets in content (next section) |
| `credential` | With `ContentValidationOptions.Credentials` set: a `credential_key` without a secret in that store |
| `sensitive` | Values of `Sensitive` fields shipped in the clear (warning) |
| `schema` | Data that does not fit its declared schema; with `Published`, schemas that cannot upgrade the released version |

**Secret rules.** Issue messages never show a secret's characters, only its length.

- **Errors**:
  - connection options named like secrets (`password`, `token`, `api_key` …) that hold any value at all;
  - URLs with user info or a secret query parameter;
  - known token formats (AWS, GitHub, GitLab, Slack, Google, Stripe, generic `sk-…` API secret keys including
    `sk-ant-…` and `sk-proj-…`, JWT, private keys);
  - in text files and data, a member or column named like a secret whose value looks like a credential.
    `LooksLikeCredential` means 16 or more characters, no spaces, not a number or a placeholder, and varied enough.
- **Warnings**: in text files and data only, a member or column named like a secret whose value does not look like
  a credential (a flag, a number, a sentence). Connection options get no such allowance.
- **Two escapes** per item:
  - `ContentItem.AllowFields` lists columns or members that are ordinary data although named like secrets.
    Known token formats are still reported.
  - `ContentItem.IgnoreSecretRules` holds a reason. The item's secret findings are replaced by one information
    issue that shows the reason; without a reason it is ignored and reported.

## Secrets: keys in content, values in a credential store

Content, definitions, projects and settings hold only a **credential key**. The secret lives in the platform's
`ICredentialStore` and is read when a source connects:

```csharp
var store = new EnvironmentCredentialStore();                                // CI and servers: DATACORE_SECRET_<KEY>
var orders = new SourceOptions { Mode = SourceMode.Reference, Dataset = "orders" };
orders.Connection["url"] = "https://api.example.com/orders";
orders.Connection.CredentialKey = "orders-api";                              // the secret: DATACORE_SECRET_ORDERS_API
var checks = new ContentValidationOptions { Credentials = store };          // the validator warns about keys without a secret
```

| Store | Where the secret is | For |
| --- | --- | --- |
| `EditorCredentialStore` (Editor) | This user's `EditorPrefs`, under a prefix with a hash of the project path. It survives reloads and restarts, and is never in `Assets/`, `ProjectSettings/`, projects or definitions. **Not encrypted** | The Studio and edit mode (installed as `UnityHostBootstrap.Credentials`) |
| `PlayModeCredentialStore` (Editor) | Reads fall through to the `EditorCredentialStore`; what the running app sets or removes stays in memory and is gone when Play mode ends, so game code never writes EditorPrefs | Play mode in the editor (installed instead of the editor store) |
| `EnvironmentCredentialStore` (Runtime) | `DATACORE_SECRET_` + the key in capitals, other characters `_`. Keys that map to one variable are refused. `Set` keeps a value for this process only | CI, servers, batch mode |
| `InMemoryCredentialStore` | Memory | Players by default, tests |
| Your own `ICredentialStore` | For example the iOS Keychain or the Android Keystore; not in the package (decision D8). Set `UnityHostBootstrap.Credentials`, then call `UnityHostBootstrap.InstallHost()`, early (see below) | Players that must keep secrets |

**Install your own store first.** `InstallHost()` builds a new `DataPlatform` with the store. It keeps the mounts,
`shipped:` included, but contexts created earlier keep the old platform and its store. So set it before any context
is created, for example in `BeforeSceneLoad`. In the editor, Play mode keeps a store you set this way, and one you
set in edit mode. Only the editor's own store, or an `EditorCredentialStore` you set in edit mode, is wrapped in a
`PlayModeCredentialStore`, so runtime writes never reach EditorPrefs. A store set while playing ends with Play mode.

```csharp
// Unity
[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
static void UseKeychain()
{
    UnityHostBootstrap.Credentials = new MyKeychainStore();            // your ICredentialStore
    UnityHostBootstrap.InstallHost();                                  // before any context; mounts are kept
}
```

## Snapshots and offline fallback

`SourceSnapshot.CaptureAsync` saves a registered source's current data as a file, Parquet by default, with a
sidecar `<path>.snapshot.json` that holds the schema, row count, SHA-256 and capture time. Reference sources are read
from the source; imported ones write their local dataset. Exporting is audited, and sensitive fields need the right
to read them.

```csharp
var info = await SourceSnapshot.CaptureAsync(ci, "traffic", new ManagedFileSystem(contentFolder), "snapshots/traffic.parquet");
Console.WriteLine($"{info.Rows} rows at {info.CapturedAt:u}, sha256 {info.Sha256}");
```

Ship the snapshot and name it as the source's `Fallback`:

```csharp
var traffic = new SourceOptions
{
    Mode = SourceMode.CachedReference, Dataset = "traffic",
    Fallback = "shipped:/snapshots/traffic.parquet",                         // shipped with the build
    PersistentCache = "persistent:/cache/traffic.parquet"                    // the last good data, kept between runs
};
traffic.Connection["url"] = "https://api.example.com/traffic";
var live = app.Sources.Register("traffic", new HttpConnector(), traffic);
var rows = app.Queries.Execute(Query.From("traffic").Plan);                 // offline: the snapshot's rows
Console.WriteLine($"{live.Status.State} {live.DataTime}");                  // ServingFallback, and when the data was captured
```

- **Offline**, the persistent cache is served first, then the fallback. The status is
  `ConnectionState.ServingFallback`, and `DataTime` is the time of the data, not of the read.
- **Back online**, the source serves live data again.
- **`PersistentCache`** is written by CachedReference fills and refreshes. Reference mode only reads it.
- **Elsewhere**: the CLI `snapshot` command does the same from a project's source.

## Content updates (signed)

`ContentUpdater` updates content after release without a new build and without a cloud service: the app supplies
the URL.

- **`CheckAsync`** fetches a manifest and verifies its **Ed25519** signature against public keys built into the app
  (decision D7).
- **`ApplyAsync`** downloads the listed files and checks each SHA-256 and size. It stages them under
  `ContentUpdateOptions.Root` (default `datacore/content` on the platform file system), runs the `Install` step and
  records the version.

The private key stays on the build machine. Read the seed from a secret store or an environment variable, never
from a file in the project:

```csharp
byte[] signed = ContentUpdater.SignManifest(System.Text.Encoding.UTF8.GetBytes(manifest.ToString()), privateSeed);
```

```csharp
var updates = new ContentUpdateOptions { TrustedKeys = new[] { publicKey } };   // public keys built into the app
updates.Install = DataSeed.Installer(app, "world.dcpack", new SeedOptions { Policy = SeedPolicy.UpgradeMerge });
var update = await ContentUpdater.CheckAsync(app, "https://cdn.example.com/content/manifest.json", updates);
if (update.IsAvailable) await ContentUpdater.ApplyAsync(app, update, updates);
Console.WriteLine(ContentUpdater.Installed(app, updates)?.Version);          // 2027.2
```

- **Refusals** throw `ContentUpdateException`, whose `Reason` is one of: `unsigned`, `bad_signature`,
  `hash_mismatch`, `size_mismatch`, `unsafe_path`, `downgrade`, `download_failed`, `bad_manifest`, `bad_key`.
  A weak key, such as an all-zero placeholder, is refused before any download.
- **Off by default**:
  - `AllowUnsigned` removes all protection against tampering. Use it only for development.
  - `AllowDowngrade` allows rolling back to an older version.
- **Resuming.** An interrupted apply keeps the files it already verified.
- **The version is recorded** only after `Install` succeeds. `DataSeed.Installer` throws `SeedException` when the
  seed is blocked, so the update is tried again.
- **The manifest** is the content manifest JSON, so a `ContentManifest` can be signed as it is. Another format plugs
  in through `IContentManifestReader`.
- **On WebGL** the browser's CORS rules apply.

## Projects (format 2)

- **Connections.** `DataProject` and `.dcpack` archives keep sources: connector, options, mode and credential key,
  never a secret. Older format-1 projects open and are migrated.
- **Opening never connects.** Restored sources are **detached** and read nothing and use no credential until you
  call `context.Sources.ConnectAllAsync()` (or `source.StartAsync()`). A project you received decides where a stored
  credential would be sent, so check it first.
- **`ProjectSaveOptions`** gives deterministic saves for version control (`Deterministic`), subsets for shipping
  (`Datasets`, `IncludeConnections`, `IncludeWorkspaces`, `IncludeLineage`), and `IncludeInternal`, off by default
  so seed records stay out.
- **See** [Usage Guides: Save and move projects](Usage-Guides.md#save-and-move-projects).

## Editor contexts

`EditorDataContexts` keeps the contexts the editor works on across domain reloads and editor restarts:

- `OpenScratch(name)`;
- `OpenProject(folder)`;
- `OpenStorage(liteDbFileOrFolder)`, for example a database pulled from a device.

Before a reload each context is snapshotted under `Library/DataCore/contexts` and reopened after it. Nothing is
written to the project folder or the storage file except by the context itself. "Open in Studio" on a component
runs its plan in a scratch context named `plan:<scene>/<object>`, which replaces the previous one. "Open in Studio"
on a data asset loads it into the scratch context `assets`.

## Putting them together: three workflows

The three workflows below use the same capabilities and produce the same files, so you can switch or mix them at
any point.

### 1. Code only

No Inspector, Studio or build hook. CI (or any .NET program) packs and checks the content and writes the manifest,
as in [workflow 3](#3-ci-and-the-command-line). The app mounts the content and seeds it from a script:

```csharp
// Unity: any script; no component or editor tool needed
await ShippedContent.MountAsync();
var db = Path.Combine(Application.persistentDataPath, "world.db");
var app = DataContext.Create(new DataContextOptions { Storage = new LiteDbStorageProvider(db) });
var report = await DataContentPlan.Parse(planJson.text).RunAsync(app);   // or DataSeed.ApplyAsync(app, ContentSource.Archive("shipped:/world.dcpack"))
```

### 2. Editor first

No loading code at all:

1. **Import the data.** Drop `cities.parquet` into `Assets/Data/`. The DataCore importer imports `.parquet`, `.parq`,
   `.arrow`, `.arrows`, `.feather`, `.jsonl`, `.ndjson`, `.geojson` and `.graphml` files. For `.csv`, `.tsv`, `.json`
   and `.xlsx`, Unity's importer stays the default (decision D3). Turn the DataCore importer on per file or folder
   with **Assets → DataCore → Import as Data File**, or `DataFileImport.UseFor(path, true)`.
2. **Set it up in the Inspector.** It shows the schema, row count, the first 50 rows and the issues. Set the key,
   type overrides and **Ship as**:
   - `Auto`: embedded up to 1 MB, StreamingAssets above, and then only when the build uses the asset;
   - `Embedded`;
   - `StreamingAssets`;
   - `None` (editor only).

   **Open in Studio** loads the file into the editor to query or edit it. The Data Inspector can write edits back
   to the file, with Undo.
3. **Fill the Content list.** On the scene's `DataContextBehaviour`, set **Storage** (`Auto`, `Memory`, `LiteDb`,
   `Browser`) and drop `cities`, a definitions TextAsset or a `shipped:/…` location into **Content**. Pick a
   **Seed policy**; `IfMissing` is the default.
4. **Iterate in the Studio.** **Open in Studio** runs the list as a plan in a persistent scratch context. Write
   queries and views there, then **Project → Export definitions** over the definitions file. **Export plan…** and
   **Import plan…** move the list as plan JSON.
5. **Validate.** **Validate for target** in the Inspector shows the context's and the content's issues for a build
   target. So do the Studio's Platform tab and **Tools → DataCore → Validate Content**.
6. **Build.** The build hook gathers the content declared in Project Settings → DataCore, by code, and by the
   `DataContextBehaviour`s in the build's enabled scenes, plus the data assets that ship to StreamingAssets. It
   copies them into `StreamingAssets/DataCore`, writes `manifest.json`, checks everything, and removes what it
   placed after the build. With nothing declared it does nothing (decision D2). At the default level, `Error`, a
   secret or unreadable content fails the build with `BuildFailedException`. A one-line summary goes to the
   console, the details to `Library/DataCore/LastBuild.json`.
7. **Run.** In the player the component mounts shipped content when a step needs it, runs the plan, then completes
   `Ready` and raises `onReady`. Components that show data wait for it.

The same component from code:

```csharp
// Unity
var world = GetComponent<DataContextBehaviour>();
await world.Ready;                                                  // never faults: check ContentStatus and ContentProblems
File.WriteAllText(planPath, world.Plan.ToString());                 // the Content list as a DataContentPlan
await world.ReloadContentAsync();                                   // ContentReload.KeepUserData: each step's own policy
await world.ReloadContentAsync(ContentReload.Replace);              // destructive: edits made on the device are lost
```

- **Storage `Auto`**: with a storage file it uses LiteDB under `persistentDataPath`, or browser storage
  (IndexedDB) on WebGL; without one it uses memory. `LiteDb` asked for on WebGL becomes browser storage, with a
  `StorageNote`.
- **`KeepUserData`** runs the plan with its own policies, so the user's data wins only if no step (and not the
  plan's default) is set to `Replace`. A `Replace` step replaces its datasets on every reload where its content
  changed.
- **Reloads** run one at a time. Reloads asked for during a run are queued and become one rerun, `Replace` if any of
  them asked for it.

### 3. CI and the command line

**In plain .NET**, with Core only:

```csharp
using (var ci = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(inputs)) }))
{
    ci.Sources.Register("cities", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "cities.csv", Key = new[] { "id" } });
    File.WriteAllBytes(Path.Combine(contentFolder, "world.dcpack"),
        ProjectExchange.Pack(ci, "world", new ProjectSaveOptions { Deterministic = true, IncludeConnections = false }));
}
var files = new MountedFileSystem(new ManagedFileSystem(project))
    .Mount(DataLocation.Shipped, new ManagedFileSystem(contentFolder), readOnly: true);
var content = new ContentSet().Add("shipped:/world.dcpack");
int errors = 0;
foreach (var target in new[] { PlatformValidator.Mobile, PlatformValidator.WebGL })
    foreach (var issue in ContentValidator.Validate(content, files, target))
    {
        Console.WriteLine($"{target.Platform}: {issue}");
        if (issue.Severity == PlatformIssueSeverity.Error) errors++;
    }
var manifest = ContentManifest.Build(new ManagedFileSystem(contentFolder), "", "2026.12");
File.WriteAllText(Path.Combine(contentFolder, ContentManifest.DefaultFileName), manifest.ToString());
int exitCode = errors == 0 ? 0 : 1;
```

**In Unity batch mode**, `DataContentCli` runs the editor's own steps:

```
Unity -batchmode -projectPath . -executeMethod AroAro.DataCore.Editor.DataContentCli.Run validate --target android --target webgl
Unity -batchmode -projectPath . -executeMethod AroAro.DataCore.Editor.DataContentCli.Run prepare --target android --content-version 2026.12
  … your build …
Unity -batchmode -projectPath . -executeMethod AroAro.DataCore.Editor.DataContentCli.Run cleanup
Unity -batchmode -projectPath . -executeMethod AroAro.DataCore.Editor.DataContentCli.Run pack --project Data/World.dcproject --out Assets/StreamingAssets/DataCore/world.dcpack
Unity -batchmode -projectPath . -executeMethod AroAro.DataCore.Editor.DataContentCli.Run snapshot --project Data/World.dcproject --source traffic --out Assets/StreamingAssets/DataCore/snapshots/traffic.parquet
```

| Command | What it does |
| --- | --- |
| `validate [--target T]… [--content list.json] [--level Off\|Warn\|Error]` | Checks the declared content, or the list, for each target. The default target is the active build target |
| `prepare --target T [--content list.json] [--content-version V]` | `DataContentBuild.Prepare`. The files stay for the build that follows; the build hook then uses them as they are |
| `cleanup [--report Library/DataCore/LastBuild.json]` | Removes what `prepare` placed |
| `pack --project P.dcproject --out world.dcpack [--name N]` | A deterministic pack of a project folder |
| `snapshot --project P.dcproject --source S --out file.parquet [--format F]` | Connects the project's sources and captures one |

- **Exit codes**: 0 success, 1 content errors or a failed command, 2 wrong usage.
- **Paths**: relative paths are relative to the project folder.
- **Targets**: `android`, `ios`, `webgl`, `desktop` or a `BuildTarget` name.
- **`--content`** takes a content list (`datacore-content` JSON). Write one from a plan with
  `plan.ToContentSet().ToString()`.
- **From your own editor code**, the same steps are `DataContentBuild.Prepare(target, options)` and
  `DataContentBuild.Cleanup(report)`.

### Mixing

For example, CI writes `world.dcpack` into `Assets/StreamingAssets/DataCore/`, and a designer adds the location
`shipped:/world.dcpack` to a component's Content list. Or a script builds a `DataContentPlan` and assigns it to
`DataContextBehaviour.Plan`, and the Inspector shows and validates it. Or a component's plan is exported to JSON,
and a test runs it headless with `DataContentPlan.RunAsync`.

## Platform notes

- **Android and Quest.** StreamingAssets is inside the APK, so `System.IO` cannot read it: mount it with
  `ShippedContent.MountAsync`. Auto keeps content up to 64 MB in memory and copies larger content to the persistent
  cache on first launch (D5). Set `MemoryLimitBytes` to move the threshold. The content checks budget 150 MB for
  all content on Android. On a device, `Tools~/android-smoke.sh` checks shipped reads.
- **WebGL.**
  - No file system: there is no `persistent:` mount, and content is fetched over same-origin HTTP into memory.
    `PersistentCache` is refused.
  - Use `shipped:/…` roots for `file` sources; the WebGL checks pass them.
  - Storage `Auto` (with a storage file) or `Browser` keeps data in IndexedDB.
  - A source's `PersistentCache` is skipped; the checks warn.
  - `ContentUpdater` stages files under `Root` (`datacore/content`), a plain path that has no file system there. Set
    `ContentUpdateOptions.FileSystem` (for example an `InMemoryFileSystem` for the session) or put `Root` on a
    mount.
  - Socket protocols go through a gateway or `mqtt+wss://`.
- **iOS.** Content is read in place from the read-only bundle.
- **Editor.** A component's steps that have a project source are read from that source, before a build places
  them. Outside Play mode, `shipped:/` is read from `Assets/StreamingAssets/DataCore` without mounting anything.

## Known limits

- **Seeds block on some schema changes.** Under `UpgradeMerge`, a seed that changes a table's primary key, or a
  graph's schema, is blocked for that dataset ("records cannot be matched", "graph schemas are not migrated"). Use
  `Replace` for such a release. Tables without a primary key cannot be merged when their rows collide.
- **Prefabs outside build scenes are not scanned.** The build finds the content of `DataContextBehaviour`s in the
  enabled build scenes, including prefab instances in them. A component in a prefab that is only instantiated at run
  time is not found. Declare its content with `DataContentBuild.Register(component.ToContentSet())`, for example
  from an `[InitializeOnLoad]` editor class. The registration is kept in a static list, so every domain reload
  (each script compile, and entering Play mode) clears it; `[InitializeOnLoad]` registers it again after each one.
- **Small content is not moved into TextAssets for you.** Only data assets choose by size (D1: "Ship as" Auto embeds
  up to 1 MB). Content declared at `shipped:/…` locations always goes to StreamingAssets. For TextAsset delivery, put
  a TextAsset in the Content list or mount a `TextAssetFileSystem` yourself.
- **Arrow data assets cannot be seeded.** Seeding reads files in a scratch context that has the built-in formats
  only, and Arrow IPC is not one of them. An Arrow `DataAsset` can be loaded with `DataAsset.LoadInto` into a context
  that called `UseRuntimeConnectivity()` (as `DataContextBehaviour` does), but not as a Content entry or a
  `ContentSource`. Convert it to Parquet to seed it.
- **The editor credential store is not encrypted.** `EditorCredentialStore` keeps secrets in plain `EditorPrefs` (on
  Windows the registry, on macOS a plist). Use it for development secrets only. `EnvironmentCredentialStore` holds
  values set in code only in memory, for the process.

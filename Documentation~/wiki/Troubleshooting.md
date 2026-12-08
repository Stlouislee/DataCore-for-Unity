# Troubleshooting

DataCore errors are `DataCoreException`s with a stable `Code`, which agents and tools can rely on. The
message says what to do.

| Code | Exception | Usual cause | What to do |
| --- | --- | --- | --- |
| `validation_error` | `QueryValidationException` | Unknown field, dataset or function, or wrong types. `Path` says where in the plan | Check names with `context.Queries.Validate(plan)` or the Query Debugger |
| `execution_error` | `QueryExecutionException` | A value failed at run time, e.g. mixing CRSs | Read the inner exception; transform or cast first |
| `limit_exceeded`, `timeout` | `QueryLimitException` | The result or scan was larger than `QueryOptions` allows, or the query took too long | Add a filter or limit, stream it, or raise the limit deliberately |
| `not_found` | `ResourceNotFoundException` | A dataset, view, operator, record or workspace doesn't exist (in this context or workspace) | Check `context.Datasets.All`, or the workspace's own context |
| `constraint_violation` | `ConstraintViolationException` | Key, unique, not-null or foreign-key rule | Fix the data. Sensitive values are never repeated in the message |
| `version_conflict` | `DataConflictException` | Another writer committed the dataset while a transaction worked on it | Retry the transaction |
| `storage_conflict` | `StorageConflictException` | A shared remote store changed since this context loaded it | Reopen the context and retry |
| `storage_error` | `StorageException` | The storage provider failed. Nothing was changed | Check the disk, path, lock (one context per store) or service |
| `capability_not_supported` | `CapabilityNotSupportedException` | The platform, connector or backend can't do this: no file system on WebGL, a connector that can't write, no isolated executor, no suitable backend | Run `PlatformValidator.Validate(context, target)`; use the suggested alternative (browser storage, gateway, remote executor) |
| `connector_error` | `ConnectorException` | A source failed: HTTP status, parsing, network | `source.LastError` and `Status`; retries are automatic for transient failures |
| `access_denied` | `AccessDeniedException` | A policy, or a remote service, refused this principal | `context.Security.AuditLog` shows who was refused what. Grant the role, or act as the right principal |
| `source_not_connected` | `SourceNotConnectedException` | A query reached a source restored from a project or seed, which is registered detached | `await context.Sources.ConnectAllAsync()` (or `source.StartAsync()`) once you trust where it connects |
| `seed_blocked` | `SeedException` | `DataSeed.Installer` could not apply a seed: an unresolved conflict, a changed primary key or graph schema, a keyless table that collides. `DataSeed.ApplyAsync` reports this in `SeedReport.Problems` instead | Read the problems. Use `Replace` for that release, or give the table a key. See [Shipped and Runtime Data](Shipped-And-Runtime-Data.md#known-limits) |
| `content_update_refused` | `ContentUpdateException` | `Reason`: `unsigned`, `bad_signature`, `hash_mismatch`, `size_mismatch`, `unsafe_path`, `downgrade`, `download_failed`, `bad_manifest`, `bad_key` | Sign the manifest with a key in `TrustedKeys`; republish files that do not match it |
| `operator_error` | `OperatorException` | An operator failed or rejected its inputs | The message names the parameter or input; `describe_operator` lists what it expects |

## Common situations

- **A view didn't update.**
  - Is its refresh policy `Manual` or `OnDemand`?
  - Is a `Views.Batch()` still open?
  - Read `view.State` and `view.Error`; the Runtime Monitor shows the same.
- **Sensitive columns come back null.** That's masking. The current principal lacks `ReadSensitive` on
  the dataset.
- **Inside a workspace, writes are refused.** Workspaces use the same policies as their base. Writing
  needs the Write permission there too.
- **Sync says `offline`.** The service couldn't be reached. Local edits are kept and sent next time.
  Errors and refusals are thrown, not reported as offline.
- **`'…' is open for writing` / `already open by another context`.** A file store or in-memory file is
  held by another context. Dispose it first.
- **A file in StreamingAssets is found in the editor but not on Android or WebGL.** It is inside the APK or on
  the web server. Mount it with `ShippedContent.MountAsync()` and read `shipped:/…`. Ship a `manifest.json`,
  which the build hook writes for you. To try the device path in the editor, set
  `ShippedContentOptions.SimulatePlatform`.
- **`'shipped:/…': shipped content is not mounted. Mount it first …`.** The platform has mounts, but nothing is
  mounted as `shipped` yet: the location was read before `ShippedContent.MountAsync()` finished, or after
  `ShippedContent.Unmount()`. Await the mount first. `UnityHostBootstrap.InstallHost()` keeps the mounts, so a custom
  credential store may be installed before or after mounting.
- **`'shipped:/…' is on the 'shipped' mount, but this platform's file system has no mounts.`** The context's platform
  file system is not a `MountedFileSystem`: a host or test that installed a plain file system, or a context created
  before `MountAsync` replaced such a platform. Install a `MountedFileSystem` (or mount before creating the
  context).
- **WebGL: data gone after a reload.** Use `BrowserStorageProvider`; the plain file provider is not
  persistent in browsers.
- **`TypeLoadException` at startup.** A bundled DLL in `Runtime/Plugins` was removed. Restore all five.
- **Obsolete warnings (`DataCoreStore`, `ITabularDataset`, …).** These are the 0.11 API. See the README's
  migration section and the CHANGELOG 0.12.0 notes.

## Getting more detail

- `context.Diagnostics.Events` holds recent structured events: queries, sources, streams, views.
- `context.Queries.Diagnose(plan)` shows the plan, per-operator timings and errors with their path.
- The DataCore Studio's Runtime Monitor and Query Debugger show the same information live.

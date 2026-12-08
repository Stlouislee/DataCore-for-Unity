# Installation

## Add the package

**Window → Package Manager → + → Add package from git URL…** and enter:

```
https://github.com/Stlouislee/DataCore-for-Unity.git
```

Or add it to `Packages/manifest.json`:

```json
{
  "dependencies": {
    "com.aroaro.datacore": "https://github.com/Stlouislee/DataCore-for-Unity.git"
  }
}
```

To pin a version, append a tag or commit: `…DataCore-for-Unity.git#<tag-or-sha>`.

## Requirements

| | |
| --- | --- |
| Unity | 2021.3 or newer; tested on 6000.4 |
| Required module | `com.unity.modules.unitywebrequest` (declared by the package; Unity adds it) |
| Optional | `com.unity.modules.uielements` on Unity 2023.2+ enables the UI Toolkit data sources |
| Optional | `com.unity.entities` 1.0+ enables `AroAro.DataCore.Entities` (tested with 1.5.0 on 6000.2, and on 6000.4 with its built-in 6.4.0, which Unity 6.4 substitutes for registry versions) |
| Scripting backends | Mono and IL2CPP. Core uses no reflection, threads or raw I/O, so it is safe under IL2CPP and WebGL |

## Assemblies

| Assembly | Contents | Unity dependency |
| --- | --- | --- |
| `AroAro.DataCore.Core` | Everything conceptual: data, queries, operators, views, workspaces, sync, security, tooling APIs | none (runs in plain .NET) |
| `AroAro.DataCore.LiteDb` | The LiteDB storage provider | none |
| `AroAro.DataCore.Runtime` | Managed file system, HTTP client transport, WebSocket/SSE, Arrow IPC, DataFrame interop | none |
| `AroAro.DataCore.Unity` | Components, bindings, the Unity host (logging, paths, main thread, frame pump, network), browser storage | UnityEngine |
| `AroAro.DataCore.Entities` | Optional ECS integration: views → entities, selections ↔ tag components. Compiles only when `com.unity.entities` (1.0 or newer) is installed; the package does not depend on it | Unity.Entities, Unity.Collections, Unity.Mathematics |
| `AroAro.DataCore.AgentAdapters` | MCP server and HTTP API for agents (opt-in, not auto-referenced) | none |
| `AroAro.DataCore.Editor` | DataCore Studio and inspectors | UnityEditor |

## Bundled libraries

`Runtime/Plugins` ships:

- **LiteDB.dll**
- **Microsoft.Data.Analysis.dll**
- **Apache.Arrow.dll**
- **Microsoft.ML.DataView.dll**
- **System.Collections.Immutable.dll**

Keep all of them. The last two are only needed by the others, and removing them fails at runtime with
`TypeLoadException`.

## A first context in a scene

1. Create a GameObject and add **DataContextBehaviour**. Choose its scope:
   - Component: lives with the object.
   - Scene: one per scene.
   - Application: survives scene loads.
2. Give it data:
   - list data assets, definitions or `shipped:/…` locations in its **Content** (a content plan, seeded when it
     starts; see [Shipped and Runtime Data](Shipped-And-Runtime-Data.md));
   - add a **DataSourceComponent** (a file, URL or gateway);
   - or create data from code with `GetComponent<DataContextBehaviour>().Context`.
3. Add a **DataViewComponent** with a query, and bindings such as **DataPropertyBinding** to drive
   transforms, materials or visibility from its result.

No component is required: `DataContext.Create()` works anywhere, including in edit mode and tests.

## Platform notes

The Unity host installs the services for each platform:

- the main-thread dispatcher;
- a per-frame work pump with a time budget;
- HTTP through `UnityWebRequest`;
- a credential store (`UnityHostBootstrap.Credentials`): in the editor `EditorCredentialStore` (EditorPrefs, per project), in players one in memory unless you set a keychain-backed `ICredentialStore`;
- a `MountedFileSystem` as the file system: plain paths and `persistent:/…` go to the persistent data path.
  Shipped content (StreamingAssets) is read as `shipped:/…` after `await ShippedContent.MountAsync()`, which works
  on Android and WebGL too. See [Shipped and Runtime Data](Shipped-And-Runtime-Data.md).

On WebGL there are no threads or raw sockets:

- Async work runs cooperatively within the frame budget.
- Use `BrowserStorageProvider` for persistence; it writes to IndexedDB after each commit. A `DataContextBehaviour`
  with Storage `Auto` and a storage file uses it there.
- There is no persistent file system. Shipped content is fetched over HTTP into memory.
- Reach databases and socket protocols through a DataCore gateway.

**Window → DataCore → Platform Validator** lists what a context uses that a target cannot run. The
equivalent code call is `PlatformValidator.Validate(context, PlatformValidator.WebGL)`.

# DataCore 开发体验（DX）设计：随包数据与运行时数据

状态：设计稿，待负责人确认。相关文档：[SPEC.md](SPEC.md) §11、§16、§17、§19，[CHECKLIST.md](CHECKLIST.md)，
[Architecture.md](../Architecture.md)。

**负责人的问题**：开发者有两类数据：(1) 随应用发布的数据；(2) 应用运行中产生或获取的数据。两类开发体验是否都支持，
尤其是第一类？

**结论**：第二类基本可用，运行时 API 完整，Studio 可以挂到 Play Mode 的上下文。第一类没有一条受支持的路径。
Definitions（Schema、Query、Dataflow、连接）可以作为 TextAsset 随包，但**数据本身**无法在 Android/Quest 和 WebGL 上可靠地随包读取。
场景组件没有内容入口，构建时不做校验，编辑器里的工作在重编译后丢失。

**设计原则**：本文给出一组**能力**，不规定流程。每项能力都有纯 C# API；编辑器、Inspector 和构建钩子只是调用这些 API 的客户端，
都可以不用（SPEC §16：所有 Editor 功能都有程序化 API，与运行时使用同一数据契约）。开发者可以按任意顺序、
用自己的工具组合这些能力：代码优先、编辑器优先、CI 驱动或混合。

状态标记：`[有]` 已支持；`[部分]` 能做到但需手写代码或有缺陷；`[无]` 缺失。证据格式为 `文件:行`。

---

## 1. 开发者画像与情境

| # | 情境 | 典型画像 | 数据从哪来、何时到 | 级别 |
| --- | --- | --- | --- | --- |
| S1 | **随包静态数据**：城市、展品、关卡表、教学数据集 | XR/移动可视化开发者，独立游戏开发者 | 编辑时作者提供，构建时打包，运行时只读 | **核心** |
| S2 | **种子 + 运行时修改**：首装写入种子，用户在设备上增删改，版本升级时种子也更新 | 教育、模拟、现场作业 App | 构建时 + 运行时，持久化 | **核心** |
| S3 | **纯运行时数据**：HTTP、SQL、MQTT、流、用户导入文件 | 数字孪生、企业仪表盘 | 运行时 | **核心**（基本已支持） |
| S4 | **远程源 + 随包离线快照**：先显示快照，在线时刷新 | WebGL 仪表盘、弱网移动端 | 构建时快照 + 运行时刷新 | **核心** |
| S5 | **编辑器内编写/编辑数据**：策划改数值表，所见即所得 | 团队中的策划、设计师 | 编辑时 | **核心** |
| S6 | **脚本/CI 生成数据**：从仓库外部数据批处理生成 | 管线工程师 | 构建前（无头） | 次核心 |
| S7 | **不重编译迭代数据**：Play Mode 中换数据、热重载 | 所有人 | 编辑时 / Play Mode | 次核心 |
| S8 | **发布后更新数据**（不发新版本） | Live-ops、展馆内容更新 | 运行时下载 | 次核心 |
| S9 | **团队版本控制与合并** | 多人团队 | 编辑时 | 次核心 |
| S10 | **大数据集**（≥100 MB，Parquet/Arrow） | 科研、GIS | 构建时或运行时 | 边缘但影响架构 |
| S11 | **密钥**：连接需要凭据，凭据绝不能随包 | 所有远程场景 | 运行时注入 | 核心约束 |
| S12 | **把运行结果固化为种子**：Play Mode 跑出结果后带回编辑器作为随包数据 | 模拟、AI 生成 | Play Mode → 编辑时 | 边缘 |

目标平台都要覆盖：Desktop、Android/Quest（StreamingAssets 在 APK 内，不能用 `System.IO` 读）、iOS（只读 bundle）、
WebGL（没有文件系统，只能用 HTTP 读，同源）。

---

## 2. 开发故事（现状核对）

### 故事 A（最重要）：XR 开发者把一个 CSV 数据集随 Quest 应用发布

| 步骤 | 开发者想做 / 想看到 | 现状 | 证据 |
| --- | --- | --- | --- |
| A1 | 把 `cities.csv` 拖进 `Assets/`，想看到 schema、行数、预览 | [无] Unity 把它当普通 TextAsset。仓库里没有 ScriptedImporter，也没有资产类型 | `Editor/` 下没有 `AssetImporter`/`ScriptedImporter` |
| A2 | 在编辑器里探索数据、写查询和视图 | [部分] Studio 的 scratch 上下文 → Connections → `file`。`root` 必须填绝对路径（平台文件系统的根在 persistentDataPath）。界面预填的 `path` 选项没有任何连接器读取 | `DataTools.cs:63`；`Connectors.cs:55`（只读 `root`）；`UnityHostBootstrap.cs:99` |
| A3 | 改完脚本回来，上下文还在 | [无] `StudioState` 没有序列化，`OnDisable`（窗口关闭和域重载都会触发）会 Dispose 所有自有上下文 | `DataCoreStudio.cs:48`、`:117-122`、`:163-164` |
| A4 | 把查询、视图和 schema 带到运行时 | [有] Export definitions → JSON → TextAsset → `DataDefinitions.Parse(text).Apply(ctx)` | `ProjectTools.cs:141-160`；`Definitions.cs:118` |
| A5 | 把**数据**带到运行时 | [无] 没有读取 StreamingAssets 或 Resources 的路径。`ManagedFileSystem` 用 `File.OpenRead`，Android 上 StreamingAssets 在 APK 内，读不到；WebGL 平台没有文件系统。唯一走得通的是手写 `ProjectExchange.Pack` → `.bytes` TextAsset → `Unpack`：全部数据进内存，编辑器里没有 Pack 按钮，文档也没有写。旧的 `DataCoreEditorComponent` 会自动加载 Resources 下的 CSV，但加载进的是已废弃的 `DataCoreStore` | `ManagedFileSystem.cs:29`；`UnityHostBootstrap.cs:99`；`ProjectExchange.cs:99-139`；`DataCoreEditorComponent.cs:184-186`；`DataCoreStore.cs:27` |
| A6 | 在场景里声明“这个上下文载入这些内容” | [无] `DataContextBehaviour` 只有 scope、name、storageFile 三个字段，而且同步创建上下文，没有“就绪”信号 | `DataContextBehaviour.cs:38-40`、`:56-73` |
| A7 | 构建前确认数据在 Quest 上读得到、不超大、不含密钥 | [无] `PlatformValidator` 只检查活动上下文，并把 Android 当作有文件系统，所以指向 StreamingAssets 的 file 源会通过校验，但运行时找不到文件。没有构建钩子 | `PlatformValidator.cs:34`、`:37`、`:58-63` |
| A8 | 发布后修正数据 | [无] 只能重新发版 | — |

另外：包内 `Runtime/Unity/SampleDatasets/Resources/.../california_housing_test.csv`（304 KB）会被打进**每个**用户的构建，
因为包内 Resources 也参与构建（`CaliforniaHousingDataset.cs:21`）。

### 故事 B（核心混合）：种子 + 设备上修改 + 升级

| 步骤 | 想做 | 现状 | 证据 |
| --- | --- | --- | --- |
| B1 | 持久化存储，各平台都可用 | [部分] 组件只提供 LiteDB，而 LiteDB 不支持 WebGL。`BrowserStorageProvider` 已存在，但组件里选不到 | `DataContextBehaviour.cs:63-64`；`LiteDbStorageProvider.cs:50-53`；`BrowserStorageProvider.cs:13-24` |
| B2 | 首次启动把种子写进已有的持久上下文 | [部分] `DataProject.Open` 总是新建一个内存上下文。把数据装进**已有**上下文的 `StateWriter` 是 internal，公开的只有逐个数据集复制的 `Workspace.Import` | `DataProject.cs:181`；`DatasetState.cs:46`；`Workspace.cs:74` |
| B3 | 只在首次（或种子变化时）写入 | [无] 需要应用自己记版本 | — |
| B4 | v1.1 修了种子里的错，要和用户的修改合并 | [无] 字段级三方合并已经实现，但只用于 Workspace，不能用“上一版种子”作为基线 | `Merge.cs:9-66`；`Workspace.cs:132` |
| B5 | 种子 schema 变了 | [部分] `SchemaDesign.MigrationTo` 已有，但没有接到种子流程 | `Definitions.cs:170` |

### 故事 C：远程源 + 随包离线快照（WebGL / 弱网移动端）

| 步骤 | 想做 | 现状 | 证据 |
| --- | --- | --- | --- |
| C1 | 在编辑器里配 HTTP 源并测试 | [部分/风险] Test、Discover、Preview、Refresh 都在主线程上 `GetAwaiter().GetResult()`。`UnityWebRequestTransport` 在编辑模式下于主线程发起请求，并在主线程回调完成，**很可能把编辑器卡死**（需要在 Unity 中确认） | `DataTools.cs:77`、`:100-111`；`UnityWebRequestTransport.cs:28`、`:47` |
| C2 | 填入密钥，重编译后还在，且不进仓库 | [部分] 编辑器的凭据存储是 `InMemoryCredentialStore`，域重载后丢失 | `UnityHostBootstrap.cs:100`；`DataTools.cs:136-141` |
| C3 | 保存连接配置 | [部分] DataDefinitions 能保存连接。**DataProject 不保存连接**：`sources.json` 只写目录条目的名称和描述，`Open` 也不读它。Wiki 却写着连接会进项目 | `DataProject.cs:102-103`、`:216-265`；`Usage-Guides.md:532` |
| C4 | 拍下当前数据作为随包快照 | [部分] 手动做：Import 模式 → Pack | — |
| C5 | 离线时先显示快照，在线后刷新 | [无] CachedReference 的缓存只在内存里，没有 fallback | `Sources.cs:20-21`、`:377` |
| C6 | WebGL 上的原始协议 | [有] Validator 会给出改走 gateway 的建议 | `PlatformValidator.cs:62` |

### 故事 D：策划在编辑器里改表、版本控制、不重编译迭代

| 步骤 | 想做 | 现状 | 证据 |
| --- | --- | --- | --- |
| D1 | 改记录 | [有] Data Inspector 能 Patch、Insert、Delete；[无] Undo | `DataTools.cs:365-370` |
| D2 | 改动写回源文件（CSV/JSONL 留在仓库里） | [部分] 只能手动导出（6-27） | — |
| D3 | 保存后 diff 清晰 | [部分] 数据集按 JSONL 逐行保存，便于 diff；但每次保存都会改 manifest 的 `saved` 时间戳，打开项目也会在 workspace 历史里追加 `open` 事件 | `DataProject.cs:145-153`、`:73`、`:205` |
| D4 | 合并冲突 | [无] 没有 merge driver 或 diff 工具（只有 Workspace 内的合并） | — |
| D5 | Play Mode 中换数据立即生效 | [部分] Studio 能挂上活动上下文。但没有“重载随包内容”的 API | `DataCoreStudio.cs:158-162` |

### 故事 E：CI / 编辑器脚本生成数据（纯代码）

| 步骤 | 现状 | 证据 |
| --- | --- | --- |
| E1 在 .NET 中生成数据 | [有] Core 无头可运行 | Architecture.md §3 |
| E2 打包 | [有] `ProjectExchange.Pack` | `ProjectExchange.cs:99` |
| E3 按目标平台校验**内容**（不是上下文） | [无] | `PlatformValidator.cs:37` |
| E4 Unity batchmode 入口（放置、清单、校验） | [无] 需要自己写 `-executeMethod` | — |

### 故事 F：纯运行时（数字孪生：SQL 经网关、MQTT、持久化、Play Mode 检查）

| 步骤 | 现状 | 证据 |
| --- | --- | --- |
| F1 代码注册 SQL、MQTT | [有] | `Sql.cs:370` |
| F2 场景组件里配置 `sql` | [部分] 注册表里的 `sql` 工厂直接抛异常，要求代码注入连接工厂 | `Connector.cs:308`；`DataSourceComponent.cs:56` |
| F3 Connection Manager 配 sql、messages、arrays | [无] 下拉框写死为 `file/http/gateway`，而且读的是 `DataDefinitions.ConnectorFactories`，不是 `context.Connectors` | `DataTools.cs:68`、`:127`；`Connector.cs:305-310`；`Definitions.cs:108-111` |
| F4 Play Mode 中检查、监控 | [有] | `DataCoreStudio.cs:158`；`ProjectTools.cs:51-76` |
| F5 把运行结果存成项目，带回作种子（S12） | [有] Project 标签页对活动上下文执行 Save | `ProjectTools.cs:121-123` |
| F6 在编辑器里打开设备上的 LiteDB 文件 | [部分] API 可以，Studio 没有入口 | — |
| F7 用户在设备上选文件导入（Android `content://`） | [有] | `PlatformFile.cs:42` |

### 故事 G：大数据集（Quest 上 400 MB Parquet）

| 步骤 | 现状 | 证据 |
| --- | --- | --- |
| G1 Reference 模式按需读 | [部分] `FileConnector` 每次读取都把整个文件读入（输出仍是列式批） | `Connectors.cs:77-91` |
| G2 随包的大文件在 Android 上随机访问 | [无] 需要先解压到持久目录 | — |
| G3 Pack/Unpack | [部分] 全部在内存中进行，上限 2 GB | `ProjectExchange.cs:117-121` |
| G4 大小预算提示 | [无] | — |

**最重要的故事**：A（发布数据，负责人的情境 1）、B（种子加升级，最常见的真实形态）、C（快照加离线，WebGL 和移动端必需）。
D 和 F 中的编辑器缺陷（持久化、Connection Manager）修复成本低，收益高。

---

## 3. UI/UX 设计

### 3.1 不做的流程假设

- 不假设数据放在 `Assets/` 里，也不假设一定用 StreamingAssets、Resources 或 Addressables。
- 不假设开发者使用 `DataContextBehaviour`、Studio、导入器或构建钩子中的任何一个。
- 不假设一个应用只有一个上下文、一个项目或一份种子。
- 不假设数据是表格（图、GeoJSON、Arrow 同样适用）。
- 不假设先在编辑器里编写再构建：数据也可能来自 CI、Play Mode 或运行时下载。
- 不假设使用 git，也不假设合并工具。
- 不假设开发者愿意在构建时承担任何开销：没有声明内容时，构建钩子什么都不做。
- 不替开发者决定种子的升级策略：默认最保守（`IfMissing`）。

### 3.2 界面一览（全部可选，每处都调用 §4 的同名能力）

| 界面 | 展示 / 操作 | 调用的能力 |
| --- | --- | --- |
| **数据文件导入器**（Inspector） | 格式选项、类型覆盖、主键；schema、行数、前 50 行、问题列表；“Open in Studio” | K5 Probe、K6 DataAsset |
| **DataContextBehaviour Inspector** | Storage（Auto/Memory/LiteDB/Browser）；Content 列表（拖入 DataAsset、definitions、`.dcpack`、`shipped:` 路径）；种子策略；针对当前构建目标的校验结果；“Open in Studio” | K3、K4、K7、K8 |
| **Studio 上下文栏** | 新增“从…打开”：组件的内容计划、项目文件夹、`.dcpack`、存储文件。scratch 上下文持久保存在 `Library/` | K7、K11 |
| **Studio Connections** | 连接器列表取自 `context.Connectors`，表单按选项描述符生成，测试异步进行并显示进度 | K12 |
| **Studio Project**（改名为 Project & Content） | Save（可选确定性保存）、Pack 成 `.dcpack`、Snapshot source、当前内容清单与构建预览 | K2、K9、K10、K14 |
| **Studio Platform** | 目标平台 × {上下文, 内容计划}，两类检查合并显示 | K8 |
| **Project Settings → DataCore** | 内容根目录、各平台的落地方式、大小预算、构建校验级别（Off/Warn/Error） | K8、K9 |
| **构建** | 控制台摘要一行，详情写入 `Library/DataCore/LastBuild.json` | K9 |
| **菜单** | `Assets/Create/DataCore/Definitions`、`Assets/DataCore/Pack Folder`、`Tools/DataCore/Validate Content` | K2、K8 |
| **运行时控制台** | `ContentNotFoundException`，说明 location、平台和建议（例如 “Android：StreamingAssets 需要 `ShippedContent.MountAsync`”） | K1、K3 |

```
DataContextBehaviour                          cities.parquet (DataCore Data File)
┌────────────────────────────────────────┐    ┌─────────────────────────────────────┐
│ Scope        [Scene        v]          │    │ Format   parquet    Key [id      v] │
│ Storage      [Auto         v] LiteDB/  │    │ Types    pop: Int64 → [Int32   v]   │
│              Browser(WebGL)            │    │ Ship as  [StreamingAssets   v]      │
│ Content                         [+]    │    │ ── 12,431 rows · 9 fields · 3.1 MB  │
│  1 defs.json        definitions  ✓     │    │ id │ name     │ pop    │ lat  │ ... │
│  2 cities (DataAsset) table      ✓     │    │  1 │ Auckland │ 1.6 M  │ -36.8│     │
│  3 shipped:/seed.dcpack  seed    ⚠     │    │ ⚠ 2 rows: 'pop' not an integer      │
│ Seed policy  [IfMissing    v]          │    │ [Open in Studio]                    │
│ ⚠ Android: seed.dcpack 180 MB > 64 MB  │    └─────────────────────────────────────┘
│   budget → materialize: PersistentCache│
│ [Open in Studio]  [Validate for target]│
└────────────────────────────────────────┘
```

### 3.3 可组合性如何保证

- 每个界面只读写 §4 的序列化类型（`DataContentPlan`、`ContentManifest`、`DataDefinitions`、`.dcproject`/`.dcpack`）。
  代码、CI 和编辑器生成的文件可以互相替换。
- 组件里的 Content 列表**就是**一个 `DataContentPlan`，可以导出成 JSON 由代码执行；代码构造的计划也可以显示在 Inspector 中。
- 构建钩子只调用 `DataContentBuild.Prepare`，CI 可以直接调用同一个函数，不依赖构建钩子。

---

## 4. 能力（主要交付）

约定：程序集名分别是 **Core** `AroAro.DataCore.Core`（不引用引擎，不直接做 I/O），**Runtime** `AroAro.DataCore.Runtime`（Composition），
**Unity** `AroAro.DataCore.Unity`，**Editor** `AroAro.DataCore.Editor`。
测试位置：“无头”指 `DataCore.Tests~`（xunit），“EditMode/PlayMode”指 `Tests/Editor`、`Tests/Runtime`，“WebGL 冒烟”指 `Tools~/webgl-smoke`。

### K1 位置与挂载（Data Locations & Mounts）

- **契约**：用 `mount:/path` 统一表示数据在哪里（`persistent:`、`shipped:`、`memory:`、绝对路径）。挂载点是只读或可写的 `IFileSystem`。
- **复用**：`IFileSystem`（`DataPlatform.cs:43`）。`FileConnector` 现有的 `root` 选项直接接受 `shipped:/data`，不新增连接器。
- **API**（Core，`AroAro.DataCore.Platform`）：
  ```csharp
  public sealed class MountedFileSystem : IFileSystem
  {
      public MountedFileSystem(IFileSystem defaultMount);              // 没有前缀的路径 = persistent
      public MountedFileSystem Mount(string name, IFileSystem fs, bool readOnly = false);
      public bool Unmount(string name);
      public bool TryGetMount(string name, out IFileSystem fs);
      public IReadOnlyCollection<string> Mounts { get; }
  }
  public sealed class ReadOnlyFileSystem : IFileSystem { public ReadOnlyFileSystem(IFileSystem inner); } // 写操作抛 AccessDeniedException；拒绝 .. 和绝对路径逃逸
  public static class DataLocation
  {
      public const string Persistent = "persistent", Shipped = "shipped", Memory = "memory";
      public static (string Mount, string Path) Parse(string location);
  }
  ```
  `FileConnector.Requires` 改为按 `root` 计算：根在已挂载的内容挂载点上时，不要求 `file-system` 能力（WebGL 也能读 `shipped:`）。
- **平台**：所有平台相同。`UnityHostBootstrap` 安装 `MountedFileSystem(persistent)`；WebGL 上 `persistent` 不挂载，以保持校验语义。
- **故事 / 界面**：A5、C5、G2；Connections 表单的 root 选择器；运行时错误信息。
- **测试**：无头测试覆盖挂载解析、只读、逃逸拒绝、FileConnector 经 `shipped:` 读取；PlayMode 测试检查 bootstrap 安装的挂载。

### K2 内容清单（Content Manifest）

- **契约**：随包内容附带一份清单：文件、大小、sha256、种类、适用平台、内容版本。用于 Android/WebGL 上无法 List 时的查找、完整性校验和更新比对。
- **API**（Core，`AroAro.DataCore.Workspaces`）：
  ```csharp
  public sealed class ContentManifest
  {
      public const int FormatVersion = 1;
      public string ContentVersion { get; set; }
      public IReadOnlyList<ContentEntry> Files { get; }
      public static ContentManifest Build(IFileSystem fs, string root, string contentVersion);
      public JsonNode ToJson(); public static ContentManifest FromJson(JsonNode n);
      public IReadOnlyList<string> Verify(IFileSystem fs, string root);   // 缺失或哈希不符
  }
  public sealed class ContentEntry { public string Path, Sha256, Kind; public long Bytes; public IReadOnlyList<string> Platforms; }
  ```
- **平台**：格式与平台无关。
- **故事 / 界面**：A7、C4、S8、E2；构建报告；Project & Content 标签页。
- **测试**：无头测试 Build/Verify 往返、篡改检测。

### K3 随包内容读取（Shipped Content）

- **契约**：把构建中的只读内容挂载为 `shipped:`，在各平台上以同一种方式读取；落地方式可选。
- **复用**：K1、K2、`InMemoryFileSystem`（`ProjectExchange.cs:19`）、`INetworkTransport`/`UnityWebRequest`。
- **API**（Unity）：
  ```csharp
  public static class ShippedContent
  {
      public static Task<IFileSystem> MountAsync(ShippedContentOptions options = null, CancellationToken ct = default);
      public static bool IsMounted { get; }
  }
  public sealed class ShippedContentOptions
  {
      public string Root { get; set; } = "DataCore";                 // StreamingAssets 下的目录
      public Materialize Materialize { get; set; } = Materialize.Auto;
      public long MemoryLimitBytes { get; set; } = 64L << 20;
      public IReadOnlyList<string> Preload { get; set; }             // 其余文件在首次访问时加载
  }
  public enum Materialize { Auto, Direct, Memory, PersistentCache }
  public sealed class TextAssetFileSystem : IFileSystem              // 小内容：字节存在资产里，所有平台同步可读
  { public TextAssetFileSystem(IEnumerable<KeyValuePair<string, TextAsset>> files); }
  ```
- **平台**：

  | 平台 | 读取方式 | Auto 的落地方式 |
  | --- | --- | --- |
  | Desktop / Editor | StreamingAssets 是真实目录，直接同步读取 | Direct |
  | iOS | bundle 内的只读目录 | Direct |
  | Android / Quest | APK 内（`jar:`），通过 UnityWebRequest 读取 | 小于限额时 Memory，否则 PersistentCache（首启复制并校验哈希，之后可随机访问） |
  | WebGL | 同源 HTTP | Memory；超出预算时发出警告（K8） |

  Editor 中可以设 `Materialize` 或选项 `SimulatePlatform`，强制走 Android/WebGL 的代码路径（读 `file://` URL），以便在本机测试。
- **故事 / 界面**：A5、B2、C5、G2；DataContextBehaviour 的 Content 列表；导入器的 “Ship as”。
- **测试**：PlayMode 测试（编辑器内模拟 Android/WebGL 路径，读 `file://`）；WebGL 冒烟中增加“读取随包 Parquet 并查询”；
  Android 只能在真机上手动跑，提供 `Tools~/android-smoke.sh`（adb），不进 CI。

### K4 种子与升级（Data Seed）

- **契约**：把一份内容（项目、`.dcpack`、definitions、单个文件）装入**已有**上下文，策略可选；记录装入了什么，作为下次升级的基线。
- **复用**：`StateWriter.Install`（copy-on-write）、`MergeOptions`/`MergeResult`/`MergeConflict`（`Merge.cs`）、`SchemaDesign.MigrationTo`、
  `DataDefinitions.Apply`。种子记录存在以 `_` 开头的内部数据集 `_datacore_seed` 中（Capture 会忽略 `_` 前缀，见 `Definitions.cs:48`）。
- **API**（Core，`AroAro.DataCore.Workspaces`）：
  ```csharp
  public abstract class ContentSource
  {
      public static ContentSource Project(IFileSystem fs, string path);
      public static ContentSource Archive(IFileSystem fs, string path);   // .dcpack
      public static ContentSource Archive(byte[] dcpack);
      public static ContentSource Definitions(string json);
      public static ContentSource File(IFileSystem fs, string path, string dataset, FormatOptions format = null, IReadOnlyList<string> key = null);
      public string Name { get; }
      public abstract string Fingerprint { get; }
  }
  public enum SeedPolicy { IfMissing, Replace, UpgradeMerge }
  public sealed class SeedOptions
  {
      public SeedPolicy Policy { get; set; } = SeedPolicy.IfMissing;
      public string ContentVersion { get; set; }
      public MergeOptions Merge { get; set; } = new MergeOptions { Policy = ConflictPolicy.PreferTarget }; // 用户的修改优先
      public bool MigrateSchemas { get; set; } = true;
  }
  public static class DataSeed
  {
      public static Task<SeedReport> ApplyAsync(DataContext context, ContentSource source, SeedOptions options = null, CancellationToken ct = default);
      public static SeedRecord Recorded(DataContext context, string sourceName);   // 版本、指纹、时间
  }
  public sealed class SeedReport { public IReadOnlyList<string> Created, Updated, Skipped, Problems; public IReadOnlyList<MergeConflict> Conflicts; }
  ```
  `UpgradeMerge` 做三方合并：基线是上一版种子（需要保存基线状态，或者保存上一版的 `.dcpack`），一方是用户当前的数据，另一方是新种子。
- **平台**：所有平台相同（纯 Core）；持久化取决于上下文的存储。
- **故事 / 界面**：B2–B5、S8、A5；组件的 Seed policy；Studio 的 “Apply as seed”。
- **测试**：无头测试覆盖三种策略、指纹不变时不重复写入、三方合并的字段级冲突、schema 迁移，以及 LiteDB/文件存储的重启场景（复用存储契约测试的夹具）。

### K5 数据文件探测（Probe）

- **契约**：给定一个流和格式选项，返回 schema、行数（或估计值）、样本行和问题列表，不建上下文。
- **复用**：`IDataFormatProvider.Read`（`Formats.cs:59-68`）、`FormatRegistry`（`Formats.cs:79`）、`ColumnTypeInference`。
- **API**（Core，`AroAro.DataCore.Connectivity`）：
  ```csharp
  public static class DataFileProbe
  {
      public static ProbeResult Probe(Stream input, string fileName, FormatOptions options = null, FormatRegistry formats = null, int sampleRows = 50);
  }
  public sealed class ProbeResult { public Schema Schema; public long? Rows; public IReadOnlyList<object[]> Sample; public IReadOnlyList<string> Issues; public string Format; }
  ```
- **平台**：所有平台（运行时也可用于用户导入文件的预览，配合 `PlatformFile`）。
- **故事 / 界面**：A1、F7；导入器 Inspector。
- **测试**：无头测试，每种格式各一份夹具（复用 `Fixtures/parquet`）。

### K6 数据资产与导入器（DataAsset / ScriptedImporter）

- **契约**：Assets 中的数据文件可以成为 `DataAsset`，带导入设置、schema 和预览，并能在构建中以选定的方式随包。导入器**可选**，不改变 Unity 对 `.csv`/`.json` 的默认处理。
- **复用**：K5、`FormatOptions`、`Schema` JSON、K3 的落地方式。
- **API**：
  ```csharp
  // Unity（运行时可引用）
  public sealed class DataAsset : ScriptableObject
  {
      public string Format { get; }  public Schema Schema { get; }  public FormatOptions Options { get; }
      public IReadOnlyList<string> Key { get; }  public ShipMode Ship { get; }   // Embedded（字节存在资产里）| StreamingAssets | None（仅编辑器）
      public string ShippedLocation { get; }                                      // 例如 "shipped:/cities.parquet"
      public ContentSource ToContentSource();                                     // 交给 K4
  }
  // Editor
  [ScriptedImporter(1, new[] { "parquet", "arrow", "feather", "jsonl", "geojson", "graphml", "dcpack" }, new[] { "csv", "tsv", "json", "xlsx" })]
  public sealed class DataFileImporter : ScriptedImporter { /* 类型覆盖、主键、Ship 模式 */ }
  public static class DataFileImport { public static void UseFor(string assetPath, bool enable); } // 通过 AssetDatabase.SetImporterOverride，按文件或批量切换
  ```
- **平台**：编辑器中运行；`DataAsset` 在运行时按 Ship 模式选择 K3 的读取方式。
- **故事 / 界面**：A1、A6、D2；导入器 Inspector、组件 Content 列表。
- **测试**：EditMode 测试导入夹具，检查 schema、预览、override 开关、重新导入后设置保留；PlayMode 测试从 `DataAsset` 装入上下文。

### K7 内容计划（DataContentPlan）与组件接入

- **契约**：一个可序列化的有序列表，描述“这个上下文启动时载入什么、怎么载入”。组件、代码和 CI 共用这一个类型。
- **复用**：K4 `ContentSource`/`SeedOptions`；`DataDefinitions`。
- **API**：
  ```csharp
  // Core
  public sealed class DataContentPlan
  {
      public IList<ContentStep> Steps { get; }                      // 每步 = 内容位置 + 种类 + SeedOptions
      public JsonNode ToJson(); public static DataContentPlan FromJson(JsonNode n);
      public Task<IReadOnlyList<SeedReport>> RunAsync(DataContext context, Func<string, ContentSource> resolve, CancellationToken ct = default);
  }
  // Unity：DataContextBehaviour 新增
  [SerializeField] StorageMode storage = StorageMode.Auto;        // Auto | Memory | LiteDb | Browser
  [SerializeField] List<ContentRef> content;                     // DataAsset / TextAsset / shipped 路径
  public Task Ready { get; }  public UnityEvent onReady;  public DataContentPlan Plan { get; }
  ```
  `Context` 仍然在首次访问时同步创建（行为不变）；内容异步载入，完成后 `Ready` 结束，期间到达的绑定照常订阅视图。
- **平台**：`StorageMode.Auto` 在 WebGL 上选 `BrowserStorageProvider`，其他平台选 LiteDB（填了文件名时）或内存。
- **故事 / 界面**：A6、B1、B2、D5（`ReloadContentAsync()`）；组件 Inspector、Studio 的“从组件的内容计划打开”。
- **测试**：无头测试计划的 JSON 往返与执行；PlayMode 测试组件 Ready、`onReady`、WebGL 下 Auto 选到 Browser 存储（用模拟的平台能力）。

### K8 内容校验（ContentValidator）

- **契约**：不实例化应用，按目标平台静态检查一份内容（计划、definitions、项目、清单），输出 `PlatformIssue`。
- **复用**：`PlatformIssue`/`PlatformCapabilities`/`PlatformValidator`（K8 是它的第二个入口，问题模型相同）。
- **检查项**：位置能否到达（例如 Android 上的 `persistent:` 里不会有随包文件；`Assets/` 绝对路径）；按平台的大小预算；格式可读性；
  连接器在目标平台上是否可用（把 definitions 装进一个使用目标平台能力的空上下文后，交给 `PlatformValidator`）；
  **密钥扫描**（连接选项中疑似 token/password/连接串密码、URL 中的 `key=`，以及数据中标记为 `Sensitive` 的字段）；
  `credential_key` 是否有提供者；种子 schema 与已发布版本是否兼容（给出迁移预览）。
- **API**（Core，`AroAro.DataCore.Tooling`）：
  ```csharp
  public static class ContentValidator
  {
      public static IReadOnlyList<PlatformIssue> Validate(DataContentPlan plan, Func<string, ContentSource> resolve, PlatformCapabilities target, ContentBudget budget = null);
      public static IReadOnlyList<PlatformIssue> Validate(DataDefinitions definitions, PlatformCapabilities target);
      public static IReadOnlyList<PlatformIssue> ScanSecrets(DataDefinitions definitions);
  }
  public sealed class ContentBudget { public long MaxTotalBytes, MaxFileBytes, MaxInMemoryBytes; public static ContentBudget For(PlatformCapabilities t); }
  ```
- **平台**：在编辑器、CI 或运行时都能跑。
- **故事 / 界面**：A7、C3、E3、S11；组件 Inspector、Platform 标签页、构建钩子、`Tools/DataCore/Validate Content`。
- **测试**：无头测试为每条规则各备一份正例和反例；确认 `PlatformValidator` 现有测试不变。

### K9 构建集成（DataContentBuild）

- **契约**：构建前把声明的内容放到目标位置，生成清单，执行校验，按设置让构建失败；构建后清理生成的文件。没有声明任何内容时什么都不做。
- **复用**：K2、K6、K7、K8、`ProjectExchange.Pack`。
- **API**（Editor）：
  ```csharp
  public static class DataContentBuild
  {
      public static DataContentBuildReport Prepare(BuildTarget target, DataContentBuildOptions options = null);  // CI 可直接调用
      public static void Cleanup(DataContentBuildReport report);
  }
  public sealed class DataContentBuildOptions { public IReadOnlyList<DataContentPlan> Plans; public ValidationLevel Level = ValidationLevel.Error; public bool ConvertCsvToParquet; public string ContentVersion; }
  internal sealed class DataContentBuildProcessor : IPreprocessBuildWithReport, IPostprocessBuildWithReport { }
  public static class DataContentCli { public static void Run(); }   // -executeMethod：validate | pack | snapshot | prepare
  ```
  内容来源（可以叠加）：`DataContentSettings`（Project Settings）、构建场景里 `DataContextBehaviour` 的计划、代码注册（`DataContentBuild.Register(plan)`）。
- **平台**：编辑器 / batchmode。
- **故事 / 界面**：A7、E4、S6；构建控制台摘要、`LastBuild.json`。
- **测试**：EditMode 测试直接调用 `Prepare`/`Cleanup`（不真正构建），检查生成的文件、清单和失败级别；
  用 `Tools~/unity-test.sh` 的宿主工程跑一次 Standalone 构建冒烟；WebGL 冒烟复用此流程。

### K10 源快照与离线回退（Snapshot & Fallback）

- **契约**：把一个已注册源的当前数据存为文件（Parquet/Arrow，附 schema 和抓取时间）；运行时 Reference/CachedReference 源可以声明一个 fallback 位置，源不可达时使用它，并持久化上一次成功获取的数据。
- **复用**：`IDataFormatProvider.Write`（导出 6-27）、`SourceOptions`、K1 位置。
- **API**（Core）：
  ```csharp
  public static class SourceSnapshot
  {
      public static Task<SnapshotInfo> CaptureAsync(DataContext context, string source, IFileSystem fs, string path, string format = "parquet", CancellationToken ct = default);
  }
  // SourceOptions 新增
  public string Fallback { get; set; }              // "shipped:/snapshots/traffic.parquet"
  public string PersistentCache { get; set; }       // "persistent:/cache/traffic.parquet"；最近一次成功获取的数据
  // SourceStatus 新增状态：ServingFallback（带数据时间）
  ```
- **平台**：所有平台；WebGL 上的持久缓存走浏览器存储。
- **故事 / 界面**：C4、C5、S4；Studio 的 “Snapshot source”；`DataContentCli snapshot`。
- **测试**：无头测试用会断开的假传输，验证回退、恢复、状态事件和数据时间；WebGL 冒烟中断网后仍有数据。

### K11 编辑器上下文持久化与编辑器凭据

- **契约**：Studio 打开的上下文在域重载和重启后都还在；编辑器里输入的密钥保存在用户本机，绝不写进 `Assets/` 或项目文件。
- **复用**：`FileStorageProvider`（存放在 `Library/DataCore/scratch/<name>`）、`ICredentialStore`。
- **API**（Editor）：
  ```csharp
  public static class EditorDataContexts
  {
      public static DataContext OpenScratch(string name);                 // Library 下的持久 scratch
      public static DataContext OpenProject(string folder);               // 记住路径，重载后重新打开
      public static DataContext OpenStorage(string liteDbOrFolder);       // 例如从设备拉回的数据库
      public static IReadOnlyList<DataContext> Open { get; }
  }
  public sealed class EditorCredentialStore : ICredentialStore { }        // EditorPrefs，键带项目哈希
  ```
  （Runtime 程序集另提供 `EnvironmentCredentialStore`，从环境变量读取，供 CI 和服务器使用。）
- **故事 / 界面**：A3、C2、F6；Studio 上下文栏。
- **测试**：EditMode 测试：关闭再打开窗口后上下文还在；调用 `EditorUtility.RequestScriptReload` 后在 `[UnityTest]` 中检查恢复；凭据不出现在 `Assets/` 的任何文件中。

### K12 连接器目录与选项描述

- **契约**：可用连接器以 `context.Connectors` 为唯一来源；每个连接器声明自己的选项（键、类型、是否必填、是否为密钥、说明），界面据此生成表单，校验据此报告未知键。
- **复用**：`ConnectorRegistry`（`Connector.cs:297`）、`ConnectorDescriptor`（`Connector.cs:42`）。
  `DataDefinitions.Apply` 解析连接器的顺序改为：参数 → `context.Connectors` → 静态 `ConnectorFactories`（保留兼容）。
- **API**（Core）：
  ```csharp
  public sealed class ConnectorOptionDescriptor { public string Key, Type, Description, Default; public bool Required, Secret; }
  // ConnectorDescriptor 新增
  public IReadOnlyList<ConnectorOptionDescriptor> Options { get; set; }
  // ConnectorRegistry 新增
  public ConnectorDescriptor Describe(string name);
  ```
  `sql` 的工厂需要连接工厂，改为 `Register("sql", () => new SqlConnector(factory, SqlDialect.PostgreSql))` 一类的显式注册，Connection Manager 显示“需要代码注册”。
- **故事 / 界面**：C1、F2、F3；Connections 标签页、DataSourceComponent Inspector（可选的下拉框）。
- **测试**：无头测试：描述符覆盖所有内置连接器的实际选项键（对 `Options["…"]` 的用法做反射或 grep 一致性检查）；
  带 `messages` 连接的 definitions 不传工厂也能 Apply。EditMode 测试：Connections 表单列出 `context.Connectors.Names`。

### K13 项目格式补全（DataProject：连接、确定性、子集）

- **契约**：项目保存并恢复连接（数据引用，SPEC §11.1）；可以选择确定性保存（同一内容重存时逐字节相同）；可以只保存部分内容，用于随包。
- **复用**：`DataProject`、`ConnectionDefinition`（连接的 JSON 形状与 definitions 相同）、`DataProject.Migrations`（格式升到 v2，提供 v1 → v2 迁移）。
- **API**（Core）：
  ```csharp
  public sealed class ProjectSaveOptions
  {
      public bool Deterministic { get; set; }                 // 不写 saved 时间戳；记录按键排序；打开时不追加 open 事件
      public bool IncludeWorkspaces { get; set; } = true;
      public bool IncludeLineage { get; set; } = true;
      public bool IncludeConnections { get; set; } = true;
      public Func<Dataset, bool> Datasets { get; set; }
  }
  public static void Save(DataContext context, string path, string name = null, IFileSystem fileSystem = null, ProjectSaveOptions options = null);
  public static DataContext Open(string path, IFileSystem fileSystem, DataContextOptions options, out IReadOnlyList<string> problems); // 连接注册失败时不抛异常
  // ProjectExchange 新增
  public static byte[] Pack(DataContext context, string name, ProjectSaveOptions options);
  public static DataContext Unpack(Stream archive, DataContextOptions options = null);
  ```
- **故事 / 界面**：C3、D3、S9、A5；Project & Content 标签页。
- **测试**：无头测试：带 http/file 源的项目往返且不含密钥；确定性保存两次结果逐字节相同；v1 项目能打开；子集保存。

### K14 内容更新（ContentUpdater，可选）

- **契约**：根据远程清单判断内容是否更新；下载 `.dcpack`，校验 sha256，暂存到 `persistent:`，再用 K4 应用。不依赖任何云服务，URL 由应用提供。
- **复用**：K2、K4、`INetworkTransport`、`ProjectExchange`。
- **API**（Core）：
  ```csharp
  public static class ContentUpdater
  {
      public static Task<ContentUpdate> CheckAsync(DataContext context, string manifestUrl, CancellationToken ct = default);
      public static Task<SeedReport> ApplyAsync(DataContext context, ContentUpdate update, SeedOptions options, CancellationToken ct = default);
  }
  ```
- **平台**：所有平台，WebGL 受 CORS 约束；签名校验见开放决策 D7。
- **故事 / 界面**：A8、S8。
- **测试**：无头测试用假传输，覆盖哈希不符拒绝、断点后重试、应用后记录版本；WebGL 冒烟。

### 4.x 组合示例：同一组能力的两种工作流

**工作流一：纯代码（CI 生成 + 运行时种子）**，不碰 Inspector、Studio 或构建钩子：

```csharp
// CI（.NET 或 Unity batchmode）：生成、校验、打包
using var ctx = DataContext.Create();
ctx.Sources.Register("cities", new FileConnector(), SourceOptions.Import());            // 现有
var pack = ProjectExchange.Pack(ctx, "world", new ProjectSaveOptions { Deterministic = true });  // K13
foreach (var t in new[] { PlatformValidator.Mobile, PlatformValidator.WebGL })
    if (ContentValidator.Validate(DataDefinitions.Capture(ctx), t).Any(i => i.Severity == PlatformIssueSeverity.Error)) Environment.Exit(1); // K8
File.WriteAllBytes("Assets/StreamingAssets/DataCore/world.dcpack", pack);
File.WriteAllText("Assets/StreamingAssets/DataCore/manifest.json",
    ContentManifest.Build(new ManagedFileSystem("Assets/StreamingAssets"), "DataCore", "2026.12").ToJson().ToJson(true)); // K2

// 运行时（任意 MonoBehaviour 或纯 C#）
var shipped = await ShippedContent.MountAsync();                                          // K3
var app = DataContext.Create(new DataContextOptions { Storage = new LiteDbStorageProvider(path) });
var report = await DataSeed.ApplyAsync(app, ContentSource.Archive(shipped, "world.dcpack"),
    new SeedOptions { Policy = SeedPolicy.UpgradeMerge, ContentVersion = "2026.12" });   // K4
```

**工作流二：编辑器优先**，开发者没写一行加载代码：

1. 把 `cities.parquet` 拖进 `Assets/Data/`。导入器（K6，内部调用 K5）显示 schema 和预览，Ship 设为 StreamingAssets。
2. 在场景的 `DataContextBehaviour` 上把 Storage 设为 Auto，Content 中拖入 `cities` 和 `defs.json`，Seed policy 选 IfMissing（K7）。
3. 点 “Open in Studio”：Studio 按同一个计划在持久 scratch 中打开上下文（K11），在里面写查询和视图，再 Export definitions 覆盖 `defs.json`。
4. Inspector 中显示 Android 的校验结果（K8）。构建时，构建钩子（K9）把文件放入 StreamingAssets，写清单，再校验一次。
5. 运行时，组件执行计划：`ShippedContent.MountAsync`（K3）→ `DataSeed.ApplyAsync`（K4）→ 触发 `onReady`。

两条流程产出的是**同一组文件**（`.dcpack`/数据文件、`manifest.json`、definitions JSON），可以混用。
例如 CI 生成 `world.dcpack`，开发者再把它拖进组件的 Content 列表。

---

## 5. 现有编辑器工具的缺陷

| # | 缺陷 | 证据 | 严重度 |
| --- | --- | --- | --- |
| E1 | 随包数据没有任何受支持的读取路径（Android/WebGL） | `ManagedFileSystem.cs:29`；`UnityHostBootstrap.cs:99`；仓库中没有 `streamingAssetsPath` | **高** |
| E2 | DataProject 不保存也不恢复连接，与 SPEC §11.1“数据引用”和 Wiki 的说法不符 | `DataProject.cs:102-103`、`:216-265`；`Usage-Guides.md:532` | **高** |
| E3 | Studio 中 HTTP 的 Test/Discover/Preview/Refresh 在主线程阻塞等待，很可能卡死编辑器 | `DataTools.cs:77`、`:100-111`；`UnityWebRequestTransport.cs:47` | **高**（需在 Unity 中确认） |
| E4 | scratch 和已打开项目的上下文在域重载时丢失 | `DataCoreStudio.cs:48`、`:117-122` | 中高 |
| E5 | Connection Manager 只有 file/http/gateway；与 `context.Connectors` 是两套注册表；`DataDefinitions.Apply` 不认 `messages`/`arrays`/`sql` | `DataTools.cs:68`、`:127`；`Definitions.cs:108-111`、`:127`；`Connector.cs:305-310` | 中 |
| E6 | 预填的 `path` 选项没有任何连接器读取；没有选项描述，表单只能靠猜 | `DataTools.cs:63`；`Connectors.cs:55`；`Connector.cs:42-62` | 中 |
| E7 | 编辑器的密钥在域重载后丢失 | `UnityHostBootstrap.cs:100` | 中 |
| E8 | DataContextBehaviour 没有内容入口、没有 Ready 信号；WebGL 上无法在组件中选择存储 | `DataContextBehaviour.cs:38-40`、`:63-64` | 中 |
| E9 | Platform Validator 只检查活动上下文；Android 被视为有文件系统，于是随包文件的问题查不出来 | `PlatformValidator.cs:34`、`:37` | 中 |
| E10 | 包内 Resources 下的 304 KB 示例 CSV 会进入每个用户构建 | `Runtime/Unity/SampleDatasets/Resources/...` | 中（低成本修复） |
| E11 | 项目保存时写时间戳，打开时追加事件，在版本控制中产生无意义的 diff | `DataProject.cs:73`、`:205` | 低中 |
| E12 | Data Inspector 的编辑没有 Undo，也不能写回源文件 | `DataTools.cs:365-370` | 低中 |
| E13 | Project 标签页默认存到 `Assets/`，但存出的 `.jsonl` 不是 TextAsset，又不在 StreamingAssets，构建中用不上；界面没有提示 | `ProjectTools.cs:115`、`:164-169` | 低 |
| E14 | 没有新组件的自定义 Inspector；只有旧 `DataCoreEditorComponent` 有 | `DataCoreEditor.cs:11` | 低 |

---

## 6. 建议新增的清单条目（P10）

建议新增阶段行：`| P10 | 开发体验：随包数据、种子、内容校验与编辑器补全 | 下方「P10」各条目通过；16-17、11.1-03 重新勾选 |`。
每组可以独立发布。顺序：A 先行（修复现有缺陷，不依赖其他组）；B → C → D；E、F 依赖 B；G、H 可以独立进行。

### A. 编辑器与项目格式修复（E2–E7、E10、E11）

- [ ] **10A-01** `DataDefinitions.Apply` 先查 `context.Connectors`，再查静态工厂；Connection Manager 列出 `context.Connectors.Names`。
  验收：无头测试，带 `messages` 连接的 definitions 不传工厂即可 Apply；EditMode 测试，表单列出所有已注册连接器。
- [ ] **10A-02** `ConnectorDescriptor.Options`（`ConnectorOptionDescriptor`）覆盖所有内置连接器；Connections 表单按描述生成，去掉 `path` 预填。
  验收：无头一致性测试，描述的键集合等于连接器源码中实际读取的 `Options["…"]` 键集合。
- [ ] **10A-03** Studio 中所有连接操作改为异步并显示进度，主线程上不再出现 `GetResult()`。
  验收：EditMode `[UnityTest]`：在只能于主线程完成的假传输上执行 Test，10 秒内完成，编辑器不阻塞。
- [ ] **10A-04** DataProject 保存并恢复连接（格式 v2 + v1 迁移）；`Open(..., out problems)`。
  验收：无头测试，带 http 和 file 源的项目往返后能查询，文件中不含密钥，v1 夹具能打开。
- [ ] **10A-05** `ProjectSaveOptions`（Deterministic、子集、可选的 lineage/workspaces）；`Pack(context, name, options)`。
  验收：同一上下文确定性保存两次，所有文件逐字节相同；打开后再保存也不产生 diff。
- [ ] **10A-06** `EditorDataContexts`：scratch、项目、存储文件三类上下文在域重载后恢复。
  验收：EditMode `[UnityTest]`，`RequestScriptReload` 之后，上下文的数据集和视图都在。
- [ ] **10A-07** `EditorCredentialStore`（EditorPrefs + 项目哈希）、`EnvironmentCredentialStore`。
  验收：重载后能取回密钥；扫描 `Assets/` 和 `ProjectSettings/`，不含测试密钥。
- [ ] **10A-08** 示例 CSV 移到 `Samples~`，`CaliforniaHousingDataset` 改为按需加载。
  验收：空工程 Standalone 构建的 `BuildReport` 中不出现该文件。

### B. 挂载与随包读取（K1–K3）

- [ ] **10B-01** `MountedFileSystem`、`ReadOnlyFileSystem`、`DataLocation`；`FileConnector` 支持 `root: shipped:/…`，`Requires` 按 root 计算。
  验收：无头测试，读取挂载内容、只读、`..` 和绝对路径逃逸被拒；WebGL 能力下 file 源读 `shipped:` 时 Validator 不报错。
- [ ] **10B-02** `ContentManifest`（Build/Verify/JSON）。验收：无头测试，篡改一个字节后 `Verify` 报告该文件。
- [ ] **10B-03** `ShippedContent.MountAsync`，支持 Direct/Memory/PersistentCache 和编辑器内模拟。
  验收：PlayMode 测试，在模拟的 Android 和 WebGL 路径下读取随包 Parquet 并执行查询；PersistentCache 第二次启动不再复制（按哈希判断）。
- [ ] **10B-04** `UnityHostBootstrap` 安装 `MountedFileSystem`；`TextAssetFileSystem`。验收：PlayMode 测试。
- [ ] **10B-05** 实测：WebGL 冒烟读取随包内容；Android 冒烟脚本 `Tools~/android-smoke.sh`（真机手动运行，PR 附输出）。

### C. 种子（K4）

- [ ] **10C-01** `ContentSource`、`DataSeed.ApplyAsync`，支持 IfMissing 和 Replace；种子记录保存在 `_datacore_seed`。
  验收：无头测试，LiteDB 上下文“重启”后指纹不变则不重复写入。
- [ ] **10C-02** `UpgradeMerge`：以上一版种子为基线做三方字段级合并，复用 `MergeOptions`。
  验收：无头测试，同一记录上用户改 A 字段、新种子改 B 字段，自动合并；双方都改同一字段时按 `ConflictPolicy` 处理并报告。
- [ ] **10C-03** 种子之间的 schema 变化经 `SchemaDesign.MigrationTo` 迁移，迁移结果写入报告。
  验收：无头测试，新增和转换字段后数据保留。

### D. 组件与内容计划（K7）

- [ ] **10D-01** `DataContentPlan`（JSON、RunAsync）。验收：无头测试，计划往返；执行顺序为 definitions → 种子。
- [ ] **10D-02** `DataContextBehaviour`：`storage` Auto、`content`、`Ready`/`onReady`、`ReloadContentAsync`。
  验收：PlayMode 测试，组件内容就绪后绑定显示数据；模拟 WebGL 能力时 Auto 选中 Browser 存储；Reload 后视图刷新。
- [ ] **10D-03** `DataContextBehaviour` 自定义 Inspector（内容状态、当前目标的校验结果、Open in Studio）。
  验收：EditMode 测试，Inspector 绘制无异常；Open in Studio 后 Studio 中的数据集与计划一致。

### E. 导入器与数据资产（K5、K6）

- [ ] **10E-01** `DataFileProbe`。验收：无头测试，每种内置格式的夹具都返回正确的 schema 和样本。
- [ ] **10E-02** `DataFileImporter` + `DataAsset`（主扩展名 + 可选覆盖 csv/tsv/json/xlsx）。
  验收：EditMode 测试，导入夹具后 schema 和设置正确；开关覆盖不影响其他 `.csv`；重新导入后设置保留。
- [ ] **10E-03** Data Inspector 的编辑支持 Undo，并可写回来源 `DataAsset` 的文件。
  验收：EditMode 测试，编辑 → 写回 → 重新导入后值一致；Undo 恢复原值。

### F. 校验与构建（K8、K9）

- [ ] **10F-01** `ContentValidator`（位置、预算、格式、连接器、密钥、敏感字段、schema 兼容）。
  验收：无头测试，每条规则各有一份正例和反例。
- [ ] **10F-02** Studio Platform 标签页与组件 Inspector 合并显示上下文问题和内容问题。验收：EditMode 测试。
- [ ] **10F-03** `DataContentBuild.Prepare/Cleanup`、构建钩子（没有内容时什么都不做）、`DataContentSettings`。
  验收：EditMode 测试直接调用 Prepare，检查放置的文件和清单；校验级别为 Error 时抛 `BuildFailedException`；空工程构建时间不变（钩子不做事）。
- [ ] **10F-04** `DataContentCli`（validate、pack、snapshot、prepare）。验收：`Tools~/unity-test.sh` 宿主中 batchmode 运行，返回码正确。

### G. 快照、离线回退与内容更新（K10、K14）

- [ ] **10G-01** `SourceSnapshot.CaptureAsync`。验收：无头测试，快照可以用 FileConnector 读回，结果与源相同。
- [ ] **10G-02** `SourceOptions.Fallback`、`PersistentCache`，状态 `ServingFallback`。
  验收：无头测试，用假传输模拟断开、恢复，检查数据时间和状态事件。
- [ ] **10G-03** `ContentUpdater.CheckAsync/ApplyAsync`。验收：无头测试，哈希不符时拒绝；应用后记录内容版本。

### H. 文档

- [ ] **10H-01** Wiki 新增《随包数据与运行时数据》，写入 §4.x 的两条工作流，并修正 `Usage-Guides.md:532`。
  验收：`WikiSnippetTests` 编译并运行其中的代码片段。

### 勾选可能过度的现有条目

| 条目 | 现在的说法 | 证据 | 建议 |
| --- | --- | --- | --- |
| **16-17** Editor 产出的 Query、Dataflow、Schema、连接配置可直接被 Runtime 加载 | 已勾 | 只有 definitions JSON 能通过 TextAsset 加载。Project Manager 保存的项目不含连接（`DataProject.cs:102-103`）；Android/WebGL 上没有受支持的项目读取路径（`ManagedFileSystem.cs:29`）；`Apply` 不认 `sql`/`messages`（`Definitions.cs:108-111`）。验收测试只用了桌面文件系统（`EditorApiTests.cs:65-92`），而且用的 `path` 选项实际上不起作用 | 改为 `[ ]`，注明依赖 10A-01、10A-04、10B |
| **11.1-03** DataProject 持有数据引用 | 已勾 | 连接没有保存或恢复（`DataProject.cs:102-103`、`:216-265`）；项目测试只检查 `sources` 目录存在（`DataProjectTests.cs:58`） | 改为 `[ ]`，依赖 10A-04 |
| **16-02** Connection Manager：配置连接器、测试连接、预览远程 Schema | 已勾 | 只有 3 种连接器（`DataTools.cs:68`）；HTTP 测试很可能卡住编辑器（E3）；`path` 选项不起作用 | 加注“部分”，依赖 10A-01 至 10A-03 |
| **16-15** Platform Validator：检测连接器、算子、后端的平台兼容性 | 已勾 | 不检查数据所在位置和内容；Android 上的随包文件源能通过校验，但运行时失败（`PlatformValidator.cs:34`） | 保留勾选，另加条目 10F-01/10F-02 |
| **17.2-02** Mobile / Native XR 具备 §17.2 表中所有能力 | 已勾 | 没有在 Android 真机上运行过（`unity-test.sh` 只跑编辑器测试平台）；APK 内的内容读不到 | 加注“未在真机验证”，用 10B-05 补实测 |
| **14.3-01** `DataContextBehaviour` | 已勾 | WebGL 上组件选不到可用的持久化存储（`DataContextBehaviour.cs:63-64`；`LiteDbStorageProvider.cs:52`） | 保留勾选，10D-02 补全 |
| **24-12** DataProject 跨平台保存、恢复、交换 | 已勾 | 数据和 workspace 的跨平台往返成立（`AcceptanceTests.cs:27-64`），但连接不往返 | 加注，依赖 10A-04 |

---

## 7. 需要负责人决定的事项

**已决定（2026-12-08）：负责人按下表的建议全部采纳。**

| # | 决策 | 建议 |
| --- | --- | --- |
| D1 | 随包内容的默认载体：StreamingAssets + 清单，TextAsset 字节，还是 Addressables？ | StreamingAssets + 清单作为默认（大文件、可随机访问、不占托管内存）；小于约 1 MB 的内容用 TextAsset；Addressables 只做可选适配（`IFileSystem` 实现），**不加包依赖**。 |
| D2 | 构建钩子默认是否开启、是否会让构建失败？ | 钩子始终注册，但只在声明了内容时才执行；默认级别为 Error（发现密钥、平台不可读时让构建失败），可在 Project Settings 调整。 |
| D3 | `.csv`/`.json` 默认由谁导入？ | 保持 Unity 默认（TextAsset）。DataCore 导入器按文件或文件夹显式开启，避免破坏已有用法。 |
| D4 | 种子的默认策略 | `IfMissing`。`UpgradeMerge` 必须显式选择，冲突默认以用户数据优先（`PreferTarget`）。 |
| D5 | Android 上大文件的落地方式默认值 | Auto：64 MB 以下放内存，超过则用 PersistentCache。阈值可以设置。 |
| D6 | 是否把 16-17、11.1-03 改回 `[ ]` | 建议改回，并注明依赖的 P10 条目。清单是进度的唯一记录，应如实反映状态。 |
| D7 | 内容更新是否要求签名（不只校验哈希） | 需要。清单用应用内置的公钥签名（Ed25519），未签名的远程内容默认拒绝。哈希只能防传输损坏，不能防篡改。属于 §19 的范围。 |
| D8 | 平台安全凭据存储（iOS Keychain / Android Keystore）是否放进包内 | 不放进主包：主包只提供接口、编辑器存储和环境变量存储；原生 Keychain/Keystore 实现作为 `Samples~` 或独立的可选包（需要原生插件，维护成本高）。 |
| D9 | DataProject 格式升到 v2（新增连接、确定性保存） | 升级，提供 v1→v2 迁移（已有 `DataProject.Migrations` 机制）；写 v2，读 v1 和 v2。 |
| D10 | 示例 CSV 移出 `Runtime/.../Resources` 会破坏 `CaliforniaHousingDataset` 的现有行为 | 移到 `Samples~`，示例改为从样例导入后加载；在 CHANGELOG 中说明。 |

## 8. 实现与本文的差异（P10 完成后，2026-12-09）

以代码为准；用户指南 `Documentation~/wiki/Shipped-And-Runtime-Data.md` 按实际 API 编写。

| 本文 | 实现 |
|---|---|
| K7 `storage` Auto 在 WebGL 上选 Browser | 只有设置了存储文件时才选 Browser；未设置时为内存，保持旧场景行为。枚举名 `DataStorageMode` |
| K7 `RunAsync(ctx, Func<string, ContentSource>)` 返回 `IReadOnlyList<SeedReport>` | `RunAsync(ctx, ContentPlanRunOptions \| Func<ContentStep, ContentSource>)` 返回 `ContentPlanReport` |
| K8 `ContentValidator.Validate(plan, resolve, target, budget)` | `Validate(ContentSet, IFileSystem, target, options)`，计划用 `plan.ToContentSet()` |
| K9 `DataContentBuild.Register(plan)`、`Plans`、`ConvertCsvToParquet` | `Register(ContentSet)`；没有 CSV→Parquet 转换 |
| K14 `ApplyAsync(SeedOptions)` 返回 `SeedReport` | `ApplyAsync(ContentUpdateOptions)` 返回 `ContentApplyResult`；种子经 `Install = DataSeed.Installer(...)` |
| K10/K14 WebGL 缓存用浏览器存储 | `PersistentCache` 在 WebGL 上跳过（校验器警告）；`ContentUpdater` 需显式 `FileSystem` |
| §3.2 Studio Pack/Snapshot/Apply as seed、Create 菜单、上下文栏打开 `.dcpack` | 未做；pack/snapshot 只在 CLI。缺失挂载抛 `CapabilityNotSupportedException`（不是 `ContentNotFoundException`） |
| K6 导入器包含 `.dcpack` | 不包含 |
| `ReloadContentAsync` | 默认 `ContentReload.KeepUserData`（用户数据优先）；`Replace` 需显式指定 |

未做的部分列在 CHECKLIST.md「P10 · 后续」。


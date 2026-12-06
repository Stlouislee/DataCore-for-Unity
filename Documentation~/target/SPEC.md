# DataCore for Unity — 完整产品与系统设计（目标规格）

> 本文件是 DataCore 目标态的**唯一需求来源**。逐条拆解与进度见 [CHECKLIST.md](CHECKLIST.md)。
> 修改本文件即修改需求，须通过 PR 并在 PR 中说明原因。
> 原文由项目负责人提供（2026-12）。录入时去除了粘贴带入的样式代码、交互组件残留和链接追踪参数，
> 架构图与流程图改写为文本，删去了关于调研过程与「尚未做平台验证」的说明性段落；需求内容未改动。

## 1. 产品定义与最终目标

我会将 DataCore 定义为一个 **Cross-platform, Multi-model, Reactive Data Application Runtime for Unity**。

即：面向 Unity 的跨平台、多数据模型、响应式数据应用运行时。

它需要解决的完整问题是：当开发者使用 Unity 构建一个 Data App 时，除了该应用特有的业务逻辑、视觉表达和交互设计之外，所有通用的数据获取、组织、查询、计算、状态管理、数据交互、持久化及外部系统集成都可以通过 DataCore 完成。

这里的 Data App 不等同于 Dashboard，也不等同于 Data Visualization App。

一个完整的 Data App 应当能够：

- 理解和访问数据；
- 将数据映射到交互式应用环境；
- 根据用户操作持续查询和计算；
- 修改数据、创建新的数据及分析场景；
- 响应外部数据变化；
- 保存、恢复、共享和交换分析成果；
- 将计算与数据操作能力提供给人类、应用组件和 AI Agent。

**DataCore 应当提供上述行为的通用实现，而不要求每个 Unity 应用重新设计一套数据系统。**

这也是 DataCore 与普通数据库 SDK、DataFrame 库、可视化插件之间最根本的区别。

## 2. 从现有 Data App 生态提取设计要求

我们不应该简单复制某一个现有框架，而应该提取其中已经被证明有价值的设计能力，并结合 Unity 的运行机制重新组织。

| 参考系统 | 值得吸收的能力 | DataCore 的对应设计 |
| --- | --- | --- |
| [Streamlit](https://docs.streamlit.io/develop/api-reference/caching-and-state) | 数据缓存、会话状态、交互式分析 | 数据与计算缓存、Session |
| [Shiny](https://shiny.posit.co/py/docs/overview.html) | 响应式依赖追踪、自动重新计算 | Reactive Dataflow |
| [Panel](https://panel.holoviz.org/en/docs/latest/index.html) | 参数驱动计算、组件之间的组合 | Parameter、DataView、Operator |
| [Plotly Dash](https://dash.plotly.com/) | 交互回调、异步任务、状态共享 | 数据事件、计算任务 |
| [Vega](https://vega.github.io/vega/docs/signals/) / [Vega-Lite](https://vega.github.io/vega-lite/docs/selection.html) | 数据驱动的选择、筛选和联动 | Selection、Cross-filter |
| [Perspective](https://perspective-dev.github.io/guide/explanation/join.html) | 流式数据更新、响应式 JOIN | Live Dataset、Reactive Query |
| [Apache Arrow](https://arrow.apache.org/docs/format/Columnar.html) | 标准化列式数据表示与交换 | Columnar Batch、数据互操作 |
| [DuckDB-Wasm](https://duckdb.org/2021/10/29/duckdb-wasm) | 浏览器中的分析计算与 Arrow 交换 | 可替换查询执行后端 |
| [Azure Digital Twins](https://learn.microsoft.com/en-us/azure/digital-twins/concepts-models) | 实体、属性、关系及状态建模 | Entity、Relationship、Temporal State |
| [IATK](https://github.com/MaximeCordeil/IATK) | Unity 中的沉浸式数据可视化 | 可视化数据消费接口 |
| [Unity UI Toolkit](https://docs.unity.com/en-us/engine/6000.6/manual/uitoolkits/uielements/uie-data-binding/uie-runtime-binding/define-data-source) | Runtime Binding、版本检测、属性变更 | Unity 原生数据绑定适配器 |

这里有一个重要的架构选择。

Streamlit 可以通过重新运行脚本来响应用户操作，但 Unity 是一个持续运行、具有独立渲染循环和对象生命周期的应用环境。因此 DataCore 更适合采用 **Shiny 的响应式计算思想、Vega 的交互数据语义、Perspective 的动态数据视图，以及 Arrow 的数据交换能力**，而不是 Streamlit 的整体执行模型。

最终应该形成一种 Unity-native 的 Data App 开发范式。

## 3. 完整系统架构

```
Unity Data Applications
  Analytics · Digital Twin · Scientific Computing · Simulation · AI
  UI / Charts        3D / XR Scene        AI Agents

DataCore Runtime
  APPLICATION DATA INTERFACE   C# API · Data Binding · Agent / MCP API
  APPLICATION DATA STATE       DataView · Parameters · Selections · Workspace · Versioning · Transactions
  COMPUTATION & REACTIVITY     Query Planner · Dataflow Graph · Scheduler · Operators · Algorithms · Result Cache
  UNIFIED DATA MODEL           Tabular · Graph · Time Series · Spatial · Document · Tensor / Array
  DATA INFRASTRUCTURE          Catalog · Connectors · Stream Manager · Persistence · Execution Providers · Import / Export
  Cross-cutting: Security · Resource Management · Provenance · Observability

Embedded Storage · Remote Databases · APIs / IoT · Local Compute · Remote Compute · Files / Cloud

Platform Abstraction Layer
  Windows · macOS · Linux · Android · iOS · WebGL · XR
```

架构中的所有模块都应当是可以通过 C# API 独立访问和组合的能力，不要求开发者采用特定的 Scene 结构，也不要求使用 DataCore 自己的 UI。

其中最重要的系统设计是：**逻辑数据模型、应用数据状态和物理执行后端必须分离。**

例如，一个 DataView 可以来自本地内存中的表格，也可以来自远程 PostgreSQL，或者来自实时传感器流。在应用层看来，它们都遵守相同的 DataView 生命周期与数据访问契约，但不必使用相同的查询引擎。

## 4. 核心对象模型（Domain Model）

DataCore 必须拥有一套完整且稳定的对象模型。否则不同模块只会成为一组互不协调的工具函数。

| 核心对象 | 定义 |
| --- | --- |
| `DataContext` | 一个 DataCore 运行环境，管理其所属资源和生命周期 |
| `DataCatalog` | 数据、视图、连接器、算法等资源的统一目录 |
| `DataSource` | 外部数据的访问入口 |
| `Dataset` | 具有独立身份、结构和生命周期的数据对象 |
| `Schema` | 数据结构、类型、约束与字段定义 |
| `DataProfile` | 数据分布、质量与统计轮廓 |
| `DataSnapshot` | Dataset 在特定版本下的只读状态 |
| `DataChangeSet` | 数据版本之间的结构化变更 |
| `DataQuery` | 可执行、可组合的数据读取及转换描述 |
| `DataView` | 具有稳定身份、可持续更新的查询结果 |
| `DataParameter` | 可以影响查询或计算的响应式参数 |
| `DataSelection` | 对数据对象的选取集合或选择条件 |
| `DataOperator` | 对数据执行转换、计算或分析的操作 |
| `Dataflow` | 数据与计算之间的依赖关系 |
| `DataJob` | 一次计算任务及其执行状态 |
| `Workspace` | 可持久化、可独立操作的数据分析空间 |
| `Session` | 某个用户、应用实例或 Agent 的运行时上下文 |
| `DataTransaction` | 一组具有明确提交边界的数据修改 |
| `DataArtifact` | 可被保存、引用或交换的数据成果 |
| `DataProject` | 数据资源、计算定义、工作区及持久化配置的可移植集合 |

这里我特别强调 `Dataset`、`DataQuery` 和 `DataView` 的区别。

```csharp
// Dataset：底层数据对象
var orders = context.Datasets.GetTable("orders");

// Query：计算定义，本身不执行
var query = orders.Query()
    .Where("region", Equal, "Auckland")
    .GroupBy("category")
    .Aggregate(Sum("revenue"));

// Snapshot：一次计算得到的固定结果
var snapshot = await query.ExecuteAsync();

// View：持续存在，可以随输入变化而更新
var view = context.Views.Create("regional-revenue", query);
```

以上是目标 API 的示意，不是目前已经存在的接口。

现有 DataCore 主要提供 Dataset 和 Query，但一个成熟的交互式 Data App 必须同时具备长期存在的 DataView。这使得数据计算结果本身能够成为应用运行状态的一部分。

## 5. Data Representation：完整的多模型数据体系

目前 DataCore 支持 Tabular 和 Graph。我认为目标不应该是将一切数据都转换成表格，也不应该为每种业务数据重新实现一个数据库，而是建立统一的数据资源协议，同时保留不同数据结构的原生操作语义。

### 5.1 支持的数据模型

| 数据模型 | 主要数据结构 | 原生操作能力 |
| --- | --- | --- |
| Tabular | Row、Column、Schema | 筛选、连接、聚合 |
| Graph | Node、Edge、Property | 遍历、子图、图模式匹配 |
| Time Series | Timestamp、Series、Value | 时间范围、窗口、重采样 |
| Spatial | Point、Geometry、Bounds、CRS | 空间筛选、空间连接、距离 |
| Document | JSON、Object、Nested Fields | 路径查询、展开、文本检索 |
| Tensor / Array | Shape、DType、Axes | 切片、索引、数值运算 |
| Binary / Asset | URI、Content Type、Metadata | 引用、读取、流式加载 |

二进制文件、图像、视频、3D Mesh 等资产可以作为数据资源管理，但 DataCore 不需要自行实现媒体解码、视频播放或 Mesh 渲染。

### 5.2 统一类型系统

| 类型类别 | 类型 |
| --- | --- |
| Boolean | Bool |
| Integer | Int32、Int64、Unsigned Integer |
| Floating point | Float32、Float64 |
| Exact numeric | Decimal |
| Text | String、Categorical |
| Temporal | Date、Time、Timestamp、Duration |
| Identifier | UUID、EntityId |
| Structured | List、Struct、Map |
| Spatial | Coordinate、Geometry |
| Binary | Binary、BlobRef |
| Extended | 自定义逻辑类型 |

同时需要有统一的 Null、类型转换、数值精度、时区和序列化语义。

例如，金融数据不能一律使用 `double`；时间序列不能把所有日期都当作普通字符串；Graph 中的节点 ID 也不能仅仅依赖某个内存对象的引用。

### 5.3 Schema 与语义元数据

Schema 不仅描述字段的物理类型，还应当能够描述字段的语义。

```yaml
dataset: machines

fields:
  - name: machine_id
    type: string
    role: primary_key

  - name: temperature
    type: float64
    semantic_type: temperature
    unit: celsius

  - name: observed_at
    type: timestamp
    timezone: UTC
    role: event_time

  - name: location
    type: geometry
    crs: EPSG:4326
```

需要支持主键、外键、唯一性、Nullability、默认值、字段描述、单位、数据来源、Schema 版本，以及兼容性检查与迁移。

这些元数据既可以帮助应用开发者，也可以帮助 AI Agent 正确理解数据。

### 5.4 统一实体身份（Data Identity）

这是现有 DataCore 需要补强的一个基础能力。

同一个现实对象可能同时出现在表格、图结构、时间序列和空间数据中。

DataCore 应支持不同 Dataset 之间显式定义实体身份映射。

这样，当用户选中 `Machine-001` 时，系统可以访问其属性、关联设备、传感器历史和地理位置。

这里不需要强制所有数据进入一个全局知识图谱，也不应该自动认定不同表格中相同的字符串就是同一个实体。身份映射由 Schema、应用或已注册的解析规则明确提供。

## 6. Data Connectivity：数据连接与接入系统

连接器体系应覆盖 Data App 的主要数据输入方式，并允许第三方独立扩展。

| 数据来源 | 完整功能要求 |
| --- | --- |
| 本地文件 | CSV、TSV、JSON、JSONL、Excel、Arrow IPC、Parquet、GraphML、GeoJSON |
| HTTP API | REST、分页、认证、重试、增量读取 |
| Streaming API | WebSocket、SSE、消息订阅 |
| 数据库 | SQLite、PostgreSQL、MySQL、SQL Server、图数据库 |
| IoT | MQTT、OPC UA 等协议适配 |
| 云存储 | 对象存储及远程文件读取 |
| 应用数据 | Unity 应用生成的数据、游戏或模拟事件 |
| Remote Compute | 外部计算系统生成的数据结果 |
| In-memory | C# Collection、DataFrame、Array、NativeArray 等 |

这里的支持不意味着每种连接器都必须直接在所有客户端设备上运行。不能直接连接的后端，可以通过 HTTP Gateway 提供同样的逻辑数据访问能力。

每个连接器应当声明自己的 capabilities。

```csharp
public interface IDataConnector
{
    ConnectorDescriptor Describe();
    Task<ConnectionStatus> ConnectAsync(ConnectionOptions options, CancellationToken ct);
    Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct);
    Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct);
    Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct);
    IDataSubscription Subscribe(SubscriptionRequest request);
    Task<WriteResult> WriteAsync(WriteRequest request, CancellationToken ct);
}
```

连接器可以声明支持读取但不支持写入，支持分页但不支持流式数据，或者支持将查询条件下推到远程数据库。

DataCore 负责统一调用契约，而不是要求所有连接器具有完全相同的物理能力。

### 数据接入模式

| 模式 | 运行语义 |
| --- | --- |
| Import | 导入本地 Dataset，之后独立管理 |
| Reference | 保持对远程数据的逻辑引用，按需读取 |
| Cached Reference | 访问远程数据，同时维持本地缓存 |
| Scheduled Refresh | 按应用定义的频率刷新数据 |
| Live Subscription | 持续接收远程增量变化 |
| Synchronization | 对支持写入的数据源执行受控同步 |

这个区分非常重要。例如一个包含数亿条记录的远程数据库，不应该因为使用 DataCore 就被整体复制进 Unity 的内存。

## 7. Query & Computation：完整查询与计算模型

### 7.1 查询能力

DataCore 应提供可组合的查询表达，而不只是当前的 Fluent CRUD Query。

| 类别 | 功能要求 |
| --- | --- |
| 基础查询 | Filter、Projection、Sort、Distinct、Limit、Pagination |
| 集合运算 | Union、Intersect、Difference |
| 连接 | Inner、Left、Right、Full、Semi、Anti Join |
| 聚合 | GroupBy、Sum、Count、Mean、Min、Max、Variance、自定义聚合 |
| 表格变换 | Pivot、Unpivot、Explode、Computed Column、Cast |
| 窗口计算 | Rank、Lag、Lead、Rolling、Cumulative |
| 图查询 | 邻居、遍历、路径、子图、关系模式匹配 |
| 时间查询 | As-of Join、Time Range、Resample、Time Window |
| 空间查询 | Bounds、Distance、Within、Intersects、Spatial Join |
| 文档查询 | Nested Path、Flatten、Text Search |
| 向量查询 | Similarity、Top-K、Distance Function |
| 跨模型查询 | Graph-to-Table、Table-to-Graph、Entity Join |
| 查询组合 | Subquery、参数化查询、Named Query、Reusable View |

不同数据模型应该拥有适合自身的查询接口，但是底层需要共享统一的执行契约。

### 7.2 查询中间表示（Query IR）

目前的 `ITabularQuery` 和 `IGraphQuery` 将查询表达与特定 Dataset 接口紧密关联。

目标设计应支持一种可序列化、可分析、与物理后端分离的查询表示。

```
Fluent C# · SQL / DSL · Editor / Agent
        ↓
Typed Logical Query Plan   (Scan → Filter → Join → Aggregate → Project)
        ↓
Validation & Planning      (Type checking · Capability matching · Optimization)
        ↓
Managed Engine · Database Engine · Remote Engine
```

例如：

```json
{
  "operator": "aggregate",
  "input": {
    "operator": "filter",
    "input": { "operator": "scan", "dataset": "orders" },
    "predicate": { "field": "region", "op": "eq", "parameter": "selected-region" }
  },
  "groupBy": ["category"],
  "aggregations": [
    { "function": "sum", "field": "revenue", "as": "total_revenue" }
  ]
}
```

同一查询定义可以被保存、复制、编辑、检查、传递给其他设备或由 Agent 生成。

对于关系型查询部分，可以考虑兼容 [Substrait](https://arrow.apache.org/docs/python/integration/substrait.html) 等已有的查询计划表示；图、空间、时间序列等扩展则不必强行塞入关系代数。

查询执行还必须支持 Schema 验证、权限检查、参数验证、查询优化、算子下推、结果大小限制、取消、错误分类及执行计划解释。

原始数据库 SQL 或任意 C# Delegate 可以作为扩展接口，但不能作为可移植查询的唯一表达方式。

### 7.3 算法与计算系统

现有的 `IAlgorithm` 以单个输入 Dataset 为中心，`AlgorithmPipeline` 主要提供顺序组合。

目标设计应该允许多输入、多输出、异构数据模型和异步计算。

```csharp
public interface IDataOperator
{
    OperatorDescriptor Descriptor { get; }
    ValidationResult Validate(OperatorInputs inputs, ParameterValues parameters);
    Task<OperatorResult> ExecuteAsync(OperatorContext context, CancellationToken ct);
}
```

一个 Operator 的描述应该包括输入和输出类型、参数、执行成本提示、支持的设备与后端、是否确定性、是否有副作用，以及是否支持增量计算。

完整算法能力应覆盖：

| 算法领域 | 代表能力 |
| --- | --- |
| Data Processing | 清洗、去重、缺失值处理、编码、标准化 |
| Statistics | 分布、相关性、回归、假设检验 |
| Graph Analytics | PageRank、中心性、社区、路径、连通分量 |
| Time Series | 平滑、趋势、异常检测、预测 |
| Spatial Analytics | 距离、聚类、空间聚合 |
| Machine Learning | 分类、聚类、模型推理、Embedding |
| Optimization | 目标函数、约束、求解器调用 |
| Simulation | 场景输入、模拟执行、状态轨迹 |
| Domain Algorithms | 第三方注册的领域算法 |

DataCore 不必自行开发每一个 ML 模型、优化求解器和仿真算法，但必须为它们提供统一的调用、输入输出、资源控制、结果保存和组合机制。

## 8. Reactive Data Runtime：响应式数据计算

这是 DataCore 从数据管理库成为 Data App Runtime 的关键。

DataCore 应当管理三种能够触发计算的变化：

- **Data Change**：原始 Dataset 或数据源发生变化。
- **Parameter Change**：用户、应用或 Agent 修改查询参数。
- **Selection Change**：用户选择、取消选择或筛选某些数据对象。

这些变化通过数据依赖关系传播，而不是由各个 Unity Component 分别编写监听及重新查询逻辑。

### 8.1 Dataflow

例如一个销售分析应用：Region、Time、Minimum Revenue 三个参数驱动同一个汇总计算（Total Revenue、Matching Records、按类别的收入），修改任一参数，下游计算与多个数据消费者使用同一份更新结果。

在 DataCore 中，开发者应该能够这样定义：

```csharp
var region = context.Parameters.Create("region", "Auckland");
var minimum = context.Parameters.Create("minimum", 100m);

var salesView = context.Views.Define(
    "sales-summary",
    Query.From("orders")
        .Where("region", Equal, region)
        .Where("revenue", GreaterOrEqual, minimum)
        .GroupBy("category")
        .Aggregate(Sum("revenue"))
);

salesView.Subscribe(result =>
{
    UpdateChart(result);
});
```

用户修改 `region` 或 `minimum` 后，DataCore 自动处理依赖失效、计算及结果更新。

### 8.2 依赖管理与调度

Dataflow 不应仅限于顺序 Pipeline，而应支持：

| 功能 | 具体要求 |
| --- | --- |
| Dependency Tracking | 自动管理已声明的数据、参数、视图和算子之间的依赖 |
| Shared Computation | 多个消费者共享同一计算结果 |
| Invalidation | 输入变化时标记相关下游结果失效 |
| Lazy Evaluation | 没有活动消费者的视图可延迟计算 |
| Incremental Evaluation | 算子支持时仅计算数据变化部分 |
| Fallback Evaluation | 不支持增量计算时重新执行受影响的计算 |
| Scheduling | 根据计算资源、触发频率及应用生命周期调度 |
| Debounce / Throttle | 避免频繁交互导致大量冗余计算 |
| Cancellation | 用户操作变化后取消过时的计算 |
| Version Consistency | 防止旧计算结果覆盖新计算结果 |

普通响应式依赖图应是无环的；反馈计算、迭代优化及仿真循环必须通过显式的迭代算子或时间步表达，而不是允许任意隐式循环。

### 8.3 DataView 的运行语义

每个 View 应具有：

```
DataView
├── Stable ID
├── Query / Dataflow Definition
├── Input Dependencies
├── Current Result
├── Input Version Vector
├── Output Version
├── Refresh Policy
├── Execution Status
├── Subscribers
└── Error / Freshness Information
```

View 应支持以下状态：未加载、计算中、已就绪、过期、失败、已取消。

更新策略可以是自动更新、手动刷新、定时刷新、按需计算，或者在一组数据变化提交后统一更新。

应用可以继续显示上一次有效的结果，同时明确标记当前数据已经过期，而不必在每次重新计算期间清空界面。

## 9. Data Interaction：数据交互与跨视图联动

我认为这应当是独立的核心模块，而不是由可视化组件自行实现。

在一个 Unity Data App 中，用户可能通过鼠标、触摸屏、VR Controller、手势、空间位置甚至自然语言与数据进行交互。

DataCore 不需要识别这些具体的输入事件，但必须能够表达这些输入对应的**数据操作语义**。

### 9.1 Selection System

| Selection 类型 | 语义 |
| --- | --- |
| Point Selection | 选择一个或多个数据实体 |
| Predicate Selection | 选择满足条件的数据 |
| Range Selection | 数值或时间区间 |
| Spatial Selection | 位于某个空间范围中的数据 |
| Graph Selection | 节点、边、路径或子图 |
| Composite Selection | 多种条件的交集、并集、差集 |
| Named Selection | 可保存及复用的选择集合 |

`Selection` 应该使用稳定的数据 ID 或可执行谓词，而不是使用表格的 Row Index 或 Unity GameObject 的 Instance ID。

### 9.2 Cross-filtering 与 Linking

在散点图中框选数据，其他数据视图根据显式身份映射或筛选条件同步响应。

同一 Selection 可以被多个 DataView 使用，但应支持不同的联动语义：筛选、突出显示、排除、下钻、关系扩展或统计。

```csharp
var selection = context.Selections.Create("selected-machines");

selection.SetIds("M001", "M003");

var telemetry = context.Views.Define(
    "selected-telemetry",
    Query.From("sensor-readings")
        .WhereIn("machine_id", selection)
);
```

对于聚合结果，DataCore 还应支持通过分组条件或显式结果溯源找到相关原始数据，以实现 Drill-down 和 Drill-through。

这个设计类似 Vega-Lite 的 Selection Parameters，但其作用范围不局限于某个图表，而是整个 DataCore Context。

## 10. Live Data & Streaming：实时数据管理

一个成熟的 Unity Data App 必须能够支持静态数据、定期刷新数据和实时变化数据，而不需要开发者编写三套应用。

| 更新类型 | 描述 |
| --- | --- |
| Append | 新增数据 |
| Upsert | 根据主键新增或更新 |
| Delete | 删除指定数据 |
| Patch | 局部字段更新 |
| Replace | 替换整个 Dataset 的快照 |
| Schema Change | 数据结构发生变化 |

每个变更事件应具有明确的数据身份、版本、事件时间、接收时间、变更内容与来源。

```csharp
public record DataChangeSet(
    DatasetId Dataset,
    long BaseVersion,
    long NewVersion,
    ChangeOperation Operation,
    DataBatch Payload,
    DateTimeOffset EventTime,
    DateTimeOffset ReceivedAt
);
```

### 流式处理功能

DataCore 需要支持时间窗口、滚动计算、流与静态表连接、流与流连接、乱序事件处理、去重、数据保留期限、重采样、回放、断线重连以及背压控制。

还需要明确区分三种时间：

- Event Time：现实中的事件发生时间。
- Processing Time：DataCore 处理事件的时间。
- Presentation Time：应用向用户呈现的时间。

这对于传感器、交易数据、工业数字孪生以及仿真回放都很重要。

例如，数据源每秒产生 10,000 条测量记录，并不意味着 Unity 必须每秒重新渲染 10,000 次。DataCore 可以持续接收数据并更新计算状态，再以应用配置的频率发布一致的数据结果。

数据接收、增量计算和应用呈现采用独立的更新节奏。

DataCore 应根据资源和配置选择保留所有事件、合并状态更新、丢弃过期的中间显示结果或向上游施加背压。不得在没有声明的情况下静默丢弃需要完整保留的业务事件。

## 11. Workspace、Session 与 Data Project

当前 DataCore 中的 Session 提供临时数据集及 DataFrame 操作，但我认为它需要被放入一个更加完整的数据应用生命周期中。

### 11.1 明确区分三个概念

| 概念 | 生命周期 | 职责 |
| --- | --- | --- |
| Session | 应用运行期间 | 用户状态、活动任务、临时变量、运行资源 |
| Workspace | 独立且可持久化 | 数据副本、派生数据、分析场景、历史记录 |
| DataProject | 长期保存与交换 | 数据引用、计算定义、Workspace、应用数据配置 |

一个 Session 可以打开多个 Workspace，一个 Workspace 可以在不同 Session 中重新打开。DataProject 则可以保存完整的数据应用分析环境。

### 11.2 Workspace 功能

Workspace 应支持 Dataset 的创建、修改、复制、导入、删除、快照、Checkpoint、分支、版本对比、回滚、合并、持久化及受控发布。

Workspace 不应该强制复制所有底层数据。应允许不可变快照引用、Copy-on-Write 或其他增量存储方式。

同时，版本合并必须区分可自动合并的变化与发生冲突的变化。例如不同字段的独立修改可能可以合并，但两个 Workspace 对同一字段提出不同修改时，必须有明确的 Conflict Resolution Policy。

### 11.3 Data Project

DataCore 应定义一种可以保存和重新打开的数据项目格式，例如 `.dcproject`。

```
SupplyChainAnalysis.dcproject
├── manifest.json
├── schemas/
├── sources/
├── datasets/
├── queries/
├── dataflows/
├── workspaces/
├── parameters/
├── selections/
└── artifacts/
```

该格式应该是开放、带版本、可迁移的。

它不仅仅保存原始数据，还能保存分析方法、计算定义和必要的交互数据状态。例如一个用户可以在 Desktop 上完成分析，之后在平板或 VR 环境中打开同一数据项目继续操作。

需要注意：DataProject 并不等同于 Unity Project，也不要求保存 Unity Scene 或应用的可视化布局。应用可以通过自己的项目文件引用 DataProject，并独立管理其他 UI 状态。

## 12. Persistence、Versioning 与 Data Synchronization

| 存储类型 | 存储内容 |
| --- | --- |
| Metadata Store | Catalog、Schema、配置、版本及依赖关系 |
| Dataset Store | 数据本身、索引、快照及增量 |
| Artifact Store | 文件、计算成果、模型及导出结果 |

这三种存储可以共享同一个物理后端，但逻辑上应该分离。

当前 `IDataStore` 的 `StorageBackend` 仅支持 LiteDB。目标设计需要提供真正的存储后端抽象，而不是以 LiteDB 的内部数据模型作为整个 DataCore 的设计基础。

### 12.1 Storage Providers

| Provider | 适用环境 |
| --- | --- |
| InMemory | 临时计算、测试、短生命周期数据 |
| File-based | 本地文件及可移植数据项目 |
| Embedded Database | 支持对应数据库引擎的客户端 |
| Browser Storage | WebGL 浏览器环境 |
| Remote Storage | 服务端、共享数据及跨设备访问 |
| Custom Storage | 第三方存储实现 |

### 12.2 事务与一致性

DataCore 需要支持单 Dataset 事务、多 Dataset 事务、批量写入、原子提交、版本冲突检测及异常恢复。

对支持事务的本地后端，应确保未提交的数据变化不会被外部消费者读取。对于不具备跨数据源原子事务能力的远程操作，则必须明确其一致性边界，而不是模拟一个无法保证的全局 ACID 事务。

### 12.3 跨设备同步

跨设备不只是让同一份代码能够 Build 到不同设备，也应该允许同一个 Data Project 在不同设备之间流转。

| 能力 | 要求 |
| --- | --- |
| Offline Access | 已缓存或已保存的数据离线可用 |
| Delta Sync | 仅同步发生变化的数据 |
| Resumable Sync | 网络中断后能够继续同步 |
| Conflict Detection | 检测多个设备对同一版本的并发修改 |
| Conflict Resolution | 支持拒绝、合并或应用自定义解决规则 |
| Partial Sync | 选择性同步 Dataset、Workspace 或 Artifact |
| Version Pinning | 锁定分析所依赖的数据版本 |

对于共享数据，DataCore 应通过同步服务接口连接远端，并不需要自行建设一个强制使用的 DataCore Cloud。

## 13. Data Quality、Semantics & Provenance

### 13.1 Data Profiling

| 数据类型 | 轮廓信息 |
| --- | --- |
| 数值 | 分布、均值、分位数、范围、异常值 |
| 分类 | Cardinality、频率、类别分布 |
| 文本 | 长度、空值率、模式 |
| 时间 | 时间范围、采样频率、缺失区间 |
| 图 | 节点数、边数、度分布、连通性 |
| 空间 | Bounding Box、坐标系、空间覆盖 |
| 通用 | 数据大小、唯一性、缺失率、版本、更新时间 |

支持精确统计和采样估算，明确区分两者，并允许按需或增量更新数据轮廓。

### 13.2 Data Validation

- Schema 与类型验证；
- Null、Unique、Range 和格式约束；
- 外键及引用完整性；
- 跨字段约束；
- 单位及坐标系一致性；
- 自定义领域验证函数。

验证结果本身应该是可查询的数据对象，例如一张记录所有数据质量问题的表格，而不仅是一条 Console Warning。

### 13.3 Data Lineage

每个计算成果应能够记录其来源 Dataset、输入版本、执行的查询、算子版本、参数、执行时间，以及必要时的随机种子和执行环境。

Lineage 应支持 Dataset 级与计算级追踪；对于需要逐行溯源的应用，可以由支持该能力的算子额外提供记录级映射。

如果原始数据版本已经不可恢复，或者计算依赖外部非确定性服务，DataCore 应标记相应结果不能保证精确重现。

## 14. Unity Native Integration

DataCore 虽然应该保持 Core 层的平台独立性，但如果它只提供通用 C# API，也不能称为完整的 Unity Data App Runtime。

### 14.1 Runtime 生命周期

应该支持 Application-scoped、Scene-scoped、Component-scoped 和 explicitly managed 的 DataContext。

这意味着开发者既可以让整个应用共享一个 DataContext，也可以在同一应用中运行多个独立的数据环境。

现有 `DataCoreEditorComponent.Instance` 可以保留为便利入口，但 Singleton 不应成为强制的生命周期架构。

### 14.2 数据与 GameObject 的映射

| 数据字段 | Unity 对象属性 |
| --- | --- |
| `position` | Transform.position |
| `temperature` | Material Property |
| `risk_score` | Color / Visual State |
| `capacity` | Scale |
| `machine_id` | Data Entity Reference |
| `active` | Visibility |

还应支持反向映射。当用户在场景中选中某个 GameObject 时，能够获取对应的 Data Entity 并触发 Selection Change。

这里的职责是提供数据身份及数据绑定，不是接管场景渲染。

### 14.3 Unity Component 体系

| Component | 职责 |
| --- | --- |
| `DataContextBehaviour` | 管理 DataContext 与 Unity 生命周期 |
| `DataSourceComponent` | 配置和连接数据源 |
| `DataViewComponent` | 引用一个动态查询结果 |
| `DataEntityBinding` | 将 GameObject 与数据实体关联 |
| `DataPropertyBinding` | 将数据字段绑定到组件属性 |
| `DataParameterBinding` | 将交互控件绑定到响应式参数 |
| `DataSelectionBinding` | 将场景选择映射为 DataSelection |
| `DataStreamComponent` | 管理实时数据订阅 |
| `DataWorkspaceComponent` | 打开和管理工作区 |
| `DataOperatorComponent` | 声明及执行可复用的数据计算 |

此外，应提供 UI Toolkit、uGUI、UnityEvent、NativeArray 等适配接口。

Unity 6 的 UI Toolkit 已经提供原生数据绑定、属性变化通知以及数据源版本机制，因此应当与其集成，而非重复开发整个 Binding Engine。

对于大量数据对象，不应要求每一行数据都对应一个 GameObject。DataCore 应支持批量数据输出，以供 GPU Instancing、Compute Buffer、ECS 或第三方可视化引擎消费。

## 15. AI-Native Data Environment

AI 应该成为 DataCore 的一种原生使用方式，而不是 DataCore 的强制依赖。

这里最重要的不是添加一个 Chatbot，而是确保 AI Agent 能够像普通应用组件一样，发现、理解、查询、计算和修改数据。

### 15.1 Agent Data Interface

| 能力类别 | 具体操作 |
| --- | --- |
| Discovery | List datasets、Search datasets、List views |
| Understanding | Get schema、Get profile、Get relationships |
| Query | Validate query、Explain query、Execute query |
| Computation | List operators、Describe operator、Run operator |
| Workspace | Create、Open、Fork、Compare、Merge |
| Mutation | Insert、Update、Delete、Create dataset |
| Interaction | Get / Set parameters、Get / Set selection |
| Artifacts | Materialize、Save、Export result |
| Monitoring | Job status、Progress、Cancel |
| Provenance | Get lineage、Get version、Get execution history |

所有这些接口应共享底层的 DataCore Contract，而不是为 AI 另外搭建一套不一致的数据管理系统。

### 15.2 Human–Agent Interaction

例如用户对应用说：

> 帮我找到最近一周温度异常、并且与其他高风险设备相连的机器，然后在场景中标记出来。

Agent 可以执行以下数据操作：Discover datasets & schemas → Run time-series anomaly detection → Query graph relationships → Materialize result dataset → Update shared selection → Unity components react to changes。

Agent 不需要直接控制任意 Unity GameObject，也不需要自己编写渲染逻辑。它只需修改 DataCore 中对应的数据状态，应用通过现有的 Binding 自动响应。

### 15.3 AI 接入形式

DataCore 应支持直接 C# 调用、结构化 Tool Schema、可序列化 Query、HTTP API Adapter 以及 MCP Adapter。

其中 MCP 是外部访问协议，不应该成为 DataCore 内部运行机制。对于不包含 AI 功能的应用，DataCore 不应要求 LLM SDK、API Key 或 Agent Runtime。

## 16. Editor & Developer Experience

| Editor 工具 | 具体功能 |
| --- | --- |
| Data Explorer | 浏览、搜索、创建、编辑 Dataset |
| Connection Manager | 配置连接器、测试连接、预览远程 Schema |
| Schema Designer | 定义类型、主键、关系、约束 |
| Data Inspector | 查看数据内容、分页、排序、搜索 |
| Graph Inspector | 查看节点、边、属性及邻接关系 |
| Data Profiler | 数据统计、质量分析、分布检查 |
| Query Builder | 构建、执行及保存查询 |
| Query Debugger | 查询计划、算子耗时、错误诊断 |
| Dataflow Designer | 创建计算依赖及连接 Operator |
| Parameter Inspector | 查看及修改参数 |
| Selection Inspector | 检查当前数据选择及其来源 |
| Workspace Manager | 创建分支、快照、比较与回滚 |
| Binding Inspector | 配置 Unity Component 与数据的映射 |
| Runtime Monitor | 查看活动订阅、任务、数据更新和资源消耗 |
| Platform Validator | 检测连接器、算子、后端的平台兼容性 |
| Project Manager | 保存、导入、导出 DataProject |

这些 Editor 工具必须使用与运行时一致的数据契约。开发者在 Editor 中创建的 Query、Dataflow、Schema 或 Connector Configuration，应当能够直接被 Runtime 加载。

同时，所有功能必须存在程序化 API，不能只通过 Editor Window 使用。

## 17. Cross-platform Runtime：跨平台与跨设备

跨平台是 DataCore 的架构约束，而不是一个独立的附加功能。

根据 Unity Web 平台的 .NET API 限制和 IL2CPP 限制，不能假设所有平台都具备桌面 .NET 环境的线程、网络、反射及文件系统能力。

因此，DataCore 应该做到 **API 一致、数据语义一致、执行实现可替换**。

### 17.1 Platform Abstraction

```csharp
public interface IDataPlatform
{
    PlatformCapabilities Capabilities { get; }
    IDataScheduler Scheduler { get; }
    IStorageProvider Storage { get; }
    INetworkTransport Network { get; }
    IComputeProvider Compute { get; }
    ICredentialStore Credentials { get; }
}
```

需要将文件系统、网络传输、计算调度、存储、密钥管理和平台检测封装起来。

### 17.2 平台能力适配

下表是目标设计要求，而不是当前已通过测试的平台支持声明。

| 能力 | Desktop | Mobile / Native XR | WebGL |
| --- | --- | --- | --- |
| 基础数据模型 | 本地 | 本地 | 本地 |
| 基础查询 | 本地 | 本地 | 本地 |
| Reactive DataView | 本地 | 本地 | 本地 |
| 异步任务 | 线程或异步 I/O | 按平台能力调度 | 协作式调度或远程执行 |
| 持久化 | 文件或数据库 | 应用沙盒存储 | 浏览器持久化适配 |
| HTTP API | 支持 | 支持 | 受浏览器策略约束 |
| 原始网络协议 | 按平台支持 | 按平台支持 | 通常经 Gateway |
| 重型分析算法 | 本地或远程 | 本地或远程 | WASM、分帧或远程 |
| GPU Compute | 取决于设备 | 取决于设备 | 取决于 Web 图形能力 |

```csharp
var result = await context.Compute.ExecuteAsync(
    operatorId: "community-detection",
    input: graph,
    options: new ExecutionOptions
    {
        PreferredBackend = BackendPreference.Auto,
        MemoryBudgetMB = 256,
        AllowRemoteExecution = false
    }
);
```

DataCore 根据当前平台、算法能力、资源预算和数据访问政策选择适当的执行方式。

如果没有符合要求的执行后端，必须返回明确的 `CapabilityNotSupported`，而不是静默改变算法、自动发送本地数据到云端或导致整个应用崩溃。

### 17.3 Headless Runtime

DataCore 应能够在非 Unity 环境中运行 Core 层。同一套数据契约可以用于：

- Unity 应用客户端；
- .NET Server；
- 自动化测试；
- 命令行数据处理工具；
- 独立数据计算服务。

UnityEngine 依赖应当集中在 Integration Layer，避免渗透到核心的数据模型与查询计算接口中。

## 18. Resource Management & Performance

DataCore 运行在游戏引擎中，不能采用典型服务器端分析库那种默认可以持续占用 CPU 和内存的设计。它需要把应用的交互流畅性视为独立的运行要求。

| 功能 | 完整要求 |
| --- | --- |
| Lazy Loading | 仅加载真正需要的数据 |
| Columnar Access | 支持批量列访问，避免逐行装箱 |
| Chunked Processing | 分批读取及计算大型数据 |
| Streaming Results | 计算结果可以逐批交付 |
| Memory Budget | 管理 Dataset、缓存与任务内存 |
| Cache Management | TTL、LRU、版本失效、显式释放 |
| Query Pushdown | 尽可能在数据所在后端完成筛选与计算 |
| Async Execution | 避免长时间阻塞 Unity Main Thread |
| Cooperative Scheduling | 在不支持线程的平台分段执行 |
| Cancellation | 取消过时或不再需要的计算 |
| Shared Computation | 避免重复执行等价查询 |
| Out-of-core Processing | 在后端支持时处理超过内存的数据 |
| Approximation | 支持显式采样及近似计算 |
| Resource Disposal | Scene、Session、Context 结束时释放资源 |

Apache Arrow 已经提供语言无关、适合扫描和批量计算的列式内存表示，因此可以作为 DataCore 的一种标准交换与计算表示，但不应要求所有可变数据都直接存储为 Arrow。

### 渲染线程与数据线程分离

支持后台执行的平台将计算与渲染分离；受限平台采用协作式调度或外部执行。

建议 Runtime 允许开发者配置每帧可用于数据结果应用的时间预算。例如在 60 FPS 的应用中，将 DataCore 的主线程更新预算配置为 2 ms。

这个数字是应用级可配置目标，而不是承诺 DataCore 在所有硬件、所有数据规模下均能达到 2 ms。

## 19. Security、Permission 与 Governance

| 安全能力 | 功能要求 |
| --- | --- |
| Authentication | 对接应用或外部服务提供的身份 |
| Authorization | 数据集、操作、字段及工作区访问控制 |
| Read-only Sources | 默认不修改外部原始数据源 |
| Controlled Write-back | 通过显式命令及权限验证写回 |
| Credential Management | 安全保存连接凭据 |
| Sensitive Data | 字段标记、遮蔽、受控导出 |
| Remote Execution Policy | 明确数据是否允许发送给远程计算后端 |
| Audit Log | 记录重要数据访问和修改 |
| Operator Permission | 限制具有副作用或外部访问能力的算法 |
| Query Safety | 参数化查询、结果限制、超时及扫描限制 |

需要特别注意：运行于终端设备的 Unity 客户端不能作为远程数据库访问控制的最终信任边界。服务端必须独立验证权限，不能依赖客户端 DataCore 自己的权限检查来保护共享数据。

同样，第三方 C# Operator 与应用处于同一进程时，不能仅通过接口约定就获得真正的安全沙箱。对于不受信任的计算，需要隔离执行环境。

## 20. 完整的扩展生态（Extensibility Model）

| Extension Point | 第三方可以开发的能力 |
| --- | --- |
| `IDataConnector` | 新数据源 |
| `IDataModelProvider` | 新的数据模型 |
| `IDataTypeProvider` | 自定义数据类型 |
| `IDataOperator` | 数据计算及变换 |
| `IQueryOperator` | 查询语言及算子扩展 |
| `IExecutionProvider` | 新查询或计算引擎 |
| `IStorageProvider` | 新持久化后端 |
| `IDataFormatProvider` | 新导入及导出格式 |
| `IDataProfiler` | 特定数据类型的轮廓统计 |
| `IDataValidator` | 领域数据验证 |
| `IDataBindingAdapter` | UI、场景及第三方组件集成 |
| `ISyncProvider` | 同步及共享机制 |
| `IPolicyProvider` | 权限与数据使用政策 |
| `IDataTransport` | 远程数据交换 |

每项扩展应能够提供名称、版本、输入输出 Schema、依赖、能力声明及平台支持信息，并可以被 Registry 发现。

开发者可以注册新的空间数据算子、外部 Python 分析服务、图布局算法或者某种工业数据连接器，而不必修改 DataCore 本身。

## 21. Package Architecture

逻辑模块如下。它们可以存在于一个仓库或多个 Unity Package 中，不需要为了形式上的模块化而强制拆包。

```
DataCore
├── Core          Types · Schema · Identity · Dataset · Snapshot · ChangeSet
├── Models        Tabular · Graph · Temporal · Spatial · Document · Tensor
├── Catalog · Metadata · Profiling · Validation · Provenance
├── Query         Expressions · LogicalPlan · Planner · Optimizer · Execution
├── Computation   Operators · Algorithms · Registry · Jobs
├── Reactive      DataView · Parameter · DependencyGraph · Scheduler
├── Interaction   Selection · EntityMapping · CrossFilter
├── Streaming · Workspace · Session · Project · Versioning · Synchronization · Security
├── Providers     Connectors · Storage · Compute · Transport · Serialization
├── Platform      Managed · Desktop · Mobile · Web
├── Unity         Components · Binding · Lifecycle · NativeCollections
├── Integration   Agent · MCP · HTTP
├── Editor
└── Tests
```

依赖方向：Editor / Unity Integration / Agent·MCP·HTTP → DataCore Runtime → Core Contracts ← Storage / Compute / Connector Providers ← Platform Implementations。

三个必须满足的依赖约束：

1. Core 不依赖 UnityEngine、LiteDB 或某一个 AI SDK；
2. 具体的物理执行 Provider 实现 Core 的契约；
3. 所有上层功能统一通过 DataCore Runtime 访问。

## 22. 完整 Data App 的实际开发体验

假设我们使用 Unity 开发一个城市交通分析应用。

```csharp
var dc = DataCoreContext.Create();

// Register external sources
dc.Sources.Register("roads", roadConnector);
dc.Sources.Register("traffic", trafficConnector);
dc.Sources.Register("incidents", incidentConnector);

// Create reactive parameters
var timeRange = dc.Parameters.Create("time-range", TimeRange.LastHour);
var selectedRoads = dc.Selections.Create("selected-roads");

// Define reusable views
var trafficView = dc.Views.Define(
    "current-traffic",
    Query.From("traffic")
        .WithinTimeRange(timeRange)
        .Join("roads", "road_id")
);

// Define computational results
var congestion = dc.Views.Define("congestion", trafficView.Compute("CongestionIndex"));

// Define linked view
var incidentView = dc.Views.Define(
    "selected-incidents",
    Query.From("incidents").WhereIn("road_id", selectedRoads)
);

// Consume results
trafficView.Subscribe(UpdateRoadVisuals);
congestion.Subscribe(UpdateCongestionChart);
incidentView.Subscribe(UpdateIncidentPanel);

// Modify application data state
selectedRoads.SetIds("road-001", "road-008");

// Open independent simulation workspace
var scenario = dc.Workspaces.Fork("current-city");

// Run what-if computation
var result = await scenario.ComputeAsync("TrafficSimulation", new { ClosedRoad = "road-001" });

// Persist analysis results
await scenario.SaveAsync();
```

这个应用可以拥有地图、3D 城市、统计图表、自然语言分析和仿真结果。DataCore 不需要实现这些领域功能本身，但提供所有这些功能之间的数据协作机制。

| 应用场景 | DataCore 所承担的职责 |
| --- | --- |
| 商业分析 | 多源查询、指标计算、筛选、下钻、数据导出 |
| 工业数字孪生 | 实体关系、设备状态、遥测流、历史回放 |
| 金融风险分析 | 精确数值、关系网络、情景分析、结果溯源 |
| 科学研究 | 多维数组、算法管线、实验参数、可重现分析 |
| 地理信息应用 | 空间查询、坐标转换、实体映射、空间分析 |
| 教育与培训 | 数据驱动情景、交互实验、学习过程记录 |
| Simulation | 参数管理、状态快照、模拟任务、场景比较 |
| AI Data App | 数据发现、工具调用、分析工作区、人机共享状态 |
| 移动数据应用 | 本地缓存、离线查询、增量同步 |
| Immersive Analytics | 空间交互、实体选择、跨视图联动 |

## 23. 与目前 DataCore 代码的具体差距

| 模块 | 现有基础 | 完整目标的主要缺口 |
| --- | --- | --- |
| Data Model | `IDataSet`、`DataValue` | 完整类型、Schema、身份及版本语义 |
| Tabular | `ITabularDataset` | 更丰富的类型、约束、列式批处理 |
| Graph | `IGraphDataset` | 独立 Edge ID、多重边、类型化关系、跨模型关联 |
| Temporal | 未见专用模型 | 时间序列及窗口运算 |
| Spatial | 未见专用模型 | Geometry、CRS、空间算子 |
| Query | `ITabularQuery`、`IGraphQuery` | 可序列化 Query IR、多输入及复杂查询 |
| Algorithms | `IAlgorithm` | 多输入输出、异步执行、能力声明 |
| Pipeline | `AlgorithmPipeline` | DAG、共享计算、依赖及增量更新 |
| Storage | `IDataStore`、LiteDB | 多后端、版本化存储及平台适配 |
| Catalog | `DatasetMetadata` | 完整资源目录、Schema、发现与搜索 |
| Session | `ISession`、`SessionManager` | 生命周期隔离、持久化 Workspace |
| Events | `DataCoreEventManager` | Context-scoped 事件、结构化 ChangeSet |
| Reactive | Dataset 事件基础 | DataView、失效传播、响应式参数 |
| Interaction | 未见独立抽象 | Selection、Entity Mapping、Cross-filter |
| Streaming | 未见完整运行模块 | Live Dataset、窗口、背压及断线恢复 |
| Data Source | CSV、GraphML Importer | Connector Registry、多协议访问 |
| AI | 设计文档有相关方向 | 可发现、可执行的结构化数据工具 |
| Unity | `DataCoreEditorComponent` | 多 Context、Runtime Binding、场景实体映射 |
| Editor | Preview、Inspector | 完整数据应用开发工具 |
| Platform | Unity Package、预编译 DLL | AOT、WebGL、移动及后端能力验证 |

尤其是以下四个接口的设计，能够直接看出当前 DataCore 与目标态之间的差异：

- `ITabularDataset` 使用 Row Index 进行部分行操作，无法直接承担稳定的跨视图实体引用。
- `IGraphDataset` 的公开边操作主要通过起点和终点标识边，需要扩展独立的边身份才能更完整地表达多重关系。
- `DataCoreEventManager` 使用全局静态事件管理方式，目标态需要明确不同 DataContext、Workspace 与订阅生命周期之间的隔离。
- `ISession` 的 `PersistDataset` 仍被标记为未实现，尚不能满足完整的持久化分析工作区契约。

这些不是孤立的功能缺失，而是目前的系统设计仍以数据存储和操作为中心，尚未完全形成以 Data App 运行语义为中心的系统。

## 24. Definition of Done：什么才算完整的 DataCore？

以可验证的系统能力定义目标是否达成，而不是用代码量、内置算法数量或者 Package 数量来定义。

| # | 验收项 | 标准 |
| --- | --- | --- |
| 1 | 独立数据环境 | 同一 Unity 应用能够运行多个隔离的 DataContext。 |
| 2 | 异构数据 | 同一应用可以使用表格、图、时间序列及空间数据，并建立明确的跨模型关联。 |
| 3 | 数据连接 | 相同的应用查询可以消费本地数据与具有兼容能力的远程数据源。 |
| 4 | 可移植查询 | 查询可以被序列化、保存、加载、验证及重新执行。 |
| 5 | 响应式计算 | 数据、参数和选择变化能够自动更新依赖视图，无过时结果覆盖新结果。 |
| 6 | 跨视图联动 | 用户可以通过稳定的数据身份实现图表、表格、场景的筛选与选择联动。 |
| 7 | 实时数据 | 持续接收数据、断线恢复，并在受控资源预算下更新应用视图。 |
| 8 | 独立分析 | 可以创建、修改、保存和比较多个 Workspace，而不污染原始数据。 |
| 9 | 计算扩展 | 第三方可以注册多输入输出的算法，并在 Dataflow 中组合使用。 |
| 10 | 分析可追溯 | 计算成果能够说明其数据版本、参数、计算方法及来源。 |
| 11 | 人机共享 | 用户与 Agent 可以通过相同的数据契约操作共享分析环境。 |
| 12 | 跨设备项目 | DataProject 能够在兼容的不同平台之间保存、恢复与交换。 |
| 13 | 跨平台运行 | 核心 API 在目标平台保持一致，不支持的能力有明确诊断。 |
| 14 | 安全边界 | 外部数据写回、远程计算和敏感数据访问均受显式政策约束。 |
| 15 | 资源管理 | 大型查询、持续流及频繁用户操作不会造成不可控的内存增长或主线程阻塞。 |
| 16 | 开放生态 | 第三方不修改 Core 即可接入新的连接器、存储、计算及绑定组件。 |

这份清单表示完整目标态的能力验收标准，不表示当前实现进度。

## 25. 最终的生态边界

通过**职责边界，而不是功能优先级**控制 DataCore 的范围。

| DataCore 应当拥有 | DataCore 不需要拥有 |
| --- | --- |
| 数据模型及数据资源契约 | 所有底层数据库的实现 |
| 查询及计算抽象 | 所有计算算法的实现 |
| 数据状态和响应式计算 | 整个应用的状态管理 |
| 数据选择与实体映射 | 具体输入设备的控制 |
| 数据绑定接口 | 图表、地图和 3D 渲染引擎 |
| 模拟数据及结果管理 | 具体领域的物理仿真 |
| AI 可操作的数据环境 | LLM 和 Agent Framework |
| 持久化与同步协议 | 强制绑定的云服务 |
| 数据权限和执行契约 | 完整企业 IAM 系统 |
| 数据语义及元数据接口 | 所有行业本体和业务知识 |

**DataCore 应当成为 Unity 中面向数据的应用基础设施层，就像 Unity Engine 本身是面向交互场景的基础设施层。**

Unity 管理 Scene、GameObject、Component、Transform、Rendering 和 Input。
DataCore 管理 Dataset、Entity、Query、DataView、Selection、Computation 和 Workspace。

```
Unity (Interactive Environment) + DataCore (Computable Data Environment) + Domain Logic (Application Semantics) = Data App
```

开发者只需要定义应用特有的业务问题、交互方式及视觉表达，就可以构建一个具备数据接入、计算、分析、交互、实时更新、持久化、跨设备运行和 AI 协作能力的完整应用。

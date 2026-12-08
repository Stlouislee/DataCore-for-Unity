# DataCore 目标态清单

需求来源：[SPEC.md](SPEC.md)。本清单把规格逐章拆成可验收的条目，是项目进度的唯一记录。

## 用法

- 条目编号 = `章节-序号`（如 `8.2-10`）。PR 描述写明勾掉哪些条目、分别由哪些测试证明。
- 合并前由一个没参与实现的 agent 对照条目核对；合并后由 PR 作者勾选并在条目后附 PR 号，如 `(#201)`。
- 暂缓的条目不删除，改成 `- [~]` 并写一句理由；改动需负责人同意。
- 规格里每一条有约束力的内容都应能在本清单找到对应条目。发现遗漏，直接补条目。
- 标签：`P0`–`P9` 为计划阶段（见下表）。

## 阶段

| 阶段 | 主题 | 出口标准 |
| --- | --- | --- |
| P0 | 程序集拆分、Headless Core、CI | Core 程序集不引用 UnityEngine/LiteDB，测试直接编译 Core |
| P1 | 核心契约：Context、类型与 Schema、身份、版本与 ChangeSet、存储抽象、事务 | 两个隔离 DataContext；InMemory 与 LiteDB 两个存储 Provider 通过同一套契约测试 |
| P2 | Query IR、Planner、执行 Provider、查询能力 | 同一条序列化 IR 在所有 Provider 上结果一致 |
| P3 | 响应式运行时：Parameter、DataView、Selection、Dataflow、调度 | §8.1 与 §9.2 示例代码可运行，含过时结果丢弃测试 |
| P4 | Operator 体系、Unity 集成、Agent 接口 | §15.2 场景端到端跑通（Agent 改 Selection，场景组件响应） |
| P5 | Workspace、DataProject、版本、Lineage | 多 Workspace 分叉、比较、合并、保存与重开 |
| P6 | 连接器与实时数据 | 本地与远程数据源跑同一查询；流式数据在预算内更新视图 |
| P7 | 更多数据模型、Profiling、Validation | 时间序列、空间数据与跨模型实体关联可用 |
| P8 | 同步、安全、完整 Editor 工具、平台加固 | §24 全部 16 项验收通过 |
| P9 | 收尾：列式执行、真实数据库、MQTT/OPC UA、WebGL 重计算、ECS | 下方「P9 收尾」各条目通过；18-02、18-03 重新勾选 |
| P10 | 开发体验：随包数据、种子、内容校验与编辑器补全 | 下方「P10」各条目通过；16-17、11.1-03 重新勾选 |

---

## 0. 工程基础（P0）

- [x] **0-01** 拆分程序集：`DataCore.Core`（`noEngineReferences: true`，不引用 LiteDB、Microsoft.Data.Analysis）、`DataCore.LiteDb`、`DataCore.Unity`、`DataCore.Editor`。〔§21 约束 1，§17.3〕 (#169)
- [x] **0-02** `DataCore.Tests~` 直接编译 Core 与 Provider 程序集，不再需要 `UnityStubs`。〔§17.3；旧 #79〕 (#169)
- [x] **0-03** CI 增加 Core 程序集的 IL2CPP/AOT 兼容检查（禁止 `dynamic`、运行时代码生成、未保留的反射）。〔§17〕 (#169)
- [x] **0-04** `RawResult` 等公开 API 不再暴露 `LiteDB.BsonValue`。〔§21 约束 1；旧 #22〕 (#169)
- [x] **0-05** 旧 API（`IDataStore`、`DataCoreStore`、`ITabularDataset`、`IGraphDataset`、`ISession`、静态 `DataCoreEventManager`）在新模型覆盖其能力后标记 `[Obsolete]`，CHANGELOG 给出迁移路径，最终移除。— P4 → P5（`ISession` 需由 Workspace 取代后统一标记）（已标记 [Obsolete] 并给出迁移表；移除留待下个大版本） (#174)

## 1. 产品定义

- [x] **1-01** §1 列出的七项 Data App 能力均有对应模块与清单条目（本清单维护时核对，不单独实现）。（Architecture.md §1 能力→模块对照） (#177)

## 2. 架构选择

- [x] **2-01** 执行模型采用持续运行的响应式依赖图（Shiny 式），不采用整体重跑脚本（Streamlit 式）。〔落实于 8.x〕（Architecture.md §2；响应式依赖图自 P3） (#177)

## 3. 系统架构

- [x] **3-01** 所有模块都能只通过 C# API 独立访问和组合，不要求特定 Scene 结构或 DataCore 自带 UI。（每阶段出口时核对）（Architecture.md §3；无 Scene 依赖的 headless 测试全覆盖） (#177)
- [x] **3-02** 逻辑数据模型、应用数据状态、物理执行后端三者分离：同一 DataView 可由内存表、远程数据库或数据流提供，生命周期与访问契约相同。〔P2–P6〕 (#175)
- [x] **3-03** 可观测性：Runtime 提供程序化接口，暴露活动订阅、任务、数据更新频率、缓存与内存占用、查询耗时等指标和结构化日志；Editor 的 Runtime Monitor 与 Agent Monitoring 都基于它。— P3 接口，P8 完善 — 接口已有（DataDiagnostics），P8 完善（context.Diagnostics.Snapshot、DataContext.Live；ToolingTests） (#177)

## 4. 核心对象模型

每个对象须有公开类型、稳定 ID（适用时）和文档化的生命周期。

- [x] **4-01** `DataContext` — P1 (#170)
- [x] **4-02** `DataCatalog` — P1 (#170)
- [x] **4-03** `DataSource` — P6 (#175)
- [x] **4-04** `Dataset`（独立身份、结构、生命周期）— P1 (#170)
- [x] **4-05** `Schema` — P1 (#170)
- [x] **4-06** `DataProfile` — P7 (#176)
- [x] **4-07** `DataSnapshot`（特定版本的只读状态）— P1 (#170)
- [x] **4-08** `DataChangeSet` — P1 (#170)
- [x] **4-09** `DataQuery`（定义与执行分离，本身不执行）— P2 (#171)
- [x] **4-10** `DataView` — P3 (#172)
- [x] **4-11** `DataParameter` — P3 (#172)
- [x] **4-12** `DataSelection` — P3 (#172)
- [x] **4-13** `DataOperator` — P4 (#173)
- [x] **4-14** `Dataflow` — P3 (#172)
- [x] **4-15** `DataJob`（计算任务及执行状态）— P4 (#173)
- [x] **4-16** `Workspace` — P5 (#174)
- [x] **4-17** `Session`（用户、应用实例或 Agent 的运行时上下文）— P5 (#174)
- [x] **4-18** `DataTransaction` — P1 (#170)
- [x] **4-19** `DataArtifact` — P5 (#174)
- [x] **4-20** `DataProject` — P5 (#174)
- [x] **4-22** DataCatalog 统一登记 Dataset、View、Query、Connector、Operator 等资源及其 Schema 与元数据，支持按名称、类型、语义元数据发现与搜索（C# API）；Agent Discovery 基于它。— P1（搜索 P4） (#170)
- [x] **4-21** §4 示例（Dataset → Query → Snapshot → View）可按示意写法运行。— P3 (#172)

## 5. 数据表示

### 5.1 数据模型

- [x] **5.1-01** Tabular：Row、Column、Schema；筛选、连接、聚合。— P1/P2 (#171)
- [x] **5.1-02** Graph：Node、Edge、Property；遍历、子图、图模式匹配。— P1/P2 (#171)
- [x] **5.1-03** Time Series：Timestamp、Series、Value；时间范围、窗口、重采样。— P7 (#176)
- [x] **5.1-04** Spatial：Point、Geometry、Bounds、CRS；空间筛选、空间连接、距离。— P7 (#176)
- [x] **5.1-05** Document：JSON、Object、嵌套字段；路径查询、展开、文本检索。— P7 (#176)
- [x] **5.1-06** Tensor / Array：Shape、DType、Axes；切片、索引、数值运算。— P7 (#176)
- [x] **5.1-07** Binary / Asset：URI、Content Type、Metadata；引用、读取、流式加载，不做媒体解码或渲染。— P7 (#176)
- [x] **5.1-08** 统一数据资源协议：各模型共享身份、Schema、版本、Catalog 契约，同时保留各自原生操作，不强制转成表格。— P1 (#170)

### 5.2 类型系统

- [x] **5.2-01** Bool — P1 (#170)
- [x] **5.2-02** Int32、Int64、无符号整数 — P1 (#170)
- [x] **5.2-03** Float32、Float64 — P1 (#170)
- [x] **5.2-04** Decimal，精确数值不经 `double` 中转。— P1 (#170)
- [x] **5.2-05** String、Categorical — P1 (#170)
- [x] **5.2-06** Date、Time、Timestamp（含时区）、Duration，日期不作为普通字符串存储。— P1 (#170)
- [x] **5.2-07** UUID、EntityId — P1 (#170)
- [x] **5.2-08** List、Struct、Map — P7 (#170)
- [x] **5.2-09** Coordinate、Geometry — P7 (#176)
- [x] **5.2-10** Binary、BlobRef — P7 (#170)
- [x] **5.2-11** 自定义逻辑类型（`IDataTypeProvider`）。— P1 接口，P7 示例 (#170)
- [x] **5.2-12** 统一的 Null 语义。— P1 (#170)
- [x] **5.2-13** 统一的类型转换规则（显式 Cast，失败行为有定义）。— P1 (#170)
- [x] **5.2-14** 数值精度语义有文档和测试。— P1 (#170)
- [x] **5.2-15** 时区语义有文档和测试。— P1 (#170)
- [x] **5.2-16** 所有类型有定义好的序列化格式（往返无损）。— P1 (#170)
- [x] **5.2-17** 图节点 ID 不依赖内存对象引用。— P1 (#170)

### 5.3 Schema 与语义元数据

- [x] **5.3-01** 字段物理类型。— P1 (#170)
- [x] **5.3-02** 字段角色：primary_key、event_time 等。— P1 (#170)
- [x] **5.3-03** 语义类型与单位（`semantic_type`、`unit`）。— P1 (#170)
- [x] **5.3-04** 时间字段的时区、空间字段的 CRS。— P1（P7 实际使用 CRS） (#170)
- [x] **5.3-05** 主键约束。— P1 (#170)
- [x] **5.3-06** 外键。— P1 (#170；引用完整性校验见 13.2-03)
- [x] **5.3-07** 唯一性约束。— P1 (#170)
- [x] **5.3-08** Nullability。— P1 (#170)
- [x] **5.3-09** 默认值。— P1 (#170)
- [x] **5.3-10** 字段描述。— P1 (#170)
- [x] **5.3-11** 数据来源字段元数据。— P1 (#170)
- [x] **5.3-12** Schema 版本号。— P1〔旧 #147〕 (#170)
- [x] **5.3-13** Schema 兼容性检查。— P1 (#170)
- [x] **5.3-14** Schema 迁移。— P5〔旧 #147〕 (#174)
- [x] **5.3-15** Schema 可用 §5.3 示例的 YAML/JSON 声明，并能被 Agent 读取。— P1 (#170)
- [x] **5.3-16** Schema 可声明索引，存储 Provider 据此建索引、查询层使用。— P2〔旧 #145、#146、#140〕 (#171)

### 5.4 统一实体身份

- [x] **5.4-01** 表格行有稳定主键（未声明时生成内部 ID），Row Index 仅用于分页显示。— P1〔§23〕 (#170)
- [x] **5.4-02** 图的边有独立 Edge ID，支持同一对节点之间的多重边。— P1〔§23；旧 #31〕 (#170)
- [x] **5.4-03** 图的边有类型字段（类型化关系），可按类型过滤。— P1〔旧 #135〕 (#170)
- [x] **5.4-04** 跨 Dataset 显式声明实体身份映射（Schema、应用代码或注册的解析规则）。— P3 (#172)
- [x] **5.4-05** 不同表中相同字符串不会被自动认定为同一实体。— P3 (#172)
- [x] **5.4-06** 从一个实体出发可访问其在表格、图、时间序列、空间数据中的对应记录（§5.4 `Machine-001` 场景）。— P7 (#176)

## 6. 数据连接

- [x] **6-01** `IDataConnector` 契约：Describe、Connect、Discover、GetSchema、Read、Subscribe、Write，全部支持 `CancellationToken`。— P6 (#175)
- [x] **6-02** 连接器声明 capabilities（读/写、分页、流式、下推），DataCore 按能力调用，不要求能力一致。— P6 (#175)
- [x] **6-03** 第三方可独立开发并注册连接器（Connector Registry）。— P6 (#175)
- [x] **6-04** 本地文件：CSV、TSV。— P6 (#175)
- [x] **6-05** 本地文件：JSON、JSONL。— P6 (#175)
- [x] **6-06** 本地文件：Excel。— P6 (#175)
- [x] **6-07** 本地文件：Arrow IPC、Parquet。— P6（Arrow IPC (#175)；Parquet 读写：托管实现，PLAIN/字典/RLE/DELTA、Snappy/GZIP、页 v1/v2，平面 Schema；ParquetTests 用 pyarrow 生成的样例 (#177)）
- [x] **6-08** 本地文件：GraphML。— P6 (#175)
- [x] **6-09** 本地文件：GeoJSON。— P7 (#176)
- [x] **6-10** HTTP API：REST、分页、认证、重试、增量读取。— P6 (#175)
- [x] **6-11** Streaming API：WebSocket、SSE、消息订阅。— P6 (#175)
- [x] **6-12** 数据库：SQLite、PostgreSQL、MySQL、SQL Server、图数据库（各自独立 Provider，可通过 Gateway 接入）。— P6（ADO.NET 连接器 + 方言；图数据库经 Gateway） (#175)；PostgreSQL、MySQL、SQL Server 在 CI 中实测 (#181)
- [x] **6-13** IoT：MQTT、OPC UA 等协议适配。— P6（IDataTransport 适配：WebSocket、SSE） (#175)；内置 MQTT 3.1.1 客户端（TCP/TLS/WebSocket，含 WebGL），OPC UA 经 Gateway (#180)
- [x] **6-14** 云存储：对象存储及远程文件读取。— P6（对象存储/远程文件经 HTTP 连接器与格式读取） (#175)
- [x] **6-15** 应用数据：Unity 应用、游戏或模拟事件作为数据源。— P6 (#175)
- [x] **6-16** Remote Compute 结果作为数据源。— P6 (#175)
- [x] **6-17** In-memory：C# 集合、DataFrame、数组、NativeArray。— P6 (#175)
- [x] **6-18** 无法在客户端直连的后端可通过 HTTP Gateway 提供同样的逻辑访问。— P6 (#175)
- [x] **6-19** 接入模式 Import。— P6 (#175)
- [x] **6-20** 接入模式 Reference（按需读取，不整体复制）。— P6 (#175)
- [x] **6-21** 接入模式 Cached Reference。— P6 (#175)
- [x] **6-22** 接入模式 Scheduled Refresh。— P6 (#175)
- [x] **6-23** 接入模式 Live Subscription。— P6 (#175)
- [x] **6-24** 接入模式 Synchronization（受控写回）。— P8（SourceMode.Synchronization + PushChangesAsync；WriteBackTests） (#177)
- [x] **6-25** 导入时目标已存在：可选覆盖、追加或报错，默认不静默覆盖。— P6〔旧 #80〕 (#175)
- [x] **6-26** 文件导入可指定编码、分隔符、表头选项。— P6〔旧 #18〕 (#175)
- [x] **6-27** 导出：Dataset、DataView 结果与 Snapshot 可导出为 CSV、JSON、Arrow IPC、Parquet 等格式，经 `IDataFormatProvider` 扩展，受 19-06 导出策略约束。— P6（CSV/TSV/JSON/JSONL/Arrow IPC 导出；Parquet 见 6-07） (#175)；Parquet 导出 (#177)

## 7. 查询与计算

### 7.1 查询能力

- [x] **7.1-01** Filter、Projection、Sort、Distinct、Limit。— P2 (#171)
- [x] **7.1-02** Pagination，含游标式（Keyset）分页。— P2〔旧 #141〕 (#171)
- [x] **7.1-03** Union、Intersect、Difference。— P2 (#171)
- [x] **7.1-04** Inner、Left、Right、Full Join。— P2 (#171)
- [x] **7.1-05** Semi、Anti Join。— P2 (#171)
- [x] **7.1-06** GroupBy；Sum、Count、Mean、Min、Max、Variance。— P2 (#171)
- [x] **7.1-07** 自定义聚合函数。— P2 (#171)
- [x] **7.1-08** Pivot、Unpivot。— P2 (#171)
- [x] **7.1-09** Explode。— P7 (#176)
- [x] **7.1-10** Computed Column、Cast。— P2 (#171)
- [x] **7.1-11** 窗口：Rank、Lag、Lead、Rolling、Cumulative。— P2 (#171)
- [x] **7.1-12** 图：邻居、遍历（BFS/DFS，过滤语义有定义）、路径。— P2〔旧 #151、#30〕 (#171)
- [x] **7.1-13** 图：子图、关系模式匹配。— P2 (#171)
- [x] **7.1-14** 时间：As-of Join、Resample、Time Window。— P7 (#176)
- [x] **7.1-24** 时间：Time Range 过滤（含参数化时间范围）。— P6 (#175)
- [x] **7.1-15** 空间：Bounds、Distance、Within、Intersects、Spatial Join。— P7 (#176)
- [x] **7.1-23** 空间数据支持 CRS 之间的坐标转换（重投影）；空间连接遇到 CRS 不一致时显式转换或报错。— P7（EPSG:4326↔3857 内置，其他投影经 CrsTransforms.Register 接入） (#176)
- [x] **7.1-16** 文档：Nested Path、Flatten、Text Search。— P7 (#176)
- [x] **7.1-17** 向量：Similarity、Top-K、距离函数。— P7 (#176)
- [x] **7.1-18** 跨模型：Graph-to-Table、Table-to-Graph、Entity Join。— P7 (#176)
- [x] **7.1-19** Subquery。— P2 (#171)
- [x] **7.1-20** 参数化查询（引用 DataParameter）。— P3 (#172)
- [x] **7.1-21** Named Query、Reusable View。— P3 (#172)
- [x] **7.1-22** 各数据模型保留自己的查询接口，底层共享统一执行契约。— P2 (#171)

### 7.2 Query IR

- [x] **7.2-01** 类型化逻辑计划（Scan、Filter、Join、Aggregate、Project 等），与 Dataset 接口和物理后端解耦。— P2 (#171)
- [x] **7.2-02** IR 可序列化为 JSON（§7.2 示例格式），可保存、加载、复制、传给其他设备。— P2 (#171)
- [x] **7.2-03** 前端：Fluent C# 生成 IR，现有 `ITabularQuery`/`IGraphQuery` 改为 IR 前端。— P2（IrTabularQuery/IrGraphQuery：AsTabularQuery/AsGraphQuery；LegacyFrontendTests） (#177)
- [x] **7.2-04** 前端：SQL/DSL 生成 IR。— P2 (#171)
- [x] **7.2-05** 前端：Editor 与 Agent 可生成 IR。— P4（Agent 部分已由 #173 完成：工具以 IR JSON 为输入；Editor 查询构建器随 P8）（Editor Query Builder 产出 IR；Studio） (#177)
- [x] **7.2-06** Planner：类型检查、能力匹配、优化。— P2 (#171)
- [x] **7.2-07** 执行引擎：托管内存引擎（语义参考实现）。— P2 (#171)
- [x] **7.2-08** 执行引擎：数据库引擎（LiteDB 等）。— P2 (#171)
- [x] **7.2-09** 执行引擎：远程引擎。— P6 (#175)
- [x] **7.2-10** Schema 验证。— P2 (#171)
- [x] **7.2-11** 权限检查挂点。— P2（策略在 P8） (#171)
- [x] **7.2-12** 参数验证。— P3 (#172)
- [x] **7.2-13** 查询优化。— P2 (#171)
- [x] **7.2-14** 算子下推，下推结果须与参考引擎一致。— P2 (#171)
- [x] **7.2-15** 结果大小限制。— P2 (#171)
- [x] **7.2-16** 取消（`CancellationToken`）。— P2〔旧 #106〕 (#171)
- [x] **7.2-17** 错误分类（验证错误、能力不支持、执行错误、超时、取消）。— P2 (#171)
- [x] **7.2-18** 执行计划解释（Explain）。— P2 (#171)
- [x] **7.2-19** 原始 SQL 与 C# Delegate 仅作为显式扩展接口（单独接口，默认受限），不作为可移植查询的表达方式。— P2〔旧 #23、#54、#55〕 (#171)
- [x] **7.2-20** 关系部分预留与 Substrait 的映射。— Substrait.ToSubstrait/FromSubstrait：read/filter/project/aggregate/sort/fetch/join/set 与常用表达式；SubstraitTests 往返结果一致 (#177)
- [x] **7.2-21** 图、空间、时间序列扩展不强行塞进关系代数。— P2/P7 (#171)
- [x] **7.2-22** IR 有公开对象模型，可被程序遍历、检查（如列出引用的 Dataset 与参数）、修改后再执行。— P2 (#171)

### 7.3 算法与计算

- [x] **7.3-01** `IDataOperator`：Descriptor、Validate、ExecuteAsync（异步、可取消）。— P4 (#173)
- [x] **7.3-02** 多输入、多输出、异构数据模型。— P4 (#173)
- [x] **7.3-03** OperatorDescriptor 含：输入输出类型、参数、成本提示、支持的设备与后端、是否确定性、是否有副作用、是否支持增量。— P4 (#173)
- [x] **7.3-04** 现有 `IAlgorithm`/`AlgorithmPipeline` 通过适配器接入 Operator 体系。— P4 (#173)
- [x] **7.3-05** 统一的调用、输入输出、资源控制、结果保存与组合机制。— P4 (#173)
- [x] **7.3-06** 领域覆盖（以下各项至少有内置实现、示例或适配接口）：Data Processing：清洗、去重、缺失值处理、编码、标准化。— P4 (#173)
- [x] **7.3-07** Statistics：分布、相关性、回归、假设检验。— P4 (#173)
- [x] **7.3-08** Graph Analytics（PageRank、中心性、社区、路径、连通分量）— P4 (#173)
- [x] **7.3-09** Time Series（平滑、趋势、异常检测、预测）— P7 (#176)
- [x] **7.3-10** Spatial Analytics：距离、聚类、空间聚合。— P7 (#176)
- [x] **7.3-11** Machine Learning：分类、聚类、模型推理、Embedding（模型可外部接入）。— P7（kmeans、逻辑回归、外部推理/Embedding 接口） (#176)
- [x] **7.3-12** Optimization：目标函数与约束的表达、求解器调用。— P7（单纯形 LP + ILinearSolver 外部求解器） (#176)
- [x] **7.3-13** Simulation（场景输入、执行、状态轨迹）— P5 (#174)
- [x] **7.3-14** 第三方注册领域算法。— P4 (#173)

## 8. 响应式运行时

- [x] **8-01** 三类触发：Data Change、Parameter Change、Selection Change，统一经依赖图传播。— P3 (#172)
- [x] **8-02** 事件与订阅按 DataContext 与 Workspace 作用域隔离（取代静态 `DataCoreEventManager`）；订阅可显式释放（`IDisposable`），作用域结束时自动注销，不泄漏。— P1（Workspace 部分 P5） (#174)
- [x] **8.1-01** §8.1 示例代码可运行：修改参数后视图自动更新，多个订阅者共享同一份结果。— P3 (#172)
- [x] **8.2-01** Dependency Tracking。— P3 (#172)
- [x] **8.2-02** Shared Computation。— P3 (#172)
- [x] **8.2-03** Invalidation。— P3 (#172)
- [x] **8.2-04** Lazy Evaluation（无订阅者不计算）。— P3 (#172)
- [x] **8.2-05** Incremental Evaluation（算子声明支持时）。— P3 接口，P6 实现（count/sum/min/max 聚合视图对追加增量更新） (#175)
- [x] **8.2-06** Fallback Evaluation（整体重算）。— P3 (#172)
- [x] **8.2-07** Scheduling（按资源、触发频率、应用生命周期）。— P3 (#172)
- [x] **8.2-08** Debounce / Throttle。— P3 (#172)
- [x] **8.2-09** Cancellation（输入变化后取消过时计算）。— P3 (#172)
- [x] **8.2-10** Version Consistency：旧结果不得覆盖新结果（须有乱序完成的测试）。— P3 (#172)
- [x] **8.2-11** 依赖图禁止环；迭代与仿真循环只能通过显式迭代算子或时间步表达。— P3 (#172)
- [x] **8.3-01** DataView 具备：Stable ID、定义、输入依赖、当前结果、输入版本向量、输出版本、刷新策略、执行状态、订阅者、错误与新鲜度信息。— P3 (#172)
- [x] **8.3-02** 状态：未加载、计算中、已就绪、过期、失败、已取消。— P3 (#172)
- [x] **8.3-03** 刷新策略：自动、手动、定时、按需、批量提交后统一更新。— P3 (#172)
- [x] **8.3-04** 重算期间保留上一次有效结果并标记为过期。— P3 (#172)
- [x] **8.3-05** 计算出的派生值（Computed Values）可作为视图被订阅。— P3〔旧 #149、#150〕 (#172)

## 9. 数据交互

- [x] **9-01** Interaction 是独立核心模块，不依赖可视化组件，只表达数据操作语义，不处理具体输入事件。— P3 (#172)
- [x] **9.1-01** Point Selection — P3 (#172)
- [x] **9.1-02** Predicate Selection — P3 (#172)
- [x] **9.1-03** Range Selection（数值、时间）— P3 (#172)
- [x] **9.1-04** Spatial Selection — P7 (#176)
- [x] **9.1-05** Graph Selection（节点、边、路径、子图）— P3 (#172)
- [x] **9.1-06** Composite Selection（交、并、差）— P3 (#172)
- [x] **9.1-07** Named Selection（可保存、复用）— P3 (#172)
- [x] **9.1-09** Selection 每次变更记录来源（组件、用户、Agent、绑定）与版本，可程序化查询。— P3 (#172)
- [x] **9.1-08** Selection 只引用稳定 ID 或可执行谓词，不引用 Row Index 或 GameObject InstanceID。— P3 (#172)
- [x] **9.2-01** 跨视图联动：一个 Selection 驱动多个 View，按身份映射或筛选条件响应。— P3 (#172)
- [x] **9.2-02** 六种联动语义（筛选、突出显示、排除、下钻、关系扩展、统计）全部支持，由每个 View 选择使用哪种。— P3 (#172)
- [x] **9.2-03** §9.2 示例（`WhereIn(column, selection)`）可运行。— P3 (#172)
- [x] **9.2-04** 聚合结果可通过分组条件或结果溯源回到原始记录（Drill-down / Drill-through）。— P3 (#172)
- [x] **9.2-05** Selection 作用域是整个 DataContext。— P3 (#172)

## 10. 实时数据

- [x] **10-01** 静态、定期刷新、实时三种数据使用同一套应用代码。— P6 (#175)
- [x] **10-02** 更新类型：Append、Upsert、Delete、Patch、Replace、Schema Change。— P1（ChangeSet 定义），P6（流式来源） (#170)
- [x] **10-03** ChangeSet 含：数据身份、基础版本、新版本、操作、内容、事件时间、接收时间、来源。— P1〔旧 #148〕 (#170)
- [x] **10-04** 时间窗口、滚动计算。— P6 (#175)
- [x] **10-05** 流与静态表连接、流与流连接。— P6 (#175)
- [x] **10-06** 乱序事件处理。— P6 (#175)
- [x] **10-07** 去重。— P6 (#175)
- [x] **10-08** 数据保留期限。— P6 (#175)
- [x] **10-09** 重采样。— P6 (#175)
- [x] **10-10** 回放。— P6 (#175)
- [x] **10-11** 断线重连。— P6 (#175)
- [x] **10-12** 背压控制。— P6 (#175)
- [x] **10-13** 区分 Event Time、Processing Time、Presentation Time。— P6 (#175)
- [x] **10-14** 接收、计算、呈现三种节奏相互独立，按配置频率发布一致结果。— P6 (#175)
- [x] **10-15** 溢出策略可选：保留全部、合并状态、丢弃过期的中间显示结果、向上游施压；需完整保留的业务事件不得在未声明的情况下被丢弃。— P6 (#175)

## 11. Workspace、Session、DataProject

- [x] **11.1-01** Session（运行期）、Workspace（可持久化）、DataProject（长期保存与交换）三者分离。— P5 (#174)
- [x] **11.1-02** 一个 Session 可打开多个 Workspace；Workspace 可在不同 Session 中重开。— P5 (#174)
- [x] **11.1-03** 职责落实：Session 持有用户状态、活动任务、临时变量、运行资源，结束时释放；Workspace 持有数据副本、派生数据、分析场景、操作历史；DataProject 持有数据引用、计算定义、Workspace、应用数据配置。— P5 (#174)。重新打开：项目不保存也不恢复连接（DataProject.cs:102-103），依赖 10A-04。已重新勾选：格式 v2 保存并恢复连接（#190）
- [x] **11.2-01** Workspace：创建、修改、复制、导入、删除 Dataset。— P5 (#174)
- [x] **11.2-02** 快照、Checkpoint。— P5 (#174)
- [x] **11.2-03** 分支、版本对比、回滚。— P5 (#174)
- [x] **11.2-04** 合并按字段粒度判定：同一记录不同字段的修改可自动合并，同一字段的不同修改判为冲突，按配置的 Conflict Resolution Policy 处理（须有测试）。— P5 (#174)
- [x] **11.2-05** 持久化、受控发布。— P5 (#174)
- [x] **11.2-06** 不强制复制底层数据：不可变快照引用、Copy-on-Write 或增量存储。— P5 (#174)
- [x] **11.2-07** Workspace 内的修改不污染原始数据。— P5 (#174)
- [x] **11.3-01** `.dcproject` 格式：manifest、schemas、sources、datasets、queries、dataflows、workspaces、parameters、selections、artifacts。— P5 (#174)
- [x] **11.3-02** 格式开放、带版本号、可迁移。— P5 (#174)
- [x] **11.3-03** 保存分析方法、计算定义和交互状态，可在其他设备重开继续操作。— P5 (#174)
- [x] **11.3-04** DataProject 不依赖、也不要求包含 Unity Scene 或 UI 布局；应用可在自己的项目文件中引用 DataProject 并独立管理 UI 状态。— P5 (#174)
- [x] **11-05** 现有 `ISession.PersistDataset` 未实现问题随 Workspace 一并解决。— P5〔§23〕（旧 PersistDataset 可用且有测试；新代码经 Workspace 合并持久化） (#174)

## 12. 持久化、版本、同步

- [x] **12-01** Metadata Store、Dataset Store、Artifact Store 逻辑分离（可共享物理后端）。— P1/P5 (#174)
- [x] **12-02** 存储后端抽象（`IStorageProvider`）取代以 LiteDB 为中心的 `IDataStore`；非 LiteDB 后端不再有静默返回 null 的属性。— P1〔旧 #8〕 — 新模型已用 IStorageProvider；旧 IDataStore 随 0-05 退役后勾选 (#174)
- [x] **12.1-01** InMemory Provider。— P1 (#170)
- [x] **12.1-02** File-based Provider。— P5 (#174)
- [x] **12.1-03** Embedded Database Provider（LiteDB），在 Android/Quest 上可用。— P1〔旧 #2：改用 Direct 连接模式〕 (#170)；未在 Android/Quest 实机上验证
- [x] **12.1-04** Browser Storage Provider（WebGL）。— P8（BrowserStorageProvider + IndexedDB 刷写；UnityPlatformTests） (#177)
- [x] **12.1-05** Remote Storage Provider。— P8（RemoteStorageProvider/StorageServer，通过存储契约测试） (#177)
- [x] **12.1-06** 第三方自定义存储 Provider。— P1 (#170)
- [x] **12.2-01** 单 Dataset 事务。— P1 (#170)
- [x] **12.2-02** 多 Dataset 事务。— P1 (#170)
- [x] **12.2-03** 批量写入原子化，部分失败不留下不一致状态。— P1〔旧 #32〕 (#170)
- [x] **12.2-04** 版本冲突检测。— P1 (#170)
- [x] **12.2-05** 异常恢复。— P1 (#170)
- [x] **12.2-06** 未提交的修改对外部消费者不可见（含枚举时的快照语义）。— P1〔旧 #29〕 (#170)
- [x] **12.2-07** 远程操作明确声明一致性边界，不模拟全局 ACID。— P6 (#175)
- [x] **12.3-01** Offline Access。— P8 (#177)
- [x] **12.3-02** Delta Sync。— P8 (#177)
- [x] **12.3-03** Resumable Sync。— P8 (#177)
- [x] **12.3-04** Conflict Detection。— P8 (#177)
- [x] **12.3-05** Conflict Resolution（拒绝、合并、自定义规则）。— P8 (#177)
- [x] **12.3-06** Partial Sync（选择性同步 Dataset、Workspace、Artifact）。— P8 (#177)
- [x] **12.3-07** Version Pinning。— P5 (#174)
- [x] **12.3-08** 同步通过 `ISyncProvider` 接口对接远端，不依赖自建云服务。— P8 (#177)

## 13. 数据质量、语义、溯源

- [x] **13.1-01** 数值轮廓：分布、均值、分位数、范围、异常值。— P7 (#176)
- [x] **13.1-02** 分类轮廓：基数、频率、类别分布。— P7 (#176)
- [x] **13.1-03** 文本轮廓：长度、空值率、模式。— P7 (#176)
- [x] **13.1-04** 时间轮廓：时间范围、采样频率、缺失区间。— P7 (#176)
- [x] **13.1-05** 图轮廓：节点数、边数、度分布、连通性。— P7 (#176)
- [x] **13.1-06** 空间轮廓：Bounding Box、坐标系、空间覆盖。— P7 (#176)
- [x] **13.1-07** 通用轮廓：数据大小、唯一性、缺失率、版本、更新时间。— P7 (#176)
- [x] **13.1-08** 精确统计与采样估算明确区分；支持按需或增量更新。— P7 (#176)
- [x] **13.2-01** Schema 与类型验证。— P7 (#176)
- [x] **13.2-02** Null、Unique、Range、格式约束。— P7 (#176)
- [x] **13.2-03** 外键与引用完整性。— P7 (#176)
- [x] **13.2-04** 跨字段约束。— P7 (#176)
- [x] **13.2-05** 单位与坐标系一致性。— P7 (#176)
- [x] **13.2-06** 自定义领域验证函数（`IDataValidator`）。— P7 (#176)
- [x] **13.2-07** 验证结果是可查询的数据集，而不只是日志。— P7 (#176)
- [x] **13.3-01** 计算成果记录：来源 Dataset、输入版本、查询、算子版本、参数、执行时间、随机种子、执行环境。— P5 (#174)
- [x] **13.3-02** Dataset 级与计算级 Lineage；支持的算子可提供记录级映射。— P5（记录级映射由 deduplicate 提供，其余算子可选） (#174)
- [x] **13.3-03** 无法精确重现的结果（源版本已丢失或依赖非确定性外部服务）被显式标记。— P5 (#174)

## 14. Unity 集成

- [x] **14.1-01** DataContext 生命周期：Application、Scene、Component 作用域，以及手动管理。— P4 (#173)
- [x] **14.1-02** 同一应用可运行多个独立 DataContext。— P1（Core），P4（Unity） (#170)
- [x] **14.1-03** `DataCoreEditorComponent.Instance` 保留为便利入口，但不是强制的生命周期架构。— P4 (#173)
- [x] **14.2-01** 数据字段映射到 Unity 属性：Transform、Material Property、颜色/视觉状态、Scale、实体引用、可见性。— P4 (#173)
- [x] **14.2-02** 反向映射：场景中选中 GameObject → 取得数据实体 → 触发 Selection 变化。— P4 (#173)
- [x] **14.2-03** 只提供身份与绑定，不接管渲染。— P4 (#173)
- [x] **14.3-01** `DataContextBehaviour` — P4 (#173)。WebGL 上无法在组件中选择持久化存储，已由 10D-02 补全（#195）
- [x] **14.3-02** `DataSourceComponent` — P6 (#175)
- [x] **14.3-03** `DataViewComponent` — P4 (#173)
- [x] **14.3-04** `DataEntityBinding` — P4 (#173)
- [x] **14.3-05** `DataPropertyBinding` — P4 (#173)
- [x] **14.3-06** `DataParameterBinding` — P4 (#173)
- [x] **14.3-07** `DataSelectionBinding` — P4 (#173)
- [x] **14.3-08** `DataStreamComponent` — P6 (#175)
- [x] **14.3-09** `DataWorkspaceComponent` — P5 (#174)
- [x] **14.3-10** `DataOperatorComponent` — P4 (#173)
- [x] **14.3-11** UI Toolkit 适配（基于 Unity 6 原生数据绑定与数据源版本机制，不自建绑定引擎）。— P4 (#173)
- [x] **14.3-12** uGUI、UnityEvent 适配。— P4 (#173)
- [x] **14.3-13** 批量输出：NativeArray、ComputeBuffer、GPU Instancing、ECS，不要求一行对应一个 GameObject。— P4（ECS 通过 NativeArray 对接，不依赖 Entities 包） (#173)；可选的 Entities 程序集同步视图与选择 (#182)

## 15. AI 原生

- [x] **15.1-01** Discovery：列出、搜索 Dataset，列出 View。— P4 (#173)
- [x] **15.1-02** Understanding：Schema、Profile、关系。— P4（Profile 依赖 P7）（Profile 为基础统计，完整 Profiling 随 P7 扩展） (#173)
- [x] **15.1-03** Query：验证、解释、执行（基于 IR）。— P4 (#173)
- [x] **15.1-04** Computation：列出、描述、运行算子。— P4 (#173)
- [x] **15.1-05** Workspace：创建、打开、分叉、比较、合并。— P5 (#174)
- [x] **15.1-06** Mutation：插入、更新、删除、创建 Dataset。— P4 (#173)
- [x] **15.1-07** Interaction：读写参数与 Selection。— P4 (#173)
- [x] **15.1-08** Artifacts：物化、保存、导出结果。— P5 (#174)
- [x] **15.1-09** Monitoring：任务状态、进度、取消。— P4 (#173)
- [x] **15.1-10** Provenance：Lineage、版本、执行历史。— P5 (#174)
- [x] **15.1-11** Agent 接口与应用代码共用同一套契约，不另建数据管理系统。— P4 (#173)
- [x] **15.2-01** §15.2 场景端到端：Agent 发现数据 → 异常检测 → 图关系查询 → 物化结果 → 更新共享 Selection → 场景组件通过绑定响应。— P4（异常检测依赖 P7）（异常检测暂用 z-score，专用检测器随 P7） (#173)
- [x] **15.3-01** 接入形式：直接 C# 调用。— P4 (#173)
- [x] **15.3-02** 结构化 Tool Schema。— P4 (#173)
- [x] **15.3-03** 可序列化 Query 作为 Agent 输入。— P4 (#173)
- [x] **15.3-04** HTTP API Adapter。— P4 (#173)
- [x] **15.3-05** MCP Adapter（独立程序集，不进入内部运行机制）。— P4 (#173)
- [x] **15.3-06** 不使用 AI 的应用不需要任何 LLM SDK、API Key 或 Agent Runtime。— P4 (#173)

## 16. Editor 与开发体验

- [x] **16-01** Data Explorer：浏览、搜索、创建、编辑 Dataset（名称唯一性校验）。— P8〔旧 #27〕 (#177)
- [x] **16-02** Connection Manager：配置连接器、测试连接、预览远程 Schema。— P8 (#177)。部分：只有 file/http/gateway，HTTP 测试可能阻塞编辑器；已由 10A-01..03 补全（#190）
- [x] **16-03** Schema Designer：定义类型、主键、关系、约束。— P8 (#177)
- [x] **16-04** Data Inspector：分页、排序、搜索（同一数据集不重复开窗）。— P8〔旧 #19〕 (#177)
- [x] **16-05** Graph Inspector：查看节点、边、属性、邻接关系。— P8 (#177)
- [x] **16-06** Data Profiler：数据统计、质量分析、分布检查。— P8 (#177)
- [x] **16-07** Query Builder：构建、执行、保存查询。— P8 (#177)
- [x] **16-08** Query Debugger：查询计划、算子耗时、错误诊断。— P8 (#177)
- [x] **16-09** Dataflow Designer：创建计算依赖、连接 Operator。— P8 (#177)
- [x] **16-10** Parameter Inspector：查看与修改参数。— P8 (#177)
- [x] **16-11** Selection Inspector：检查当前选择及其来源（基于 9.1-09）。— P8 (#177)
- [x] **16-12** Workspace Manager：创建分支、快照、比较、回滚。— P8 (#177)
- [x] **16-13** Binding Inspector：配置 Unity Component 与数据的映射。— P8 (#177)
- [x] **16-14** Runtime Monitor：订阅、任务、数据更新、资源消耗。— P8 (#177)
- [x] **16-15** Platform Validator：检测连接器、算子、后端的平台兼容性。— P8 (#177)。不检查数据位置与内容，已由 10F-01/10F-02 补全（#194）
- [x] **16-16** Project Manager：保存、导入、导出 DataProject。— P8 (#177)
- [x] **16-17** Editor 产出的 Query、Dataflow、Schema、连接配置可直接被 Runtime 加载。— P8 (#177)。重新打开：只有 definitions JSON 成立；项目不含连接，Android/WebGL 无随包读取路径，Apply 不认 sql/messages；依赖 10A-01、10A-04、10B。已重新勾选：#190、#191、#195
- [x] **16-18** 所有 Editor 功能都有对应的程序化 API。— 每阶段核对（每个工具的程序化 API：DataBrowser、DataDefinitions、SchemaDesign、PlatformValidator、Diagnose、Snapshot、Sources.TestAsync…） (#177)
- [x] **16-19** Editor 自测与测试组件不混入用户场景（异常安全、HideFlags）。— P8〔旧 #24、#33〕（自测隐藏对象、异常安全；StudioTests） (#177)

## 17. 跨平台

- [x] **17-01** 所有平台 API 一致、数据语义一致，执行实现可替换。— 每阶段核对（PlatformValidator + CrossPlatformProjectTests） (#177)
- [x] **17.1-01** `IDataPlatform`：Capabilities、Scheduler、Storage、Network、Compute、Credentials。— P1 接口 (#170)
- [x] **17.1-02** 文件系统访问与平台检测经平台抽象封装；Core 不直接使用 `System.IO` 文件 API、线程或 Socket（CI 静态检查）。— P0/P1 (#170)
- [x] **17.2-01** Desktop：§17.2 表中所有能力。— P8 (#177)
- [x] **17.2-02** Mobile / Native XR：§17.2 表中所有能力。— P8 (#177)。未在真机验证；APK 内随包内容见 10B-05（#191，Quest 2）
- [x] **17.2-03** WebGL：基础数据模型、基础查询、Reactive DataView 在本地运行；异步任务用协作式调度或远程执行；浏览器持久化；HTTP 受浏览器策略约束，原始协议经 Gateway；重型算法用 WASM、分帧或远程；GPU 取决于 Web 图形能力。— P8（无线程协作调度、浏览器存储、UnityWebRequest、经网关；WASM 经执行器接入） (#177)
- [x] **17.2-04** 执行选择考虑平台、算法能力、资源预算（`MemoryBudgetMB`）、远程执行许可（`AllowRemoteExecution`）。— P4 (#173)
- [x] **17.2-06** `ExecutionOptions` 支持 `PreferredBackend`（含 Auto）、`MemoryBudgetMB`、`AllowRemoteExecution`，§17.2 示例可运行。— P4 (#173)
- [x] **17.2-05** 无合适后端时返回 `CapabilityNotSupported`；不静默换算法、不自动把本地数据发到远端、不崩溃。— P2 (#171)
- [x] **17.3-01** Core 可在 .NET Server、命令行工具、测试、独立计算服务中运行。— P0 (#169)
- [x] **17.3-02** UnityEngine 依赖只存在于 Integration 层。— P0 (#169)

## 18. 资源与性能

- [x] **18-01** Lazy Loading。— P1 (#170)
- [x] **18-02** 列式批量访问，避免逐行装箱。— P9：引擎内部按 4,096 行类型化列块执行，结果与逐行参考引擎逐值一致 (#183, #184)
- [x] **18-03** 分块读取与计算。— P9：扫描、过滤、聚合、连接、排序按块消费输入；超出 MemoryBudgetMB 时溢写到磁盘 (#183)
- [x] **18-04** 流式交付结果。— P2 (#171)
- [x] **18-05** 内存预算（Dataset、缓存、任务）。— P3 (#172)
- [x] **18-06** 缓存管理：TTL、LRU、版本失效、显式释放。— P3 (#172)
- [x] **18-07** Query Pushdown。— P2〔旧 #139 已完成〕 (#171)
- [x] **18-08** 异步执行，不长时间阻塞主线程；I/O 操作均有异步版本。— P2〔旧 #11〕（ProjectExchange.SaveAsync/OpenAsync/PackAsync/UnpackAsync、ExecuteAsync、RegisterAsync、SyncAsync） (#177)
- [x] **18-09** 协作式调度（无线程平台）。— P3 (#172)
- [x] **18-10** 取消。— P2 (#171)
- [x] **18-11** 等价查询共享计算。— P3 (#172)
- [x] **18-12** Out-of-core（后端支持时）。— P6 (#175)
- [x] **18-13** 显式采样与近似计算。— P7 (#176)
- [x] **18-14** Scene、Session、Context 结束时释放资源。— P1/P4 (#173)
- [x] **18-15** Arrow 作为交换与批量计算表示，不强制可变数据以 Arrow 存储。— P2 (#171)
- [x] **18-16** 支持的平台上计算与渲染分离；受限平台用协作式调度或外部执行。— P3 (#172)
- [x] **18-17** 每帧主线程结果应用时间预算可配置（如 2 ms）。— P3 (#172)

## 19. 安全与治理

- [x] **19-01** Authentication：对接应用或外部身份。— P8 (#177)
- [x] **19-02** Authorization：数据集、操作、字段、工作区级访问控制（`IPolicyProvider`）。— P8 (#177)
- [x] **19-03** 外部数据源默认只读。— P6 (#175)
- [x] **19-04** 写回需显式命令并通过权限验证。— P8 (#177)
- [x] **19-05** 凭据安全存储（`ICredentialStore`）。— P6（凭据经 ICredentialStore 按键引用，不进入目录/工程；平台安全存储由宿主提供） (#175)
- [x] **19-06** 敏感字段：标记、遮蔽、受控导出；异常信息不泄露敏感数据。— P8〔旧 #25〕 (#177)
- [x] **19-07** 远程执行策略：声明数据是否允许发送到远程计算。— P4 (#173)
- [x] **19-08** 审计日志。— P8 (#177)
- [x] **19-09** 算子权限：限制有副作用或外部访问的算子。— P8 (#177)
- [x] **19-10** 查询安全：参数化、结果限制、超时、扫描限制；原始 SQL 默认不开放。— P2〔旧 #23、#55〕 (#171)
- [x] **19-11** 文档明确：客户端不是远程数据的最终信任边界，服务端须独立鉴权。— P8（Architecture.md §6） (#177)
- [x] **19-12** 文档明确：同进程第三方算子没有安全沙箱，不受信任的计算须隔离执行。— P8（Architecture.md §6） (#177)
- [x] **19-13** 提供进程外或远程的隔离执行 Provider；策略可要求未受信任的算子只能经该 Provider 执行。— P8 (#177)
- [x] **19-14** 远程 Provider 与 HTTP Gateway 把调用方身份传给服务端，服务端拒绝时如实上报权限错误；客户端策略检查不作为共享数据的唯一保护（须有测试）。— P8 (#177)

## 20. 扩展生态

每个扩展点须能声明名称、版本、输入输出 Schema、依赖、能力和平台支持，并可被 Registry 发现。第三方实现不修改 Core。

- [x] **20-01** `IDataConnector` — P6 (#175)
- [x] **20-02** `IDataModelProvider` — P7 (#176)
- [x] **20-03** `IDataTypeProvider` — P1 (#170)
- [x] **20-04** `IDataOperator` — P4 (#173)
- [x] **20-05** `IQueryOperator` — P2 (#171)
- [x] **20-06** `IExecutionProvider` — P2 (#171)
- [x] **20-07** `IStorageProvider` — P1 (#170)
- [x] **20-08** `IDataFormatProvider` — P6 (#175)
- [x] **20-09** `IDataProfiler` — P7 (#176)
- [x] **20-10** `IDataValidator` — P7 (#176)
- [x] **20-11** `IDataBindingAdapter` — P4 (#173)
- [x] **20-12** `ISyncProvider` — P8 (#177)
- [x] **20-13** `IPolicyProvider` — P8 (#177)
- [x] **20-14** `IDataTransport` — P6 (#175)
- [x] **20-15** 统一 Registry：扩展的发现与元数据。— P1 机制，各阶段注册 (#170)
- [x] **20-16** 内置示例数据集通过同一 Registry 机制扩展。— P4 (#173)

## 21. 包架构

- [x] **21-01** 逻辑模块按 §21 全部列出（Core；Models；Catalog、Metadata、Profiling、Validation、Provenance；Query；Computation；Reactive；Interaction；Streaming、Workspace、Session、Project、Versioning、Synchronization、Security；Providers；Platform；Unity；Integration；Editor；Tests）。依赖方向：Editor、Unity、Integration → Runtime → Core Contracts ← Providers ← Platform。— P0 起逐步落实（Architecture.md §4） (#177)
- [x] **21-02** 约束：Core 不依赖 UnityEngine、LiteDB、AI SDK。— P0 (#169)
- [x] **21-03** 约束：Provider 实现 Core 契约。— P1/P2（存储契约测试 ×4、LayeringTests） (#177)
- [x] **21-04** 约束：上层功能统一通过 DataCore Runtime 访问。— P3/P4 (#173)

## 22. 开发体验

- [x] **22-01** §22 城市交通示例可以按示意写法运行（可用模拟连接器）。— P6 (#175)
- [x] **22-02** §22 应用场景表中的每个场景至少有一个示例或集成测试覆盖其所需能力。— P8 (#177)

## 23. 现有差距

§23 中每一行差距都已由上面的条目覆盖：Row Index → 5.4-01；Edge ID → 5.4-02；静态事件 → 8-02；`PersistDataset` → 11-05。

## P9 收尾（规格缺口）

P8 之后对照规格复核，以下各项只做到了"有接口、可接入"，没有内置实现或没有实测。每组一个 PR（A 组拆成四个），
沿用原流程：PR 写条目与测试对照，独立 agent 审查，CI 通过后合并。

顺序与并行：A1 先行；B、C、E1 与 A 并行（互不改同一文件）；E2 等 A2（要用列块）；D 最后（要真实 WebGL 构建）。

### A. 列式与分块执行（18-02、18-03）

现状：`PhysicalNode.Produce` 逐行产出 `object[]`；`ColumnBatch` 只在结果出口把行转成列。
做法：引擎内部改为按块（默认 4,096 行）传递类型化列，行接口保留为适配层，算子可以逐个迁移；
旧的逐行引擎保留为参考实现，用于差分测试。

- [x] **9A-01** 内部列块 `Chunk`：按 `DataType` 选择的类型化数组（`long[]`、`double[]`、`decimal[]`、`bool[]`、 (#183)
  `string[]`、时间类型，其余用 `object[]`）+ 空值位图 + 选择向量；块与行互转的适配器。
- [x] **9A-02** `PhysicalNode.ProduceChunks`；未迁移的算子经适配器工作，EXPLAIN 标出每个算子是行式还是列式。 (#183)
- [x] **9A-03** 表达式向量化：比较、算术、逻辑、`IN`、`IS NULL`、`CAST` 在原生类型列上整块求值； (#183)
  函数、`CASE` 等回退为逐行求值。Null、decimal 精度、溢出语义与逐行引擎一致。
- [x] **9A-04** 列式扫描：内存表按数据集版本缓存列段（版本变化即失效，计入 `MemoryBudget`）； (#183)
  Parquet、Arrow IPC 直接产出列块，不经行。
- [x] **9A-05** 列式算子：Filter、Project、Limit/Skip、Distinct、哈希聚合（Sum、Count、Min、Max、Mean、Variance 的 (#183)
  类型化累加器）、哈希连接（构建侧、探测侧按块）、排序（列上排索引）。窗口、透视、图算子保留适配器，并在 EXPLAIN 中注明。
- [x] **9A-06** 分块计算：聚合、连接构建、排序按块消费输入，不把整个输入物化为行；超出 `MemoryBudget` 时， (#183)
  有 `IFileSystem` 的平台溢写到临时文件，没有的平台抛 `CapabilityNotSupported`（不静默超内存）。
- [x] **9A-07** `QueryStream.ColumnBatches()` 直接交出引擎的列块（零拷贝或一次拷贝），不再由行重建。 (#183)
- [x] **9A-08** 正确性：现有全部查询测试在列式与逐行两种模式下都跑；新增随机差分测试（随机数据含 null、decimal、 (#183)
  混合类型 + 随机计划），两种引擎结果逐值一致。
- [x] **9A-09** 性能基准（写入 `ResourceBenchmarks`，断言比例而非绝对值）：500 万行过滤 + 聚合比逐行引擎快 ≥3 倍； (#183, #184)
  每行托管分配接近 0（`GC.GetAllocatedBytesForCurrentThread`）；超出预算的排序和聚合峰值内存有界。
- [x] **9A-10** IL2CPP/WebGL：不用 `unsafe`、运行时代码生成、`System.Numerics.Vector`；Core 的 IL 规则检查通过。 (#183)

PR 拆分：A1 = 01、02、03、Filter/Project/Limit；A2 = 05 其余算子；A3 = 04、06、07；A4 = 08、09、10 与文档。

### B. 真实数据库（6-12）

现状：`SqlConnector(Func<DbConnection>, SqlDialect)` 只对 SQLite 实测过。
做法：驱动不随包分发（Npgsql 等大量使用反射，在 IL2CPP 下不可靠，许可证和体积也不适合内置），由应用自带；
DataCore 保证方言和行为正确，移动端和 WebGL 经 Gateway 访问。驱动只作为测试项目的 NuGet 依赖。

- [x] **9B-01** CI 增加服务容器：PostgreSQL 16、MySQL 8、SQL Server 2022。连接串通过环境变量提供； (#181)
  本地没有时测试标记为跳过，并在输出中注明原因。
- [x] **9B-02** 发现：表、列、主键、外键经各库的 `information_schema`/系统视图读取，映射到 `Schema`。 (#181)
- [x] **9B-03** 类型往返：每种 `DataType`（decimal 精度、带时区 timestamp、UUID、bool、binary、JSON、CJK 文本） (#181)
  写入再读出，值一致；不支持的类型给出明确错误。
- [x] **9B-04** 下推一致性：同一组查询语料在 Import（托管引擎）和 Reference（下推到数据库）两种模式下结果一致； (#181)
  分页语法按方言（`LIMIT/OFFSET`、`OFFSET … FETCH`、`TOP`）。
- [x] **9B-05** 安全：值一律参数化，标识符按方言引用；注入语料测试。 (#181)
- [x] **9B-06** 写回（Synchronization 模式）：事务、版本冲突、部分失败回滚，三个数据库各测一遍。 (#181)
- [x] **9B-07** 取消与超时传给驱动（`DbCommand.Cancel`、`CommandTimeout`）。 (#181)
- [x] **9B-08** 文档：各平台用哪个驱动、IL2CPP 注意事项、何时改用 Gateway。图数据库维持经 Gateway 接入， (#181)
  文档写明理由。

### C. MQTT 与 OPC UA（6-13）

现状：只有进程内的 MQTT 风格 broker；`IDataTransport` 可以接外部客户端，但包里没有。

MQTT 自己实现，不引第三方库：协议小，自写的客户端可以同时跑在 TCP 和 WebSocket 上，包括 WebGL。

- [x] **9C-01** MQTT 3.1.1 编解码放在 Core（纯字节，无网络）：CONNECT（用户名、密码、遗嘱）、PUBLISH、 (#180)
  QoS 0/1、SUBSCRIBE（`+`/`#` 通配）、UNSUBSCRIBE、PING；按规范字节构造的单元测试。
- [x] **9C-02** 客户端：保活、断线重连并自动重新订阅（持久会话）、QoS 1 重发与去重； (#180)
  凭据从 `ICredentialStore` 读取。
- [x] **9C-03** 传输：TCP + TLS（Runtime 程序集）；WebSocket（桌面用 `ClientWebSocket`；WebGL 新增 jslib， (#180)
  这个 WebSocket jslib 也让现有的 WebSocket 数据源能在 WebGL 上使用）。
- [x] **9C-04** 与流对接：主题映射到 `DataStream`，JSON 负载映射为行（事件时间字段、键），可选写回（发布）； (#180)
  受 `Overflow` 策略约束。
- [x] **9C-05** 集成测试：CI 中跑 Eclipse Mosquitto（TCP 和 WebSocket 端口）：订阅、通配、QoS 1、 (#180)
  断开 broker 后恢复、认证失败如实报 `access_denied`。

OPC UA 协议栈过大（安全策略、证书、二进制编码），不自写：

- [x] **9C-06** OPC UA 经 Gateway 接入：文档给出服务端桥接做法（任意 OPC UA 客户端把节点映射为 Gateway 数据集和流）， (#180)
  客户端只用现有 `GatewayConnector` 与流接口；测试用一个模拟的 Gateway 数据源证明浏览、订阅、写入走通。
- [~] **9C-07** 包内 OPC UA 客户端（基于 OPC Foundation 协议栈的可选程序集）。暂缓：该协议栈对非会员是 GPL-2.0，
  负责人未确认可接受；确认后按"浏览→Discover、监控项→DataStream、历史→时间序列、写节点受写回权限约束，
  CI 对 `opc-plc` 容器测试"实施。

### D. WebGL 上的重型计算（17.2-03）

事实：WebGL 中 C# 本身已经由 IL2CPP 编译成 WASM，但只有单线程，托管代码无法放进 Web Worker。
所以缺口不是"WASM"本身，而是重计算不能卡住主线程。做法分两步：

- [x] **9D-01** 内置的重型算子（PageRank、社区发现、k-means、回归、单纯形、重采样等）改为可分片执行：
  按帧预算让出，进度和取消照常可用；在没有线程的调度器下测试每帧耗时不超过预算。  (#186)
- [x] **9D-02** `WebWorkerExecutor`（实现 `IOperatorExecutor`）：输入输出走 Arrow IPC，
  在 Web Worker 中运行以 JS/WASM 实现的算子；Unity 程序集 + jslib。 (#186)
- [x] **9D-03** 首个真实 Worker 后端：DuckDB-Wasm 作为 WebGL 上的可选查询执行 Provider
  （IR → DuckDB SQL，复用 `SqlDialect`；数据以 Arrow 交换）；与托管引擎跑同一组查询语料，结果一致。 (#186；语义不一致的计划（文本排序、length/upper/lower、含 `_` 的 LIKE、浮点取模、整数与浮点比较）拒绝下推，留在托管引擎)
- [x] **9D-04** 实测：本机用 Unity 6000.4 批处理构建 WebGL 测试场景，在无头 Chrome（Playwright）中运行，
  记录 9D-01 的每帧耗时和 9D-03 的结果一致性；脚本放入 `Tools~`。CI 中的 Unity 构建需要 Unity 许可证密钥，
  暂不进 CI，PR 中附本机运行输出。 (#186；审查修复后未重跑浏览器冒烟)

### E. ECS（14.3-13）

- [x] **9E-01** 可选程序集 `AroAro.DataCore.Entities`：`defineConstraints` + `versionDefines` 依赖 (#182)
  `com.unity.entities`，未安装时不编译，主包不加依赖。
- [x] **9E-02** DataView → 实体：字段映射到 `IComponentData` 字段；稳定 ID 对应 Entity； (#182)
  变更只更新受影响的实体（依据 ChangeSet 差异），批量写入经 `EntityCommandBuffer` 或从列块直接拷贝（依赖 A 组）。
- [x] **9E-03** 反向：带选择标记组件的实体 ↔ `DataSelection`。 (#182)
- [x] **9E-04** 测试：`unity-test.sh` 增加带 Entities 包的宿主工程变体；10 万行初次同步与 1% 增量更新的耗时， (#182)
  以及未安装 Entities 包时主包仍能编译。

### F. 清单整理

- [x] **9F-01** 清理已过时的"部分"标注：逐条核对，已补全的删去，仍不完整的改回 `- [ ]` 并归入 P9。 (#185)


## P10 开发体验（随包数据与运行时数据）

设计与推导见 `DX.md`（开发故事 → UI/UX → 能力 K1–K14）。原则：重点是能力，不规定工作流程；每个编辑器界面都只是能力的一个调用方。负责人已按 DX.md §7 的建议确定 D1–D10。
顺序：A 先行；B → C → D；E、F 依赖 B；G、H 可独立进行。

### A. 编辑器与项目格式修复（E2–E7、E10、E11）

- [x] **10A-01** `DataDefinitions.Apply` 先查 `context.Connectors`，再查静态工厂；Connection Manager 列出 `context.Connectors.Names`。
  验收：无头测试，带 `messages` 连接的 definitions 不传工厂即可 Apply；EditMode 测试，表单列出所有已注册连接器。 — P10 (#190)
- [x] **10A-02** `ConnectorDescriptor.Options`（`ConnectorOptionDescriptor`）覆盖所有内置连接器；Connections 表单按描述生成，去掉 `path` 预填。
  验收：无头一致性测试，描述的键集合等于连接器源码中实际读取的 `Options["…"]` 键集合。 — P10 (#190)
- [x] **10A-03** Studio 中所有连接操作改为异步并显示进度，主线程上不再出现 `GetResult()`。
  验收：EditMode `[UnityTest]`：在只能于主线程完成的假传输上执行 Test，10 秒内完成，编辑器不阻塞。 — P10 (#190)
- [x] **10A-04** DataProject 保存并恢复连接（格式 v2 + v1 迁移）；`Open(..., out problems)`。
  验收：无头测试，带 http 和 file 源的项目往返后能查询，文件中不含密钥，v1 夹具能打开。 — P10 (#190)
- [x] **10A-05** `ProjectSaveOptions`（Deterministic、子集、可选的 lineage/workspaces）；`Pack(context, name, options)`。
  验收：同一上下文确定性保存两次，所有文件逐字节相同；打开后再保存也不产生 diff。 — P10 (#190)
- [x] **10A-06** `EditorDataContexts`：scratch、项目、存储文件三类上下文在域重载后恢复。
  验收：EditMode `[UnityTest]`，`RequestScriptReload` 之后，上下文的数据集和视图都在。 — P10 (#190)
- [x] **10A-07** `EditorCredentialStore`（EditorPrefs + 项目哈希）、`EnvironmentCredentialStore`。
  验收：重载后能取回密钥；扫描 `Assets/` 和 `ProjectSettings/`，不含测试密钥。 — P10 (#190)
- [x] **10A-08** 示例 CSV 移到 `Samples~`，`CaliforniaHousingDataset` 改为按需加载。
  验收：空工程 Standalone 构建的 `BuildReport` 中不出现该文件。 — P10 (#190)

### B. 挂载与随包读取（K1–K3）

- [x] **10B-01** `MountedFileSystem`、`ReadOnlyFileSystem`、`DataLocation`；`FileConnector` 支持 `root: shipped:/…`，`Requires` 按 root 计算。
  验收：无头测试，读取挂载内容、只读、`..` 和绝对路径逃逸被拒；WebGL 能力下 file 源读 `shipped:` 时 Validator 不报错。 — P10 (#191)
- [x] **10B-02** `ContentManifest`（Build/Verify/JSON）。验收：无头测试，篡改一个字节后 `Verify` 报告该文件。 — P10 (#191)
- [x] **10B-03** `ShippedContent.MountAsync`，支持 Direct/Memory/PersistentCache 和编辑器内模拟。
  验收：PlayMode 测试，在模拟的 Android 和 WebGL 路径下读取随包 Parquet 并执行查询；PersistentCache 第二次启动不再复制（按哈希判断）。 — P10 (#191)
- [x] **10B-04** `UnityHostBootstrap` 安装 `MountedFileSystem`；`TextAssetFileSystem`。验收：PlayMode 测试。 — P10 (#191)
- [x] **10B-05** 实测：WebGL 冒烟读取随包内容；Android 冒烟脚本 `Tools~/android-smoke.sh`（真机手动运行，PR 附输出）。 — P10 (#191)。Quest 2 实测在评审修复之前运行；修复后 WebGL/Android 冒烟未重跑

### C. 种子（K4）

- [x] **10C-01** `ContentSource`、`DataSeed.ApplyAsync`，支持 IfMissing 和 Replace；种子记录保存在 `_datacore_seed`。
  验收：无头测试，LiteDB 上下文“重启”后指纹不变则不重复写入。 — P10 (#192)
- [x] **10C-02** `UpgradeMerge`：以上一版种子为基线做三方字段级合并，复用 `MergeOptions`。
  验收：无头测试，同一记录上用户改 A 字段、新种子改 B 字段，自动合并；双方都改同一字段时按 `ConflictPolicy` 处理并报告。 — P10 (#192)
- [x] **10C-03** 种子之间的 schema 变化经 `SchemaDesign.MigrationTo` 迁移，迁移结果写入报告。
  验收：无头测试，新增和转换字段后数据保留。 — P10 (#192)

### D. 组件与内容计划（K7）

- [x] **10D-01** `DataContentPlan`（JSON、RunAsync）。验收：无头测试，计划往返；执行顺序为 definitions → 种子。 — P10 (#195)
- [x] **10D-02** `DataContextBehaviour`：`storage` Auto、`content`、`Ready`/`onReady`、`ReloadContentAsync`。
  验收：PlayMode 测试，组件内容就绪后绑定显示数据；模拟 WebGL 能力时 Auto 选中 Browser 存储；Reload 后视图刷新。 — P10 (#195)。Auto 只有在设置了存储文件时才在 WebGL 上选 Browser，未设置时仍为内存（保持旧场景行为）
- [x] **10D-03** `DataContextBehaviour` 自定义 Inspector（内容状态、当前目标的校验结果、Open in Studio）。
  验收：EditMode 测试，Inspector 绘制无异常；Open in Studio 后 Studio 中的数据集与计划一致。 — P10 (#195)

### E. 导入器与数据资产（K5、K6）

- [x] **10E-01** `DataFileProbe`。验收：无头测试，每种内置格式的夹具都返回正确的 schema 和样本。 — P10 (#193)
- [x] **10E-02** `DataFileImporter` + `DataAsset`（主扩展名 + 可选覆盖 csv/tsv/json/xlsx）。
  验收：EditMode 测试，导入夹具后 schema 和设置正确；开关覆盖不影响其他 `.csv`；重新导入后设置保留。 — P10 (#193)
- [x] **10E-03** Data Inspector 的编辑支持 Undo，并可写回来源 `DataAsset` 的文件。
  验收：EditMode 测试，编辑 → 写回 → 重新导入后值一致；Undo 恢复原值。 — P10 (#193)。Undo 历史不跨域重载

### F. 校验与构建（K8、K9）

- [x] **10F-01** `ContentValidator`（位置、预算、格式、连接器、密钥、敏感字段、schema 兼容）。
  验收：无头测试，每条规则各有一份正例和反例。 — P10 (#194)。AWS 密钥规则没有提交的夹具（GitHub push protection 拦截假密钥），规则本身在代码中
- [x] **10F-02** Studio Platform 标签页与组件 Inspector 合并显示上下文问题和内容问题。验收：EditMode 测试。 — P10 (#194)
- [x] **10F-03** `DataContentBuild.Prepare/Cleanup`、构建钩子（没有内容时什么都不做）、`DataContentSettings`。
  验收：EditMode 测试直接调用 Prepare，检查放置的文件和清单；校验级别为 Error 时抛 `BuildFailedException`；空工程构建时间不变（钩子不做事）。 — P10 (#194)。D1 的小内容 TextAsset 放置只对 DataAsset 自动（≤1 MB 内嵌），`shipped:/` 内容总是进 StreamingAssets
- [x] **10F-04** `DataContentCli`（validate、pack、snapshot、prepare）。验收：`Tools~/unity-test.sh` 宿主中 batchmode 运行，返回码正确。 — P10 (#194)

### G. 快照、离线回退与内容更新（K10、K14）

- [x] **10G-01** `SourceSnapshot.CaptureAsync`。验收：无头测试，快照可以用 FileConnector 读回，结果与源相同。 — P10 (#189)
- [x] **10G-02** `SourceOptions.Fallback`、`PersistentCache`，状态 `ServingFallback`。
  验收：无头测试，用假传输模拟断开、恢复，检查数据时间和状态事件。 — P10 (#189)
- [x] **10G-03** `ContentUpdater.CheckAsync/ApplyAsync`。验收：无头测试，哈希不符时拒绝；应用后记录内容版本。 — P10 (#189)

### H. 文档

- [x] **10H-01** Wiki 新增《随包数据与运行时数据》，写入 §4.x 的两条工作流，并修正 `Usage-Guides.md:532`。
  验收：`WikiSnippetTests` 编译并运行其中的代码片段。 — P10 (#196)

### 后续（DX.md 中提到、未列入 P10 验收的项）

不影响 P10 的完成判定；能力都已在 API 或 CLI 中提供，以下只是额外的调用方或平台补全。

- [ ] Studio Project 标签页：Pack `.dcpack`、Snapshot source、Apply as seed、清单/构建预览（目前只有 CLI 提供 pack 与 snapshot）
- [ ] `Assets/Create/DataCore/Definitions`、`Assets/DataCore/Pack Folder` 菜单；Studio 上下文栏直接打开组件计划或 `.dcpack`
- [ ] `DataFileImporter` 导入 `.dcpack`
- [ ] WebGL：`SourceOptions.PersistentCache` 与 `ContentUpdater` 的暂存目录改用浏览器存储（目前前者跳过并警告，后者需显式设置 `ContentUpdateOptions.FileSystem`）
- [ ] `DataContentBuildOptions` 的 CSV→Parquet 转换
- [ ] 小内容的 TextAsset 放置对 `shipped:/` 内容也自动进行（目前只对 DataAsset）
- [x] `UnityHostBootstrap.InstallHost()` 重新安装平台时保留已有的 `shipped:` 等挂载（`MountedFileSystem.WithDefault` 共享挂载表；编辑器 Play 模式钩子不再替换应用自设的凭据存储）— #198


## 24. 最终验收（§24）

每项在对应阶段出口时验收，以集成测试或演示场景为证据。

- [x] **24-01** 独立数据环境：多个隔离 DataContext（含事件隔离，取代静态 `DataCoreEventManager`）。— P1 (#170)
- [x] **24-02** 异构数据与跨模型关联。— P7 (#176)
- [x] **24-03** 本地与远程数据源跑同一查询。— P6 (#175)
- [x] **24-04** 可移植查询：序列化、保存、加载、验证、重新执行。— P2 (#171)
- [x] **24-05** 数据、参数、选择三类变化都能自动更新依赖视图，且旧结果不覆盖新结果。— P3 (#172)
- [x] **24-06** 基于稳定身份的跨视图联动（图表、表格、场景）。— P4 (#173)
- [x] **24-07** 实时数据：持续接收、断线恢复、受控预算。— P6 (#175)
- [x] **24-08** 可创建、修改、保存、比较多个 Workspace，不污染原始数据。— P5 (#174)
- [x] **24-09** 第三方多输入输出算法在 Dataflow 中组合。— P4 (#173)
- [x] **24-10** 计算成果能说明其数据版本、参数、计算方法与来源。— P5 (#174)
- [x] **24-11** 人与 Agent 共享同一数据契约。— P4 (#173)
- [x] **24-12** DataProject 跨平台保存、恢复、交换。— P8 (#177)。连接不往返，依赖 10A-04；已由 #190 补全
- [x] **24-13** 跨平台 API 一致，不支持的能力有明确诊断。— P8 (#177)
- [x] **24-14** 写回、远程计算、敏感数据受显式政策约束。— P8 (#177)
- [x] **24-15** 大型查询、持续流、频繁操作下内存与主线程可控（有基准测试）。— P8（ResourceBenchmarks） (#177)
- [x] **24-16** 第三方不改 Core 即可接入连接器、存储、计算、绑定组件。— P8（OpenEcosystemTests） (#177)

## 25. 职责边界

以下不作为 DataCore 的职责或依赖。PR 若把它们引入 Core 或设为强制依赖应被拒绝；可选的示例与适配器除外。每阶段出口时核对。

- [x] **25-01** 不拥有：所有底层数据库的实现（Architecture.md §7） (#177)
- [x] **25-02** 不拥有：所有计算算法的实现（Architecture.md §7） (#177)
- [x] **25-03** 不拥有：整个应用的状态管理（Architecture.md §7） (#177)
- [x] **25-04** 不拥有：具体输入设备的控制（Architecture.md §7） (#177)
- [x] **25-05** 不拥有：图表、地图和 3D 渲染引擎（Architecture.md §7） (#177)
- [x] **25-06** 不拥有：具体领域的物理仿真（Architecture.md §7） (#177)
- [x] **25-07** 不拥有：LLM 和 Agent Framework（Architecture.md §7） (#177)
- [x] **25-08** 不拥有：强制绑定的云服务（Architecture.md §7） (#177)
- [x] **25-09** 不拥有：完整企业 IAM 系统（Architecture.md §7） (#177)
- [x] **25-10** 不拥有：所有行业本体和业务知识（Architecture.md §7） (#177)

---

## 旧 Issue 归并记录

2026-12-06 所有旧 issue 已关闭，仍然成立的内容并入上表。

| 旧 Issue | 内容 | 并入条目 |
| --- | --- | --- |
| #2 | LiteDB 在 Android/Quest 上 Shared 模式失败 | 12.1-03 |
| #8 | 非 LiteDB 存储的 `DatabasePath` 静默返回 null | 12-02 |
| #11 | I/O 操作缺异步版本 | 18-08 |
| #22 | `RawResult` 暴露 `BsonValue` | 0-04 |
| #23 #54 #55 | `ExecuteRaw` 任意 SQL、无防护、接口职责混杂 | 7.2-19、19-10 |
| #31 | 不支持多重边 | 5.4-02 |
| #79 | 测试依赖场景对象 | 0-02 |
| #80 | `ImportFromCsv` 静默覆盖 | 6-25 |
| #106 | 查询与转换缺 `CancellationToken` | 7.2-16 |
| #135 | 边类型字段 | 5.4-03 |
| #139 | Predicate Pushdown | 已在 0.6 完成；18-07 |
| #140 #145 #146 | 索引被查询使用、Schema 声明索引 | 5.3-16 |
| #141 | Keyset 分页 | 7.1-02 |
| #147 | Schema 迁移与版本 | 5.3-12、5.3-14 |
| #148 | ChangeTracker | 10-03 |
| #149 #150 | Observable、Computed Values | 8.3-05 |
| #151 | DFS 遍历 | 7.1-12 |
| #166 | 存量 issue 总览 | 由本表取代 |
| #18 #19 #24 #25 #27 #29 #30 #32 #33 | 已标记关闭但修复只在未合并的 PR #165 里 | 6-26、16-04、16-19、19-06、16-01、12.2-06、7.1-12、12.2-03、16-19 |

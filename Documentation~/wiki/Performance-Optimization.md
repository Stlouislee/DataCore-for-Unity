# Performance

## Measured

From `DataCore.Tests~/Benchmarks/ResourceBenchmarks.cs`. Numbers vary by machine; the tests assert the
shape (bounded, flat), not exact times.

| Workload | Result |
| --- | --- |
| Stream a filtered 5,000,000-row query in batches of 4,096 | ~1 s; peak managed memory about +7 MB |
| Aggregate 5,000,000 rows into 7 groups | ~1 s; about +0.2 MB retained |
| 100,000 stream events in 40 batches, 20,000-row retention | Cost per batch flat (does not grow with history); state stays at 20,000 rows |
| 2,000 main-thread callbacks with a 4 ms frame budget | Spread over ~350 frames; p95 frame ~4.8 ms |
| 300 rapid selection changes on a 50,000-row view | ~11 ms in total; 1 recompute (lazy, coalesced) |
| 1,000,000-row filter + group-by, columnar vs row-by-row | ~50 ms vs ~210 ms; ~2 MB vs ~141 MB allocated |
| 5,000,000 rows from a columnar source, filter + group-by | ~4× faster than row by row |
| Sorting 500,000 rows with `MemoryBudgetMB = 16` | Peak ~19 MB (in memory: ~76 MB); same order |

## Columnar execution

Queries run on column chunks (4,096 rows, typed arrays) wherever the operators support it: scans,
filters, projections, aggregation, joins, sorts, distinct. Expressions are evaluated a chunk at a time,
and sums, counts, means, min and max add unboxed numbers. Results are identical to the row-by-row
reference engine (`QueryOptions.Columnar = false`), which CI also runs.

- **Repeated queries on unchanged data** reuse cached column vectors (`Queries.ColumnCacheBytes`, default
  256 MB). A write to the dataset invalidates them.
- **Bring columns, not rows.** A source that implements `IColumnarQuerySource` and returns
  `ColumnBatch.FromColumns(schema, n, arrays)` skips row building entirely. Parquet files are read that way.
- **Below a `LIMIT`** the pipeline runs row by row, so the query stops as early as before.
- `EXPLAIN` marks columnar operators (`[managed, columnar]`); `QueryProfile.Columnar` says the same.

## Bigger than memory

Set `QueryOptions.MemoryBudgetMB` and the operators that must hold their input (sort, group-by, the
build side of a hash join) stay within it by spilling to temporary files through the platform file
system, with the same results in the same order. On WebGL, which has no file system, going over the
budget fails with `capability_not_supported` instead of using more memory. Joins without an equality
condition can't be partitioned and fail the same way.

## Make queries cheap

- **Filter early.** Filters and limits are pushed into sources, such as SQL and the gateway, when they mean
  the same thing there. `Explain` shows what was pushed down.
- **Index fields** you filter on often (`Field.AsIndexed()`, `AsUnique()`). Equality lookups on keys and
  indexes don't scan the table.
- **Read what you need.** Use `Select(...)` and `Limit(...)`. `QueryOptions.MaxResultRows` (default
  1,000,000) and `MaxScannedRows` protect the app from runaway queries.
- **Stream instead of materializing** large results. `Queries.Stream(plan).Batches()` and
  `ColumnBatches()` give typed arrays you can copy into `NativeArray`s or GPU buffers without per-value
  boxing.
- **Find the slow operator** with `context.Queries.Diagnose(plan).Hotspots()`, or the Query Debugger.

## Keep views fast

- Views recompute **lazily** when read, and **once** per change wave. Appends to aggregates update
  **incrementally**.
- Use `context.Views.Batch()` around many writes or parameter changes.
- Use `RefreshPolicy.Every(interval)` or `Manual` for expensive views that don't need to follow every change.
- Watch `context.Diagnostics.Snapshot()` or the Runtime Monitor for views that recompute too often or
  hold large results. `ViewCollection.MemoryBudgetBytes` caps the result cache.

## Stay off the main thread

- `ExecuteAsync`, jobs and source refreshes run on the platform scheduler: background threads on desktop
  and mobile, cooperative slices on WebGL.
- Results go to Unity through the main-thread dispatcher. Per-frame work runs within
  `DataCoreFrameLoop.Budget`.
- Heavy operators can run on a remote or isolated executor (`IOperatorExecutor`). `ExecutionOptions`
  sets memory budgets, so a job that would not fit fails up front instead of exhausting memory.

## Heavy compute on WebGL

A WebGL player has one thread, so anything that runs in one go freezes the page for that long.

- The heavy built-in operators are sliced (see [Usage Guides](Usage-Guides.md#heavy-compute-on-webgl)):
  on WebGL their jobs take a few steps per frame. A frame's DataCore time is the budget plus at most
  one step; steps aim at a quarter of the budget. Raise `DataCoreFrameLoop.Budget` to finish sooner,
  lower it for smoother frames. `job.LongestSlice` tells you how well an operator keeps to it.
- Preparing a job (reading its inputs into memory) still happens on the frame that calls `Jobs.Run`.
  Very large inputs are cheaper as query inputs that filter and project first.
- Operators that you write in JavaScript or WebAssembly can run in Web Workers (`WebWorkerExecutor`):
  the main thread only copies the Arrow bytes. DuckDB-Wasm in a worker runs whole queries
  (`DuckDbExecutionProvider.QueryAsync`); each query sends copies of the tables it scans, so it pays
  off for heavy queries over moderate data, not for small lookups.
- Garbage collection pauses come on top of the budget. Fewer allocations in your own sliced operators
  help.
- `Tools~/webgl-smoke.sh` measures all of this in a real WebGL build in headless Chromium.

Measured with `Tools~/webgl-smoke.sh` (Unity 6000.4, WebGL release build, headless Chromium 145,
default 2 ms budget; the workloads of `DataCore.Tests~/Compute/SlicedWorkloads.cs`):

| Operator | In one go (main thread blocked) | Sliced: frames, DataCore time per frame p95 / max |
| --- | --- | --- |
| `pagerank` (1,500 nodes, 6,000 edges, 60 iterations) | 199 ms | 83 frames, 2.4 / 2.6 ms |
| `betweenness_centrality` (200 nodes) | 317 ms | 136 frames, 2.7 / 3.1 ms |
| `kmeans` (2,000 rows, k = 5) | 121 ms | 42 frames, 2.6 / 2.9 ms |
| `spatial_cluster` (700 points) | 2,336 ms | 983 frames, 2.5 / 3.2 ms |
| `nearest` (700 × 150) | 555 ms | 234 frames, 2.4 / 2.7 ms |

Each sliced result equals the one-go result in the same player. DuckDB-Wasm in a worker ran the
27-query conformance corpus with results equal to the managed engine; the first query (loading DuckDB
from the CDN) took about 2.5 s, later ones 45–90 ms, and frames stayed at 16–27 ms meanwhile.

## Streams

- Bound streams with `Retention` and `MaxRows`.
- Choose the `Overflow` policy that fits the data:
  - `CoalesceByKey` keeps only the latest state per key;
  - `Backpressure` makes producers wait;
  - `DropOldest` drops the oldest events.
- `PublishInterval` limits how often views see new events.

## Storage

- In-memory is fastest.
- File storage writes readable JSON/TSV generations on every commit, so batch your writes.
- LiteDB suits large local data.
- Remote storage makes a network round trip per commit.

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

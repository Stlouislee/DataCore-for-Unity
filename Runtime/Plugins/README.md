Precompiled dependencies live here. All of them ship with the package; none needs installing
separately.

Used directly by DataCore code:

- LiteDB.dll — the persistent backend, and the engine that filtering and grouping are pushed down
  into when the query can be shown to give the same answer as the in-memory reference.
- Microsoft.Data.Analysis.dll — the `DataFrame` type used by the tabular backend.

Present because the two above need them, and referenced by no DataCore code:

- Apache.Arrow.dll
- Microsoft.ML.DataView.dll
- System.Collections.Immutable.dll
- System.Runtime.CompilerServices.Unsafe.dll (6.0, netstandard2.0) — referenced by Apache.Arrow,
  Microsoft.Data.Analysis and System.Collections.Immutable. The editor's Mono finds a copy of its own,
  but the IL2CPP linker (WebGL, iOS, Android) does not: without it every IL2CPP build fails with
  "Failed to resolve assembly: System.Runtime.CompilerServices.Unsafe, Version=6.0.0.0".

The transitive three are listed rather than left unexplained because they read as dead weight and
get deleted. What follows is a `TypeLoadException` at runtime, not a compile error — so the deletion
looks harmless right up until the first query runs.

This file previously called Apache.Arrow "required in this repo" and Microsoft.ML.DataView optional
with "do not place in Runtime/Plugins". Both were backwards: Arrow is referenced by nothing, and
DataView is already here and needed.

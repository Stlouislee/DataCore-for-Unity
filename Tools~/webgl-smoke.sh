#!/bin/sh
# WebGL smoke run (CHECKLIST 9D-04, 10B-05): builds a throwaway Unity host project with this package and a
# scene that reads shipped content from StreamingAssets over HTTP and queries it (10B-05: ShippedContent,
# shipped:/ through the file connector), runs the sliced operators (9D-01, per-frame pump times) and the
# provider conformance corpus in DuckDB-Wasm inside a Web Worker (9D-02/03), serves the build locally and
# runs it in headless Chromium with Playwright, then checks the console output.
#
# usage: Tools~/webgl-smoke.sh [unity-version]
# needs:  a licensed Unity with WebGL support; python with playwright
#         (pip install playwright && python -m playwright install chromium);
#         network access for DuckDB-Wasm (DUCKDB_MODULE, default jsDelivr). Not run in CI (Unity licence).
# env:    DATACORE_WEBGL_HOST  host project folder (default: $TMPDIR/datacore-webgl-smoke; never share it with another Unity)
#         DUCKDB_MODULE        ES module URL of @duckdb/duckdb-wasm
#         SKIP_BUILD=1         reuse the last build
#         SMOKE_SKIP_SLICED=true  skip the sliced operators (faster when iterating)
#         SMOKE_SKIP_WORKER=true  skip the worker and DuckDB part (no network needed); shipped content always runs
set -e
VER=${1:-6000.4.0f1}
REPO=$(cd "$(dirname "$0")/.." && pwd -W 2>/dev/null || pwd)
HERE="$REPO/Tools~/webgl-smoke"
HOST=${DATACORE_WEBGL_HOST:-${TMPDIR:-/tmp}/datacore-webgl-smoke}
DUCKDB_MODULE=${DUCKDB_MODULE:-https://cdn.jsdelivr.net/npm/@duckdb/duckdb-wasm@1.32.0/+esm}
UNITY="/c/Program Files/Unity/Hub/Editor/$VER/Editor/Unity.exe"
[ -x "$UNITY" ] || UNITY="/Applications/Unity/Hub/Editor/$VER/Unity.app/Contents/MacOS/Unity"

if [ -z "$SKIP_BUILD" ]; then
  mkdir -p "$HOST/Assets/Smoke" "$HOST/Assets/Editor" "$HOST/Packages"
  cat > "$HOST/Packages/manifest.json" <<JSON
{ "dependencies": { "com.aroaro.datacore": "file:$REPO", "com.unity.modules.uielements": "1.0.0" } }
JSON
  # The sliced-operator workloads are the headless tests' own (same inputs, same fingerprints).
  cp "$REPO/DataCore.Tests~/Compute/SlicedWorkloads.cs" "$HOST/Assets/Smoke/SlicedWorkloads.cs"
  sed -e "s#@DUCKDB_MODULE@#$DUCKDB_MODULE#" -e "s#@SKIP_SLICED@#${SMOKE_SKIP_SLICED:-false}#" -e "s#@SKIP_WORKER@#${SMOKE_SKIP_WORKER:-false}#" "$HERE/WebGLSmoke.cs" > "$HOST/Assets/Smoke/WebGLSmoke.cs"
  cp "$HERE/SmokeBuild.cs" "$HERE/ShippedSmokeContent.cs" "$HOST/Assets/Editor/"
  rm -rf "$HOST/Build"
  echo "building WebGL in $HOST (log: $HOST/build.log)..."
  "$UNITY" -batchmode -nographics -quit -projectPath "$HOST" -buildTarget WebGL -executeMethod SmokeBuild.Build -logFile "$HOST/build.log" || true
  if [ ! -f "$HOST/Build/index.html" ]; then grep -E "error CS|SMOKE-BUILD|Error building|BuildFailedException" "$HOST/build.log" | sort -u | head -40; echo "build failed (see $HOST/build.log)"; exit 1; fi
  grep "SMOKE-BUILD" "$HOST/build.log" || true
fi

python "$HERE/run_browser.py" "$HOST/Build" "$HOST/smoke-console.log" "$REPO/DataCore.Tests~/Compute/SlicedOperatorTests.cs" "${SMOKE_TIMEOUT:-900}"

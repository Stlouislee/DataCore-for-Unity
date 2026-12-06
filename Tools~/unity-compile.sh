#!/bin/sh
# Compiles the package inside a throwaway Unity project and reports compiler errors.
# usage: Tools~/unity-compile.sh [unity-version]   (default 6000.4.0f1)
set -e
VER=${1:-6000.4.0f1}
REPO=$(cd "$(dirname "$0")/.." && pwd -W 2>/dev/null || pwd)
HOST=${TMPDIR:-/tmp}/datacore-unity-host
mkdir -p "$HOST/Assets" "$HOST/Packages"
cat > "$HOST/Packages/manifest.json" <<JSON
{ "dependencies": { "com.aroaro.datacore": "file:$REPO", "com.unity.test-framework": "1.4.5", "com.unity.modules.uielements": "1.0.0" },
  "testables": ["com.aroaro.datacore"] }
JSON
UNITY="/c/Program Files/Unity/Hub/Editor/$VER/Editor/Unity.exe"
"$UNITY" -batchmode -nographics -quit -projectPath "$HOST" -logFile "$HOST/compile.log" || true
if grep -q "error CS" "$HOST/compile.log"; then grep "error CS" "$HOST/compile.log" | sort -u; exit 1; fi
echo "Unity $VER: compiled without errors"

#!/bin/sh
# Runs the package's Unity tests (PlayMode by default) in a throwaway project and prints a summary.
# usage: Tools~/unity-test.sh [EditMode|PlayMode] [unity-version] [test-filter]
# env:   DATACORE_UNITY_HOST      host project dir (default $TMPDIR/datacore-unity-host); use your own when
#                                 several Unity runs may happen at once
#        DATACORE_UNITY_PACKAGES  extra host dependencies, space-separated name@version
#                                 (e.g. "com.unity.entities@1.5.0" on 6000.2, "com.unity.entities@6.4.0" on 6000.4,
#                                 to compile the optional ECS assembly)
set -e
PLATFORM=${1:-PlayMode}
VER=${2:-6000.4.0f1}
FILTER=${3:-AroAro.DataCore.Tests.UnityComponentTests|AroAro.DataCore.Tests.UnityPlatformTests|AroAro.DataCore.Tests.ShippedContentTests|AroAro.DataCore.Tests.StudioTests|AroAro.DataCore.Tests.EditorProjectTests|AroAro.DataCore.Tests.EditorProjectReviewTests|AroAro.DataCore.Tests.ContentBuildTests|AroAro.DataCore.Tests.ContentBuildReviewTests|AroAro.DataCore.Tests.ContentPlanComponentTests|AroAro.DataCore.Tests.ContentPlanEditorTests}
REPO=$(cd "$(dirname "$0")/.." && pwd -W 2>/dev/null || pwd)
HOST=${DATACORE_UNITY_HOST:-${TMPDIR:-/tmp}/datacore-unity-host}
mkdir -p "$HOST/Assets" "$HOST/Packages"
EXTRA=""
for p in $DATACORE_UNITY_PACKAGES; do EXTRA="$EXTRA, \"${p%@*}\": \"${p#*@}\""; done
cat > "$HOST/Packages/manifest.json" <<JSON
{ "dependencies": { "com.aroaro.datacore": "file:$REPO", "com.unity.test-framework": "1.4.5", "com.unity.modules.uielements": "1.0.0"$EXTRA },
  "testables": ["com.aroaro.datacore"] }
JSON
# a lock file from an earlier run with other packages would pin them; let Unity resolve afresh
rm -f "$HOST/Packages/packages-lock.json"
UNITY="/c/Program Files/Unity/Hub/Editor/$VER/Editor/Unity.exe"
RESULTS="$HOST/results-$PLATFORM.xml"
rm -f "$RESULTS"
"$UNITY" -batchmode -nographics -projectPath "$HOST" -runTests -testPlatform "$PLATFORM" \
  -testFilter "$FILTER" -testResults "$RESULTS" -logFile "$HOST/test.log" || true
if [ ! -f "$RESULTS" ]; then grep "error CS" "$HOST/test.log" | sort -u; echo "no test results (see $HOST/test.log)"; exit 1; fi
grep -o '<test-run [^>]*' "$RESULTS" | grep -o '\(total\|passed\|failed\|skipped\)="[0-9]*"' | tr '\n' ' '; echo
if grep -q 'result="Failed"' "$RESULTS"; then
  PYTHONIOENCODING=utf-8 python - "$RESULTS" <<'PY'
import sys, xml.etree.ElementTree as ET
for t in ET.parse(sys.argv[1]).iter('test-case'):
    if t.get('result') == 'Failed':
        m = t.find('failure/message'); s = t.find('failure/stack-trace')
        print('FAILED', t.get('fullname')); print('  ', (m.text or '').strip()[:800]); print('  ', (s.text or '').strip()[:600])
PY
  exit 1
fi

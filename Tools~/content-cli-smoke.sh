#!/bin/sh
# Runs DataContentCli in Unity batch mode in a host project and checks its exit codes (CHECKLIST 10F-04).
# usage: Tools~/content-cli-smoke.sh [unity-version]
# env:   DATACORE_UNITY_HOST  host project (default $TMPDIR/datacore-unity-host); it must reference the package,
#                             e.g. after one Tools~/unity-test.sh run with the same host
VER=${1:-6000.4.0f1}
HOST=${DATACORE_UNITY_HOST:-${TMPDIR:-/tmp}/datacore-unity-host}
UNITY="/c/Program Files/Unity/Hub/Editor/$VER/Editor/Unity.exe"
[ -f "$HOST/Packages/manifest.json" ] || { echo "no host project at $HOST (run Tools~/unity-test.sh first)"; exit 1; }
mkdir -p "$HOST/Assets/Data" "$HOST/cli"
printf 'id,name\n1,Oslo\n' > "$HOST/Assets/Data/smoke-cities.csv"
printf 'id,note\n1,ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij0123\n' > "$HOST/cli/leaky.csv"
printf '{"format":"datacore-content","version":1,"items":[{"location":"shipped:/smoke-cities.csv","source":"Assets/Data/smoke-cities.csv"}]}' > "$HOST/cli/good.json"
printf '{"format":"datacore-content","version":1,"items":[{"location":"shipped:/leaky.csv","source":"cli/leaky.csv"}]}' > "$HOST/cli/bad.json"
fail=0
run() { # expected-code name args...
  want=$1; what=$2; shift 2
  "$UNITY" -batchmode -nographics -projectPath "$HOST" -logFile "$HOST/cli/$what.log" -executeMethod AroAro.DataCore.Editor.DataContentCli.Run "$@"
  got=$?
  if [ "$got" = "$want" ]; then echo "ok   $what: exit $got"; else echo "FAIL $what: exit $got, expected $want (see $HOST/cli/$what.log)"; fail=1; fi
}
run 0 validate-good validate --target android --target webgl --content cli/good.json
run 1 validate-secret validate --target android --content cli/bad.json
run 2 usage frobnicate
run 0 prepare prepare --target webgl --content cli/good.json
if [ -f "$HOST/Assets/StreamingAssets/DataCore/manifest.json" ]; then echo "ok   manifest written"; else echo "FAIL no manifest"; fail=1; fi
run 0 cleanup cleanup
if [ -f "$HOST/Assets/StreamingAssets/DataCore/smoke-cities.csv" ]; then echo "FAIL placed file left"; fail=1; else echo "ok   placed file removed"; fi
rm -f "$HOST/Assets/Data/smoke-cities.csv" "$HOST/Assets/Data/smoke-cities.csv.meta"
exit $fail

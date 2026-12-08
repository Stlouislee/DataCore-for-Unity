#!/bin/sh
# Android smoke run (CHECKLIST 10B-05): builds a throwaway Unity host project with this package, shipped
# content in StreamingAssets/DataCore (a Parquet file, a CSV and manifest.json) and a scene that mounts it with
# ShippedContent (Auto = Memory, then PersistentCache twice) and queries it through the file connector
# (root shipped:/). Builds an APK (IL2CPP, ARM64), checks the content and manifest are inside it with the
# manifest's sizes and hashes, and — when a device is attached (adb devices) — installs it, starts it and
# checks the SMOKE lines in logcat. Not run in CI (Unity licence, device).
#
# usage: Tools~/android-smoke.sh [unity-version]
# needs:  a licensed Unity with Android support (its SDK, NDK and OpenJDK); python
# env:    DATACORE_ANDROID_HOST  host project folder (default: $TMPDIR/datacore-android-smoke; never share it with another Unity)
#         SKIP_BUILD=1           reuse the last APK
#         ANDROID_SERIAL         which device, when several are attached (read by adb)
#         KEEP_APP=1             leave the smoke app installed afterwards
#         SMOKE_TIMEOUT          seconds to wait for the app (default 180)
set -e
VER=${1:-6000.4.0f1}
REPO=$(cd "$(dirname "$0")/.." && pwd -W 2>/dev/null || pwd)
HERE="$REPO/Tools~/android-smoke"
HOST=${DATACORE_ANDROID_HOST:-${TMPDIR:-/tmp}/datacore-android-smoke}
UNITY="/c/Program Files/Unity/Hub/Editor/$VER/Editor/Unity.exe"
ADB="/c/Program Files/Unity/Hub/Editor/$VER/Editor/Data/PlaybackEngines/AndroidPlayer/SDK/platform-tools/adb.exe"
if [ ! -x "$UNITY" ]; then
  UNITY="/Applications/Unity/Hub/Editor/$VER/Unity.app/Contents/MacOS/Unity"
  ADB="/Applications/Unity/Hub/Editor/$VER/PlaybackEngines/AndroidPlayer/SDK/platform-tools/adb"
fi
command -v adb >/dev/null 2>&1 && [ ! -x "$ADB" ] && ADB=adb
APK="$HOST/Build/datacore-smoke.apk"
PACKAGE=com.aroaro.datacore.smoke

if [ -z "$SKIP_BUILD" ]; then
  mkdir -p "$HOST/Assets/Smoke" "$HOST/Assets/Editor" "$HOST/Packages"
  cat > "$HOST/Packages/manifest.json" <<JSON
{ "dependencies": { "com.aroaro.datacore": "file:$REPO", "com.unity.modules.uielements": "1.0.0" } }
JSON
  cp "$HERE/AndroidSmoke.cs" "$HOST/Assets/Smoke/AndroidSmoke.cs"
  cp "$HERE/AndroidSmokeBuild.cs" "$REPO/Tools~/webgl-smoke/ShippedSmokeContent.cs" "$HOST/Assets/Editor/"
  rm -rf "$HOST/Build"
  echo "building the APK in $HOST (log: $HOST/build.log)..."
  "$UNITY" -batchmode -nographics -quit -projectPath "$HOST" -buildTarget Android -executeMethod AndroidSmokeBuild.Build -logFile "$HOST/build.log" || true
  if [ ! -f "$APK" ]; then grep -E "error CS|SMOKE-BUILD|Error building|BuildFailedException|CommandInvokationFailure" "$HOST/build.log" | sort -u | head -40; echo "build failed (see $HOST/build.log)"; exit 1; fi
  grep "SMOKE-BUILD" "$HOST/build.log" || true
fi

python "$HERE/check_apk.py" "$APK" DataCore

DEVICES=$("$ADB" devices 2>/dev/null | awk 'NR > 1 && $2 == "device" { print $1 }')
if [ -z "$DEVICES" ]; then
  echo "DEVICE: none attached (adb devices). Built the APK and checked its content only; NOT run on a device."
  exit 0
fi
echo "DEVICE: $(echo "$DEVICES" | head -1) $("$ADB" shell getprop ro.product.manufacturer | tr -d '\r') $("$ADB" shell getprop ro.product.model | tr -d '\r'), Android $("$ADB" shell getprop ro.build.version.release | tr -d '\r'), $("$ADB" shell getprop ro.product.cpu.abi | tr -d '\r')"
"$ADB" install -r "$APK" >/dev/null
# Meta Quest stops apps while the headset is not worn: hold the proximity sensor "covered" for the run.
QUEST=""
if "$ADB" shell getprop ro.product.manufacturer | grep -qi oculus; then
  QUEST=1
  "$ADB" shell am broadcast -a com.oculus.vrpowermanager.prox_close >/dev/null 2>&1 || true
  "$ADB" shell input keyevent KEYCODE_WAKEUP >/dev/null 2>&1 || true
  sleep 3
fi
"$ADB" logcat -c
"$ADB" shell am force-stop $PACKAGE
"$ADB" shell monkey -p $PACKAGE -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1
LOG="$HOST/smoke-logcat.log"
: > "$LOG"
T=0
while [ $T -lt "${SMOKE_TIMEOUT:-180}" ]; do
  "$ADB" logcat -d 2>/dev/null | grep " Unity " > "$LOG" || true
  grep -q "SMOKE DONE" "$LOG" && break
  sleep 2; T=$((T + 2))
done
"$ADB" shell am force-stop $PACKAGE
[ -n "$QUEST" ] && { "$ADB" shell am broadcast -a com.oculus.vrpowermanager.automation_disable >/dev/null 2>&1 || true; }
[ -z "$KEEP_APP" ] && "$ADB" uninstall $PACKAGE >/dev/null || true
grep -o "SMOKE .*" "$LOG" | tr -d '\r' || true
if grep -q "SMOKE DONE ok=True" "$LOG"; then echo "RESULT: PASS (device)"; exit 0; fi
if ! grep -q "SMOKE DONE" "$LOG"; then echo "RESULT: FAIL (no 'SMOKE DONE' within ${SMOKE_TIMEOUT:-180} s; see $LOG)"; exit 1; fi
echo "RESULT: FAIL (see $LOG)"; exit 1

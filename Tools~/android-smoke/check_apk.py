"""Checks that an APK carries the shipped content and its manifest (CHECKLIST 10B-05).

usage: python check_apk.py <apk> [root]

Reads assets/<root>/manifest.json from the APK and checks every listed file is in the APK with the
listed size and SHA-256. Exit code 0 when everything matches.
"""
import hashlib, json, sys, zipfile

apk = sys.argv[1]
root = sys.argv[2] if len(sys.argv) > 2 else "DataCore"
prefix = f"assets/{root}/"
failures = []
with zipfile.ZipFile(apk) as z:
    names = set(z.namelist())
    shipped = sorted(n for n in names if n.startswith(prefix))
    print(f"APK {apk}: {len(shipped)} entries under {prefix}")
    for n in shipped:
        print(f"  {n} ({z.getinfo(n).file_size} bytes, stored={'yes' if z.getinfo(n).compress_type == zipfile.ZIP_STORED else 'no (deflated)'})")
    if prefix + "manifest.json" not in names:
        failures.append(f"{prefix}manifest.json is not in the APK")
    else:
        manifest = json.loads(z.read(prefix + "manifest.json").decode("utf-8"))
        print(f"manifest: format={manifest.get('format')} contentVersion={manifest.get('contentVersion')} files={len(manifest.get('files', []))}")
        for f in manifest.get("files", []):
            name = prefix + f["path"]
            if name not in names:
                failures.append(f"{f['path']}: listed in the manifest, missing from the APK")
                continue
            data = z.read(name)
            sha = hashlib.sha256(data).hexdigest()
            ok = len(data) == f["bytes"] and sha == f["sha256"].lower()
            print(f"  {'ok ' if ok else 'BAD'} {f['path']} {len(data)} bytes sha256 {sha}")
            if not ok:
                failures.append(f"{f['path']}: APK has {len(data)} bytes sha256 {sha}; manifest says {f['bytes']} bytes {f['sha256']}")
print("APK CHECK:", "PASS" if not failures else "FAIL")
for f in failures:
    print("  -", f)
sys.exit(0 if not failures else 1)

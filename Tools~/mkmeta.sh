#!/bin/sh
# usage: mkmeta.sh <path>...  — writes a Unity .meta next to each file/folder lacking one
for p in "$@"; do
  [ -e "$p.meta" ] && continue
  g=$(python -c "import uuid;print(uuid.uuid4().hex)")
  if [ -d "$p" ]; then
    printf 'fileFormatVersion: 2\nguid: %s\nfolderAsset: yes\nDefaultImporter:\n  externalObjects: {}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n' "$g" > "$p.meta"
  else
    case "$p" in
      *.cs) printf 'fileFormatVersion: 2\nguid: %s\nMonoImporter:\n  externalObjects: {}\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n  icon: {instanceID: 0}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n' "$g" > "$p.meta";;
      *.asmdef) printf 'fileFormatVersion: 2\nguid: %s\nAssemblyDefinitionImporter:\n  externalObjects: {}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n' "$g" > "$p.meta";;
      *) printf 'fileFormatVersion: 2\nguid: %s\nTextScriptImporter:\n  externalObjects: {}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n' "$g" > "$p.meta";;
    esac
  fi
  echo "meta: $p"
done

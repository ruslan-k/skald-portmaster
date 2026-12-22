#!/usr/bin/env bash
# Sanity-checks the repository and PortMaster folder structure before publishing.
set -euo pipefail

ROOT="$(cd -P "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
PM="$ROOT/portmaster"

echo "==> Checking PortMaster scripts and permissions..."
[ -x "$PM/SKALD.sh" ] || { echo "FAIL: portmaster/SKALD.sh is not executable"; exit 1; }
[ -x "$ROOT/tools/SkaldFast/build.sh" ] || { echo "FAIL: tools/SkaldFast/build.sh is not executable"; exit 1; }
bash -n "$PM/SKALD.sh"
bash -n "$ROOT/build.sh"
bash -n "$ROOT/tools/SkaldFast/build.sh"
python3 -m py_compile "$ROOT/tools/patch_inputmanager.py"
python3 -c "import json; json.load(open('$PM/skald/port.json'))"

echo "==> Checking for symlinks in portmaster/ (must be exFAT-safe)..."
SYMLINKS=$(find "$PM" -type l)
if [ -n "$SYMLINKS" ]; then
  echo "FAIL: symlinks found in portmaster/:"
  echo "$SYMLINKS"
  exit 1
fi

echo "==> Checking portmaster/ contains no copyrighted game or Unity files..."
BAD=$(find "$PM" -type f \( -name "*.exe" -o -name "*.apk" -o -name "*.assets" -o -name "*.resource" -o -name "libunity.so" -o -name "libmain.so" -o -name "SKALDAssembly.dll" -o -name "goggame-*.info" \))
if [ -n "$BAD" ]; then
  echo "FAIL: copyrighted files found in portmaster/:"
  echo "$BAD"
  exit 1
fi

echo "ALL CHECKS PASSED."

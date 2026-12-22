#!/usr/bin/env bash
# Build and assemble the native ARM64 PortMaster package for SKALD: Against the Black Priory
# using your legally owned Windows GOG copy of the game (Unity 2020.3.36f1, Mono).
#
# Usage:
#   ./build.sh --game <dir-or-gog-installer.exe> [--dlc <reinforcement-pack-installer.exe>]
#              [--out <dir>] [--prebuilt <dir-with-arm64-runtime>] [--pmunity <checkout-dir>]
#
# Output:
#   <out>/SKALD.sh
#   <out>/skald/  (copy both to /roms/ports/ on your handheld)
set -euo pipefail

ROOT="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
GAME_SRC=""
DLC_SRC=""
OUT_DIR="$ROOT/out/portmaster"
PREBUILT_DIR="${SKALD_PREBUILT:-$ROOT/prebuilt/arm64}"
PMUNITY_DIR="${PMUNITY:-$ROOT/vendor/portmaster-unity}"
UNITY_VER="2020.3.36f1"
UNITYPY_URL="https://files.pythonhosted.org/packages/10/a4/5b1c786cae645d30c882eac7933ab7c8916e13f1a571bf7d0f2cdc942a52/unitypy-1.25.4.tar.gz"
TPK_SHA256="16f1f8b809d1cd3bc3aeebf0cd43ecd3690b326a7a88b2273e57bcd83f5df608"

while [ $# -gt 0 ]; do
  case "$1" in
    --game)     GAME_SRC="$2"; shift 2 ;;
    --dlc)      DLC_SRC="$2"; shift 2 ;;
    --out)      OUT_DIR="$2"; shift 2 ;;
    --prebuilt) PREBUILT_DIR="$2"; shift 2 ;;
    --pmunity)  PMUNITY_DIR="$2"; shift 2 ;;
    -h|--help)
      sed -n '2,12p' "$0"; exit 0 ;;
    *)
      echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

if [ -z "$GAME_SRC" ]; then
  if [ -d "$ROOT/gamedata/SKALD Against the Black Priory_Data" ]; then
    GAME_SRC="$ROOT/gamedata"
  else
    echo "Error: pass --game <extracted SKALD folder or GOG setup_*.exe>" >&2
    exit 2
  fi
fi

DOTNET="${DOTNET:-$(command -v dotnet || true)}"
if [ -z "$DOTNET" ]; then
  echo "Error: .NET 8 SDK ('dotnet') is required on PATH (or set DOTNET=/path/to/dotnet)." >&2
  exit 1
fi
for cmd in git curl python3 cargo gcc g++; do
  command -v "$cmd" >/dev/null 2>&1 || { echo "Error: '$cmd' is required." >&2; exit 1; }
done

WORK="$ROOT/work"
mkdir -p "$WORK" "$OUT_DIR/skald/lib" "$OUT_DIR/skald/data"

# 1. Extract or locate SKALD game data
GAME_DIR=""
if [ -f "$GAME_SRC" ]; then
  command -v innoextract >/dev/null 2>&1 || { echo "Error: 'innoextract' is required to unpack GOG .exe installers." >&2; exit 1; }
  GAME_DIR="$WORK/extracted_game"
  echo "==> Unpacking SKALD GOG installer..."
  rm -rf "$GAME_DIR" && mkdir -p "$GAME_DIR"
  innoextract -s -d "$GAME_DIR" "$GAME_SRC"
else
  GAME_DIR="$(cd "$GAME_SRC" && pwd -P)"
fi

DATA_DIR="$GAME_DIR/SKALD Against the Black Priory_Data"
[ -d "$DATA_DIR" ] || { echo "Error: 'SKALD Against the Black Priory_Data' not found in $GAME_DIR" >&2; exit 1; }

HAS_DLC=0
if [ -n "$DLC_SRC" ]; then
  if [ -f "$DLC_SRC" ]; then
    case "$DLC_SRC" in
      *.info)
        cp -f "$DLC_SRC" "$WORK/goggame-1214557486.info"
        HAS_DLC=1 ;;
      *)
        command -v innoextract >/dev/null 2>&1 || { echo "Error: 'innoextract' is required for DLC .exe." >&2; exit 1; }
        echo "==> Unpacking Reinforcement Pack DLC metadata..."
        innoextract -s -d "$WORK" -I "goggame-1214557486.info" "$DLC_SRC"
        [ -f "$WORK/goggame-1214557486.info" ] && HAS_DLC=1 ;;
    esac
  fi
elif [ -f "$GAME_DIR/goggame-1214557486.info" ]; then
  cp -f "$GAME_DIR/goggame-1214557486.info" "$WORK/goggame-1214557486.info"
  HAS_DLC=1
fi

# 2. Ensure portmaster-unity checkout exists
if [ ! -d "$PMUNITY_DIR/.git" ]; then
  echo "==> Cloning wild1walker/portmaster-unity..."
  mkdir -p "$(dirname "$PMUNITY_DIR")"
  git clone --depth 1 --recurse-submodules --shallow-submodules \
    https://github.com/wild1walker/portmaster-unity "$PMUNITY_DIR"
fi

# 3. Build host tools: pmu & pmhlslcc
PMU_BIN="$PMUNITY_DIR/setup-rs/target/release/pmu"
if [ ! -x "$PMU_BIN" ]; then
  echo "==> Building pmu (Rust host converter)..."
  (cd "$PMUNITY_DIR/setup-rs" && cargo build --release --bin pmu)
fi

PMHLSLCC_BIN="$PMUNITY_DIR/tools/hlslcc/out/pmhlslcc"
if [ ! -x "$PMHLSLCC_BIN" ]; then
  echo "==> Building pmhlslcc (DX11 -> GLES3 shader translator)..."
  "$PMUNITY_DIR/tools/hlslcc/build.sh"
fi

# 4. Obtain UnityPy lzma.tpk class database
TPK_FILE="$WORK/lzma.tpk"
if [ ! -f "$TPK_FILE" ]; then
  echo "==> Downloading UnityPy lzma.tpk class database..."
  curl -fsSL "$UNITYPY_URL" | tar -xzO unitypy-1.25.4/UnityPy/resources/lzma.tpk > "$TPK_FILE"
  echo "$TPK_SHA256  $TPK_FILE" | sha256sum -c -
fi
export PMU_TPK="$TPK_FILE"
export PMHLSLCC="$PMHLSLCC_BIN"

# 5. Fetch official Unity 2020.3.36f1 Android ARM64 player (~9 MB via range requests)
PLAYER_DIR="$WORK/player64"
if [ ! -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so" ]; then
  echo "==> Fetching Unity $UNITY_VER ARM64 Android player..."
  "$PMU_BIN" player fetch "$UNITY_VER" "$PLAYER_DIR" --backend il2cpp --abi arm64-v8a --managed
fi

# 6. Build or reuse ARM64 Linux runtime (ua_host, libil2cpp_mono.so, unity-2020.3-mbe Mono, libskald_fast.so)
UA_HOST=""
LIBIL2CPP_MONO=""
LIBMONO=""
LIBPOSIX=""
LIBSKALDFAST=""

if [ -x "$PREBUILT_DIR/ua_host" ] && [ -f "$PREBUILT_DIR/libil2cpp.so" ] && \
   [ -f "$PREBUILT_DIR/libmonobdwgc-2.0.so" ] && [ -f "$PREBUILT_DIR/libMonoPosixHelper.so" ]; then
  echo "==> Using prebuilt open-source ARM64 runtime from $PREBUILT_DIR"
  UA_HOST="$PREBUILT_DIR/ua_host"
  LIBIL2CPP_MONO="$PREBUILT_DIR/libil2cpp.so"
  LIBMONO="$PREBUILT_DIR/libmonobdwgc-2.0.so"
  LIBPOSIX="$PREBUILT_DIR/libMonoPosixHelper.so"
  if [ -f "$PREBUILT_DIR/libskald_fast.so" ]; then
    LIBSKALDFAST="$PREBUILT_DIR/libskald_fast.so"
  fi
else
  command -v docker >/dev/null 2>&1 || {
    echo "Error: Docker (with linux/arm64 binfmt) is required to build the ARM64 runtime, or supply --prebuilt <dir>." >&2
    exit 1
  }
  UA_HOST="$PMUNITY_DIR/runtime/host/out/arm64/ua_host"
  LIBIL2CPP_MONO="$PMUNITY_DIR/runtime/mono64/out/arm64/libil2cpp_mono.so"
  MONO_WORK="$ROOT/.mono64"
  LIBMONO="$MONO_WORK/out/unity-2020.3-mbe/libmonobdwgc-2.0.so"
  LIBPOSIX="$MONO_WORK/out/unity-2020.3-mbe/libMonoPosixHelper.so"

  if [ ! -x "$UA_HOST" ]; then
    echo "==> Building ARM64 ua_host in Docker..."
    OPENH264=0 "$PMUNITY_DIR/runtime/build.sh"
  fi
  if [ ! -f "$LIBIL2CPP_MONO" ]; then
    echo "==> Building ARM64 libil2cpp_mono.so in Docker..."
    "$PMUNITY_DIR/runtime/mono64/build.sh"
  fi
  if [ ! -f "$LIBMONO" ]; then
    echo "==> Building Unity 2020.3 Mono runtime for ARM64 in Docker..."
    "$PMUNITY_DIR/tools/mono64/build-mono.sh" "$UNITY_VER" "$MONO_WORK"
  fi
fi

if [ -z "$LIBSKALDFAST" ]; then
  LIBSKALDFAST="$ROOT/tools/SkaldFast/out/arm64/libskald_fast.so"
  if [ ! -f "$LIBSKALDFAST" ]; then
    echo "==> Building ARM64 NEON libskald_fast.so..."
    "$ROOT/tools/SkaldFast/build.sh"
  fi
fi

# 7. Build SkaldPortOsk.dll and SkaldPatcher
echo "==> Building SkaldPortOsk and SkaldPatcher..."
"$DOTNET" build "$ROOT/tools/SkaldPortOsk/SkaldPortOsk.csproj" -c Release -v q -nologo
"$DOTNET" build "$ROOT/tools/SkaldPatcher/SkaldPatcher.csproj" -c Release -v q -nologo
OSK_DLL="$ROOT/tools/SkaldPortOsk/bin/Release/netstandard2.0/SkaldPortOsk.dll"

# 8. Convert DX11 shaders to GLES3
echo "==> Converting Direct3D 11 shaders to OpenGL ES 3.00..."
printf '{"shaders":{"from":["d3d11"]}}\n' > "$WORK/convert.json"
rm -rf "$WORK/converted"
"$PMU_BIN" convert "$DATA_DIR" "$WORK/converted" --config "$WORK/convert.json" --steps shaders

# 9. Stage assets, patch SKALDAssembly.dll + InputManager, and pack APK
echo "==> Patching SKALDAssembly.dll and InputManager..."
rm -rf "$WORK/staged_data"
cp -a "$DATA_DIR" "$WORK/staged_data"
cp -f "$WORK/converted/resources.assets" "$WORK/staged_data/resources.assets"
cp -f "$WORK/converted/Resources/unity_builtin_extra" "$WORK/staged_data/Resources/unity_builtin_extra"

"$DOTNET" "$ROOT/tools/SkaldPatcher/bin/Release/net8.0/SkaldPatcher.dll" \
  "$DATA_DIR/Managed/SKALDAssembly.dll" \
  "$WORK/staged_data/Managed/SKALDAssembly.dll" \
  "$OSK_DLL"
cp -f "$OSK_DLL" "$WORK/staged_data/Managed/SkaldPortOsk.dll"

python3 "$ROOT/tools/patch_inputmanager.py" "$WORK/staged_data/globalgamemanagers"

echo "==> Packing Android ARM64 APK..."
rm -rf "$WORK/android"
"$PMU_BIN" android-data \
  --src "$WORK/staged_data" \
  --pkg "$PLAYER_DIR" \
  --mono64 \
  --out "$WORK/android" \
  --pack all \
  --package com.highnorthstudios.skald

# 10. Assemble final PortMaster output
echo "==> Assembling PortMaster folder in $OUT_DIR..."
rm -rf "$OUT_DIR/skald"
mkdir -p "$OUT_DIR/skald/lib" "$OUT_DIR/skald/data" "$OUT_DIR/skald/gamedata"
cp -f "$ROOT/portmaster/SKALD.sh" "$OUT_DIR/SKALD.sh"
chmod 755 "$OUT_DIR/SKALD.sh"
cp -f "$ROOT/portmaster/skald/port.env" "$OUT_DIR/skald/port.env"
cp -f "$ROOT/portmaster/skald/skald.ini" "$OUT_DIR/skald/skald.ini"
cp -f "$ROOT/portmaster/skald/port.json" "$OUT_DIR/skald/port.json"
cp -f "$ROOT/portmaster/skald/gamedata/README.txt" "$OUT_DIR/skald/gamedata/README.txt"

cp -f "$WORK/android/zip/scratch.apk" "$OUT_DIR/skald/scratch.apk"
cp -f "$WORK/android/zip/android_package.json" "$OUT_DIR/skald/android_package.json"
cp -f "$WORK/android/zip/plugins.map" "$OUT_DIR/skald/plugins.map"

cp -f "$UA_HOST" "$OUT_DIR/skald/ua_host"
chmod 755 "$OUT_DIR/skald/ua_host"
cp -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libmain.so" "$OUT_DIR/skald/lib/libmain.so"
cp -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so" "$OUT_DIR/skald/lib/libunity.so"
cp -f "$LIBIL2CPP_MONO" "$OUT_DIR/skald/lib/libil2cpp.so"
cp -f "$LIBMONO" "$OUT_DIR/skald/lib/libmonobdwgc-2.0.so"
cp -f "$LIBPOSIX" "$OUT_DIR/skald/lib/libMonoPosixHelper.so"
cp -f "$LIBSKALDFAST" "$OUT_DIR/skald/lib/libskald_fast.so"

if [ "$HAS_DLC" = "1" ] && [ -f "$WORK/goggame-1214557486.info" ]; then
  cp -f "$WORK/goggame-1214557486.info" "$OUT_DIR/skald/gamedata/goggame-1214557486.info"
  echo "==> Included Reinforcement Pack DLC marker (Deluxe Edition enabled)."
fi

echo ""
echo "DONE! Copy these to /roms/ports/ on your handheld:"
echo "  $OUT_DIR/SKALD.sh"
echo "  $OUT_DIR/skald/"
du -sh "$OUT_DIR/skald"

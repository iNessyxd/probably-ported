#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

usage() {
    cat <<'EOF'
Usage:
  ./scripts/build_port.sh [SOURCE_DIR]
  SOURCE_DIR="/path/to/Probably Stolen" ./scripts/build_port.sh

Builds a native Apple Silicon (arm64) macOS .app bundle from your own legally
purchased Windows installation of Probably Stolen (Steam or an official DRM-free
release). Your source directory is strictly read-only and never modified.

Environment variables:
  SOURCE_DIR  Path to your purchased Probably Stolen folder (containing 'Probably Stolen_Data').
              If omitted, auto-checks '~/Library/Application Support/Steam/steamapps/common/Probably Stolen'.
  OUT_APP     Output .app bundle path (default: ./dist/Probably Stolen.app)
EOF
}

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    usage
    exit 0
fi

DEFAULT_STEAM_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Probably Stolen"
if [[ $# -ge 1 && -n "${1:-}" ]]; then
    SOURCE_DIR="$1"
elif [[ -z "${SOURCE_DIR:-}" ]]; then
    if [[ -d "$DEFAULT_STEAM_DIR/Probably Stolen_Data" ]]; then
        SOURCE_DIR="$DEFAULT_STEAM_DIR"
    else
        echo "ERROR: SOURCE_DIR not specified and default Steam install not found at:" >&2
        echo "  $DEFAULT_STEAM_DIR" >&2
        echo "" >&2
        usage >&2
        exit 1
    fi
fi

SOURCE_DATA_DIR="$SOURCE_DIR/Probably Stolen_Data"
OUT_APP="${OUT_APP:-$REPO_ROOT/dist/Probably Stolen.app}"
PLAYER_CACHE="$REPO_ROOT/.cache/unity-2021.3.45f2/player"
STEAMWORKS_CACHE="$REPO_ROOT/.cache/steamworks-2025.163.0/libsteam_api.dylib"

echo "=== Building Native macOS ARM64 Port: Probably Stolen ==="
echo "Source Dir : $SOURCE_DIR"
echo "Output App : $OUT_APP"

if [[ "$(uname -s)" != "Darwin" || "$(uname -m)" != "arm64" ]]; then
    echo "ERROR: This build toolchain targets Apple Silicon macOS (Darwin arm64)." >&2
    exit 1
fi

for tool in clang clang++ lipo otool codesign plutil curl unzip dotnet; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "ERROR: Required build tool not found in PATH: $tool" >&2
        echo "Install Xcode Command Line Tools (xcode-select --install) and .NET SDK (https://dot.net)." >&2
        exit 1
    fi
done

if [[ ! -d "$SOURCE_DATA_DIR" ]]; then
    echo "ERROR: Source data directory not found: $SOURCE_DATA_DIR" >&2
    echo "Point SOURCE_DIR to the folder containing 'Probably Stolen_Data'." >&2
    exit 1
fi

# Verify authentic game files and reject cracked / Steam-emulated copies
echo "--- [0/7] Validating legitimate game installation ---"
python3 - "$SOURCE_DIR" "$SOURCE_DATA_DIR" <<'PY'
import os
import re
import sys

source_dir, data_dir = sys.argv[1], sys.argv[2]

required_files = [
    os.path.join(data_dir, "app.info"),
    os.path.join(data_dir, "globalgamemanagers"),
    os.path.join(data_dir, "Managed", "Assembly-CSharp.dll"),
]
for req in required_files:
    if not os.path.isfile(req):
        print(f"ERROR: Missing required game file: {req}", file=sys.stderr)
        sys.exit(1)

app_info = open(os.path.join(data_dir, "app.info"), "r", encoding="utf-8", errors="replace").read()
if "Probably Stolen" not in app_info or "Questing Goose Studio" not in app_info:
    print("ERROR: Source directory does not appear to be 'Probably Stolen' by Questing Goose Studio.", file=sys.stderr)
    sys.exit(1)

# Reject known Steam emulator / crack artifacts
forbidden_exact = {
    "steam_emu.ini",
    "codex.ini",
    "flt.ini",
    "tenoke.ini",
    "rune.ini",
    "ali213.ini",
    "cream_api.ini",
    "smartsteamemu.ini",
    "coldclientloader.ini",
    "steam_settings",
}
forbidden_substrings = ("goldberg", "steamclient_loader", "smartsteam")

found_bad = []
for root, dirs, files in os.walk(source_dir):
    for d in list(dirs):
        dl = d.lower()
        if dl in forbidden_exact or any(s in dl for s in forbidden_substrings):
            found_bad.append(os.path.relpath(os.path.join(root, d), source_dir))
    for f in files:
        fl = f.lower()
        if fl in forbidden_exact or fl.endswith(".ets") or any(s in fl for s in forbidden_substrings):
            found_bad.append(os.path.relpath(os.path.join(root, f), source_dir))

if found_bad:
    print("ERROR: Detected non-official Steam emulator / crack artifacts in SOURCE_DIR:", file=sys.stderr)
    for item in sorted(found_bad)[:10]:
        print(f"  - {item}", file=sys.stderr)
    print(
        "This port only supports legally purchased copies of Probably Stolen (Steam or official DRM-free releases).",
        file=sys.stderr,
    )
    sys.exit(1)

# If this is a Steam build, verify steam_api64.dll is authentic (not replaced by an emulator)
sw_dll = os.path.join(data_dir, "Managed", "com.rlabrecque.steamworks.net.dll")
steam_native = os.path.join(data_dir, "Plugins", "x86_64", "steam_api64.dll")
if os.path.isfile(sw_dll) or os.path.isfile(steam_native):
    if not os.path.isfile(steam_native):
        print(f"ERROR: Steam build detected but missing {steam_native}", file=sys.stderr)
        sys.exit(1)

    sw_txt = os.path.join(data_dir, "Plugins", "Steamworks.NET.txt")
    actual_size = os.path.getsize(steam_native)
    if os.path.isfile(sw_txt):
        txt = open(sw_txt, "r", encoding="utf-8", errors="replace").read()
        m = re.search(r"Steam API64 DLL Size:\s*(\d+)", txt)
        if m:
            expected_size = int(m.group(1))
            if actual_size != expected_size:
                print(
                    f"ERROR: steam_api64.dll size ({actual_size} bytes) does not match official "
                    f"Steamworks.NET.txt size ({expected_size} bytes).",
                    file=sys.stderr,
                )
                print(
                    "Please verify integrity of game files in Steam and ensure you are using an unmodified purchased copy.",
                    file=sys.stderr,
                )
                sys.exit(1)

    raw = open(steam_native, "rb").read()
    raw_lower = raw.lower()
    for sig in (b"goldberg", b"mr_goldberg", b"steam_emu.ini", b"smartsteamemu", b"coldclientloader"):
        if sig in raw_lower:
            print("ERROR: steam_api64.dll appears to be a modified Steam emulator, not Valve's official binary.", file=sys.stderr)
            sys.exit(1)
    if b"Valve Corp." not in raw and "Valve Corp.".encode("utf-16le") not in raw:
        print("ERROR: steam_api64.dll is missing Valve signature metadata.", file=sys.stderr)
        sys.exit(1)

    print(f"  Verified authentic Steam installation (steam_api64.dll = {actual_size} bytes)")
else:
    print("  Verified official DRM-free installation (no Steamworks dependency)")
PY

IS_STEAM_BUILD=0
if [[ -f "$SOURCE_DATA_DIR/Managed/com.rlabrecque.steamworks.net.dll" ]]; then
    IS_STEAM_BUILD=1
fi

# 1. Extract Unity 2021.3.45f2 ARM64 Standalone Player if not cached
if [[ ! -d "$PLAYER_CACHE" ]] || [[ -z "$(find "$PLAYER_CACHE" -name "UnityPlayer.dylib" -print -quit 2>/dev/null)" ]]; then
    echo "--- [1/7] Extracting Unity 2021.3.45f2 macOS Player ---"
    if [[ ! -x "$REPO_ROOT/tools/extract_unity_player.sh" ]]; then
        echo "ERROR: Missing executable tools/extract_unity_player.sh" >&2
        exit 1
    fi
    "$REPO_ROOT/tools/extract_unity_player.sh"
else
    echo "--- [1/7] Using cached Unity 2021.3.45f2 macOS Player ---"
fi

# Locate extracted player artifacts flexibly (supports .app skeleton or flat directory)
PLAYER_EXE="$PLAYER_CACHE/UnityPlayer.app/Contents/MacOS/UnityPlayer"
if [[ ! -f "$PLAYER_EXE" ]]; then
    PLAYER_EXE="$(find "$PLAYER_CACHE" -type f \( -name "Probably Stolen" -o -name "UnityPlayer" -o -name "MacPlayer" \) -perm -111 | head -n 1)"
fi
UNITY_PLAYER_DYLIB="$(find "$PLAYER_CACHE" -name "UnityPlayer.dylib" -type f | head -n 1)"
MONO_BDWGC="$(find "$PLAYER_CACHE" -name "libmonobdwgc-2.0.dylib" -type f | head -n 1)"
MONO_POSIX="$(find "$PLAYER_CACHE" -name "libMonoPosixHelper.dylib" -type f | head -n 1)"
MONO_NATIVE="$(find "$PLAYER_CACHE" -name "libmono-native.dylib" -type f | head -n 1)"
MONO_DIR="$(find "$PLAYER_CACHE" -type d -name "MonoBleedingEdge" | head -n 1)"
PLAYER_RESOURCES_DIR="$PLAYER_CACHE/Resources"
if [[ ! -f "$PLAYER_RESOURCES_DIR/unity default resources" ]]; then
    PLAYER_RESOURCES_DIR="$(find "$PLAYER_CACHE" -type f -name "unity default resources" -exec dirname {} \; | head -n 1)"
fi

for req_var in PLAYER_EXE UNITY_PLAYER_DYLIB MONO_BDWGC MONO_POSIX PLAYER_RESOURCES_DIR; do
    if [[ -z "${!req_var:-}" ]] || [[ ! -e "${!req_var}" ]]; then
        echo "ERROR: Could not locate $req_var inside $PLAYER_CACHE" >&2
        exit 1
    fi
done

echo "  Player exe   : $PLAYER_EXE"
echo "  UnityPlayer  : $UNITY_PLAYER_DYLIB"
echo "  Mono bdwgc   : $MONO_BDWGC"
echo "  Mono posix   : $MONO_POSIX"
echo "  Mono native  : ${MONO_NATIVE:-<none>}"
echo "  Resources    : $PLAYER_RESOURCES_DIR"

# Helper to install a Mach-O binary strictly as arm64
install_arm64_macho() {
    local src="$1"
    local dst="$2"
    local mode="${3:-0755}"
    mkdir -p "$(dirname "$dst")"
    local archs
    archs="$(lipo -archs "$src" 2>/dev/null || true)"
    if [[ "$archs" == "arm64" ]]; then
        cp -f "$src" "$dst"
    elif [[ "$archs" == *"arm64"* ]]; then
        lipo "$src" -thin arm64 -output "$dst"
    else
        echo "ERROR: Binary $src does not contain arm64 slice (archs='$archs')" >&2
        exit 1
    fi
    chmod "$mode" "$dst"
}

# 2. Create clean .app bundle structure
echo "--- [2/7] Creating .app bundle skeleton ---"
rm -rf "$OUT_APP"
mkdir -p \
    "$OUT_APP/Contents/MacOS" \
    "$OUT_APP/Contents/Frameworks" \
    "$OUT_APP/Contents/PlugIns" \
    "$OUT_APP/Contents/Resources/Data/Managed" \
    "$OUT_APP/Contents/MonoBleedingEdge"

printf 'APPL????' > "$OUT_APP/Contents/PkgInfo"
cp -f "$REPO_ROOT/src/bundle/Info.plist.template" "$OUT_APP/Contents/Info.plist"
plutil -lint "$OUT_APP/Contents/Info.plist" >/dev/null

# 3. Install native arm64 Unity engine + Mono runtime binaries & compile macOS launcher
echo "--- [3/7] Installing native arm64 engine & Mono binaries ---"
install_arm64_macho "$UNITY_PLAYER_DYLIB" "$OUT_APP/Contents/Frameworks/UnityPlayer.dylib" 0755
install_arm64_macho "$MONO_BDWGC" "$OUT_APP/Contents/Frameworks/libmonobdwgc-2.0.dylib" 0755
install_arm64_macho "$MONO_POSIX" "$OUT_APP/Contents/Frameworks/libMonoPosixHelper.dylib" 0755
if [[ -n "$MONO_NATIVE" && -f "$MONO_NATIVE" ]]; then
    install_arm64_macho "$MONO_NATIVE" "$OUT_APP/Contents/Frameworks/libmono-native.dylib" 0755
fi

clang -arch arm64 -O2 -Wall -Wextra -fobjc-arc \
    -framework Cocoa \
    "$REPO_ROOT/src/native/mac_launcher.m" \
    "$OUT_APP/Contents/Frameworks/UnityPlayer.dylib" \
    -o "$OUT_APP/Contents/MacOS/Probably Stolen"
chmod 0755 "$OUT_APP/Contents/MacOS/Probably Stolen"

if [[ -n "$MONO_DIR" && -d "$MONO_DIR/etc" ]]; then
    cp -R "$MONO_DIR/etc" "$OUT_APP/Contents/MonoBleedingEdge/"
fi

# Unity macOS Player loads unity default resources from Contents/Resources/
cp -f "$PLAYER_RESOURCES_DIR/unity default resources" "$OUT_APP/Contents/Resources/unity default resources"

# 4. Install official Valve arm64 libsteam_api.dylib (for Steam builds)
if [[ "$IS_STEAM_BUILD" == "1" ]]; then
    echo "--- [4/7] Installing official Valve ARM64 libsteam_api.dylib ---"
    "$REPO_ROOT/tools/extract_steamworks.sh"
    install_arm64_macho "$STEAMWORKS_CACHE" "$OUT_APP/Contents/PlugIns/libsteam_api.dylib" 0755
else
    echo "--- [4/7] Skipping Steamworks SDK (DRM-free build) ---"
fi

# 5. Convert assets, shaders (DXBC -> Metal), and Addressables
echo "--- [5/7] Converting assets, shaders, and Addressables ---"
if [[ ! -x "$REPO_ROOT/tools/asset_converter/convert_assets.sh" ]]; then
    echo "ERROR: Missing executable tools/asset_converter/convert_assets.sh" >&2
    exit 1
fi
"$REPO_ROOT/tools/asset_converter/convert_assets.sh" \
    "$SOURCE_DATA_DIR" \
    "$PLAYER_RESOURCES_DIR" \
    "$OUT_APP/Contents/Resources/Data"

# 6. Patch managed assemblies (Mono.Cecil) and install Steamworks.NET DllMap
echo "--- [6/7] Patching managed assemblies ---"
dotnet run --project "$REPO_ROOT/src/managed_patcher" -- \
    "$SOURCE_DATA_DIR/Managed" \
    "$OUT_APP/Contents/Resources/Data/Managed"

if [[ "$IS_STEAM_BUILD" == "1" ]]; then
    cp -f "$REPO_ROOT/src/bundle/com.rlabrecque.steamworks.net.dll.config" \
        "$OUT_APP/Contents/Resources/Data/Managed/com.rlabrecque.steamworks.net.dll.config"
fi

# Replace Windows-compiled Mono BCL DLLs (which P/Invoke Kernel32/BCrypt.dll) with macOS MonoBleedingEdge BCL DLLs
MAC_MONO_BCL=""
for cand in \
    "$PLAYER_CACHE/MonoBleedingEdge/lib/mono/unityjit-macos" \
    "$PLAYER_CACHE/MonoBleedingEdge/lib/mono/unityjit" \
    "$PLAYER_CACHE/MonoBleedingEdge/lib/mono/4.5"
do
    if [[ -f "$cand/mscorlib.dll" ]]; then
        MAC_MONO_BCL="$cand"
        break
    fi
done

if [[ -n "$MAC_MONO_BCL" ]]; then
    echo "  Replacing Windows Mono BCL DLLs with macOS BCL from $MAC_MONO_BCL"
    for f in "$OUT_APP/Contents/Resources/Data/Managed/"*.dll; do
        base="$(basename "$f")"
        if [[ -f "$MAC_MONO_BCL/$base" ]]; then
            cp -f "$MAC_MONO_BCL/$base" "$f"
        elif [[ -f "$MAC_MONO_BCL/Facades/$base" ]]; then
            cp -f "$MAC_MONO_BCL/Facades/$base" "$f"
        fi
    done
else
    echo "WARNING: macOS MonoBleedingEdge BCL (lib/mono/unityjit-macos/mscorlib.dll) not found in $PLAYER_CACHE!" >&2
fi

# Ensure no Windows native plugins leaked into Data/Plugins
rm -rf "$OUT_APP/Contents/Resources/Data/Plugins"

# 7. Verify rpaths/Mach-O deps & perform inside-out ad-hoc codesigning
echo "--- [7/7] Verifying Mach-O dependencies & inside-out codesigning ---"
SIGN_TARGETS=()
if [[ -f "$OUT_APP/Contents/PlugIns/libsteam_api.dylib" ]]; then
    SIGN_TARGETS+=("$OUT_APP/Contents/PlugIns/libsteam_api.dylib")
fi
SIGN_TARGETS+=(
    "$OUT_APP/Contents/Frameworks/libmonobdwgc-2.0.dylib"
    "$OUT_APP/Contents/Frameworks/libMonoPosixHelper.dylib"
)
if [[ -f "$OUT_APP/Contents/Frameworks/libmono-native.dylib" ]]; then
    SIGN_TARGETS+=("$OUT_APP/Contents/Frameworks/libmono-native.dylib")
fi
SIGN_TARGETS+=(
    "$OUT_APP/Contents/Frameworks/UnityPlayer.dylib"
    "$OUT_APP/Contents/MacOS/Probably Stolen"
)

for bin in "${SIGN_TARGETS[@]}"; do
    echo "Checking $bin:"
    lipo -info "$bin"
    otool -L "$bin" | sed 's/^/  /'
    codesign --force --sign - "$bin"
done

codesign --force --sign - "$OUT_APP"

for bin in "${SIGN_TARGETS[@]}" "$OUT_APP"; do
    codesign --verify --strict "$bin"
done

echo "=== Build succeeded: $OUT_APP ==="
if [[ "$IS_STEAM_BUILD" == "1" ]]; then
    echo "Note: Make sure Steam is running and signed into an account that owns Probably Stolen before launching."
fi

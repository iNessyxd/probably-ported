#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
APP_PATH="${APP_PATH:-$REPO_ROOT/dist/Probably Stolen.app}"

echo "=== [2/5] Native macOS ARM64 Binary & Bundle Verification ==="
echo "App bundle : $APP_PATH"

if [[ ! -d "$APP_PATH" ]]; then
    echo "FAIL: App bundle not found: $APP_PATH" >&2
    exit 1
fi

INFO_PLIST="$APP_PATH/Contents/Info.plist"
if [[ ! -f "$INFO_PLIST" ]]; then
    echo "FAIL: Missing Info.plist: $INFO_PLIST" >&2
    exit 1
fi

plutil -lint "$INFO_PLIST" >/dev/null
echo "PASS: Info.plist is valid plist XML/binary"

python3 - "$INFO_PLIST" <<'PY'
import plistlib, sys

with open(sys.argv[1], "rb") as f:
    pl = plistlib.load(f)

checks = {
    "CFBundleIdentifier": "com.questinggoosestudio.probablystolen",
    "CFBundleExecutable": "Probably Stolen",
    "NSHighResolutionCapable": True,
}
for k, expected in checks.items():
    actual = pl.get(k)
    if actual != expected:
        print(f"FAIL: Info.plist[{k}] = {actual!r}, expected {expected!r}", file=sys.stderr)
        sys.exit(1)

min_ver = pl.get("LSMinimumSystemVersion", "")
if not min_ver:
    print("FAIL: Info.plist missing LSMinimumSystemVersion", file=sys.stderr)
    sys.exit(1)

print(f"PASS: Info.plist metadata verified (id={pl['CFBundleIdentifier']}, minOS={min_ver}, HiDPI=True)")
PY

IS_STEAM_BUILD=0
if [[ -f "$APP_PATH/Contents/Resources/Data/Managed/com.rlabrecque.steamworks.net.dll" ]]; then
    IS_STEAM_BUILD=1
fi

REQUIRED_MACH_O=(
    "Contents/MacOS/Probably Stolen"
    "Contents/Frameworks/UnityPlayer.dylib"
    "Contents/Frameworks/libmonobdwgc-2.0.dylib"
    "Contents/Frameworks/libMonoPosixHelper.dylib"
)
if [[ "$IS_STEAM_BUILD" == "1" ]]; then
    REQUIRED_MACH_O+=("Contents/PlugIns/libsteam_api.dylib")
fi

for rel in "${REQUIRED_MACH_O[@]}"; do
    target="$APP_PATH/$rel"
    if [[ ! -f "$target" ]]; then
        echo "FAIL: Missing required native Mach-O binary: $target" >&2
        exit 1
    fi
done

check_macho_binary() {
    local bin="$1"
    local rel="${bin#$APP_PATH/}"
    local fdesc
    fdesc="$(file -b "$bin")"
    if [[ "$fdesc" != *"Mach-O"* || "$fdesc" != *"arm64"* ]]; then
        echo "FAIL: $rel is not arm64 Mach-O (file='$fdesc')" >&2
        exit 1
    fi
    local archs
    archs="$(lipo -archs "$bin" 2>/dev/null || true)"
    if [[ "$archs" != "arm64" ]]; then
        echo "FAIL: $rel lipo -archs='$archs', expected strictly 'arm64' (no x86_64/Rosetta)" >&2
        exit 1
    fi
    local otool_out
    otool_out="$(otool -L "$bin")"
    if echo "$otool_out" | grep -Eqi '(wine|crossover|rosetta|\.dll|\.exe)'; then
        echo "FAIL: $rel links against forbidden non-native/Windows/Wine dependency:" >&2
        echo "$otool_out" >&2
        exit 1
    fi
    # Verify all linked libraries are Apple system frameworks/libs or bundle-relative (@rpath/@loader_path/@executable_path)
    python3 - "$rel" "$otool_out" <<'PY'
import sys

rel = sys.argv[1]
lines = sys.argv[2].splitlines()[1:]  # skip header line
for raw in lines:
    line = raw.strip()
    if not line:
        continue
    dep = line.split(" (compatibility version", 1)[0].strip()
    # Skip self-install-name if listed as first entry or check allowed prefixes
    allowed = (
        dep.startswith("/System/Library/"),
        dep.startswith("/usr/lib/"),
        dep.startswith("@rpath/"),
        dep.startswith("@loader_path/"),
        dep.startswith("@executable_path/"),
    )
    if not any(allowed):
        print(f"FAIL: {rel} has non-standard external dylib dependency: {dep}", file=sys.stderr)
        sys.exit(1)
PY
    echo "PASS: $rel -> arm64 Mach-O, clean otool -L dependencies"
}

while IFS= read -r -d '' bin; do
    check_macho_binary "$bin"
done < <(find "$APP_PATH/Contents/MacOS" "$APP_PATH/Contents/Frameworks" "$APP_PATH/Contents/PlugIns" -type f \( -perm -111 -o -name "*.dylib" -o -name "*.bundle" \) -print0)

# Verify official Valve libsteam_api.dylib & Mono DllMap for Steam builds
if [[ "$IS_STEAM_BUILD" == "1" ]]; then
    STEAM_DYLIB="$APP_PATH/Contents/PlugIns/libsteam_api.dylib"
    NM_OUT="$(nm -gU "$STEAM_DYLIB")"
    for sym in SteamAPI_Init SteamAPI_RestartAppIfNecessary SteamAPI_Shutdown SteamAPI_RunCallbacks SteamAPI_IsSteamRunning SteamInternal_SteamAPI_Init; do
        if ! echo "$NM_OUT" | grep -q "$sym"; then
            echo "FAIL: $STEAM_DYLIB missing exported symbol: $sym" >&2
            exit 1
        fi
    done
    echo "PASS: Official Valve libsteam_api.dylib exports required SteamAPI_* / SteamInternal_* symbols"

    DLLMAP="$APP_PATH/Contents/Resources/Data/Managed/com.rlabrecque.steamworks.net.dll.config"
    if [[ ! -f "$DLLMAP" ]]; then
        echo "FAIL: Missing Steamworks.NET Mono dllmap config: $DLLMAP" >&2
        exit 1
    fi
    if ! grep -q 'dll="steam_api64"' "$DLLMAP" || ! grep -q 'libsteam_api.dylib' "$DLLMAP"; then
        echo "FAIL: Invalid dllmap in $DLLMAP" >&2
        exit 1
    fi
    echo "PASS: com.rlabrecque.steamworks.net.dll.config maps steam_api64 -> libsteam_api.dylib"
fi

# Verify zero Windows PE files (.exe / native Windows .dll outside Managed CIL assemblies)
BAD_PE="$(find "$APP_PATH" -type f \( -name "*.exe" -o -path "*/Plugins/*.dll" -o -path "*/PlugIns/*.dll" -o -path "*/EmbedRuntime/*.dll" \))"
if [[ -n "$BAD_PE" ]]; then
    echo "FAIL: Found Windows PE/native DLL artifacts inside .app bundle:" >&2
    echo "$BAD_PE" >&2
    exit 1
fi
echo "PASS: Zero Windows PE (.exe/native .dll) files in .app bundle"

# Verify inside-out codesigning
SIGN_CHECKS=(
    "Contents/Frameworks/UnityPlayer.dylib"
    "Contents/Frameworks/libmonobdwgc-2.0.dylib"
    "Contents/Frameworks/libMonoPosixHelper.dylib"
    "Contents/MacOS/Probably Stolen"
)
if [[ "$IS_STEAM_BUILD" == "1" ]]; then
    SIGN_CHECKS=("Contents/PlugIns/libsteam_api.dylib" "${SIGN_CHECKS[@]}")
fi
for rel in "${SIGN_CHECKS[@]}"; do
    codesign --verify --strict "$APP_PATH/$rel"
done
codesign --verify --strict "$APP_PATH"
echo "PASS: codesign --verify --strict succeeded on all binaries and outer .app bundle"

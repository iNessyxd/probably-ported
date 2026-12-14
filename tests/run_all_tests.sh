#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

SUITES=(
    "bash $SCRIPT_DIR/test_source_integrity.sh"
    "bash $SCRIPT_DIR/test_binary_native.sh"
    "bash $SCRIPT_DIR/test_assets_and_shaders.sh"
    "python3 $SCRIPT_DIR/test_settings_and_saves.py"
    "python3 $SCRIPT_DIR/test_live_gameplay_and_fps.py"
)

NAMES=(
    "Source Authenticity & Integrity"
    "Native macOS ARM64 Binary & Bundle"
    "Assets, Metal Shaders & Addressables"
    "Settings Persistence & Save/Load"
    "Live Gameplay, Player.log & FPS"
)

FAILED=0
RESULTS=()

echo "============================================================"
echo "  Probably Stolen — Native macOS ARM64 Verification Suite"
echo "============================================================"

for i in "${!SUITES[@]}"; do
    cmd="${SUITES[$i]}"
    name="${NAMES[$i]}"
    echo ""
    echo "--- Running [$((i+1))/${#SUITES[@]}]: $name ---"
    if eval "$cmd"; then
        RESULTS+=("PASS  | $name")
    else
        RESULTS+=("FAIL  | $name")
        FAILED=1
        echo "ERROR: Suite failed: $name" >&2
    fi
done

echo ""
echo "============================================================"
echo "  Verification Summary"
echo "============================================================"
for r in "${RESULTS[@]}"; do
    echo "  $r"
done
echo "============================================================"

exit "$FAILED"

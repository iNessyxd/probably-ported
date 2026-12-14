#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

DEFAULT_STEAM_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Probably Stolen"
if [[ "${1:-}" == "--write-manifest" ]]; then
    if [[ $# -lt 3 ]]; then
        echo "Usage: $0 --write-manifest <SOURCE_DIR> <OUT_MANIFEST>" >&2
        exit 1
    fi
    SOURCE_DIR="$2"
    OUT_MANIFEST="$3"
    python3 - "$SOURCE_DIR" "$OUT_MANIFEST" <<'PY'
import hashlib, os, sys
source_dir, out_path = sys.argv[1], sys.argv[2]
rows = []
for root, _, files in os.walk(source_dir):
    for name in files:
        if name == ".DS_Store":
            continue
        full = os.path.join(root, name)
        rel = os.path.relpath(full, source_dir).replace(os.sep, "/")
        size = os.path.getsize(full)
        h = hashlib.sha256()
        with open(full, "rb") as fp:
            while chunk := fp.read(1024 * 1024):
                h.update(chunk)
        rows.append((rel, h.hexdigest(), size))
rows.sort(key=lambda r: r[0])
with open(out_path, "w", encoding="utf-8") as out:
    for rel, sha, size in rows:
        out.write(f"{sha}  {size:12d}  {rel}\n")
print(f"Wrote {len(rows)} entries -> {out_path}")
PY
    exit 0
fi

if [[ $# -ge 1 && -n "${1:-}" ]]; then
    SOURCE_DIR="$1"
else
    SOURCE_DIR="${SOURCE_DIR:-$DEFAULT_STEAM_DIR}"
fi
MANIFEST="${BASELINE_MANIFEST:-}"

echo "=== [1/5] Source Authenticity & Integrity Verification ==="
echo "Source dir : $SOURCE_DIR"
if [[ -n "$MANIFEST" ]]; then
    echo "Manifest   : $MANIFEST"
fi

if [[ ! -d "$SOURCE_DIR" ]]; then
    echo "FAIL: Source directory does not exist: $SOURCE_DIR" >&2
    echo "Set SOURCE_DIR=/path/to/Probably\\ Stolen to run source integrity verification." >&2
    exit 1
fi

python3 - "$SOURCE_DIR" "$MANIFEST" <<'PY'
import hashlib
import os
import re
import sys

source_dir = sys.argv[1]
manifest_path = sys.argv[2]
data_dir = os.path.join(source_dir, "Probably Stolen_Data")

required_files = [
    os.path.join(data_dir, "app.info"),
    os.path.join(data_dir, "globalgamemanagers"),
    os.path.join(data_dir, "Managed", "Assembly-CSharp.dll"),
]
for req in required_files:
    if not os.path.isfile(req):
        print(f"FAIL: Missing required game file: {req}", file=sys.stderr)
        sys.exit(1)

app_info = open(os.path.join(data_dir, "app.info"), "r", encoding="utf-8", errors="replace").read()
if "Probably Stolen" not in app_info or "Questing Goose Studio" not in app_info:
    print("FAIL: Source directory is not an official 'Probably Stolen' installation.", file=sys.stderr)
    sys.exit(1)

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

bad = []
for root, dirs, files in os.walk(source_dir):
    for d in dirs:
        dl = d.lower()
        if dl in forbidden_exact or any(s in dl for s in forbidden_substrings):
            bad.append(os.path.relpath(os.path.join(root, d), source_dir))
    for f in files:
        fl = f.lower()
        if fl in forbidden_exact or fl.endswith(".ets") or any(s in fl for s in forbidden_substrings):
            bad.append(os.path.relpath(os.path.join(root, f), source_dir))

if bad:
    print(f"FAIL: Detected non-official Steam emulator / crack files: {sorted(bad)[:10]}", file=sys.stderr)
    sys.exit(1)

sw_dll = os.path.join(data_dir, "Managed", "com.rlabrecque.steamworks.net.dll")
steam_native = os.path.join(data_dir, "Plugins", "x86_64", "steam_api64.dll")
if os.path.isfile(sw_dll) or os.path.isfile(steam_native):
    if not os.path.isfile(steam_native):
        print(f"FAIL: Steam build missing {steam_native}", file=sys.stderr)
        sys.exit(1)
    sw_txt = os.path.join(data_dir, "Plugins", "Steamworks.NET.txt")
    actual_size = os.path.getsize(steam_native)
    if os.path.isfile(sw_txt):
        txt = open(sw_txt, "r", encoding="utf-8", errors="replace").read()
        m = re.search(r"Steam API64 DLL Size:\s*(\d+)", txt)
        if m and actual_size != int(m.group(1)):
            print(f"FAIL: steam_api64.dll size {actual_size} != expected {m.group(1)}", file=sys.stderr)
            sys.exit(1)
    print(f"PASS: Authentic Steam source installation verified (steam_api64.dll={actual_size} bytes)")
else:
    print("PASS: Official DRM-free source installation verified")

if manifest_path:
    if not os.path.isfile(manifest_path):
        print(f"FAIL: Baseline manifest not found: {manifest_path}", file=sys.stderr)
        sys.exit(1)
    expected = {}
    with open(manifest_path, "r", encoding="utf-8") as f:
        for lineno, raw in enumerate(f, 1):
            line = raw.rstrip("\r\n")
            if not line:
                continue
            parts = line.split(None, 2)
            if len(parts) != 3:
                print(f"FAIL: Invalid manifest line {lineno}: {line}", file=sys.stderr)
                sys.exit(1)
            sha, size_str, rel = parts
            expected[rel] = (sha.lower(), int(size_str))

    actual_files = set()
    for root, _, files in os.walk(source_dir):
        for name in files:
            if name == ".DS_Store":
                continue
            full = os.path.join(root, name)
            rel = os.path.relpath(full, source_dir).replace(os.sep, "/")
            actual_files.add(rel)

    expected_files = set(expected.keys())
    missing = sorted(expected_files - actual_files)
    extra = sorted(actual_files - expected_files)
    if missing:
        print(f"FAIL: {len(missing)} missing source file(s): {missing[:10]}", file=sys.stderr)
        sys.exit(1)
    if extra:
        print(f"FAIL: {len(extra)} unexpected extra file(s): {extra[:10]}", file=sys.stderr)
        sys.exit(1)

    mismatches = []
    for rel in sorted(expected_files):
        exp_sha, exp_size = expected[rel]
        full = os.path.join(source_dir, rel)
        actual_size = os.path.getsize(full)
        if actual_size != exp_size:
            mismatches.append(f"{rel}: size {actual_size} != expected {exp_size}")
            continue
        h = hashlib.sha256()
        with open(full, "rb") as fp:
            while chunk := fp.read(1024 * 1024):
                h.update(chunk)
        if h.hexdigest().lower() != exp_sha:
            mismatches.append(f"{rel}: sha256 mismatch")

    if mismatches:
        print(f"FAIL: {len(mismatches)} file integrity mismatch(es): {mismatches[:10]}", file=sys.stderr)
        sys.exit(1)
    print(f"PASS: All {len(expected)} source files match baseline manifest (exact byte sizes + SHA-256).")
PY

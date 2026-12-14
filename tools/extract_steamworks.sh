#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

STEAMWORKS_VERSION="2025.163.0"
ZIP_URL="https://github.com/rlabrecque/Steamworks.NET/releases/download/${STEAMWORKS_VERSION}/Steamworks.NET-Standalone_${STEAMWORKS_VERSION}.zip"
EXPECTED_ZIP_SHA256="6be668d554bbfeebc4059c2bde639b1d6c97113f56908340acac12bcddbb0cfd"
EXPECTED_DYLIB_SHA256="7824c030a7626ac1de9f1c6e03d45276721aa88ac419954b235cccf4546b15b3"

CACHE_DIR="${REPO_ROOT}/.cache/steamworks-${STEAMWORKS_VERSION}"
ZIP_PATH="${CACHE_DIR}/Steamworks.NET-Standalone_${STEAMWORKS_VERSION}.zip"
OUT_DYLIB="${CACHE_DIR}/libsteam_api.dylib"

verify_sha256() {
  local file="$1"
  local expected="$2"
  local actual
  actual="$(shasum -a 256 "$file" | awk '{print $1}')"
  if [[ "$actual" != "$expected" ]]; then
    echo "ERROR: SHA-256 mismatch for $file" >&2
    echo "  Expected: $expected" >&2
    echo "  Actual  : $actual" >&2
    return 1
  fi
}

if [[ -f "$OUT_DYLIB" && "${FORCE_EXTRACT:-0}" != "1" ]]; then
  if [[ "$(lipo -archs "$OUT_DYLIB" 2>/dev/null || true)" == "arm64" ]]; then
    echo "Steamworks SDK ${STEAMWORKS_VERSION} ARM64 libsteam_api.dylib already cached at ${OUT_DYLIB}"
    exit 0
  fi
fi

mkdir -p "${CACHE_DIR}"

if [[ ! -f "${ZIP_PATH}" ]]; then
  echo "Downloading official Steamworks.NET ${STEAMWORKS_VERSION} (Valve Steamworks SDK 1.63)..."
  curl -fL -sS "${ZIP_URL}" -o "${ZIP_PATH}.part"
  mv "${ZIP_PATH}.part" "${ZIP_PATH}"
fi

verify_sha256 "${ZIP_PATH}" "${EXPECTED_ZIP_SHA256}"

TMP_DIR="$(mktemp -d "${CACHE_DIR}/extract.XXXXXX")"
trap 'rm -rf "${TMP_DIR}"' EXIT

unzip -q -o "${ZIP_PATH}" "OSX-Linux-x64/steam_api.bundle/Contents/MacOS/libsteam_api.dylib" -d "${TMP_DIR}"
FAT_DYLIB="${TMP_DIR}/OSX-Linux-x64/steam_api.bundle/Contents/MacOS/libsteam_api.dylib"

verify_sha256 "${FAT_DYLIB}" "${EXPECTED_DYLIB_SHA256}"

lipo "${FAT_DYLIB}" -thin arm64 -output "${OUT_DYLIB}.tmp"
install_name_tool -id "@executable_path/../PlugIns/libsteam_api.dylib" "${OUT_DYLIB}.tmp"
chmod 0755 "${OUT_DYLIB}.tmp"
mv "${OUT_DYLIB}.tmp" "${OUT_DYLIB}"

if [[ "${KEEP_STEAMWORKS_ZIP:-0}" != "1" ]]; then
  rm -f "${ZIP_PATH}"
fi

file "${OUT_DYLIB}"
echo "Extracted official ARM64 libsteam_api.dylib -> ${OUT_DYLIB}"

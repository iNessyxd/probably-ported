#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

UNITY_VERSION="2021.3.45f2"
PKG_URL="https://download.unity3d.com/download_unity/88f88f591b2e/MacEditorInstallerArm64/Unity-2021.3.45f2.pkg"
CACHE_DIR="${REPO_ROOT}/.cache/unity-${UNITY_VERSION}"
PKG_PATH="${CACHE_DIR}/Unity-${UNITY_VERSION}.pkg"
EXPAND_DIR="${CACHE_DIR}/pkg_expanded"
PLAYER_DIR="${CACHE_DIR}/player"

verify_arm64_macho() {
  local bin="$1"
  if [[ ! -f "$bin" ]]; then
    echo "ERROR: Missing Mach-O binary: $bin" >&2
    return 1
  fi
  local archs
  archs="$(lipo -archs "$bin")"
  if [[ "$archs" != "arm64" ]]; then
    if [[ "$archs" == *"arm64"* ]]; then
      echo "Thinning universal binary to arm64: $bin ($archs)"
      lipo -thin arm64 "$bin" -output "${bin}.arm64"
      mv "${bin}.arm64" "$bin"
    else
      echo "ERROR: Binary does not contain arm64 slice: $bin ($archs)" >&2
      return 1
    fi
  fi
  file "$bin"
}

is_player_ready() {
  local app="${PLAYER_DIR}/UnityPlayer.app"
  [[ -f "${app}/Contents/MacOS/UnityPlayer" ]] &&
  [[ -f "${app}/Contents/Frameworks/UnityPlayer.dylib" ]] &&
  [[ -f "${app}/Contents/Frameworks/libmonobdwgc-2.0.dylib" ]] &&
  [[ -f "${app}/Contents/Frameworks/libMonoPosixHelper.dylib" ]] &&
  [[ -f "${app}/Contents/Frameworks/libmono-native.dylib" ]] &&
  [[ -f "${PLAYER_DIR}/MonoBleedingEdge/etc/mono/config" ]] &&
  [[ -f "${PLAYER_DIR}/MonoBleedingEdge/lib/mono/unityjit-macos/mscorlib.dll" ]] &&
  [[ -d "${PLAYER_DIR}/MonoBleedingEdge/lib/mono/unityjit-macos/Facades" ]] &&
  [[ -f "${PLAYER_DIR}/Resources/unity default resources" ]]
}

if is_player_ready && [[ "${FORCE_EXTRACT:-0}" != "1" ]]; then
  echo "Unity ${UNITY_VERSION} ARM64 player already extracted at ${PLAYER_DIR}"
  for b in \
    "${PLAYER_DIR}/UnityPlayer.app/Contents/MacOS/UnityPlayer" \
    "${PLAYER_DIR}/UnityPlayer.app/Contents/Frameworks/UnityPlayer.dylib" \
    "${PLAYER_DIR}/UnityPlayer.app/Contents/Frameworks/libmonobdwgc-2.0.dylib" \
    "${PLAYER_DIR}/UnityPlayer.app/Contents/Frameworks/libMonoPosixHelper.dylib" \
    "${PLAYER_DIR}/UnityPlayer.app/Contents/Frameworks/libmono-native.dylib"; do
    verify_arm64_macho "$b"
  done
  exit 0
fi

mkdir -p "${CACHE_DIR}"

SUPPORT_DIR="${EXPAND_DIR}/Unity.pkg.tmp/Payload/Unity/Unity.app/Contents/PlaybackEngines/MacStandaloneSupport"
if [[ ! -d "${SUPPORT_DIR}/Variations/macos_arm64_player_nondevelopment_mono/UnityPlayer.app" ]]; then
  if [[ ! -f "${PKG_PATH}" ]]; then
    echo "Downloading ${PKG_URL} -> ${PKG_PATH} ..."
    curl -L -C - -o "${PKG_PATH}.part" "${PKG_URL}"
    mv "${PKG_PATH}.part" "${PKG_PATH}"
  else
    echo "Reusing cached ${PKG_PATH}"
  fi

  echo "Expanding ${PKG_PATH} with pkgutil --expand-full ..."
  rm -rf "${EXPAND_DIR}"
  pkgutil --expand-full "${PKG_PATH}" "${EXPAND_DIR}"
fi

SRC_APP="${SUPPORT_DIR}/Variations/macos_arm64_player_nondevelopment_mono/UnityPlayer.app"
SRC_MONO="${SUPPORT_DIR}/MonoBleedingEdge"
SRC_BCL="${EXPAND_DIR}/Unity.pkg.tmp/Payload/Unity/Unity.app/Contents/MonoBleedingEdge/lib/mono/unityjit-macos"

if [[ ! -d "${SRC_APP}" ]]; then
  echo "ERROR: Could not find macos_arm64_player_nondevelopment_mono/UnityPlayer.app in ${EXPAND_DIR}" >&2
  exit 1
fi
if [[ ! -d "${SRC_BCL}" ]]; then
  echo "ERROR: Could not find unityjit-macos BCL at ${SRC_BCL}" >&2
  exit 1
fi

rm -rf "${PLAYER_DIR}"
mkdir -p "${PLAYER_DIR}/Resources"

cp -R "${SRC_APP}" "${PLAYER_DIR}/UnityPlayer.app"
chmod +x "${PLAYER_DIR}/UnityPlayer.app/Contents/MacOS/UnityPlayer"

if [[ -d "${SRC_MONO}" ]]; then
  cp -R "${SRC_MONO}" "${PLAYER_DIR}/MonoBleedingEdge"
else
  echo "ERROR: Missing MonoBleedingEdge at ${SRC_MONO}" >&2
  exit 1
fi

mkdir -p "${PLAYER_DIR}/MonoBleedingEdge/lib/mono"
cp -R "${SRC_BCL}" "${PLAYER_DIR}/MonoBleedingEdge/lib/mono/unityjit-macos"

cp "${PLAYER_DIR}/UnityPlayer.app/Contents/Resources/unity default resources" "${PLAYER_DIR}/Resources/unity default resources"

for b in \
  "${PLAYER_DIR}/UnityPlayer.app/Contents/MacOS/UnityPlayer" \
  "${PLAYER_DIR}/UnityPlayer.app/Contents/Frameworks/UnityPlayer.dylib" \
  "${PLAYER_DIR}/UnityPlayer.app/Contents/Frameworks/libmonobdwgc-2.0.dylib" \
  "${PLAYER_DIR}/UnityPlayer.app/Contents/Frameworks/libMonoPosixHelper.dylib" \
  "${PLAYER_DIR}/UnityPlayer.app/Contents/Frameworks/libmono-native.dylib"; do
  verify_arm64_macho "$b"
done

if [[ "${KEEP_UNITY_PKG:-0}" != "1" ]]; then
  echo "Cleaning up temporary pkg and expanded tree to save disk space..."
  rm -rf "${EXPAND_DIR}" "${PKG_PATH}" "${PKG_PATH}.part"
fi

echo "Extracted Unity ${UNITY_VERSION} ARM64 player successfully -> ${PLAYER_DIR}"

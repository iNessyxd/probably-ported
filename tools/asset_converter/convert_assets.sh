#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 3 ]]; then
  echo "Usage: $0 <source_data_dir> <player_resources_dir> <out_data_dir>" >&2
  exit 1
fi

SOURCE_DATA_DIR="$1"
PLAYER_RESOURCES_DIR="$2"
OUT_DATA_DIR="$3"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
TRANSPILER_DIR="${REPO_ROOT}/tools/shader_transpiler"
CACHE_DIR="${REPO_ROOT}/.cache"
TPK_PATH="${CACHE_DIR}/classdata.tpk"
HLSLCC_LIB="${TRANSPILER_DIR}/build/libhlslcc_bridge.dylib"

if [[ ! -d "${SOURCE_DATA_DIR}" ]]; then
  echo "ERROR: source_data_dir does not exist: ${SOURCE_DATA_DIR}" >&2
  exit 1
fi
if [[ ! -f "${PLAYER_RESOURCES_DIR}/unity default resources" ]]; then
  echo "ERROR: Missing 'unity default resources' in ${PLAYER_RESOURCES_DIR}" >&2
  exit 1
fi

if [[ ! -f "${TPK_PATH}" ]]; then
  mkdir -p "${CACHE_DIR}"
  echo "Downloading UABEA classdata.tpk -> ${TPK_PATH} ..."
  curl -L -sS "https://raw.githubusercontent.com/nesrak1/UABEA/master/ReleaseFiles/classdata.tpk" -o "${TPK_PATH}.part"
  mv "${TPK_PATH}.part" "${TPK_PATH}"
fi

if [[ ! -f "${HLSLCC_LIB}" ]]; then
  "${TRANSPILER_DIR}/build_hlslcc.sh"
fi

dotnet run --project "${TRANSPILER_DIR}/AssetConverter/AssetConverter.csproj" -c Release -- \
  convert "${SOURCE_DATA_DIR}" "${PLAYER_RESOURCES_DIR}" "${OUT_DATA_DIR}" "${TPK_PATH}" "${TRANSPILER_DIR}/build"

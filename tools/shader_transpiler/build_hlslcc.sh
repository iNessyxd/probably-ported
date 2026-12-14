#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
VENDOR_DIR="${SCRIPT_DIR}/vendor/HLSLcc"
BUILD_DIR="${SCRIPT_DIR}/build"
OBJ_DIR="${BUILD_DIR}/obj"
OUT_DYLIB="${BUILD_DIR}/libhlslcc_bridge.dylib"

if [[ ! -d "${VENDOR_DIR}/src" ]]; then
  echo "Cloning Unity-Technologies/HLSLcc into ${VENDOR_DIR} ..."
  mkdir -p "${SCRIPT_DIR}/vendor"
  git clone --depth 1 https://github.com/Unity-Technologies/HLSLcc.git "${VENDOR_DIR}"
fi

mkdir -p "${OBJ_DIR}"

CFLAGS=(-arch arm64 -O2 -fPIC)
CXXFLAGS=(-arch arm64 -std=c++11 -O2 -fPIC -Wno-deprecated-declarations -Wno-writable-strings)
INCLUDES=(
  -I "${VENDOR_DIR}"
  -I "${VENDOR_DIR}/include"
  -I "${VENDOR_DIR}/src"
  -I "${VENDOR_DIR}/src/cbstring"
  -I "${VENDOR_DIR}/src/internal_includes"
)

OBJS=()

for f in "${VENDOR_DIR}/src/cbstring/bsafe.c" "${VENDOR_DIR}/src/cbstring/bstraux.c" "${VENDOR_DIR}/src/cbstring/bstrlib.c"; do
  obj="${OBJ_DIR}/$(basename "$f" .c).o"
  if [[ ! -f "$obj" || "$f" -nt "$obj" ]]; then
    clang "${CFLAGS[@]}" -c "$f" -I "${VENDOR_DIR}/src/cbstring" -o "$obj"
  fi
  OBJS+=("$obj")
done

for f in "${VENDOR_DIR}/src"/*.cpp; do
  obj="${OBJ_DIR}/$(basename "$f" .cpp).o"
  if [[ ! -f "$obj" || "$f" -nt "$obj" ]]; then
    clang++ "${CXXFLAGS[@]}" -c "$f" "${INCLUDES[@]}" -o "$obj"
  fi
  OBJS+=("$obj")
done

BRIDGE_SRC="${SCRIPT_DIR}/hlslcc_bridge.cpp"
BRIDGE_OBJ="${OBJ_DIR}/hlslcc_bridge.o"
if [[ ! -f "${BRIDGE_OBJ}" || "${BRIDGE_SRC}" -nt "${BRIDGE_OBJ}" ]]; then
  clang++ "${CXXFLAGS[@]}" -c "${BRIDGE_SRC}" "${INCLUDES[@]}" -o "${BRIDGE_OBJ}"
fi
OBJS+=("${BRIDGE_OBJ}")

clang++ -arch arm64 -shared -O2 "${OBJS[@]}" -o "${OUT_DYLIB}" -install_name "@rpath/libhlslcc_bridge.dylib"
file "${OUT_DYLIB}"
echo "Built ${OUT_DYLIB}"

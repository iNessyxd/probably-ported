#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
APP_PATH="${APP_PATH:-$REPO_ROOT/dist/Probably Stolen.app}"
DATA_DIR="${DATA_DIR:-$APP_PATH/Contents/Resources/Data}"

echo "=== [3/5] Assets, Shaders (Metal) & Addressables Verification ==="
echo "Data dir   : $DATA_DIR"

if [[ ! -d "$DATA_DIR" ]]; then
    echo "FAIL: Data directory not found: $DATA_DIR" >&2
    exit 1
fi

python3 - "$DATA_DIR" <<'PY'
import base64
import json
import os
import re
import struct
import sys

data_dir = sys.argv[1]

def lz4_decompress(src: bytes, uncompressed_size: int) -> bytes:
    out = bytearray()
    i = 0
    n = len(src)
    while i < n:
        token = src[i]
        i += 1
        lit_len = token >> 4
        if lit_len == 15:
            while True:
                b = src[i]
                i += 1
                lit_len += b
                if b != 255:
                    break
        out.extend(src[i : i + lit_len])
        i += lit_len
        if i >= n:
            break
        offset = src[i] | (src[i + 1] << 8)
        i += 2
        if offset == 0:
            raise ValueError("Invalid LZ4 match offset 0")
        match_len = (token & 0x0F) + 4
        if (token & 0x0F) == 15:
            while True:
                b = src[i]
                i += 1
                match_len += b
                if b != 255:
                    break
        for _ in range(match_len):
            out.append(out[-offset])
    if len(out) != uncompressed_size:
        raise ValueError(f"LZ4 decompressed size {len(out)} != expected {uncompressed_size}")
    return bytes(out)

def parse_serialized_file(data: bytes):
    fmt = struct.unpack(">I", data[8:12])[0]
    if fmt < 22:
        raise ValueError(f"Unsupported SerializedFile format {fmt}")
    meta_size, file_size, data_off, _ = struct.unpack(">IQQQ", data[20:48])
    pos = 48
    end = data.index(b"\x00", pos)
    ver = data[pos:end].decode("ascii")
    pos = end + 1
    target_platform = struct.unpack("<i", data[pos : pos + 4])[0]
    pos += 4
    enable_tt = data[pos]
    pos += 1
    type_count = struct.unpack("<i", data[pos : pos + 4])[0]
    pos += 4
    types = []
    for _ in range(type_count):
        class_id = struct.unpack("<i", data[pos : pos + 4])[0]
        pos += 4 + 1 + 2
        if class_id == 114:
            pos += 16
        pos += 16
        if enable_tt:
            node_cnt, str_buf_len = struct.unpack("<ii", data[pos : pos + 8])
            pos += 8 + node_cnt * 32 + str_buf_len
            dep_cnt = struct.unpack("<i", data[pos : pos + 4])[0]
            pos += 4 + dep_cnt * 4
        types.append(class_id)
    obj_count = struct.unpack("<i", data[pos : pos + 4])[0]
    pos += 4
    objs = []
    for _ in range(obj_count):
        pos = (pos + 3) & ~3
        path_id = struct.unpack("<q", data[pos : pos + 8])[0]
        pos += 8
        byte_start = struct.unpack("<Q", data[pos : pos + 8])[0]
        pos += 8
        byte_size = struct.unpack("<I", data[pos : pos + 4])[0]
        pos += 4
        type_idx = struct.unpack("<i", data[pos : pos + 4])[0]
        pos += 4
        objs.append((path_id, types[type_idx], data_off + byte_start, byte_size))
    return ver, target_platform, objs

def extract_shader_blobs(b: bytes):
    n = len(b)
    matches = []
    for p in range(0, n - 40, 4):
        nplat = struct.unpack("<I", b[p : p + 4])[0]
        if not (1 <= nplat <= 16):
            continue
        cur = p + 4
        if cur + 4 * nplat > n:
            continue
        plats = struct.unpack(f"<{nplat}I", b[cur : cur + 4 * nplat])
        if not all(0 <= x <= 64 for x in plats):
            continue
        cur += 4 * nplat
        try:
            def read_2d():
                nonlocal cur
                outer = struct.unpack("<I", b[cur : cur + 4])[0]
                cur += 4
                if outer != nplat:
                    raise ValueError
                arr = []
                for _ in range(outer):
                    inner = struct.unpack("<I", b[cur : cur + 4])[0]
                    cur += 4
                    if inner > 128 or cur + 4 * inner > n:
                        raise ValueError
                    arr.append(struct.unpack(f"<{inner}I", b[cur : cur + 4 * inner]))
                    cur += 4 * inner
                return arr

            offsets = read_2d()
            clens = read_2d()
            dlens = read_2d()
            blob_len = struct.unpack("<I", b[cur : cur + 4])[0]
            cur += 4
            if cur + blob_len > n:
                continue
            for o_row, c_row in zip(offsets, clens):
                if len(o_row) != len(c_row):
                    raise ValueError
                for o, c in zip(o_row, c_row):
                    if o + c > blob_len:
                        raise ValueError
            blob = b[cur : cur + blob_len]
            cur += (blob_len + 3) & ~3
            if cur + 4 > n:
                continue
            nstage = struct.unpack("<I", b[cur : cur + 4])[0]
            cur += 4
            if nstage != nplat or cur + 4 * nstage > n:
                continue
            stage_counts = struct.unpack(f"<{nstage}I", b[cur : cur + 4 * nstage])
            cur += 4 * nstage
            if cur + 8 > n:
                continue
            ndep = struct.unpack("<I", b[cur : cur + 4])[0]
            cur += 4
            if ndep > 128 or cur + 12 * ndep + 8 > n:
                continue
            cur += 12 * ndep
            ntex = struct.unpack("<I", b[cur : cur + 4])[0]
            cur += 4
            if ntex > 128:
                continue
            for _ in range(ntex):
                slen = struct.unpack("<I", b[cur : cur + 4])[0]
                cur += 4
                if slen > 256 or cur + ((slen + 3) & ~3) + 12 > n:
                    raise ValueError
                cur += ((slen + 3) & ~3) + 12
            if cur + 4 != n:
                continue
            is_baked = struct.unpack("<I", b[cur : cur + 4])[0]
            if is_baked not in (0, 1):
                continue
            matches.append((plats, offsets, clens, dlens, blob, stage_counts))
        except (ValueError, struct.error):
            continue
    if len(matches) != 1:
        raise ValueError(f"Expected 1 Shader blob layout match, got {len(matches)}")
    return matches[0]

def fail(msg):
    print(f"FAIL: {msg}", file=sys.stderr)
    sys.exit(1)

# 1. Verify TargetPlatform == 2 (StandaloneOSX) on core asset files
core_assets = [
    "globalgamemanagers",
    "globalgamemanagers.assets",
    "resources.assets",
    "sharedassets0.assets",
    "sharedassets1.assets",
    "level0",
    "level1",
]
parsed_cache = {}
for fname in core_assets:
    fpath = os.path.join(data_dir, fname)
    if not os.path.isfile(fpath):
        fail(f"Missing asset file: {fpath}")
    with open(fpath, "rb") as f:
        raw = f.read()
    ver, tp, objs = parse_serialized_file(raw)
    if tp != 2:
        fail(f"{fname}: TargetPlatform={tp}, expected 2 (StandaloneOSX)")
    parsed_cache[fname] = (raw, objs)
print(f"PASS: TargetPlatform=2 (StandaloneOSX) verified on all {len(core_assets)} core asset/level files")

# 2. Verify BuildSettings.m_GraphicsAPIs == [16] (Metal) in globalgamemanagers
ggm_raw, ggm_objs = parsed_cache["globalgamemanagers"]
bs_objs = [o for o in ggm_objs if o[1] == 141]
if len(bs_objs) != 1:
    fail(f"Expected 1 BuildSettings object in globalgamemanagers, found {len(bs_objs)}")
_, _, off, sz = bs_objs[0]
bs_blob = ggm_raw[off : off + sz]
p = 0
for _ in range(4):  # scenes, preloadedPlugins, enabledVRDevices, buildTags
    cnt = struct.unpack("<i", bs_blob[p : p + 4])[0]
    p += 4
    for _ in range(cnt):
        slen = struct.unpack("<i", bs_blob[p : p + 4])[0]
        p += 4 + ((slen + 3) & ~3)
p += 16 + 16  # GUID (16) + bools (16)
ver_len = struct.unpack("<i", bs_blob[p : p + 4])[0]
p += 4 + ((ver_len + 3) & ~3)
api_cnt = struct.unpack("<i", bs_blob[p : p + 4])[0]
p += 4
apis = list(struct.unpack(f"<{api_cnt}i", bs_blob[p : p + 4 * api_cnt]))
if apis != [16]:
    fail(f"BuildSettings.m_GraphicsAPIs={apis}, expected [16] (Metal)")
print("PASS: BuildSettings.m_GraphicsAPIs = [16] (Metal)")

# 3. Verify all 52 shaders in resources.assets, sharedassets0.assets, sharedassets1.assets
expected_shader_counts = {
    "resources.assets": 19,
    "sharedassets0.assets": 3,
    "sharedassets1.assets": 30,
}
total_shaders = 0
total_metal_subprogs = 0
for fname, exp_cnt in expected_shader_counts.items():
    raw, objs = parsed_cache[fname]
    shaders = [o for o in objs if o[1] == 48]
    if len(shaders) != exp_cnt:
        fail(f"{fname}: found {len(shaders)} shaders, expected {exp_cnt}")
    for pid, _, off, sz in shaders:
        total_shaders += 1
        sb = raw[off : off + sz]
        plats, offsets, clens, dlens, blob, _ = extract_shader_blobs(sb)
        if 14 not in plats:
            fail(f"{fname} shader pid={pid}: platforms={plats} missing Metal (14)")
        if list(plats) == [4]:
            fail(f"{fname} shader pid={pid}: still DXBC-only platforms=[4]")
        metal_idx = list(plats).index(14)
        chunks = [
            lz4_decompress(blob[o : o + c], d)
            for o, c, d in zip(offsets[metal_idx], clens[metal_idx], dlens[metal_idx])
        ]
        if not chunks:
            fail(f"{fname} shader pid={pid}: Metal blob has 0 segments")
        num_prog = struct.unpack("<i", chunks[0][:4])[0]
        if num_prog <= 0:
            fail(f"{fname} shader pid={pid}: Metal blob has {num_prog} subprograms")
        rp = 4
        for sp_idx in range(num_prog):
            poff, plen, pseg = struct.unpack("<III", chunks[0][rp : rp + 12])
            rp += 12
            if pseg >= len(chunks) or poff + plen > len(chunks[pseg]):
                fail(f"{fname} shader pid={pid} subprog[{sp_idx}]: segment {pseg} offset {poff}+{plen} out of bounds")
            sp = chunks[pseg][poff : poff + plen]
            magic, gpu_type = struct.unpack("<ii", sp[:8])
            if magic != 202012090:
                fail(f"{fname} shader pid={pid} subprog[{sp_idx}]: bad magic {magic}")
            if gpu_type in (15, 16, 17, 18):
                fail(f"{fname} shader pid={pid} subprog[{sp_idx}]: found DXBC gpuType={gpu_type} inside Metal platform blob")
            if gpu_type in (23, 24):
                total_metal_subprogs += 1
                if b"\xfe\xca\x0d\xf0" not in sp and b"metal_stdlib" not in sp and b"xlatMtlMain" not in sp:
                    fail(f"{fname} shader pid={pid} subprog[{sp_idx}]: MetalVS/FS missing 0xF00DCAFE / metal_stdlib / xlatMtlMain payload")

if total_shaders != 52 or total_metal_subprogs == 0:
    fail(f"Unexpected shader totals: shaders={total_shaders}, metal_subprogs={total_metal_subprogs}")
print(f"PASS: All {total_shaders} shaders verified (Platforms includes 14=Metal, 0 DXBC-only, {total_metal_subprogs} MetalVS/FS subprograms valid)")

# 4. Verify built-in Metal resources (unity default resources & unity_builtin_extra)
for res_name in ["Resources/unity default resources", "Resources/unity_builtin_extra"]:
    rpath = os.path.join(data_dir, res_name)
    if not os.path.isfile(rpath):
        fail(f"Missing built-in resource file: {rpath}")
    with open(rpath, "rb") as f:
        rraw = f.read()
    rver, rtp, robjs = parse_serialized_file(rraw)
    if rtp != 2:
        fail(f"{res_name}: TargetPlatform={rtp}, expected 2 (StandaloneOSX)")
    if res_name.endswith("unity_builtin_extra"):
        b_shaders = [o for o in robjs if o[1] == 48]
        if len(b_shaders) < 40:
            fail(f"{res_name}: expected >= 40 built-in shaders, found {len(b_shaders)}")
        metal_hits = 0
        for pid, _, off, sz in b_shaders:
            plats, offsets, clens, dlens, blob, _ = extract_shader_blobs(rraw[off : off + sz])
            if 14 not in plats:
                fail(f"{res_name} shader pid={pid}: missing Metal (14) in platforms={plats}")
            midx = list(plats).index(14)
            for o, c, d in zip(offsets[midx], clens[midx], dlens[midx]):
                decomp = lz4_decompress(blob[o : o + c], d)
                if b"metal_stdlib" in decomp or b"xlatMtlMain" in decomp:
                    metal_hits += 1
        if metal_hits == 0:
            fail(f"{res_name}: no Metal MSL subprograms detected")
print("PASS: Built-in resources (unity default resources & unity_builtin_extra) are StandaloneOSX Metal-capable")

# 5. Verify Addressables settings.json, catalog.json, and all 13 StandaloneOSX .bundle files
aa_dir = os.path.join(data_dir, "StreamingAssets/aa")
settings_path = os.path.join(aa_dir, "settings.json")
catalog_path = os.path.join(aa_dir, "catalog.json")
osx_bundles_dir = os.path.join(aa_dir, "StandaloneOSX")

if not os.path.isfile(settings_path) or not os.path.isfile(catalog_path):
    fail("Missing StreamingAssets/aa/settings.json or catalog.json")
if not os.path.isdir(osx_bundles_dir):
    fail(f"Missing StandaloneOSX bundles directory: {osx_bundles_dir}")

with open(settings_path, "r", encoding="utf-8") as f:
    aa_settings = json.load(f)
if aa_settings.get("m_buildTarget") != "StandaloneOSX":
    fail(f"settings.json m_buildTarget={aa_settings.get('m_buildTarget')!r}, expected 'StandaloneOSX'")

with open(catalog_path, "r", encoding="utf-8") as f:
    cat = json.load(f)

internal_ids = cat.get("m_InternalIds", [])
bundle_ids = [x for x in internal_ids if x.endswith(".bundle")]
if len(bundle_ids) != 13:
    fail(f"Expected 13 bundle internal IDs in catalog.json, found {len(bundle_ids)}")
for bid in internal_ids:
    if "StandaloneWindows64" in bid or "\\" in bid:
        fail(f"catalog.json still contains Windows path/separator in m_InternalIds: {bid}")
    if bid.endswith(".bundle") and "/StandaloneOSX/" not in bid:
        fail(f"catalog.json bundle ID missing /StandaloneOSX/: {bid}")

extra_raw = base64.b64decode(cat["m_ExtraDataString"])
pos = 0
extra_jsons = []
while pos < len(extra_raw):
    t = extra_raw[pos]
    pos += 1
    al = extra_raw[pos]
    pos += 1 + al
    cl = extra_raw[pos]
    pos += 1 + cl
    jl = struct.unpack_from("<I", extra_raw, pos)[0]
    pos += 4
    if t == 7:
        extra_jsons.append(json.loads(extra_raw[pos : pos + jl].decode("utf-16-le")))
    pos += jl
if len(extra_jsons) != 13:
    fail(f"Expected 13 bundle AssetBundleRequestOptions records in m_ExtraDataString, found {len(extra_jsons)}")

actual_bundle_files = sorted(f for f in os.listdir(osx_bundles_dir) if f.endswith(".bundle"))
if len(actual_bundle_files) != 13:
    fail(f"Expected 13 .bundle files in {osx_bundles_dir}, found {len(actual_bundle_files)}")

actual_sizes = sorted(os.path.getsize(os.path.join(osx_bundles_dir, f)) for f in actual_bundle_files)
catalog_sizes = sorted(int(entry["m_BundleSize"]) for entry in extra_jsons)
if actual_sizes != catalog_sizes:
    fail(f"catalog.json m_BundleSize values {catalog_sizes} do not match actual StandaloneOSX bundle sizes {actual_sizes}")

# Parse each UnityFS bundle and check inner SerializedFile TargetPlatform == 2
for bname in actual_bundle_files:
    bpath = os.path.join(osx_bundles_dir, bname)
    with open(bpath, "rb") as f:
        b = f.read()
    if not b.startswith(b"UnityFS\x00"):
        fail(f"{bname}: not a UnityFS bundle")
    p = b.index(b"\x00") + 1
    fmt_ver = struct.unpack(">I", b[p : p + 4])[0]
    p += 4
    for _ in range(2):
        p = b.index(b"\x00", p) + 1
    _, comp_info_sz, uncomp_info_sz, flags = struct.unpack(">QIII", b[p : p + 20])
    p += 20
    if fmt_ver >= 7:
        p = (p + 15) & ~15
    comp_info = b[-comp_info_sz:] if (flags & 0x80) else b[p : p + comp_info_sz]
    if not (flags & 0x80):
        p += comp_info_sz
    if flags & 0x200:
        p = (p + 15) & ~15
    ctype = flags & 0x3F
    info_bytes = lz4_decompress(comp_info, uncomp_info_sz) if ctype in (2, 3) else comp_info
    ip = 16
    num_blocks = struct.unpack(">i", info_bytes[ip : ip + 4])[0]
    ip += 4
    blocks = [struct.unpack(">IIH", info_bytes[ip + 10 * k : ip + 10 * (k + 1)]) for k in range(num_blocks)]
    ip += 10 * num_blocks
    num_nodes = struct.unpack(">i", info_bytes[ip : ip + 4])[0]
    ip += 4
    nodes = []
    for _ in range(num_nodes):
        n_off, n_sz, n_flags = struct.unpack(">QQI", info_bytes[ip : ip + 20])
        ip += 20
        n_end = info_bytes.index(b"\x00", ip)
        n_name = info_bytes[ip:n_end].decode("utf-8")
        ip = n_end + 1
        nodes.append((n_off, n_sz, n_flags, n_name))
    raw_bundle = bytearray()
    dp = p
    for u_sz, c_sz, b_flags in blocks:
        bc = b_flags & 0x3F
        chunk = b[dp : dp + c_sz]
        dp += c_sz
        raw_bundle.extend(lz4_decompress(chunk, u_sz) if bc in (2, 3) else chunk)
    sf_checked = 0
    for n_off, n_sz, n_flags, n_name in nodes:
        if n_flags & 4:
            _, ntp, _ = parse_serialized_file(bytes(raw_bundle[n_off : n_off + n_sz]))
            if ntp != 2:
                fail(f"{bname} ({n_name}): TargetPlatform={ntp}, expected 2 (StandaloneOSX)")
            sf_checked += 1
    if sf_checked == 0:
        fail(f"{bname}: no SerializedFile node found inside bundle")

print(f"PASS: Addressables migrated cleanly (settings=StandaloneOSX, catalog=/StandaloneOSX/, all {len(actual_bundle_files)} bundles TargetPlatform=2 & sizes match)")
PY

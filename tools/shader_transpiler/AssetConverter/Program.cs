using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using K4os.Compression.LZ4;

internal static class HlslccNative
{
    private const string LibName = "libhlslcc_bridge.dylib";

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int hlslcc_translate_dxbc_to_metal(
        byte[] dxbcBytes,
        uint dxbcLen,
        uint flags,
        out IntPtr outSource,
        out IntPtr outReflectionJson,
        out IntPtr outError);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void hlslcc_free_string(IntPtr p);
}

internal class MergedVar
{
    public string Name = "";
    public int ParamType;
    public int Rows;
    public int Cols;
    public int IsMatrix;
    public int ArraySize;
    public int Offset;
    public int SizeBytes => (IsMatrix != 0 ? Cols * 16 : Cols * 4) * Math.Max(1, ArraySize);
}

internal class MergedStruct
{
    public string Name = "";
    public int Offset;
    public int ArraySize;
    public int StructSize;
    public List<MergedVar> Members = new();
}

internal class MergedCB
{
    public string Name = "";
    public int Size;
    public List<MergedVar> Vars = new();
    public List<MergedStruct> Structs = new();
}

internal class MergedTex
{
    public string Name = "";
    public int Index;
    public int SamplerIndex;
    public bool Multisampled;
    public int Dim;
}

internal class MergedBuf
{
    public string Name = "";
    public int Index;
}

internal class MergedParams
{
    public Dictionary<string, MergedCB> CBs = new();
    public Dictionary<string, int> CBBindings = new();
    public List<MergedTex> Textures = new();
    public List<MergedBuf> Buffers = new();
    public HashSet<int> Samplers = new();
}

internal class Program
{
    const uint HLSLCC_FLAG_REMOVE_UNUSED_GLOBALS = 0x10000;
    const uint HLSLCC_FLAG_TRANSLATE_MATRICES = 0x20000;
    const uint HLSLCC_FLAG_METAL_SHADOW_SAMPLER_LINEAR = 0x80000;
    const int SUBPROGRAM_MAGIC = 202012090;
    const uint METAL_HEADER_MAGIC = 0xF00DCAFE;

    static int Main(string[] args)
    {
        if (args.Length < 6 || args[0] != "convert")
        {
            Console.Error.WriteLine("Usage: AssetConverter convert <source_data_dir> <player_resources_dir> <out_data_dir> <tpk_path> <hlslcc_lib_dir>");
            return 1;
        }

        string sourceDataDir = Path.GetFullPath(args[1]);
        string playerResDir = Path.GetFullPath(args[2]);
        string outDataDir = Path.GetFullPath(args[3]);
        string tpkPath = Path.GetFullPath(args[4]);
        string hlslccLibDir = Path.GetFullPath(args[5]);

        NativeLibrary.SetDllImportResolver(typeof(HlslccNative).Assembly, (name, asm, path) =>
        {
            if (name == "libhlslcc_bridge.dylib")
                return NativeLibrary.Load(Path.Combine(hlslccLibDir, name));
            return IntPtr.Zero;
        });

        Console.WriteLine($"[AssetConverter] Source: {sourceDataDir}");
        Console.WriteLine($"[AssetConverter] Player Resources: {playerResDir}");
        Console.WriteLine($"[AssetConverter] Output: {outDataDir}");

        CopyBaseDataDirectory(sourceDataDir, playerResDir, outDataDir);

        var am = new AssetsManager();
        am.LoadClassPackage(tpkPath);

        int totalShadersConverted = 0;
        int totalSubprogramsConverted = 0;

        // 1. Convert shaders and set TargetPlatform=2 & BuildSettings.m_GraphicsAPIs=[16]
        string[] assetFiles = new[]
        {
            "globalgamemanagers",
            "globalgamemanagers.assets",
            "resources.assets",
            "sharedassets0.assets",
            "sharedassets1.assets",
            "level0",
            "level1",
            Path.Combine("Resources", "unity_builtin_extra")
        };

        foreach (var relPath in assetFiles)
        {
            string fullPath = Path.Combine(outDataDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Expected asset file missing: {fullPath}");

            string tmpPath = fullPath + ".tmp";
            var inst = am.LoadAssetsFile(fullPath, false);
            am.LoadClassDatabaseFromPackage(inst.file.Metadata.UnityVersion);

            inst.file.Metadata.TargetPlatform = 2; // StandaloneOSX

            if (relPath == "globalgamemanagers")
            {
                foreach (var info in inst.file.AssetInfos)
                {
                    if (info.TypeId == (int)AssetClassID.BuildSettings)
                    {
                        var bf = am.GetBaseField(inst, info);
                        var apis = bf["m_GraphicsAPIs.Array"];
                        var templateField = apis.TemplateField.Children[1]; // int32 element
                        var metalApiField = ValueBuilder.DefaultValueFieldFromTemplate(templateField);
                        metalApiField.AsInt = 16; // Metal
                        apis.Children.Clear();
                        apis.Children.Add(metalApiField);
                        info.SetNewData(bf);
                        Console.WriteLine("[AssetConverter] Updated BuildSettings.m_GraphicsAPIs = [16] (Metal)");
                    }
                }
            }

            var shaders = inst.file.GetAssetsOfType(AssetClassID.Shader);
            foreach (var shInfo in shaders)
            {
                var bf = am.GetBaseField(inst, shInfo);
                int subCount = ConvertShaderToMetal(bf, relPath);
                totalShadersConverted++;
                totalSubprogramsConverted += subCount;
                shInfo.SetNewData(bf);
            }

            using (var writer = new AssetsFileWriter(tmpPath))
            {
                inst.file.Write(writer);
            }
            am.UnloadAllAssetsFiles(true);
            File.Move(tmpPath, fullPath, true);
            Console.WriteLine($"[AssetConverter] Wrote {relPath} (TargetPlatform=2, Shaders={shaders.Count})");
        }

        // 2. Verify PathIDs referenced in Resources/unity default resources exist
        VerifyDefaultResourcePathIds(outDataDir, tpkPath);

        // 3. Migrate StreamingAssets/aa/
        MigrateAddressables(sourceDataDir, outDataDir);

        // 4. Post-write validation across all output files
        ValidateConvertedData(outDataDir, tpkPath);

        Console.WriteLine($"[AssetConverter] SUCCESS: {totalShadersConverted} shaders ({totalSubprogramsConverted} Metal subprograms) converted & verified.");
        return 0;
    }

    static void CopyBaseDataDirectory(string sourceDataDir, string playerResDir, string outDataDir)
    {
        Directory.CreateDirectory(outDataDir);

        // Copy root files
        foreach (var file in Directory.GetFiles(sourceDataDir))
        {
            string name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(outDataDir, name), true);
        }

        // Copy Managed/ cleanly without patching (M2 handles Managed patching)
        string srcManaged = Path.Combine(sourceDataDir, "Managed");
        string dstManaged = Path.Combine(outDataDir, "Managed");
        if (Directory.Exists(srcManaged))
            CopyDirectoryRecursive(srcManaged, dstManaged);

        // Copy Resources/ and replace unity default resources with Metal-enabled version
        string srcRes = Path.Combine(sourceDataDir, "Resources");
        string dstRes = Path.Combine(outDataDir, "Resources");
        if (Directory.Exists(srcRes))
            CopyDirectoryRecursive(srcRes, dstRes);
        Directory.CreateDirectory(dstRes);

        string playerDefaultRes = Path.Combine(playerResDir, "unity default resources");
        if (!File.Exists(playerDefaultRes))
            throw new FileNotFoundException($"Missing Metal player 'unity default resources' at {playerDefaultRes}");
        File.Copy(playerDefaultRes, Path.Combine(dstRes, "unity default resources"), true);
        Console.WriteLine("[AssetConverter] Replaced Resources/unity default resources with macOS Metal version");

        // Copy StreamingAssets/ excluding Windows64 bundles (we migrate into StandaloneOSX/)
        string srcStreaming = Path.Combine(sourceDataDir, "StreamingAssets");
        string dstStreaming = Path.Combine(outDataDir, "StreamingAssets");
        if (Directory.Exists(srcStreaming))
        {
            if (Directory.Exists(dstStreaming))
                Directory.Delete(dstStreaming, true);
            CopyDirectoryRecursive(srcStreaming, dstStreaming);
            string winBundles = Path.Combine(dstStreaming, "aa", "StandaloneWindows64");
            if (Directory.Exists(winBundles))
                Directory.Delete(winBundles, true);
        }
    }

    static void CopyDirectoryRecursive(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(src))
            CopyDirectoryRecursive(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    static int ConvertShaderToMetal(AssetTypeValueField bf, string assetFileName)
    {
        string shName = bf["m_ParsedForm"]["m_Name"].AsString;
        var platsField = bf["platforms.Array"];
        var plats = platsField.Children.Select(c => c.AsInt).ToArray();
        if (plats.Length != 1 || plats[0] != 4)
            throw new InvalidOperationException($"Unexpected platforms [{string.Join(",", plats)}] in {assetFileName} shader {shName}");

        var offs = bf["offsets.Array"][0]["Array"].Children.Select(c => c.AsUInt).ToArray();
        var compLen = bf["compressedLengths.Array"][0]["Array"].Children.Select(c => c.AsUInt).ToArray();
        var decompLen = bf["decompressedLengths.Array"][0]["Array"].Children.Select(c => c.AsUInt).ToArray();
        byte[] oldBlob = bf["compressedBlob.Array"].AsByteArray;

        byte[][] chunks = new byte[offs.Length][];
        for (int c = 0; c < offs.Length; c++)
        {
            chunks[c] = new byte[decompLen[c]];
            int dec = LZ4Codec.Decode(oldBlob, (int)offs[c], (int)compLen[c], chunks[c], 0, chunks[c].Length);
            if (dec != chunks[c].Length)
                throw new InvalidDataException($"LZ4 decode mismatch in {shName} chunk {c}: {dec} != {chunks[c].Length}");
        }

        var oldEntries = new List<(uint off, uint len, uint seg)>();
        using (var ms = new MemoryStream(chunks[0]))
        using (var br = new BinaryReader(ms))
        {
            uint n = br.ReadUInt32();
            for (int i = 0; i < (int)n; i++)
                oldEntries.Add((br.ReadUInt32(), br.ReadUInt32(), br.ReadUInt32()));
        }

        uint hlslccFlags = HLSLCC_FLAG_REMOVE_UNUSED_GLOBALS | HLSLCC_FLAG_TRANSLATE_MATRICES | HLSLCC_FLAG_METAL_SHADOW_SAMPLER_LINEAR;
        var newEntriesData = new List<byte[]>();
        var transpileCache = new Dictionary<(uint oldBlobIdx, uint oldPbiIdx), (uint newBlobIdx, uint newParamIdx)>();
        int convertedSubprograms = 0;

        foreach (var ss in bf["m_ParsedForm"]["m_SubShaders.Array"].Children)
        {
            foreach (var pass in ss["m_Passes.Array"].Children)
            {
                var nameMap = new Dictionary<int, string>();
                var nameIndicesArr = pass["m_NameIndices.Array"];
                foreach (var kv in nameIndicesArr.Children)
                    nameMap[kv["second"].AsInt] = kv["first"].AsString;

                // Clear any geometry/hull/domain/raytracing programs if present (e.g. VR geometry shader)
                foreach (var unusedProg in new[] { "progGeometry", "progHull", "progDomain", "progRayTracing" })
                {
                    var uProg = pass[unusedProg];
                    foreach (var grp in uProg["m_PlayerSubPrograms.Array"].Children)
                        grp["Array"].Children.Clear();
                    foreach (var grp in uProg["m_ParameterBlobIndices.Array"].Children)
                        grp["Array"].Children.Clear();
                }

                foreach (var pn in new[] { "progVertex", "progFragment" })
                {
                    bool isVertex = (pn == "progVertex");
                    var prog = pass[pn];
                    var common = prog["m_CommonParameters"];

                    var pspTiers = prog["m_PlayerSubPrograms.Array"];
                    var pbiTiers = prog["m_ParameterBlobIndices.Array"];

                    for (int tier = 0; tier < pspTiers.Children.Count; tier++)
                    {
                        var pspArr = pspTiers[tier]["Array"].Children;
                        var pbiArr = pbiTiers[tier]["Array"].Children;
                        for (int idx = 0; idx < pspArr.Count; idx++)
                        {
                            var psp = pspArr[idx];
                            uint oldBlobIdx = psp["m_BlobIndex"].AsUInt;
                            uint oldPbiIdx = pbiArr[idx].AsUInt;
                            int oldGpuType = psp["m_GpuProgramType"].AsInt;

                            int newGpuType = oldGpuType switch
                            {
                                15 or 16 => 23, // MetalVS
                                17 or 18 => 24, // MetalFS
                                _ => throw new InvalidOperationException($"Unsupported DXBC gpuType {oldGpuType} in {shName} {pn}")
                            };

                            if (!transpileCache.TryGetValue((oldBlobIdx, oldPbiIdx), out var mapped))
                            {
                                var spEntry = oldEntries[(int)oldBlobIdx];
                                var pbiEntry = oldEntries[(int)oldPbiIdx];

                                var mp = MergeParams(common, nameMap, chunks, pbiEntry);
                                var (keywords, dxbcRaw, dxTailInts) = ParseDxbcSubProgram(chunks[spEntry.seg], (int)spEntry.off, (int)spEntry.len);
                                byte[] dxbc = StripDxbcPrefix(dxbcRaw);
                                byte[] dxbcWithRdef = InjectRdef(dxbc, mp);

                                int ok = HlslccNative.hlslcc_translate_dxbc_to_metal(
                                    dxbcWithRdef, (uint)dxbcWithRdef.Length, hlslccFlags,
                                    out var pSrc, out var pRef, out var pErr);
                                string msl = Marshal.PtrToStringUTF8(pSrc) ?? "";
                                string reflJson = Marshal.PtrToStringUTF8(pRef) ?? "";
                                string err = Marshal.PtrToStringUTF8(pErr) ?? "";
                                if (pSrc != IntPtr.Zero) HlslccNative.hlslcc_free_string(pSrc);
                                if (pRef != IntPtr.Zero) HlslccNative.hlslcc_free_string(pRef);
                                if (pErr != IntPtr.Zero) HlslccNative.hlslcc_free_string(pErr);

                                if (ok != 1 || !CheckBalancedMsl(msl))
                                    throw new InvalidOperationException($"HLSLcc failed on {shName} {pn} blob={oldBlobIdx}: {err}");

                                byte[] paramBlob = BuildMetalParameterBlob(reflJson);
                                uint newParamIdx = (uint)newEntriesData.Count;
                                newEntriesData.Add(paramBlob);

                                int[] metalTailInts = isVertex
                                    ? BuildMetalVertexTailInts(msl, dxTailInts, shName)
                                    : new[] { 0, 0 };

                                byte[] subProgBlob = BuildMetalSubProgramBlob(newGpuType, keywords, msl, metalTailInts);
                                uint newBlobIdx = (uint)newEntriesData.Count;
                                newEntriesData.Add(subProgBlob);

                                mapped = (newBlobIdx, newParamIdx);
                                transpileCache[(oldBlobIdx, oldPbiIdx)] = mapped;
                                convertedSubprograms++;
                            }

                            psp["m_BlobIndex"].AsUInt = mapped.newBlobIdx;
                            psp["m_GpuProgramType"].AsInt = newGpuType;
                            pbiArr[idx].AsUInt = mapped.newParamIdx;
                        }
                    }

                    // Clear CommonParameters (everything is self-contained in each Metal ParameterBlob, except keep m_Samplers)
                    ClearCommonParametersExceptSamplers(common);
                }
            }
        }

        // Pack newEntriesData into LZ4 chunk(s) (~1.5 MB per segment max, matching Unity's segment scheme)
        var (segments, entryTable) = PackEntriesIntoSegments(newEntriesData);

        // Set platform = [14] (Metal)
        var platElemTmpl = platsField.TemplateField.Children[1];
        var metalPlat = ValueBuilder.DefaultValueFieldFromTemplate(platElemTmpl);
        metalPlat.AsInt = 14;
        platsField.Children.Clear();
        platsField.Children.Add(metalPlat);

        // Compress each segment with LZ4 and populate offsets / compressedLengths / decompressedLengths / compressedBlob
        using var compStream = new MemoryStream();
        var offList = new List<uint>();
        var compLenList = new List<uint>();
        var decompLenList = new List<uint>();

        foreach (var segBytes in segments)
        {
            byte[] dst = new byte[LZ4Codec.MaximumOutputSize(segBytes.Length)];
            int encLen = LZ4Codec.Encode(segBytes, 0, segBytes.Length, dst, 0, dst.Length, LZ4Level.L00_FAST);
            if (encLen <= 0)
                throw new InvalidOperationException($"LZ4 encode failed on {shName}");
            offList.Add((uint)compStream.Position);
            compLenList.Add((uint)encLen);
            decompLenList.Add((uint)segBytes.Length);
            compStream.Write(dst, 0, encLen);
        }

        SetNestedUIntArray(bf["offsets.Array"], offList);
        SetNestedUIntArray(bf["compressedLengths.Array"], compLenList);
        SetNestedUIntArray(bf["decompressedLengths.Array"], decompLenList);
        bf["compressedBlob.Array"].AsByteArray = compStream.ToArray();

        return convertedSubprograms;
    }

    static void SetNestedUIntArray(AssetTypeValueField outerArray, List<uint> vals)
    {
        var innerTmpl = outerArray.TemplateField.Children[1]; // vector
        var elemTmpl = innerTmpl["Array"].Children[1]; // unsigned int
        var vecField = ValueBuilder.DefaultValueFieldFromTemplate(innerTmpl);
        var arrField = vecField["Array"];
        arrField.Children.Clear();
        foreach (uint v in vals)
        {
            var ef = ValueBuilder.DefaultValueFieldFromTemplate(elemTmpl);
            ef.AsUInt = v;
            arrField.Children.Add(ef);
        }
        outerArray.Children.Clear();
        outerArray.Children.Add(vecField);
    }

    static (List<byte[]> segments, List<(uint off, uint len, uint seg)> table) PackEntriesIntoSegments(List<byte[]> entries)
    {
        // Keep all entries in segment 0 so every subprogram offset resolves directly within chunk 0
        const int MaxSegBytes = int.MaxValue;
        int tableSize = 4 + entries.Count * 12;
        var table = new List<(uint off, uint len, uint seg)>(entries.Count);
        var segStreams = new List<MemoryStream> { new MemoryStream() };
        segStreams[0].Write(new byte[tableSize], 0, tableSize);

        foreach (var entry in entries)
        {
            int curSeg = segStreams.Count - 1;
            if (segStreams[curSeg].Length > tableSize && segStreams[curSeg].Length + entry.Length > MaxSegBytes)
            {
                segStreams.Add(new MemoryStream());
                curSeg++;
            }
            uint off = (uint)segStreams[curSeg].Position;
            segStreams[curSeg].Write(entry, 0, entry.Length);
            table.Add((off, (uint)entry.Length, (uint)curSeg));
        }

        // Write entry table at start of segment 0
        segStreams[0].Position = 0;
        using (var bw = new BinaryWriter(segStreams[0], Encoding.UTF8, true))
        {
            bw.Write((uint)entries.Count);
            foreach (var (off, len, seg) in table)
            {
                bw.Write(off);
                bw.Write(len);
                bw.Write(seg);
            }
        }

        return (segStreams.Select(s => s.ToArray()).ToList(), table);
    }

    static void ClearCommonParametersExceptSamplers(AssetTypeValueField common)
    {
        foreach (var arrName in new[]
        {
            "m_VectorParams.Array",
            "m_MatrixParams.Array",
            "m_TextureParams.Array",
            "m_BufferParams.Array",
            "m_ConstantBuffers.Array",
            "m_ConstantBufferBindings.Array",
            "m_UAVParams.Array"
        })
        {
            common[arrName].Children.Clear();
        }
    }

    static bool CheckBalancedMsl(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (!s.Contains("#include <metal_stdlib>") || !s.Contains("xlatMtlMain")) return false;
        int braces = 0, parens = 0;
        foreach (char c in s)
        {
            if (c == '{') braces++;
            else if (c == '}') { braces--; if (braces < 0) return false; }
            else if (c == '(') parens++;
            else if (c == ')') { parens--; if (parens < 0) return false; }
        }
        return braces == 0 && parens == 0;
    }

    static int[] BuildMetalVertexTailInts(string msl, int[] dxTailInts, string shName)
    {
        // Parse Mtl_VertexIn struct members: e.g. "float4 POSITION0 [[ attribute(0) ]] ;"
        var m = Regex.Match(msl, @"struct\s+Mtl_VertexIn\s*\{([^}]*)\}", RegexOptions.Singleline);
        if (!m.Success)
            return new[] { 0, 0 };

        var attrMatches = Regex.Matches(m.Groups[1].Value, @"\b([A-Za-z_][A-Za-z0-9_]*)\s*\[\[\s*attribute\((\d+)\)\s*\]\]");
        if (attrMatches.Count == 0)
            return new[] { 0, 0 };

        var pairs = new List<(int chan, int comp)>();
        int mask = 0;
        foreach (Match am in attrMatches)
        {
            string sem = am.Groups[1].Value;
            int attrIdx = int.Parse(am.Groups[2].Value);
            int chan = SemanticToUnityChannel(sem);
            if (chan < 0)
                throw new InvalidOperationException($"Unknown vertex semantic '{sem}' in {shName}");
            mask |= (1 << chan);
            pairs.Add((chan, 13 + attrIdx));
        }

        var result = new List<int>(2 + pairs.Count * 2) { mask, pairs.Count };
        foreach (var (chan, comp) in pairs)
        {
            result.Add(chan);
            result.Add(comp);
        }
        return result.ToArray();
    }

    static int SemanticToUnityChannel(string sem)
    {
        if (sem.StartsWith("POSITION")) return 0;
        if (sem.StartsWith("NORMAL")) return 1;
        if (sem.StartsWith("TANGENT")) return 2;
        if (sem.StartsWith("COLOR")) return 3;
        if (sem.StartsWith("TEXCOORD"))
        {
            if (int.TryParse(sem.Substring("TEXCOORD".Length), out int idx))
                return 4 + idx;
        }
        if (sem.StartsWith("BLENDWEIGHT")) return 12;
        if (sem.StartsWith("BLENDINDICES")) return 13;
        return -1;
    }

    static byte[] BuildMetalSubProgramBlob(int gpuType, List<string> keywords, string msl, int[] tailInts)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        bw.Write(SUBPROGRAM_MAGIC);
        bw.Write(gpuType);
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);

        bw.Write(keywords.Count);
        foreach (var kw in keywords)
            WriteAlignedStr(bw, kw);

        // Build 0xF00DCAFE + 48-byte header + "xlatMtlMain\0" + MSL source
        byte[] entryBytes = Encoding.ASCII.GetBytes("xlatMtlMain\0");
        byte[] mslBytes = Encoding.UTF8.GetBytes(msl);
        int sourceLen = 48 + entryBytes.Length + mslBytes.Length;

        bw.Write(sourceLen);
        bw.Write(METAL_HEADER_MAGIC);
        bw.Write(48); // entryPoint offset
        bw.Write(5);  // shader model / Metal version marker
        bw.Write(48 + entryBytes.Length); // MSL start offset (= 60)
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
        bw.Write(5);
        bw.Write(-1);
        bw.Write(0);
        bw.Write(entryBytes);
        bw.Write(mslBytes);

        int pad = (4 - (sourceLen % 4)) % 4;
        for (int p = 0; p < pad; p++) bw.Write((byte)0);

        foreach (int ti in tailInts)
            bw.Write(ti);

        return ms.ToArray();
    }

    static int SvtToUnityParamType(int svt) => svt switch
    {
        3 => 0, // SVT_FLOAT -> Float
        2 => 1, // SVT_INT -> Int
        1 => 2, // SVT_BOOL -> Bool
        54 or 53 => 3, // SVT_FLOAT16/10 -> Half
        156 or 157 => 4, // SVT_INT16/12 -> Short
        19 or 158 or 20 => 5, // SVT_UINT/16/8 -> UInt
        _ => 0
    };

    static byte[] BuildMetalParameterBlob(string reflJson)
    {
        using var doc = JsonDocument.Parse(reflJson);
        var root = doc.RootElement;
        var cbs = root.GetProperty("cbs");
        var textures = root.GetProperty("textures");
        var buffers = root.GetProperty("buffers");

        int cbCount = cbs.GetArrayLength();
        int texCount = textures.GetArrayLength();
        int bufCount = buffers.GetArrayLength();
        int totalBindings = texCount + cbCount + bufCount;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        bw.Write(SUBPROGRAM_MAGIC);
        bw.Write(1 + cbCount);
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);

        foreach (var cb in cbs.EnumerateArray())
        {
            WriteAlignedStr(bw, cb.GetProperty("name").GetString()!);
            bw.Write(cb.GetProperty("size").GetInt32());

            var members = cb.GetProperty("members");
            bw.Write(members.GetArrayLength());
            foreach (var m in members.EnumerateArray())
            {
                WriteAlignedStr(bw, m.GetProperty("name").GetString()!);
                bw.Write(SvtToUnityParamType(m.GetProperty("cType").GetInt32()));
                bw.Write(m.GetProperty("rows").GetInt32());
                bw.Write(m.GetProperty("cols").GetInt32());
                bw.Write(m.GetProperty("isMatrix").GetInt32());
                bw.Write(m.GetProperty("arraySize").GetInt32());
                bw.Write(m.GetProperty("offset").GetInt32());
            }

            var structs = cb.GetProperty("structs");
            bw.Write(structs.GetArrayLength());
            foreach (var st in structs.EnumerateArray())
            {
                WriteAlignedStr(bw, st.GetProperty("name").GetString()!);
                bw.Write(st.GetProperty("offset").GetInt32());
                bw.Write(st.GetProperty("arraySize").GetInt32());
                bw.Write(st.GetProperty("structSize").GetInt32());
                var smems = st.GetProperty("members");
                bw.Write(smems.GetArrayLength());
                foreach (var m in smems.EnumerateArray())
                {
                    WriteAlignedStr(bw, m.GetProperty("name").GetString()!);
                    bw.Write(SvtToUnityParamType(m.GetProperty("cType").GetInt32()));
                    bw.Write(m.GetProperty("rows").GetInt32());
                    bw.Write(m.GetProperty("cols").GetInt32());
                    bw.Write(m.GetProperty("isMatrix").GetInt32());
                    bw.Write(m.GetProperty("arraySize").GetInt32());
                    bw.Write(m.GetProperty("offset").GetInt32());
                }
            }
        }

        bw.Write(totalBindings);
        // Textures (kind = 0)
        foreach (var t in textures.EnumerateArray())
        {
            WriteAlignedStr(bw, t.GetProperty("name").GetString()!);
            bw.Write(0); // kind = Texture
            bw.Write(t.GetProperty("bind").GetInt32());
            bw.Write(t.GetProperty("sampler").GetInt32());
            int hlslccDim = t.GetProperty("dim").GetInt32();
            int msFlag = t.GetProperty("ms").GetInt32();
            int unityDim = hlslccDim switch
            {
                2 => 2, // TD_2D -> Tex2D
                3 => 3, // TD_3D -> Tex3D
                4 => 4, // TD_CUBE -> Cube
                5 => 2, // TD_2DSHADOW -> Tex2D
                6 => 5, // TD_2DARRAY -> Tex2DArray
                7 => 6, // TD_CUBEARRAY -> CubeArray
                _ => 2
            };
            bw.Write((unityDim << 1) | (msFlag != 0 ? 1 : 0));
        }
        // CB Bindings (kind = 1)
        foreach (var cb in cbs.EnumerateArray())
        {
            WriteAlignedStr(bw, cb.GetProperty("name").GetString()!);
            bw.Write(1); // kind = CBBinding
            bw.Write(cb.GetProperty("bind").GetInt32());
            bw.Write(0);
        }
        // Buffers (kind = 2)
        foreach (var b in buffers.EnumerateArray())
        {
            WriteAlignedStr(bw, b.GetProperty("name").GetString()!);
            bw.Write(2); // kind = Buffer
            bw.Write(b.GetProperty("bind").GetInt32());
            bw.Write(1);
        }

        return ms.ToArray();
    }

    static void WriteAlignedStr(BinaryWriter bw, string s)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(s);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        int pad = (4 - (bytes.Length % 4)) % 4;
        for (int i = 0; i < pad; i++) bw.Write((byte)0);
    }

    static (List<string> keywords, byte[] dxbcRaw, int[] tailInts) ParseDxbcSubProgram(byte[] chunk, int off, int len)
    {
        using var ms = new MemoryStream(chunk, off, len);
        using var br = new BinaryReader(ms);
        br.ReadInt32(); br.ReadInt32();
        br.ReadInt32(); br.ReadInt32(); br.ReadInt32(); br.ReadInt32();
        int kwc = br.ReadInt32();
        var kws = new List<string>(kwc);
        for (int k = 0; k < kwc; k++)
            kws.Add(ReadStr(br));
        int slen = br.ReadInt32();
        byte[] raw = br.ReadBytes(slen);
        int spad = (4 - (slen % 4)) % 4;
        if (spad > 0) br.ReadBytes(spad);
        int rem = (int)(ms.Length - ms.Position);
        int[] tailInts = new int[rem / 4];
        for (int i = 0; i < tailInts.Length; i++) tailInts[i] = br.ReadInt32();
        return (kws, raw, tailInts);
    }

    static byte[] StripDxbcPrefix(byte[] raw)
    {
        for (int i = 0; i + 4 <= raw.Length; i++)
        {
            if (raw[i] == 'D' && raw[i + 1] == 'X' && raw[i + 2] == 'B' && raw[i + 3] == 'C')
            {
                byte[] dxbc = new byte[raw.Length - i];
                Buffer.BlockCopy(raw, i, dxbc, 0, dxbc.Length);
                return dxbc;
            }
        }
        throw new InvalidDataException("DXBC magic not found in subprogram");
    }

    static MergedParams MergeParams(AssetTypeValueField common, Dictionary<int, string> nameMap, byte[][] chunks, (uint off, uint len, uint seg) pe)
    {
        var mp = new MergedParams();
        MergedCB GetOrAddCB(string name, int sz)
        {
            if (!mp.CBs.TryGetValue(name, out var cb))
            {
                cb = new MergedCB { Name = name, Size = sz };
                mp.CBs[name] = cb;
            }
            else if (sz > cb.Size) cb.Size = sz;
            return cb;
        }
        void AddVar(MergedCB cb, MergedVar v)
        {
            if (!cb.Vars.Any(x => x.Name == v.Name && x.Offset == v.Offset))
                cb.Vars.Add(v);
        }

        foreach (var cbF in common["m_ConstantBuffers.Array"].Children)
        {
            string cbName = nameMap[cbF["m_NameIndex"].AsInt];
            var cb = GetOrAddCB(cbName, cbF["m_Size"].AsInt);
            foreach (var vp in cbF["m_VectorParams.Array"].Children)
                AddVar(cb, new MergedVar { Name = nameMap[vp["m_NameIndex"].AsInt], ParamType = vp["m_Type"].AsInt, Rows = 1, Cols = vp["m_Dim"].AsInt, IsMatrix = 0, ArraySize = vp["m_ArraySize"].AsInt, Offset = vp["m_Index"].AsInt });
            foreach (var mpF in cbF["m_MatrixParams.Array"].Children)
                AddVar(cb, new MergedVar { Name = nameMap[mpF["m_NameIndex"].AsInt], ParamType = mpF["m_Type"].AsInt, Rows = mpF["m_RowCount"].AsInt, Cols = 4, IsMatrix = 1, ArraySize = mpF["m_ArraySize"].AsInt, Offset = mpF["m_Index"].AsInt });
        }
        foreach (var cbb in common["m_ConstantBufferBindings.Array"].Children)
            mp.CBBindings[nameMap[cbb["m_NameIndex"].AsInt]] = cbb["m_Index"].AsInt;
        foreach (var tp in common["m_TextureParams.Array"].Children)
            mp.Textures.Add(new MergedTex { Name = nameMap[tp["m_NameIndex"].AsInt], Index = tp["m_Index"].AsInt, SamplerIndex = tp["m_SamplerIndex"].AsInt, Multisampled = tp["m_MultiSampled"].AsBool, Dim = tp["m_Dim"].AsInt });
        foreach (var bp in common["m_BufferParams.Array"].Children)
            mp.Buffers.Add(new MergedBuf { Name = nameMap[bp["m_NameIndex"].AsInt], Index = bp["m_Index"].AsInt });
        foreach (var sp in common["m_Samplers.Array"].Children)
            mp.Samplers.Add(sp["bindPoint"].AsInt);

        using var pms = new MemoryStream(chunks[pe.seg], (int)pe.off, (int)pe.len);
        using var pbr = new BinaryReader(pms);
        pbr.ReadInt32(); // magic
        int cbPlus1 = pbr.ReadInt32();
        pbr.ReadInt32(); pbr.ReadInt32(); pbr.ReadInt32(); pbr.ReadInt32();
        for (int i = 0; i < cbPlus1 - 1; i++)
        {
            string cbName = ReadStr(pbr);
            int cbSize = pbr.ReadInt32();
            var cb = GetOrAddCB(cbName, cbSize);
            int vc = pbr.ReadInt32();
            for (int v = 0; v < vc; v++)
                AddVar(cb, new MergedVar { Name = ReadStr(pbr), ParamType = pbr.ReadInt32(), Rows = pbr.ReadInt32(), Cols = pbr.ReadInt32(), IsMatrix = pbr.ReadInt32(), ArraySize = pbr.ReadInt32(), Offset = pbr.ReadInt32() });
            int sc = pbr.ReadInt32();
            for (int s = 0; s < sc; s++)
            {
                var st = new MergedStruct { Name = ReadStr(pbr), Offset = pbr.ReadInt32(), ArraySize = pbr.ReadInt32(), StructSize = pbr.ReadInt32() };
                int svc = pbr.ReadInt32();
                for (int sv = 0; sv < svc; sv++)
                    st.Members.Add(new MergedVar { Name = ReadStr(pbr), ParamType = pbr.ReadInt32(), Rows = pbr.ReadInt32(), Cols = pbr.ReadInt32(), IsMatrix = pbr.ReadInt32(), ArraySize = pbr.ReadInt32(), Offset = pbr.ReadInt32() });
                if (!cb.Structs.Any(x => x.Name == st.Name))
                    cb.Structs.Add(st);
            }
        }
        int bindCount = pbr.ReadInt32();
        for (int bi = 0; bi < bindCount; bi++)
        {
            string bname = ReadStr(pbr);
            int kind = pbr.ReadInt32();
            if (kind == 0)
            {
                int idx = pbr.ReadInt32(), samp = pbr.ReadInt32(), dimBlob = pbr.ReadInt32();
                int dim = (dimBlob >> 1) switch { 1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 5, 6 => 6, _ => 2 };
                mp.Textures.Add(new MergedTex { Name = bname, Index = idx, SamplerIndex = samp, Multisampled = (dimBlob & 1) != 0, Dim = dim });
            }
            else if (kind == 1)
            {
                int idx = pbr.ReadInt32(); pbr.ReadInt32();
                mp.CBBindings[bname] = idx;
            }
            else if (kind == 2)
            {
                int idx = pbr.ReadInt32(); pbr.ReadInt32();
                mp.Buffers.Add(new MergedBuf { Name = bname, Index = idx });
            }
        }
        return mp;
    }

    static string ReadStr(BinaryReader r)
    {
        int l = r.ReadInt32();
        string s = Encoding.ASCII.GetString(r.ReadBytes(l));
        int pad = (4 - (l % 4)) % 4;
        if (pad > 0) r.ReadBytes(pad);
        return s;
    }

    static byte[] InjectRdef(byte[] dxbc, MergedParams mp)
    {
        uint chunkCount = BitConverter.ToUInt32(dxbc, 28);
        var chunks = new List<(string fourcc, byte[] data)>();
        uint majorVer = 4, minorVer = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            uint off = BitConverter.ToUInt32(dxbc, 32 + i * 4);
            string fourcc = Encoding.ASCII.GetString(dxbc, (int)off, 4);
            uint csize = BitConverter.ToUInt32(dxbc, (int)off + 4);
            byte[] cdata = new byte[csize];
            Buffer.BlockCopy(dxbc, (int)off + 8, cdata, 0, (int)csize);
            if (fourcc == "SHDR" || fourcc == "SHEX")
            {
                uint tok = BitConverter.ToUInt32(cdata, 0);
                majorVer = (tok >> 4) & 0xF;
                minorVer = tok & 0xF;
            }
            if (fourcc != "RDEF")
                chunks.Add((fourcc, cdata));
        }

        byte[] rdef = BuildRdefPayload(mp, majorVer, minorVer);
        chunks.Insert(0, ("RDEF", rdef));

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(Encoding.ASCII.GetBytes("DXBC"));
        bw.Write(new byte[16]);
        bw.Write((uint)1);
        bw.Write((uint)0);
        bw.Write((uint)chunks.Count);
        long offsetsPos = ms.Position;
        for (int i = 0; i < chunks.Count; i++) bw.Write((uint)0);
        var chunkOffsets = new uint[chunks.Count];
        for (int i = 0; i < chunks.Count; i++)
        {
            chunkOffsets[i] = (uint)ms.Position;
            bw.Write(Encoding.ASCII.GetBytes(chunks[i].fourcc));
            bw.Write((uint)chunks[i].data.Length);
            bw.Write(chunks[i].data);
        }
        uint totalLen = (uint)ms.Position;
        ms.Position = 24;
        bw.Write(totalLen);
        ms.Position = offsetsPos;
        for (int i = 0; i < chunks.Count; i++) bw.Write(chunkOffsets[i]);
        return ms.ToArray();
    }

    static byte[] BuildRdefPayload(MergedParams mp, uint majorVer, uint minorVer)
    {
        var cbList = new List<MergedCB>();
        var bindings = new List<(string name, uint type, uint retType, uint dim, uint numSamples, uint bindPoint, uint bindCount)>();

        foreach (var kv in mp.CBBindings.OrderBy(x => x.Value))
        {
            if (mp.CBs.TryGetValue(kv.Key, out var cb))
            {
                cbList.Add(cb);
                bindings.Add((cb.Name, 0, 0, 0, 0xFFFFFFFFu, (uint)kv.Value, 1));
            }
        }
        foreach (var cb in mp.CBs.Values)
        {
            if (!cbList.Contains(cb) && mp.CBBindings.TryGetValue(cb.Name, out int bp))
            {
                cbList.Add(cb);
                bindings.Add((cb.Name, 0, 0, 0, 0xFFFFFFFFu, (uint)bp, 1));
            }
        }

        var addedSamplers = new HashSet<int>();
        foreach (var t in mp.Textures.OrderBy(x => x.Index))
        {
            uint rdim = t.Multisampled ? 6u : t.Dim switch { 1 => 2u, 2 => 4u, 3 => 8u, 4 => 9u, 5 => 5u, 6 => 10u, _ => 4u };
            bindings.Add((t.Name, 2, 5, rdim, t.Multisampled ? 1u : 0xFFFFFFFFu, (uint)t.Index, 1));
            int sampIdx = t.SamplerIndex >= 0 ? t.SamplerIndex : (mp.Samplers.Contains(0) ? 0 : -1);
            if (sampIdx >= 0 && addedSamplers.Add(sampIdx))
                bindings.Add(("sampler" + t.Name, 3, 0, 0, 0xFFFFFFFFu, (uint)sampIdx, 1));
        }
        foreach (int sIdx in mp.Samplers.OrderBy(x => x))
        {
            if (addedSamplers.Add(sIdx))
                bindings.Add(($"sampler_{sIdx}", 3, 0, 0, 0xFFFFFFFFu, (uint)sIdx, 1));
        }
        foreach (var b in mp.Buffers.OrderBy(x => x.Index))
        {
            bindings.Add((b.Name, 5, 0, 1, 0xFFFFFFFFu, (uint)b.Index, 1));
            cbList.Add(new MergedCB { Name = b.Name, Size = 4 });
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        var fixups = new List<(long pos, Action<BinaryWriter> writeTarget)>();
        var stringOffsets = new Dictionary<string, uint>();

        void WriteStrRef(string s)
        {
            long pos = ms.Position;
            bw.Write((uint)0);
            fixups.Add((pos, w =>
            {
                if (!stringOffsets.TryGetValue(s, out uint off))
                {
                    off = (uint)ms.Position;
                    stringOffsets[s] = off;
                    w.Write(Encoding.ASCII.GetBytes(s));
                    w.Write((byte)0);
                    while ((ms.Position % 4) != 0) w.Write((byte)0);
                }
                long saved = ms.Position;
                ms.Position = pos;
                w.Write(off);
                ms.Position = saved;
            }));
        }

        bw.Write((uint)cbList.Count);
        long cbOffPos = ms.Position; bw.Write((uint)0);
        bw.Write((uint)bindings.Count);
        long bindOffPos = ms.Position; bw.Write((uint)0);
        bw.Write((majorVer << 8) | minorVer);
        bw.Write((uint)0);

        uint bindOff = (uint)ms.Position;
        foreach (var b in bindings)
        {
            WriteStrRef(b.name);
            bw.Write(b.type);
            bw.Write(b.retType);
            bw.Write(b.dim);
            bw.Write(b.numSamples);
            bw.Write(b.bindPoint);
            bw.Write(b.bindCount);
            bw.Write((uint)0);
            if (majorVer > 5 || (majorVer == 5 && minorVer >= 1))
            {
                bw.Write((uint)0);
                bw.Write((uint)0);
            }
        }

        uint cbOff = (uint)ms.Position;
        var cbVarOffPositions = new List<(MergedCB cb, long varOffPos)>();
        foreach (var cb in cbList)
        {
            WriteStrRef(cb.Name);
            int totalTopVars = cb.Vars.Count + cb.Structs.Count;
            bw.Write((uint)totalTopVars);
            long vop = ms.Position; bw.Write((uint)0);
            cbVarOffPositions.Add((cb, vop));
            bw.Write((uint)cb.Size);
            bw.Write((uint)0);
            bw.Write((uint)0);
        }

        var varTypeFixups = new List<(long typeOffPos, MergedVar? v, MergedStruct? st)>();
        foreach (var (cb, vop) in cbVarOffPositions)
        {
            int totalTopVars = cb.Vars.Count + cb.Structs.Count;
            if (totalTopVars == 0) continue;
            uint voff = (uint)ms.Position;
            long saved = ms.Position; ms.Position = vop; bw.Write(voff); ms.Position = saved;

            foreach (var v in cb.Vars)
            {
                WriteStrRef(v.Name);
                bw.Write((uint)v.Offset);
                bw.Write((uint)v.SizeBytes);
                bw.Write((uint)2);
                long top = ms.Position; bw.Write((uint)0);
                varTypeFixups.Add((top, v, null));
                bw.Write((uint)0);
                if (majorVer >= 5) { bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); }
            }
            foreach (var st in cb.Structs)
            {
                WriteStrRef(st.Name);
                bw.Write((uint)st.Offset);
                bw.Write((uint)(st.StructSize * Math.Max(1, st.ArraySize)));
                bw.Write((uint)2);
                long top = ms.Position; bw.Write((uint)0);
                varTypeFixups.Add((top, null, st));
                bw.Write((uint)0);
                if (majorVer >= 5) { bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); }
            }
        }

        void WriteVarType(MergedVar v)
        {
            ushort cls = v.IsMatrix != 0 ? (ushort)3 : (v.Cols > 1 ? (ushort)1 : (ushort)0);
            ushort svt = v.ParamType switch { 0 => 3, 1 => 2, 2 => 1, 3 => 54, 4 => 156, 5 => 19, _ => 3 };
            bw.Write(cls);
            bw.Write(svt);
            bw.Write((ushort)(v.IsMatrix != 0 ? v.Rows : 1));
            bw.Write((ushort)(v.IsMatrix != 0 ? 4 : v.Cols));
            bw.Write((ushort)v.ArraySize);
            bw.Write((ushort)0);
            bw.Write((uint)0);
        }

        var structMemberFixups = new List<(long memOffPos, MergedStruct st)>();
        foreach (var (top, v, st) in varTypeFixups)
        {
            uint toff = (uint)ms.Position;
            long saved = ms.Position; ms.Position = top; bw.Write(toff); ms.Position = saved;
            if (v != null)
                WriteVarType(v);
            else if (st != null)
            {
                bw.Write((ushort)5);
                bw.Write((ushort)0);
                bw.Write((ushort)1);
                bw.Write((ushort)1);
                bw.Write((ushort)st.ArraySize);
                bw.Write((ushort)st.Members.Count);
                long mop = ms.Position; bw.Write((uint)0);
                structMemberFixups.Add((mop, st));
            }
        }

        foreach (var (mop, st) in structMemberFixups)
        {
            uint moff = (uint)ms.Position;
            long saved = ms.Position; ms.Position = mop; bw.Write(moff); ms.Position = saved;
            var mTypeFixups = new List<(long top, MergedVar mv)>();
            foreach (var mv in st.Members)
            {
                WriteStrRef(mv.Name);
                long top = ms.Position; bw.Write((uint)0);
                mTypeFixups.Add((top, mv));
                bw.Write((uint)mv.Offset);
            }
            foreach (var (top, mv) in mTypeFixups)
            {
                uint toff = (uint)ms.Position;
                long s2 = ms.Position; ms.Position = top; bw.Write(toff); ms.Position = s2;
                WriteVarType(mv);
            }
        }

        foreach (var (_, act) in fixups) act(bw);

        ms.Position = cbOffPos; bw.Write(cbOff);
        ms.Position = bindOffPos; bw.Write(bindOff);
        return ms.ToArray();
    }

    static void VerifyDefaultResourcePathIds(string outDataDir, string tpkPath)
    {
        var am = new AssetsManager();
        am.LoadClassPackage(tpkPath);
        string defResPath = Path.Combine(outDataDir, "Resources", "unity default resources");
        var defInst = am.LoadAssetsFile(defResPath, false);
        var validDefIds = new HashSet<long>(defInst.file.AssetInfos.Select(a => a.PathId));

        string extraResPath = Path.Combine(outDataDir, "Resources", "unity_builtin_extra");
        var extraInst = am.LoadAssetsFile(extraResPath, false);
        var validExtraIds = new HashSet<long>(extraInst.file.AssetInfos.Select(a => a.PathId));

        int checkedRefs = 0;
        foreach (var relPath in new[] { "globalgamemanagers.assets", "resources.assets", "sharedassets0.assets", "sharedassets1.assets", "level0", "level1" })
        {
            var inst = am.LoadAssetsFile(Path.Combine(outDataDir, relPath), false);
            am.LoadClassDatabaseFromPackage(inst.file.Metadata.UnityVersion);
            var exts = inst.file.Metadata.Externals;
            int defFileId = -1, extraFileId = -1;
            for (int i = 0; i < exts.Count; i++)
            {
                string ep = exts[i].PathName.Replace('\\', '/');
                if (ep.EndsWith("unity default resources", StringComparison.OrdinalIgnoreCase)) defFileId = i + 1;
                if (ep.EndsWith("unity_builtin_extra", StringComparison.OrdinalIgnoreCase)) extraFileId = i + 1;
            }
            if (defFileId < 0 && extraFileId < 0) continue;

            // Scan Material / MonoBehaviour / GameObject / Shader / etc. PPtrs using AssetPPtr scan on common types
            foreach (var info in inst.file.AssetInfos)
            {
                if (info.TypeId != (int)AssetClassID.Material && info.TypeId != (int)AssetClassID.Shader &&
                    info.TypeId != (int)AssetClassID.SpriteRenderer && info.TypeId != (int)AssetClassID.MeshRenderer)
                    continue;
                var bf = am.GetBaseField(inst, info);
                VerifyPPtrsRecursive(bf, defFileId, extraFileId, validDefIds, validExtraIds, relPath, ref checkedRefs);
            }
        }
        Console.WriteLine($"[AssetConverter] Verified {checkedRefs} PPtr references to unity default resources / unity_builtin_extra (all valid)");
    }

    static void VerifyPPtrsRecursive(AssetTypeValueField field, int defFileId, int extraFileId, HashSet<long> validDefIds, HashSet<long> validExtraIds, string fileName, ref int count)
    {
        if (field.TypeName.StartsWith("PPtr<"))
        {
            int fid = field["m_FileID"].AsInt;
            long pid = field["m_PathID"].AsLong;
            if (pid != 0)
            {
                if (fid == defFileId)
                {
                    count++;
                    if (!validDefIds.Contains(pid))
                        throw new InvalidOperationException($"Missing PathID {pid} in unity default resources (referenced by {fileName})");
                }
                else if (fid == extraFileId)
                {
                    count++;
                    if (!validExtraIds.Contains(pid))
                        throw new InvalidOperationException($"Missing PathID {pid} in unity_builtin_extra (referenced by {fileName})");
                }
            }
            return;
        }
        foreach (var child in field.Children)
            VerifyPPtrsRecursive(child, defFileId, extraFileId, validDefIds, validExtraIds, fileName, ref count);
    }

    static void MigrateAddressables(string sourceDataDir, string outDataDir)
    {
        string srcAa = Path.Combine(sourceDataDir, "StreamingAssets", "aa");
        string dstAa = Path.Combine(outDataDir, "StreamingAssets", "aa");
        string srcBundlesDir = Path.Combine(srcAa, "StandaloneWindows64");
        string dstBundlesDir = Path.Combine(dstAa, "StandaloneOSX");
        Directory.CreateDirectory(dstBundlesDir);

        // 1. Update settings.json
        string settingsPath = Path.Combine(dstAa, "settings.json");
        var settingsNode = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
        settingsNode["m_buildTarget"] = "StandaloneOSX";
        File.WriteAllText(settingsPath, settingsNode.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));

        // 2. Convert all 13 .bundle files to TargetPlatform = 2 in StreamingAssets/aa/StandaloneOSX/
        var bundleSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var am = new AssetsManager();
        foreach (var srcBundle in Directory.GetFiles(srcBundlesDir, "*.bundle").OrderBy(x => x))
        {
            string bname = Path.GetFileName(srcBundle);
            string dstBundle = Path.Combine(dstBundlesDir, bname);
            string uncompPath = dstBundle + ".uncomp";

            var binst = am.LoadBundleFile(srcBundle, false);
            for (int i = 0; i < binst.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
            {
                var af = am.LoadAssetsFileFromBundle(binst, i, false);
                if (af != null)
                {
                    af.file.Metadata.TargetPlatform = 2;
                    using var ms = new MemoryStream();
                    using var w = new AssetsFileWriter(ms);
                    af.file.Write(w);
                    binst.file.BlockAndDirInfo.DirectoryInfos[i].SetNewData(ms.ToArray());
                }
            }

            // Write uncompressed then pack with LZ4
            using (var uw = new AssetsFileWriter(uncompPath))
            {
                binst.file.Write(uw);
            }
            am.UnloadAllBundleFiles();

            var uncompBundle = new AssetBundleFile();
            using (var ur = new AssetsFileReader(uncompPath))
            {
                uncompBundle.Read(ur);
                using var pw = new AssetsFileWriter(dstBundle);
                uncompBundle.Pack(pw, AssetBundleCompressionType.LZ4);
            }
            uncompBundle.Close();
            File.Delete(uncompPath);

            bundleSizes[bname] = new FileInfo(dstBundle).Length;
        }
        Console.WriteLine($"[AssetConverter] Migrated {bundleSizes.Count} Addressables bundles to StandaloneOSX (TargetPlatform=2)");

        // 3. Update catalog.json: m_InternalIds, m_ExtraDataString (m_Crc=0, m_BundleSize=actual), and m_EntryDataString offsets
        string catPath = Path.Combine(dstAa, "catalog.json");
        var catNode = JsonNode.Parse(File.ReadAllText(catPath))!.AsObject();

        var internalIds = catNode["m_InternalIds"]!.AsArray();
        var internalIdBundleNames = new Dictionary<int, string>();
        for (int i = 0; i < internalIds.Count; i++)
        {
            string s = internalIds[i]!.GetValue<string>();
            if (s.Contains("StandaloneWindows64"))
            {
                string updated = s.Replace("\\StandaloneWindows64\\", "/StandaloneOSX/").Replace("/StandaloneWindows64/", "/StandaloneOSX/");
                internalIds[i] = updated;
                internalIdBundleNames[i] = Path.GetFileName(updated);
            }
        }

        // Parse m_EntryDataString to map extraOffset -> internalIdIdx
        byte[] entryBytes = Convert.FromBase64String(catNode["m_EntryDataString"]!.GetValue<string>());
        uint entryCount = BitConverter.ToUInt32(entryBytes, 0);
        var extraOffsetToBundle = new Dictionary<uint, string>();
        for (int i = 0; i < entryCount; i++)
        {
            int baseOff = 4 + i * 28;
            uint iidIdx = BitConverter.ToUInt32(entryBytes, baseOff);
            uint dataIdx = BitConverter.ToUInt32(entryBytes, baseOff + 16);
            if (dataIdx != 0xFFFFFFFFu && internalIdBundleNames.TryGetValue((int)iidIdx, out var bname))
                extraOffsetToBundle[dataIdx] = bname;
        }

        // Rewrite m_ExtraDataString entries and record oldOffset -> newOffset map
        byte[] oldExtra = Convert.FromBase64String(catNode["m_ExtraDataString"]!.GetValue<string>());
        var offsetMap = new Dictionary<uint, uint>();
        using var newExtraMs = new MemoryStream();
        int pos = 0;
        while (pos < oldExtra.Length)
        {
            uint oldOff = (uint)pos;
            uint newOff = (uint)newExtraMs.Position;
            offsetMap[oldOff] = newOff;

            byte typeTag = oldExtra[pos++];
            byte asmLen = oldExtra[pos++];
            byte[] asmBytes = oldExtra.AsSpan(pos, asmLen).ToArray(); pos += asmLen;
            byte clsLen = oldExtra[pos++];
            byte[] clsBytes = oldExtra.AsSpan(pos, clsLen).ToArray(); pos += clsLen;
            uint jsonLen = BitConverter.ToUInt32(oldExtra, pos); pos += 4;
            string jsonStr = Encoding.Unicode.GetString(oldExtra, pos, (int)jsonLen); pos += (int)jsonLen;

            if (typeTag == 7 && extraOffsetToBundle.TryGetValue(oldOff, out var bname))
            {
                var opt = JsonNode.Parse(jsonStr)!.AsObject();
                opt["m_Crc"] = 0;
                opt["m_BundleSize"] = bundleSizes[bname];
                jsonStr = opt.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
            }

            byte[] newJsonBytes = Encoding.Unicode.GetBytes(jsonStr);
            newExtraMs.WriteByte(typeTag);
            newExtraMs.WriteByte(asmLen);
            newExtraMs.Write(asmBytes, 0, asmBytes.Length);
            newExtraMs.WriteByte(clsLen);
            newExtraMs.Write(clsBytes, 0, clsBytes.Length);
            newExtraMs.Write(BitConverter.GetBytes((uint)newJsonBytes.Length), 0, 4);
            newExtraMs.Write(newJsonBytes, 0, newJsonBytes.Length);
        }

        // Patch shifted dataIndex offsets in m_EntryDataString
        for (int i = 0; i < entryCount; i++)
        {
            int baseOff = 4 + i * 28;
            uint dataIdx = BitConverter.ToUInt32(entryBytes, baseOff + 16);
            if (dataIdx != 0xFFFFFFFFu)
            {
                if (!offsetMap.TryGetValue(dataIdx, out uint newIdx))
                    throw new InvalidOperationException($"Missing mapped offset for extra dataIdx {dataIdx}");
                Buffer.BlockCopy(BitConverter.GetBytes(newIdx), 0, entryBytes, baseOff + 16, 4);
            }
        }

        catNode["m_ExtraDataString"] = Convert.ToBase64String(newExtraMs.ToArray());
        catNode["m_EntryDataString"] = Convert.ToBase64String(entryBytes);
        File.WriteAllText(catPath, catNode.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        Console.WriteLine($"[AssetConverter] Updated catalog.json ({offsetMap.Count} extra records, {bundleSizes.Count} bundle entries)");
    }

    static void ValidateConvertedData(string outDataDir, string tpkPath)
    {
        var am = new AssetsManager();
        am.LoadClassPackage(tpkPath);

        int validatedShaders = 0, validatedSubprogs = 0, validatedParams = 0;
        foreach (var relPath in new[] { "globalgamemanagers", "globalgamemanagers.assets", "resources.assets", "sharedassets0.assets", "sharedassets1.assets", "level0", "level1", Path.Combine("Resources", "unity_builtin_extra") })
        {
            var inst = am.LoadAssetsFile(Path.Combine(outDataDir, relPath), false);
            am.LoadClassDatabaseFromPackage(inst.file.Metadata.UnityVersion);
            if (inst.file.Metadata.TargetPlatform != 2)
                throw new InvalidOperationException($"TargetPlatform != 2 in {relPath}");

            if (relPath == "globalgamemanagers")
            {
                var bs = inst.file.GetAssetsOfType(AssetClassID.BuildSettings).Single();
                var apis = am.GetBaseField(inst, bs)["m_GraphicsAPIs.Array"].Children.Select(c => c.AsInt).ToArray();
                if (apis.Length != 1 || apis[0] != 16)
                    throw new InvalidOperationException($"m_GraphicsAPIs != [16]: [{string.Join(",", apis)}]");
            }

            foreach (var shInfo in inst.file.GetAssetsOfType(AssetClassID.Shader))
            {
                validatedShaders++;
                var bf = am.GetBaseField(inst, shInfo);
                var plats = bf["platforms.Array"].Children.Select(c => c.AsInt).ToArray();
                if (plats.Length != 1 || plats[0] != 14)
                    throw new InvalidOperationException($"Shader platforms != [14] in {relPath}");

                var offs = bf["offsets.Array"][0]["Array"].Children.Select(c => c.AsUInt).ToArray();
                var compLen = bf["compressedLengths.Array"][0]["Array"].Children.Select(c => c.AsUInt).ToArray();
                var decompLen = bf["decompressedLengths.Array"][0]["Array"].Children.Select(c => c.AsUInt).ToArray();
                byte[] blob = bf["compressedBlob.Array"].AsByteArray;

                byte[][] chunks = new byte[offs.Length][];
                for (int c = 0; c < offs.Length; c++)
                {
                    chunks[c] = new byte[decompLen[c]];
                    int dec = LZ4Codec.Decode(blob, (int)offs[c], (int)compLen[c], chunks[c], 0, chunks[c].Length);
                    if (dec != chunks[c].Length)
                        throw new InvalidOperationException($"Validation LZ4 decode failed in {relPath}");
                }

                using var ms = new MemoryStream(chunks[0]);
                using var br = new BinaryReader(ms);
                uint n = br.ReadUInt32();
                for (int i = 0; i < (int)n; i++)
                {
                    uint a = br.ReadUInt32(), b = br.ReadUInt32(), seg = br.ReadUInt32();
                    int magic = BitConverter.ToInt32(chunks[seg], (int)a);
                    int t = BitConverter.ToInt32(chunks[seg], (int)a + 4);
                    if (magic != SUBPROGRAM_MAGIC)
                        throw new InvalidOperationException($"Bad subprogram magic {magic}");
                    if (t == 23 || t == 24)
                    {
                        validatedSubprogs++;
                        using var sms = new MemoryStream(chunks[seg], (int)a, (int)b);
                        using var sbr = new BinaryReader(sms);
                        sbr.ReadInt32(); sbr.ReadInt32(); sbr.ReadInt32(); sbr.ReadInt32(); sbr.ReadInt32(); sbr.ReadInt32();
                        int kwc = sbr.ReadInt32();
                        for (int k = 0; k < kwc; k++) ReadStr(sbr);
                        int slen = sbr.ReadInt32();
                        byte[] src = sbr.ReadBytes(slen);
                        if (BitConverter.ToUInt32(src, 0) != METAL_HEADER_MAGIC)
                            throw new InvalidOperationException($"Missing 0xF00DCAFE header in {relPath}");
                        string msl = Encoding.UTF8.GetString(src, 60, src.Length - 60);
                        if (!CheckBalancedMsl(msl))
                            throw new InvalidOperationException($"Unbalanced MSL in {relPath}");
                    }
                    else if (t >= 1 && t < 15)
                    {
                        validatedParams++;
                    }
                    else
                    {
                        throw new InvalidOperationException($"Unexpected subprogram type {t} in {relPath}");
                    }
                }
            }
        }

        // Validate 13 bundles
        string osxBundlesDir = Path.Combine(outDataDir, "StreamingAssets", "aa", "StandaloneOSX");
        var bundles = Directory.GetFiles(osxBundlesDir, "*.bundle");
        if (bundles.Length != 13)
            throw new InvalidOperationException($"Expected 13 OSX bundles, got {bundles.Length}");
        foreach (var bp in bundles)
        {
            var binst = am.LoadBundleFile(bp, false);
            for (int i = 0; i < binst.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
            {
                var af = am.LoadAssetsFileFromBundle(binst, i, false);
                if (af != null && af.file.Metadata.TargetPlatform != 2)
                    throw new InvalidOperationException($"Bundle {Path.GetFileName(bp)} TargetPlatform != 2");
            }
            am.UnloadAllBundleFiles();
        }

        Console.WriteLine($"[AssetConverter] Post-write validation passed: shaders={validatedShaders}, metalSubprograms={validatedSubprogs}, paramBlobs={validatedParams}, bundles={bundles.Length}");
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ManagedPatcher;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: managed_patcher <source_managed_dir> <out_managed_dir>");
            return 2;
        }

        string sourceDir = Path.GetFullPath(args[0]);
        string outDir = Path.GetFullPath(args[1]);

        if (!Directory.Exists(sourceDir))
        {
            Console.Error.WriteLine($"Source Managed directory not found: {sourceDir}");
            return 1;
        }

        string srcAssemblyPath = Path.Combine(sourceDir, "Assembly-CSharp.dll");
        if (!File.Exists(srcAssemblyPath))
        {
            Console.Error.WriteLine($"Assembly-CSharp.dll not found in: {sourceDir}");
            return 1;
        }

        string probeSource = FindVerifyProbeSource();
        bool hasSteamworks = File.Exists(Path.Combine(sourceDir, "com.rlabrecque.steamworks.net.dll"));
        Console.WriteLine($"[managed_patcher] Source    : {sourceDir}");
        Console.WriteLine($"[managed_patcher] Output    : {outDir}");
        Console.WriteLine($"[managed_patcher] Payload   : {probeSource}");
        Console.WriteLine($"[managed_patcher] Steamworks: {(hasSteamworks ? "present (Steam build — official Valve Steamworks SDK)" : "absent (DRM-free build)")}");

        // 1. Copy all Managed files cleanly
        Directory.CreateDirectory(outDir);
        int copied = 0;
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            string dest = Path.Combine(outDir, name);
            File.Copy(file, dest, overwrite: true);
            copied++;
        }
        Console.WriteLine($"[managed_patcher] Copied {copied} files to {outDir}");

        // 2. Patch Steamworks.NET struct packing from Windows (Pack=8) to macOS (Pack=4) ABI
        if (hasSteamworks)
        {
            PatchSteamworksAssembly(outDir);
        }

        // 3. Compile VerifyProbe.cs against source Managed references
        using ModuleDefinition payloadMod = TypeMerger.CompilePayload(probeSource, sourceDir, hasSteamworks);

        // 4. Load Assembly-CSharp.dll from source into memory / write to outDir
        string outAssemblyPath = Path.Combine(outDir, "Assembly-CSharp.dll");
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(sourceDir);

        var readerParams = new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadWrite = false,
            InMemory = true
        };

        using AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(srcAssemblyPath, readerParams);
        ModuleDefinition mod = asm.MainModule;

        // Merge MacPortHelpers & VerifyProbe into Assembly-CSharp.dll
        TypeMerger.MergeInto(payloadMod, mod);
        Console.WriteLine("[managed_patcher] Merged MacPortHelpers and VerifyProbe into Assembly-CSharp.dll");

        // Apply all required patches
        PatchModWindowControl(mod);
        PatchSteamManager(mod, hasSteamworks);
        PatchModSteamGuard(mod);
        PatchEmporiumOption(mod);
        PatchModLoader(mod);
        HookVerifyProbe(mod);

        // Verify zero user32.dll P/Invokes remain
        VerifyNoUser32PInvokes(mod);

        asm.Write(outAssemblyPath);
        Console.WriteLine($"[managed_patcher] Successfully wrote patched Assembly-CSharp.dll -> {outAssemblyPath}");
        return 0;
    }

    private static string FindVerifyProbeSource()
    {
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "VerifyProbe.cs"),
            Path.Combine(Directory.GetCurrentDirectory(), "src", "managed_patcher", "VerifyProbe.cs"),
            Path.Combine(Directory.GetCurrentDirectory(), "VerifyProbe.cs"),
        };
        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        throw new FileNotFoundException("Could not locate VerifyProbe.cs");
    }

    private static void PatchModWindowControl(ModuleDefinition mod)
    {
        TypeDefinition t = mod.GetType("ModWindowControl")
            ?? throw new InvalidOperationException("Type ModWindowControl not found");
        TypeDefinition helpers = mod.GetType("MacPortHelpers")
            ?? throw new InvalidOperationException("Type MacPortHelpers not found");

        MethodDefinition getMonitorsHelper = helpers.Methods.First(m => m.Name == "GetMonitors");
        MethodDefinition tryGetClientRectHelper = helpers.Methods.First(m => m.Name == "TryGetClientRect");

        // Remove all user32.dll P/Invoke methods
        var pinvokes = t.Methods
            .Where(m => m.HasPInvokeInfo && m.PInvokeInfo?.Module?.Name != null &&
                        m.PInvokeInfo.Module.Name.IndexOf("user32", StringComparison.OrdinalIgnoreCase) >= 0)
            .ToList();

        if (pinvokes.Count != 12)
        {
            throw new InvalidOperationException($"Expected 12 user32.dll P/Invokes in ModWindowControl, found {pinvokes.Count}");
        }

        var removedSet = new HashSet<MethodDefinition>(pinvokes);
        foreach (var pm in pinvokes)
        {
            t.Methods.Remove(pm);
        }

        // Clean any compiler-generated nested display classes in ModWindowControl that called user32 P/Invokes
        foreach (var nested in t.NestedTypes.ToList())
        {
            foreach (var nm in nested.Methods)
            {
                if (!nm.HasBody) continue;
                bool callsRemoved = nm.Body.Instructions.Any(i => i.Operand is MethodReference mr && removedSet.Contains(mr.Resolve()));
                if (callsRemoved)
                {
                    nm.Body.ExceptionHandlers.Clear();
                    nm.Body.Variables.Clear();
                    var il = nm.Body.GetILProcessor();
                    il.Body.Instructions.Clear();
                    if (nm.ReturnType.FullName == "System.Boolean")
                    {
                        il.Append(il.Create(OpCodes.Ldc_I4_0));
                    }
                    else if (nm.ReturnType.FullName != "System.Void")
                    {
                        throw new InvalidOperationException($"Unexpected return type on {nm.FullName}");
                    }
                    il.Append(il.Create(OpCodes.Ret));
                }
            }
        }

        // 1. IsSupported => false
        ReplaceWithReturnFalse(t.Methods.First(m => m.Name == "get_IsSupported"));

        // 2. GetMonitors() => MacPortHelpers.GetMonitors()
        {
            var m = t.Methods.First(x => x.Name == "GetMonitors");
            m.Body.ExceptionHandlers.Clear();
            m.Body.Variables.Clear();
            var il = m.Body.GetILProcessor();
            il.Body.Instructions.Clear();
            il.Append(il.Create(OpCodes.Call, getMonitorsHelper));
            il.Append(il.Create(OpCodes.Ret));
        }

        // 3. TryGetClientRect(out ModWindowRect rect) => MacPortHelpers.TryGetClientRect(out rect)
        {
            var m = t.Methods.First(x => x.Name == "TryGetClientRect");
            m.Body.ExceptionHandlers.Clear();
            m.Body.Variables.Clear();
            var il = m.Body.GetILProcessor();
            il.Body.Instructions.Clear();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, tryGetClientRectHelper));
            il.Append(il.Create(OpCodes.Ret));
        }

        // 4. SetClientRect, Release, ReleaseAll, RestoreAndClear, Apply, Window -> safe no-ops
        ReplaceWithReturnFalse(t.Methods.First(m => m.Name == "SetClientRect"));
        ReplaceWithReturnFalse(t.Methods.First(m => m.Name == "Release"));
        ReplaceWithReturnFalse(t.Methods.First(m => m.Name == "RestoreAndClear"));
        ReplaceWithReturnFalse(t.Methods.First(m => m.Name == "Apply"));

        {
            var m = t.Methods.First(x => x.Name == "ReleaseAll");
            m.Body.ExceptionHandlers.Clear();
            m.Body.Variables.Clear();
            var il = m.Body.GetILProcessor();
            il.Body.Instructions.Clear();
            il.Append(il.Create(OpCodes.Ret));
        }

        {
            var m = t.Methods.First(x => x.Name == "Window");
            m.Body.ExceptionHandlers.Clear();
            m.Body.Variables.Clear();
            var il = m.Body.GetILProcessor();
            il.Body.Instructions.Clear();
            FieldReference intPtrZero = mod.ImportReference(typeof(IntPtr).GetField("Zero"));
            il.Append(il.Create(OpCodes.Ldsfld, intPtrZero));
            il.Append(il.Create(OpCodes.Ret));
        }

        Console.WriteLine($"[managed_patcher] Patched ModWindowControl (removed {pinvokes.Count} user32.dll P/Invokes)");
    }

    private static void ReplaceWithReturnFalse(MethodDefinition m)
    {
        m.Body.ExceptionHandlers.Clear();
        m.Body.Variables.Clear();
        var il = m.Body.GetILProcessor();
        il.Body.Instructions.Clear();
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ret));
    }

    private static void PatchSteamworksAssembly(string outDir)
    {
        string swPath = Path.Combine(outDir, "com.rlabrecque.steamworks.net.dll");
        if (!File.Exists(swPath))
        {
            return;
        }

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(outDir);
        var readerParams = new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadWrite = false,
            InMemory = true
        };

        using AssemblyDefinition swAsm = AssemblyDefinition.ReadAssembly(swPath, readerParams);
        ModuleDefinition swMod = swAsm.MainModule;

        int repacked = 0;
        foreach (TypeDefinition t in swMod.GetTypes())
        {
            if (t.PackingSize == 8)
            {
                t.PackingSize = 4;
                repacked++;
            }
        }

        // Rewrite Windows P/Invoke module name ("steam_api64") to macOS Steamworks.NET name ("steam_api")
        // so Unity's native macOS plugin loader resolves Contents/PlugIns/libsteam_api.dylib directly.
        int remappedModules = 0;
        foreach (ModuleReference modRef in swMod.ModuleReferences)
        {
            if (string.Equals(modRef.Name, "steam_api64", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(modRef.Name, "steam_api64.dll", StringComparison.OrdinalIgnoreCase))
            {
                modRef.Name = "steam_api";
                remappedModules++;
            }
        }

        TypeDefinition? packsizeType = swMod.GetType("Steamworks.Packsize");
        if (packsizeType != null)
        {
            FieldDefinition? valField = packsizeType.Fields.FirstOrDefault(f => f.Name == "value");
            if (valField != null && valField.HasConstant && valField.Constant is int v && v == 8)
            {
                valField.Constant = 4;
            }

            MethodDefinition? testMethod = packsizeType.Methods.FirstOrDefault(m => m.Name == "Test");
            if (testMethod != null && testMethod.HasBody)
            {
                testMethod.Body.SimplifyMacros();
                foreach (Instruction ins in testMethod.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int imm)
                    {
                        if (imm == 32) ins.Operand = 24;
                        else if (imm == 616) ins.Operand = 612;
                    }
                }
                testMethod.Body.OptimizeMacros();
            }
        }

        swAsm.Write(swPath);
        Console.WriteLine($"[managed_patcher] Patched com.rlabrecque.steamworks.net.dll for macOS Steamworks ABI (Pack=4 on {repacked} structs, remapped {remappedModules} native module ref(s) -> steam_api)");
    }

    private static void PatchSteamManager(ModuleDefinition mod, bool hasSteamworks)
    {
        TypeDefinition? t = mod.GetType("SteamManager");
        if (t == null)
        {
            if (!hasSteamworks)
            {
                Console.WriteLine("[managed_patcher] SteamManager not found (DRM-free build); skipping SteamManager patch");
                return;
            }
            throw new InvalidOperationException("Type SteamManager not found in Steam build");
        }
        if (!hasSteamworks)
        {
            throw new InvalidOperationException("SteamManager exists in Assembly-CSharp.dll, but com.rlabrecque.steamworks.net.dll is missing");
        }

        TypeDefinition helpers = mod.GetType("MacPortHelpers")
            ?? throw new InvalidOperationException("Type MacPortHelpers not found");

        MethodDefinition awake = t.Methods.First(m => m.Name == "Awake");
        MethodDefinition initHelper = helpers.Methods.First(m => m.Name == "InitSteamMac");
        FieldDefinition fInitialized = t.Fields.First(f => f.Name == "m_bInitialized");
        FieldDefinition fEverInit = t.Fields.First(f => f.Name == "s_EverInitialized");

        // Locate DllCheck.Test() in Awake(), keep everything up to its branch target,
        // and replace the rest with InitSteamMac (which skips RestartAppIfNecessary —
        // impossible for a Windows-only Steam depot on macOS — and calls real Valve SteamAPI.Init()
        // while keeping the original game's non-blocking fallback if Steam is not running).
        var ins = awake.Body.Instructions;
        int dllCheckIdx = -1;
        for (int i = 0; i < ins.Count; i++)
        {
            if (ins[i].Operand is MethodReference mr &&
                mr.DeclaringType.Name == "DllCheck" &&
                mr.Name == "Test")
            {
                dllCheckIdx = i;
                break;
            }
        }
        if (dllCheckIdx < 0)
        {
            throw new InvalidOperationException("Could not find DllCheck.Test() in SteamManager.Awake()");
        }

        int restartIdx = -1;
        for (int i = dllCheckIdx; i < ins.Count; i++)
        {
            if (ins[i].Operand is MethodReference mr && mr.Name == "RestartAppIfNecessary")
            {
                restartIdx = i;
                break;
            }
        }
        if (restartIdx < 0)
        {
            throw new InvalidOperationException("Could not find RestartAppIfNecessary in SteamManager.Awake()");
        }

        // Back up to the start of the try block (ldc.i4 4348910 before AppId_t..ctor)
        int cutIdx = restartIdx;
        while (cutIdx > dllCheckIdx && ins[cutIdx].OpCode != OpCodes.Ldc_I4)
        {
            cutIdx--;
        }
        if (cutIdx <= dllCheckIdx)
        {
            throw new InvalidOperationException("Unexpected IL layout in SteamManager.Awake()");
        }

        awake.Body.ExceptionHandlers.Clear();
        while (ins.Count > cutIdx)
        {
            ins.RemoveAt(ins.Count - 1);
        }

        var il = awake.Body.GetILProcessor();
        var ldThis = il.Create(OpCodes.Ldarg_0);
        for (int i = 0; i < ins.Count; i++)
        {
            if (ins[i].Operand is Instruction target && !ins.Contains(target))
            {
                ins[i].Operand = ldThis;
            }
        }

        il.Append(ldThis);
        il.Append(il.Create(OpCodes.Ldflda, fInitialized));
        il.Append(il.Create(OpCodes.Ldsflda, fEverInit));
        il.Append(il.Create(OpCodes.Call, initHelper));
        il.Append(il.Create(OpCodes.Ret));

        awake.Body.OptimizeMacros();
        Console.WriteLine("[managed_patcher] Patched SteamManager.Awake() for native macOS Steamworks initialization");
    }

    private static void PatchModSteamGuard(ModuleDefinition mod)
    {
        TypeDefinition t = mod.GetType("ModSteamGuard")
            ?? throw new InvalidOperationException("Type ModSteamGuard not found");
        MethodDefinition install = t.Methods.First(m => m.Name == "Install");
        FieldDefinition fHarmony = t.Fields.First(f => f.Name == "harmony");

        // Move original body into private static InstallCore() so callers of Install() keep pointing at Install()
        var installCore = new MethodDefinition(
            "InstallCore",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);

        installCore.Body = new MethodBody(installCore)
        {
            InitLocals = install.Body.InitLocals,
            MaxStackSize = install.Body.MaxStackSize
        };
        foreach (var v in install.Body.Variables)
        {
            installCore.Body.Variables.Add(new VariableDefinition(v.VariableType));
        }
        var varMap = new Dictionary<VariableDefinition, VariableDefinition>();
        for (int i = 0; i < install.Body.Variables.Count; i++)
        {
            varMap[install.Body.Variables[i]] = installCore.Body.Variables[i];
        }
        foreach (var oldIns in install.Body.Instructions)
        {
            if (oldIns.Operand is VariableDefinition vd) oldIns.Operand = varMap[vd];
            installCore.Body.Instructions.Add(oldIns);
        }
        foreach (var eh in install.Body.ExceptionHandlers)
        {
            installCore.Body.ExceptionHandlers.Add(eh);
        }
        t.Methods.Add(installCore);

        // Replace Install() body with try { InstallCore(); } catch (Exception ex) { harmony = null; Debug.LogWarning(...); }
        install.Body.ExceptionHandlers.Clear();
        install.Body.Variables.Clear();
        var exVar = new VariableDefinition(mod.ImportReference(typeof(Exception)));
        install.Body.Variables.Add(exVar);
        install.Body.InitLocals = true;

        var il = install.Body.GetILProcessor();
        il.Body.Instructions.Clear();

        TypeReference unityDebug = mod.Types.FirstOrDefault(x => x.FullName == "UnityEngine.Debug")
            ?? (TypeReference)new TypeReference("UnityEngine", "Debug", mod,
                mod.AssemblyReferences.First(r => r.Name == "UnityEngine.CoreModule"));
        MethodReference logWarning = mod.ImportReference(new MethodReference("LogWarning", mod.TypeSystem.Void, unityDebug)
        {
            Parameters = { new ParameterDefinition(mod.TypeSystem.Object) }
        });
        MethodReference exGetMsg = mod.ImportReference(typeof(Exception).GetProperty("Message")!.GetGetMethod()!);
        MethodReference strConcat = mod.ImportReference(typeof(string).GetMethod("Concat", new[] { typeof(string), typeof(string) })!);

        var tryStart = il.Create(OpCodes.Call, installCore);
        var leaveTry = il.Create(OpCodes.Leave_S, Instruction.Create(OpCodes.Ret)); // target patched below
        var catchStart = il.Create(OpCodes.Stloc, exVar);
        var ldNull = il.Create(OpCodes.Ldnull);
        var stHarmony = il.Create(OpCodes.Stsfld, fHarmony);
        var ldMsgPrefix = il.Create(OpCodes.Ldstr, "[ModSteamGuard] Harmony guard failed on this runtime; continuing safely: ");
        var ldEx = il.Create(OpCodes.Ldloc, exVar);
        var callMsg = il.Create(OpCodes.Callvirt, exGetMsg);
        var callConcat = il.Create(OpCodes.Call, strConcat);
        var callWarn = il.Create(OpCodes.Call, logWarning);
        var leaveCatch = il.Create(OpCodes.Leave_S, Instruction.Create(OpCodes.Ret));
        var retIns = il.Create(OpCodes.Ret);

        leaveTry.Operand = retIns;
        leaveCatch.Operand = retIns;

        il.Append(tryStart);
        il.Append(leaveTry);
        il.Append(catchStart);
        il.Append(ldNull);
        il.Append(stHarmony);
        il.Append(ldMsgPrefix);
        il.Append(ldEx);
        il.Append(callMsg);
        il.Append(callConcat);
        il.Append(callWarn);
        il.Append(leaveCatch);
        il.Append(retIns);

        install.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = mod.ImportReference(typeof(Exception)),
            TryStart = tryStart,
            TryEnd = catchStart,
            HandlerStart = catchStart,
            HandlerEnd = retIns
        });

        install.Body.OptimizeMacros();
        Console.WriteLine("[managed_patcher] Patched ModSteamGuard.Install() with safe Harmony exception guard");
    }

    private static void PatchEmporiumOption(ModuleDefinition mod)
    {
        TypeDefinition t = mod.GetType("EmporiumOption")
            ?? throw new InvalidOperationException("Type EmporiumOption not found");
        TypeDefinition helpers = mod.GetType("MacPortHelpers")
            ?? throw new InvalidOperationException("Type MacPortHelpers not found");

        AssemblyNameReference coreMod = mod.AssemblyReferences.First(r => r.Name == "UnityEngine.CoreModule");
        TypeReference appType = new TypeReference("UnityEngine", "Application", mod, coreMod);
        TypeReference runtimePlatformType = new TypeReference("UnityEngine", "RuntimePlatform", mod, coreMod)
        {
            IsValueType = true
        };
        MethodReference getPlatform = mod.ImportReference(new MethodReference("get_platform", runtimePlatformType, appType));

        // 1. WaitForResolutionThenAdjust(int targetW, int targetH)
        {
            MethodDefinition m = t.Methods.First(x => x.Name == "WaitForResolutionThenAdjust");
            MethodDefinition macWait = helpers.Methods.First(x => x.Name == "WaitForResolutionThenAdjustMac");
            m.Body.SimplifyMacros();
            var il = m.Body.GetILProcessor();
            Instruction origFirst = m.Body.Instructions[0];

            var c1 = il.Create(OpCodes.Call, getPlatform);
            var c2 = il.Create(OpCodes.Ldc_I4_1); // RuntimePlatform.OSXPlayer == 1
            var c3 = il.Create(OpCodes.Bne_Un, origFirst);
            var c4 = il.Create(OpCodes.Ldarg_0);
            var c5 = il.Create(OpCodes.Ldarg_1);
            var c6 = il.Create(OpCodes.Ldarg_2);
            var c7 = il.Create(OpCodes.Call, macWait);
            var c8 = il.Create(OpCodes.Ret);

            il.InsertBefore(origFirst, c1);
            il.InsertBefore(origFirst, c2);
            il.InsertBefore(origFirst, c3);
            il.InsertBefore(origFirst, c4);
            il.InsertBefore(origFirst, c5);
            il.InsertBefore(origFirst, c6);
            il.InsertBefore(origFirst, c7);
            il.InsertBefore(origFirst, c8);
            m.Body.OptimizeMacros();
        }

        // 2. RecoverDisplayAfterFocus()
        {
            MethodDefinition m = t.Methods.First(x => x.Name == "RecoverDisplayAfterFocus");
            MethodDefinition macRecover = helpers.Methods.First(x => x.Name == "RecoverDisplayAfterFocusMac");
            m.Body.SimplifyMacros();
            var il = m.Body.GetILProcessor();
            Instruction origFirst = m.Body.Instructions[0];

            var c1 = il.Create(OpCodes.Call, getPlatform);
            var c2 = il.Create(OpCodes.Ldc_I4_1); // RuntimePlatform.OSXPlayer == 1
            var c3 = il.Create(OpCodes.Bne_Un, origFirst);
            var c4 = il.Create(OpCodes.Ldarg_0);
            var c5 = il.Create(OpCodes.Call, macRecover);
            var c6 = il.Create(OpCodes.Ret);

            il.InsertBefore(origFirst, c1);
            il.InsertBefore(origFirst, c2);
            il.InsertBefore(origFirst, c3);
            il.InsertBefore(origFirst, c4);
            il.InsertBefore(origFirst, c5);
            il.InsertBefore(origFirst, c6);
            m.Body.OptimizeMacros();
        }

        Console.WriteLine("[managed_patcher] Patched EmporiumOption macOS display guards");
    }

    private static void PatchModLoader(ModuleDefinition mod)
    {
        TypeDefinition t = mod.GetType("ModLoader")
            ?? throw new InvalidOperationException("Type ModLoader not found");
        TypeDefinition helpers = mod.GetType("MacPortHelpers")
            ?? throw new InvalidOperationException("Type MacPortHelpers not found");

        AssemblyNameReference coreMod = mod.AssemblyReferences.First(r => r.Name == "UnityEngine.CoreModule");
        TypeReference appType = new TypeReference("UnityEngine", "Application", mod, coreMod);
        TypeReference runtimePlatformType = new TypeReference("UnityEngine", "RuntimePlatform", mod, coreMod)
        {
            IsValueType = true
        };
        MethodReference getPlatform = mod.ImportReference(new MethodReference("get_platform", runtimePlatformType, appType));

        MethodDefinition getModsPath = t.Methods.First(x => x.Name == "get_ModsPath");
        MethodDefinition macModsPath = helpers.Methods.First(x => x.Name == "GetMacModsPath");
        getModsPath.Body.SimplifyMacros();
        var il = getModsPath.Body.GetILProcessor();
        Instruction origFirst = getModsPath.Body.Instructions[0];

        il.InsertBefore(origFirst, il.Create(OpCodes.Call, getPlatform));
        il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(origFirst, il.Create(OpCodes.Bne_Un, origFirst));
        il.InsertBefore(origFirst, il.Create(OpCodes.Call, macModsPath));
        il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
        getModsPath.Body.OptimizeMacros();

        Console.WriteLine("[managed_patcher] Patched ModLoader.ModsPath to resolve <dir>/Mods sibling to .app on macOS");
    }

    private static void HookVerifyProbe(ModuleDefinition mod)
    {
        TypeDefinition probe = mod.GetType("VerifyProbe")
            ?? throw new InvalidOperationException("Type VerifyProbe not found");
        MethodDefinition ensureInstalled = probe.Methods.First(m => m.Name == "EnsureInstalled");

        // Hook into LetterboxManager.Bootstrap() (listed in RuntimeInitializeOnLoads.json)
        TypeDefinition lb = mod.GetType("LetterboxManager")
            ?? throw new InvalidOperationException("Type LetterboxManager not found");
        MethodDefinition bootstrap = lb.Methods.First(m => m.Name == "Bootstrap");
        InsertBeforeRet(bootstrap, ensureInstalled);

        // Also hook into EmporiumOption.Awake() (idempotent check)
        TypeDefinition opt = mod.GetType("EmporiumOption")
            ?? throw new InvalidOperationException("Type EmporiumOption not found");
        MethodDefinition optAwake = opt.Methods.First(m => m.Name == "Awake");
        var il = optAwake.Body.GetILProcessor();
        il.InsertBefore(optAwake.Body.Instructions[0], il.Create(OpCodes.Call, ensureInstalled));

        Console.WriteLine("[managed_patcher] Hooked opt-in VerifyProbe into LetterboxManager.Bootstrap and EmporiumOption.Awake");
    }

    private static void InsertBeforeRet(MethodDefinition method, MethodDefinition callTarget)
    {
        method.Body.SimplifyMacros();
        var il = method.Body.GetILProcessor();
        var rets = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
        foreach (var r in rets)
        {
            var callIns = il.Create(OpCodes.Call, callTarget);
            il.InsertBefore(r, callIns);
            // Redirect any branch targeting r to callIns
            foreach (var ins in method.Body.Instructions)
            {
                if (ins != callIns && ins.Operand == r)
                {
                    ins.Operand = callIns;
                }
            }
        }
        method.Body.OptimizeMacros();
    }

    private static void VerifyNoUser32PInvokes(ModuleDefinition mod)
    {
        foreach (var t in mod.GetTypes())
        {
            foreach (var m in t.Methods)
            {
                if (m.HasPInvokeInfo && m.PInvokeInfo?.Module?.Name != null &&
                    m.PInvokeInfo.Module.Name.IndexOf("user32", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    throw new InvalidOperationException($"Remaining user32 P/Invoke found: {m.FullName}");
                }
                if (m.HasBody)
                {
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.Operand is MethodReference mr && mr.DeclaringType.FullName == "ModWindowControl")
                        {
                            var resolved = mr.Resolve();
                            if (resolved == null)
                            {
                                throw new InvalidOperationException($"Dangling ModWindowControl reference {mr.FullName} in {m.FullName}");
                            }
                        }
                    }
                }
            }
        }
    }
}

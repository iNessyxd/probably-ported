using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mono.Cecil;
using Mono.Cecil.Cil;
using CecilInstruction = Mono.Cecil.Cil.Instruction;

namespace ManagedPatcher;

public static class TypeMerger
{
    public static ModuleDefinition CompilePayload(string sourcePath, string managedDir, bool hasSteamworks)
    {
        string code = File.ReadAllText(sourcePath);
        var parseOpts = new CSharpParseOptions(
            LanguageVersion.Latest,
            preprocessorSymbols: hasSteamworks ? new[] { "HAS_STEAMWORKS" } : Array.Empty<string>());
        var syntaxTree = CSharpSyntaxTree.ParseText(code, parseOpts);

        var refs = new List<MetadataReference>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Prefer netstandard.dll + mscorlib.dll + System*.dll + Assembly-CSharp.dll + Unity*.dll from source managed dir
        foreach (string dll in Directory.GetFiles(managedDir, "*.dll").OrderBy(x => x))
        {
            string name = Path.GetFileNameWithoutExtension(dll);
            if (seenNames.Add(name))
            {
                refs.Add(MetadataReference.CreateFromFile(dll));
            }
        }

        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release,
            allowUnsafe: false);

        var compilation = CSharpCompilation.Create(
            "__MacVerifyProbeTemp__",
            new[] { syntaxTree },
            refs,
            options);

        var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        if (!emit.Success)
        {
            var errors = emit.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.ToString());
            throw new InvalidOperationException("Failed to compile VerifyProbe.cs:\n" + string.Join("\n", errors));
        }

        ms.Position = 0;
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managedDir);
        return ModuleDefinition.ReadModule(ms, new ReaderParameters { AssemblyResolver = resolver });
    }

    public static void MergeInto(ModuleDefinition srcMod, ModuleDefinition dstMod)
    {
        var typeMap = new Dictionary<TypeDefinition, TypeDefinition>();
        var fieldMap = new Dictionary<FieldDefinition, FieldDefinition>();
        var methodMap = new Dictionary<MethodDefinition, MethodDefinition>();

        // 1. Create type shells
        foreach (var t in srcMod.Types)
        {
            if (t.Name == "<Module>") continue;
            var nt = CreateTypeShell(t, null, dstMod, typeMap);
            dstMod.Types.Add(nt);
        }

        var ctx = new CloneContext(srcMod, dstMod, typeMap, fieldMap, methodMap);

        // 2. Populate bases, interfaces, fields, method signatures
        foreach (var kv in typeMap)
        {
            PopulateTypeMembers(kv.Key, kv.Value, ctx);
        }

        // 3. Populate method bodies and custom attributes
        foreach (var kv in typeMap)
        {
            CopyCustomAttributes(kv.Key, kv.Value, ctx, null, null);
            foreach (var srcField in kv.Key.Fields)
            {
                CopyCustomAttributes(srcField, fieldMap[srcField], ctx, kv.Value, null);
            }
            foreach (var srcProp in kv.Key.Properties)
            {
                var dstProp = kv.Value.Properties.FirstOrDefault(p => p.Name == srcProp.Name);
                if (dstProp != null) CopyCustomAttributes(srcProp, dstProp, ctx, kv.Value, null);
            }
            foreach (var srcEv in kv.Key.Events)
            {
                var dstEv = kv.Value.Events.FirstOrDefault(e => e.Name == srcEv.Name);
                if (dstEv != null) CopyCustomAttributes(srcEv, dstEv, ctx, kv.Value, null);
            }
            foreach (var srcMethod in kv.Key.Methods)
            {
                var dstMethod = methodMap[srcMethod];
                CopyCustomAttributes(srcMethod, dstMethod, ctx, kv.Value, dstMethod);
                foreach (int i in Enumerable.Range(0, srcMethod.Parameters.Count))
                {
                    CopyCustomAttributes(srcMethod.Parameters[i], dstMethod.Parameters[i], ctx, kv.Value, dstMethod);
                }
                if (srcMethod.HasBody)
                {
                    CopyMethodBody(srcMethod, dstMethod, kv.Value, ctx);
                }
            }
        }
    }

    private static TypeDefinition CreateTypeShell(
        TypeDefinition src,
        TypeDefinition? dstDeclaring,
        ModuleDefinition dstMod,
        Dictionary<TypeDefinition, TypeDefinition> typeMap)
    {
        var dst = new TypeDefinition(src.Namespace, src.Name, src.Attributes);
        if (src.ClassSize > 0) dst.ClassSize = src.ClassSize;
        if (src.PackingSize > 0) dst.PackingSize = src.PackingSize;

        foreach (var gp in src.GenericParameters)
        {
            var ngp = new GenericParameter(gp.Name, dst) { Attributes = gp.Attributes };
            dst.GenericParameters.Add(ngp);
        }

        typeMap[src] = dst;

        foreach (var nested in src.NestedTypes)
        {
            var nDst = CreateTypeShell(nested, dst, dstMod, typeMap);
            dst.NestedTypes.Add(nDst);
        }

        return dst;
    }

    private static void PopulateTypeMembers(TypeDefinition src, TypeDefinition dst, CloneContext ctx)
    {
        if (src.BaseType != null)
        {
            dst.BaseType = ctx.ImportType(src.BaseType, dst, null);
        }

        foreach (var iface in src.Interfaces)
        {
            dst.Interfaces.Add(new InterfaceImplementation(ctx.ImportType(iface.InterfaceType, dst, null)));
        }

        for (int i = 0; i < src.GenericParameters.Count; i++)
        {
            foreach (var c in src.GenericParameters[i].Constraints)
            {
                dst.GenericParameters[i].Constraints.Add(
                    new GenericParameterConstraint(ctx.ImportType(c.ConstraintType, dst, null)));
            }
        }

        foreach (var sf in src.Fields)
        {
            var df = new FieldDefinition(sf.Name, sf.Attributes, ctx.ImportType(sf.FieldType, dst, null));
            if (sf.HasConstant) df.Constant = sf.Constant;
            if (sf.InitialValue != null && sf.InitialValue.Length > 0) df.InitialValue = sf.InitialValue.ToArray();
            dst.Fields.Add(df);
            ctx.FieldMap[sf] = df;
        }

        foreach (var sm in src.Methods)
        {
            var dm = new MethodDefinition(sm.Name, sm.Attributes, ctx.DstMod.TypeSystem.Void)
            {
                ImplAttributes = sm.ImplAttributes,
                CallingConvention = sm.CallingConvention
            };

            foreach (var gp in sm.GenericParameters)
            {
                dm.GenericParameters.Add(new GenericParameter(gp.Name, dm) { Attributes = gp.Attributes });
            }
            for (int i = 0; i < sm.GenericParameters.Count; i++)
            {
                foreach (var c in sm.GenericParameters[i].Constraints)
                {
                    dm.GenericParameters[i].Constraints.Add(
                        new GenericParameterConstraint(ctx.ImportType(c.ConstraintType, dst, dm)));
                }
            }

            dm.ReturnType = ctx.ImportType(sm.ReturnType, dst, dm);
            foreach (var sp in sm.Parameters)
            {
                var dp = new ParameterDefinition(sp.Name, sp.Attributes, ctx.ImportType(sp.ParameterType, dst, dm));
                if (sp.HasConstant) dp.Constant = sp.Constant;
                dm.Parameters.Add(dp);
            }

            foreach (var ov in sm.Overrides)
            {
                dm.Overrides.Add(ctx.ImportMethod(ov, dst, dm));
            }

            if (sm.HasPInvokeInfo && sm.PInvokeInfo != null)
            {
                string modName = sm.PInvokeInfo.Module?.Name ?? "__Internal";
                var modRef = ctx.DstMod.ModuleReferences.FirstOrDefault(r => r.Name == modName);
                if (modRef == null)
                {
                    modRef = new ModuleReference(modName);
                    ctx.DstMod.ModuleReferences.Add(modRef);
                }
                dm.PInvokeInfo = new PInvokeInfo(sm.PInvokeInfo.Attributes, sm.PInvokeInfo.EntryPoint, modRef);
            }

            dst.Methods.Add(dm);
            ctx.MethodMap[sm] = dm;
        }

        foreach (var sp in src.Properties)
        {
            var dp = new PropertyDefinition(sp.Name, sp.Attributes, ctx.ImportType(sp.PropertyType, dst, null))
            {
                GetMethod = sp.GetMethod != null && ctx.MethodMap.TryGetValue(sp.GetMethod, out var gm) ? gm : null,
                SetMethod = sp.SetMethod != null && ctx.MethodMap.TryGetValue(sp.SetMethod, out var sm) ? sm : null
            };
            if (sp.HasConstant) dp.Constant = sp.Constant;
            dst.Properties.Add(dp);
        }

        foreach (var se in src.Events)
        {
            var de = new EventDefinition(se.Name, se.Attributes, ctx.ImportType(se.EventType, dst, null))
            {
                AddMethod = se.AddMethod != null && ctx.MethodMap.TryGetValue(se.AddMethod, out var am) ? am : null,
                RemoveMethod = se.RemoveMethod != null && ctx.MethodMap.TryGetValue(se.RemoveMethod, out var rm) ? rm : null,
                InvokeMethod = se.InvokeMethod != null && ctx.MethodMap.TryGetValue(se.InvokeMethod, out var im) ? im : null
            };
            dst.Events.Add(de);
        }
    }

    private static void CopyCustomAttributes(
        ICustomAttributeProvider src,
        ICustomAttributeProvider dst,
        CloneContext ctx,
        TypeDefinition? dstType,
        MethodDefinition? dstMethod)
    {
        if (!src.HasCustomAttributes) return;
        foreach (var ca in src.CustomAttributes)
        {
            var nca = new CustomAttribute(ctx.ImportMethod(ca.Constructor, dstType, dstMethod));
            foreach (var arg in ca.ConstructorArguments)
            {
                nca.ConstructorArguments.Add(new CustomAttributeArgument(
                    ctx.ImportType(arg.Type, dstType, dstMethod),
                    arg.Value is TypeReference tr ? ctx.ImportType(tr, dstType, dstMethod) : arg.Value));
            }
            foreach (var fa in ca.Fields)
            {
                nca.Fields.Add(new CustomAttributeNamedArgument(fa.Name, new CustomAttributeArgument(
                    ctx.ImportType(fa.Argument.Type, dstType, dstMethod),
                    fa.Argument.Value is TypeReference tr ? ctx.ImportType(tr, dstType, dstMethod) : fa.Argument.Value)));
            }
            foreach (var pa in ca.Properties)
            {
                nca.Properties.Add(new CustomAttributeNamedArgument(pa.Name, new CustomAttributeArgument(
                    ctx.ImportType(pa.Argument.Type, dstType, dstMethod),
                    pa.Argument.Value is TypeReference tr ? ctx.ImportType(tr, dstType, dstMethod) : pa.Argument.Value)));
            }
            dst.CustomAttributes.Add(nca);
        }
    }

    private static void CopyMethodBody(MethodDefinition sm, MethodDefinition dm, TypeDefinition dstType, CloneContext ctx)
    {
        var sb = sm.Body;
        var db = new MethodBody(dm)
        {
            InitLocals = sb.InitLocals,
            MaxStackSize = sb.MaxStackSize
        };

        var varMap = new Dictionary<VariableDefinition, VariableDefinition>();
        foreach (var sv in sb.Variables)
        {
            var dv = new VariableDefinition(ctx.ImportType(sv.VariableType, dstType, dm));
            db.Variables.Add(dv);
            varMap[sv] = dv;
        }

        var ilMap = new Dictionary<CecilInstruction, CecilInstruction>();
        foreach (var ins in sb.Instructions)
        {
            CecilInstruction ni = CloneInstructionShell(ins, dm, dstType, varMap, ctx);
            db.Instructions.Add(ni);
            ilMap[ins] = ni;
        }

        // Fix branch operands
        foreach (var ins in sb.Instructions)
        {
            var ni = ilMap[ins];
            if (ins.Operand is CecilInstruction target)
            {
                ni.Operand = ilMap[target];
            }
            else if (ins.Operand is CecilInstruction[] targets)
            {
                ni.Operand = targets.Select(t => ilMap[t]).ToArray();
            }
        }

        foreach (var eh in sb.ExceptionHandlers)
        {
            var neh = new ExceptionHandler(eh.HandlerType)
            {
                TryStart = eh.TryStart != null ? ilMap[eh.TryStart] : null,
                TryEnd = eh.TryEnd != null ? ilMap[eh.TryEnd] : null,
                HandlerStart = eh.HandlerStart != null ? ilMap[eh.HandlerStart] : null,
                HandlerEnd = eh.HandlerEnd != null ? ilMap[eh.HandlerEnd] : null,
                FilterStart = eh.FilterStart != null ? ilMap[eh.FilterStart] : null,
                CatchType = eh.CatchType != null ? ctx.ImportType(eh.CatchType, dstType, dm) : null
            };
            db.ExceptionHandlers.Add(neh);
        }

        dm.Body = db;
    }

    private static CecilInstruction CloneInstructionShell(
        CecilInstruction ins,
        MethodDefinition dm,
        TypeDefinition dstType,
        Dictionary<VariableDefinition, VariableDefinition> varMap,
        CloneContext ctx)
    {
        var op = ins.OpCode;
        var operand = ins.Operand;
        if (operand == null) return CecilInstruction.Create(op);
        if (operand is CecilInstruction)
            return CecilInstruction.Create(op, CecilInstruction.Create(OpCodes.Nop)); // patched in second pass
        if (operand is CecilInstruction[])
            return CecilInstruction.Create(op, Array.Empty<CecilInstruction>()); // patched in second pass
        if (operand is VariableDefinition vd)
            return CecilInstruction.Create(op, varMap[vd]);
        if (operand is ParameterDefinition pd)
            return CecilInstruction.Create(op, pd == ins.Operand && pd.Index == -1 ? dm.Body.ThisParameter : dm.Parameters[pd.Index]);
        if (operand is TypeReference tr)
            return CecilInstruction.Create(op, ctx.ImportType(tr, dstType, dm));
        if (operand is MethodReference mr)
            return CecilInstruction.Create(op, ctx.ImportMethod(mr, dstType, dm));
        if (operand is FieldReference fr)
            return CecilInstruction.Create(op, ctx.ImportField(fr, dstType, dm));
        if (operand is CallSite cs)
        {
            var ncs = new CallSite(ctx.ImportType(cs.ReturnType, dstType, dm))
            {
                HasThis = cs.HasThis,
                ExplicitThis = cs.ExplicitThis,
                CallingConvention = cs.CallingConvention
            };
            foreach (var p in cs.Parameters)
            {
                ncs.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, ctx.ImportType(p.ParameterType, dstType, dm)));
            }
            return CecilInstruction.Create(op, ncs);
        }
        if (operand is string s) return CecilInstruction.Create(op, s);
        if (operand is int i) return CecilInstruction.Create(op, i);
        if (operand is long l) return CecilInstruction.Create(op, l);
        if (operand is float f) return CecilInstruction.Create(op, f);
        if (operand is double d) return CecilInstruction.Create(op, d);
        if (operand is sbyte sb) return CecilInstruction.Create(op, sb);
        if (operand is byte b) return CecilInstruction.Create(op, b);

        throw new NotSupportedException($"Unsupported IL operand type {operand.GetType()} in {op}");
    }

    private sealed class CloneContext
    {
        public ModuleDefinition SrcMod { get; }
        public ModuleDefinition DstMod { get; }
        public Dictionary<TypeDefinition, TypeDefinition> TypeMap { get; }
        public Dictionary<FieldDefinition, FieldDefinition> FieldMap { get; }
        public Dictionary<MethodDefinition, MethodDefinition> MethodMap { get; }

        public CloneContext(
            ModuleDefinition srcMod,
            ModuleDefinition dstMod,
            Dictionary<TypeDefinition, TypeDefinition> typeMap,
            Dictionary<FieldDefinition, FieldDefinition> fieldMap,
            Dictionary<MethodDefinition, MethodDefinition> methodMap)
        {
            SrcMod = srcMod;
            DstMod = dstMod;
            TypeMap = typeMap;
            FieldMap = fieldMap;
            MethodMap = methodMap;
        }

        public TypeReference ImportType(TypeReference tr, TypeDefinition? dstType, MethodDefinition? dstMethod)
        {
            if (tr is GenericParameter gp)
            {
                if (gp.Type == GenericParameterType.Method &&
                    gp.Owner is MethodDefinition ownerMd &&
                    MethodMap.ContainsKey(ownerMd) &&
                    dstMethod != null &&
                    gp.Position < dstMethod.GenericParameters.Count)
                {
                    return dstMethod.GenericParameters[gp.Position];
                }
                if (gp.Type == GenericParameterType.Type &&
                    gp.Owner is TypeDefinition ownerTd &&
                    TypeMap.ContainsKey(ownerTd) &&
                    dstType != null &&
                    gp.Position < dstType.GenericParameters.Count)
                {
                    return dstType.GenericParameters[gp.Position];
                }
                return gp;
            }
            if (tr is ByReferenceType br)
                return new ByReferenceType(ImportType(br.ElementType, dstType, dstMethod));
            if (tr is ArrayType at)
            {
                var nat = new ArrayType(ImportType(at.ElementType, dstType, dstMethod), at.Rank);
                if (at.Rank > 1)
                {
                    nat.Dimensions.Clear();
                    foreach (var dim in at.Dimensions) nat.Dimensions.Add(dim);
                }
                return nat;
            }
            if (tr is PointerType pt)
                return new PointerType(ImportType(pt.ElementType, dstType, dstMethod));
            if (tr is RequiredModifierType rmt)
                return new RequiredModifierType(ImportType(rmt.ModifierType, dstType, dstMethod), ImportType(rmt.ElementType, dstType, dstMethod));
            if (tr is OptionalModifierType omt)
                return new OptionalModifierType(ImportType(omt.ModifierType, dstType, dstMethod), ImportType(omt.ElementType, dstType, dstMethod));
            if (tr is GenericInstanceType git)
            {
                var elem = ImportType(git.ElementType, dstType, dstMethod);
                var ngit = new GenericInstanceType(elem);
                foreach (var ga in git.GenericArguments)
                    ngit.GenericArguments.Add(ImportType(ga, dstType, dstMethod));
                return ngit;
            }

            if (tr is TypeDefinition tdDirect && TypeMap.TryGetValue(tdDirect, out var mappedDirect))
                return mappedDirect;

            if (tr.Scope is AssemblyNameReference anr && anr.Name == DstMod.Assembly.Name.Name)
            {
                var found = FindTypeInModule(DstMod, tr);
                if (found != null) return found;
            }
            else if (tr.Scope == SrcMod)
            {
                var td = tr.Resolve();
                if (td != null && TypeMap.TryGetValue(td, out var mapped))
                    return mapped;
            }

            return DstMod.ImportReference(tr);
        }

        private static TypeDefinition? FindTypeInModule(ModuleDefinition mod, TypeReference tr)
        {
            if (tr.DeclaringType != null)
            {
                var parent = FindTypeInModule(mod, tr.DeclaringType);
                return parent?.NestedTypes.FirstOrDefault(n => n.Name == tr.Name);
            }
            return mod.GetType(tr.Namespace, tr.Name);
        }

        public FieldReference ImportField(FieldReference fr, TypeDefinition? dstType, MethodDefinition? dstMethod)
        {
            if (fr is FieldDefinition fdDirect && FieldMap.TryGetValue(fdDirect, out var mappedFd))
                return mappedFd;

            var decl = ImportType(fr.DeclaringType, dstType, dstMethod);
            if (decl is TypeDefinition tdDecl && tdDecl.Module == DstMod)
            {
                return tdDecl.Fields.First(f => f.Name == fr.Name);
            }
            if (fr.DeclaringType is GenericInstanceType)
            {
                var resolved = fr.Resolve();
                var ft = resolved != null ? ImportType(resolved.FieldType, dstType, dstMethod) : ImportType(fr.FieldType, dstType, dstMethod);
                return new FieldReference(fr.Name, ft, decl);
            }
            if (decl.Scope == DstMod)
            {
                var resolved = decl.Resolve();
                var f = resolved?.Fields.FirstOrDefault(x => x.Name == fr.Name);
                if (f != null) return f;
            }
            return DstMod.ImportReference(fr);
        }

        public MethodReference ImportMethod(MethodReference mr, TypeDefinition? dstType, MethodDefinition? dstMethod)
        {
            if (mr is GenericInstanceMethod gim)
            {
                var elem = ImportMethod(gim.ElementMethod, dstType, dstMethod);
                var ngim = new GenericInstanceMethod(elem);
                foreach (var ga in gim.GenericArguments)
                    ngim.GenericArguments.Add(ImportType(ga, dstType, dstMethod));
                return ngim;
            }

            if (mr is MethodDefinition mdDirect && MethodMap.TryGetValue(mdDirect, out var mappedMd))
                return mappedMd;

            var decl = ImportType(mr.DeclaringType, dstType, dstMethod);

            if (mr.DeclaringType.Scope == SrcMod || (decl is TypeDefinition td && td.Module == DstMod))
            {
                var resolvedSrc = mr.Resolve();
                if (resolvedSrc != null && MethodMap.TryGetValue(resolvedSrc, out var mappedFromSrc))
                {
                    if (decl is GenericInstanceType)
                    {
                        return CloneMethodReferenceWithDeclaringType(mappedFromSrc, decl, dstType, dstMethod);
                    }
                    return mappedFromSrc;
                }

                var targetTd = decl.Resolve();
                if (targetTd != null && targetTd.Module == DstMod)
                {
                    var match = FindMatchingMethod(targetTd, mr, dstType, dstMethod);
                    if (match != null)
                    {
                        if (decl is GenericInstanceType)
                            return CloneMethodReferenceWithDeclaringType(match, decl, dstType, dstMethod);
                        return match;
                    }
                }
            }

            if (decl is GenericInstanceType)
            {
                var resolved = mr.Resolve();
                if (resolved != null)
                    return CloneMethodReferenceWithDeclaringType(resolved, decl, dstType, dstMethod);
            }

            if (mr.HasGenericParameters || mr.DeclaringType.HasGenericParameters || ContainsMethodGenericParam(mr))
            {
                return DstMod.ImportReference(mr, (IGenericParameterProvider?)dstMethod ?? dstType);
            }
            return DstMod.ImportReference(mr);
        }

        private static bool ContainsMethodGenericParam(MethodReference mr)
        {
            return ContainsMGP(mr.ReturnType) || mr.Parameters.Any(p => ContainsMGP(p.ParameterType));
        }

        private static bool ContainsMGP(TypeReference tr)
        {
            if (tr is GenericParameter) return true;
            if (tr is GenericInstanceType git) return git.GenericArguments.Any(ContainsMGP);
            if (tr is TypeSpecification ts) return ContainsMGP(ts.ElementType);
            return false;
        }

        private bool ContainsInternalType(TypeReference tr)
        {
            if (tr is TypeDefinition td && td.Module == DstMod) return true;
            if (tr is GenericInstanceType git)
                return ContainsInternalType(git.ElementType) || git.GenericArguments.Any(ContainsInternalType);
            if (tr is TypeSpecification ts)
                return ContainsInternalType(ts.ElementType);
            return false;
        }

        private MethodReference CloneMethodReferenceWithDeclaringType(
            MethodDefinition baseMethod,
            TypeReference newDeclaringType,
            TypeDefinition? dstType,
            MethodDefinition? dstMethod)
        {
            var mref = new MethodReference(baseMethod.Name, ImportType(baseMethod.ReturnType, dstType, dstMethod), newDeclaringType)
            {
                HasThis = baseMethod.HasThis,
                ExplicitThis = baseMethod.ExplicitThis,
                CallingConvention = baseMethod.CallingConvention
            };
            foreach (var gp in baseMethod.GenericParameters)
                mref.GenericParameters.Add(new GenericParameter(gp.Name, mref) { Attributes = gp.Attributes });
            foreach (var p in baseMethod.Parameters)
                mref.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, ImportType(p.ParameterType, dstType, dstMethod)));
            return mref;
        }

        private MethodDefinition? FindMatchingMethod(
            TypeDefinition td,
            MethodReference mr,
            TypeDefinition? dstType,
            MethodDefinition? dstMethod)
        {
            foreach (var m in td.Methods)
            {
                if (m.Name != mr.Name) continue;
                if (m.Parameters.Count != mr.Parameters.Count) continue;
                if (m.GenericParameters.Count != mr.GenericParameters.Count) continue;
                bool same = true;
                for (int i = 0; i < m.Parameters.Count; i++)
                {
                    var expected = ImportType(mr.Parameters[i].ParameterType, dstType, dstMethod);
                    if (m.Parameters[i].ParameterType.FullName != expected.FullName)
                    {
                        same = false;
                        break;
                    }
                }
                if (same) return m;
            }
            return null;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;

namespace ShimCompleter;

internal static class Program
{
    private const string MarkerTypeName = "__ShimCompletedMarker";

    private static readonly string[] DefaultAssemblies =
    {
        "UnityEngine.CoreModule",
        "UnityEngine.PhysicsModule",
        "UnityEngine.AnimationModule",
        "UnityEngine.JSONSerializeModule",
        "TrueSync",
        "GameFramework",
        "AstarPathfindingProject",
        "Game"
    };

    private static int Main(string[] args)
    {
        string targetDir = null;
        string dummyDir = null;
        string[] asms = DefaultAssemblies;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dir" when i + 1 < args.Length:
                    targetDir = args[++i];
                    break;
                case "--dummy" when i + 1 < args.Length:
                    dummyDir = args[++i];
                    break;
                case "--asms" when i + 1 < args.Length:
                    asms = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;
            }
        }

        if (string.IsNullOrEmpty(targetDir) || string.IsNullOrEmpty(dummyDir))
        {
            Console.Error.WriteLine("Usage: ShimCompleter --dir <targetDir> --dummy <dummyDllDir> [--asms a,b,c]");
            return 1;
        }

        if (!Directory.Exists(targetDir))
        {
            Console.Error.WriteLine($"Target dir not found: {targetDir}");
            return 1;
        }

        if (!Directory.Exists(dummyDir))
        {
            Console.Error.WriteLine($"DummyDll dir not found: {dummyDir}");
            return 1;
        }

        // Load modules across two passes: first inspect which assemblies are already completed.
        var toProcess = new List<(string name, string targetPath, string dummyPath, ModuleDefMD targetMod, ModuleDefMD dummyMod)>();
        var targetModulesByAsmName = new Dictionary<string, ModuleDefMD>(StringComparer.Ordinal);
        var dummyModulesByAsmName = new Dictionary<string, ModuleDefMD>(StringComparer.Ordinal);

        foreach (string asm in asms)
        {
            string targetPath = Path.Combine(targetDir, asm + ".dll");
            string dummyPath = Path.Combine(dummyDir, asm + ".dll");
            if (!File.Exists(targetPath))
            {
                Console.WriteLine($"[ShimCompleter] skip missing target: {asm}.dll");
                continue;
            }
            if (!File.Exists(dummyPath))
            {
                Console.WriteLine($"[ShimCompleter] skip missing dummy: {asm}.dll");
                continue;
            }

            var targetBytes = File.ReadAllBytes(targetPath);
            var targetMod = ModuleDefMD.Load(targetBytes);
            targetModulesByAsmName[asm] = targetMod;

            if (targetMod.Types.Any(t => t.Name == MarkerTypeName))
            {
                Console.WriteLine($"[ShimCompleter] already completed: {asm}.dll");
                continue;
            }

            var dummyMod = ModuleDefMD.Load(File.ReadAllBytes(dummyPath));
            dummyModulesByAsmName[asm] = dummyMod;
            toProcess.Add((asm, targetPath, dummyPath, targetMod, dummyMod));
        }

        if (toProcess.Count == 0)
            return 0;

        foreach (var item in toProcess)
        {
            CompleteAssembly(item.name, item.targetPath, item.targetMod, item.dummyMod, targetModulesByAsmName);
        }

        return 0;
    }

    private static void CompleteAssembly(
        string asmName,
        string targetPath,
        ModuleDefMD targetMod,
        ModuleDefMD dummyMod,
        Dictionary<string, ModuleDefMD> allTargetMods)
    {
        // Build lookup of existing TypeDefs in targetMod by FullName.
        var targetTypes = new Dictionary<string, TypeDef>(StringComparer.Ordinal);
        foreach (var t in targetMod.GetTypes())
            targetTypes[t.FullName] = t;

        // Track mapping from dummy TypeDef -> target TypeDef.
        var typeMap = new Dictionary<TypeDef, TypeDef>();
        int typesAdded = 0;
        int fieldsAdded = 0;
        int methodsAdded = 0;

        // Create opt-in runtime stub call recorder (__ShimTrace).
        var traceHitMethod = CreateShimTraceType(targetMod);

        // Pass 1: Create shell TypeDefs for every missing type (preserving nesting).
        foreach (var dt in dummyMod.Types)
        {
            if (IsSkippedTopLevelType(dt))
                continue;
            EnsureTypeShell(dt, null, targetMod, targetTypes, typeMap, ref typesAdded);
        }

        // Build custom Importer that maps dummy types/refs to targetMod and removes Il2CppDummyDll.
        var mapper = new ShimImportMapper(dummyMod, targetMod, typeMap, allTargetMods);
        var importer = new Importer(targetMod, ImporterOptions.TryToUseTypeDefs, new GenericParamContext(), mapper);

        // Pass 2: Populate base types, interfaces, fields, methods, properties, events.
        foreach (var (dt, tt) in typeMap.ToList())
        {
            bool isNewlyCreated = tt.BaseType == null && !tt.IsInterface && dt.FullName != "System.Object" && tt.Fields.Count == 0 && tt.Methods.Count == 0;
            var gpCtx = GenericParamContext.Create(tt);
            var typeImporter = new Importer(targetMod, ImporterOptions.TryToUseTypeDefs, gpCtx, mapper);

            if (isNewlyCreated && dt.BaseType != null)
            {
                tt.BaseType = SafeImportType(typeImporter, dt.BaseType);
            }

            // Copy missing interfaces.
            var existingIfaces = new HashSet<string>(tt.Interfaces.Select(i => i.Interface.FullName), StringComparer.Ordinal);
            foreach (var iface in dt.Interfaces)
            {
                var importedIface = SafeImportType(typeImporter, iface.Interface);
                if (importedIface != null && existingIfaces.Add(importedIface.FullName))
                {
                    tt.Interfaces.Add(new InterfaceImplUser(importedIface));
                }
            }

            // Fix UnityEngine.Color32 explicit layout if needed.
            if (tt.FullName == "UnityEngine.Color32")
            {
                tt.Attributes = (tt.Attributes & ~TypeAttributes.LayoutMask) | TypeAttributes.ExplicitLayout;
            }

            // Copy missing fields.
            var existingFields = new HashSet<string>(tt.Fields.Select(f => f.Name.String), StringComparer.Ordinal);
            foreach (var df in dt.Fields)
            {
                string fname = df.Name.String;
                if (existingFields.Contains(fname))
                    continue;

                // Skip compiler-generated backing fields if hand-written class already defines the property or field.
                if (fname.StartsWith("<") && fname.EndsWith(">k__BackingField"))
                {
                    string propName = fname.Substring(1, fname.Length - 1 - ">k__BackingField".Length);
                    if (tt.Properties.Any(p => p.Name.String == propName) || existingFields.Contains(propName))
                        continue;
                }

                var fType = typeImporter.Import(df.FieldType);
                if (fType == null)
                    continue;

                var nf = new FieldDefUser(df.Name, new FieldSig(fType), df.Attributes);
                if (df.HasConstant && df.Constant != null)
                {
                    nf.Constant = new ConstantUser(df.Constant.Value, df.Constant.Type);
                }
                if (tt.FullName == "UnityEngine.Color32" && fname == "rgba")
                {
                    nf.FieldOffset = 0;
                }
                else if (tt.IsExplicitLayout && df.FieldOffset.HasValue)
                {
                    nf.FieldOffset = df.FieldOffset;
                }
                if (df.HasFieldRVA && df.InitialValue != null)
                {
                    nf.InitialValue = df.InitialValue;
                    nf.HasFieldRVA = true;
                }

                tt.Fields.Add(nf);
                existingFields.Add(fname);
                fieldsAdded++;
            }

            // Copy missing methods.
            var existingMethodSigs = new HashSet<string>(tt.Methods.Select(MethodKey), StringComparer.Ordinal);
            var existingPropNames = new HashSet<string>(tt.Properties.Select(p => p.Name.String), StringComparer.Ordinal);

            foreach (var dm in dt.Methods)
            {
                if (dm.Name == ".cctor")
                    continue;

                // Skip adding duplicate backing getter/setter if property already exists with same arity? Better check exact method key!
                var mSig = ImportMethodSig(typeImporter, dm);
                if (mSig == null)
                    continue;

                string dummyKey = BuildMethodKey(dm.Name.String, dm.GenericParameters.Count, mSig);
                if (existingMethodSigs.Contains(dummyKey))
                    continue;

                // Avoid colliding on property accessor if a hand-written type already implemented that property with a different stub shape.
                if (dm.IsSpecialName && (dm.Name.StartsWith("get_") || dm.Name.StartsWith("set_")))
                {
                    string pname = dm.Name.String.Substring(4);
                    if (existingPropNames.Contains(pname) && tt.Methods.Any(m => m.Name.String == dm.Name.String && m.Parameters.Count == dm.Parameters.Count))
                        continue;
                }

                // Never synthesize a stub that shadows an accessible non-abstract base-class method
                // (e.g., SpawnPoolsDict inheriting Dictionary<,>, RichAI inheriting AIBase).
                if (!dm.IsStatic && dm.Name != ".ctor" &&
                    HasInheritedNonAbstractMethod(tt, dm, mSig, targetMod, allTargetMods))
                {
                    continue;
                }

                var nm = new MethodDefUser(dm.Name, mSig, dm.ImplAttributes, dm.Attributes);
                // Strip InternalCall from non-runtime copied DummyDll methods so they never throw SecurityException (ECall).
                if ((nm.ImplAttributes & MethodImplAttributes.InternalCall) != 0 && !nm.IsRuntime)
                {
                    nm.ImplAttributes = (nm.ImplAttributes & ~(MethodImplAttributes.InternalCall | MethodImplAttributes.Native | MethodImplAttributes.Unmanaged))
                                        | MethodImplAttributes.IL | MethodImplAttributes.Managed;
                }
                foreach (var gp in dm.GenericParameters)
                {
                    var ngp = new GenericParamUser(gp.Number, gp.Flags, gp.Name);
                    nm.GenericParameters.Add(ngp);
                }

                // Re-import signature with method's own generic params if generic.
                if (nm.GenericParameters.Count > 0)
                {
                    var methodImp = new Importer(targetMod, ImporterOptions.TryToUseTypeDefs, GenericParamContext.Create(nm), mapper);
                    nm.MethodSig = ImportMethodSig(methodImp, dm);
                }

                foreach (var p in dm.ParamDefs)
                {
                    var np = new ParamDefUser(p.Name, p.Sequence, p.Attributes);
                    if (p.HasConstant && p.Constant != null)
                        np.Constant = new ConstantUser(p.Constant.Value, p.Constant.Type);
                    nm.ParamDefs.Add(np);
                }

                if (!tt.IsAbstract && !tt.IsInterface && nm.IsAbstract)
                {
                    nm.Attributes &= ~MethodAttributes.Abstract;
                }

                tt.Methods.Add(nm);
                existingMethodSigs.Add(dummyKey);
                methodsAdded++;

                if (!nm.IsAbstract && !tt.IsInterface && !nm.IsPinvokeImpl && !nm.IsRuntime)
                {
                    SynthesizeMethodBody(nm, tt, targetMod, traceHitMethod);
                }
            }

            // Copy missing properties for newly created types (keeps reflection/metadata clean).
            foreach (var dp in dt.Properties)
            {
                if (existingPropNames.Contains(dp.Name.String))
                    continue;

                var pSig = typeImporter.Import(dp.PropertySig) as PropertySig;
                if (pSig == null)
                    continue;

                var np = new PropertyDefUser(dp.Name, pSig, dp.Attributes);
                if (dp.GetMethod != null)
                {
                    var gSig = ImportMethodSig(typeImporter, dp.GetMethod);
                    if (gSig != null)
                    {
                        var gm = tt.Methods.FirstOrDefault(m => MethodKey(m) == BuildMethodKey(dp.GetMethod.Name.String, dp.GetMethod.GenericParameters.Count, gSig));
                        if (gm != null) np.GetMethod = gm;
                    }
                }
                if (dp.SetMethod != null)
                {
                    var sSig = ImportMethodSig(typeImporter, dp.SetMethod);
                    if (sSig != null)
                    {
                        var sm = tt.Methods.FirstOrDefault(m => MethodKey(m) == BuildMethodKey(dp.SetMethod.Name.String, dp.SetMethod.GenericParameters.Count, sSig));
                        if (sm != null) np.SetMethod = sm;
                    }
                }
                tt.Properties.Add(np);
                existingPropNames.Add(dp.Name.String);
            }

            // Copy missing events.
            var existingEvents = new HashSet<string>(tt.Events.Select(e => e.Name.String), StringComparer.Ordinal);
            foreach (var de in dt.Events)
            {
                if (existingEvents.Contains(de.Name.String))
                    continue;
                var eType = SafeImportType(typeImporter, de.EventType);
                if (eType == null) continue;
                var ne = new EventDefUser(de.Name, eType, de.Attributes);
                if (de.AddMethod != null)
                {
                    var sig = ImportMethodSig(typeImporter, de.AddMethod);
                    if (sig != null) ne.AddMethod = tt.Methods.FirstOrDefault(m => MethodKey(m) == BuildMethodKey(de.AddMethod.Name.String, 0, sig));
                }
                if (de.RemoveMethod != null)
                {
                    var sig = ImportMethodSig(typeImporter, de.RemoveMethod);
                    if (sig != null) ne.RemoveMethod = tt.Methods.FirstOrDefault(m => MethodKey(m) == BuildMethodKey(de.RemoveMethod.Name.String, 0, sig));
                }
                tt.Events.Add(ne);
                existingEvents.Add(de.Name.String);
            }
        }

        // Pass 3: Re-wire MethodBody base..ctor() calls for newly synthesized constructors & ensure interface stubs.
        foreach (var tt in targetMod.GetTypes())
        {
            if (tt.IsInterface || tt.IsAbstract || tt.IsValueType)
                continue;

            foreach (var m in tt.Methods)
            {
                if (m.Name == ".ctor" && !m.IsStatic && m.HasBody && m.Body.Instructions.Count == 1 && m.Body.Instructions[0].OpCode == OpCodes.Ret)
                {
                    TryInsertBaseCtorCall(m, tt, targetMod);
                }
            }

            // Ensure ISerializationCallbackReceiver stubs exist if implemented.
            if (tt.Interfaces.Any(i => i.Interface.FullName == "UnityEngine.ISerializationCallbackReceiver"))
            {
                EnsureEmptyVoidMethod(tt, "OnBeforeSerialize", targetMod);
                EnsureEmptyVoidMethod(tt, "OnAfterDeserialize", targetMod);
            }

            // Ensure explicit interface overrides are wired before synthesizing missing same-module stubs.
            EnsureExplicitSystemInterfaceOverrides(tt, targetMod);
            EnsureSameModuleInterfaceMethods(tt, targetMod);
        }

        // Add completion marker & normalize version to 0.0.0.0 for clean Hotfix binding.
        var marker = new TypeDefUser("", MarkerTypeName, targetMod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.NotPublic | TypeAttributes.Sealed
        };
        targetMod.Types.Add(marker);
        targetMod.Assembly.Version = new Version(0, 0, 0, 0);

        string tmpPath = targetPath + ".tmp";
        var opts = new ModuleWriterOptions(targetMod)
        {
            Logger = DummyLogger.NoThrowInstance
        };
        targetMod.Write(tmpPath, opts);
        targetMod.Dispose();
        dummyMod.Dispose();
        File.Move(tmpPath, targetPath, overwrite: true);

        Console.WriteLine($"[ShimCompleter] {asmName}.dll: +{typesAdded} types, +{fieldsAdded} fields, +{methodsAdded} methods");
    }

    private static bool IsSkippedTopLevelType(TypeDef dt)
    {
        if (dt.Name == "<Module>") return true;
        if (dt.Namespace.String == "Il2CppDummyDll") return true;
        return false;
    }

    private static TypeDef EnsureTypeShell(
        TypeDef dt,
        TypeDef targetParent,
        ModuleDefMD targetMod,
        Dictionary<string, TypeDef> targetTypes,
        Dictionary<TypeDef, TypeDef> typeMap,
        ref int typesAdded)
    {
        if (typeMap.TryGetValue(dt, out var existing))
            return existing;

        TypeDef tt;
        string lookupName = targetParent != null ? $"{targetParent.FullName}/{dt.Name}" : dt.FullName;
        if (targetTypes.TryGetValue(lookupName, out var found))
        {
            tt = found;
        }
        else
        {
            tt = new TypeDefUser(dt.Namespace, dt.Name)
            {
                Attributes = dt.Attributes
            };
            foreach (var gp in dt.GenericParameters)
                tt.GenericParameters.Add(new GenericParamUser(gp.Number, gp.Flags, gp.Name));
            if (dt.ClassLayout != null)
                tt.ClassLayout = new ClassLayoutUser(dt.ClassLayout.PackingSize, dt.ClassLayout.ClassSize);

            if (targetParent != null)
                targetParent.NestedTypes.Add(tt);
            else
                targetMod.Types.Add(tt);

            targetTypes[tt.FullName] = tt;
            typesAdded++;
        }

        typeMap[dt] = tt;

        foreach (var nested in dt.NestedTypes)
        {
            EnsureTypeShell(nested, tt, targetMod, targetTypes, typeMap, ref typesAdded);
        }

        return tt;
    }

    private static ITypeDefOrRef SafeImportType(Importer importer, ITypeDefOrRef t)
    {
        if (t == null) return null;
        return importer.Import(t);
    }

    private static MethodSig ImportMethodSig(Importer importer, MethodDef dm)
    {
        if (dm.MethodSig == null) return null;
        var ret = importer.Import(dm.MethodSig.RetType);
        var parms = dm.MethodSig.Params.Select(p => importer.Import(p)).ToList();
        if (dm.MethodSig.HasThis)
            return new MethodSig(dm.MethodSig.CallingConvention, (uint)dm.MethodSig.GenParamCount, ret, parms);
        return new MethodSig(dm.MethodSig.CallingConvention, (uint)dm.MethodSig.GenParamCount, ret, parms);
    }

    private static bool IsShimTraceStub(MethodDef md)
    {
        if (md == null || !md.HasBody) return false;
        foreach (var ins in md.Body.Instructions)
        {
            if (ins.Operand is IMethod im && im.DeclaringType != null && im.DeclaringType.Name.String == "__ShimTrace")
                return true;
        }
        return false;
    }

    private static bool HasInheritedNonAbstractMethod(
        TypeDef declaringType,
        MethodDef dummyMethod,
        MethodSig importedSig,
        ModuleDefMD targetMod,
        Dictionary<string, ModuleDefMD> allTargetMods)
    {
        if (declaringType?.BaseType == null || importedSig == null)
            return false;

        string targetName = dummyMethod.Name.String;
        int targetGenCount = dummyMethod.GenericParameters.Count;
        int targetParamCount = importedSig.Params.Count;

        var curMod = targetMod;
        ITypeDefOrRef baseRef = declaringType.BaseType;
        var currentGenArgs = Array.Empty<TypeSig>();

        for (int depth = 0; baseRef != null && depth < 16; depth++)
        {
            ITypeDefOrRef unwrapped = baseRef;
            TypeSig[] nextGenArgs = Array.Empty<TypeSig>();
            if (baseRef is TypeSpec ts && ts.TypeSig is GenericInstSig gi)
            {
                unwrapped = gi.GenericType.TypeDefOrRef;
                nextGenArgs = gi.GenericArguments.Select(a => SubstituteGenericVars(a, currentGenArgs)).ToArray();
            }

            // Try resolving within Tier-2 target modules first.
            TypeDef baseTd = null;
            ModuleDefMD baseMod = curMod;
            if (unwrapped is TypeDef directTd)
            {
                baseTd = directTd;
                baseMod = directTd.Module as ModuleDefMD ?? curMod;
            }
            else if (unwrapped is TypeRef tr)
            {
                string asmName = GetRootAssemblyName(tr);
                if (!string.IsNullOrEmpty(asmName) && allTargetMods.TryGetValue(asmName, out var foundMod))
                {
                    baseMod = foundMod;
                    baseTd = foundMod.Find(tr.FullName, false);
                }
                else if (asmName == curMod.Assembly.Name.String)
                {
                    baseTd = curMod.Find(tr.FullName, false);
                }

                // If not in Tier-2 shims, check BCL / loaded runtime types (e.g., Dictionary<,>).
                if (baseTd == null)
                {
                    for (var rt = ResolveBclType(tr.FullName); rt != null; rt = rt.BaseType)
                    {
                        const System.Reflection.BindingFlags bf =
                            System.Reflection.BindingFlags.Public |
                            System.Reflection.BindingFlags.NonPublic |
                            System.Reflection.BindingFlags.Instance |
                            System.Reflection.BindingFlags.DeclaredOnly;
                        foreach (var rm in rt.GetMethods(bf))
                        {
                            if (rm.IsPrivate || rm.IsAbstract) continue;
                            if (rm.Name != targetName) continue;
                            if (rm.GetGenericArguments().Length != targetGenCount) continue;
                            var rps = rm.GetParameters();
                            if (rps.Length != targetParamCount) continue;
                            bool exactMatch = true;
                            for (int i = 0; i < rps.Length; i++)
                            {
                                string rKey = NormalizeRuntimeTypeKey(rps[i].ParameterType, nextGenArgs);
                                string tKey = NormalizeTypeKey(importedSig.Params[i]);
                                if (rKey != tKey)
                                {
                                    exactMatch = false;
                                    break;
                                }
                            }
                            if (exactMatch)
                                return true;
                        }
                        // Generic arguments only apply directly to the immediate constructed base type.
                        nextGenArgs = Array.Empty<TypeSig>();
                    }
                    return false;
                }
            }

            if (baseTd == null)
                return false;

            foreach (var bm in baseTd.Methods)
            {
                if (bm.IsStatic || bm.IsAbstract) continue;
                if (!(bm.IsPublic || bm.IsFamily || bm.IsFamilyOrAssembly)) continue;
                if (bm.Name.String != targetName) continue;
                if (bm.GenericParameters.Count != targetGenCount) continue;
                if (bm.MethodSig == null || bm.MethodSig.Params.Count != targetParamCount) continue;
                if (IsShimTraceStub(bm) || bm.IsInternalCall || bm.IsPinvokeImpl) continue;

                bool paramsMatch = true;
                for (int i = 0; i < targetParamCount; i++)
                {
                    var substituted = SubstituteGenericVars(bm.MethodSig.Params[i], nextGenArgs);
                    string bKey = NormalizeTypeKey(substituted);
                    string tKey = NormalizeTypeKey(importedSig.Params[i]);
                    if (bKey == tKey) continue;
                    if (bKey.StartsWith("!", StringComparison.Ordinal) || tKey.StartsWith("!", StringComparison.Ordinal))
                    {
                        if (bKey.EndsWith("&") == tKey.EndsWith("&"))
                            continue;
                    }
                    paramsMatch = false;
                    break;
                }
                if (paramsMatch)
                    return true;
            }

            curMod = baseMod;
            currentGenArgs = nextGenArgs;
            baseRef = baseTd.BaseType;
        }

        return false;
    }

    private static string NormalizeRuntimeTypeKey(Type t, TypeSig[] classGenArgs)
    {
        if (t == null) return "";
        if (t.IsByRef)
            return $"{NormalizeRuntimeTypeKey(t.GetElementType(), classGenArgs)}&";
        if (t.IsArray)
        {
            int rank = t.GetArrayRank();
            string suffix = rank == 1 ? "[]" : $"[{new string(',', rank - 1)}]";
            return $"{NormalizeRuntimeTypeKey(t.GetElementType(), classGenArgs)}{suffix}";
        }
        if (t.IsGenericParameter)
        {
            if (t.DeclaringMethod != null)
                return $"!!{t.GenericParameterPosition}";
            if (classGenArgs != null && t.GenericParameterPosition < classGenArgs.Length)
                return NormalizeTypeKey(classGenArgs[t.GenericParameterPosition]);
            return $"!{t.GenericParameterPosition}";
        }
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            string defName = (def.FullName ?? def.Name).Replace('+', '/');
            string args = string.Join(",", t.GetGenericArguments().Select(a => NormalizeRuntimeTypeKey(a, classGenArgs)));
            return $"{defName}<{args}>";
        }
        return (t.FullName ?? t.Name).Replace('+', '/');
    }

    private static TypeSig SubstituteGenericVars(TypeSig sig, TypeSig[] classGenArgs)
    {
        if (sig == null || classGenArgs == null || classGenArgs.Length == 0)
            return sig;
        return sig switch
        {
            GenericVar gv when gv.Number < classGenArgs.Length => classGenArgs[gv.Number],
            ByRefSig br => new ByRefSig(SubstituteGenericVars(br.Next, classGenArgs)),
            SZArraySig sz => new SZArraySig(SubstituteGenericVars(sz.Next, classGenArgs)),
            GenericInstSig gi => new GenericInstSig(gi.GenericType, gi.GenericArguments.Select(a => SubstituteGenericVars(a, classGenArgs)).ToList()),
            _ => sig
        };
    }

    private static string GetRootAssemblyName(ITypeDefOrRef t)
    {
        while (t != null)
        {
            if (t is TypeRef tr)
            {
                if (tr.ResolutionScope is AssemblyRef ar)
                    return ar.Name.String;
                if (tr.ResolutionScope is TypeRef parent)
                {
                    t = parent;
                    continue;
                }
            }
            return null;
        }
        return null;
    }

    private static Type ResolveBclType(string fullName)
    {
        if (string.IsNullOrEmpty(fullName)) return null;
        string clrName = fullName.Replace('/', '+');
        var found = typeof(object).Assembly.GetType(clrName, throwOnError: false);
        if (found != null) return found;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                found = asm.GetType(clrName, throwOnError: false);
                if (found != null) return found;
            }
            catch { }
        }
        return null;
    }

    private static string MethodKey(MethodDef m) => BuildMethodKey(m.Name.String, m.GenericParameters.Count, m.MethodSig);

    private static string BuildMethodKey(string name, int genCount, MethodSig sig)
    {
        if (sig == null) return name;
        string parms = string.Join(",", sig.Params.Select(NormalizeTypeKey));
        return $"{name}`{genCount}({parms})";
    }

    private static string NormalizeTypeKey(TypeSig sig)
    {
        if (sig == null) return "";
        return sig switch
        {
            GenericMVar mvar => $"!!{mvar.Number}",
            GenericVar var_ => $"!{var_.Number}",
            ByRefSig br => $"{NormalizeTypeKey(br.Next)}&",
            SZArraySig sz => $"{NormalizeTypeKey(sz.Next)}[]",
            ArraySig arr => $"{NormalizeTypeKey(arr.Next)}[{new string(',', Math.Max(0, (int)arr.Rank - 1))}]",
            PtrSig ptr => $"{NormalizeTypeKey(ptr.Next)}*",
            GenericInstSig gi => $"{NormalizeTypeKey(gi.GenericType)}<{string.Join(",", gi.GenericArguments.Select(NormalizeTypeKey))}>",
            _ => sig.FullName
        };
    }

    private static MethodDef CreateShimTraceType(ModuleDefMD mod)
    {
        var traceType = new TypeDefUser("", "__ShimTrace", mod.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit
        };
        mod.Types.Add(traceType);

        var dictRef = mod.ImportAsTypeSig(typeof(Dictionary<string, int>));
        var dictCtor = mod.Import(typeof(Dictionary<string, int>).GetConstructor(Type.EmptyTypes));
        var dictTryGet = mod.Import(typeof(Dictionary<string, int>).GetMethod("TryGetValue", new[] { typeof(string), typeof(int).MakeByRefType() }));
        var dictSetItem = mod.Import(typeof(Dictionary<string, int>).GetMethod("set_Item", new[] { typeof(string), typeof(int) }));

        var enabledField = new FieldDefUser("Enabled", new FieldSig(mod.CorLibTypes.Boolean), FieldAttributes.Public | FieldAttributes.Static);
        var callsField = new FieldDefUser("Calls", new FieldSig(dictRef), FieldAttributes.Public | FieldAttributes.Static);
        traceType.Fields.Add(enabledField);
        traceType.Fields.Add(callsField);

        var cctor = new MethodDefUser(
            ".cctor",
            MethodSig.CreateStatic(mod.CorLibTypes.Void),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
        var cctorBody = new CilBody();
        cctor.Body = cctorBody;
        cctorBody.Instructions.Add(OpCodes.Newobj.ToInstruction(dictCtor));
        cctorBody.Instructions.Add(OpCodes.Stsfld.ToInstruction(callsField));
        cctorBody.Instructions.Add(OpCodes.Ret.ToInstruction());
        traceType.Methods.Add(cctor);

        var hitMethod = new MethodDefUser(
            "Hit",
            MethodSig.CreateStatic(mod.CorLibTypes.Void, mod.CorLibTypes.String),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig);
        hitMethod.ParamDefs.Add(new ParamDefUser("sig", 1, (ParamAttributes)0));

        var body = new CilBody { InitLocals = true };
        var countLocal = new Local(mod.CorLibTypes.Int32);
        body.Variables.Add(countLocal);
        hitMethod.Body = body;

        var il = body.Instructions;
        var recordTarget = OpCodes.Ldsfld.ToInstruction(callsField);

        il.Add(OpCodes.Ldsfld.ToInstruction(enabledField));
        il.Add(OpCodes.Brtrue_S.ToInstruction(recordTarget));
        il.Add(OpCodes.Ret.ToInstruction());

        il.Add(recordTarget);
        il.Add(OpCodes.Ldarg_0.ToInstruction());
        il.Add(OpCodes.Ldloca_S.ToInstruction(countLocal));
        il.Add(OpCodes.Callvirt.ToInstruction(dictTryGet));
        il.Add(OpCodes.Pop.ToInstruction());

        il.Add(OpCodes.Ldsfld.ToInstruction(callsField));
        il.Add(OpCodes.Ldarg_0.ToInstruction());
        il.Add(OpCodes.Ldloc_0.ToInstruction());
        il.Add(OpCodes.Ldc_I4_1.ToInstruction());
        il.Add(OpCodes.Add.ToInstruction());
        il.Add(OpCodes.Callvirt.ToInstruction(dictSetItem));
        il.Add(OpCodes.Ret.ToInstruction());

        traceType.Methods.Add(hitMethod);
        return hitMethod;
    }

    private static void SynthesizeMethodBody(MethodDef m, TypeDef declaringType, ModuleDefMD mod, MethodDef traceHitMethod = null)
    {
        var body = new CilBody { InitLocals = true };
        m.Body = body;
        var il = body.Instructions;

        if (traceHitMethod != null && m.Name != ".ctor")
        {
            string sig = $"{declaringType.FullName}.{m.Name}({string.Join(",", m.MethodSig.Params.Select(p => p.TypeName))})";
            il.Add(OpCodes.Ldstr.ToInstruction(sig));
            il.Add(OpCodes.Call.ToInstruction(traceHitMethod));
        }

        // Initialize any out/byref parameters to default.
        for (int i = 0; i < m.Parameters.Count; i++)
        {
            var param = m.Parameters[i];
            if (param.IsHiddenThisParameter) continue;
            if (param.Type is ByRefSig br && param.ParamDef != null && param.ParamDef.IsOut)
            {
                il.Add(Instruction.Create(OpCodes.Ldarg, param));
                var elem = br.Next;
                if (elem.IsValueType || elem.ElementType == ElementType.Var || elem.ElementType == ElementType.MVar)
                {
                    il.Add(OpCodes.Initobj.ToInstruction(elem.ToTypeDefOrRef()));
                }
                else
                {
                    il.Add(OpCodes.Ldnull.ToInstruction());
                    il.Add(OpCodes.Stind_Ref.ToInstruction());
                }
            }
        }

        var ret = m.ReturnType;
        if (ret.ElementType == ElementType.Void)
        {
            il.Add(OpCodes.Ret.ToInstruction());
            return;
        }

        EmitDefaultValue(ret, body, il);
        il.Add(OpCodes.Ret.ToInstruction());
    }

    private static void EmitDefaultValue(TypeSig type, CilBody body, IList<Instruction> il)
    {
        switch (type.ElementType)
        {
            case ElementType.Boolean:
            case ElementType.Char:
            case ElementType.I1:
            case ElementType.U1:
            case ElementType.I2:
            case ElementType.U2:
            case ElementType.I4:
            case ElementType.U4:
                il.Add(OpCodes.Ldc_I4_0.ToInstruction());
                return;
            case ElementType.I8:
            case ElementType.U8:
                il.Add(OpCodes.Ldc_I4_0.ToInstruction());
                il.Add(OpCodes.Conv_I8.ToInstruction());
                return;
            case ElementType.R4:
                il.Add(OpCodes.Ldc_R4.ToInstruction(0f));
                return;
            case ElementType.R8:
                il.Add(OpCodes.Ldc_R8.ToInstruction(0.0));
                return;
            case ElementType.I:
            case ElementType.U:
                il.Add(OpCodes.Ldc_I4_0.ToInstruction());
                il.Add(OpCodes.Conv_I.ToInstruction());
                return;
            case ElementType.ValueType:
            case ElementType.Var:
            case ElementType.MVar:
            case ElementType.GenericInst when type.IsValueType:
                var loc = new Local(type);
                body.Variables.Add(loc);
                il.Add(OpCodes.Ldloca.ToInstruction(loc));
                il.Add(OpCodes.Initobj.ToInstruction(type.ToTypeDefOrRef()));
                il.Add(OpCodes.Ldloc.ToInstruction(loc));
                return;
            default:
                il.Add(OpCodes.Ldnull.ToInstruction());
                return;
        }
    }

    private static void TryInsertBaseCtorCall(MethodDef ctor, TypeDef tt, ModuleDefMD mod)
    {
        if (tt.BaseType == null) return;
        IMethod baseCtorRef = null;

        if (tt.BaseType is TypeDef btd)
        {
            var bc = btd.FindDefaultConstructor();
            if (bc != null) baseCtorRef = bc;
        }
        else if (tt.BaseType is TypeRef btr)
        {
            var resolved = btr.Resolve();
            var bc = resolved?.FindDefaultConstructor();
            if (bc != null) baseCtorRef = mod.Import(bc);
        }
        else if (tt.BaseType is TypeSpec bts && bts.TypeSig is GenericInstSig gis)
        {
            var genDef = gis.GenericType.TypeDefOrRef.ResolveTypeDef();
            var bc = genDef?.FindDefaultConstructor();
            if (bc != null)
            {
                baseCtorRef = new MemberRefUser(mod, ".ctor", bc.MethodSig, bts);
            }
        }

        if (baseCtorRef != null)
        {
            ctor.Body.Instructions.Insert(0, OpCodes.Ldarg_0.ToInstruction());
            ctor.Body.Instructions.Insert(1, OpCodes.Call.ToInstruction(baseCtorRef));
        }
    }

    private static void EnsureEmptyVoidMethod(TypeDef tt, string name, ModuleDefMD mod)
    {
        if (tt.Methods.Any(m => m.Name == name && m.Parameters.Count == 1 && !m.IsStatic))
            return;
        var sig = MethodSig.CreateInstance(mod.CorLibTypes.Void);
        var m = new MethodDefUser(name, sig, MethodImplAttributes.IL, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot);
        m.Body = new CilBody();
        m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        tt.Methods.Add(m);
    }

    private static void EnsureSameModuleInterfaceMethods(TypeDef tt, ModuleDefMD mod)
    {
        foreach (var impl in tt.Interfaces)
        {
            if (impl.Interface is not TypeDef iface || !iface.IsInterface)
                continue;
            foreach (var im in iface.Methods)
            {
                if (im.IsStatic) continue;
                string key = MethodKey(im);
                bool found = false;
                for (var cur = tt; cur != null; cur = cur.BaseType as TypeDef)
                {
                    if (cur.Methods.Any(m =>
                        (MethodKey(m) == key && m.IsVirtual && m.IsPublic) ||
                        (m.HasOverrides && m.Overrides.Any(o => o.MethodDeclaration != null && o.MethodDeclaration.FullName == im.FullName))))
                    {
                        found = true;
                        break;
                    }
                }
                if (found) continue;

                var existingNonVirtual = tt.Methods.FirstOrDefault(m => MethodKey(m) == key && !m.IsStatic);
                if (existingNonVirtual != null && existingNonVirtual.IsPublic)
                {
                    existingNonVirtual.Attributes |= MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot;
                    continue;
                }

                // Also reuse a public non-virtual base-class method instead of synthesizing a shadowing stub.
                MethodDef baseNonVirtual = null;
                for (var cur = tt.BaseType as TypeDef; cur != null; cur = cur.BaseType as TypeDef)
                {
                    var bm = cur.Methods.FirstOrDefault(m =>
                        MethodKey(m) == key && !m.IsStatic && m.IsPublic && !m.IsAbstract && !IsShimTraceStub(m));
                    if (bm != null)
                    {
                        baseNonVirtual = bm;
                        break;
                    }
                }
                if (baseNonVirtual != null)
                {
                    baseNonVirtual.Attributes |= MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot;
                    continue;
                }

                string mName = existingNonVirtual != null ? $"{iface.FullName}.{im.Name}" : im.Name.String;
                var mAttrs = existingNonVirtual != null
                    ? (MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot)
                    : (MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot);
                var nm = new MethodDefUser(mName, im.MethodSig, MethodImplAttributes.IL, mAttrs);
                foreach (var p in im.ParamDefs)
                    nm.ParamDefs.Add(new ParamDefUser(p.Name, p.Sequence, p.Attributes));
                nm.Overrides.Add(new MethodOverride(nm, im));
                tt.Methods.Add(nm);
                SynthesizeMethodBody(nm, tt, mod);
            }
        }
    }

    private static void EnsureExplicitSystemInterfaceOverrides(TypeDef tt, ModuleDefMD mod)
    {
        foreach (var m in tt.Methods)
        {
            if (m.IsStatic || !m.IsPrivate || !m.IsVirtual || m.HasOverrides)
                continue;

            string fullName = m.Name.String;
            int lastDot = fullName.LastIndexOf('.');
            if (lastDot > 0)
            {
                string ifacePrefix = fullName.Substring(0, lastDot);
                int colonColon = ifacePrefix.IndexOf("::", StringComparison.Ordinal);
                if (colonColon >= 0)
                    ifacePrefix = ifacePrefix.Substring(colonColon + 2);
                string memberName = fullName.Substring(lastDot + 1);
                ITypeDefOrRef matched = null;
                foreach (var impl in tt.Interfaces)
                {
                    if (impl.Interface.FullName == ifacePrefix)
                    {
                        matched = impl.Interface;
                        break;
                    }
                }
                if (matched != null)
                {
                    var mr = new MemberRefUser(mod, memberName, m.MethodSig, matched);
                    m.Overrides.Add(new MethodOverride(m, mr));
                    continue;
                }
            }

            if (fullName == "System.Collections.IEnumerable.GetEnumerator")
            {
                var ifaceRef = new TypeRefUser(mod, "System.Collections", "IEnumerable", mod.CorLibTypes.AssemblyRef);
                var mr = new MemberRefUser(mod, "GetEnumerator", m.MethodSig, ifaceRef);
                m.Overrides.Add(new MethodOverride(m, mr));
            }
            else if (fullName == "System.Collections.IEnumerator.get_Current")
            {
                var ifaceRef = new TypeRefUser(mod, "System.Collections", "IEnumerator", mod.CorLibTypes.AssemblyRef);
                var mr = new MemberRefUser(mod, "get_Current", m.MethodSig, ifaceRef);
                m.Overrides.Add(new MethodOverride(m, mr));
            }
            else if (fullName == "System.Collections.IEnumerator.MoveNext")
            {
                var ifaceRef = new TypeRefUser(mod, "System.Collections", "IEnumerator", mod.CorLibTypes.AssemblyRef);
                var mr = new MemberRefUser(mod, "MoveNext", m.MethodSig, ifaceRef);
                m.Overrides.Add(new MethodOverride(m, mr));
            }
            else if (fullName == "System.Collections.IEnumerator.Reset")
            {
                var ifaceRef = new TypeRefUser(mod, "System.Collections", "IEnumerator", mod.CorLibTypes.AssemblyRef);
                var mr = new MemberRefUser(mod, "Reset", m.MethodSig, ifaceRef);
                m.Overrides.Add(new MethodOverride(m, mr));
            }
            else if (fullName == "System.IDisposable.Dispose")
            {
                var ifaceRef = new TypeRefUser(mod, "System", "IDisposable", mod.CorLibTypes.AssemblyRef);
                var mr = new MemberRefUser(mod, "Dispose", m.MethodSig, ifaceRef);
                m.Overrides.Add(new MethodOverride(m, mr));
            }
        }
    }

    private sealed class ShimImportMapper : ImportMapper
    {
        private readonly ModuleDefMD _dummyMod;
        private readonly ModuleDefMD _targetMod;
        private readonly Dictionary<TypeDef, TypeDef> _typeMap;
        private readonly Dictionary<string, ModuleDefMD> _allTargetMods;

        public ShimImportMapper(
            ModuleDefMD dummyMod,
            ModuleDefMD targetMod,
            Dictionary<TypeDef, TypeDef> typeMap,
            Dictionary<string, ModuleDefMD> allTargetMods)
        {
            _dummyMod = dummyMod;
            _targetMod = targetMod;
            _typeMap = typeMap;
            _allTargetMods = allTargetMods;
        }

        public override ITypeDefOrRef Map(ITypeDefOrRef typeDefOrRef)
        {
            if (typeDefOrRef is TypeDef td && td.Module == _dummyMod && _typeMap.TryGetValue(td, out var mapped))
                return mapped;

            if (typeDefOrRef is TypeRef tr && tr.DefinitionAssembly != null)
            {
                string asmName = tr.DefinitionAssembly.Name.String;
                if (asmName == _targetMod.Assembly.Name.String)
                {
                    var local = _targetMod.Find(tr.FullName, false);
                    if (local != null) return local;
                }
            }

            return null;
        }
    }
}

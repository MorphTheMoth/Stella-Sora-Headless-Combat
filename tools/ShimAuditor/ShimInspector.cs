using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using StellaSoraHeadless.Host;

namespace ShimAuditor;

public sealed record ResolvedMethod(
    MemberStatus Status,
    string ResolvedIn,
    string ReturnType,
    string ShadowedBaseMember = null,
    string InterfaceImplSummary = null);

public sealed class ShimInspector : IDisposable
{
    private const string MarkerTypeName = "__ShimCompletedMarker";

    public static readonly HashSet<string> Tier0BclAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "mscorlib", "System", "System.Core", "System.Data", "netstandard", "System.Runtime",
        "System.Collections", "System.Linq", "System.IO", "System.Threading", "System.Text.RegularExpressions"
    };

    public static readonly HashSet<string> Tier1NugetAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "Google.Protobuf", "LitJson", "LitJSON", "Newtonsoft.Json"
    };

    public static readonly string[] Tier2ShimAssemblies =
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

    private static readonly HashSet<string> Tier2ShimSet = new(Tier2ShimAssemblies, StringComparer.OrdinalIgnoreCase);

    private readonly string _shimDir;
    private readonly string _dummyDllDir;
    private readonly Dictionary<string, ModuleDefMD> _tier2Modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModuleDefMD> _tier3Modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _tier3RawICalls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, TypeDef>> _typeIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, MethodDef>> _methodIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(TypeDef Type, MethodDef Method)>> _interfaceImplIndex = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missingTier3Dlls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Type> _runtimeTypeCache = new(StringComparer.Ordinal);

    public int Tier2TotalInternalCalls { get; private set; }
    public IReadOnlyCollection<string> LoadedTier2Names => _tier2Modules.Keys;

    public ShimInspector(string shimDir, string dummyDllDir)
    {
        _shimDir = shimDir;
        _dummyDllDir = dummyDllDir;

        if (!Directory.Exists(_shimDir))
            throw new DirectoryNotFoundException($"Shim directory not found: {_shimDir}. Run 'dotnet build src/Cli -c Release' first.");

        string gameDll = Path.Combine(_shimDir, "Game.dll");
        if (!File.Exists(gameDll))
            throw new FileNotFoundException($"Game.dll not found in shim directory '{_shimDir}'. Run 'dotnet build src/Cli -c Release' first.", gameDll);

        foreach (var name in Tier2ShimAssemblies)
        {
            string dllPath = Path.Combine(_shimDir, name + ".dll");
            if (!File.Exists(dllPath))
                throw new FileNotFoundException($"Tier-2 shim '{name}.dll' missing in '{_shimDir}'. Run 'dotnet build src/Cli -c Release' first.", dllPath);

            var mod = ModuleDefMD.Load(File.ReadAllBytes(dllPath));
            _tier2Modules[name] = mod;
            IndexModule(name, mod, isTier2: true);
        }

        if (!_tier2Modules["Game"].Types.Any(t => t.Name == MarkerTypeName))
        {
            throw new InvalidOperationException(
                $"'{gameDll}' does not contain '{MarkerTypeName}' (ShimCompleter has not been run on '{_shimDir}'). " +
                "Point --shim-dir at src/Cli/bin/Release/net10.0 or run 'dotnet build src/Cli -c Release'.");
        }

        // Build interface implementation index across Tier-2 modules so InterfaceOnly calls show concrete status.
        foreach (var (asmName, mod) in _tier2Modules)
        {
            foreach (var td in mod.GetTypes())
            {
                if (td.IsInterface) continue;
                foreach (var impl in td.Interfaces)
                {
                    string ifaceName = NormalizeBaseTypeFullName(impl.Interface);
                    foreach (var md in td.Methods)
                    {
                        if (md.IsStatic) continue;
                        string key = $"{ifaceName}::{md.Name.String}";
                        if (!_interfaceImplIndex.TryGetValue(key, out var list))
                            _interfaceImplIndex[key] = list = new List<(TypeDef, MethodDef)>();
                        list.Add((td, md));

                        // Also index explicit overrides (e.g. "Pathfinding.RVO.IAgent.set_MaxNeighbours").
                        if (md.HasOverrides)
                        {
                            foreach (var ov in md.Overrides)
                            {
                                if (ov.MethodDeclaration == null) continue;
                                string ovKey = $"{NormalizeBaseTypeFullName(ov.MethodDeclaration.DeclaringType)}::{ov.MethodDeclaration.Name.String}";
                                if (!_interfaceImplIndex.TryGetValue(ovKey, out var ovList))
                                    _interfaceImplIndex[ovKey] = ovList = new List<(TypeDef, MethodDef)>();
                                ovList.Add((td, md));
                            }
                        }
                    }
                }
            }
        }
    }

    public static AssemblyTier ClassifyTier(string assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName)) return AssemblyTier.Unknown;
        if (Tier0BclAssemblies.Contains(assemblyName)) return AssemblyTier.Tier0Bcl;
        if (Tier1NugetAssemblies.Contains(assemblyName)) return AssemblyTier.Tier1Nuget;
        if (Tier2ShimSet.Contains(assemblyName)) return AssemblyTier.Tier2Shim;
        return AssemblyTier.Tier3Dummy;
    }

    private void IndexModule(string asmName, ModuleDefMD mod, bool isTier2)
    {
        var tDict = new Dictionary<string, TypeDef>(StringComparer.Ordinal);
        var mDict = new Dictionary<string, MethodDef>(StringComparer.Ordinal);
        foreach (var td in mod.GetTypes())
        {
            tDict[td.FullName] = td;
            foreach (var md in td.Methods)
            {
                if (isTier2 && (md.IsInternalCall || md.IsPinvokeImpl))
                    Tier2TotalInternalCalls++;
                string key = BuildMethodKey(td.FullName, md.Name.String, md.GenericParameters.Count, md.MethodSig);
                mDict[key] = md;
            }
        }
        _typeIndex[asmName] = tDict;
        _methodIndex[asmName] = mDict;
    }

    private bool EnsureTier3Loaded(string asmName)
    {
        if (_tier3Modules.ContainsKey(asmName)) return true;
        if (_missingTier3Dlls.Contains(asmName)) return false;

        string path = Path.Combine(_dummyDllDir, asmName + ".dll");
        if (!File.Exists(path))
        {
            _missingTier3Dlls.Add(asmName);
            return false;
        }

        byte[] rawBytes = File.ReadAllBytes(path);
        var rawICalls = new HashSet<string>(StringComparer.Ordinal);
        using (var rawMod = ModuleDefMD.Load(rawBytes))
        {
            foreach (var td in rawMod.GetTypes())
            {
                foreach (var md in td.Methods)
                {
                    if (md.IsInternalCall || md.IsPinvokeImpl)
                        rawICalls.Add(BuildMethodKey(td.FullName, md.Name.String, md.GenericParameters.Count, md.MethodSig));
                }
            }
        }
        _tier3RawICalls[asmName] = rawICalls;

        byte[] patchedBytes = DummyDllHygiene.PatchInMemory(rawBytes, asmName);
        var patchedMod = ModuleDefMD.Load(patchedBytes);
        _tier3Modules[asmName] = patchedMod;
        IndexModule(asmName, patchedMod, isTier2: false);
        return true;
    }

    public bool TypeExists(string asmName, string typeFullName)
    {
        var tier = ClassifyTier(asmName);
        if (tier == AssemblyTier.Tier0Bcl || tier == AssemblyTier.Tier1Nuget)
            return ResolveRuntimeType(asmName, typeFullName) != null;

        if (tier == AssemblyTier.Tier3Dummy && !EnsureTier3Loaded(asmName))
            return false;

        if (_typeIndex.TryGetValue(asmName, out var dict) && dict.ContainsKey(typeFullName))
            return true;

        // Check cross-module if DummyDll moved or forwarded a type.
        return ResolveRuntimeType(asmName, typeFullName) != null;
    }

    public bool FieldExists(string asmName, string typeFullName, string fieldName)
    {
        var tier = ClassifyTier(asmName);
        if (tier == AssemblyTier.Tier0Bcl || tier == AssemblyTier.Tier1Nuget)
        {
            var rt = ResolveRuntimeType(asmName, typeFullName);
            if (rt == null) return false;
            const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            return rt.GetField(fieldName, bf) != null;
        }

        if (tier == AssemblyTier.Tier3Dummy)
            EnsureTier3Loaded(asmName);

        var (curAsm, td) = FindTypeDef(asmName, typeFullName);
        int depth = 0;
        while (td != null && depth++ < 16)
        {
            if (td.Fields.Any(f => f.Name.String == fieldName))
                return true;

            if (td.BaseType == null) break;
            var (nextAsm, nextName) = ResolveBaseTarget(curAsm, td.BaseType);
            if (string.IsNullOrEmpty(nextName)) break;
            var nextTier = ClassifyTier(nextAsm);
            if (nextTier == AssemblyTier.Tier0Bcl || nextTier == AssemblyTier.Tier1Nuget)
            {
                var rt = ResolveRuntimeType(nextAsm, nextName);
                const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                return rt?.GetField(fieldName, bf) != null;
            }
            (curAsm, td) = FindTypeDef(nextAsm, nextName);
        }

        return false;
    }

    public ResolvedMethod ResolveMethod(string asmName, string typeFullName, string methodName, int genParamCount, MethodSig sig)
    {
        var tier = ClassifyTier(asmName);
        string retType = sig?.RetType?.FullName ?? "System.Void";

        if (tier == AssemblyTier.Tier0Bcl)
            return new ResolvedMethod(MemberStatus.Tier0Bcl, asmName, retType);
        if (tier == AssemblyTier.Tier1Nuget)
            return new ResolvedMethod(MemberStatus.Tier1Nuget, asmName, retType);

        if (tier == AssemblyTier.Tier3Dummy && !EnsureTier3Loaded(asmName))
            return new ResolvedMethod(MemberStatus.Missing, $"{asmName} (dll missing)", retType);

        string key = BuildMethodKey(typeFullName, methodName, genParamCount, sig);

        // 1. Direct match on declaring type.
        if (_methodIndex.TryGetValue(asmName, out var mDict) && mDict.TryGetValue(key, out var direct))
            return ClassifyMethodDef(asmName, tier, direct, typeFullName, key, sig);

        // 2. Check declaring type definition: if interface, resolve as InterfaceOnly + report implementations.
        var (ownerAsm, ownerTd) = FindTypeDef(asmName, typeFullName);
        if (ownerTd != null && ownerTd.IsInterface)
        {
            string summary = SummarizeInterfaceImpls(ownerTd.FullName, methodName, sig?.Params.Count ?? 0);
            return new ResolvedMethod(MemberStatus.InterfaceOnly, $"{ownerAsm}::{ownerTd.FullName}", retType, InterfaceImplSummary: summary);
        }

        // 3. Walk base type chain (both same-module, cross-module Tier-2/3, and BCL).
        var curAsm = ownerAsm ?? asmName;
        var curTd = ownerTd;
        int depth = 0;
        while (curTd != null && depth++ < 16)
        {
            // Match by name + arity on curTd first (handles generic type instantiations and slight param-type normalization diffs).
            var sameTypeByArity = curTd.Methods.FirstOrDefault(m =>
                m.Name.String == methodName &&
                m.GenericParameters.Count == genParamCount &&
                ParamsCompatible(m.MethodSig, sig));
            if (sameTypeByArity != null)
            {
                var curTier = ClassifyTier(curAsm);
                string baseKey = BuildMethodKey(curTd.FullName, sameTypeByArity.Name.String, sameTypeByArity.GenericParameters.Count, sameTypeByArity.MethodSig);
                return ClassifyMethodDef(curAsm, curTier, sameTypeByArity, curTd.FullName, baseKey, sig);
            }

            if (curTd.BaseType == null) break;
            var (baseAsm, baseName) = ResolveBaseTarget(curAsm, curTd.BaseType);
            if (string.IsNullOrEmpty(baseName)) break;

            var baseTier = ClassifyTier(baseAsm);
            if (baseTier == AssemblyTier.Tier0Bcl || baseTier == AssemblyTier.Tier1Nuget)
            {
                var rt = ResolveRuntimeType(baseAsm, baseName);
                if (rt != null && RuntimeTypeHasMethod(rt, methodName, sig?.Params.Count ?? 0))
                    return new ResolvedMethod(baseTier == AssemblyTier.Tier0Bcl ? MemberStatus.Tier0Bcl : MemberStatus.Tier1Nuget, $"{baseAsm}::{baseName}", retType);
                break;
            }
            if (baseTier == AssemblyTier.Tier3Dummy)
                EnsureTier3Loaded(baseAsm);

            (curAsm, curTd) = FindTypeDef(baseAsm, baseName);
        }

        // 4. Fallback: check if a Tier-2 runtime/array/delegate method exists directly via CLR reflection.
        var fallbackRt = ResolveRuntimeType(asmName, typeFullName);
        if (fallbackRt != null && RuntimeTypeHasMethod(fallbackRt, methodName, sig?.Params.Count ?? 0))
        {
            return new ResolvedMethod(
                tier == AssemblyTier.Tier2Shim ? MemberStatus.HandImpl : MemberStatus.Tier0Bcl,
                $"{asmName}::{typeFullName}",
                retType);
        }

        // 5. Fallback for explicit interface calls / SZArray / Enum intrinsic methods.
        if (typeFullName.EndsWith("[]", StringComparison.Ordinal) || typeFullName.Contains("[,", StringComparison.Ordinal))
            return new ResolvedMethod(MemberStatus.Tier0Bcl, "mscorlib::Array", retType);

        return new ResolvedMethod(MemberStatus.Missing, $"{asmName}::{typeFullName}", retType);
    }

    private ResolvedMethod ClassifyMethodDef(string asmName, AssemblyTier tier, MethodDef md, string ownerTypeName, string key, MethodSig callSig)
    {
        string retType = md.ReturnType?.FullName ?? callSig?.RetType?.FullName ?? "System.Void";
        string resolvedIn = $"{asmName}::{ownerTypeName}.{md.Name.String}";

        if (tier == AssemblyTier.Tier3Dummy)
        {
            if (md.IsInternalCall || md.IsPinvokeImpl)
                return new ResolvedMethod(MemberStatus.Tier3UnstrippedICall, resolvedIn, retType);

            if (IsTier3PatchedBody(md))
                return new ResolvedMethod(MemberStatus.Tier3Patched, resolvedIn, retType);

            if (_tier3RawICalls.TryGetValue(asmName, out var rawICalls) && rawICalls.Contains(key))
                return new ResolvedMethod(MemberStatus.Tier3StrippedICall, resolvedIn, retType);

            return new ResolvedMethod(MemberStatus.Tier3DummyStub, resolvedIn, retType);
        }

        if (md.IsInternalCall || md.IsPinvokeImpl)
            return new ResolvedMethod(MemberStatus.UnstrippedInternalCall, resolvedIn, retType);

        if (IsShimTraceStub(md))
        {
            string shadowed = FindShadowedBaseMember(asmName, md.DeclaringType, md);
            if (shadowed != null)
                return new ResolvedMethod(MemberStatus.ShadowingAutoStub, resolvedIn, retType, ShadowedBaseMember: shadowed);
            return new ResolvedMethod(MemberStatus.AutoStub, resolvedIn, retType);
        }

        if (md.IsAbstract)
        {
            string summary = SummarizeInterfaceImpls(ownerTypeName, md.Name.String, md.MethodSig?.Params.Count ?? 0);
            return new ResolvedMethod(MemberStatus.InterfaceOnly, resolvedIn, retType, InterfaceImplSummary: summary);
        }

        if (md.Name.String != ".ctor" && md.Name.String != ".cctor" && IsTrivialDefaultBody(md))
            return new ResolvedMethod(MemberStatus.HandTrivial, resolvedIn, retType);

        return new ResolvedMethod(MemberStatus.HandImpl, resolvedIn, retType);
    }

    private string FindShadowedBaseMember(string asmName, TypeDef declaringType, MethodDef stubMethod)
    {
        if (declaringType == null || declaringType.BaseType == null)
            return null;
        if (stubMethod.Name.String == ".ctor" || stubMethod.Name.String == ".cctor")
            return null;

        int paramCount = stubMethod.MethodSig?.Params.Count ?? 0;
        var curAsm = asmName;
        ITypeDefOrRef nextBaseRef = declaringType.BaseType;
        int depth = 0;

        while (nextBaseRef != null && depth++ < 16)
        {
            var (baseAsm, baseName) = ResolveBaseTarget(curAsm, nextBaseRef);
            if (string.IsNullOrEmpty(baseName))
                return null;

            var baseTier = ClassifyTier(baseAsm);
            if (baseTier == AssemblyTier.Tier0Bcl || baseTier == AssemblyTier.Tier1Nuget)
            {
                var rt = ResolveRuntimeType(baseAsm, baseName);
                if (rt != null)
                {
                    var match = rt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy)
                        .FirstOrDefault(m => m.Name == stubMethod.Name.String && !m.IsAbstract && m.GetParameters().Length == paramCount);
                    if (match != null)
                        return $"{baseAsm}::{rt.FullName}.{match.Name}({string.Join(",", match.GetParameters().Select(p => p.ParameterType.Name))})";
                }
                return null;
            }

            if (baseTier == AssemblyTier.Tier3Dummy)
                return null;

            var (foundAsm, baseTd) = FindTypeDef(baseAsm, baseName);
            if (baseTd == null)
                return null;

            var bm = baseTd.Methods.FirstOrDefault(m =>
                !m.IsStatic && !m.IsAbstract &&
                m.Name.String == stubMethod.Name.String &&
                (m.MethodSig?.Params.Count ?? 0) == paramCount &&
                !IsShimTraceStub(m) &&
                !m.IsInternalCall &&
                !m.IsPinvokeImpl);
            if (bm != null)
                return $"{foundAsm}::{baseTd.FullName}.{bm.Name.String}";

            curAsm = foundAsm;
            nextBaseRef = baseTd.BaseType;
        }
        return null;
    }

    private string SummarizeInterfaceImpls(string ifaceFullName, string methodName, int paramCount)
    {
        string key = $"{ifaceFullName}::{methodName}";
        if (!_interfaceImplIndex.TryGetValue(key, out var list) || list.Count == 0)
            return "no Tier-2 impl found";

        var statuses = list
            .Where(x => (x.Method.MethodSig?.Params.Count ?? 0) == paramCount)
            .Select(x =>
            {
                string st = IsShimTraceStub(x.Method) ? "AutoStub"
                    : (x.Method.IsInternalCall || x.Method.IsPinvokeImpl) ? "ICall"
                    : IsTrivialDefaultBody(x.Method) ? "HandTrivial" : "HandImpl";
                return $"{x.Type.FullName}:{st}";
            })
            .Distinct()
            .Take(4)
            .ToList();
        return statuses.Count == 0 ? "no matching arity impl" : string.Join(", ", statuses);
    }

    private (string asmName, TypeDef td) FindTypeDef(string preferredAsm, string fullName)
    {
        if (!string.IsNullOrEmpty(preferredAsm) && _typeIndex.TryGetValue(preferredAsm, out var d) && d.TryGetValue(fullName, out var found))
            return (preferredAsm, found);

        foreach (var (asm, dict) in _typeIndex)
        {
            if (dict.TryGetValue(fullName, out var cross))
                return (asm, cross);
        }
        return (preferredAsm, null);
    }

    private static (string asmName, string fullName) ResolveBaseTarget(string currentAsm, ITypeDefOrRef baseRef)
    {
        ITypeDefOrRef unwrapped = baseRef;
        if (baseRef is TypeSpec ts && ts.TypeSig is GenericInstSig gi)
            unwrapped = gi.GenericType.TypeDefOrRef;

        string fullName = unwrapped.FullName;
        if (unwrapped is TypeDef)
            return (currentAsm, fullName);
        if (unwrapped is TypeRef tr)
            return (GetRootAssemblyName(tr) ?? currentAsm, fullName);
        return (currentAsm, fullName);
    }

    private static bool ParamsCompatible(MethodSig candidate, MethodSig callSig)
    {
        if (candidate == null || callSig == null) return true;
        if (candidate.Params.Count != callSig.Params.Count) return false;
        for (int i = 0; i < candidate.Params.Count; i++)
        {
            string c = NormalizeTypeSig(candidate.Params[i]);
            string s = NormalizeTypeSig(callSig.Params[i]);
            if (c == s) continue;
            // Allow generic type parameter placeholder (!0 / !1) matching concrete instantiated arg.
            if (c.StartsWith("!", StringComparison.Ordinal) || s.StartsWith("!", StringComparison.Ordinal))
                continue;
            // Allow matching by stripped generic/ref name when cross-assembly normalization differs slightly.
            if (c.Replace("&", "") == s.Replace("&", "") && c.EndsWith("&") == s.EndsWith("&"))
                continue;
            return false;
        }
        return true;
    }

    private static bool IsShimTraceStub(MethodDef md)
    {
        if (!md.HasBody) return false;
        foreach (var ins in md.Body.Instructions)
        {
            if (ins.Operand is IMethod im && im.DeclaringType != null && im.DeclaringType.Name.String == "__ShimTrace")
                return true;
        }
        return false;
    }

    private static bool IsTrivialDefaultBody(MethodDef md)
    {
        if (!md.HasBody) return false;
        var ins = md.Body.Instructions;
        if (ins.Count == 0 || ins.Count > 4)
        {
            // Also detect "throw new NotImplementedException()".
            if (ins.Any(i => i.OpCode.Code == Code.Throw) &&
                ins.Any(i => i.Operand is IMethod im && im.DeclaringType?.FullName == "System.NotImplementedException"))
                return true;
            return false;
        }

        foreach (var i in ins)
        {
            switch (i.OpCode.Code)
            {
                case Code.Nop:
                case Code.Ret:
                case Code.Ldnull:
                case Code.Ldc_I4_0:
                case Code.Ldc_R4 when i.Operand is float f && f == 0f:
                case Code.Ldc_R8 when i.Operand is double d && d == 0.0:
                case Code.Conv_I8:
                case Code.Ldloca:
                case Code.Ldloca_S:
                case Code.Initobj:
                case Code.Ldloc:
                case Code.Ldloc_0:
                case Code.Ldloc_S:
                    continue;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool IsTier3PatchedBody(MethodDef md)
    {
        if (!md.HasBody) return false;
        var ins = md.Body.Instructions;
        if (ins.Count == 0) return false;

        // Pure ret / default return / ldarg.0; call base..ctor(); ret are hygiene stubs, not real logic patches.
        if (md.Name.String == ".ctor")
        {
            if (ins.Count == 1 && ins[0].OpCode.Code == Code.Ret) return false;
            if (ins.Count == 3 && ins[0].OpCode.Code == Code.Ldarg_0 && ins[1].OpCode.Code == Code.Call &&
                ins[1].Operand is IMethod bm && bm.Name.String == ".ctor" && ins[2].OpCode.Code == Code.Ret)
                return false;
            return true;
        }

        return !IsTrivialDefaultBody(md);
    }

    private Type ResolveRuntimeType(string asmName, string typeFullName)
    {
        string cacheKey = $"{asmName}|{typeFullName}";
        if (_runtimeTypeCache.TryGetValue(cacheKey, out var cached))
            return cached;

        // dnlib uses '/' for nested types; CLR reflection uses '+'.
        string clrName = typeFullName.Replace('/', '+');
        Type found = null;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                found = asm.GetType(clrName, throwOnError: false);
                if (found != null) break;
            }
            catch { }
        }
        if (found == null)
        {
            try { found = Type.GetType($"{clrName}, {asmName}", throwOnError: false); } catch { }
        }
        _runtimeTypeCache[cacheKey] = found;
        return found;
    }

    private static bool RuntimeTypeHasMethod(Type rt, string methodName, int paramCount)
    {
        const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        if (methodName == ".ctor")
            return rt.GetConstructors(bf).Any(c => c.GetParameters().Length == paramCount) || (rt.IsValueType && paramCount == 0);
        return rt.GetMethods(bf).Any(m => m.Name == methodName && m.GetParameters().Length == paramCount);
    }

    public static string GetRootAssemblyName(ITypeDefOrRef t)
    {
        while (t != null)
        {
            switch (t)
            {
                case TypeDef:
                    return "Hotfix";
                case TypeRef tr:
                    if (tr.ResolutionScope is AssemblyRef ar)
                        return ar.Name.String;
                    if (tr.ResolutionScope is TypeRef parent)
                    {
                        t = parent;
                        continue;
                    }
                    return null;
                case TypeSpec ts:
                    if (ts.TypeSig is GenericInstSig gi)
                    {
                        t = gi.GenericType.TypeDefOrRef;
                        continue;
                    }
                    if (ts.TypeSig is SZArraySig or ArraySig)
                        return "mscorlib";
                    return null;
                default:
                    return null;
            }
        }
        return null;
    }

    public static string NormalizeBaseTypeFullName(ITypeDefOrRef t)
    {
        if (t == null) return "";
        if (t is TypeSpec ts && ts.TypeSig is GenericInstSig gi)
            return gi.GenericType.FullName;
        return t.FullName;
    }

    public static string BuildMethodKey(string typeName, string methodName, int genCount, MethodSig sig)
    {
        string ps = sig == null ? "" : string.Join(",", sig.Params.Select(NormalizeTypeSig));
        return $"{typeName}::{methodName}`{genCount}({ps})";
    }

    public static string NormalizeTypeSig(TypeSig sig)
    {
        if (sig == null) return "";
        return sig switch
        {
            GenericMVar mvar => $"!!{mvar.Number}",
            GenericVar var_ => $"!{var_.Number}",
            ByRefSig br => $"{NormalizeTypeSig(br.Next)}&",
            SZArraySig sz => $"{NormalizeTypeSig(sz.Next)}[]",
            ArraySig arr => $"{NormalizeTypeSig(arr.Next)}[{new string(',', Math.Max(0, (int)arr.Rank - 1))}]",
            PtrSig ptr => $"{NormalizeTypeSig(ptr.Next)}*",
            GenericInstSig gi => $"{NormalizeTypeSig(gi.GenericType)}<{string.Join(",", gi.GenericArguments.Select(NormalizeTypeSig))}>",
            _ => sig.FullName
        };
    }

    public void Dispose()
    {
        foreach (var m in _tier2Modules.Values) m.Dispose();
        foreach (var m in _tier3Modules.Values) m.Dispose();
        _tier2Modules.Clear();
        _tier3Modules.Clear();
    }
}

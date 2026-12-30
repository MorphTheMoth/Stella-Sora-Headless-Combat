using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace ShimAuditor;

public static class CallGraphAuditor
{
    private static readonly string[] CoreSeedTypes =
    {
        "AdventureModuleController",
        "AdventureLevelController",
        "ScoreBossLevelController",
        "TrainingLevelController",
        "AutoBattleBalanceLevelController",
        "StarTowerLevelController",
        "AdventurePlayerController",
        "AdventureModuleHelper",
        "PlayerAdventureActor",
        "MonsterAdventureActor",
        "MonsterCloneAdventureActor",
        "FakeAdventureActor",
        "CommonHelper",
        "DeterministicCollisionManager",
        "DeterministicCollider",
        "DeterministicMovementAgent",
        "ActorGroupManager",
        "TriggerManager",
        "AdventureLevelObjPoolMgr",
        "AreaEffectManager",
        "BuffManager",
        "BuffEffectManager",
        "ActorEffectManage",
        "VisualSmooth",
        "HitBox",
        "ComboGroup",
        "ComboClip",
        "MonsterSummonInfo",
        "ShieldEntity",
        "ActorShield",
        "ActorShieldOld",
        "AttributeList",
        "ActorAdditionalAttrInfo"
    };

    private static readonly HashSet<string> CoreSeedTypeSet = new(CoreSeedTypes, StringComparer.Ordinal);

    private static readonly string[] SeedNamespaces =
    {
        "AIScript.Character",
        "AIScript.Disc",
        "AIScript.PassiveSkill",
        "AIScript.Soldier",
        "AIScript.Monster",
        "AdventureBehaviour"
    };

    private static readonly string[] SeedTypePrefixes =
    {
        "WeaponFeature",
        "AreaEffect",
        "BuffEffect",
        "AdventureEffect",
        "SkillScript",
        "Shield",
        "AdventureBullet",
        "AdventureWeapon",
        "Trigger",
        "MonsterSpawn",
        "PlayerSpawn",
        "LogicEntity",
        "LogicComponent",
        "TrueSyncTransform",
        "ActorAttackFSM",
        "ActorMovementFSM",
        "ActorPrimeFSM",
        "ActorState"
    };

    private static readonly Regex CharIdRegex = new(@"^AIScript\.Character\._(\d+)(?:\.|$|/)", RegexOptions.Compiled);

    private sealed class CallAccumulator
    {
        public string Assembly = "";
        public string TypeFullName = "";
        public string MemberName = "";
        public string SignatureKey = "";
        public int GenericParamCount;
        public MethodSig MethodSig;
        public bool IsCombatReachable;
        public bool ReturnValueUsed;
        public bool HasCallbackParam;
        public HashSet<string> CombatCallers = new(StringComparer.Ordinal);
        public HashSet<string> AllCallers = new(StringComparer.Ordinal);
    }

    private sealed class FieldAccumulator
    {
        public string Assembly = "";
        public string TypeFullName = "";
        public string FieldName = "";
        public string FieldType = "";
        public bool IsCombatReachable;
        public HashSet<string> Callers = new(StringComparer.Ordinal);
    }

    public static void Run(
        ModuleDefMD hotfix,
        string sourcePath,
        byte[] normalizedBytes,
        ShimInspector inspector,
        Allowlist allowlist,
        HashSet<string> bundleNamesOnDisk,
        AuditReport report)
    {
        // 1. Metadata summary & reference sets for diffing.
        var asmRefs = hotfix.GetAssemblyRefs().Select(a => a.Name.String).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var typeRefs = hotfix.GetTypeRefs()
            .Select(tr => $"{ShimInspector.GetRootAssemblyName(tr) ?? "?"}::{tr.FullName}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
        var directMemberRefs = hotfix.GetMemberRefs()
            .Where(mr => mr.Class is TypeRef)
            .Select(mr =>
            {
                var tr = (TypeRef)mr.Class;
                string asm = ShimInspector.GetRootAssemblyName(tr) ?? "?";
                string kind = mr.IsMethodRef ? "M" : "F";
                string sig = mr.IsMethodRef
                    ? ShimInspector.BuildMethodKey(tr.FullName, mr.Name.String, 0, mr.MethodSig)
                    : $"{tr.FullName}::{mr.Name.String}:{ShimInspector.NormalizeTypeSig(mr.FieldSig?.Type)}";
                return $"{kind}|{asm}|{sig}";
            })
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var uniqueRvas = new HashSet<uint>();
        int methodCount = 0;
        var allHotfixTypes = hotfix.GetTypes().ToList();
        foreach (var td in allHotfixTypes)
        {
            foreach (var md in td.Methods)
            {
                methodCount++;
                if (md.RVA != 0) uniqueRvas.Add((uint)md.RVA);
            }
        }

        report.AssemblyRefNames = asmRefs;
        report.TypeRefKeys = typeRefs;
        report.DirectMemberRefKeys = directMemberRefs;
        report.Hotfix = new HotfixMetadata
        {
            SourcePath = sourcePath,
            SizeBytes = normalizedBytes.LongLength,
            Md5 = Convert.ToHexString(MD5.HashData(normalizedBytes)).ToLowerInvariant(),
            AssemblyRefCount = asmRefs.Count,
            TypeRefCount = typeRefs.Count,
            DirectMemberRefCount = directMemberRefs.Count,
            TotalMemberRefCount = hotfix.GetMemberRefs().Count(),
            TypeDefCount = allHotfixTypes.Count,
            MethodDefCount = methodCount,
            UniqueMethodBodyCount = uniqueRvas.Count
        };

        // 2. Discover dynamic type lookup call sites & literal script seeds.
        var dynamicSeeds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var td in allHotfixTypes)
        {
            foreach (var md in td.Methods)
            {
                if (!md.HasBody) continue;
                var insList = md.Body.Instructions;
                for (int i = 0; i < insList.Count; i++)
                {
                    if (insList[i].Operand is IMethod im &&
                        (im.Name.String == "LoadLocalTypes" || im.Name.String == "GetType") &&
                        im.DeclaringType != null &&
                        (im.DeclaringType.FullName == "HybridCLRManager" ||
                         im.DeclaringType.FullName == "System.Type" ||
                         im.DeclaringType.FullName == "System.Reflection.Assembly"))
                    {
                        report.Hotfix.DynamicTypeLookupSites.Add($"{td.FullName}.{md.Name.String} -> {im.DeclaringType.FullName}::{im.Name.String}");
                        // Harvest any immediate string literal passed shortly before LoadLocalTypes.
                        for (int back = Math.Max(0, i - 4); back < i; back++)
                        {
                            if (insList[back].OpCode.Code == Code.Ldstr && insList[back].Operand is string s &&
                                (s.StartsWith("AIScript.", StringComparison.Ordinal) || s.StartsWith("Adventure", StringComparison.Ordinal)))
                                dynamicSeeds.Add(s);
                        }
                    }
                }
            }
        }
        report.Hotfix.DynamicTypeLookupSites = report.Hotfix.DynamicTypeLookupSites.Distinct().OrderBy(x => x).ToList();
        report.Hotfix.DynamicScriptSeeds = dynamicSeeds.OrderBy(x => x).ToList();

        // 3. Build Hotfix inheritance graph & method lookup for BFS.
        var subTypes = new Dictionary<string, List<TypeDef>>(StringComparer.Ordinal);
        var methodsByTypeAndName = new Dictionary<(string typeName, string methodName), List<MethodDef>>();
        foreach (var td in allHotfixTypes)
        {
            if (td.BaseType != null)
            {
                string bn = ShimInspector.NormalizeBaseTypeFullName(td.BaseType);
                if (!subTypes.TryGetValue(bn, out var list))
                    subTypes[bn] = list = new List<TypeDef>();
                list.Add(td);
            }
            foreach (var ii in td.Interfaces)
            {
                string iname = ShimInspector.NormalizeBaseTypeFullName(ii.Interface);
                if (!subTypes.TryGetValue(iname, out var list))
                    subTypes[iname] = list = new List<TypeDef>();
                list.Add(td);
            }
            foreach (var md in td.Methods)
            {
                var mk = (td.FullName, md.Name.String);
                if (!methodsByTypeAndName.TryGetValue(mk, out var mlist))
                    methodsByTypeAndName[mk] = mlist = new List<MethodDef>();
                mlist.Add(md);
            }
        }

        // 4. Check Hotfix -> AOT type inheritance / interface implementations.
        foreach (var td in allHotfixTypes)
        {
            if (td.BaseType != null)
                CheckAotTypeRef(td, "BaseType", td.BaseType, inspector, report.TypeInheritanceIssues);
            foreach (var ii in td.Interfaces)
                CheckAotTypeRef(td, "Interface", ii.Interface, inspector, report.TypeInheritanceIssues);
        }

        // 5. Combat BFS traversal.
        var queue = new Queue<MethodDef>();
        var visited = new HashSet<MethodDef>();
        var expandedVirtual = new HashSet<(string typeName, string methodName)>();

        void EnqueueMethod(MethodDef m)
        {
            if (m == null || !m.HasBody) return;
            if (allowlist.IsBfsExcluded(m.DeclaringType.FullName)) return;
            if (visited.Add(m)) queue.Enqueue(m);
        }

        foreach (var td in allHotfixTypes)
        {
            if (allowlist.IsBfsExcluded(td.FullName)) continue;
            string fn = td.FullName;
            string ns = td.Namespace.String;
            bool isSeed = CoreSeedTypeSet.Contains(fn)
                || SeedNamespaces.Any(p => ns.StartsWith(p, StringComparison.Ordinal))
                || SeedTypePrefixes.Any(p => fn.StartsWith(p, StringComparison.Ordinal))
                || dynamicSeeds.Contains(fn);

            if (isSeed)
            {
                foreach (var md in td.Methods)
                    EnqueueMethod(md);
            }
        }

        while (queue.Count > 0)
        {
            var m = queue.Dequeue();
            var insList = m.Body.Instructions;
            for (int i = 0; i < insList.Count; i++)
            {
                var ins = insList[i];
                var code = ins.OpCode.Code;
                if (code != Code.Call && code != Code.Callvirt && code != Code.Newobj && code != Code.Ldftn && code != Code.Ldvirtftn)
                    continue;

                switch (ins.Operand)
                {
                    case MethodDef target:
                        EnqueueMethod(target);
                        if ((code == Code.Callvirt || target.IsVirtual) &&
                            expandedVirtual.Add((target.DeclaringType.FullName, target.Name.String)))
                        {
                            ExpandVirtualSubtypes(target.DeclaringType.FullName, target.Name.String, subTypes, methodsByTypeAndName, EnqueueMethod);
                        }
                        break;
                    case MethodSpec ms when ms.Method is MethodDef targetDef:
                        EnqueueMethod(targetDef);
                        break;
                    case MethodSpec ms when ms.Method is MemberRef mr && mr.IsMethodRef && mr.Class is ITypeDefOrRef declSpec:
                        if (ShimInspector.GetRootAssemblyName(declSpec) == "Hotfix")
                        {
                            string tn = ShimInspector.NormalizeBaseTypeFullName(declSpec);
                            if (methodsByTypeAndName.TryGetValue((tn, mr.Name.String), out var list))
                                foreach (var m2 in list) EnqueueMethod(m2);
                        }
                        break;
                    case MemberRef mr when mr.IsMethodRef && mr.Class is ITypeDefOrRef declRef:
                        if (ShimInspector.GetRootAssemblyName(declRef) == "Hotfix")
                        {
                            string tn = ShimInspector.NormalizeBaseTypeFullName(declRef);
                            if (methodsByTypeAndName.TryGetValue((tn, mr.Name.String), out var list))
                                foreach (var m2 in list) EnqueueMethod(m2);
                        }
                        break;
                }
            }
        }

        report.Hotfix.BfsVisitedMethodCount = visited.Count;
        report.Hotfix.BfsVisitedTypeCount = visited.Select(m => m.DeclaringType.FullName).Distinct().Count();

        // 6. Scan ALL Hotfix method bodies for external calls & field accesses.
        var calls = new Dictionary<string, CallAccumulator>(StringComparer.Ordinal);
        var fields = new Dictionary<string, FieldAccumulator>(StringComparer.Ordinal);
        var charDirectCalls = new Dictionary<int, HashSet<string>>();
        var charScriptTypes = new Dictionary<int, HashSet<string>>();

        foreach (var td in allHotfixTypes)
        {
            int? charId = TryExtractCharId(td.FullName);
            if (charId.HasValue)
            {
                if (!charScriptTypes.TryGetValue(charId.Value, out var ts))
                    charScriptTypes[charId.Value] = ts = new HashSet<string>(StringComparer.Ordinal);
                ts.Add(td.FullName);
                if (!charDirectCalls.ContainsKey(charId.Value))
                    charDirectCalls[charId.Value] = new HashSet<string>(StringComparer.Ordinal);
            }

            foreach (var md in td.Methods)
            {
                if (!md.HasBody) continue;
                bool isCombat = visited.Contains(md);
                string callerName = $"{td.FullName}.{md.Name.String}";
                var insList = md.Body.Instructions;

                for (int i = 0; i < insList.Count; i++)
                {
                    var ins = insList[i];
                    var code = ins.OpCode.Code;

                    if (code is Code.Ldfld or Code.Ldflda or Code.Stfld or Code.Ldsfld or Code.Ldsflda or Code.Stsfld)
                    {
                        if (ins.Operand is MemberRef fmr && fmr.IsFieldRef && fmr.Class is ITypeDefOrRef fdecl)
                        {
                            string fAsm = ShimInspector.GetRootAssemblyName(fdecl);
                            if (!string.IsNullOrEmpty(fAsm) && fAsm != "Hotfix")
                            {
                                string fType = ShimInspector.NormalizeBaseTypeFullName(fdecl);
                                string fKey = $"{fAsm}|{fType}::{fmr.Name.String}";
                                if (!fields.TryGetValue(fKey, out var facc))
                                {
                                    fields[fKey] = facc = new FieldAccumulator
                                    {
                                        Assembly = fAsm,
                                        TypeFullName = fType,
                                        FieldName = fmr.Name.String,
                                        FieldType = ShimInspector.NormalizeTypeSig(fmr.FieldSig?.Type)
                                    };
                                }
                                if (isCombat) facc.IsCombatReachable = true;
                                facc.Callers.Add(callerName);
                            }
                        }
                        continue;
                    }

                    if (code is not (Code.Call or Code.Callvirt or Code.Newobj or Code.Ldftn or Code.Ldvirtftn))
                        continue;

                    ITypeDefOrRef decl = null;
                    string memberName = null;
                    int genCount = 0;
                    MethodSig msig = null;

                    if (ins.Operand is MemberRef mr && mr.IsMethodRef && mr.Class is ITypeDefOrRef d1)
                    {
                        decl = d1;
                        memberName = mr.Name.String;
                        msig = mr.MethodSig;
                    }
                    else if (ins.Operand is MethodSpec ms && ms.Method is MemberRef mr2 && mr2.IsMethodRef && mr2.Class is ITypeDefOrRef d2)
                    {
                        decl = d2;
                        memberName = mr2.Name.String;
                        genCount = ms.GenericInstMethodSig?.GenericArguments.Count ?? 0;
                        msig = mr2.MethodSig;
                    }

                    if (decl == null || string.IsNullOrEmpty(memberName))
                        continue;

                    string asmName = ShimInspector.GetRootAssemblyName(decl);
                    if (string.IsNullOrEmpty(asmName) || asmName == "Hotfix")
                        continue;

                    string typeName = ShimInspector.NormalizeBaseTypeFullName(decl);
                    string sigKey = ShimInspector.BuildMethodKey(typeName, memberName, genCount, msig);
                    string dictKey = $"{asmName}|{sigKey}";

                    if (!calls.TryGetValue(dictKey, out var acc))
                    {
                        calls[dictKey] = acc = new CallAccumulator
                        {
                            Assembly = asmName,
                            TypeFullName = typeName,
                            MemberName = memberName,
                            SignatureKey = sigKey,
                            GenericParamCount = genCount,
                            MethodSig = msig,
                            HasCallbackParam = HasCallbackParameter(msig)
                        };
                    }

                    bool isNonVoid = msig != null && msig.RetType != null && msig.RetType.ElementType != ElementType.Void;
                    bool nextPop = i + 1 < insList.Count && insList[i + 1].OpCode.Code == Code.Pop;
                    bool returnUsed = isNonVoid && !nextPop;
                    if (code == Code.Newobj && memberName == ".ctor")
                        returnUsed = false;

                    if (returnUsed) acc.ReturnValueUsed = true;
                    if (isCombat)
                    {
                        acc.IsCombatReachable = true;
                        acc.CombatCallers.Add(callerName);
                    }
                    acc.AllCallers.Add(callerName);

                    if (charId.HasValue)
                        charDirectCalls[charId.Value].Add(dictKey);
                }
            }
        }

        // 7. Resolve every external call against ShimInspector & Allowlist.
        var entryByDictKey = new Dictionary<string, MemberCatalogEntry>(StringComparer.Ordinal);
        foreach (var (dictKey, acc) in calls)
        {
            var resolved = inspector.ResolveMethod(acc.Assembly, acc.TypeFullName, acc.MemberName, acc.GenericParamCount, acc.MethodSig);
            var tier = ShimInspector.ClassifyTier(acc.Assembly);

            bool isICallOrShadow = resolved.Status is MemberStatus.UnstrippedInternalCall
                or MemberStatus.Tier3UnstrippedICall
                or MemberStatus.ShadowingAutoStub;

            var callersForAllowlist = acc.IsCombatReachable ? acc.CombatCallers : acc.AllCallers;
            var rule = allowlist.Match(acc.Assembly, acc.TypeFullName, acc.MemberName, callersForAllowlist, isICallOrShadow);
            bool isAllowlisted = rule != null;

            var risk = ComputeRisk(resolved.Status, acc.IsCombatReachable, acc.ReturnValueUsed, acc.HasCallbackParam, isAllowlisted);

            var entry = new MemberCatalogEntry
            {
                Assembly = acc.Assembly,
                Tier = tier,
                TypeFullName = acc.TypeFullName,
                MemberName = acc.MemberName,
                SignatureKey = acc.SignatureKey,
                ReturnType = resolved.ReturnType,
                ResolvedIn = resolved.ResolvedIn,
                Status = resolved.Status,
                Risk = risk,
                IsCombatReachable = acc.IsCombatReachable,
                ReturnValueUsed = acc.ReturnValueUsed,
                HasCallbackParam = acc.HasCallbackParam,
                IsAllowlisted = isAllowlisted,
                AllowlistCategory = rule?.Category,
                AllowlistReason = rule?.Reason,
                ShadowedBaseMember = resolved.ShadowedBaseMember,
                InterfaceImplSummary = resolved.InterfaceImplSummary,
                CombatCallerCount = acc.CombatCallers.Count,
                AllCallerCount = acc.AllCallers.Count,
                SampleCombatCallers = acc.CombatCallers.OrderBy(x => x, StringComparer.Ordinal).Take(6).ToList(),
                SampleAllCallers = acc.AllCallers.OrderBy(x => x, StringComparer.Ordinal).Take(6).ToList()
            };
            report.Members.Add(entry);
            entryByDictKey[dictKey] = entry;
        }

        report.Members = report.Members
            .OrderBy(m => m.Risk)
            .ThenByDescending(m => m.IsCombatReachable)
            .ThenByDescending(m => m.CombatCallerCount)
            .ThenBy(m => m.Assembly, StringComparer.Ordinal)
            .ThenBy(m => m.SignatureKey, StringComparer.Ordinal)
            .ToList();

        // 8. Validate external field references.
        foreach (var facc in fields.Values)
        {
            if (!inspector.FieldExists(facc.Assembly, facc.TypeFullName, facc.FieldName))
            {
                report.FieldIssues.Add(new FieldIssue
                {
                    Assembly = facc.Assembly,
                    TypeFullName = facc.TypeFullName,
                    FieldName = facc.FieldName,
                    FieldType = facc.FieldType,
                    IsCombatReachable = facc.IsCombatReachable,
                    SampleCallers = facc.Callers.OrderBy(x => x, StringComparer.Ordinal).Take(6).ToList()
                });
            }
        }
        report.FieldIssues = report.FieldIssues
            .OrderByDescending(f => f.IsCombatReachable)
            .ThenBy(f => f.Assembly, StringComparer.Ordinal)
            .ThenBy(f => f.TypeFullName, StringComparer.Ordinal)
            .ToList();

        // 9. Build per-assembly summary matrix covering every AssemblyRef + called assembly.
        var typeRefCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tr in hotfix.GetTypeRefs())
        {
            string asm = ShimInspector.GetRootAssemblyName(tr);
            if (!string.IsNullOrEmpty(asm))
                typeRefCounts[asm] = typeRefCounts.GetValueOrDefault(asm) + 1;
        }
        var directMrCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var mr in hotfix.GetMemberRefs())
        {
            if (mr.Class is not TypeRef tr) continue;
            string asm = ShimInspector.GetRootAssemblyName(tr);
            if (!string.IsNullOrEmpty(asm))
                directMrCounts[asm] = directMrCounts.GetValueOrDefault(asm) + 1;
        }

        var allAsmNames = asmRefs.Union(report.Members.Select(m => m.Assembly), StringComparer.Ordinal)
            .OrderBy(a => ShimInspector.ClassifyTier(a))
            .ThenBy(a => a, StringComparer.Ordinal)
            .ToList();

        var membersByAsm = report.Members.GroupBy(m => m.Assembly, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var asm in allAsmNames)
        {
            var list = membersByAsm.GetValueOrDefault(asm) ?? new List<MemberCatalogEntry>();
            var combat = list.Where(m => m.IsCombatReachable).ToList();
            report.Assemblies.Add(new AssemblySummary
            {
                Name = asm,
                Tier = ShimInspector.ClassifyTier(asm),
                TypeRefCount = typeRefCounts.GetValueOrDefault(asm),
                DirectMemberRefCount = directMrCounts.GetValueOrDefault(asm),
                CombatCallCount = combat.Count,
                FullDllOnlyCallCount = list.Count - combat.Count,
                HandImpl = combat.Count(m => m.Status == MemberStatus.HandImpl),
                HandTrivial = combat.Count(m => m.Status == MemberStatus.HandTrivial),
                AutoStub = combat.Count(m => m.Status == MemberStatus.AutoStub),
                ShadowingAutoStub = combat.Count(m => m.Status == MemberStatus.ShadowingAutoStub),
                UnstrippedICall = combat.Count(m => m.Status == MemberStatus.UnstrippedInternalCall),
                InterfaceOnly = combat.Count(m => m.Status == MemberStatus.InterfaceOnly),
                Tier3Patched = combat.Count(m => m.Status == MemberStatus.Tier3Patched),
                Tier3StrippedICall = combat.Count(m => m.Status == MemberStatus.Tier3StrippedICall),
                Tier3UnstrippedICall = combat.Count(m => m.Status == MemberStatus.Tier3UnstrippedICall),
                Tier3DummyStub = combat.Count(m => m.Status == MemberStatus.Tier3DummyStub),
                Missing = combat.Count(m => m.Status == MemberStatus.Missing),
                Critical = list.Count(m => m.Risk == RiskLevel.Critical),
                High = list.Count(m => m.Risk == RiskLevel.High),
                Medium = list.Count(m => m.Risk == RiskLevel.Medium),
                Low = list.Count(m => m.Risk == RiskLevel.Low),
                Ok = list.Count(m => m.Risk == RiskLevel.Ok)
            });
        }

        // 10. Per-character kit readiness matrix.
        foreach (var (charId, scripts) in charScriptTypes.OrderBy(kv => kv.Key))
        {
            var directKeys = charDirectCalls.GetValueOrDefault(charId) ?? new HashSet<string>();
            var blocking = new List<string>();
            var allowed = new List<string>();

            foreach (var dk in directKeys.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (!entryByDictKey.TryGetValue(dk, out var e)) continue;
                if (e.Risk is RiskLevel.Critical or RiskLevel.High or RiskLevel.Medium)
                    blocking.Add($"[{e.Risk}/{e.Status}] {e.Assembly} {e.SignatureKey}");
                else if (e.IsAllowlisted)
                    allowed.Add($"[{e.AllowlistCategory}] {e.Assembly} {e.SignatureKey}");
            }

            string prefix = $"char_{charId}";
            bool hasBase = HasBundleMatching(bundleNamesOnDisk, prefix + ".unity3d");
            bool hasCombos = HasBundleMatching(bundleNamesOnDisk, prefix + "_combos.unity3d");
            bool hasConfigs = HasBundleMatching(bundleNamesOnDisk, prefix + "_configs.unity3d");
            bool hasWeapons = HasBundleMatching(bundleNamesOnDisk, prefix + "_weapons.unity3d");
            bool hasAnims = HasBundleMatching(bundleNamesOnDisk, prefix + "_animations.unity3d");

            var missingBundles = new List<string>();
            if (bundleNamesOnDisk.Count > 0)
            {
                if (!hasBase) missingBundles.Add($"{prefix}.unity3d");
                if (!hasCombos) missingBundles.Add($"{prefix}_combos.unity3d");
                if (!hasConfigs) missingBundles.Add($"{prefix}_configs.unity3d");
            }

            string status = blocking.Count > 0
                ? "BLOCKED"
                : missingBundles.Count > 0 ? "MISSING_BUNDLE" : "READY";

            report.CharacterRoster.Add(new CharacterKitReadiness
            {
                CharId = charId,
                ScriptTypeCount = scripts.Count,
                DirectExternalCallCount = directKeys.Count,
                HasBaseBundle = hasBase,
                HasCombosBundle = hasCombos,
                HasConfigsBundle = hasConfigs,
                HasWeaponsBundle = hasWeapons,
                HasAnimationsBundle = hasAnims,
                Status = status,
                BlockingCalls = blocking,
                AllowlistedCalls = allowed,
                MissingBundles = missingBundles
            });
        }

        // 11. Populate CallGraph portion of scorecard.
        var sc = report.Scorecard;
        sc.TotalExternalCallsCataloged = report.Members.Count;
        sc.CombatReachableCalls = report.Members.Count(m => m.IsCombatReachable);
        sc.FullDllOnlyCalls = sc.TotalExternalCallsCataloged - sc.CombatReachableCalls;
        sc.CriticalCount = report.Members.Count(m => m.Risk == RiskLevel.Critical);
        sc.HighCount = report.Members.Count(m => m.Risk == RiskLevel.High);
        sc.MediumCount = report.Members.Count(m => m.Risk == RiskLevel.Medium);
        sc.LowCount = report.Members.Count(m => m.Risk == RiskLevel.Low);
        sc.OkCount = report.Members.Count(m => m.Risk == RiskLevel.Ok);
        sc.CombatUnstrippedICalls = report.Members.Count(m => m.IsCombatReachable && m.Status is MemberStatus.UnstrippedInternalCall or MemberStatus.Tier3UnstrippedICall);
        sc.CombatShadowingAutoStubs = report.Members.Count(m => m.IsCombatReachable && m.Status == MemberStatus.ShadowingAutoStub);
        sc.CombatMissingMembers = report.Members.Count(m => m.IsCombatReachable && m.Status == MemberStatus.Missing);
        sc.CombatAutoStubsNonAllowlisted = report.Members.Count(m => m.IsCombatReachable && !m.IsAllowlisted && m.Status is MemberStatus.AutoStub or MemberStatus.ShadowingAutoStub);
        sc.CombatTier3NonAllowlisted = report.Members.Count(m => m.IsCombatReachable && !m.IsAllowlisted && m.Status is MemberStatus.Tier3DummyStub or MemberStatus.Tier3StrippedICall or MemberStatus.Tier3UnstrippedICall);
        sc.Tier2TotalInternalCalls = inspector.Tier2TotalInternalCalls;
        sc.Tier2CalledInternalCallsFullDll = report.Members.Count(m => m.Status == MemberStatus.UnstrippedInternalCall);
        sc.TrueSyncCombatAutoStubs = report.Members.Count(m => m.IsCombatReachable && m.Assembly == "TrueSync" && m.Status is MemberStatus.AutoStub or MemberStatus.ShadowingAutoStub or MemberStatus.UnstrippedInternalCall or MemberStatus.Missing);
        sc.FieldIssueCount = report.FieldIssues.Count;
        sc.TypeInheritanceIssueCount = report.TypeInheritanceIssues.Count;
        sc.CharacterCount = report.CharacterRoster.Count;
        sc.CharactersReady = report.CharacterRoster.Count(c => c.Status == "READY");
        sc.CharactersWithKitBlockers = report.CharacterRoster.Count(c => c.Status == "BLOCKED");
    }

    private static RiskLevel ComputeRisk(
        MemberStatus status,
        bool isCombatReachable,
        bool returnValueUsed,
        bool hasCallbackParam,
        bool isAllowlisted)
    {
        if (status is MemberStatus.Tier0Bcl or MemberStatus.Tier1Nuget or MemberStatus.HandImpl or MemberStatus.Tier3Patched)
            return RiskLevel.Ok;

        if (status == MemberStatus.InterfaceOnly)
            return RiskLevel.Ok;

        if (isAllowlisted)
            return status == MemberStatus.HandTrivial ? RiskLevel.Ok : RiskLevel.Low;

        if (!isCombatReachable)
            return RiskLevel.Low;

        if (status is MemberStatus.UnstrippedInternalCall or MemberStatus.Tier3UnstrippedICall or MemberStatus.ShadowingAutoStub or MemberStatus.Missing)
            return RiskLevel.Critical;

        if (status is MemberStatus.AutoStub or MemberStatus.Tier3DummyStub or MemberStatus.Tier3StrippedICall)
            return (returnValueUsed || hasCallbackParam) ? RiskLevel.High : RiskLevel.Medium;

        if (status == MemberStatus.HandTrivial)
            return (returnValueUsed || hasCallbackParam) ? RiskLevel.Medium : RiskLevel.Low;

        return RiskLevel.Low;
    }

    private static void CheckAotTypeRef(TypeDef hotfixType, string kind, ITypeDefOrRef target, ShimInspector inspector, List<TypeInheritanceIssue> issues)
    {
        string asm = ShimInspector.GetRootAssemblyName(target);
        if (string.IsNullOrEmpty(asm) || asm == "Hotfix")
            return;

        string fullName = ShimInspector.NormalizeBaseTypeFullName(target);
        if (!inspector.TypeExists(asm, fullName))
        {
            issues.Add(new TypeInheritanceIssue
            {
                HotfixType = hotfixType.FullName,
                Kind = kind,
                TargetAssembly = asm,
                TargetType = fullName,
                Issue = "Referenced AOT type not found in Tier-0/1/2/3 assemblies."
            });
        }
    }

    private static void ExpandVirtualSubtypes(
        string baseTypeName,
        string methodName,
        Dictionary<string, List<TypeDef>> subTypes,
        Dictionary<(string, string), List<MethodDef>> methodsByTypeAndName,
        Action<MethodDef> enqueue)
    {
        var seenTypes = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(baseTypeName);

        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            if (!subTypes.TryGetValue(cur, out var subs)) continue;
            foreach (var sub in subs)
            {
                if (!seenTypes.Add(sub.FullName)) continue;
                if (methodsByTypeAndName.TryGetValue((sub.FullName, methodName), out var ms))
                    foreach (var sm in ms) enqueue(sm);
                stack.Push(sub.FullName);
            }
        }
    }

    private static bool HasCallbackParameter(MethodSig sig)
    {
        if (sig == null) return false;
        foreach (var p in sig.Params)
        {
            string fn = p.FullName;
            if (fn.StartsWith("System.Action", StringComparison.Ordinal) ||
                fn.StartsWith("System.Func", StringComparison.Ordinal) ||
                fn.Contains("Callback", StringComparison.Ordinal) ||
                fn.Contains("Delegate", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static int? TryExtractCharId(string fullTypeName)
    {
        var m = CharIdRegex.Match(fullTypeName);
        if (!m.Success) return null;
        return int.TryParse(m.Groups[1].Value, out int id) ? id : null;
    }

    private static bool HasBundleMatching(HashSet<string> bundles, string fileName)
        => bundles.Count > 0 && bundles.Contains(fileName);
}

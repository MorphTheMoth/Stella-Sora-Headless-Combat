using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using StellaSoraHeadless.Host;
using StellaSoraHeadless.Host.Enums;

namespace ShimAuditor;

public static class DataAndContractAuditor
{
    private const int BinMagic = 0x39354;
    private const string BinVersion = "0.1.0.2";

    public static void Run(
        ModuleDefMD hotfix,
        byte[] normalizedHotfixBytes,
        HeadlessPaths paths,
        AuditReport report)
    {
        var cd = report.ContractsAndData;

        // 1. Weaver dry-runs.
        CheckHeadlessCompatibilityWeaver(normalizedHotfixBytes, cd.Weavers);
        CheckCombatLoggerWeaver(normalizedHotfixBytes, cd.Weavers);

        // 2. Host reflection contract checks (SimulationRunner / BuildImporter / CombatLogWriter).
        var types = hotfix.GetTypes().ToDictionary(t => t.FullName, t => t, StringComparer.Ordinal);
        CheckHostContracts(types, cd.HostContracts);

        // 3. Enum & Lua2CSharpInfo_CharAttribute alignment checks.
        CheckEnumAlignment<AttributeId>(types, "HotfixEnum/effectAttributeType", "AttributeId", cd.EnumDiffs);
        CheckEnumAlignment<SkillSlotType>(types, "HotfixEnum/skillSlotType", "SkillSlotType", cd.EnumDiffs);
        CheckCharAttributeFields(types, cd.UnmappedCharAttributeFields);

        // 4. data.arcx table integrity (table list extracted directly from HotfixDataController IL).
        if (paths != null && File.Exists(paths.DataArcxPath))
        {
            CheckDataArcx(hotfix, paths.DataArcxPath, cd);
        }

        // Update scorecard.
        var sc = report.Scorecard;
        sc.ContractFailures = cd.HostContracts.Count(c => !c.Passed);
        sc.WeaverOkCount = cd.Weavers.Count(w => w.Passed);
        sc.WeaverFailCount = cd.Weavers.Count(w => !w.Passed);
        sc.EnumDiffCount = cd.EnumDiffs.Count(e => e.Kind != "NameAlias");
        sc.DataTableMissingOrBad = cd.DataTables.Count(t => !t.Exists || !t.ValidHeader);
    }

    private static void CheckHeadlessCompatibilityWeaver(byte[] hotfixBytes, List<WeaverCheckResult> results)
    {
        try
        {
            HeadlessCompatibilityWeaver.Weave(hotfixBytes);
            results.Add(new WeaverCheckResult { Name = "HeadlessCompatibilityWeaver", Passed = true });
        }
        catch (Exception ex)
        {
            results.Add(new WeaverCheckResult { Name = "HeadlessCompatibilityWeaver", Passed = false, Error = ex.Message });
        }
    }

    private static void CheckCombatLoggerWeaver(byte[] hotfixBytes, List<WeaverCheckResult> results)
    {
        try
        {
            CombatLoggerWeaver.Weave(hotfixBytes);
            var rep = CombatLoggerWeaver.LastReport;
            results.Add(new WeaverCheckResult
            {
                Name = "CombatLoggerWeaver",
                Passed = rep.SkippedOptional.Count == 0,
                Error = rep.SkippedOptional.Count > 0 ? $"Skipped {rep.SkippedOptional.Count} optional hook(s)." : null,
                WovenHooks = new List<string>(rep.WovenHooks),
                SkippedOptional = new List<string>(rep.SkippedOptional)
            });
        }
        catch (Exception ex)
        {
            results.Add(new WeaverCheckResult { Name = "CombatLoggerWeaver", Passed = false, Error = ex.Message });
        }
    }

    private static void CheckHostContracts(Dictionary<string, TypeDef> types, List<HostContractResult> results)
    {
        void RequireType(string owner, string typeName)
        {
            bool ok = types.ContainsKey(typeName);
            results.Add(new HostContractResult { Owner = owner, TargetType = typeName, Member = "<type>", Kind = "Type", Passed = ok, Detail = ok ? "Found" : "Missing type" });
        }

        void RequireMethod(string owner, string typeName, string methodName, int paramCount, params string[] exactParamTypes)
        {
            if (!types.TryGetValue(typeName, out var td))
            {
                results.Add(new HostContractResult { Owner = owner, TargetType = typeName, Member = $"{methodName}({paramCount})", Kind = "Method", Passed = false, Detail = "Declaring type missing" });
                return;
            }
            var candidates = td.Methods.Where(m => m.Name.String == methodName && (m.MethodSig?.Params.Count ?? 0) == paramCount).ToList();
            if (exactParamTypes != null && exactParamTypes.Length == paramCount)
            {
                candidates = candidates.Where(m =>
                {
                    for (int i = 0; i < paramCount; i++)
                    {
                        if (exactParamTypes[i] != "*" && m.MethodSig.Params[i].FullName != exactParamTypes[i])
                            return false;
                    }
                    return true;
                }).ToList();
            }
            bool ok = candidates.Count > 0;
            string detail = ok
                ? string.Join("; ", candidates.Take(2).Select(c => $"({string.Join(", ", c.MethodSig.Params.Select(p => p.TypeName))}) -> {c.ReturnType.TypeName}"))
                : $"No overload matching {methodName}({(exactParamTypes?.Length > 0 ? string.Join(", ", exactParamTypes) : paramCount.ToString())})";
            results.Add(new HostContractResult { Owner = owner, TargetType = typeName, Member = $"{methodName}({paramCount})", Kind = "Method", Passed = ok, Detail = detail });
        }

        void RequireFieldOrProp(string owner, string typeName, string name, bool fieldOnly = false)
        {
            if (!types.TryGetValue(typeName, out var td))
            {
                results.Add(new HostContractResult { Owner = owner, TargetType = typeName, Member = name, Kind = fieldOnly ? "Field" : "FieldOrProperty", Passed = false, Detail = "Declaring type missing" });
                return;
            }
            var cur = td;
            bool hasField = false, hasProp = false;
            for (int d = 0; cur != null && d < 8; d++)
            {
                hasField |= cur.Fields.Any(f => f.Name.String == name);
                hasProp |= cur.Properties.Any(p => p.Name.String == name);
                if (hasField || (!fieldOnly && hasProp)) break;
                if (cur.BaseType == null || !types.TryGetValue(ShimInspector.NormalizeBaseTypeFullName(cur.BaseType), out cur))
                    break;
            }
            bool ok = fieldOnly ? hasField : (hasField || hasProp);
            results.Add(new HostContractResult
            {
                Owner = owner,
                TargetType = typeName,
                Member = name,
                Kind = fieldOnly ? "Field" : "FieldOrProperty",
                Passed = ok,
                Detail = hasField ? "Field" : (hasProp ? "Property" : "Missing")
            });
        }

        // AdventureModuleHelper
        RequireMethod("SimulationRunner", "AdventureModuleHelper", "EnterScoreBossFloor", 2);
        RequireMethod("SimulationRunner", "AdventureModuleHelper", "SetSemiAutoBattleMode", 1, "System.Boolean");
        RequireMethod("SimulationRunner", "AdventureModuleHelper", "SetAutoCastUltimateSkill", 1, "System.Boolean");
        RequireMethod("SimulationRunner", "AdventureModuleHelper", "ChangePersonalPerkIds", 3, "Lua2CSharpInfo_TPPerkInfo[]", "System.Int32", "System.Boolean");
        RequireMethod("SimulationRunner", "AdventureModuleHelper", "SetDiscInfo", 1, "Lua2CSharpInfo_DiscInfo[]");
        RequireMethod("SimulationRunner", "AdventureModuleHelper", "SetActorAttribute", 2, "System.Int32", "Lua2CSharpInfo_CharAttribute");
        RequireMethod("SimulationRunner", "AdventureModuleHelper", "SetNoteInfo", 1, "Lua2CSharpInfo_NoteInfo[]");
        RequireMethod("SimulationRunner", "AdventureModuleHelper", "SetActorEffect", 6, "System.Int32", "System.Int32", "System.Int32", "System.Int64", "System.Boolean", "System.Boolean");

        // AdventureModuleController
        RequireMethod("SimulationRunner", "AdventureModuleController", "OnEnter", 1, "System.Action");
        RequireFieldOrProp("SimulationRunner", "AdventureModuleController", "isModuleInit");
        RequireFieldOrProp("SimulationRunner", "AdventureModuleController", "uploadDamageData");
        RequireFieldOrProp("SimulationRunner", "AdventureModuleController", "InBattleState", fieldOnly: true);
        RequireFieldOrProp("SimulationRunner", "AdventureModuleController", "monsterActors");
        RequireFieldOrProp("SimulationRunner", "AdventureModuleController", "SemiAutoBattle");
        RequireFieldOrProp("SimulationRunner", "AdventureModuleController", "FullAutoBattle");
        RequireFieldOrProp("SimulationRunner", "AdventureModuleController", "gameRecorder", fieldOnly: true);

        // AdventurePlayerController
        RequireFieldOrProp("SimulationRunner", "AdventurePlayerController", "ActivedPlayerActor");
        RequireFieldOrProp("SimulationRunner", "AdventurePlayerController", "cameraBeacon", fieldOnly: true);
        RequireFieldOrProp("SimulationRunner", "AdventurePlayerController", "playerMainVCam", fieldOnly: true);
        RequireMethod("HeadlessCompatibilityWeaver", "AdventurePlayerController", "EnableCloseupCamera", 6);
        RequireMethod("HeadlessCompatibilityWeaver", "AdventurePlayerController", "DisableCloseupCamera", 1);
        RequireMethod("HeadlessCompatibilityWeaver", "AdventurePlayerController", "SetupCameraStack", 0);

        // HotfixDataController
        RequireMethod("SimulationRunner", "HotfixDataController", "GetCharacter", 1, "System.Int32");
        RequireMethod("SimulationRunner", "HotfixDataController", "GetMonster", 1, "System.Int32");
        RequireMethod("SimulationRunner", "HotfixDataController", "GetMonsterValueTempleteAdjust", 1, "System.Int64");
        RequireMethod("SimulationRunner", "HotfixDataController", "GetEffect", 1, "System.Int32");
        RequireMethod("SimulationRunner", "HotfixDataController", "GetEffectValue", 1, "System.Int32");
        RequireMethod("SimulationRunner", "HotfixDataController", "GetHitDamage", 1, "System.Int32");
        RequireMethod("SimulationRunner", "HotfixDataController", "GetScoreBossLevel", 1, "System.Int32");

        // Lua2CSharpInfo DTOs
        foreach (var dto in new[] { "Lua2CSharpInfo_CharAttribute", "Lua2CSharpInfo_TPPerkInfo", "Lua2CSharpInfo_DiscInfo", "Lua2CSharpInfo_DiscSkillInfo", "Lua2CSharpInfo_NoteInfo" })
            RequireType("SimulationRunner", dto);

        // Singletons
        foreach (var s in new[] { "AdventureModuleDebugHelper", "AdventureFXManager", "AdventureLevelObjPoolMgr", "DeterministicCollisionManager", "AdventureIndicatorController", "AdventureHUDController", "AdventureModulePreloadAssetsMrg" })
            RequireType("SimulationRunner", s);
    }

    private static void CheckEnumAlignment<THostEnum>(
        Dictionary<string, TypeDef> types,
        string hotfixEnumFullName,
        string hostEnumName,
        List<EnumDiffEntry> diffs) where THostEnum : struct, Enum
    {
        if (!types.TryGetValue(hotfixEnumFullName, out var td) || !td.IsEnum)
        {
            diffs.Add(new EnumDiffEntry { HotfixEnumName = hotfixEnumFullName, HostEnumName = hostEnumName, Name = "<enum>", Kind = "MissingInHotfix" });
            return;
        }

        var hotfixValues = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in td.Fields)
        {
            if (!f.IsStatic || !f.HasConstant || f.Constant?.Value == null) continue;
            hotfixValues[f.Name.String] = Convert.ToInt64(f.Constant.Value);
        }

        var hostValues = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var hostByValue = new Dictionary<long, string>();
        foreach (var val in Enum.GetValues<THostEnum>())
        {
            long iv = Convert.ToInt64(val);
            hostValues[val.ToString()] = iv;
            hostByValue.TryAdd(iv, val.ToString());
        }

        var hotfixByValue = new Dictionary<long, string>();
        foreach (var (name, hfVal) in hotfixValues)
            hotfixByValue.TryAdd(hfVal, name);

        foreach (var (name, hfVal) in hotfixValues.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key))
        {
            if (hostValues.TryGetValue(name, out long hostVal))
            {
                if (hfVal != hostVal)
                {
                    // Distinguish intentional alias mismatch (e.g. NORMAL=5 vs Normal=1 where NormalRecord=5 exists) from real drift.
                    string sameValHost = hostByValue.GetValueOrDefault(hfVal);
                    diffs.Add(new EnumDiffEntry
                    {
                        HotfixEnumName = hotfixEnumFullName,
                        HostEnumName = hostEnumName,
                        Name = name,
                        Kind = sameValHost != null ? "NameAlias" : "ValueMismatch",
                        HotfixValue = hfVal.ToString(),
                        HostValue = sameValHost != null ? $"{hostVal} (same val: {sameValHost}={hfVal})" : hostVal.ToString()
                    });
                }
            }
            else if (hostByValue.TryGetValue(hfVal, out string aliasName))
            {
                diffs.Add(new EnumDiffEntry
                {
                    HotfixEnumName = hotfixEnumFullName,
                    HostEnumName = hostEnumName,
                    Name = $"{name} -> {aliasName}",
                    Kind = "NameAlias",
                    HotfixValue = hfVal.ToString(),
                    HostValue = hfVal.ToString()
                });
            }
            else
            {
                diffs.Add(new EnumDiffEntry
                {
                    HotfixEnumName = hotfixEnumFullName,
                    HostEnumName = hostEnumName,
                    Name = name,
                    Kind = "MissingInHost",
                    HotfixValue = hfVal.ToString()
                });
            }
        }

        foreach (var (name, hostVal) in hostValues.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key))
        {
            if (!hotfixValues.ContainsKey(name) && !hotfixByValue.ContainsKey(hostVal))
            {
                diffs.Add(new EnumDiffEntry
                {
                    HotfixEnumName = hotfixEnumFullName,
                    HostEnumName = hostEnumName,
                    Name = name,
                    Kind = "MissingInHotfix",
                    HostValue = hostVal.ToString()
                });
            }
        }
    }

    private static void CheckCharAttributeFields(Dictionary<string, TypeDef> types, List<string> unmapped)
    {
        if (!types.TryGetValue("Lua2CSharpInfo_CharAttribute", out var td))
        {
            unmapped.Add("<Lua2CSharpInfo_CharAttribute missing>");
            return;
        }

        var knownKeys = new HashSet<string>(GameAttributeCatalog.NumericAttrKeys, StringComparer.OrdinalIgnoreCase);
        var ignoredMeta = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "actorLevel", "breakCount", "skinId", "SkillLevel", "activeTalentInfos",
            "charId", "id", "elementType", "attackType", "isMain", "isAssist",
            "weaponId", "equipInfos", "perkInfos", "initHp"
        };

        foreach (var f in td.Fields)
        {
            if (f.IsStatic) continue;
            string name = f.Name.String;
            if (name.StartsWith("<", StringComparison.Ordinal)) continue;
            if (ignoredMeta.Contains(name)) continue;

            var et = f.FieldType.ElementType;
            bool isNumeric = et is ElementType.I4 or ElementType.U4 or ElementType.I8 or ElementType.U8 or ElementType.R4 or ElementType.R8;
            if (!isNumeric) continue;

            if (!knownKeys.Contains(name))
                unmapped.Add($"{name} ({f.FieldType.TypeName})");
        }
        unmapped.Sort(StringComparer.OrdinalIgnoreCase);
    }

    private static void CheckDataArcx(ModuleDefMD hotfix, string arcxPath, DataAndContractReport cd)
    {
        cd.DataArcxChecked = true;
        cd.DataArcxPath = arcxPath;

        var tablePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var td in hotfix.GetTypes())
        {
            if (!td.FullName.Equals("HotfixDataController", StringComparison.Ordinal) &&
                !td.FullName.StartsWith("HotfixDataController/", StringComparison.Ordinal))
                continue;

            foreach (var md in td.Methods)
            {
                if (!md.HasBody) continue;
                foreach (var ins in md.Body.Instructions)
                {
                    if (ins.OpCode.Code == Code.Ldstr && ins.Operand is string s &&
                        s.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) &&
                        s.EndsWith(".bytes", StringComparison.OrdinalIgnoreCase))
                    {
                        tablePaths.Add(s);
                    }
                }
            }
        }

        cd.HotfixBinTableRefCount = tablePaths.Count;

        using var arcx = new DataArcxLoader(arcxPath);
        cd.DataArcxEntryCount = arcx.EntryCount;

        foreach (var tp in tablePaths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var res = new DataTableCheckResult { TablePath = tp };
            if (!arcx.Exists(tp))
            {
                res.Exists = false;
                res.Error = "Missing from data.arcx";
                cd.DataTables.Add(res);
                continue;
            }

            res.Exists = true;
            try
            {
                byte[] buf = arcx.ReadRawDecrypted(tp);
                if (buf == null || buf.Length < 12)
                {
                    res.Error = $"Truncated payload ({buf?.Length ?? 0} B)";
                }
                else
                {
                    int magic = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
                    short verLen = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(4, 2));
                    if (magic != BinMagic)
                    {
                        res.Error = $"Invalid magic 0x{magic:X}";
                    }
                    else if (6 + verLen + 6 > buf.Length)
                    {
                        res.Error = "Truncated header";
                    }
                    else
                    {
                        string ver = Encoding.UTF8.GetString(buf, 6, verLen);
                        int rowCount = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(6 + verLen + 2, 4));
                        res.Version = ver;
                        res.RowCount = rowCount;
                        res.ValidHeader = ver == BinVersion && rowCount >= 0;
                        if (!res.ValidHeader)
                            res.Error = $"Unexpected bin version '{ver}' or rowCount {rowCount}";
                    }
                }
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
            }
            cd.DataTables.Add(res);
        }
    }
}

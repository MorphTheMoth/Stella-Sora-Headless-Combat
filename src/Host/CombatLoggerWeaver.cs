using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using TrueSync;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Load-time dnlib IL weaver that instruments raw Hotfix.dec.dll in memory,
/// wiring combat hooks directly into CombatLogHooks (inside Game.dll).
/// Resolves all targets by (DeclaringTypeName, MethodName, paramTypes) — never metadata tokens.
/// </summary>
public static class CombatLoggerWeaver
{
    public sealed class WeaveReport
    {
        public List<string> WovenHooks { get; } = new();
        public List<string> SkippedOptional { get; } = new();
        public TimeSpan PatchTime { get; internal set; }
        public TimeSpan WriteTime { get; internal set; }
    }

    public static WeaveReport LastReport { get; private set; } = new();

    public static byte[] Weave(byte[] hotfixBytes)
    {
        var report = new WeaveReport();
        var timer = Stopwatch.StartNew();
        using var mod = ModuleDefMD.Load(hotfixBytes);
        // We only edit method bodies; type names and ownership remain stable.
        // Attribute serialization repeatedly resolves types by name.
        mod.EnableTypeDefFindCache = true;
        HeadlessCompatibilityWeaver.Apply(mod);

        IMethod ImportHook(string methodName)
        {
            var mi = typeof(CombatLogHooks).GetMethod(methodName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                ?? throw new InvalidOperationException($"Missing CombatLogHooks.{methodName}");
            return mod.Import(mi);
        }

        // Core required hooks (fail fast on game update drift).
        var calcMethod = RequireMethod(mod, "CommonHelper", "CalculateNormalDamage", 22);
        WeaveCalculateNormalDamage(mod, calcMethod, ImportHook("FireCalculateNormalDamageExit"));
        report.WovenHooks.Add("CommonHelper.CalculateNormalDamage");

        var updateLogic = RequireMethod(mod, "AdventureLevelController", "UpdateLogic", 1,
            sig => sig.Params[0].TypeName == "FP");
        WeaveEntry(updateLogic, new[]
        {
            OpCodes.Ldarg_1.ToInstruction(),
            OpCodes.Call.ToInstruction(ImportHook("FireUpdateLogic"))
        });
        report.WovenHooks.Add("AdventureLevelController.UpdateLogic");

        var spawnSkill = RequireMethod(mod, "AdventureLevelController", "SpawnSkill", 1,
            sig => sig.Params[0].ElementType == ElementType.I4);
        WeaveEntry(spawnSkill, new[]
        {
            OpCodes.Ldarg_1.ToInstruction(),
            OpCodes.Call.ToInstruction(ImportHook("FireSpawnSkill"))
        });
        report.WovenHooks.Add("AdventureLevelController.SpawnSkill");

        var dispatchBtn = FindMethod(mod, "AdventurePlayerController", "DispatchButtonInput", 3);
        if (dispatchBtn != null && dispatchBtn.HasBody)
        {
            WeaveEntry(dispatchBtn, new[]
            {
                OpCodes.Ldarg_1.ToInstruction(),
                OpCodes.Ldarg_2.ToInstruction(),
                OpCodes.Ldarg_3.ToInstruction(),
                OpCodes.Call.ToInstruction(ImportHook("FireButtonInput"))
            });
            report.WovenHooks.Add("AdventurePlayerController.DispatchButtonInput");
        }
        else
        {
            report.SkippedOptional.Add("AdventurePlayerController.DispatchButtonInput");
        }

        var assistCast = FindMethod(mod, "PlayerAdventureActor", "OnCastAssistSkillEvent", 1);
        if (assistCast != null && assistCast.HasBody)
        {
            WeaveEntry(assistCast, new[]
            {
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Ldarg_1.ToInstruction(),
                OpCodes.Call.ToInstruction(ImportHook("FireAssistSkillInput"))
            });
            report.WovenHooks.Add("PlayerAdventureActor.OnCastAssistSkillEvent");
        }
        else
        {
            report.SkippedOptional.Add("PlayerAdventureActor.OnCastAssistSkillEvent");
        }

        var moveInput = FindMethod(mod, "PlayerAdventureActor", "OnMovementInput", 3,
            sig => sig.Params[0].ElementType == ElementType.Boolean);
        if (moveInput != null && moveInput.HasBody)
        {
            WeaveEntry(moveInput, new[]
            {
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Ldarg_1.ToInstruction(),
                OpCodes.Call.ToInstruction(ImportHook("FireMovementInput"))
            });
            report.WovenHooks.Add("PlayerAdventureActor.OnMovementInput");
        }
        else
        {
            report.SkippedOptional.Add("PlayerAdventureActor.OnMovementInput");
        }

        var addEnergy = RequireMethod(mod, "AdventurePlayerController", "AddEnergy", 4,
            sig => sig.Params[0].ElementType == ElementType.I4 && sig.Params[1].TypeName == "FP");
        WeaveEntry(addEnergy, new[]
        {
            OpCodes.Ldarg_0.ToInstruction(),
            OpCodes.Ldarg_1.ToInstruction(),
            OpCodes.Ldarg_2.ToInstruction(),
            OpCodes.Ldarg_3.ToInstruction(),
            OpCodes.Ldarg.ToInstruction(addEnergy.Parameters[4]),
            OpCodes.Call.ToInstruction(ImportHook("FireAddEnergy"))
        });
        WeaveExitVoid(addEnergy, new[]
        {
            OpCodes.Ldarg_0.ToInstruction(),
            OpCodes.Ldarg_1.ToInstruction(),
            OpCodes.Ldarg_2.ToInstruction(),
            OpCodes.Ldarg_3.ToInstruction(),
            OpCodes.Ldarg.ToInstruction(addEnergy.Parameters[4]),
            OpCodes.Call.ToInstruction(ImportHook("FireAddEnergyExit"))
        });
        report.WovenHooks.Add("AdventurePlayerController.AddEnergy");

        // Optional / timeline / snapshot hooks.
        TryWeaveExitThis(mod, "AdventureEffect", "OnInit", 12, ImportHook("FireEffectInitExit"), report);
        TryWeaveEntryThis(mod, "AdventureEffectBase", "OnClear", 0, ImportHook("FireEffectClearEntry"), report);
        TryWeaveEntryThis(mod, "HittedAdditionalAttriFix", "Execute", 0, ImportHook("FireHittedAttriFixEntry"), report);

        var battleStart = FindMethod(mod, "ActorEffectManage", "OnBattleStart", 1);
        if (battleStart != null && battleStart.HasBody)
        {
            WeaveEntry(battleStart, new[] { OpCodes.Call.ToInstruction(ImportHook("FireBattleStart")) });
            report.WovenHooks.Add("ActorEffectManage.OnBattleStart");
        }
        else
        {
            report.SkippedOptional.Add("ActorEffectManage.OnBattleStart");
        }

        var buffEffectInit = FindMethod(mod, "BuffEffectBase", "OnInit", 5);
        if (buffEffectInit != null && buffEffectInit.HasBody && buffEffectInit.ReturnType.ElementType == ElementType.Void)
        {
            WeaveExitVoid(buffEffectInit, new[]
            {
                OpCodes.Ldarg.ToInstruction(buffEffectInit.Parameters[1]),
                OpCodes.Ldarg.ToInstruction(buffEffectInit.Parameters[2]),
                OpCodes.Ldarg.ToInstruction(buffEffectInit.Parameters[4]),
                OpCodes.Ldarg.ToInstruction(buffEffectInit.Parameters[5]),
                OpCodes.Call.ToInstruction(ImportHook("FireBuffEffectInitExit"))
            });
            report.WovenHooks.Add("BuffEffectBase.OnInit");
        }
        else
        {
            report.SkippedOptional.Add("BuffEffectBase.OnInit");
        }

        TryWeaveExitVoidWithTwoArgs(mod, "MonsterSummonInfo", "ParseSummonCfg", 2, ImportHook("FireParseSummonCfgExit"), report);

        var weaponSetup = FindMethod(mod, "AdventureWeapon", "Setup", 8);
        if (weaponSetup != null && weaponSetup.HasBody && weaponSetup.ReturnType.ElementType == ElementType.Void)
        {
            // Setup(LogicEntity owner, ...) - pass the owner parameter so summoned
            // weapons resolve their stats source through IsUseHitFromSummon.
            WeaveExitVoid(weaponSetup, new[]
            {
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Ldarg_1.ToInstruction(),
                OpCodes.Call.ToInstruction(ImportHook("FireWeaponSetupExitWithOwner"))
            });
            report.WovenHooks.Add("AdventureWeapon.Setup");
        }
        else
        {
            report.SkippedOptional.Add("AdventureWeapon.Setup");
        }

        TryWeaveExitThis(mod, "AreaEffectEntity", "CopyBattleData", 1, ImportHook("FireAreaCopyBattleDataExit"), report);
        TryWeaveExitThis(mod, "AdventureActor", "GetBothAllInfo", 0, ImportHook("FireGetBothAllInfoExit"), report);
        TryWeaveExitThis(mod, "PlayerAdventureActor", "SavePlayerAttributeSnapshot", 0, ImportHook("FireSavePlayerSnapshotExit"), report);

        TryWeaveBuffExcute(mod, ImportHook("FireBuffExcuteExit"), report);
        TryWeaveBuffEnd(mod, ImportHook("FireBuffEndEntry"), report);
        TryWeaveSummonAttr(mod, "SetPlayerSummonAttrInfo", false, ImportHook("FireSetPlayerSummonAttrExit"), report);
        TryWeaveSummonAttr(mod, "SetPlayerSummonAttrInfoBySnapshot", true, ImportHook("FireSetPlayerSummonAttrExit"), report);

        TryWeaveHitBox(mod, "RectangleAreaHit", 14, ImportHook("FireHitBoxRect"), new[] { 0, 1, 2, 3, 4 }, report);
        TryWeaveHitBox(mod, "CircleAreaHit", 12, ImportHook("FireHitBoxCircle"), new[] { 0, 1, 2, 3 }, report);
        TryWeaveHitBox(mod, "FanAreaHit", 12, ImportHook("FireHitBoxFan"), new[] { 0, 1, 2, 3, 4, 5 }, report);

        report.PatchTime = timer.Elapsed;
        timer.Restart();

        using var ms = new MemoryStream();
        var opts = new ModuleWriterOptions(mod);
        opts.MetadataLogger = DummyLogger.NoThrowInstance;
        mod.Write(ms, opts);
        report.WriteTime = timer.Elapsed;
        LastReport = report;
        return ms.ToArray();
    }

    private static void WeaveCalculateNormalDamage(ModuleDefMD mod, MethodDef m, IMethod hook)
    {
        var body = m.Body;
        body.SimplifyBranches();
        body.SimplifyMacros(m.Parameters);

        var retLocal = new Local(mod.CorLibTypes.Int64);
        body.Variables.Add(retLocal);

        var fdpTypeRef = mod.Import(typeof(FDP));
        var fdpArrLocal = new Local(new SZArraySig(new ValueTypeSig(fdpTypeRef)));
        body.Variables.Add(fdpArrLocal);

        // Shared epilogue block so all branches/returns flow through one clean exit hook.
        var epilogue = OpCodes.Stloc.ToInstruction(retLocal);
        var exitInstrs = new List<Instruction>
        {
            epilogue,
            // fdpArr = new FDP[15];
            OpCodes.Ldc_I4.ToInstruction(15),
            OpCodes.Newarr.ToInstruction(fdpTypeRef),
            OpCodes.Stloc.ToInstruction(fdpArrLocal)
        };

        for (int i = 0; i < 15; i++)
        {
            exitInstrs.Add(OpCodes.Ldloc.ToInstruction(fdpArrLocal));
            exitInstrs.Add(OpCodes.Ldc_I4.ToInstruction(i));
            exitInstrs.Add(OpCodes.Ldarg.ToInstruction(m.Parameters[7 + i]));
            exitInstrs.Add(OpCodes.Ldobj.ToInstruction(fdpTypeRef));
            exitInstrs.Add(OpCodes.Stelem.ToInstruction(fdpTypeRef));
        }

        // FireCalculateNormalDamageExit(arg0..arg5, *arg6, fdpArr, retLocal)
        for (int i = 0; i < 6; i++)
            exitInstrs.Add(OpCodes.Ldarg.ToInstruction(m.Parameters[i]));
        exitInstrs.Add(OpCodes.Ldarg.ToInstruction(m.Parameters[6]));
        exitInstrs.Add(OpCodes.Ldind_I4.ToInstruction());
        exitInstrs.Add(OpCodes.Ldloc.ToInstruction(fdpArrLocal));
        exitInstrs.Add(OpCodes.Ldloc.ToInstruction(retLocal));
        exitInstrs.Add(OpCodes.Call.ToInstruction(hook));
        exitInstrs.Add(OpCodes.Ldloc.ToInstruction(retLocal));
        exitInstrs.Add(OpCodes.Ret.ToInstruction());

        // Redirect every existing Ret to jump to epilogue.
        for (int i = 0; i < body.Instructions.Count; i++)
        {
            if (body.Instructions[i].OpCode == OpCodes.Ret)
            {
                body.Instructions[i].OpCode = OpCodes.Br;
                body.Instructions[i].Operand = epilogue;
            }
        }

        foreach (var ins in exitInstrs)
            body.Instructions.Add(ins);

        body.OptimizeMacros();
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    private static void WeaveEntry(MethodDef m, IList<Instruction> prefix)
    {
        var body = m.Body;
        body.SimplifyBranches();
        for (int i = 0; i < prefix.Count; i++)
            body.Instructions.Insert(i, prefix[i]);
        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    private static void WeaveExitVoid(MethodDef m, IList<Instruction> suffix)
    {
        var body = m.Body;
        body.SimplifyBranches();
        var epilogue = suffix[0];

        for (int i = 0; i < body.Instructions.Count; i++)
        {
            if (body.Instructions[i].OpCode == OpCodes.Ret)
            {
                body.Instructions[i].OpCode = OpCodes.Br;
                body.Instructions[i].Operand = epilogue;
            }
        }
        foreach (var ins in suffix)
            body.Instructions.Add(ins);
        body.Instructions.Add(OpCodes.Ret.ToInstruction());

        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    private static void WeaveExitBool(ModuleDefMD mod, MethodDef m, IList<Instruction> hookCalls)
    {
        var body = m.Body;
        body.SimplifyBranches();
        var retLocal = new Local(mod.CorLibTypes.Boolean);
        body.Variables.Add(retLocal);
        var epilogue = OpCodes.Stloc.ToInstruction(retLocal);

        for (int i = 0; i < body.Instructions.Count; i++)
        {
            if (body.Instructions[i].OpCode == OpCodes.Ret)
            {
                body.Instructions[i].OpCode = OpCodes.Br;
                body.Instructions[i].Operand = epilogue;
            }
        }
        body.Instructions.Add(epilogue);
        // A failed summon setup did not copy attributes and must not create a
        // misleading owner link in the log.
        var returnValue = OpCodes.Ldloc.ToInstruction(retLocal);
        body.Instructions.Add(OpCodes.Ldloc.ToInstruction(retLocal));
        body.Instructions.Add(OpCodes.Brfalse.ToInstruction(returnValue));
        foreach (var ins in hookCalls)
            body.Instructions.Add(ins);
        body.Instructions.Add(returnValue);
        body.Instructions.Add(OpCodes.Ret.ToInstruction());

        body.OptimizeBranches();
        body.UpdateInstructionOffsets();
    }

    private static void TryWeaveEntryThis(ModuleDefMD mod, string typeName, string methodName, int paramCount, IMethod hook, WeaveReport report)
    {
        var m = FindMethod(mod, typeName, methodName, paramCount);
        if (m == null || !m.HasBody) { report.SkippedOptional.Add($"{typeName}.{methodName}"); return; }
        WeaveEntry(m, new[] { OpCodes.Ldarg_0.ToInstruction(), OpCodes.Call.ToInstruction(hook) });
        report.WovenHooks.Add($"{typeName}.{methodName}");
    }

    private static void TryWeaveExitThis(ModuleDefMD mod, string typeName, string methodName, int paramCount, IMethod hook, WeaveReport report)
    {
        var m = FindMethod(mod, typeName, methodName, paramCount);
        if (m == null || !m.HasBody) { report.SkippedOptional.Add($"{typeName}.{methodName}"); return; }
        if (m.ReturnType.ElementType != ElementType.Void) { report.SkippedOptional.Add($"{typeName}.{methodName}(non-void)"); return; }
        WeaveExitVoid(m, new[] { OpCodes.Ldarg_0.ToInstruction(), OpCodes.Call.ToInstruction(hook) });
        report.WovenHooks.Add($"{typeName}.{methodName}");
    }

    private static void TryWeaveExitVoidWithTwoArgs(ModuleDefMD mod, string typeName, string methodName, int paramCount, IMethod hook, WeaveReport report)
    {
        var m = FindMethod(mod, typeName, methodName, paramCount);
        if (m == null || !m.HasBody || m.ReturnType.ElementType != ElementType.Void)
        { report.SkippedOptional.Add($"{typeName}.{methodName}"); return; }
        WeaveExitVoid(m, new[]
        {
            OpCodes.Ldarg_0.ToInstruction(),
            OpCodes.Ldarg_1.ToInstruction(),
            OpCodes.Call.ToInstruction(hook)
        });
        report.WovenHooks.Add($"{typeName}.{methodName}");
    }

    private static void TryWeaveBuffExcute(ModuleDefMD mod, IMethod hook, WeaveReport report)
    {
        var m = FindMethod(mod, "BuffEntity", "BuffExcute", 2);
        if (m == null || !m.HasBody || m.ReturnType.ElementType != ElementType.Void)
        { report.SkippedOptional.Add("BuffEntity.BuffExcute"); return; }
        WeaveExitVoid(m, new[]
        {
            OpCodes.Ldarg_0.ToInstruction(),
            OpCodes.Ldarg_1.ToInstruction(),
            OpCodes.Ldarg_2.ToInstruction(),
            OpCodes.Call.ToInstruction(hook)
        });
        report.WovenHooks.Add("BuffEntity.BuffExcute");
    }

    private static void TryWeaveBuffEnd(ModuleDefMD mod, IMethod hook, WeaveReport report)
    {
        var m = FindMethod(mod, "BuffEntity", "BuffEnd", 1);
        if (m == null || !m.HasBody) { report.SkippedOptional.Add("BuffEntity.BuffEnd"); return; }
        WeaveEntry(m, new[]
        {
            OpCodes.Ldarg_0.ToInstruction(),
            OpCodes.Ldarg_1.ToInstruction(),
            OpCodes.Call.ToInstruction(hook)
        });
        report.WovenHooks.Add("BuffEntity.BuffEnd");
    }

    private static void TryWeaveSummonAttr(ModuleDefMD mod, string methodName, bool isSnapshot, IMethod hook, WeaveReport report)
    {
        var m = FindMethod(mod, "MonsterAdventureActor", methodName, 2);
        if (m == null || !m.HasBody || m.ReturnType.ElementType != ElementType.Boolean)
        { report.SkippedOptional.Add($"MonsterAdventureActor.{methodName}"); return; }
        WeaveExitBool(mod, m, new[]
        {
            OpCodes.Ldarg_0.ToInstruction(),
            OpCodes.Ldarg_1.ToInstruction(),
            (isSnapshot ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0).ToInstruction(),
            OpCodes.Call.ToInstruction(hook)
        });
        report.WovenHooks.Add($"MonsterAdventureActor.{methodName}");
    }

    private static void TryWeaveHitBox(ModuleDefMD mod, string methodName, int paramCount, IMethod hook, int[] paramIndices, WeaveReport report)
    {
        var m = FindMethod(mod, "HitBox", methodName, paramCount,
            sig => sig.Params.Count >= 3 && sig.Params[0].TypeName == "FP");
        if (m == null || !m.HasBody)
        {
            report.SkippedOptional.Add($"HitBox.{methodName}");
            return;
        }
        var prefix = new List<Instruction>();
        foreach (int idx in paramIndices)
        {
            if (idx >= m.Parameters.Count)
            {
                report.SkippedOptional.Add($"HitBox.{methodName}(param)");
                return;
            }
            prefix.Add(OpCodes.Ldarg.ToInstruction(m.Parameters[idx]));
        }
        prefix.Add(OpCodes.Call.ToInstruction(hook));
        WeaveEntry(m, prefix);
        report.WovenHooks.Add($"HitBox.{methodName}");
    }

    private static MethodDef RequireMethod(ModuleDefMD mod, string typeName, string methodName, int paramCount, Func<MethodSig, bool> pred = null)
    {
        var m = FindMethod(mod, typeName, methodName, paramCount, pred);
        if (m == null || !m.HasBody)
            throw new InvalidOperationException($"CombatLoggerWeaver: required hook target not found: {typeName}.{methodName}({paramCount} params)");
        return m;
    }

    private static MethodDef FindMethod(ModuleDefMD mod, string typeName, string methodName, int paramCount, Func<MethodSig, bool> pred = null)
    {
        var type = mod.GetTypes().FirstOrDefault(t => t.FullName == typeName || t.Name == typeName);
        if (type == null) return null;
        return type.Methods.FirstOrDefault(m =>
            m.Name == methodName &&
            m.MethodSig != null &&
            m.MethodSig.Params.Count == paramCount &&
            (pred == null || pred(m.MethodSig)));
    }
}

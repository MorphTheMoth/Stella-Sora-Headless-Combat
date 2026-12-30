using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Collections;
using System.Reflection;
using Newtonsoft.Json.Linq;
using StellaSoraHeadless.Host;
using TrueSync;
using Xunit;

namespace StellaSoraHeadless.Tests;

[Collection("HotfixRuntime")]
public sealed class CombatBuffSnapshotTests
{
    private sealed class Actor { public int dataID = 139; public Attr attributeList = new(); public BuffCom buffComponent = new(); public Effects effectManage = new(); }
    private sealed class Attr { public bool isBelongToPlayer = true; public Stat[] entries = new Stat[98]; }
    private sealed class Stat { public FDP origin; public FDP baseAmend; public FDP percentAmend; }
    private sealed class BuffCom { public Actor OwnerActor { get; set; } public List<Buff> BuffList { get; } = new(); }
    private sealed class Config { public int id_ = 1001; public int effectTypeFirstSubtype_; public int effectTypeSecondSubtype_; }
    private sealed class Buff
    {
        public Config buffConfig = new();
        public int buffNum = 2;
        public FP configBuffTime = (FP)10;
        public FP buffLeftTime = (FP)4;
        public BuffCom _buffCom;
    }
    private sealed class Effects { public Dictionary<int, Effect> effectsDict = new(); public List<Effect> _timeTriggerEffects = new(); }
    private sealed class Effect
    {
        public int id = 8;
        public int sourceType = 3;
        public int _effectType = 12;
        public bool removed;
        public Config effectConfig = new();
        public Config effectValueConfig = new();
        public long Damage = 17;
        public Actor _owner;
        public Stack<EffectBase> _effectStack = new();
    }
    private sealed class EffectBase { public Effect _effect; }
    private sealed class Weapon { public Actor owner; }
    private sealed class SummonInfo { public Actor _actor; }
    private sealed class SummonCfg { public bool useSummonHit; }

    [Fact]
    public void HitContainsActualBuffsAndBuffEventsHaveTheOwner()
    {
        string path = Path.GetTempFileName();
        try
        {
            var actor = new Actor();
            actor.buffComponent.OwnerActor = actor;
            var buff = new Buff { _buffCom = actor.buffComponent };
            actor.buffComponent.BuffList.Add(buff);
            var effect = new Effect { _owner = actor };
            effect._effectStack.Push(new EffectBase { _effect = effect });
            actor.effectManage.effectsDict.Add(effect.id, effect);
            actor.effectManage.effectsDict.Add(9, new Effect()); // registered but dormant
            actor.effectManage._timeTriggerEffects.Add(effect);
            using (var writer = new CombatLogWriter(path, null))
            {
                writer.Attach();
                CombatLogHooks.FireBuffExcuteExit(buff, 0, actor);
                CombatLogHooks.FireCalculateNormalDamageExit(actor, null, null, 0, false, false, 0, null, 20);
            }
            var rows = File.ReadLines(path).Where(s => s.StartsWith("{")).Select(JObject.Parse).ToArray();
            var buffEvent = rows.Single(x => (string)x["Type"] == "Buff");
            Assert.Equal("p:139", (string)buffEvent["Owner"]);
            var hit = rows.Single(x => (string)x["Type"] == "Hit");
            Assert.Equal(1, (int)hit["AttackerBuffs"]["buffCount"]);
            var snapshot = hit["AttackerBuffs"]["buffs"][0];
            Assert.Equal(1001, (int)snapshot["configId"]);
            Assert.Equal(2, (int)snapshot["stacks"]);
            Assert.Equal(10, (double)snapshot["totalTime"]);
            Assert.Equal(4, (double)snapshot["leftTime"]);
            Assert.Equal(2, (int)hit["AttackerEffects"]["liveCount"]);
            var effectRows = (JArray)hit["AttackerEffects"]["effects"];
            Assert.Single(effectRows);
            Assert.Equal(1001, (int)effectRows[0]["configId"]);
            Assert.Equal(17, (long)effectRows[0]["damage"]);
            Assert.Equal("p:139", (string)effectRows[0]["owner"]);
            Assert.Single((JArray)hit["AttackerEffects"]["timeTriggerEffects"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WeaponSnapshotRetainsRemovedEffectsAndExcludesLaterEffects()
    {
        string path = Path.GetTempFileName();
        try
        {
            var actor = new Actor();
            var first = new Effect { id = 1, _owner = actor };
            first._effectStack.Push(new EffectBase { _effect = first });
            actor.effectManage.effectsDict.Add(first.id, first);
            var weapon = new Weapon { owner = actor };
            using var writer = new CombatLogWriter(path, null);
            writer.Attach();
            CombatLogHooks.FireWeaponSetupExit(weapon);
            actor.effectManage.effectsDict.Clear();
            var later = new Effect { id = 2, _owner = actor };
            later.effectConfig.id_ = 2002;
            later._effectStack.Push(new EffectBase { _effect = later });
            actor.effectManage.effectsDict.Add(later.id, later);

            var field = typeof(CombatLogWriter).GetField("_weaponEffects", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var capture = ((IDictionary)field.GetValue(writer)!)[weapon];
            var method = typeof(CombatLogWriter).GetMethod("BuildCapturedEffectSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var result = (JObject)method.Invoke(writer, new[] { capture })!;
            var rows = (JArray)result["effects"]!;
            Assert.Single(rows);
            Assert.Equal(1001, (int)rows[0]["configId"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SummonUsesThePlayersSavedEffectsAndAttributes()
    {
        string path = Path.GetTempFileName();
        try
        {
            var player = new Actor();
            var summon = new Actor();
            player.attributeList.entries[1] = new Stat { origin = (FDP)10, baseAmend = (FDP)2, percentAmend = FDP.FromDouble(0.5) };
            var effect = new Effect { _owner = player };
            effect.effectValueConfig.effectTypeFirstSubtype_ = 1;
            effect.effectValueConfig.effectTypeSecondSubtype_ = 2;
            effect._effectStack.Push(new EffectBase { _effect = effect });
            player.effectManage.effectsDict.Add(effect.id, effect);
            using (var writer = new CombatLogWriter(path, null))
            {
                writer.Attach();
                CombatLogHooks.FireSavePlayerSnapshotExit(player);
                player.effectManage.effectsDict.Clear();
                CombatLogHooks.FireSetPlayerSummonAttrExit(summon, player, true);
                CombatLogHooks.FireCalculateNormalDamageExit(summon, null, null, 0, false, false, 0, null, 1);
            }
            var hit = File.ReadLines(path).Where(s => s.StartsWith("{")).Select(JObject.Parse).Single();
            Assert.Equal(2, (int)hit["SummonAttrType"]);
            var inherited = hit["AttackerEffects"]["effects"][0];
            Assert.True((bool)inherited["fromOwnerSnapshot"]);
            Assert.Equal(12, (double)inherited["baseStatOnSnapshot"]);
            Assert.Equal(0.5, (double)inherited["pctStatOnSnapshot"]);
            Assert.Equal(2, (int)inherited["parameterType"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SummonsWithTheSameDisplayIdKeepTheirOwnInheritanceAndConfiguration()
    {
        string path = Path.GetTempFileName();
        try
        {
            var player = new Actor();
            var first = new Actor();
            var second = new Actor();
            var effect = new Effect { _owner = player };
            effect._effectStack.Push(new EffectBase { _effect = effect });
            player.effectManage.effectsDict.Add(effect.id, effect);
            using (var writer = new CombatLogWriter(path, null))
            {
                writer.Attach();
                CombatLogHooks.FireSavePlayerSnapshotExit(player);
                CombatLogHooks.FireParseSummonCfgExit(new SummonInfo { _actor = first }, new SummonCfg { useSummonHit = true });
                CombatLogHooks.FireSetPlayerSummonAttrExit(first, player, true);
                player.effectManage.effectsDict.Clear();
                CombatLogHooks.FireSetPlayerSummonAttrExit(second, player, false);
                CombatLogHooks.FireCalculateNormalDamageExit(first, null, null, 0, false, false, 0, null, 1);
                CombatLogHooks.FireCalculateNormalDamageExit(second, null, null, 0, false, false, 0, null, 1);
            }
            var hits = File.ReadLines(path).Where(s => s.StartsWith("{")).Select(JObject.Parse).ToArray();
            Assert.Equal(2, (int)hits[0]["SummonAttrType"]);
            Assert.True((bool)hits[0]["UseSummonHit"]);
            Assert.Single((JArray)hits[0]["AttackerEffects"]["effects"]);
            Assert.Equal(1, (int)hits[1]["SummonAttrType"]);
            Assert.False((bool)hits[1]["UseSummonHit"]);
            Assert.Empty((JArray)hits[1]["AttackerEffects"]["effects"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PerHitAttributeFixSurvivesItsPoppedStackOnlyForTheExecutingEffectAndHit()
    {
        string path = Path.GetTempFileName();
        try
        {
            var attacker = new Actor();
            var defender = new Actor();
            var applied = new Effect { _owner = attacker };
            var dormant = new Effect { _owner = defender };
            attacker.effectManage.effectsDict.Add(applied.id, applied);
            defender.effectManage.effectsDict.Add(dormant.id, dormant);
            using (var writer = new CombatLogWriter(path, null))
            {
                writer.Attach();
                CombatLogHooks.FireHittedAttriFixEntry(new EffectBase { _effect = applied });
                CombatLogHooks.FireCalculateNormalDamageExit(attacker, defender, null, 0, false, false, 0, null, 1);
                CombatLogHooks.FireCalculateNormalDamageExit(attacker, defender, null, 0, false, false, 0, null, 1);
            }
            var hits = File.ReadLines(path).Where(s => s.StartsWith("{")).Select(JObject.Parse).ToArray();
            Assert.Single((JArray)hits[0]["AttackerEffects"]["effects"]);
            Assert.Equal(1001, (int)hits[0]["AttackerEffects"]["effects"][0]["configId"]);
            Assert.Empty((JArray)hits[0]["DefenderEffects"]["effects"]);
            Assert.Empty((JArray)hits[1]["AttackerEffects"]["effects"]);
        }
        finally { File.Delete(path); }
    }
}

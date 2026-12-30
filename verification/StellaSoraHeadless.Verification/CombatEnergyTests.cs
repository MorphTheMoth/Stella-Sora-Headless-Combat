using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using StellaSoraHeadless.Host;
using TrueSync;
using Xunit;

namespace StellaSoraHeadless.Tests;

[Collection("HotfixRuntime")]
public sealed class CombatEnergyTests
{
    private sealed class Controller { public List<int> _alreadyAddedEnergy = new(); }
    private sealed class Pool { public FP curEnergy; public FP maxEnergy; }
    private sealed class SkillCd
    {
        public Pool Pool = new();
        public Pool GetSkillEnergyInfo(int id) => id == 10 ? Pool : null;
    }
    private sealed class Actor { public SkillCd playerSkillCd = new(); }
    private sealed class Hit { public int skillId_ = 10; public int energyCharge_ = 20000; }

    [Fact]
    public void ReadsActualPoolDeltaAndAssociatesItWithTheMatchingHit()
    {
        string path = Path.GetTempFileName();
        try
        {
            var controller = new Controller();
            var actor = new Actor();
            var other = new Actor();
            actor.playerSkillCd.Pool.curEnergy = (FP)4;
            actor.playerSkillCd.Pool.maxEnergy = (FP)5;
            using (var writer = new CombatLogWriter(path, null))
            {
                writer.Attach();
                CombatLogHooks.FireAddEnergy(controller, 11, (FP)2, actor, 10);
                actor.playerSkillCd.Pool.curEnergy = (FP)5; // state after the game executes AddEnergy
                CombatLogHooks.FireAddEnergyExit(controller, 11, (FP)2, actor, 10);
                CombatLogHooks.FireCalculateNormalDamageExit(other, null, new Hit(), 0, false, false, 0, null, 1);
                CombatLogHooks.FireCalculateNormalDamageExit(actor, null, new Hit(), 0, false, true, 0, null, 1);
                CombatLogHooks.FireCalculateNormalDamageExit(actor, null, new Hit(), 0, false, false, 0, null, 1);
                controller._alreadyAddedEnergy.Add(11);
                CombatLogHooks.FireAddEnergy(controller, 11, (FP)2, actor, 10);
                CombatLogHooks.FireAddEnergyExit(controller, 11, (FP)2, actor, 10);
                CombatLogHooks.FireCalculateNormalDamageExit(actor, null, new Hit(), 0, false, false, 0, null, 1);
            }
            var hits = File.ReadLines(path).Where(s => s.StartsWith("{")).Select(JObject.Parse).ToArray();
            Assert.Null(hits[0]["Energy"]);
            Assert.Equal("dot", (string)hits[1]["Energy"]["reason"]);
            Assert.Equal("partial", (string)hits[2]["Energy"]["reason"]);
            Assert.Equal(1, (double)hits[2]["Energy"]["gained"]);
            Assert.Equal(5, (double)hits[2]["Energy"]["poolCur"]);
            Assert.Equal("duplicate", (string)hits[3]["Energy"]["reason"]);
            Assert.Equal(0, (double)hits[3]["Energy"]["gained"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReportsObservedPoolChangeRatherThanAssumingTheRequestedEnergyWasApplied()
    {
        string path = Path.GetTempFileName();
        try
        {
            var actor = new Actor();
            actor.playerSkillCd.Pool.curEnergy = (FP)1;
            actor.playerSkillCd.Pool.maxEnergy = (FP)10;
            using (var writer = new CombatLogWriter(path, null))
            {
                writer.Attach();
                CombatLogHooks.FireAddEnergy(new Controller(), 12, (FP)3, actor, 10);
                actor.playerSkillCd.Pool.curEnergy = (FP)2;
                CombatLogHooks.FireAddEnergyExit(null, 12, (FP)3, actor, 10);
                CombatLogHooks.FireCalculateNormalDamageExit(actor, null, new Hit(), 0, false, false, 0, null, 1);
            }
            var hit = File.ReadLines(path).Where(s => s.StartsWith("{")).Select(JObject.Parse).Single();
            Assert.Equal(1, (double)hit["Energy"]["gained"]);
            Assert.Equal(2, (double)hit["Energy"]["poolCur"]);
            Assert.Equal("partial", (string)hit["Energy"]["reason"]);
        }
        finally { File.Delete(path); }
    }
}

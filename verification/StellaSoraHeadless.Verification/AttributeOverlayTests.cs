using System.Collections.Generic;
using System;
using System.IO;
using System.Reflection;
using Newtonsoft.Json.Linq;
using StellaSoraHeadless.Host;
using TrueSync;
using Xunit;

namespace StellaSoraHeadless.Tests;

public sealed class AttributeOverlayTests
{
    private sealed class Entry { public FDP origin; public FDP baseAmend; public FDP percentAmend; public FDP absAmend; }
    private sealed class AttributeList { public Entry[] entries = new Entry[98]; }
    private sealed class Info
    {
        public AttributeList attributeList = new();
        public Dictionary<int, FDP> attributeWithElementOrDamageTypeDict = new();
    }
    private sealed class Hit { public int elementType_ = 1; public int damageType_ = 2; }
    private enum AttrType { Crit = 6, Bonus = 57 }
    private enum Element { Inherit = 0, Water = 1, Fire = 2 }
    private enum Damage { None = 0, Normal = 1, Skill = 2 }
    private enum LevelType { None }
    private sealed class MixedValue
    {
        public int attributeType1_ = 6, parameterType1_ = 1, value1_ = 1000;
        public int attributeType2_ = 57, parameterType2_ = 1, value2_ = 1200, elementType2_ = 1;
    }
    private sealed class Definition { public int id_ = 13028011, levelTypeData_, levelData_; }
    private sealed class DataController
    {
        public Definition Get(int id) => new();
        public MixedValue GetValue(int id) => new();
    }
    private sealed class CombinedInfo
    {
        private bool IsElementCombineAttr(AttrType attribute, Element element, int id) => attribute == AttrType.Bonus && element != Element.Inherit;
        private bool IsDamageTypeCombineAttr(AttrType attribute, Damage damage, int id) => false;
    }
    private static class Resolver { public static int Resolve(object actor, int id, LevelType level, int data) => id; }

    private static int Key(int attribute, int type, bool element, int mode)
        => ((element ? 1 : 0) << 24) | (attribute << 16) | (type << 8) | mode;

    [Fact]
    public void OverlayAddsOnlyMatchingElementAndDamageTypeWithoutChangingGameValues()
    {
        var info = new Info();
        info.attributeList.entries[1] = new Entry { origin = (FDP)10, baseAmend = (FDP)2 };
        info.attributeWithElementOrDamageTypeDict[Key(1, 1, true, 0)] = (FDP)3;
        info.attributeWithElementOrDamageTypeDict[Key(1, 2, false, 1)] = (FDP)4;
        info.attributeWithElementOrDamageTypeDict[Key(1, 1, true, 2)] = FDP.FromDouble(0.5);
        info.attributeWithElementOrDamageTypeDict[Key(1, 3, true, 0)] = (FDP)99;
        info.attributeWithElementOrDamageTypeDict[Key(1, 3, false, 1)] = (FDP)99;

        var method = typeof(CombatLogWriter).GetMethod("BuildStatsSnapshot", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (JObject)method.Invoke(null, new object[] { info, new Hit() })!;
        var stat = result["attrs"]![1]!;
        Assert.Equal(10, (double)stat["origin"]!);
        Assert.Equal(5, (double)stat["base"]!);
        Assert.Equal(4, (double)stat["abs"]!);
        Assert.Equal(0.5, (double)stat["pct"]!);
        Assert.Equal(2, info.attributeList.entries[1].baseAmend.AsDouble());
    }

    [Fact]
    public void AdditionalAttributesPreserveIdsAndStacksWithoutAConfigResolver()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var writer = new CombatLogWriter(path, null);
            var snapshot = typeof(CombatLogWriter).GetMethod("BuildAdditionalAttributeSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var rows = (JArray)snapshot.Invoke(writer, new object[] { new Dictionary<int, int> { [42] = 3 }, null, null, null })!;
            Assert.Equal(42, (int)rows[0]!["attrId"]!);
            Assert.Equal(3, (int)rows[0]!["stacks"]!);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MixedElementConfigKeepsGlobalSlotWithoutAddingTheMismatchedSlot()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var writer = new CombatLogWriter(path, null);
            var type = typeof(CombatLogWriter);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            type.GetField("_dataController", flags)!.SetValue(writer, new DataController());
            type.GetField("_getOnceAttribute", flags)!.SetValue(writer, typeof(DataController).GetMethod("Get"));
            type.GetField("_getOnceAttributeValue", flags)!.SetValue(writer, typeof(DataController).GetMethod("GetValue"));
            type.GetField("_resolveValueConfig", flags)!.SetValue(writer, typeof(Resolver).GetMethod("Resolve"));
            var method = type.GetMethod("BuildAdditionalAttributeSnapshot", flags)!;
            var rows = (JArray)method.Invoke(writer, new object[] {
                new Dictionary<int, int> { [13028011] = 2 }, new object(), new Hit { elementType_ = 2 }, new CombinedInfo() })!;
            Assert.Single(rows);
            Assert.Equal(1, (int)rows[0]["slotNum"]);
            Assert.Equal(6, (int)rows[0]["attrType"]);
            Assert.Equal(0.1, (double)rows[0]["value"]);
            Assert.True((bool)rows[0]["_dictEnriched"]);
        }
        finally { File.Delete(path); }
    }
}

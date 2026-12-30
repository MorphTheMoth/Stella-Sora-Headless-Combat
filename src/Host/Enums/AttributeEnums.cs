using System;
using System.Collections.Generic;
using System.Linq;

namespace StellaSoraHeadless.Host.Enums;

/// <summary>
/// Attribute IDs from the game's <c>AttrConfig.EffectTypeToAttr</c> table.
/// </summary>
public enum AttributeId
{
    None = 0,
    Atk = 1,
    Def = 2,
    Hp = 3,
    HitRate = 4,
    Evd = 5,
    CritRate = 6,
    CritResistance = 7,
    CritPower = 8,
    DefPierce = 9,
    DefIgnore = 10,
    WER = 11,
    FER = 12,
    SER = 13,
    AER = 14,
    LER = 15,
    DER = 16,
    WEE = 17,
    FEE = 18,
    SEE = 19,
    AEE = 20,
    LEE = 21,
    DEE = 22,
    WEP = 23,
    FEP = 24,
    SEP = 25,
    AEP = 26,
    LEP = 27,
    DEP = 28,
    WEI = 29,
    FEI = 30,
    SEI = 31,
    AEI = 32,
    LEI = 33,
    DEI = 34,
    WEERCD = 35,
    FEERCD = 36,
    SEERCD = 37,
    AEERCD = 38,
    LEERCD = 39,
    DEERCD = 40,
    Weight = 41,
    ToughnessMax = 42,
    ToughnessDamageAdjust = 43,
    ShieldMax = 44,
    MoveSpd = 46,
    AtkSpd = 47,
    Intensity = 48,
    GENDMG = 49,
    DMGPLUS = 50,
    FINALDMG = 51,
    FINALDMGPLUS = 52,
    GENDMGRCD = 53,
    DMGPLUSRCD = 54,
    Suppress = 55,
    NormalDmgRatio = 56,
    SkillDmgRatio = 57,
    UltraDmgRatio = 58,
    OtherDmgRatio = 59,
    RcdNormalDmgRatio = 60,
    RcdSkillDmgRatio = 61,
    RcdUltraDmgRatio = 62,
    RcdOtherDmgRatio = 63,
    MarkDmgRatio = 64,
    RcdMarkDmgRatio = 65,
    SummonDmgRatio = 66,
    RcdSummonDmgRatio = 67,
    ProjectileDmgRatio = 68,
    RcdProjectileDmgRatio = 69,
    NormalCritRate = 70,
    SkillCritRate = 71,
    UltraCritRate = 72,
    MarkCritRate = 73,
    SummonCritRate = 74,
    ProjectileCritRate = 75,
    OtherCritRate = 76,
    NormalCritPower = 77,
    SkillCritPower = 78,
    UltraCritPower = 79,
    MarkCritPower = 80,
    SummonCritPower = 81,
    ProjectileCritPower = 82,
    OtherCritPower = 83,
    EnergyMax = 84,
    SkillIntensity = 85,
    ToughnessBrokenDmg = 86,
    AddShieldStrengthen = 87,
    BeAddShieldStrengthen = 88,
    NormalSuppress = 89,
    SkillSuppress = 90,
    UltraSuppress = 91,
    MarkSuppress = 92,
    SummonSuppress = 93,
    ProjectileSuppress = 94,
    OtherSuppress = 95,
    EnvAmend = 96,
    Max = 97,
}

/// <summary>
/// Subtypes for <see cref="EmblemAttrType.EnergyAttribute"/> affixes.
/// </summary>
public enum EnergyAttributeSubtype
{
    EnergyConvRatio = 0,
    EnergyEfficiency = 1,
}

/// <summary>
/// Canonical catalog of combat attribute keys, emblem attribute metadata, and
/// live-game <c>Record</c> / data-table column name aliases.
/// </summary>
public static class GameAttributeCatalog
{
    public static IReadOnlyList<string> NumericAttrKeys { get; } = new[]
    {
        "Atk", "Hp", "Def", "MDef", "CritRate", "NormalCritRate", "SkillCritRate", "UltraCritRate",
        "MarkCritRate", "SummonCritRate", "ProjectileCritRate", "OtherCritRate",
        "CritResistance", "CritPower", "NormalCritPower", "SkillCritPower", "UltraCritPower",
        "MarkCritPower", "SummonCritPower", "ProjectileCritPower", "OtherCritPower",
        "HitRate", "Evd", "DefPierce", "DefIgnore",
        "WEP", "FEP", "SEP", "AEP", "LEP", "DEP",
        "WEI", "FEI", "SEI", "AEI", "LEI", "DEI",
        "WEE", "FEE", "SEE", "AEE", "LEE", "DEE",
        "WER", "FER", "SER", "AER", "LER", "DER",
        "WEERCD", "FEERCD", "SEERCD", "AEERCD", "LEERCD", "DEERCD",
        "AtkSpd", "MoveSpd", "ToughnessDamageAdjust", "ToughnessBrokenDmg",
        "GENDMG", "DMGPLUS", "FINALDMG", "FINALDMGPLUS",
        "GENDMGRCD", "DMGPLUSRCD", "Suppress",
        "NormalSuppress", "SkillSuppress", "UltraSuppress", "MarkSuppress",
        "SummonSuppress", "ProjectileSuppress", "OtherSuppress",
        "NormalDmgRatio", "SkillDmgRatio", "UltraDmgRatio", "OtherDmgRatio",
        "MarkDmgRatio", "SummonDmgRatio", "ProjectileDmgRatio",
        "RcdNormalDmgRatio", "RcdSkillDmgRatio", "RcdUltraDmgRatio", "RcdOtherDmgRatio",
        "RcdMarkDmgRatio", "RcdSummonDmgRatio", "RcdProjectileDmgRatio",
        "EnergyMax", "EnergyConvRatio", "EnergyEfficiency",
        "ShieldMax", "ShieldBonus", "IncomingShieldBonus"
    };

    public static IReadOnlyDictionary<AttributeId, (string Name, bool Percent)> EmblemAttributes { get; } =
        new Dictionary<AttributeId, (string Name, bool Percent)>
        {
            [AttributeId.Atk] = ("Atk", false),
            [AttributeId.Def] = ("Def", false),
            [AttributeId.Hp] = ("Hp", false),
            [AttributeId.HitRate] = ("HitRate", true),
            [AttributeId.Evd] = ("Evd", true),
            [AttributeId.CritRate] = ("CritRate", true),
            [AttributeId.CritResistance] = ("CritResistance", true),
            [AttributeId.CritPower] = ("CritPower", true),
            [AttributeId.DefPierce] = ("DefPierce", false),
            [AttributeId.DefIgnore] = ("DefIgnore", true),
            [AttributeId.WER] = ("WER", false),
            [AttributeId.FER] = ("FER", false),
            [AttributeId.SER] = ("SER", false),
            [AttributeId.AER] = ("AER", false),
            [AttributeId.LER] = ("LER", false),
            [AttributeId.DER] = ("DER", false),
            [AttributeId.WEE] = ("WEE", true),
            [AttributeId.FEE] = ("FEE", true),
            [AttributeId.SEE] = ("SEE", true),
            [AttributeId.AEE] = ("AEE", true),
            [AttributeId.LEE] = ("LEE", true),
            [AttributeId.DEE] = ("DEE", true),
            [AttributeId.WEP] = ("WEP", false),
            [AttributeId.FEP] = ("FEP", false),
            [AttributeId.SEP] = ("SEP", false),
            [AttributeId.AEP] = ("AEP", false),
            [AttributeId.LEP] = ("LEP", false),
            [AttributeId.DEP] = ("DEP", false),
            [AttributeId.WEI] = ("WEI", true),
            [AttributeId.FEI] = ("FEI", true),
            [AttributeId.SEI] = ("SEI", true),
            [AttributeId.AEI] = ("AEI", true),
            [AttributeId.LEI] = ("LEI", true),
            [AttributeId.DEI] = ("DEI", true),
            [AttributeId.WEERCD] = ("WEERCD", true),
            [AttributeId.FEERCD] = ("FEERCD", true),
            [AttributeId.SEERCD] = ("SEERCD", true),
            [AttributeId.AEERCD] = ("AEERCD", true),
            [AttributeId.LEERCD] = ("LEERCD", true),
            [AttributeId.DEERCD] = ("DEERCD", true),
            [AttributeId.ToughnessDamageAdjust] = ("ToughnessDamageAdjust", true),
            [AttributeId.ShieldMax] = ("ShieldMax", false),
            [AttributeId.MoveSpd] = ("MoveSpd", true),
            [AttributeId.AtkSpd] = ("AtkSpd", true),
            [AttributeId.GENDMG] = ("GENDMG", false),
            [AttributeId.DMGPLUS] = ("DMGPLUS", false),
            [AttributeId.FINALDMG] = ("FINALDMG", true),
            [AttributeId.FINALDMGPLUS] = ("FINALDMGPLUS", true),
            [AttributeId.GENDMGRCD] = ("GENDMGRCD", true),
            [AttributeId.DMGPLUSRCD] = ("DMGPLUSRCD", false),
            [AttributeId.Suppress] = ("Suppress", true),
            [AttributeId.NormalDmgRatio] = ("NormalDmgRatio", true),
            [AttributeId.SkillDmgRatio] = ("SkillDmgRatio", true),
            [AttributeId.UltraDmgRatio] = ("UltraDmgRatio", true),
            [AttributeId.OtherDmgRatio] = ("OtherDmgRatio", true),
            [AttributeId.RcdNormalDmgRatio] = ("RcdNormalDmgRatio", true),
            [AttributeId.RcdSkillDmgRatio] = ("RcdSkillDmgRatio", true),
            [AttributeId.RcdUltraDmgRatio] = ("RcdUltraDmgRatio", true),
            [AttributeId.RcdOtherDmgRatio] = ("RcdOtherDmgRatio", true),
            [AttributeId.MarkDmgRatio] = ("MarkDmgRatio", true),
            [AttributeId.RcdMarkDmgRatio] = ("RcdMarkDmgRatio", true),
            [AttributeId.SummonDmgRatio] = ("SummonDmgRatio", true),
            [AttributeId.RcdSummonDmgRatio] = ("RcdSummonDmgRatio", true),
            [AttributeId.ProjectileDmgRatio] = ("ProjectileDmgRatio", true),
            [AttributeId.RcdProjectileDmgRatio] = ("RcdProjectileDmgRatio", true),
            [AttributeId.NormalCritRate] = ("NormalCritRate", true),
            [AttributeId.SkillCritRate] = ("SkillCritRate", true),
            [AttributeId.UltraCritRate] = ("UltraCritRate", true),
            [AttributeId.MarkCritRate] = ("MarkCritRate", true),
            [AttributeId.SummonCritRate] = ("SummonCritRate", true),
            [AttributeId.ProjectileCritRate] = ("ProjectileCritRate", true),
            [AttributeId.OtherCritRate] = ("OtherCritRate", true),
            [AttributeId.NormalCritPower] = ("NormalCritPower", true),
            [AttributeId.SkillCritPower] = ("SkillCritPower", true),
            [AttributeId.UltraCritPower] = ("UltraCritPower", true),
            [AttributeId.MarkCritPower] = ("MarkCritPower", true),
            [AttributeId.SummonCritPower] = ("SummonCritPower", true),
            [AttributeId.ProjectileCritPower] = ("ProjectileCritPower", true),
            [AttributeId.OtherCritPower] = ("OtherCritPower", true),
            [AttributeId.EnergyMax] = ("EnergyMax", false),
            [AttributeId.ToughnessBrokenDmg] = ("ToughnessBrokenDmg", true),
            [AttributeId.AddShieldStrengthen] = ("ShieldBonus", true),
            [AttributeId.BeAddShieldStrengthen] = ("IncomingShieldBonus", true),
            [AttributeId.NormalSuppress] = ("NormalSuppress", true),
            [AttributeId.SkillSuppress] = ("SkillSuppress", true),
            [AttributeId.UltraSuppress] = ("UltraSuppress", true),
            [AttributeId.MarkSuppress] = ("MarkSuppress", true),
            [AttributeId.SummonSuppress] = ("SummonSuppress", true),
            [AttributeId.ProjectileSuppress] = ("ProjectileSuppress", true),
            [AttributeId.OtherSuppress] = ("OtherSuppress", true),
        };

    // Data tables and live-game Record JSON use uppercase shorthand keys for damage-ratio attributes.
    private static readonly Dictionary<string, string> RecordAttrAliases = new(StringComparer.Ordinal)
    {
        ["NormalDmgRatio"] = "NORMALDMG",
        ["SkillDmgRatio"] = "SKILLDMG",
        ["UltraDmgRatio"] = "ULTRADMG",
        ["MarkDmgRatio"] = "MARKDMG",
        ["SummonDmgRatio"] = "SUMMONDMG",
        ["ProjectileDmgRatio"] = "PROJECTILEDMG",
        ["OtherDmgRatio"] = "OTHERDMG",
        ["RcdNormalDmgRatio"] = "RCDNORMALDMG",
        ["RcdSkillDmgRatio"] = "RCDSKILLDMG",
        ["RcdUltraDmgRatio"] = "RCDULTRADMG",
        ["RcdMarkDmgRatio"] = "RCDMARKDMG",
        ["RcdSummonDmgRatio"] = "RCDSUMMONDMG",
        ["RcdProjectileDmgRatio"] = "RCDPROJECTILEDMG",
        ["RcdOtherDmgRatio"] = "RCDOTHERDMG",
    };

    private static readonly Dictionary<string, string> ReverseRecordAttrAliases =
        RecordAttrAliases.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);

    public static string ToRecordAttrKey(string internalKey)
        => RecordAttrAliases.TryGetValue(internalKey, out var alias) ? alias : internalKey;

    public static string FromRecordAttrKey(string recordKey)
        => ReverseRecordAttrAliases.TryGetValue(recordKey, out var canonical) ? canonical : recordKey;

    public static bool TryGetEmblemAttribute(int subtype, out (string Name, bool Percent) attr)
        => EmblemAttributes.TryGetValue((AttributeId)subtype, out attr);

    public static bool TryGetEnergyAttribute(int subtype, out (string Name, bool Percent) attr)
    {
        switch ((EnergyAttributeSubtype)subtype)
        {
            case EnergyAttributeSubtype.EnergyConvRatio:
                attr = ("EnergyConvRatio", true);
                return true;
            case EnergyAttributeSubtype.EnergyEfficiency:
                attr = ("EnergyEfficiency", true);
                return true;
            default:
                attr = default;
                return false;
        }
    }
}

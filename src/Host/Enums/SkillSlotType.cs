namespace StellaSoraHeadless.Host.Enums;

/// <summary>
/// Character skill slot identifiers used in build definitions and live <c>Record</c> JSON.
/// </summary>
public enum SkillSlotType
{
    None = 0,
    Normal = 1,
    Main = 2,
    Support = 3,
    Ultimate = 4,
    NormalRecord = 5,
}

/// <summary>
/// Ordering constants for skill slot arrays.
/// </summary>
public static class SkillSlotOrder
{
    /// <summary>
    /// Live <c>Record</c> JSON order: <c>[slotType(5,2,3,4), recordLv, effectiveLv, maxLv]</c>.
    /// </summary>
    public static readonly SkillSlotType[] RecordSlots =
    {
        SkillSlotType.NormalRecord,
        SkillSlotType.Main,
        SkillSlotType.Support,
        SkillSlotType.Ultimate,
    };
}

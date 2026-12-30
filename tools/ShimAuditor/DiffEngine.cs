using System;
using System.Collections.Generic;
using System.Linq;

namespace ShimAuditor;

public static class DiffEngine
{
    public static DiffReport ComputeHotfixDiff(AuditReport oldReport, AuditReport newReport)
    {
        var diff = new DiffReport
        {
            OldHotfixPath = oldReport.Hotfix.SourcePath,
            NewHotfixPath = newReport.Hotfix.SourcePath,
            OldMd5 = oldReport.Hotfix.Md5,
            NewMd5 = newReport.Hotfix.Md5,
            TypeDefDelta = newReport.Hotfix.TypeDefCount - oldReport.Hotfix.TypeDefCount,
            MethodBodyDelta = newReport.Hotfix.UniqueMethodBodyCount - oldReport.Hotfix.UniqueMethodBodyCount
        };

        var oldAsms = new HashSet<string>(oldReport.AssemblyRefNames, StringComparer.Ordinal);
        var newAsms = new HashSet<string>(newReport.AssemblyRefNames, StringComparer.Ordinal);
        diff.AddedAssemblyRefs = newAsms.Except(oldAsms, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        diff.RemovedAssemblyRefs = oldAsms.Except(newAsms, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

        var oldTypes = new HashSet<string>(oldReport.TypeRefKeys, StringComparer.Ordinal);
        var newTypes = new HashSet<string>(newReport.TypeRefKeys, StringComparer.Ordinal);
        diff.AddedTypeRefs = newTypes.Except(oldTypes, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        diff.RemovedTypeRefs = oldTypes.Except(newTypes, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

        var oldMrs = new HashSet<string>(oldReport.DirectMemberRefKeys, StringComparer.Ordinal);
        var newMrs = new HashSet<string>(newReport.DirectMemberRefKeys, StringComparer.Ordinal);
        diff.AddedDirectMemberRefs = newMrs.Except(oldMrs, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        diff.RemovedDirectMemberRefs = oldMrs.Except(newMrs, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

        static string MemberKey(MemberCatalogEntry m) => $"{m.Assembly}|{m.SignatureKey}";
        var oldBlocking = new HashSet<string>(
            oldReport.Members.Where(m => m.Risk is RiskLevel.Critical or RiskLevel.High or RiskLevel.Medium).Select(MemberKey),
            StringComparer.Ordinal);
        diff.NewBlockingCalls = newReport.Members
            .Where(m => m.Risk is RiskLevel.Critical or RiskLevel.High or RiskLevel.Medium && !oldBlocking.Contains(MemberKey(m)))
            .Select(m => $"[{m.Risk}/{m.Status}] {m.Assembly} {m.SignatureKey}")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var oldChars = new HashSet<int>(oldReport.CharacterRoster.Select(c => c.CharId));
        var addedChars = newReport.CharacterRoster.Where(c => !oldChars.Contains(c.CharId)).OrderBy(c => c.CharId).ToList();
        diff.AddedCharacters = addedChars.Select(c => c.CharId.ToString()).ToList();
        diff.CharacterStatuses = addedChars.Select(c => new CharacterDiffEntry
        {
            CharId = c.CharId,
            Status = c.Status,
            BlockingCalls = new List<string>(c.BlockingCalls)
        }).ToList();

        var oldContracts = oldReport.ContractsAndData.HostContracts
            .Where(c => c.Passed)
            .Select(c => $"{c.Owner}:{c.TargetType}.{c.Member}")
            .ToHashSet(StringComparer.Ordinal);
        diff.ContractRegressions = newReport.ContractsAndData.HostContracts
            .Where(c => !c.Passed && oldContracts.Contains($"{c.Owner}:{c.TargetType}.{c.Member}"))
            .Select(c => $"{c.Owner}:{c.TargetType}.{c.Member} ({c.Detail})")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var oldEnums = oldReport.ContractsAndData.EnumDiffs
            .Select(e => $"{e.HostEnumName}:{e.Kind}:{e.Name}:{e.HotfixValue}")
            .ToHashSet(StringComparer.Ordinal);
        diff.NewEnumDiffs = newReport.ContractsAndData.EnumDiffs
            .Where(e => !oldEnums.Contains($"{e.HostEnumName}:{e.Kind}:{e.Name}:{e.HotfixValue}"))
            .Select(e => $"{e.HotfixEnumName}.{e.Name} ({e.Kind}, hotfix={e.HotfixValue ?? "-"}, host={e.HostValue ?? "-"})")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var oldAttrs = new HashSet<string>(oldReport.ContractsAndData.UnmappedCharAttributeFields, StringComparer.Ordinal);
        diff.NewUnmappedCharAttributes = newReport.ContractsAndData.UnmappedCharAttributeFields
            .Where(a => !oldAttrs.Contains(a))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        return diff;
    }

    public static BaselineDelta ComputeBaselineDelta(AuditReport baseline, AuditReport current, string baselinePath)
    {
        var delta = new BaselineDelta
        {
            BaselinePath = baselinePath,
            BaselineGeneratedAt = baseline.GeneratedAtUtc.ToString("u"),
            CriticalDelta = current.Scorecard.CriticalCount - baseline.Scorecard.CriticalCount,
            HighDelta = current.Scorecard.HighCount - baseline.Scorecard.HighCount,
            MediumDelta = current.Scorecard.MediumCount - baseline.Scorecard.MediumCount,
            LowDelta = current.Scorecard.LowCount - baseline.Scorecard.LowCount,
            OkDelta = current.Scorecard.OkCount - baseline.Scorecard.OkCount
        };

        static string Key(MemberCatalogEntry m) => $"{m.Assembly}|{m.SignatureKey}";
        static bool IsBlocking(RiskLevel r) => r is RiskLevel.Critical or RiskLevel.High or RiskLevel.Medium;

        var oldMap = baseline.Members.ToDictionary(Key, m => m, StringComparer.Ordinal);
        var curMap = current.Members.ToDictionary(Key, m => m, StringComparer.Ordinal);

        foreach (var (k, cur) in curMap)
        {
            if (oldMap.TryGetValue(k, out var old))
            {
                if (IsBlocking(old.Risk) && !IsBlocking(cur.Risk))
                    delta.NewlyFixed.Add($"[{old.Status} -> {cur.Status}] {cur.Assembly} {cur.SignatureKey}");
                else if (!IsBlocking(old.Risk) && IsBlocking(cur.Risk))
                    delta.NewlyBlocked.Add($"[{old.Risk}/{old.Status} -> {cur.Risk}/{cur.Status}] {cur.Assembly} {cur.SignatureKey}");
                else if (old.Status != cur.Status)
                    delta.StatusChanged.Add($"[{old.Status} -> {cur.Status}] {cur.Assembly} {cur.SignatureKey}");
            }
            else if (IsBlocking(cur.Risk))
            {
                delta.NewlyBlocked.Add($"[NEW {cur.Risk}/{cur.Status}] {cur.Assembly} {cur.SignatureKey}");
            }
        }

        delta.NewlyFixed.Sort(StringComparer.Ordinal);
        delta.NewlyBlocked.Sort(StringComparer.Ordinal);
        delta.StatusChanged.Sort(StringComparer.Ordinal);
        return delta;
    }
}

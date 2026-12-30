using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TrueSync;

namespace StellaSoraHeadless.Host;

public enum ReplaySourceMode
{
    InputEvents,
    SkillCasts
}

public enum ReplayMoveMode
{
    Auto,
    Still,
    Strafe
}

public enum ReplayActionKey
{
    A = 1, // Dodge
    B = 2, // Main / Assist Skill
    C = 3, // Rush / Special
    D = 4  // Ultimate
}

public sealed record ScheduledAction(
    double TargetTime,
    int ActorId,
    bool IsAssist,
    ReplayActionKey Key,
    double HoldDuration,
    bool SendHoldEvent,
    byte ReleaseState,
    int ExpectedSkillId,
    bool IsDynamicRebind);

public sealed record MoveTransition(double Time, bool Moving);

public sealed class SkillSlotInfo
{
    public int NormalAtkId { get; init; }
    public int DodgeId { get; init; }
    public int SkillId { get; init; }
    public int SpecialSkillId { get; init; }
    public int UltimateId { get; init; }
    public int AssistSkillId { get; init; }
    public int AssistUltimateId { get; init; }
}

public sealed class ReplayScript
{
    public ReplaySourceMode SourceMode { get; init; }
    public List<ScheduledAction> Actions { get; } = new();
    public List<MoveTransition> MoveTransitions { get; } = new();
    public double? InferredUltTimelineDelay { get; set; }
    public bool SuggestsFullTimeline { get; set; }
    public bool? SuggestsWraithMelee { get; set; }
    public int MainCharId { get; set; }
    public int RawEventCount { get; set; }
    public int WarmupFilteredCount { get; set; }
    public int UnmappedSkillCastsFilteredCount { get; set; }
    public string SourcePath { get; init; } = "";
}

public sealed class ReplayTelemetry
{
    public ReplaySourceMode SourceMode { get; init; }
    public ReplayMoveMode MoveMode { get; init; }
    public int TotalScheduled { get; set; }
    public int Executed { get; set; }
    public int AutoSatisfied { get; set; }
    public int Dropped { get; set; }
    public Dictionary<string, int> DropReasons { get; } = new(StringComparer.Ordinal);
    public double SumLagSec { get; set; }
    public double MaxLagSec { get; set; }
    public int MoveTransitionsApplied { get; set; }

    public double MeanLagSec => Executed > 0 ? SumLagSec / Executed : 0.0;

    public void RecordDrop(string reason)
    {
        Dropped++;
        reason = string.IsNullOrEmpty(reason) ? "unknown" : reason;
        DropReasons[reason] = DropReasons.GetValueOrDefault(reason) + 1;
    }

    public string FormatSummary()
    {
        string drops = DropReasons.Count == 0
            ? "none"
            : string.Join(",", DropReasons.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}:{kv.Value}"));
        return $"Replay [{SourceMode}, move={MoveMode}]: executed={Executed}/{TotalScheduled} " +
               $"autoSatisfied={AutoSatisfied} dropped={Dropped} ({drops}) " +
               $"lagMean={MeanLagSec:F3}s lagMax={MaxLagSec:F3}s moveTransitions={MoveTransitionsApplied}";
    }
}

public static class LogInputReplayParser
{
    private const double PreFightDropThreshold = -0.25;
    private const double WarmupBurstWindowSec = 0.05;
    private const double RushFoldWindowSec = 0.80;

    // Assist-side dynamic BindSkillIdToButton rebinds (e.g. Snowish Laru (158) transforms
    // her support skill into a held/looping B skill once the transform state begins).
    private static readonly Dictionary<int, ReplayActionKey> AssistDynamicRebinds = new()
    {
        [15834001] = ReplayActionKey.B, // Snowish Laru transformed support skill
    };

    // First ult-hit delay observed in NoTL mode for characters that appear in replay logs.
    // Used only as a hint to recover whether the recording was made with ult timelines enabled.
    private static readonly Dictionary<int, double> ExpectedNoTlUltHitDelay = new()
    {
        [107] = 1.17,
        [110] = 2.06,
        [113] = 0.10,
        [121] = 0.80,
        [123] = 0.43,
        [125] = 0.47,
        [130] = 0.47,
        [133] = 0.43,
        [135] = 2.00,
        [139] = 0.23,
        [142] = 2.53,
        [145] = 0.70,
        [158] = 2.13,
        [160] = 1.33,
    };

    // Verified Hotfix 2.3.0 dynamic BindSkillIdToButton rebinds for the main actor.
    private static readonly Dictionary<int, ReplayActionKey> MainDynamicRebinds = new()
    {
        // Main A (Dodge)
        [12520002] = ReplayActionKey.A, // Freesia P13
        [14031001] = ReplayActionKey.A, // Sparkla transformed
        // Main B (Skill 1)
        [12131001] = ReplayActionKey.B,
        [13231001] = ReplayActionKey.B,
        [13231002] = ReplayActionKey.B,
        [13231003] = ReplayActionKey.B,
        [13931001] = ReplayActionKey.B, // Allie P3
        [13931002] = ReplayActionKey.B, // Allie P1
        [14031004] = ReplayActionKey.B, // Sparkla
        [14031012] = ReplayActionKey.B, // Sparkla
        [14031022] = ReplayActionKey.B, // Sparkla
        [14431001] = ReplayActionKey.B, // Chitose
        [15834001] = ReplayActionKey.B, // Snowish Laru
        [16031000] = ReplayActionKey.B, // Suntide Willow (BubbleGun)
        [16031001] = ReplayActionKey.B, // Suntide Willow
        [16031002] = ReplayActionKey.B, // Suntide Willow
        [16231002] = ReplayActionKey.B,
        // Main C (Rush / Special)
        [14031002] = ReplayActionKey.C, // Sparkla
        // Main D (Ultimate)
        [13940001] = ReplayActionKey.D, // Allie stage 2 free ult
        [13244100] = ReplayActionKey.D, // Minova
    };

    private sealed record RawStreamEvent(int Index, string Type, double RawTimeSec, JObject Json);
    private sealed record NormalizedEvent(int Index, string Type, double CombatTimeSec, double RawTimeSec, bool BeforeFirstHit, JObject Json);
    private sealed record PendingPress(double PressTime, bool SawHold);

    public static bool TryParseReplayMoveMode(string value, out ReplayMoveMode mode)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            mode = ReplayMoveMode.Auto;
            return true;
        }
        switch (value.Trim().ToLowerInvariant())
        {
            case "auto":
                mode = ReplayMoveMode.Auto;
                return true;
            case "still":
            case "stand":
            case "idle":
                mode = ReplayMoveMode.Still;
                return true;
            case "strafe":
            case "move":
            case "moving":
                mode = ReplayMoveMode.Strafe;
                return true;
            default:
                mode = ReplayMoveMode.Auto;
                return false;
        }
    }

    public static ReplayScript Load(string path, Assembly hotfixAssembly, int[] teamIds)
    {
        var slotMap = BuildSkillSlotMap(hotfixAssembly, teamIds);
        return Load(path, teamIds, slotMap);
    }

    public static ReplayScript Load(string path, int[] teamIds, IReadOnlyDictionary<int, SkillSlotInfo> slotMap)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"Replay log file not found: '{path}'.", path);

        var rawEvents = ReadRelevantEvents(path, out int[] logTeam);
        int[] effectiveTeam = (teamIds != null && teamIds.Length > 0) ? teamIds : logTeam;
        return ParseEvents(rawEvents, effectiveTeam, slotMap, path);
    }

    public static ReplayScript ParseJsonLines(IEnumerable<JObject> events, int[] teamIds, IReadOnlyDictionary<int, SkillSlotInfo> slotMap, string sourcePath = "")
    {
        var rawEvents = new List<RawStreamEvent>();
        int idx = 0;
        foreach (var ev in events)
        {
            string type = (string)ev["Type"] ?? "";
            if (type is "Reset" or "Record" or "Origin" or "Timer Start" or "Hit" or "Skill Cast" or "Input")
                rawEvents.Add(new RawStreamEvent(idx++, type, ParseLogTime((string)ev["Time"]), ev));
        }
        return ParseEvents(rawEvents, teamIds ?? Array.Empty<int>(), slotMap, sourcePath);
    }

    private static ReplayScript ParseEvents(
        List<RawStreamEvent> rawEvents,
        int[] teamIds,
        IReadOnlyDictionary<int, SkillSlotInfo> slotMap,
        string sourcePath)
    {
        var normalized = NormalizeClock(rawEvents, out int preDropped);
        bool hasInputEvents = normalized.Any(e =>
            e.Type == "Input" && ((string)e.Json["Kind"] is "Button" or "Assist"));

        var script = new ReplayScript
        {
            MainCharId = teamIds.Length > 0 ? teamIds[0] : 0,
            SourceMode = hasInputEvents ? ReplaySourceMode.InputEvents : ReplaySourceMode.SkillCasts,
            RawEventCount = rawEvents.Count,
            WarmupFilteredCount = preDropped,
            SourcePath = sourcePath
        };

        if (hasInputEvents)
            ParseInputEvents(normalized, teamIds, script);
        else
            ParseSkillCastEvents(normalized, teamIds, slotMap, script);

        InferUltTimelineHint(normalized, teamIds, slotMap, script);
        InferWraithModeHint(normalized, script);
        script.Actions.Sort((a, b) =>
        {
            int c = a.TargetTime.CompareTo(b.TargetTime);
            return c != 0 ? c : a.ActorId.CompareTo(b.ActorId);
        });
        return script;
    }

    private static List<NormalizedEvent> NormalizeClock(List<RawStreamEvent> rawEvents, out int droppedCount)
    {
        droppedCount = 0;
        var result = new List<NormalizedEvent>(rawEvents.Count);
        int tsIdx = rawEvents.FindIndex(e => e.Type == "Timer Start");
        int firstHitIdx = rawEvents.FindIndex(e => e.Type == "Hit");

        if (tsIdx >= 0)
        {
            var tsEv = rawEvents[tsIdx];
            double tTs = tsEv.RawTimeSec;
            double? tPf = tsEv.Json["PreFight"] != null ? ParseLogTime((string)tsEv.Json["PreFight"]) : null;

            double tPreLast = 0.0;
            for (int i = 0; i < tsIdx; i++)
            {
                var e = rawEvents[i];
                if (e.Type is "Reset" or "Record" or "Origin") continue;
                if (e.RawTimeSec > tPreLast) tPreLast = e.RawTimeSec;
            }

            double preBase;
            if (tPf.HasValue && tPreLast <= tPf.Value + tTs + 0.15)
                preBase = tPf.Value;
            else if (tPreLast > tTs)
                preBase = tPreLast - tTs;
            else
                preBase = 0.0;

            for (int i = 0; i < rawEvents.Count; i++)
            {
                var e = rawEvents[i];
                if (e.Type is "Reset" or "Record" or "Origin" or "Timer Start") continue;
                bool beforeFirstHit = firstHitIdx < 0 || i < firstHitIdx;
                double tCombat;
                if (i < tsIdx)
                {
                    if (preBase <= 0.0 && e.RawTimeSec <= 0.0001)
                    {
                        droppedCount++;
                        continue;
                    }
                    tCombat = e.RawTimeSec - preBase;
                    if (tCombat < PreFightDropThreshold)
                    {
                        droppedCount++;
                        continue;
                    }
                    if (tCombat < 0.0) tCombat = 0.0;
                }
                else
                {
                    tCombat = Math.Max(0.0, e.RawTimeSec);
                }
                result.Add(new NormalizedEvent(e.Index, e.Type, tCombat, e.RawTimeSec, beforeFirstHit, e.Json));
            }
            return result;
        }

        // No Timer Start (e.g. older logs such as T3LFigkM1i): drop everything before the last
        // backwards clock jump (> 0.2s) occurring prior to the first Hit.
        int cutStart = 0;
        double maxSeen = 0.0;
        int scanEnd = firstHitIdx >= 0 ? firstHitIdx : rawEvents.Count;
        for (int i = 0; i < scanEnd; i++)
        {
            var e = rawEvents[i];
            if (e.Type is "Reset" or "Record" or "Origin") continue;
            if (e.RawTimeSec < maxSeen - 0.20)
            {
                cutStart = i;
                maxSeen = e.RawTimeSec;
            }
            else if (e.RawTimeSec > maxSeen)
            {
                maxSeen = e.RawTimeSec;
            }
        }

        for (int i = 0; i < rawEvents.Count; i++)
        {
            var e = rawEvents[i];
            if (e.Type is "Reset" or "Record" or "Origin") continue;
            if (i < cutStart)
            {
                droppedCount++;
                continue;
            }
            bool beforeFirstHit = firstHitIdx < 0 || i < firstHitIdx;
            result.Add(new NormalizedEvent(e.Index, e.Type, Math.Max(0.0, e.RawTimeSec), e.RawTimeSec, beforeFirstHit, e.Json));
        }
        return result;
    }

    private static void ParseInputEvents(List<NormalizedEvent> events, int[] teamIds, ReplayScript script)
    {
        int mainCharId = teamIds.Length > 0 ? teamIds[0] : 0;
        var pendingByKey = new Dictionary<ReplayActionKey, PendingPress>();

        foreach (var e in events)
        {
            if (e.Type != "Input") continue;
            string kind = (string)e.Json["Kind"];
            if (kind == "Button")
            {
                if (!TryParseActionKey((string)e.Json["Key"], out var key)) continue;
                string state = (string)e.Json["State"] ?? "";
                if (state == "Press")
                {
                    if (pendingByKey.TryGetValue(key, out var prev))
                    {
                        script.Actions.Add(new ScheduledAction(
                            prev.PressTime, mainCharId, false, key, 0.0, prev.SawHold,
                            DefaultReleaseState(key), 0, false));
                    }
                    pendingByKey[key] = new PendingPress(e.CombatTimeSec, false);
                }
                else if (state == "Hold")
                {
                    if (pendingByKey.TryGetValue(key, out var cur))
                        pendingByKey[key] = cur with { SawHold = true };
                }
                else if (state is "Click" or "Cancel")
                {
                    if (!pendingByKey.TryGetValue(key, out var cur)) continue;
                    pendingByKey.Remove(key);
                    byte relState = state == "Click" ? (byte)2 : (byte)4;
                    double hold = Math.Max(0.0, e.CombatTimeSec - cur.PressTime);
                    script.Actions.Add(new ScheduledAction(
                        cur.PressTime, mainCharId, false, key, hold, cur.SawHold,
                        relState, 0, false));
                }
            }
            else if (kind == "Assist")
            {
                if (!TryParseActionKey((string)e.Json["Key"], out var key)) continue;
                if (key is not (ReplayActionKey.B or ReplayActionKey.D)) continue;
                int actorId = ParseActorId((string)e.Json["Actor"]);
                if (actorId <= 0) continue;
                script.Actions.Add(new ScheduledAction(
                    e.CombatTimeSec, actorId, true, key, 0.0, false, 0, 0, false));
            }
            else if (kind == "Move")
            {
                bool moving = e.Json["Moving"]?.Value<bool>() ?? false;
                if (script.MoveTransitions.Count == 0 || script.MoveTransitions[^1].Moving != moving)
                    script.MoveTransitions.Add(new MoveTransition(e.CombatTimeSec, moving));
            }
        }

        // Flush any unclosed Press at end of log.
        foreach (var kv in pendingByKey)
        {
            script.Actions.Add(new ScheduledAction(
                kv.Value.PressTime, mainCharId, false, kv.Key, 0.0, kv.Value.SawHold,
                DefaultReleaseState(kv.Key), 0, false));
        }
    }

    private static void ParseSkillCastEvents(
        List<NormalizedEvent> events,
        int[] teamIds,
        IReadOnlyDictionary<int, SkillSlotInfo> slotMap,
        ReplayScript script)
    {
        if (teamIds.Length == 0) return;
        int mainCharId = teamIds[0];
        var assistIds = new HashSet<int>(teamIds.Skip(1));

        // 1. Detect SpawnSkillInstance preload warmup bursts before the first Hit.
        var castEvents = events.Where(e => e.Type == "Skill Cast").ToList();
        var warmupIndices = DetectWarmupCastIndices(castEvents, slotMap);
        script.WarmupFilteredCount += warmupIndices.Count;

        // 2. Build static SkillId -> (ActorId, IsAssist, Key) resolver from team bindings.
        var staticMap = new Dictionary<int, (int ActorId, bool IsAssist, ReplayActionKey Key)>();
        if (slotMap.TryGetValue(mainCharId, out var mainSlots))
        {
            if (mainSlots.DodgeId > 0) staticMap[mainSlots.DodgeId] = (mainCharId, false, ReplayActionKey.A);
            if (mainSlots.SkillId > 0) staticMap[mainSlots.SkillId] = (mainCharId, false, ReplayActionKey.B);
            if (mainSlots.SpecialSkillId > 0) staticMap[mainSlots.SpecialSkillId] = (mainCharId, false, ReplayActionKey.C);
            if (mainSlots.UltimateId > 0) staticMap[mainSlots.UltimateId] = (mainCharId, false, ReplayActionKey.D);
        }
        foreach (int aid in assistIds)
        {
            if (!slotMap.TryGetValue(aid, out var aSlots)) continue;
            if (aSlots.AssistSkillId > 0) staticMap[aSlots.AssistSkillId] = (aid, true, ReplayActionKey.B);
            if (aSlots.AssistUltimateId > 0) staticMap[aSlots.AssistUltimateId] = (aid, true, ReplayActionKey.D);
        }

        // 3. Resolve mapped button casts and fold Dodge -> Rush (C).
        var rawActions = new List<ScheduledAction>();
        foreach (var e in castEvents)
        {
            if (warmupIndices.Contains(e.Index)) continue;
            int skillId = e.Json["SkillId"]?.Value<int>() ?? 0;
            if (skillId <= 0) continue;

            bool matched = false;
            int actorId = 0;
            bool isAssist = false;
            ReplayActionKey key = ReplayActionKey.B;
            bool isDyn = false;

            if (staticMap.TryGetValue(skillId, out var sInfo))
            {
                matched = true;
                actorId = sInfo.ActorId;
                isAssist = sInfo.IsAssist;
                key = sInfo.Key;
            }
            else if (skillId / 100000 == mainCharId && MainDynamicRebinds.TryGetValue(skillId, out var dynKey))
            {
                matched = true;
                actorId = mainCharId;
                isAssist = false;
                key = dynKey;
                isDyn = true;
            }
            else if (assistIds.Contains(skillId / 100000) && AssistDynamicRebinds.TryGetValue(skillId, out var assistDynKey))
            {
                matched = true;
                actorId = skillId / 100000;
                isAssist = true;
                key = assistDynKey;
                isDyn = true;
            }

            if (!matched)
            {
                script.UnmappedSkillCastsFilteredCount++;
                continue;
            }

            double holdDuration = InferMainSkillHoldDuration(skillId, actorId, isAssist, e.CombatTimeSec, events);
            rawActions.Add(new ScheduledAction(
                e.CombatTimeSec, actorId, isAssist, key, holdDuration, false,
                isAssist ? (byte)0 : DefaultReleaseState(key), skillId, isDyn));
        }

        // Fold Main C (Rush) occurring within 0.8s after Main A (Dodge) into a held Dodge action.
        for (int i = 0; i < rawActions.Count; i++)
        {
            var act = rawActions[i];
            if (!act.IsAssist && act.Key == ReplayActionKey.C)
            {
                int prevDodgeIdx = -1;
                for (int j = script.Actions.Count - 1; j >= 0; j--)
                {
                    var prev = script.Actions[j];
                    if (act.TargetTime - prev.TargetTime > RushFoldWindowSec) break;
                    if (!prev.IsAssist && prev.Key == ReplayActionKey.A)
                    {
                        prevDodgeIdx = j;
                        break;
                    }
                }
                if (prevDodgeIdx >= 0)
                {
                    var dodge = script.Actions[prevDodgeIdx];
                    double nextMainTime = double.PositiveInfinity;
                    for (int k = i + 1; k < rawActions.Count; k++)
                    {
                        if (!rawActions[k].IsAssist)
                        {
                            nextMainTime = rawActions[k].TargetTime;
                            break;
                        }
                    }
                    double holdDur = double.IsFinite(nextMainTime)
                        ? Math.Clamp(nextMainTime - dodge.TargetTime, 0.35, 3.0)
                        : 0.5;
                    script.Actions[prevDodgeIdx] = dodge with { HoldDuration = Math.Max(dodge.HoldDuration, holdDur), SendHoldEvent = true };
                    continue;
                }
                if (act.TargetTime <= 0.05)
                {
                    script.WarmupFilteredCount++;
                    continue;
                }
            }
            script.Actions.Add(act);
        }
    }

    private static void InferWraithModeHint(List<NormalizedEvent> events, ReplayScript script)
    {
        int melee = 0, ranged = 0;
        foreach (var e in events)
        {
            if (e.Type != "Hit") continue;
            if (ParseActorId((string)e.Json["Attacker"]) != WraithRangeController.WraithCharId) continue;
            var hc = e.Json["HitConfig"];
            int hitDamageId = hc?["hitDamageId"]?.Value<int>() ?? 0;
            if (hitDamageId >= 143100001 && hitDamageId <= 143100002) ranged++;
            else if (hitDamageId >= 143100003 && hitDamageId <= 143100008) melee++;
        }
        if (melee + ranged > 0)
            script.SuggestsWraithMelee = melee > ranged;
    }

    private static double InferMainSkillHoldDuration(
        int skillId,
        int actorId,
        bool isAssist,
        double castTime,
        List<NormalizedEvent> events)
    {
        // Tilia (107) main skill channels while HoldingKeyB is held; SkillCasts-only
        // logs do not carry button hold states, so recover the tick span from live hits.
        if (isAssist || skillId != 10731000) return 0.0;
        double endLimit = castTime + 8.0;
        foreach (var e in events)
        {
            if (e.Type != "Skill Cast") continue;
            if ((e.Json["SkillId"]?.Value<int>() ?? 0) != skillId) continue;
            if (e.CombatTimeSec > castTime + 0.01)
                endLimit = Math.Min(endLimit, e.CombatTimeSec - 0.02);
        }
        var tickTimes = new List<double>();
        foreach (var e in events)
        {
            if (e.Type != "Hit") continue;
            if (ParseActorId((string)e.Json["Attacker"]) != actorId) continue;
            if (e.CombatTimeSec < castTime - 0.05 || e.CombatTimeSec > endLimit) continue;
            var hc = e.Json["HitConfig"];
            if (hc == null) continue;
            if ((hc["skillId"]?.Value<int>() ?? 0) != skillId) continue;
            if ((hc["hitDamageId"]?.Value<int>() ?? 0) != 107310301) continue;
            tickTimes.Add(e.CombatTimeSec);
        }
        if (tickTimes.Count < 2) return 0.0;
        tickTimes.Sort();
        double lastTick = tickTimes[tickTimes.Count - 1];
        if (lastTick - tickTimes[0] < 0.15) return 0.0;
        return Math.Max(0.0, lastTick - castTime + 0.03);
    }

    private static HashSet<int> DetectWarmupCastIndices(
        List<NormalizedEvent> castEvents,
        IReadOnlyDictionary<int, SkillSlotInfo> slotMap)
    {
        var warmup = new HashSet<int>();
        var preHitByChar = new Dictionary<int, List<NormalizedEvent>>();
        foreach (var e in castEvents)
        {
            if (!e.BeforeFirstHit) continue;
            int sid = e.Json["SkillId"]?.Value<int>() ?? 0;
            int cid = sid / 100000;
            if (!slotMap.TryGetValue(cid, out var info)) continue;
            if (sid != info.NormalAtkId && sid != info.DodgeId && sid != info.SkillId &&
                sid != info.SpecialSkillId && sid != info.UltimateId)
                continue;
            if (!preHitByChar.TryGetValue(cid, out var list))
                preHitByChar[cid] = list = new List<NormalizedEvent>();
            list.Add(e);
        }

        foreach (var kv in preHitByChar)
        {
            var list = kv.Value;
            for (int i = 0; i < list.Count; i++)
            {
                var distinct = new HashSet<int>();
                var window = new List<int>();
                double t0 = list[i].RawTimeSec;
                for (int j = i; j < list.Count; j++)
                {
                    if (Math.Abs(list[j].RawTimeSec - t0) <= WarmupBurstWindowSec)
                    {
                        distinct.Add(list[j].Json["SkillId"]?.Value<int>() ?? 0);
                        window.Add(list[j].Index);
                    }
                    else
                    {
                        break;
                    }
                }
                if (distinct.Count >= 3)
                {
                    foreach (int idx in window) warmup.Add(idx);
                }
            }
        }
        return warmup;
    }

    private static void InferUltTimelineHint(
        List<NormalizedEvent> events,
        int[] teamIds,
        IReadOnlyDictionary<int, SkillSlotInfo> slotMap,
        ReplayScript script)
    {
        if (teamIds.Length == 0) return;
        var ultSkillToChar = new Dictionary<int, int>();
        foreach (int cid in teamIds)
        {
            if (!slotMap.TryGetValue(cid, out var info)) continue;
            if (info.UltimateId > 0) ultSkillToChar[info.UltimateId] = cid;
            if (info.AssistUltimateId > 0) ultSkillToChar[info.AssistUltimateId] = cid;
        }
        if (ultSkillToChar.Count == 0) return;

        var ultCastTimes = new Dictionary<int, List<double>>();
        foreach (var e in events)
        {
            if (e.Type != "Skill Cast") continue;
            int sid = e.Json["SkillId"]?.Value<int>() ?? 0;
            if (!ultSkillToChar.TryGetValue(sid, out int cid)) continue;
            if (!ultCastTimes.TryGetValue(cid, out var list))
                ultCastTimes[cid] = list = new List<double>();
            list.Add(e.CombatTimeSec);
        }

        var delaysByChar = new Dictionary<int, List<double>>();
        var consumed = new HashSet<(int, int)>();
        foreach (var e in events)
        {
            if (e.Type != "Hit") continue;
            var hc = e.Json["HitConfig"];
            if (hc == null) continue;
            int dmgType = hc["damageType"]?.Value<int>() ?? 0;
            int slotType = hc["skillSlotType"]?.Value<int>() ?? 0;
            if (dmgType != 3 && slotType != 4) continue;
            int cid = ParseActorId((string)e.Json["Attacker"]);
            if (cid <= 0 || !ultCastTimes.TryGetValue(cid, out var times)) continue;
            for (int i = 0; i < times.Count; i++)
            {
                if (consumed.Contains((cid, i))) continue;
                double dt = e.CombatTimeSec - times[i];
                if (dt >= 0.0 && dt <= 4.0)
                {
                    consumed.Add((cid, i));
                    if (!delaysByChar.TryGetValue(cid, out var dl))
                        delaysByChar[cid] = dl = new List<double>();
                    dl.Add(dt);
                    break;
                }
            }
        }

        int fullVotes = 0, noTlVotes = 0;
        var allDelays = new List<double>();
        foreach (var kv in delaysByChar)
        {
            int cid = kv.Key;
            var ds = kv.Value;
            if (ds.Count == 0) continue;
            ds.Sort();
            double median = ds[ds.Count / 2];
            allDelays.Add(median);
            if (ExpectedNoTlUltHitDelay.TryGetValue(cid, out double expectedNoTl))
            {
                if (Math.Abs(median - expectedNoTl) > 0.12) fullVotes++;
                else noTlVotes++;
            }
        }

        // Snowish Laru transform normal starts much sooner after her ult with the TL clip.
        if (teamIds.Contains(158))
        {
            var laruUltTimes = new List<double>();
            foreach (var e in events)
            {
                if (e.Type != "Skill Cast") continue;
                int sid = e.Json["SkillId"]?.Value<int>() ?? 0;
                if (sid == 15840000) laruUltTimes.Add(e.CombatTimeSec);
            }
            foreach (var e in events)
            {
                if (e.Type != "Skill Cast" || (e.Json["SkillId"]?.Value<int>() ?? 0) != 15810001) continue;
                double dt = laruUltTimes.Where(t => t <= e.CombatTimeSec + 0.01).Select(t => e.CombatTimeSec - t).DefaultIfEmpty(99).Min();
                if (dt >= 0 && dt < 1.2) { fullVotes++; break; }
            }
        }

        if (allDelays.Count > 0)
        {
            allDelays.Sort();
            script.InferredUltTimelineDelay = allDelays[allDelays.Count / 2];
            // Freesia (125) enters/exits berserk timing based on ult combo progress; the
            // headless TL clip does not include the cutscene pause that live playback has,
            // which makes her berserk window drift badly. Keep NoTL unless requested.
            if (teamIds.Contains(125))
                script.SuggestsFullTimeline = false;
            else
                script.SuggestsFullTimeline = fullVotes >= noTlVotes && fullVotes > 0;
        }
    }

    public static Dictionary<int, SkillSlotInfo> BuildSkillSlotMap(Assembly hotfixAssembly, int[] teamIds)
    {
        var map = new Dictionary<int, SkillSlotInfo>();
        if (hotfixAssembly == null || teamIds == null) return map;
        var hdcType = hotfixAssembly.GetType("HotfixDataController");
        var hdc = hdcType != null ? typeof(Singleton<>).MakeGenericType(hdcType).GetProperty("Instance")?.GetValue(null) : null;
        var getCharM = hdcType?.GetMethod("GetCharacter", new[] { typeof(int) });
        if (hdc == null || getCharM == null) return map;

        foreach (int cid in teamIds)
        {
            if (cid <= 0 || map.ContainsKey(cid)) continue;
            object ch = getCharM.Invoke(hdc, new object[] { cid });
            if (ch == null) continue;
            map[cid] = new SkillSlotInfo
            {
                NormalAtkId = ReadIntMember(ch, "NormalAtkId"),
                DodgeId = ReadIntMember(ch, "DodgeId"),
                SkillId = ReadIntMember(ch, "SkillId"),
                SpecialSkillId = ReadIntMember(ch, "SpecialSkillId"),
                UltimateId = ReadIntMember(ch, "UltimateId"),
                AssistSkillId = ReadIntMember(ch, "AssistSkillId"),
                AssistUltimateId = ReadIntMember(ch, "AssistUltimateId")
            };
        }
        return map;
    }

    private static int ReadIntMember(object obj, string name)
    {
        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var p = obj.GetType().GetProperty(name, bf);
        if (p != null) return Convert.ToInt32(p.GetValue(obj));
        var f = obj.GetType().GetField(name, bf);
        if (f != null) return Convert.ToInt32(f.GetValue(obj));
        return 0;
    }

    private static List<RawStreamEvent> ReadRelevantEvents(string path, out int[] logTeam)
    {
        var raw = new List<RawStreamEvent>();
        int[] team = Array.Empty<int>();
        int idx = 0;

        void HandleEvent(JObject ev)
        {
            string type = (string)ev["Type"] ?? "";
            if (type is "Record" or "Origin")
            {
                var body = ev["Record"] is JObject nested ? nested : ev;
                if (team.Length == 0 && body["team"] is JArray arr && arr.Count > 0)
                    team = arr.Select(t => t.Value<int>()).Where(id => id > 0).ToArray();
                raw.Add(new RawStreamEvent(idx++, type, ParseLogTime((string)ev["Time"]), ev));
            }
            else if (type is "Reset" or "Timer Start" or "Skill Cast" or "Input")
            {
                raw.Add(new RawStreamEvent(idx++, type, ParseLogTime((string)ev["Time"]), ev));
            }
            else if (type == "Hit")
            {
                // Keep Hit metadata needed for first-hit detection and ult TL inference.
                var slim = new JObject
                {
                    ["Type"] = "Hit",
                    ["Time"] = ev["Time"],
                    ["Attacker"] = ev["Attacker"],
                    ["HitConfig"] = ev["HitConfig"]
                };
                raw.Add(new RawStreamEvent(idx++, type, ParseLogTime((string)ev["Time"]), slim));
            }
        }

        if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            using var fs = File.OpenRead(path);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var sr = new StreamReader(gz);
            var doc = JObject.Parse(sr.ReadToEnd());
            var hcPool = doc["pools"]?["hc"] as JArray;
            if (doc["events"] is JArray events)
            {
                foreach (var ev in events.OfType<JObject>())
                {
                    string type = (string)ev["Type"] ?? "";
                    if (type == "Hit" && ev["HitConfig"] == null && ev["_hc"] != null && hcPool != null)
                    {
                        int hcId = ev["_hc"].Value<int>();
                        if (hcId >= 0 && hcId < hcPool.Count)
                            ev["HitConfig"] = hcPool[hcId];
                    }
                    HandleEvent(ev);
                }
            }
        }
        else
        {
            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("{")) continue;
                try
                {
                    HandleEvent(JObject.Parse(trimmed));
                }
                catch (JsonException) { }
            }
        }

        logTeam = team;
        return raw;
    }

    public static double ParseLogTime(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0.0;
        var m = Regex.Match(s.Trim(), @"^(?:(\d+):)?(\d+(?:\.\d+)?)$");
        if (!m.Success) return 0.0;
        double mins = m.Groups[1].Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0.0;
        double secs = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return mins * 60.0 + secs;
    }

    private static bool TryParseActionKey(string s, out ReplayActionKey key)
    {
        key = s switch
        {
            "A" => ReplayActionKey.A,
            "B" => ReplayActionKey.B,
            "C" => ReplayActionKey.C,
            "D" => ReplayActionKey.D,
            _ => 0
        };
        return key != 0;
    }

    private static byte DefaultReleaseState(ReplayActionKey key) => key switch
    {
        ReplayActionKey.A => 2, // Click
        ReplayActionKey.B => 4, // Cancel
        ReplayActionKey.C => 2, // Click
        _ => 0
    };

    private static int ParseActorId(string actorStr)
    {
        if (string.IsNullOrEmpty(actorStr)) return 0;
        if (actorStr.StartsWith("p:", StringComparison.Ordinal) && int.TryParse(actorStr.AsSpan(2), out int id))
            return id;
        return 0;
    }
}

/// <summary>
/// Per-slot readiness-gated replay driver executing recorded Input events or legacy Skill Casts
/// while preserving movement/standing semantics via AdventurePlayerController input buffers.
/// </summary>
public sealed class LogInputReplayDriver : IDisposable
{

    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly ReplayScript _script;
    private readonly ReplayMoveMode _moveMode;
    private readonly WraithRangeMode _wraithMode;
    private readonly Assembly _asm;
    private readonly object _ctrl;
    private readonly object _pc;
    private readonly Dictionary<(bool IsAssist, int ActorId, ReplayActionKey Key), Queue<ScheduledAction>> _queues = new();
    private readonly Dictionary<ReplayActionKey, PendingRelease> _activeHolds = new();
    private readonly Dictionary<int, double> _lastSpawnTimes = new();
    private readonly List<string> _diagnostics;

    private int _moveCursor;
    private bool _currentMoveDesired;
    private bool _inManualRange;
    private bool _wraithBackingOff;
    private bool _hasScriptedAnchorDistance;
    private double _scriptedAnchorDistance;
    private bool _canacePositionAdjusted;
    private bool _willowPositionAdjusted;
    private double _lastCombatTime;
    private bool _disposed;

    // Cached reflection members.
    private readonly FieldInfo _fullAutoField;
    private readonly FieldInfo _inBattleField;
    private readonly PropertyInfo _monsterActorsProp;
    private readonly PropertyInfo _activedActorProp;
    private readonly FieldInfo _moveHasInputField;
    private readonly FieldInfo _moveDirField;
    private readonly MethodInfo _dispatchBtnM;
    private readonly MethodInfo _checkAssistSkillM;
    private readonly MethodInfo _castAssistSkillM;
    private readonly MethodInfo _checkAssistUltM;
    private readonly MethodInfo _castAssistUltM;
    private readonly Type _actionKeyType;
    private readonly Type _buttonStateType;
    private readonly Type _skillFlagType;
    private readonly PropertyInfo _isPlayingTimelineProp;

    private sealed class PendingRelease
    {
        public double PressTime { get; init; }
        public double ReleaseTime { get; init; }
        public bool SendHoldEvent { get; init; }
        public bool HoldSent { get; set; }
        public byte ReleaseState { get; init; }
    }

    public ReplayTelemetry Stats { get; }

    public LogInputReplayDriver(
        ReplayScript script,
        ReplayMoveMode moveMode,
        Assembly hotfixAssembly,
        object adventureModuleController,
        object playerController,
        List<string> diagnostics,
        WraithRangeMode wraithMode = WraithRangeMode.Auto)
    {
        _script = script ?? throw new ArgumentNullException(nameof(script));
        _moveMode = moveMode;
        _wraithMode = wraithMode;
        _asm = hotfixAssembly ?? throw new ArgumentNullException(nameof(hotfixAssembly));
        _ctrl = adventureModuleController;
        _pc = playerController;
        _diagnostics = diagnostics;

        Stats = new ReplayTelemetry
        {
            SourceMode = script.SourceMode,
            MoveMode = moveMode,
            TotalScheduled = script.Actions.Count
        };

        foreach (var act in script.Actions)
        {
            var key = (act.IsAssist, act.ActorId, act.Key);
            if (!_queues.TryGetValue(key, out var q))
                _queues[key] = q = new Queue<ScheduledAction>();
            q.Enqueue(act);
        }

        var moduleType = _asm.GetType("AdventureModuleController");
        _fullAutoField = moduleType?.GetField("FullAutoBattle", AllInstance);
        _inBattleField = moduleType?.GetField("InBattleState", AllInstance);
        _monsterActorsProp = moduleType?.GetProperty("monsterActors", AllInstance);

        var pcType = _asm.GetType("AdventurePlayerController");
        _activedActorProp = pcType?.GetProperty("ActivedPlayerActor", AllInstance);
        _moveHasInputField = pcType?.GetField("_movementHasInputBuffer", AllInstance);
        _moveDirField = pcType?.GetField("_movementInputDirectionBuffer", AllInstance);

        _skillFlagType = _asm.GetType("SkillPhaseFeatureFlag");

        _dispatchBtnM = pcType?.GetMethods(AllInstance)
            .FirstOrDefault(m => m.Name == "DispatchButtonInput" && m.GetParameters().Length == 3);
        if (_dispatchBtnM == null)
            throw new MissingMethodException("AdventurePlayerController", "DispatchButtonInput(ActionKey, ButtonState, bool)");
        var dispatchParams = _dispatchBtnM.GetParameters();
        _actionKeyType = dispatchParams[0].ParameterType;
        _buttonStateType = dispatchParams[1].ParameterType;

        var playerActorType = _asm.GetType("PlayerAdventureActor");
        if (playerActorType != null)
        {
            _checkAssistSkillM = pcType?.GetMethod("CheckAssistActorSkillReady", AllInstance, null,
                new[] { typeof(int), typeof(bool), playerActorType.MakeByRefType(), typeof(bool) }, null);
            _castAssistSkillM = pcType?.GetMethod("CastAssistActorSkill", AllInstance, null,
                new[] { playerActorType }, null);
            _checkAssistUltM = pcType?.GetMethod("CheckAssistActorUltimateReady", AllInstance, null,
                new[] { typeof(int), playerActorType.MakeByRefType(), typeof(bool) }, null);
            _castAssistUltM = pcType?.GetMethod("CastAssistActorUltimate", AllInstance, null,
                new[] { playerActorType }, null);
        }

        var fxType = _asm.GetType("AdventureFXManager");
        _isPlayingTimelineProp = fxType?.GetProperty("IsPlayingTimeline", AllStatic);

        CombatLogHooks.OnSpawnSkill += HandleSpawnSkill;
    }

    private void HandleSpawnSkill(int skillId)
    {
        if (skillId >= 10000000)
            _lastSpawnTimes[skillId] = _lastCombatTime;
    }

    public void BeforeLogicTick(double combatTime, bool combatTimerStarted, bool isPaused)
    {
        _lastCombatTime = combatTime;
        if (isPaused || _ctrl == null || _pc == null) return;

        var actor = _activedActorProp?.GetValue(_pc);
        if (!combatTimerStarted || actor == null)
        {
            SetFullAuto(true);
            _inManualRange = false;
            return;
        }

        var target = ResolveTarget(actor);
        if (target == null)
        {
            SetFullAuto(true);
            _inManualRange = false;
            SetSyntheticMovement(false, TSVector2.zero);
            return;
        }

        bool isWraith = WraithRangeController.IsWraithActor(actor);
        bool wraithMelee = isWraith && _wraithMode == WraithRangeMode.Melee;
        bool wraithRanged = isWraith && _wraithMode == WraithRangeMode.Ranged;

        double stopDist = ComputeStopDistance(actor, _wraithMode);
        double dist = ComputeDistanceWithRadius(actor, target);
        double enterRange = wraithMelee ? WraithRangeController.MeleeReplayEnterRange : Math.Max(1.5, stopDist);
        double exitRange = wraithMelee ? WraithRangeController.MeleeReplayExitRange : enterRange + 0.75;

        if (!_inManualRange && dist <= enterRange)
        {
            _inManualRange = true;
            if (!_hasScriptedAnchorDistance)
            {
                var aPos = ReadPosition(actor);
                var tPos = ReadPosition(target);
                double cdx = (tPos.x - aPos.x).AsDouble();
                double cdy = (tPos.y - aPos.y).AsDouble();
                _scriptedAnchorDistance = Math.Sqrt(cdx * cdx + cdy * cdy);
                _hasScriptedAnchorDistance = true;
            }
        }
        else if (_inManualRange && dist > exitRange)
            _inManualRange = false;

        if (_script.SourceMode == ReplaySourceMode.SkillCasts && _moveMode == ReplayMoveMode.Auto)
        {
            // Compacted logs carry no movement input. Ignore attack root motion for ranged
            // openings so the main actor does not drift inside its own rotation/ring weapons.
            var movementFsm = GetFieldOrProp(actor, "movementFSM");
            bool ignoreRootMotion = _inManualRange && _hasScriptedAnchorDistance && _scriptedAnchorDistance > 4.0 && _script.MainCharId != 160;
            SetFieldOrProp(movementFsm, "runtimeIgonreRootMotion", ignoreRootMotion);
        }

        if (_inManualRange && !_canacePositionAdjusted && _script.SourceMode == ReplaySourceMode.SkillCasts
            && _moveMode == ReplayMoveMode.Auto && _script.MainCharId == 120)
        {
            // Canace's rotating Garland rings need the target in the near-ring band. Live
            // play stands slightly inside the initial auto-approach distance.

            _canacePositionAdjusted = true;
            var aPos = ReadPosition(actor);
            var tPos = ReadPosition(target);
            double cdx = (tPos.x - aPos.x).AsDouble();
            double cdy = (tPos.y - aPos.y).AsDouble();
            double centerDist = Math.Sqrt(cdx * cdx + cdy * cdy);
            const double canaceRingCenterDistance = 4.2;
            if (centerDist > canaceRingCenterDistance + 0.05)
            {
                double deltaDist = centerDist - canaceRingCenterDistance;
                double ux = cdx / centerDist;
                double uy = cdy / centerDist;
                var delta = new TSVector2(FP.FromFloat((float)(ux * deltaDist)), FP.FromFloat((float)(uy * deltaDist)));
                var movementFsm = GetFieldOrProp(actor, "movementFSM");
                var moveM = movementFsm?.GetType().GetMethod("Move", AllInstance, null, new[] { typeof(TSVector2) }, null);
                moveM?.Invoke(movementFsm, new object[] { delta });
                var corrected = new TSVector2(
                    aPos.x + delta.x,
                    aPos.y + delta.y);
                SetPosition(actor, corrected);
            }
        }

        if (_inManualRange && !_willowPositionAdjusted && _script.SourceMode == ReplaySourceMode.SkillCasts
            && _moveMode == ReplayMoveMode.Auto && _script.MainCharId == 160)
        {
            // Suntide Willow summons the BubbleDoll at +1m from the actor. The doll's
            // born clip resolves its end hit at the spawn point (root-motion compensated),
            // and live play stands closer than the ranged auto-approach stop distance so
            // that spawn overlaps the target.
            _willowPositionAdjusted = true;
            var aPos = ReadPosition(actor);
            var tPos = ReadPosition(target);
            double cdx = (tPos.x - aPos.x).AsDouble();
            double cdy = (tPos.y - aPos.y).AsDouble();
            double centerDist = Math.Sqrt(cdx * cdx + cdy * cdy);
            const double willowSummonAnchorDistance = 4.8;
            if (centerDist > willowSummonAnchorDistance + 0.05)
            {
                double deltaDist = centerDist - willowSummonAnchorDistance;
                double ux = cdx / centerDist;
                double uy = cdy / centerDist;
                var delta = new TSVector2(FP.FromFloat((float)(ux * deltaDist)), FP.FromFloat((float)(uy * deltaDist)));
                var movementFsm = GetFieldOrProp(actor, "movementFSM");
                var moveM = movementFsm?.GetType().GetMethod("Move", AllInstance, null, new[] { typeof(TSVector2) }, null);
                moveM?.Invoke(movementFsm, new object[] { delta });
                var corrected = new TSVector2(
                    aPos.x + delta.x,
                    aPos.y + delta.y);
                SetPosition(actor, corrected);
            }
        }

        if (!_inManualRange)
        {
            _wraithBackingOff = false;
            SetFullAuto(true);
            return;
        }

        if (wraithRanged)
        {
            _wraithBackingOff = WraithRangeController.ShouldBackOffInRangedMode(dist, _wraithBackingOff);
            if (_wraithBackingOff)
            {
                SetFullAuto(false);
                var awayDir = WraithRangeController.ComputeUnitDirection(ReadPosition(target), ReadPosition(actor), new TSVector2(FP.Zero, -FP.One));
                SetSyntheticMovement(true, awayDir);
                return;
            }
        }
        else
        {
            _wraithBackingOff = false;
        }

        bool wantMoving = ResolveDesiredMoving(combatTime);
        if (wantMoving != _currentMoveDesired)
        {
            _currentMoveDesired = wantMoving;
            Stats.MoveTransitionsApplied++;
        }

        SetFullAuto(false);
        if (wantMoving)
        {
            double strafeMinDist = wraithRanged ? WraithRangeController.RangedStrafeMinDistance : 1.5;
            var dir = ComputeStrafeDirection(actor, target, dist, enterRange, strafeMinDist);
            SetSyntheticMovement(true, dir);
        }
        else
        {
            SetSyntheticMovement(false, TSVector2.zero);
        }
    }

    public void AfterLogicTick(double combatTime, bool combatTimerStarted, bool isPaused)
    {
        _lastCombatTime = combatTime;
        if (!combatTimerStarted || isPaused || _ctrl == null || _pc == null) return;
        if (_inBattleField?.GetValue(_ctrl) is not true) return;

        bool playingTimeline = _isPlayingTimelineProp?.GetValue(null) is true;
        ProcessPendingReleases(combatTime, playingTimeline);
        if (playingTimeline) return;

        var mainActor = _activedActorProp?.GetValue(_pc);
        var orderedQueues = _queues
            .Where(kv => kv.Value.Count > 0)
            .OrderBy(kv => kv.Value.Peek().TargetTime)
            .ToList();
        bool mainActedThisTick = false;
        foreach (var kv in orderedQueues)
        {
            var queue = kv.Value;
            while (queue.Count > 0)
            {
                if (!kv.Key.IsAssist && mainActedThisTick) break;
                var act = queue.Peek();
                if (combatTime < act.TargetTime - 0.016)
                    break;

                // Allie stage-2 free ult may auto-fire right after stage 1.
                if (!act.IsAssist && act.Key == ReplayActionKey.D && act.ExpectedSkillId == 13940001
                    && _lastSpawnTimes.TryGetValue(13940001, out double spawnedAt)
                    && Math.Abs(spawnedAt - act.TargetTime) <= 1.0)
                {
                    Stats.AutoSatisfied++;
                    queue.Dequeue();
                    continue;
                }

                double maxWait = act.Key == ReplayActionKey.D ? 10.0
                    : act.Key == ReplayActionKey.A ? 1.5
                    : 4.0;
                bool superseded = false;
                if (queue.Count > 1)
                {
                    var enumerator = queue.GetEnumerator();
                    enumerator.MoveNext();
                    enumerator.MoveNext();
                    superseded = enumerator.Current.TargetTime <= combatTime;
                }

                if (TryExecute(act, mainActor, combatTime, out string failReason))
                {
                    if (!act.IsAssist) mainActedThisTick = true;
                    Stats.Executed++;
                    double lag = Math.Max(0.0, combatTime - act.TargetTime);
                    Stats.SumLagSec += lag;
                    if (lag > Stats.MaxLagSec) Stats.MaxLagSec = lag;
                    queue.Dequeue();
                    break;
                }

                if (superseded)
                {
                    Stats.RecordDrop("superseded");
                    queue.Dequeue();
                    continue;
                }
                if (combatTime > act.TargetTime + maxWait)
                {
                    Stats.RecordDrop(failReason);
                    queue.Dequeue();
                    continue;
                }
                break;
            }
        }
    }

    public void FinalizeRemaining(double finalCombatTime)
    {
        foreach (var q in _queues.Values)
        {
            while (q.Count > 0)
            {
                var act = q.Dequeue();
                if (act.TargetTime <= finalCombatTime)
                    Stats.RecordDrop("end_of_fight");
            }
        }
        _diagnostics?.Add(Stats.FormatSummary());
    }

    private void ProcessPendingReleases(double combatTime, bool playingTimeline)
    {
        if (_activeHolds.Count == 0) return;
        List<ReplayActionKey> completed = null;
        foreach (var kv in _activeHolds)
        {
            var key = kv.Key;
            var hold = kv.Value;
            if (!playingTimeline && hold.SendHoldEvent && !hold.HoldSent && combatTime >= hold.PressTime + 0.20)
            {
                hold.HoldSent = true;
                DispatchButton(key, 3); // Hold
            }
            if (combatTime >= hold.ReleaseTime)
            {
                byte state = hold.ReleaseState != 0 ? hold.ReleaseState : (key == ReplayActionKey.B ? (byte)4 : (byte)2);
                DispatchButton(key, state);
                completed ??= new List<ReplayActionKey>();
                completed.Add(key);
            }
        }
        if (completed != null)
            foreach (var k in completed) _activeHolds.Remove(k);
    }

    private bool TryExecute(ScheduledAction act, object mainActor, double combatTime, out string failReason)
    {
        if (act.IsAssist)
        {
            if (act.Key == ReplayActionKey.B)
            {
                if (_checkAssistSkillM == null || _castAssistSkillM == null)
                {
                    failReason = "missing_method";
                    return false;
                }
                object[] args = { act.ActorId, false, null, false };
                if (_checkAssistSkillM.Invoke(_pc, args) is not true || args[2] == null)
                {
                    failReason = "cooldown_or_ai";
                    return false;
                }
                if (_castAssistSkillM.Invoke(_pc, new[] { args[2] }) is not true)
                {
                    failReason = "cast_rejected";
                    return false;
                }
                failReason = "";
                return true;
            }
            if (act.Key == ReplayActionKey.D)
            {
                if (_checkAssistUltM == null || _castAssistUltM == null)
                {
                    failReason = "missing_method";
                    return false;
                }
                object[] args = { act.ActorId, null, false };
                if (_checkAssistUltM.Invoke(_pc, args) is not true || args[1] == null)
                {
                    failReason = "energy_or_cd";
                    return false;
                }
                if (_castAssistUltM.Invoke(_pc, new[] { args[1] }) is not true)
                {
                    failReason = "cast_rejected";
                    return false;
                }
                failReason = "";
                return true;
            }
            failReason = "unsupported_key";
            return false;
        }

        if (mainActor == null)
        {
            failReason = "no_actor";
            return false;
        }

        if (act.Key == ReplayActionKey.B)
        {
            if (act.ExpectedSkillId > 0)
            {
                int boundId = GetCurrentBindSkillId(mainActor, ReplayActionKey.B);
                if (boundId > 0 && boundId != act.ExpectedSkillId)
                {
                    failReason = "rebind_mismatch";
                    return false;
                }
            }
            if (!InvokeBoolMethod(mainActor, "CheckSkillReady", false))
            {
                failReason = GetSkillFailReason(mainActor, ReplayActionKey.B, "Skill1");
                return false;
            }
            DispatchButton(ReplayActionKey.B, 1); // Press
            double holdDur = _script.SourceMode == ReplaySourceMode.InputEvents
                ? act.HoldDuration
                : Math.Max(act.HoldDuration, GetActionHoldTime(mainActor, ReplayActionKey.B));
            byte rel = act.ReleaseState != 0 ? act.ReleaseState : (byte)4;
            if (holdDur > 0.01)
            {
                _activeHolds[ReplayActionKey.B] = new PendingRelease
                {
                    PressTime = combatTime,
                    ReleaseTime = combatTime + holdDur,
                    SendHoldEvent = act.SendHoldEvent,
                    ReleaseState = rel
                };
            }
            else
            {
                DispatchButton(ReplayActionKey.B, rel);
            }
            failReason = "";
            return true;
        }

        if (act.Key == ReplayActionKey.D)
        {
            if (act.ExpectedSkillId == 13940001)
            {
                if (GetCurrentBindSkillId(mainActor, ReplayActionKey.D) != 13940001)
                {
                    failReason = "rebind_mismatch";
                    return false;
                }
                if (!CheckSkillExecutable(mainActor, "Ultimate"))
                {
                    failReason = "anim_lock";
                    return false;
                }
            }
            else if (!InvokeBoolMethod(mainActor, "CheckUltimateSkillReady", false))
            {
                failReason = GetUltFailReason(mainActor);
                return false;
            }
            DispatchButton(ReplayActionKey.D, 1); // Press
            failReason = "";
            return true;
        }

        if (act.Key == ReplayActionKey.A)
        {
            if (GetFieldOrProp(mainActor, "disableCastSkill") is true)
            {
                failReason = "disabled";
                return false;
            }
            if (!CheckSkillSlotAvailable(mainActor, ReplayActionKey.A, out failReason))
                return false;
            if (!CheckSkillExecutable(mainActor, "Dodge"))
            {
                failReason = "anim_lock";
                return false;
            }
            DispatchButton(ReplayActionKey.A, 1); // Press
            _activeHolds[ReplayActionKey.A] = new PendingRelease
            {
                PressTime = combatTime,
                ReleaseTime = combatTime + Math.Max(0.033, act.HoldDuration),
                SendHoldEvent = act.SendHoldEvent,
                ReleaseState = act.ReleaseState != 0 ? act.ReleaseState : (byte)2
            };
            failReason = "";
            return true;
        }

        if (act.Key == ReplayActionKey.C)
        {
            if (!CheckSkillSlotAvailable(mainActor, ReplayActionKey.C, out failReason))
                return false;
            DispatchButton(ReplayActionKey.C, 1); // Press
            _activeHolds[ReplayActionKey.C] = new PendingRelease
            {
                PressTime = combatTime,
                ReleaseTime = combatTime + Math.Max(0.25, act.HoldDuration),
                SendHoldEvent = true,
                ReleaseState = act.ReleaseState != 0 ? act.ReleaseState : (byte)2
            };
            failReason = "";
            return true;
        }

        failReason = "unsupported_key";
        return false;
    }

    private bool ResolveDesiredMoving(double combatTime)
    {
        if (_moveMode == ReplayMoveMode.Strafe) return true;
        if (_moveMode == ReplayMoveMode.Still) return false;
        if (_script.MoveTransitions.Count == 0) return false;

        bool desired = false;
        while (_moveCursor < _script.MoveTransitions.Count &&
               _script.MoveTransitions[_moveCursor].Time <= combatTime)
        {
            desired = _script.MoveTransitions[_moveCursor].Moving;
            _moveCursor++;
        }
        if (_moveCursor > 0)
            desired = _script.MoveTransitions[_moveCursor - 1].Moving;
        return desired;
    }

    private void SetFullAuto(bool enabled)
    {
        _fullAutoField?.SetValue(_ctrl, enabled);
    }

    private void SetSyntheticMovement(bool hasInput, TSVector2 dir)
    {
        _moveHasInputField?.SetValue(_pc, hasInput);
        _moveDirField?.SetValue(_pc, dir);
    }

    private void DispatchButton(ReplayActionKey key, byte state)
    {
        if (_dispatchBtnM == null || _actionKeyType == null || _buttonStateType == null)
            throw new InvalidOperationException("DispatchButtonInput reflection binding is missing.");
        object ak = Enum.ToObject(_actionKeyType, (int)key);
        object bs = Enum.ToObject(_buttonStateType, state);
        _dispatchBtnM.Invoke(_pc, new[] { ak, bs, (object)false });
    }

    private object ResolveTarget(object actor)
    {
        var t = GetFieldOrProp(actor, "attackTarget");
        if (t != null && IsActorAlive(t)) return t;
        if (_monsterActorsProp?.GetValue(_ctrl) is not IList monsters || monsters.Count == 0) return null;
        object best = null;
        double bestDist = double.MaxValue;
        foreach (var m in monsters)
        {
            if (m == null || !IsActorAlive(m)) continue;
            double d = ComputeDistanceWithRadius(actor, m);
            if (d < bestDist)
            {
                bestDist = d;
                best = m;
            }
        }
        return best;
    }

    private static bool IsActorAlive(object actor)
    {
        var hi = GetFieldOrProp(actor, "actorHealthInfo");
        return hi != null && GetFieldOrProp(hi, "isAlive") is true;
    }

    private static double ComputeDistanceWithRadius(object actor, object target)
    {
        var m = actor.GetType().GetMethod("DistanceWithRadius", AllInstance);
        if (m != null)
        {
            var res = m.Invoke(actor, new[] { target });
            if (res is FP fp) return fp.AsDouble();
        }
        var p1 = ReadPosition(actor);
        var p2 = ReadPosition(target);
        return (p2 - p1).magnitude.AsDouble();
    }

    private static double ComputeStopDistance(object actor, WraithRangeMode wraithMode)
    {
        if (WraithRangeController.IsWraithActor(actor))
        {
            if (wraithMode == WraithRangeMode.Melee)
                return WraithRangeController.MeleeReplayEnterRange;
            if (wraithMode == WraithRangeMode.Ranged)
                return WraithRangeController.RangedReplayStopDistance;
        }
        var searchInfo = GetFieldOrProp(actor, "actorSearchTargetInfo");
        var atkRange = GetFieldOrProp(searchInfo, "attackRange");
        double range = atkRange is FP fp && fp.AsDouble() > 0.1 ? fp.AsDouble() : 3.0;
        var actorInfo = GetFieldOrProp(actor, "actorInfo");
        var atkType = GetFieldOrProp(actorInfo, "attackType");
        bool isRanged = atkType != null && Convert.ToInt32(atkType) == 2;
        return Math.Max(1.5, range - (isRanged ? 0.3 : 0.1));
    }

    private static TSVector2 ComputeStrafeDirection(object actor, object target, double dist, double enterRange, double minDist = 1.5)
    {
        var pPos = ReadPosition(actor);
        var tPos = ReadPosition(target);
        double dx = (tPos.x - pPos.x).AsDouble();
        double dy = (tPos.y - pPos.y).AsDouble();
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4) return new TSVector2(FP.One, FP.Zero);
        double rx = dx / len;
        double ry = dy / len;
        // Tangent vector around target with mild radial correction to stay in attack range.
        double tx = -ry;
        double ty = rx;
        double radial = 0.0;
        if (dist > enterRange * 0.80) radial = 0.35;
        else if (dist < minDist) radial = -0.35;
        double vx = tx + rx * radial;
        double vy = ty + ry * radial;
        double vlen = Math.Sqrt(vx * vx + vy * vy);
        return vlen > 1e-4
            ? new TSVector2(FP.FromFloat((float)(vx / vlen)), FP.FromFloat((float)(vy / vlen)))
            : new TSVector2(FP.One, FP.Zero);
    }

    private static TSVector2 ReadPosition(object entity)
    {
        var tr = GetFieldOrProp(entity, "tsTransform");
        var pos = GetFieldOrProp(tr, "Position");
        return pos is TSVector2 v ? v : TSVector2.zero;
    }

    private static void SetPosition(object entity, TSVector2 position)
    {
        var tr = GetFieldOrProp(entity, "tsTransform");
        SetFieldOrProp(tr, "Position", position);
    }

    private int GetCurrentBindSkillId(object actor, ReplayActionKey key)
    {
        var cd = GetFieldOrProp(actor, "playerSkillCd");
        if (cd == null || _actionKeyType == null) return 0;
        var m = cd.GetType().GetMethod("GetCurrentBindSkillId", AllInstance, null, new[] { _actionKeyType }, null);
        if (m == null) return 0;
        return Convert.ToInt32(m.Invoke(cd, new[] { Enum.ToObject(_actionKeyType, (int)key) }));
    }

    private double GetActionHoldTime(object actor, ReplayActionKey key)
    {
        if (_actionKeyType == null) return 0.0;
        var m = actor.GetType().GetMethod("GetActionHoldTime", AllInstance, null, new[] { _actionKeyType }, null);
        if (m == null) return 0.0;
        return m.Invoke(actor, new[] { Enum.ToObject(_actionKeyType, (int)key) }) is FP fp ? fp.AsDouble() : 0.0;
    }

    private bool CheckSkillSlotAvailable(object actor, ReplayActionKey key, out string reason)
    {
        var cd = GetFieldOrProp(actor, "playerSkillCd");
        if (cd == null || _actionKeyType == null)
        {
            reason = "no_skill_cd";
            return false;
        }
        var m = cd.GetType().GetMethod("GetSkillCD", AllInstance, null, new[] { _actionKeyType }, null);
        var info = m?.Invoke(cd, new[] { Enum.ToObject(_actionKeyType, (int)key) });
        if (info == null)
        {
            reason = "unbound";
            return false;
        }
        if (GetFieldOrProp(info, "locking") is true)
        {
            reason = "locked";
            return false;
        }
        if (Convert.ToInt32(GetFieldOrProp(info, "currentSectionAmount") ?? 0) <= 0)
        {
            reason = "cooldown";
            return false;
        }
        reason = "";
        return true;
    }

    private bool CheckSkillExecutable(object actor, string flagName)
    {
        var mgr = GetFieldOrProp(actor, "actorSkillManage");
        if (mgr == null || _skillFlagType == null) return false;
        var m = mgr.GetType().GetMethod("CheckIsSkillExecutable", AllInstance, null, new[] { _skillFlagType, typeof(int) }, null);
        if (m == null) return false;
        object flag = Enum.Parse(_skillFlagType, flagName);
        return m.Invoke(mgr, new[] { flag, (object)0 }) is true;
    }

    private string GetSkillFailReason(object actor, ReplayActionKey key, string flagName)
    {
        if (GetFieldOrProp(actor, "disableCastSkill") is true) return "disabled";
        if (!CheckSkillSlotAvailable(actor, key, out string slotReason)) return slotReason;
        if (!CheckSkillExecutable(actor, flagName)) return "anim_lock";
        return "not_ready";
    }

    private string GetUltFailReason(object actor)
    {
        if (GetFieldOrProp(actor, "disableCastUltra") is true) return "disabled";
        var cd = GetFieldOrProp(actor, "playerSkillCd");
        var m = _actionKeyType != null ? cd?.GetType().GetMethod("GetSkillCD", AllInstance, null, new[] { _actionKeyType }, null) : null;
        var info = m?.Invoke(cd, new[] { Enum.ToObject(_actionKeyType, (int)ReplayActionKey.D) });
        if (info == null) return "unbound";
        if (GetFieldOrProp(info, "locking") is true) return "locked";
        if (Convert.ToInt32(GetFieldOrProp(info, "currentSectionAmount") ?? 0) <= 0) return "cooldown";
        if (GetFieldOrProp(info, "currentEnergy") is FP cur && GetFieldOrProp(info, "totalEnergy") is FP max && cur < max)
            return "energy";
        if (!CheckSkillExecutable(actor, "Ultimate")) return "anim_lock";
        return "not_ready";
    }

    private static bool InvokeBoolMethod(object obj, string name, bool arg)
    {
        var m = obj.GetType().GetMethod(name, AllInstance, null, new[] { typeof(bool) }, null);
        return m != null && m.Invoke(obj, new object[] { arg }) is true;
    }

    private static double ReadColliderRadius(object entity, double fallback)
    {
        var col = GetFieldOrProp(entity, "dtCollider");
        var rad = GetFieldOrProp(col, "Radius");
        return rad is FP fp && fp.AsDouble() > 0.0 ? fp.AsDouble() : fallback;
    }

    private static object GetFieldOrProp(object obj, string name)
    {
        if (obj == null) return null;
        for (var t = obj.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, AllInstance | BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(obj);
            var p = t.GetProperty(name, AllInstance | BindingFlags.DeclaredOnly);
            if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(obj);
        }
        return null;
    }

    private static void SetFieldOrProp(object obj, string name, object value)
    {
        if (obj == null) return;
        for (var t = obj.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, AllInstance | BindingFlags.DeclaredOnly);
            if (f != null)
            {
                f.SetValue(obj, value);
                return;
            }
            var p = t.GetProperty(name, AllInstance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite && p.GetIndexParameters().Length == 0)
            {
                p.SetValue(obj, value);
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CombatLogHooks.OnSpawnSkill -= HandleSpawnSkill;
    }
}

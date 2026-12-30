using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StellaSoraHeadless.Host.Enums;

namespace StellaSoraHeadless.Host;

public enum WraithRangeMode
{
    Auto,
    Melee,
    Ranged
}

public sealed class BuildConfig
{
    public List<CharacterBuild> Team { get; set; } = new();
    public List<DiscBuild> Discs { get; set; } = new();
    public Dictionary<int, int> Potentials { get; set; } = new();
    public Dictionary<int, int> Notes { get; set; } = new();
    public StageConfig Stage { get; set; } = new();
    public int Seed { get; set; } = 42;
    public string UltTimeline { get; set; } = "none";
    public bool UltTimelineExplicit { get; set; }
    public string ReplayLogPath { get; set; }
    public string ReplayMoveMode { get; set; } = "auto";
    public string WraithMode { get; set; } = "auto";
    public string SourceLogPath { get; set; }
}

public sealed class PendingGemSlot
{
    public int Slot { get; set; }
    public List<int> AttrIds { get; set; } = new();
    public List<int> EffectIds { get; set; } = new();
    public List<(int Subtype, int Bonus)> Pots { get; set; } = new();
    public List<(int Slot, int Bonus)> Skills { get; set; } = new();
}

public sealed class CharacterBuild
{
    public int Id { get; set; }
    public int Level { get; set; } = 90;
    public int Advance { get; set; } = 8;
    public int[] Skills { get; set; } = { 10, 10, 10, 10 };
    public int Talent { get; set; } = 5;
    public int Affinity { get; set; } = 30;
    public List<int[]> Emblems { get; set; } = new();
    public List<PendingGemSlot> ImportedGems { get; set; } = new();
}

public sealed class DiscBuild
{
    public int Id { get; set; }
    public int Level { get; set; } = 90;
    public int Phase { get; set; } = 8;
    public int Star { get; set; }
    public Dictionary<string, long> ImportedAttrs { get; set; }
}

public sealed class StageConfig
{
    public string Mode { get; set; } = "ScoreBoss";
    public int LevelId { get; set; } = 1;
    public int? MonsterLevel { get; set; }
    public int? ToughnessPct { get; set; }
    public int? ModelSkin { get; set; }
    public int TimeLimit { get; set; } = 180;
}

public sealed class ActorEffectEntry
{
    public int CharId { get; set; }
    public int EffectId { get; set; }
    public int Level { get; set; }
    public int? RemainTimes { get; set; }
    public string Source { get; set; } = "";
}

public sealed class ComputedCharacterStats
{
    public int CharId { get; set; }
    public int Level { get; set; }
    public int Advance { get; set; }
    public Dictionary<string, long> RawAttrs { get; } = new(StringComparer.Ordinal);
    public int[] EffectiveSkills { get; set; } = new int[4];
    public Dictionary<int, int> EffectivePotentials { get; } = new();
    public List<bool> TalentKeyNodes { get; } = new();
    // Record breakdown (live "Record" event): base row, equipped discs, build rank only.
    public Dictionary<string, long> BaseAttrs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> DiscAttrs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> BuildAttrs { get; } = new(StringComparer.Ordinal);
    public int[] SkillMax { get; set; } = { 10, 10, 10, 10 };
    public List<JObject> Gems { get; } = new();

    public long Get(string key) => RawAttrs.TryGetValue(key, out var v) ? v : 0L;
    public int Atk => (int)Get("Atk");
    public int Def => (int)Get("Def");
    public int Hp => (int)Get("Hp");
    public int CritRate => (int)Get("CritRate");
    public int CritPower => (int)Get("CritPower");
    public int Wee => (int)Get("WEE");
    public int Wep => (int)Get("WEP");
    public int SkillDmgRatio => (int)Get("SkillDmgRatio");
}

public sealed class ComputedBuild
{
    public BuildConfig Config { get; set; } = new();
    public List<ComputedCharacterStats> Characters { get; } = new();
    public List<int> ActiveSecondarySkillIds { get; } = new();
    public List<ComputedDiscInfo> MainDiscs { get; } = new();
    public int BuildScore { get; set; }
    public int BuildRankId { get; set; }
    public List<ActorEffectEntry> Phase2Effects { get; } = new();
    public List<(int Id, Dictionary<string, long> Attrs)> DiscStats { get; } = new();
}

public sealed class ComputedDiscInfo
{
    public int Id { get; set; }
    public int Level { get; set; }
    public string Script { get; set; } = "";
    public List<(int Id, int Level)> Skills { get; } = new();
    public List<int> MainEffectIds { get; } = new();
}

/// <summary>
/// Parses canonical JSON, Nebula-Record-Builder command blocks, and quick CLI teams,
/// then computes exact CalCharacterAttrBattle stats, active SecondarySkills, BuildRank,
/// and Phase 2 SetActorEffect entries directly from live HotfixDataController (data.arcx).
/// </summary>
public static class BuildImporter
{
    public static BuildConfig LoadJson(string path) => ParseJson(File.ReadAllText(path));

    public static BuildConfig ParseJson(string json)
        => JsonConvert.DeserializeObject<BuildConfig>(json) ?? new BuildConfig();

    public static bool TryParseWraithMode(string value, out WraithRangeMode mode)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            mode = WraithRangeMode.Auto;
            return true;
        }
        switch (value.Trim().ToLowerInvariant())
        {
            case "auto":
            case "default":
                mode = WraithRangeMode.Auto;
                return true;
            case "melee":
            case "close":
            case "sword":
                mode = WraithRangeMode.Melee;
                return true;
            case "ranged":
            case "range":
            case "gun":
            case "far":
                mode = WraithRangeMode.Ranged;
                return true;
            default:
                mode = WraithRangeMode.Auto;
                return false;
        }
    }

    public static bool TryParseUltTimeline(string value, out UIGameSystemSetup.TimeLinePlayType playType)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            playType = UIGameSystemSetup.TimeLinePlayType.none;
            return true;
        }
        switch (value.Trim().ToLowerInvariant())
        {
            case "none":
            case "notl":
            case "short":
            case "off":
                playType = UIGameSystemSetup.TimeLinePlayType.none;
                return true;
            case "full":
            case "tl":
            case "on":
            case "every":
            case "everytime":
                playType = UIGameSystemSetup.TimeLinePlayType.everyTime;
                return true;
            case "once":
            case "dayonce":
                playType = UIGameSystemSetup.TimeLinePlayType.dayOnce;
                return true;
            case "three":
            case "daythree":
                playType = UIGameSystemSetup.TimeLinePlayType.dayThree;
                return true;
            default:
                playType = UIGameSystemSetup.TimeLinePlayType.none;
                return false;
        }
    }

    /// <summary>
    /// Imports a BuildConfig from a live/saved combat log (.sslog.gz or NDJSON .txt)
    /// by reading its Record event. Preserves team order (index 0 = main character).
    /// </summary>
    public static BuildConfig FromCombatLog(string path)
    {
        var (record, seenConfigIds, charEvidence) = ExtractLogData(path);
        if (record == null)
            throw new InvalidOperationException($"No Record event found in combat log '{path}'.");
        if (record["Record"] is JObject nested)
            record = nested;

        bool hasCombatEvents = seenConfigIds.Count > 0;
        var cfg = new BuildConfig { SourceLogPath = path };
        var charsById = new Dictionary<int, JObject>();
        if (record["chars"] is JArray charsArr)
        {
            foreach (var tok in charsArr.OfType<JObject>())
            {
                int cid = tok["charId"]?.Value<int>() ?? tok["id"]?.Value<int>() ?? 0;
                if (cid > 0) charsById[cid] = tok;
            }
        }

        // Order team by record["team"] so index 0 stays the main character.
        var teamOrder = record["team"] is JArray teamArr && teamArr.Count > 0
            ? teamArr.Select(t => t.Value<int>()).Where(id => id > 0).ToList()
            : charsById.Keys.ToList();

        foreach (int cid in teamOrder)
        {
            var cb = new CharacterBuild { Id = cid };
            if (charsById.TryGetValue(cid, out var cObj))
            {
                cb.Level = cObj["level"]?.Value<int>() ?? 90;
                cb.Advance = cObj["advance"]?.Value<int>() ?? 8;
                if (cObj["talent"] != null) cb.Talent = cObj["talent"].Value<int>();
                else if (hasCombatEvents) cb.Talent = InferTalentTierFromEvents(cid, seenConfigIds);
                if (cObj["affinity"] != null)
                    cb.Affinity = cObj["affinity"].Value<int>();
                else if (hasCombatEvents)
                {
                    // Live Record omits affinity. When no 9988xxxx affinity effect appears
                    // in the character's Buff/Effect events or hit acceptance snapshots,
                    // defaulting to 30 would inject phantom Atk%/Atk/Hp effects
                    // (e.g. Suntide Willow in some logs).
                    bool hasAffinityEffect = charEvidence.TryGetValue(cid, out var evidence)
                        && evidence.Any(IsAffinityEffectConfig);
                    if (!hasAffinityEffect) cb.Affinity = 0;
                }

                if (cObj["skills"] is JArray skillsArr)
                {
                    foreach (var sTok in skillsArr.OfType<JArray>())
                    {
                        if (sTok.Count < 2) continue;
                        int slotType = sTok[0].Value<int>();
                        int recLv = sTok[1].Value<int>();
                        int idx = slotType switch { 5 => 0, 2 => 1, 3 => 2, 4 => 3, _ => -1 };
                        if (idx >= 0) cb.Skills[idx] = recLv;
                    }
                }

                if (cObj["pots"] is JArray potsArr)
                {
                    foreach (var pTok in potsArr.OfType<JArray>())
                    {
                        if (pTok.Count < 2) continue;
                        int potId = pTok[0].Value<int>();
                        int recLv = pTok[1].Value<int>();
                        if (potId > 0 && recLv > 0) cfg.Potentials[potId] = recLv;
                    }
                }

                if (cObj["gems"] is JArray gemsArr)
                {
                    foreach (var gTok in gemsArr.OfType<JObject>())
                    {
                        var pending = new PendingGemSlot { Slot = gTok["slot"]?.Value<int>() ?? (cb.ImportedGems.Count + 1) };
                        if (gTok["attrs"] is JArray ga)
                            foreach (var a in ga.OfType<JArray>())
                                if (a.Count > 0 && a[0].Value<int>() > 0)
                                    pending.AttrIds.Add(a[0].Value<int>());
                        if (gTok["effects"] is JArray ge)
                            foreach (var e in ge)
                                if (e.Value<int>() > 0)
                                    pending.EffectIds.Add(e.Value<int>());
                        if (gTok["pots"] is JArray gp)
                            foreach (var p in gp.OfType<JArray>())
                                if (p.Count >= 2)
                                    pending.Pots.Add((p[0].Value<int>(), p[1].Value<int>()));
                        if (gTok["skills"] is JArray gs)
                            foreach (var s in gs.OfType<JArray>())
                                if (s.Count >= 2)
                                    pending.Skills.Add((s[0].Value<int>(), s[1].Value<int>()));
                        cb.ImportedGems.Add(pending);
                    }
                }
            }
            cfg.Team.Add(cb);
        }

        if (record["discs"] is JArray discsArr)
        {
            foreach (var d in discsArr)
            {
                int did = d.Value<int>();
                if (did > 0)
                    cfg.Discs.Add(new DiscBuild { Id = did, Level = 90, Phase = 8, Star = 0 });
            }
        }

        if (record["discStats"] is JArray discStatsArr)
        {
            for (int i = 0; i < discStatsArr.Count; i++)
            {
                if (discStatsArr[i] is not JObject dsObj || dsObj["attrs"] is not JObject attrsObj) continue;
                int did = dsObj["id"]?.Value<int>() ?? 0;
                var target = (did > 0 ? cfg.Discs.FirstOrDefault(x => x.Id == did && x.ImportedAttrs == null) : null)
                    ?? (i < cfg.Discs.Count ? cfg.Discs[i] : null);
                if (target == null) continue;
                var map = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var prop in attrsObj.Properties())
                    map[GameAttributeCatalog.FromRecordAttrKey(prop.Name)] = prop.Value.Value<long>();
                target.ImportedAttrs = map;
            }
        }

        if (record["notes"] is JArray notesArr)
        {
            foreach (var n in notesArr.OfType<JArray>())
            {
                if (n.Count < 2) continue;
                int nid = n[0].Value<int>();
                int cnt = n[1].Value<int>();
                if (nid > 0 && cnt > 0) cfg.Notes[nid] = cnt;
            }
        }

        return cfg;
    }

    /// <summary>
    /// Inspects the first Hit event's DefenderStats for attr 42 (TOUGHNESS_MAX)
    /// and computes the equivalent Dummy 1 toughness percentage relative to template 9078011.
    /// </summary>
    public static int? TryInferToughnessPctFromLog(string path, Assembly hotfixAssembly = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        double observedToughness = 0.0;

        static double ReadToughnessFromSparse(JArray dsArr)
        {
            if (dsArr == null) return 0.0;
            foreach (var tok in dsArr)
            {
                if (tok is JArray row && row.Count >= 2 && row[0].Value<int>() == 42)
                    return row[1].Value<double>();
                if (tok is JObject obj && obj["id"]?.Value<int>() == 42)
                    return obj["origin"]?.Value<double>() ?? 0.0;
            }
            return 0.0;
        }

        try
        {
            if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                using var fs = File.OpenRead(path);
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var sr = new StreamReader(gz);
                var doc = JObject.Parse(sr.ReadToEnd());
                var stPool = doc["pools"]?["st"] as JArray;
                if (doc["events"] is JArray events)
                {
                    foreach (var ev in events.OfType<JObject>())
                    {
                        if ((string)ev["Type"] != "Hit") continue;
                        if (ev["_ds"] != null && stPool != null)
                        {
                            int dsId = ev["_ds"].Value<int>();
                            if (dsId >= 0 && dsId < stPool.Count)
                                observedToughness = ReadToughnessFromSparse(stPool[dsId] as JArray);
                        }
                        else if (ev["DefenderStats"]?["attrs"] is JArray attrs)
                        {
                            observedToughness = ReadToughnessFromSparse(attrs);
                        }
                        break;
                    }
                }
            }
            else
            {
                foreach (var line in File.ReadLines(path))
                {
                    var trimmed = line.Trim();
                    if (!trimmed.StartsWith("{") || !trimmed.Contains("\"Hit\"")) continue;
                    var ev = JObject.Parse(trimmed);
                    if ((string)ev["Type"] != "Hit") continue;
                    observedToughness = ReadToughnessFromSparse(ev["DefenderStats"]?["attrs"] as JArray);
                    break;
                }
            }
        }
        catch { return null; }

        if (observedToughness <= 0.0) return null;

        double baseToughness = 0.0;
        try
        {
            var hdcType = hotfixAssembly?.GetType("HotfixDataController");
            var hdc = hdcType != null ? typeof(Singleton<>).MakeGenericType(hdcType).GetProperty("Instance")?.GetValue(null) : null;
            var getTmpl = hdcType?.GetMethod("GetMonsterValueTemplete", new[] { typeof(long) });
            if (hdc != null && getTmpl != null)
            {
                var row = getTmpl.Invoke(hdc, new object[] { 9078011L }) ?? getTmpl.Invoke(hdc, new object[] { 9078001L });
                var tv = row?.GetType().GetProperty("Toughness")?.GetValue(row);
                if (tv != null) baseToughness = Convert.ToDouble(tv);
            }
        }
        catch { }

        if (baseToughness <= 0.0) baseToughness = 295000000.0;
        return Math.Max(1, (int)Math.Round(observedToughness * 100.0 / baseToughness));
    }

    private static int InferTalentTierFromEvents(int charId, HashSet<int> seenConfigIds)
    {
        int inferred = 0;
        for (int node = 1; node <= 50; node++)
        {
            if (seenConfigIds.Contains(charId * 100000 + 90000 + node * 10))
                inferred = Math.Max(inferred, (node + 9) / 10);
        }
        int keyPrefix = charId * 1000 + 960;
        foreach (int id in seenConfigIds)
        {
            int bucket = id / 100;
            if (bucket >= keyPrefix + 1 && bucket <= keyPrefix + 5)
                inferred = Math.Max(inferred, bucket - keyPrefix);
        }
        return inferred;
    }

    private static bool IsAffinityEffectConfig(int cfgId)
        => cfgId >= 99880000 && cfgId < 99890000;

    private static int ParsePlayerActorId(string actor)
    {
        if (string.IsNullOrEmpty(actor) || !actor.StartsWith("p:", StringComparison.Ordinal)) return 0;
        return int.TryParse(actor.AsSpan(2), out int cid) ? cid : 0;
    }

    private static (JObject Record, HashSet<int> SeenConfigIds, Dictionary<int, HashSet<int>> CharEvidence) ExtractLogData(string path)
    {
        JObject record = null;
        var seenConfigIds = new HashSet<int>();
        var charEvidence = new Dictionary<int, HashSet<int>>();
        JArray efPool = null;
        JArray efLPool = null;

        void AddCharConfig(int cid, int cfgId)
        {
            if (cid <= 0 || cfgId <= 0) return;
            if (!charEvidence.TryGetValue(cid, out var set))
                charEvidence[cid] = set = new HashSet<int>();
            set.Add(cfgId);
        }

        void InspectEvent(JObject ev)
        {
            string type = ev["Type"]?.Value<string>();
            if (record == null && (type == "Record" || type == "Origin"))
            {
                record = ev;
            }
            else if (type == "Buff" || type == "Effect")
            {
                int cfgId = ev["ConfigId"]?.Value<int>() ?? 0;
                if (cfgId > 0)
                {
                    seenConfigIds.Add(cfgId);
                    AddCharConfig(ParsePlayerActorId(ev["Owner"]?.Value<string>()), cfgId);
                }
            }
            else if (type == "Hit")
            {
                int cid = ParsePlayerActorId(ev["Attacker"]?.Value<string>());
                if (cid <= 0) return;
                if (ev["AttackerEffects"] is JObject effObj &&
                    effObj["effects"] is JArray effects)
                {
                    foreach (var e in effects.OfType<JObject>())
                    {
                        int cfgId = e["configId"]?.Value<int>() ?? 0;
                        if (cfgId > 0)
                        {
                            if (IsAffinityEffectConfig(cfgId)) seenConfigIds.Add(cfgId);
                            AddCharConfig(cid, cfgId);
                        }
                    }
                }
                else if (efLPool != null && efPool != null && ev["_ae"] != null)
                {
                    int listId = ev["_ae"].Value<int>();
                    if (listId >= 0 && listId < efLPool.Count && efLPool[listId] is JArray list &&
                        list.Count > 1 && list[1] is JArray ids)
                    {
                        foreach (var idTok in ids)
                        {
                            int idx = idTok.Value<int>();
                            if (idx < 0 || idx >= efPool.Count || efPool[idx] is not JObject efObj) continue;
                            int cfgId = efObj["configId"]?.Value<int>() ?? 0;
                            if (cfgId > 0)
                            {
                                if (IsAffinityEffectConfig(cfgId)) seenConfigIds.Add(cfgId);
                                AddCharConfig(cid, cfgId);
                            }
                        }
                    }
                }
            }
        }

        if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            using var fs = File.OpenRead(path);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var sr = new StreamReader(gz);
            var root = JObject.Parse(sr.ReadToEnd());
            efPool = root["pools"]?["ef"] as JArray;
            efLPool = root["pools"]?["efL"] as JArray;
            if (root["events"] is JArray events)
                foreach (var ev in events.OfType<JObject>())
                    InspectEvent(ev);
            return (record, seenConfigIds, charEvidence);
        }

        foreach (var line in File.ReadLines(path))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("{")) continue;
            if (!trimmed.Contains("\"Record\"") && !trimmed.Contains("\"Origin\"") &&
                !trimmed.Contains("\"Buff\"") && !trimmed.Contains("\"Effect\"") &&
                !trimmed.Contains("\"Hit\""))
                continue;
            try
            {
                InspectEvent(JObject.Parse(trimmed));
            }
            catch (JsonException) { }
        }
        return (record, seenConfigIds, charEvidence);
    }

    public static BuildConfig FromQuickTeam(
        int[] charIds,
        int[] discIds = null,
        Dictionary<int, int> notes = null,
        Dictionary<int, int> potentials = null,
        int level = 90,
        int advance = 8,
        int skillLevel = 10,
        int talent = 5,
        int affinity = 30,
        int discLevel = 90,
        int discPhase = 8,
        int discStar = 0)
    {
        var cfg = new BuildConfig();
        if (charIds != null)
        {
            foreach (var id in charIds)
            {
                cfg.Team.Add(new CharacterBuild
                {
                    Id = id,
                    Level = level,
                    Advance = advance,
                    Skills = new[] { skillLevel, skillLevel, skillLevel, skillLevel },
                    Talent = talent,
                    Affinity = affinity
                });
            }
        }
        if (discIds != null)
        {
            foreach (var id in discIds)
            {
                cfg.Discs.Add(new DiscBuild
                {
                    Id = id,
                    Level = discLevel,
                    Phase = discPhase,
                    Star = discStar
                });
            }
        }
        if (notes != null)
            foreach (var kv in notes) cfg.Notes[kv.Key] = kv.Value;
        if (potentials != null)
            foreach (var kv in potentials) cfg.Potentials[kv.Key] = kv.Value;
        return cfg;
    }

    /// <summary>
    /// Parses Nebula-Record-Builder "Copy All" command blocks:
    ///   build &lt;c1&gt; &lt;c2&gt; &lt;c3&gt; &lt;d1..d6&gt; [potId:lv...] [noteId:cnt...] [@uid]
    ///   disc &lt;discId&gt; lv&lt;L&gt; a&lt;A&gt; c&lt;C&gt; [@uid]
    ///   emblem &lt;charId&gt; &lt;slot1-3&gt; &lt;a1&gt; &lt;a2&gt; &lt;a3&gt; &lt;a4&gt; [@uid]
    ///   c &lt;charId&gt; [lv&lt;L&gt;] [a&lt;A&gt;] s&lt;S&gt; t&lt;T&gt; f&lt;F&gt; [@uid]
    /// </summary>
    public static BuildConfig ParseNebulaCommands(string commandBlock)
    {
        var cfg = new BuildConfig();
        var charById = new Dictionary<int, CharacterBuild>();
        var discById = new Dictionary<int, DiscBuild>();
        bool hasBuildLine = false;
        var deferredAllOverrides = new List<string[]>();

        static void ApplyCharFlags(CharacterBuild cb, string[] tokens, int startIndex)
        {
            for (int i = startIndex; i < tokens.Length; i++)
            {
                var t = tokens[i].ToLowerInvariant();
                if (t.StartsWith("lv") && int.TryParse(t.Substring(2), out int lv)) cb.Level = lv;
                else if (t.StartsWith("a") && int.TryParse(t.Substring(1), out int a)) cb.Advance = a;
                else if (t.StartsWith("s") && int.TryParse(t.Substring(1), out int s)) cb.Skills = new[] { s, s, s, s };
                else if (t.StartsWith("t") && int.TryParse(t.Substring(1), out int tl)) cb.Talent = tl;
                else if (t.StartsWith("f") && int.TryParse(t.Substring(1), out int f)) cb.Affinity = f;
            }
        }

        CharacterBuild GetOrAddChar(int id)
        {
            if (!charById.TryGetValue(id, out var cb))
            {
                cb = new CharacterBuild { Id = id };
                charById[id] = cb;
                cfg.Team.Add(cb);
            }
            return cb;
        }

        DiscBuild GetOrAddDisc(int id)
        {
            if (!discById.TryGetValue(id, out var db))
            {
                db = new DiscBuild { Id = id };
                discById[id] = db;
                cfg.Discs.Add(db);
            }
            return db;
        }

        var lines = (commandBlock ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var parsedLines = new List<string[]>();
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//"))
                continue;
            if (line.StartsWith("/"))
                line = line.Substring(1).Trim();

            var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(t => !t.StartsWith("@"))
                .ToArray();
            if (tokens.Length == 0) continue;
            parsedLines.Add(tokens);
            if (tokens[0].Equals("build", StringComparison.OrdinalIgnoreCase))
                hasBuildLine = true;
        }

        foreach (var tokens in parsedLines)
        {
            string cmd = tokens[0].ToLowerInvariant();
            if (cmd == "build")
            {
                var bareInts = new List<int>();
                for (int i = 1; i < tokens.Length; i++)
                {
                    var tok = tokens[i];
                    if (tok.Contains(':'))
                    {
                        var parts = tok.Split(':', 2);
                        if (int.TryParse(parts[0], out int k) && int.TryParse(parts[1], out int v))
                        {
                            if (k >= 90000 && k < 100000)
                                cfg.Notes[k] = v;
                            else
                                cfg.Potentials[k] = v;
                        }
                    }
                    else if (int.TryParse(tok, out int id))
                    {
                        bareInts.Add(id);
                    }
                }
                // First 3 bare ints (100..999) are chars; 6-digit ints (200000..299999) are discs.
                foreach (var id in bareInts)
                {
                    if (id >= 100 && id < 1000)
                        GetOrAddChar(id);
                    else if (id >= 200000 && id < 300000)
                        GetOrAddDisc(id);
                }
            }
            else if (cmd == "disc" && tokens.Length >= 2 && int.TryParse(tokens[1], out int discId))
            {
                var db = GetOrAddDisc(discId);
                for (int i = 2; i < tokens.Length; i++)
                {
                    var t = tokens[i].ToLowerInvariant();
                    if (t.StartsWith("lv") && int.TryParse(t.Substring(2), out int lv)) db.Level = lv;
                    else if (t.StartsWith("a") && int.TryParse(t.Substring(1), out int a)) db.Phase = a;
                    else if (t.StartsWith("c") && int.TryParse(t.Substring(1), out int c)) db.Star = c;
                    else if (t.StartsWith("s") && int.TryParse(t.Substring(1), out int s)) db.Star = s;
                }
            }
            else if (cmd == "emblem" && tokens.Length >= 3 && int.TryParse(tokens[1], out int embCharId) && int.TryParse(tokens[2], out int slot))
            {
                if (hasBuildLine && !charById.ContainsKey(embCharId))
                    continue;
                var cb = GetOrAddChar(embCharId);
                while (cb.Emblems.Count < slot)
                    cb.Emblems.Add(Array.Empty<int>());
                var affixes = new List<int>();
                for (int i = 3; i < tokens.Length && affixes.Count < 4; i++)
                    if (int.TryParse(tokens[i], out int aid) && aid > 0)
                        affixes.Add(aid);
                if (slot >= 1)
                    cb.Emblems[slot - 1] = affixes.ToArray();
            }
            else if ((cmd == "c" || cmd == "char") && tokens.Length >= 2)
            {
                if (tokens[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    deferredAllOverrides.Add(tokens);
                }
                else if (int.TryParse(tokens[1], out int charId))
                {
                    // Nebula "Copy All" emits 4-star/standard bulk lines; ignore non-team chars when a build line is present.
                    if (hasBuildLine && !charById.ContainsKey(charId))
                        continue;
                    var cb = GetOrAddChar(charId);
                    ApplyCharFlags(cb, tokens, 2);
                }
            }
        }

        // Apply `c all ...` first, then re-apply specific team lines so per-char overrides win.
        if (deferredAllOverrides.Count > 0)
        {
            foreach (var allTokens in deferredAllOverrides)
                foreach (var cb in cfg.Team)
                    ApplyCharFlags(cb, allTokens, 2);

            foreach (var tokens in parsedLines)
            {
                string cmd = tokens[0].ToLowerInvariant();
                if ((cmd == "c" || cmd == "char") && tokens.Length >= 2 && int.TryParse(tokens[1], out int charId) && charById.TryGetValue(charId, out var cb))
                    ApplyCharFlags(cb, tokens, 2);
            }
        }

        return cfg;
    }

    public static ComputedBuild ComputeBuild(BuildConfig config, Assembly hotfixAssembly)
    {
        var hdcType = hotfixAssembly.GetType("HotfixDataController")
            ?? throw new InvalidOperationException("HotfixDataController not found in Hotfix assembly");
        var hdc = typeof(Singleton<>).MakeGenericType(hdcType).GetProperty("Instance")!.GetValue(null)!;

        var getAttrM = hdcType.GetMethod("GetAttribute", new[] { typeof(string) });
        var getCharM = hdcType.GetMethod("GetCharacter", new[] { typeof(int) });
        var getDiscM = hdcType.GetMethod("GetDisc", new[] { typeof(int) });
        var getDiscExtraM = hdcType.GetMethod("GetDiscExtraAttribute", new[] { typeof(string) });
        var getDiscCompM = hdcType.GetMethod("GetDiscCompositeAttribute", new[] { typeof(string) });
        var getSecSkillM = hdcType.GetMethod("GetSecondarySkill", new[] { typeof(int) });
        var getNoteM = hdcType.GetMethod("GetSubNoteSkill", new[] { typeof(int) });
        var getPotM = hdcType.GetMethod("GetPotential", new[] { typeof(int) });
        var getRankM = hdcType.GetMethod("GetStarTowerBuildRank", new[] { typeof(int) });
        var getEmblemM = hdcType.GetMethod("GetCharGemAttrValue", new[] { typeof(int) });
        var getSkillM = hdcType.GetMethod("GetSkill", new[] { typeof(int) });
        var getAffinityTemplateM = hdcType.GetMethod("GetCharAffinityTemplate", new[] { typeof(int) });

        var result = new ComputedBuild { Config = config };

        // 0. Infer disc (Level, Phase, Star) from logged discStats when imported from a combat log.
        foreach (var d in config.Discs.Take(6))
        {
            if (d.ImportedAttrs == null || d.ImportedAttrs.Count == 0) continue;
            var discRow = getDiscM?.Invoke(hdc, new object[] { d.Id });
            if (discRow == null) continue;
            int attrBaseGroup = GetInt(discRow, "AttrBaseGroupId");
            if (attrBaseGroup <= 0) continue;
            int attrExtraGroup = GetInt(discRow, "AttrExtraGroupId");
            bool hasLoggedAtk = d.ImportedAttrs.TryGetValue("Atk", out long loggedAtk);

            bool matched = false;
            for (int phase = 8; phase >= 0 && !matched; phase--)
            {
                for (int level = 90; level >= 1 && !matched; level--)
                {
                    var baseRow = getAttrM?.Invoke(hdc, new object[] { ((long)attrBaseGroup * 1000 + phase * 100 + level).ToString() });
                    if (baseRow == null) continue;
                    var candidate = new Dictionary<string, long>(StringComparer.Ordinal);
                    AddAttributeRow(candidate, baseRow);

                    bool nonAtkMatch = true;
                    foreach (var kv in d.ImportedAttrs)
                    {
                        if (kv.Key == "Atk") continue;
                        if (candidate.GetValueOrDefault(kv.Key) != kv.Value)
                        {
                            nonAtkMatch = false;
                            break;
                        }
                    }
                    if (!nonAtkMatch) continue;

                    long baseAtk = candidate.GetValueOrDefault("Atk");
                    if (!hasLoggedAtk || baseAtk == loggedAtk)
                    {
                        d.Phase = phase; d.Level = level; d.Star = 0;
                        matched = true;
                    }
                    else if (attrExtraGroup > 0)
                    {
                        for (int star = 1; star <= 5; star++)
                        {
                            var extraRow = getDiscExtraM?.Invoke(hdc, new object[] { ((long)attrExtraGroup * 10 + star).ToString() });
                            if (extraRow == null) continue;
                            var extra = new Dictionary<string, long>(StringComparer.Ordinal);
                            AddAttributeRow(extra, extraRow);
                            if (baseAtk + extra.GetValueOrDefault("Atk") == loggedAtk)
                            {
                                d.Phase = phase; d.Level = level; d.Star = star;
                                matched = true;
                                break;
                            }
                        }
                    }
                }
            }
        }

        // 1. Derive active SecondarySkills from Main discs (indices 0..2) + Note counts.
        var mainDiscs = config.Discs.Take(3).ToList();
        var subDiscs = config.Discs.Skip(3).Take(3).ToList();
        var secSkillMap = TryGetTableMap(hdcType, hdc, "SecondarySkill");
        var mainSkillMap = TryGetTableMap(hdcType, hdc, "MainSkill");
        var affinityLevelMap = TryGetTableMap(hdcType, hdc, "AffinityLevel");
        var talentGroupMap = TryGetTableMap(hdcType, hdc, "TalentGroup");
        var talentMap = TryGetTableMap(hdcType, hdc, "Talent");
        foreach (var d in mainDiscs)
        {
            var discRow = getDiscM?.Invoke(hdc, new object[] { d.Id });
            if (discRow == null) continue;
            var discInfo = new ComputedDiscInfo { Id = d.Id, Level = d.Level, Script = GetString(discRow, "SkillScript") };
            foreach (var gField in new[] { "SecondarySkillGroupId1", "SecondarySkillGroupId2" })
            {
                int groupId = GetInt(discRow, gField);
                if (groupId <= 0) continue;
                int bestId = FindHighestActiveSecondarySkill(secSkillMap, groupId, config.Notes);
                if (bestId > 0)
                {
                    result.ActiveSecondarySkillIds.Add(bestId);
                    var skill = getSecSkillM?.Invoke(hdc, new object[] { bestId });
                    if (skill != null) discInfo.Skills.Add((bestId, GetInt(skill, "Level")));
                }
            }
            int mainGroup = GetInt(discRow, "MainSkillGroupId");
            if (mainGroup > 0)
            {
                var main = FindMainSkill(mainSkillMap, mainGroup, d.Star + 1)
                    ?? throw new InvalidOperationException($"Main skill missing for disc {d.Id}, group {mainGroup}, level {d.Star + 1}.");
                discInfo.Skills.Add((GetInt(main, "Id"), 1));
                discInfo.MainEffectIds.AddRange(GetIntList(main, "EffectId").Where(id => id > 0));
            }
            result.MainDiscs.Add(discInfo);
        }

        // 2. Compute Build Score & Build Rank.
        int score = 0;
        foreach (var kv in config.Notes) score += kv.Value * 15;
        foreach (var secId in result.ActiveSecondarySkillIds)
        {
            var secRow = getSecSkillM?.Invoke(hdc, new object[] { secId });
            if (secRow != null) score += GetInt(secRow, "Score");
        }
        foreach (var kv in config.Potentials)
        {
            var potRow = getPotM?.Invoke(hdc, new object[] { kv.Key });
            if (potRow != null && kv.Value > 0 && config.Team.Any(c => c.Id == GetInt(potRow, "CharId")))
            {
                var scores = GetIntList(potRow, "BuildScore").ToArray();
                if (kv.Value <= scores.Length) score += scores[kv.Value - 1];
            }
        }
        result.BuildScore = score;

        object buildRankRow = null;
        var rankMap = TryGetTableMap(hdcType, hdc, "StarTowerBuildRank");
        if (rankMap != null)
        {
            int bestGrade = -1;
            foreach (var entry in rankMap.Values)
            {
                int minGrade = GetInt(entry, "MinGrade");
                if (score >= minGrade && minGrade > bestGrade)
                {
                    bestGrade = minGrade;
                    buildRankRow = entry;
                }
            }
        }
        if (buildRankRow != null)
            result.BuildRankId = GetInt(buildRankRow, "Id");

        // Precompute Disc base + extra attribute sum (all 6 equipped discs).
        var discAttrSum = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var d in config.Discs.Take(6))
        {
            var discRow = getDiscM?.Invoke(hdc, new object[] { d.Id });
            if (discRow == null) continue;
            var perDisc = new Dictionary<string, long>(StringComparer.Ordinal);
            result.DiscStats.Add((d.Id, perDisc));
            int attrBaseGroup = GetInt(discRow, "AttrBaseGroupId");
            if (attrBaseGroup > 0)
            {
                string key = ((long)attrBaseGroup * 1000 + d.Phase * 100 + d.Level).ToString();
                var baseRow = getAttrM?.Invoke(hdc, new object[] { key });
                AddAttributeRow(discAttrSum, baseRow);
                AddAttributeRow(perDisc, baseRow);
            }
            int attrExtraGroup = GetInt(discRow, "AttrExtraGroupId");
            if (d.Star > 0 && attrExtraGroup > 0)
            {
                string key = ((long)attrExtraGroup * 10 + d.Star).ToString();
                var extraRow = getDiscExtraM?.Invoke(hdc, new object[] { key });
                AddAttributeRow(discAttrSum, extraRow);
                AddAttributeRow(perDisc, extraRow);
            }
        }

        // Precompute Build Rank base attribute row.
        var rankAttrSum = new Dictionary<string, long>(StringComparer.Ordinal);
        if (buildRankRow != null)
        {
            int rg = GetInt(buildRankRow, "AttrBaseGroupId");
            int rl = GetInt(buildRankRow, "Level");
            if (rg > 0)
            {
                string key = ((long)rg * 100000 + rl).ToString();
                AddAttributeRow(rankAttrSum, getAttrM?.Invoke(hdc, new object[] { key }));
            }
        }

        // 3. Per-character CalCharacterAttrBattle.
        foreach (var cb in config.Team)
        {
            var cs = new ComputedCharacterStats
            {
                CharId = cb.Id,
                Level = cb.Level,
                Advance = cb.Advance,
                EffectiveSkills = (int[])cb.Skills.Clone()
            };

            // Nebula's t0..t5 command activates nodes 1..10 and 16 of each
            // selected 16-node talent tier.
            var talentPotentialBonuses = new Dictionary<int, int>();
            var charRow = getCharM?.Invoke(hdc, new object[] { cb.Id });
            var skillIds = charRow == null ? Array.Empty<int>() : new[]
            {
                GetInt(charRow, "NormalAtkId"), GetInt(charRow, "SkillId"),
                GetInt(charRow, "AssistSkillId"), GetInt(charRow, "UltimateId")
            };
            var talentGroups = new HashSet<int>();
            if (talentGroupMap != null)
                foreach (var group in talentGroupMap.Values)
                    if (group != null && GetInt(group, "CharId") == cb.Id)
                        talentGroups.Add(GetInt(group, "Id"));
            if (talentMap != null)
            {
                foreach (var talent in talentMap.Values)
                {
                    if (talent == null || !talentGroups.Contains(GetInt(talent, "GroupId"))) continue;
                    int index = GetInt(talent, "Index");
                    int node = (index - 1) % 16 + 1;
                    bool active = index > 0 && (index - 1) / 16 < Math.Clamp(cb.Talent, 0, 5) && (node <= 10 || node == 16);
                    int fate = GetInt(talent, "Type") == 1 ? GetInt(talent, "SubType") : 0;
                    if (fate > 0 && fate <= 5)
                    {
                        while (cs.TalentKeyNodes.Count < fate) cs.TalentKeyNodes.Add(false);
                        cs.TalentKeyNodes[fate - 1] = active;
                    }
                    if (!active) continue;
                    foreach (int effectId in GetIntList(talent, "EffectId"))
                        if (effectId > 0)
                            result.Phase2Effects.Add(new ActorEffectEntry { CharId = cb.Id, EffectId = effectId, Source = $"talent:{GetInt(talent, "Id")}" });
                    int enhancedSkill = GetInt(talent, "EnhanceSkillId");
                    for (int i = 0; i < skillIds.Length && i < cs.EffectiveSkills.Length; i++)
                        if (enhancedSkill > 0 && skillIds[i] == enhancedSkill)
                            cs.EffectiveSkills[i] += GetInt(talent, "EnhanceSkillLevel");
                    int enhancedPotential = GetInt(talent, "EnhancePotentialId");
                    if (enhancedPotential > 0)
                        talentPotentialBonuses[enhancedPotential] = talentPotentialBonuses.GetValueOrDefault(enhancedPotential) + GetInt(talent, "EnhancePotentialLevel");
                }
            }

            // Character base row: Attribute[charId * 100000 + advance * 1000 + level]
            string charAttrKey = ((long)cb.Id * 100000 + cb.Advance * 1000 + cb.Level).ToString();
            AddAttributeRow(cs.RawAttrs, getAttrM?.Invoke(hdc, new object[] { charAttrKey }));
            if (charRow != null)
            {
                cs.RawAttrs["EnergyConvRatio"] = GetLong(charRow, "EnergyConvRatio");
                cs.RawAttrs["EnergyEfficiency"] = GetLong(charRow, "EnergyEfficiency");
            }

            foreach (var kv in cs.RawAttrs) cs.BaseAttrs[kv.Key] = kv.Value;
            for (int i = 0; i < 4 && i < skillIds.Length && skillIds[i] > 0; i++)
            {
                var skillRow = getSkillM?.Invoke(hdc, new object[] { skillIds[i] });
                int maxLv = skillRow == null ? 0 : GetInt(skillRow, "MaxLevel");
                if (maxLv > 0) cs.SkillMax[i] = maxLv;
            }

            // + All 6 equipped discs
            foreach (var kv in discAttrSum)
            {
                cs.RawAttrs[kv.Key] = cs.Get(kv.Key) + kv.Value;
                cs.DiscAttrs[kv.Key] = kv.Value;
            }

            // + Build Rank base
            foreach (var kv in rankAttrSum)
            {
                cs.RawAttrs[kv.Key] = cs.Get(kv.Key) + kv.Value;
                cs.BuildAttrs[kv.Key] = kv.Value;
            }

            // Equipment affixes can add base attributes, skill/potential levels, or effects.
            var emblemSlots = cb.Emblems;
            if ((emblemSlots == null || emblemSlots.Count == 0) && cb.ImportedGems.Count > 0)
            {
                var gemTable = TryGetTableMap(hdcType, hdc, "CharGemAttrValue");
                emblemSlots = ResolveImportedGems(cb.ImportedGems, gemTable);
            }
            var emblemAttributes = new Dictionary<string, decimal>(StringComparer.Ordinal);
            int gemSlot = 0;
            foreach (var slotArr in emblemSlots)
            {
                gemSlot++;
                if (slotArr == null) continue;
                var gemAttrs = new JArray();
                var gemEffects = new JArray();
                var gemPots = new JArray();
                var gemSkills = new JArray();
                var gemOrder = new JArray();
                foreach (int embId in slotArr)
                {
                    if (embId <= 0) continue;
                    var row = getEmblemM?.Invoke(hdc, new object[] { embId })
                        ?? throw new InvalidOperationException($"Emblem affix {embId} was not found.");
                    var type = (EmblemAttrType)GetInt(row, "AttrType");
                    int subtype = GetInt(row, "AttrTypeFirstSubtype");
                    var parameter = (EmblemAttrParameter)GetInt(row, "AttrTypeSecondSubtype");
                    gemOrder.Add(embId);
                    if (type == EmblemAttrType.PotentialLevel || type == EmblemAttrType.SkillLevel || ((type == EmblemAttrType.BaseAttribute || type == EmblemAttrType.EnergyAttribute) && parameter == EmblemAttrParameter.StatValue))
                    {
                        if (!decimal.TryParse(GetString(row, "Value"), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value))
                            throw new InvalidOperationException($"Emblem affix {embId} has an invalid value.");
                        if (type == EmblemAttrType.PotentialLevel || type == EmblemAttrType.SkillLevel)
                        {
                            if (value != decimal.Truncate(value))
                                throw new InvalidOperationException($"Emblem affix {embId} has a fractional level bonus.");
                            int bonus = checked((int)value);
                            if (type == EmblemAttrType.PotentialLevel)
                            {
                                gemPots.Add(new JArray(subtype, bonus));
                                int potentialId = checked(500000 + cb.Id * 100 + subtype);
                                talentPotentialBonuses[potentialId] = talentPotentialBonuses.GetValueOrDefault(potentialId) + bonus;
                            }
                            else
                            {
                                int index = subtype - 1;
                                if (index < 0 || index >= cs.EffectiveSkills.Length || index >= skillIds.Length || skillIds[index] <= 0)
                                    throw new InvalidOperationException($"Emblem affix {embId} refers to an invalid skill slot {subtype}.");
                                gemSkills.Add(new JArray(subtype, bonus));
                                cs.EffectiveSkills[index] += bonus;
                            }
                        }
                        else
                        {
                            (string Name, bool Percent) attr;
                            if (type == EmblemAttrType.EnergyAttribute && GameAttributeCatalog.TryGetEnergyAttribute(subtype, out attr))
                            {
                            }
                            else if (type != EmblemAttrType.BaseAttribute || !GameAttributeCatalog.TryGetEmblemAttribute(subtype, out attr))
                                throw new InvalidOperationException($"Emblem affix {embId} has unsupported base attribute {(int)type}/{subtype}.");
                            // Config values are scaled by 10,000 for percentage attributes on RawAttrs;
                            // live-game Record logs emit CfgValue = Value * 10,000 for both flat and percent attrs.
                            decimal scaled = value * (attr.Percent ? 10000m : 1m);
                            emblemAttributes[attr.Name] = emblemAttributes.GetValueOrDefault(attr.Name) + scaled;
                            gemAttrs.Add(new JArray(embId, (double)(value * 10000m), (double)value));
                        }
                    }
                    else if (type == EmblemAttrType.BaseAttribute || type == EmblemAttrType.EnergyAttribute)
                    {
                        int effectId = GetInt(row, "EffectId");
                        if (effectId > 0)
                        {
                            gemEffects.Add(effectId);
                            result.Phase2Effects.Add(new ActorEffectEntry { CharId = cb.Id, EffectId = effectId, Source = $"emblem:{embId}" });
                        }
                    }
                }
                if (gemOrder.Count > 0)
                    cs.Gems.Add(new JObject
                    {
                        ["slot"] = gemSlot,
                        ["attrs"] = gemAttrs,
                        ["effects"] = gemEffects,
                        ["pots"] = gemPots,
                        ["skills"] = gemSkills,
                        ["affixOrder"] = gemOrder
                    });
            }
            foreach (var kv in emblemAttributes)
            {
                long add = checked((long)decimal.Floor(kv.Value));
                cs.RawAttrs[kv.Key] = checked(cs.Get(kv.Key) + add);
            }

            // Potentials belong to individual characters, not the whole team.
            foreach (var kv in config.Potentials)
            {
                var potential = getPotM?.Invoke(hdc, new object[] { kv.Key });
                if (potential == null || kv.Value <= 0 || GetInt(potential, "CharId") != cb.Id) continue;
                cs.EffectivePotentials[kv.Key] = kv.Value + talentPotentialBonuses.GetValueOrDefault(kv.Key);
                for (int i = 1; i <= 4; i++)
                {
                    int effectId = GetInt(potential, $"EffectId{i}");
                    if (effectId > 0)
                        result.Phase2Effects.Add(new ActorEffectEntry { CharId = cb.Id, EffectId = effectId, Level = cs.EffectivePotentials[kv.Key], Source = $"potential:{kv.Key}" });
                }
            }

            var affinityTemplate = getAffinityTemplateM?.Invoke(hdc, new object[] { cb.Id });
            if (affinityTemplate != null && affinityLevelMap != null)
            {
                int templateId = GetInt(affinityTemplate, "TemplateId");
                foreach (var row in affinityLevelMap.Values)
                {
                    if (row == null || GetInt(row, "TemplateId") != templateId || GetInt(row, "AffinityLevel_") != cb.Affinity) continue;
                    foreach (int effectId in GetIntList(row, "Effect"))
                        if (effectId > 0)
                            result.Phase2Effects.Add(new ActorEffectEntry { CharId = cb.Id, EffectId = effectId, Source = $"affinity:{cb.Affinity}" });
                }
            }

            result.Characters.Add(cs);
        }

        // 4. Team-wide Phase 2 effects (Main discs: MainSkill + SecondarySkill + Composite; Sub discs: Composite only; Notes).
        foreach (var cb in config.Team)
        {
            foreach (var d in mainDiscs)
            {
                var discInfo = result.MainDiscs.FirstOrDefault(x => x.Id == d.Id);
                if (discInfo == null) continue;
                foreach (var eid in discInfo.MainEffectIds)
                    result.Phase2Effects.Add(new ActorEffectEntry { CharId = cb.Id, EffectId = eid, Source = $"mainDisc:{d.Id}" });
                AddCompositeEffect(result.Phase2Effects, hdc, cb.Id, d, getDiscM, getDiscCompM);
            }
            foreach (var d in subDiscs)
                AddCompositeEffect(result.Phase2Effects, hdc, cb.Id, d, getDiscM, getDiscCompM);

            foreach (var secId in result.ActiveSecondarySkillIds)
            {
                var sec = getSecSkillM?.Invoke(hdc, new object[] { secId });
                if (sec == null) continue;
                foreach (var eid in GetIntList(sec, "EffectId"))
                    if (eid > 0)
                        result.Phase2Effects.Add(new ActorEffectEntry { CharId = cb.Id, EffectId = eid, Source = $"secondarySkill:{secId}" });
            }

            foreach (var kv in config.Notes)
            {
                var note = getNoteM?.Invoke(hdc, new object[] { kv.Key });
                if (note == null) continue;
                foreach (var eid in GetIntList(note, "EffectId"))
                    if (eid > 0)
                        result.Phase2Effects.Add(new ActorEffectEntry { CharId = cb.Id, EffectId = eid, Level = kv.Value, Source = $"note:{kv.Key}" });
            }
        }

        return result;
    }

    public static string BuildRecordJson(ComputedBuild computed)
    {
        static JObject Attrs(Dictionary<string, long> d)
            => new JObject(d.Select(kv => new KeyValuePair<string, long>(GameAttributeCatalog.ToRecordAttrKey(kv.Key), kv.Value))
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new JProperty(kv.Key, kv.Value)));

        var pct = new JObject();
        foreach (var a in GameAttributeCatalog.EmblemAttributes.Values)
            if (a.Percent) pct[GameAttributeCatalog.ToRecordAttrKey(a.Name)] = true;
        pct["EnergyConvRatio"] = true;
        pct["EnergyEfficiency"] = true;

        var chars = new JArray();
        foreach (var cb in computed.Config.Team)
        {
            var cs = computed.Characters.FirstOrDefault(c => c.CharId == cb.Id);
            var pots = new JArray();
            if (cs != null)
                foreach (var kv in cs.EffectivePotentials.OrderBy(k => k.Key))
                {
                    int recordLv = computed.Config.Potentials.GetValueOrDefault(kv.Key);
                    pots.Add(new JArray(kv.Key, recordLv, kv.Value));
                }
            var skills = new JArray();
            for (int i = 0; i < 4; i++)
            {
                int rec = i < cb.Skills.Length ? cb.Skills[i] : 1;
                int eff = cs != null && i < cs.EffectiveSkills.Length ? cs.EffectiveSkills[i] : rec;
                int max = cs != null && i < cs.SkillMax.Length ? cs.SkillMax[i] : 10;
                skills.Add(new JArray((int)SkillSlotOrder.RecordSlots[i], rec, eff, max));
            }
            chars.Add(new JObject
            {
                ["charId"] = cb.Id,
                ["level"] = cb.Level,
                ["advance"] = cb.Advance,
                ["base"] = Attrs(cs?.BaseAttrs ?? new()),
                ["disc"] = Attrs(cs?.DiscAttrs ?? new()),
                ["build"] = Attrs(cs?.BuildAttrs ?? new()),
                ["pots"] = pots,
                ["skills"] = skills,
                ["gems"] = new JArray(cs?.Gems ?? new List<JObject>()),
                ["talent"] = cb.Talent,
                ["affinity"] = cb.Affinity
            });
        }

        var obj = new JObject
        {
            ["mode"] = "bossblitz",
            ["ifp"] = 0.0001,
            ["pct"] = pct,
            ["team"] = new JArray(computed.Config.Team.Select(c => c.Id)),
            ["discs"] = new JArray(computed.Config.Discs.Select(d => d.Id)),
            ["secondarySkills"] = new JArray(computed.ActiveSecondarySkillIds),
            ["notes"] = new JArray(computed.Config.Notes.Select(kv => new JArray(kv.Key, kv.Value))),
            ["discStats"] = new JArray(computed.DiscStats.Select(d => new JObject
            {
                ["id"] = d.Id.ToString(),
                ["attrs"] = Attrs(d.Attrs)
            })),
            ["chars"] = chars,
            ["score"] = computed.BuildScore,
            ["rankId"] = computed.BuildRankId
        };
        return obj.ToString(Formatting.None);
    }

    public static string DumpCatalogJson(Assembly hotfixAssembly)
    {
        var hdcType = hotfixAssembly.GetType("HotfixDataController")
            ?? throw new InvalidOperationException("HotfixDataController not found in Hotfix assembly");
        var hdc = typeof(Singleton<>).MakeGenericType(hdcType).GetProperty("Instance")!.GetValue(null)!;

        IDictionary RequireTable(string name)
            => TryGetTableMap(hdcType, hdc, name)
               ?? throw new InvalidOperationException($"Table '{name}' not found or could not be loaded from HotfixDataController.");

        static IEnumerable<object> SortedRows(IDictionary map)
            => map.Values.Cast<object>().Where(r => r != null).OrderBy(r => GetInt(r, "Id"));

        var characters = new JArray(SortedRows(RequireTable("Character")).Select(r => new JObject
        {
            ["id"] = GetInt(r, "Id"),
            ["visible"] = GetBool(r, "Visible"),
            ["available"] = GetBool(r, "Available"),
            ["eet"] = GetInt(r, "EET"),
            ["grade"] = GetInt(r, "Grade"),
            ["defaultSkinId"] = GetInt(r, "DefaultSkinId"),
            ["normalAtkId"] = GetInt(r, "NormalAtkId"),
            ["skillId"] = GetInt(r, "SkillId"),
            ["assistSkillId"] = GetInt(r, "AssistSkillId"),
            ["ultimateId"] = GetInt(r, "UltimateId")
        }));

        var charPotentials = new JArray(SortedRows(RequireTable("CharPotential")).Select(r => new JObject
        {
            ["id"] = GetInt(r, "Id"),
            ["masterSpecific"] = new JArray(GetIntList(r, "MasterSpecificPotentialIds")),
            ["masterNormal"] = new JArray(GetIntList(r, "MasterNormalPotentialIds")),
            ["assistSpecific"] = new JArray(GetIntList(r, "AssistSpecificPotentialIds")),
            ["assistNormal"] = new JArray(GetIntList(r, "AssistNormalPotentialIds")),
            ["common"] = new JArray(GetIntList(r, "CommonPotentialIds"))
        }));

        var potentials = new JArray(SortedRows(RequireTable("Potential")).Select(r =>
        {
            var effs = new JArray();
            for (int i = 1; i <= 4; i++)
            {
                int eid = GetInt(r, $"EffectId{i}");
                if (eid > 0) effs.Add(eid);
            }
            return new JObject
            {
                ["id"] = GetInt(r, "Id"),
                ["charId"] = GetInt(r, "CharId"),
                ["build"] = GetInt(r, "Build"),
                ["branchType"] = GetInt(r, "BranchType"),
                ["maxLevel"] = GetInt(r, "MaxLevel"),
                ["effectIds"] = effs
            };
        }));

        var discs = new JArray(SortedRows(RequireTable("Disc")).Select(r => new JObject
        {
            ["id"] = GetInt(r, "Id"),
            ["visible"] = GetBool(r, "Visible"),
            ["available"] = GetBool(r, "Available"),
            ["eet"] = GetInt(r, "EET"),
            ["mainSkillGroupId"] = GetInt(r, "MainSkillGroupId"),
            ["secondarySkillGroupId1"] = GetInt(r, "SecondarySkillGroupId1"),
            ["secondarySkillGroupId2"] = GetInt(r, "SecondarySkillGroupId2"),
            ["skillScript"] = GetString(r, "SkillScript")
        }));

        var notes = new JArray(SortedRows(RequireTable("SubNoteSkill")).Select(r => new JObject
        {
            ["id"] = GetInt(r, "Id"),
            ["effectIds"] = new JArray(GetIntList(r, "EffectId").Where(id => id > 0))
        }));

        var secondarySkills = new JArray(SortedRows(RequireTable("SecondarySkill")).Select(r => new JObject
        {
            ["id"] = GetInt(r, "Id"),
            ["groupId"] = GetInt(r, "GroupId"),
            ["level"] = GetInt(r, "Level"),
            ["needSubNoteSkills"] = GetString(r, "NeedSubNoteSkills")
        }));

        var mainSkills = new JArray(SortedRows(RequireTable("MainSkill")).Select(r => new JObject
        {
            ["id"] = GetInt(r, "Id"),
            ["groupId"] = GetInt(r, "GroupId"),
            ["level"] = GetInt(r, "Level")
        }));

        var skills = new JArray(SortedRows(RequireTable("Skill")).Select(r => new JObject
        {
            ["id"] = GetInt(r, "Id"),
            ["type"] = GetInt(r, "Type")
        }));

        return new JObject
        {
            ["characters"] = characters,
            ["charPotentials"] = charPotentials,
            ["potentials"] = potentials,
            ["discs"] = discs,
            ["notes"] = notes,
            ["secondarySkills"] = secondarySkills,
            ["mainSkills"] = mainSkills,
            ["skills"] = skills
        }.ToString(Formatting.Indented);
    }

    private static void AddCompositeEffect(List<ActorEffectEntry> list, object hdc, int charId, DiscBuild disc, MethodInfo getDiscM, MethodInfo getCompM)
    {
        if (getCompM == null || getDiscM == null || hdc == null || disc == null) return;
        var discRow = getDiscM.Invoke(hdc, new object[] { disc.Id });
        if (discRow == null) return;
        int attrBaseGroup = GetInt(discRow, "AttrBaseGroupId");
        if (attrBaseGroup <= 0) return;
        string key = ((long)attrBaseGroup * 1000 + disc.Phase * 100 + disc.Level).ToString();
        var comp = getCompM.Invoke(hdc, new object[] { key });
        if (comp == null) return;
        foreach (var eid in GetIntList(comp, "EffectId"))
            if (eid > 0)
                list.Add(new ActorEffectEntry { CharId = charId, EffectId = eid, Source = $"discComposite:{disc.Id}:{key}" });
    }

    private static void AddAttributeRow(Dictionary<string, long> target, object row)
    {
        if (row == null) return;
        foreach (var k in GameAttributeCatalog.NumericAttrKeys)
        {
            string sourceName = GameAttributeCatalog.ToRecordAttrKey(k);
            long v = GetLong(row, sourceName);
            if (v != 0)
                target[k] = (target.TryGetValue(k, out var cur) ? cur : 0L) + v;
        }
    }

    private static int FindHighestActiveSecondarySkill(IDictionary map, int groupId, Dictionary<int, int> notes)
    {
        if (map == null) return 0;
        int bestLv = -1;
        int bestId = 0;
        foreach (var row in map.Values)
        {
            if (row == null) continue;
            if (GetInt(row, "GroupId") != groupId) continue;
            string reqJson = GetString(row, "NeedSubNoteSkills");
            if (!MeetsNoteRequirements(reqJson, notes)) continue;
            int lv = GetInt(row, "Level");
            if (lv > bestLv)
            {
                bestLv = lv;
                bestId = GetInt(row, "Id");
            }
        }
        return bestId;
    }

    private static object FindMainSkill(IDictionary map, int groupId, int level)
    {
        if (map == null) return null;
        foreach (var row in map.Values)
            if (row != null && GetInt(row, "GroupId") == groupId && GetInt(row, "Level") == level)
                return row;
        return null;
    }

    private static bool MeetsNoteRequirements(string reqJson, Dictionary<int, int> notes)
    {
        if (string.IsNullOrWhiteSpace(reqJson) || reqJson == "{}") return true;
        try
        {
            var req = JObject.Parse(reqJson);
            foreach (var prop in req.Properties())
            {
                if (!int.TryParse(prop.Name, out int noteId)) continue;
                int needed = prop.Value.Value<int>();
                int have = notes.TryGetValue(noteId, out var c) ? c : 0;
                if (have < needed) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<int[]> ResolveImportedGems(List<PendingGemSlot> imported, IDictionary gemTable)
    {
        if (gemTable == null)
            throw new InvalidOperationException("CharGemAttrValue table could not be loaded to resolve imported gems.");

        int FindAffix(Func<object, bool> predicate, string desc)
        {
            foreach (var row in gemTable.Values)
            {
                if (row != null && predicate(row))
                    return GetInt(row, "Id");
            }
            throw new InvalidOperationException($"Could not resolve imported gem {desc} in CharGemAttrValue.");
        }

        bool IntValEquals(object row, int expected)
            => decimal.TryParse(GetString(row, "Value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v == expected;

        var result = new List<int[]>();
        foreach (var gem in imported.OrderBy(g => g.Slot))
        {
            while (result.Count < gem.Slot - 1) result.Add(Array.Empty<int>());
            var ids = new List<int>(gem.AttrIds);
            foreach (int effId in gem.EffectIds)
                ids.Add(FindAffix(r => { var t = (EmblemAttrType)GetInt(r, "AttrType"); return (t == EmblemAttrType.BaseAttribute || t == EmblemAttrType.EnergyAttribute) && GetInt(r, "EffectId") == effId; }, $"effect {effId}"));
            foreach (var (subtype, bonus) in gem.Pots)
                ids.Add(FindAffix(r => (EmblemAttrType)GetInt(r, "AttrType") == EmblemAttrType.PotentialLevel && GetInt(r, "AttrTypeFirstSubtype") == subtype && IntValEquals(r, bonus), $"pot ({subtype}, +{bonus})"));
            foreach (var (slot, bonus) in gem.Skills)
                ids.Add(FindAffix(r => (EmblemAttrType)GetInt(r, "AttrType") == EmblemAttrType.SkillLevel && GetInt(r, "AttrTypeFirstSubtype") == slot && IntValEquals(r, bonus), $"skill ({slot}, +{bonus})"));
            result.Add(ids.ToArray());
        }
        return result;
    }

    private static IDictionary TryGetTableMap(Type hdcType, object hdc, string tableName)
    {
        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        IDictionary FindMap()
        {
            foreach (var fieldName in new[] { $"dic_{tableName}", $"_{tableName}Dic", $"{tableName}_Map", $"m_{tableName}" })
            {
                var f = hdcType.GetField(fieldName, bf);
                if (f?.GetValue(hdc) is IDictionary d) return d;
            }
            foreach (var f in hdcType.GetFields(bf))
            {
                if (f.GetValue(hdc) is not IDictionary d) continue;
                string stripped = f.Name;
                if (stripped.StartsWith("dic_", StringComparison.OrdinalIgnoreCase)) stripped = stripped.Substring(4);
                else if (stripped.StartsWith("m_", StringComparison.OrdinalIgnoreCase)) stripped = stripped.Substring(2);
                else if (stripped.StartsWith("_")) stripped = stripped.Substring(1);
                if (stripped.EndsWith("_Map", StringComparison.OrdinalIgnoreCase)) stripped = stripped.Substring(0, stripped.Length - 4);
                else if (stripped.EndsWith("Dic", StringComparison.OrdinalIgnoreCase)) stripped = stripped.Substring(0, stripped.Length - 3);
                if (stripped.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
            return null;
        }

        var existing = FindMap();
        if (existing != null) return existing;
        var loadM = hdcType.GetMethod($"Load{tableName}Bin", bf) ?? hdcType.GetMethod($"Load{tableName}", bf);
        if (loadM != null && loadM.GetParameters().Length == 0)
            loadM.Invoke(hdc, null);
        return FindMap();
    }

    private static bool GetBool(object obj, string propName)
    {
        var p = obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        return p?.GetValue(obj) is bool b && b;
    }

    private static int GetInt(object obj, string propName)
    {
        var p = obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        if (p == null) return 0;
        var val = p.GetValue(obj);
        return val is int i ? i : (val is long l ? (int)l : 0);
    }

    private static long GetLong(object obj, string propName)
    {
        var p = obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        if (p == null) return 0L;
        var val = p.GetValue(obj);
        return val is long l ? l : (val is int i ? i : 0L);
    }

    private static string GetString(object obj, string propName)
    {
        var p = obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        return p?.GetValue(obj) as string ?? "";
    }

    private static IEnumerable<int> GetIntList(object obj, string propName)
    {
        var p = obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        if (p == null) yield break;
        var val = p.GetValue(obj);
        if (val is int single) { yield return single; yield break; }
        if (val is IEnumerable en)
        {
            foreach (var item in en)
                if (item is int i) yield return i;
        }
    }
}

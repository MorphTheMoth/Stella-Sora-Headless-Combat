using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Compacts NDJSON combat logs (ss_jsonlog.txt) into the exact gzipped sslog-v1
/// format expected by MogHub (matching Log Viewer/log_viewer.cpp:CompactLogFile).
/// </summary>
public static class SslogCompactor
{
    private static readonly string[] DamageParamKeys =
    {
        "skillLevel", "isCrit", "isDot", "hudColor",
        "skillPercentAmend", "talentGroupPercentAmend",
        "skillAbsAmend", "talentGroupAbsAmend",
        "perkIntensityRatio", "slotDmgRatio",
        "fromEE", "erAmend", "defAmend",
        "rcdSlotDmgRatio", "toEERCD", "skillIntensityRatio",
        "toughnessBrokenDmgRatio", "critRatio", "envAmendRatio",
        "finalDamage"
    };

    private sealed class JsonPool
    {
        public readonly JArray Items = new();
        private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);

        public int Intern(JToken val)
        {
            string key = val.ToString(Formatting.None);
            if (_index.TryGetValue(key, out int id))
                return id;
            id = Items.Count;
            _index[key] = id;
            Items.Add(val);
            return id;
        }
    }

    public static byte[] CompactFileToGzipBytes(string srcPath)
    {
        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
            throw new FileNotFoundException("Source log file not found.", srcPath);

        using var fs = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return CompactStreamToGzipBytes(fs);
    }

    public static byte[] CompactStreamToGzipBytes(Stream stream)
    {
        var hcPool = new JsonPool();
        var stPool = new JsonPool();
        var spPool = new JsonPool();
        var efPool = new JsonPool();
        var efLPool = new JsonPool();
        var adPool = new JsonPool();
        var adLPool = new JsonPool();
        var bfPool = new JsonPool();
        var events = new JArray();

        int InternEffectList(JObject effObj)
        {
            var entry = new JArray
            {
                effObj["liveCount"]?.DeepClone() ?? 0
            };
            var efIds = new JArray();
            if (effObj["effects"] is JArray effs)
            {
                foreach (var e in effs)
                    efIds.Add(efPool.Intern(e));
            }
            entry.Add(efIds);
            if (effObj["timeTriggerEffects"] is JArray tt && tt.Count > 0)
                entry.Add(tt.DeepClone());
            return efLPool.Intern(entry);
        }

        int InternAttrDict(JArray adArr)
        {
            var ids = new JArray();
            foreach (var item in adArr)
                ids.Add(adPool.Intern(item));
            return adLPool.Intern(ids);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        string line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length == 0 || line[0] == '=') continue;
            JToken parsed;
            try { parsed = JToken.Parse(line); }
            catch { continue; }

            if (parsed is JObject ev && string.Equals((string)ev["Type"], "Hit", StringComparison.Ordinal))
            {
                CompactHitProperty(ev, "HitConfig", "_hc", v => hcPool.Intern(v));
                if (ev["AttackerStats"] is JObject aStats)
                {
                    ev["_as"] = stPool.Intern(EncodeSparseStats(aStats));
                    ev.Remove("AttackerStats");
                }
                if (ev["DefenderStats"] is JObject dStats)
                {
                    ev["_ds"] = stPool.Intern(EncodeSparseStats(dStats));
                    ev.Remove("DefenderStats");
                }
                if (ev["AttackerSpecial"] is JObject aSpec)
                {
                    if (aSpec["specialAttrs"] is JToken sa)
                        ev["_asp"] = spPool.Intern(sa);
                    ev.Remove("AttackerSpecial");
                }
                if (ev["DefenderSpecial"] is JObject dSpec)
                {
                    if (dSpec["specialAttrs"] is JToken ds)
                        ev["_dsp"] = spPool.Intern(ds);
                    ev.Remove("DefenderSpecial");
                }
                if (ev["AttackerEffects"] is JObject aEff)
                {
                    ev["_ae"] = InternEffectList(aEff);
                    ev.Remove("AttackerEffects");
                }
                if (ev["DefenderEffects"] is JObject dEff)
                {
                    ev["_de"] = InternEffectList(dEff);
                    ev.Remove("DefenderEffects");
                }
                if (ev["AttackerAttrDict"] is JArray aAd)
                {
                    ev["_aad"] = InternAttrDict(aAd);
                    ev.Remove("AttackerAttrDict");
                }
                if (ev["DefenderAttrDict"] is JArray dAd)
                {
                    ev["_dad"] = InternAttrDict(dAd);
                    ev.Remove("DefenderAttrDict");
                }
                if (ev["AttackerBuffs"] is JObject aBuff)
                {
                    ev["_ab"] = bfPool.Intern(EncodeBuffList(aBuff));
                    ev.Remove("AttackerBuffs");
                }
                if (ev["DefenderBuffs"] is JObject dBuff)
                {
                    ev["_db"] = bfPool.Intern(EncodeBuffList(dBuff));
                    ev.Remove("DefenderBuffs");
                }
                if (ev["DamageParams"] is JObject dp && TryPackDamageParams(dp, out var packed))
                {
                    ev["_dp"] = packed;
                    ev.Remove("DamageParams");
                }
            }
            events.Add(parsed);
        }

        var doc = new JObject
        {
            ["format"] = "sslog-v1",
            ["pools"] = new JObject
            {
                ["hc"] = hcPool.Items,
                ["st"] = stPool.Items,
                ["sp"] = spPool.Items,
                ["ef"] = efPool.Items,
                ["efL"] = efLPool.Items,
                ["ad"] = adPool.Items,
                ["adL"] = adLPool.Items,
                ["bf"] = bfPool.Items
            },
            ["events"] = events
        };

        byte[] jsonBytes = Encoding.UTF8.GetBytes(doc.ToString(Formatting.None));
        using var outMs = new MemoryStream();
        using (var gz = new GZipStream(outMs, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(jsonBytes, 0, jsonBytes.Length);
        }
        return outMs.ToArray();
    }

    private static void CompactHitProperty(JObject ev, string srcKey, string dstKey, Func<JToken, int> intern)
    {
        var token = ev[srcKey];
        if (token == null) return;
        ev[dstKey] = intern(token);
        ev.Remove(srcKey);
    }

    private static JArray EncodeSparseStats(JObject statsObj)
    {
        var outArr = new JArray();
        if (statsObj["attrs"] is not JArray arr) return outArr;
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JObject a || !a.HasValues) continue;
            if (a.ContainsKey("limPct"))
            {
                outArr.Add(a.DeepClone());
                continue;
            }
            int id = a["id"] != null ? a["id"].Value<int>() : i;
            outArr.Add(new JArray
            {
                id,
                a["origin"]?.DeepClone() ?? 0,
                a["base"]?.DeepClone() ?? 0,
                a["pct"]?.DeepClone() ?? 0,
                a["abs"]?.DeepClone() ?? 0
            });
        }
        return outArr;
    }

    private static JArray EncodeBuffList(JObject buffObj)
    {
        var outArr = new JArray();
        if (buffObj["buffs"] is not JArray arr) return outArr;
        foreach (var token in arr)
        {
            if (token is not JObject b) continue;
            outArr.Add(new JArray
            {
                b["configId"]?.Value<int>() ?? 0,
                b["stacks"]?.Value<int>() ?? 0,
                b["totalTime"]?.DeepClone() ?? 0,
                b["leftTime"]?.DeepClone() ?? 0
            });
        }
        return outArr;
    }

    private static bool TryPackDamageParams(JObject dp, out JArray packed)
    {
        packed = null;
        if (dp.Count != DamageParamKeys.Length) return false;
        var arr = new JArray();
        for (int i = 0; i < DamageParamKeys.Length; i++)
        {
            var val = dp[DamageParamKeys[i]];
            if (val == null) return false;
            if (i == 1 || i == 2)
                arr.Add(val.Type == JTokenType.Boolean ? (val.Value<bool>() ? 1 : 0) : val.Value<int>());
            else
                arr.Add(val.DeepClone());
        }
        packed = arr;
        return true;
    }
}

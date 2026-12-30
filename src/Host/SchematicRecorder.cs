using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TrueSync;
using UnityEngine;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Opt-in 10 Hz schematic replay recorder capturing arena bounds, player/summon/monster
/// transforms &amp; resources, persistent weapons/lasers/bombs/AoEs, transient HitBox swings,
/// skill casts, and hit damage popups without modifying core combat execution.
/// </summary>
public sealed class SchematicRecorder : IDisposable
{
    public const int SampleEveryFrames = 3; // 30 Hz LockStep / 3 = 10 Hz replay

    private readonly string _outputPath;
    private readonly JArray _frames = new();
    private readonly List<JObject> _pendingHits = new();
    private readonly List<int> _pendingCasts = new();
    private readonly List<JObject> _pendingSwings = new();
    private readonly Dictionary<Type, MemberCache> _memberCache = new();
    private readonly HashSet<long> _summonIds = new();
    private Func<double> _combatTimeProvider;
    private int _sampleCount;
    private bool _attached;

    private sealed class MemberCache
    {
        public readonly Dictionary<string, FieldInfo> Fields = new(StringComparer.Ordinal);
        public readonly Dictionary<string, PropertyInfo> Props = new(StringComparer.Ordinal);
        public readonly Dictionary<string, MethodInfo> Methods = new(StringComparer.Ordinal);
    }

    public int FrameCount => _frames.Count;
    public string OutputPath => _outputPath;

    public SchematicRecorder(string outputPath, Func<double> combatTimeProvider)
    {
        _outputPath = outputPath ?? throw new ArgumentNullException(nameof(outputPath));
        _combatTimeProvider = combatTimeProvider;
    }

    public JObject Meta { get; private set; } = new();

    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        CombatLogHooks.OnCalculateNormalDamageExit += HandleHit;
        CombatLogHooks.OnSpawnSkill += HandleSpawnSkill;
        CombatLogHooks.OnHitBoxAreaHit += HandleHitBox;
    }

    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        CombatLogHooks.OnCalculateNormalDamageExit -= HandleHit;
        CombatLogHooks.OnSpawnSkill -= HandleSpawnSkill;
        CombatLogHooks.OnHitBoxAreaHit -= HandleHitBox;
    }

    public void Dispose() => Detach();

    public void CaptureMeta(Assembly asm, object moduleCtrl, BuildConfig build)
    {
        var obstacles = new JArray();
        if (GetVal(moduleCtrl, "obstacles") is IList obsList)
        {
            foreach (var o in obsList)
            {
                if (o == null) continue;
                bool active = GetBool(o, "ActiveSelf", true);
                if (!active) continue;
                var tst = GetVal(o, "tsTransform");
                var pos = GetTSVector2(tst, "Position");
                double rot = GetFP(tst, "Rotation");
                var col = GetVal(o, "dtCollider");
                if (col == null) continue;
                int shape = GetInt(col, "ColliderShape");
                obstacles.Add(new JObject
                {
                    ["x"] = R(pos.x.AsDouble()),
                    ["z"] = R(pos.y.AsDouble()),
                    ["rot"] = R(rot),
                    ["shape"] = shape,
                    ["r"] = R(GetFP(col, "Radius")),
                    ["w"] = R(GetFP(col, "ColliderWidth")),
                    ["l"] = R(GetFP(col, "ColliderLength"))
                });
            }
        }

        Meta = new JObject
        {
            ["version"] = 1,
            ["sampleHz"] = 10,
            ["seed"] = build?.Seed ?? 0,
            ["timeLimit"] = build?.Stage?.TimeLimit ?? 180,
            ["toughnessPct"] = build?.Stage?.ToughnessPct ?? 0,
            ["arena"] = new JObject
            {
                ["radius"] = 14.725,
                ["corridor"] = new JObject
                {
                    ["minX"] = -2.0,
                    ["maxX"] = 3.0,
                    ["minZ"] = -28.875,
                    ["maxZ"] = -14.0
                },
                ["obstacles"] = obstacles
            },
            ["team"] = new JArray((build?.Team ?? new List<CharacterBuild>()).Select(c => c.Id))
        };
    }

    public void SampleFrame(int frameIndex, double combatTimeSec, double realTimeSec, object moduleCtrl, object playerCtrl)
    {
        var actors = new JArray();
        var actorList = GetVal(playerCtrl, "ActorLs") as IList ?? GetVal(moduleCtrl, "playerActors") as IList;
        if (actorList != null)
        {
            foreach (var p in actorList)
            {
                if (p == null) continue;
                var tst = GetVal(p, "tsTransform");
                var pos = GetTSVector2(tst, "Position");
                double rot = GetFP(tst, "Rotation");
                var col = GetVal(p, "dtCollider");
                var hpInfo = GetVal(p, "actorHealthInfo");
                var shield = GetVal(p, "actorShield");
                var (en, enMax) = ReadUltEnergy(p);
                var skillMgr = GetVal(p, "actorSkillManage");
                var firstSkill = GetVal(skillMgr, "FirstSkill");
                var clip = GetVal(p, "playingComboClip");
                var tgt = GetVal(p, "attackTarget");

                actors.Add(new JObject
                {
                    ["id"] = GetLong(p, "Id"),
                    ["cid"] = GetInt(p, "dataID"),
                    ["kind"] = GetBool(p, "isAssist", false) ? "sup" : "main",
                    ["active"] = GetBool(p, "actived", true),
                    ["x"] = R(pos.x.AsDouble()),
                    ["z"] = R(pos.y.AsDouble()),
                    ["rot"] = R(rot),
                    ["r"] = R(GetFP(col, "Radius")),
                    ["hp"] = GetLong(hpInfo, "hp"),
                    ["hpMax"] = GetLong(hpInfo, "hpMax"),
                    ["sh"] = GetLong(shield, "shiledValue"),
                    ["en"] = R(en),
                    ["enMax"] = R(enMax),
                    ["skill"] = GetInt(firstSkill, "skillId"),
                    ["clip"] = (clip as UnityEngine.Object)?.name ?? "",
                    ["state"] = GetVal(p, "attackState")?.ToString() ?? "",
                    ["mstate"] = GetVal(p, "movementState")?.ToString() ?? "",
                    ["tgt"] = tgt != null ? GetLong(tgt, "Id") : 0L
                });
            }
        }

        _summonIds.Clear();
        var summons = new JArray();
        if (GetVal(moduleCtrl, "MonsterSummonInfos") is IList summonList)
        {
            foreach (var sd in summonList)
            {
                if (sd == null || !GetBool(sd, "iAlive", false)) continue;
                var m = GetVal(sd, "monster");
                if (m == null) continue;
                long eid = GetLong(sd, "entityID");
                if (eid == 0) eid = GetLong(m, "Id");
                _summonIds.Add(eid);

                var tst = GetVal(m, "tsTransform");
                var pos = GetTSVector2(tst, "Position");
                var col = GetVal(m, "dtCollider");
                var hpInfo = GetVal(m, "actorHealthInfo");
                var info = GetVal(m, "monsterSummonInfo");
                var firstSkill = GetVal(GetVal(m, "actorSkillManage"), "FirstSkill");
                summons.Add(new JObject
                {
                    ["id"] = eid,
                    ["cid"] = GetInt(m, "dataID"),
                    ["own"] = GetLong(sd, "SummonActorID"),
                    ["x"] = R(pos.x.AsDouble()),
                    ["z"] = R(pos.y.AsDouble()),
                    ["rot"] = R(GetFP(tst, "Rotation")),
                    ["r"] = R(GetFP(col, "Radius")),
                    ["hp"] = GetLong(hpInfo, "hp"),
                    ["hpMax"] = GetLong(hpInfo, "hpMax"),
                    ["left"] = R(GetFP(info, "LeftTime")),
                    ["skill"] = GetInt(firstSkill, "skillId")
                });
            }
        }

        var monsters = new JArray();
        if (GetVal(moduleCtrl, "monsterActors") is IList monList)
        {
            foreach (var m in monList)
            {
                if (m == null) continue;
                long eid = GetLong(m, "Id");
                if (_summonIds.Contains(eid)) continue;
                if (GetBool(m, "isDead", false)) continue;
                var tst = GetVal(m, "tsTransform");
                var pos = GetTSVector2(tst, "Position");
                var col = GetVal(m, "dtCollider");
                var hpInfo = GetVal(m, "actorHealthInfo");
                var tough = GetVal(m, "monsterToughnessInfo");
                var firstSkill = GetVal(GetVal(m, "actorSkillManage"), "FirstSkill");
                var clip = GetVal(m, "playingComboClip");

                monsters.Add(new JObject
                {
                    ["id"] = eid,
                    ["cid"] = GetInt(m, "dataID"),
                    ["x"] = R(pos.x.AsDouble()),
                    ["z"] = R(pos.y.AsDouble()),
                    ["rot"] = R(GetFP(tst, "Rotation")),
                    ["r"] = R(GetFP(col, "Radius")),
                    ["hp"] = GetLong(hpInfo, "hp"),
                    ["hpMax"] = GetLong(hpInfo, "hpMax"),
                    ["tough"] = GetLong(tough, "toughness"),
                    ["toughMax"] = GetLong(tough, "toughnessMax"),
                    ["broken"] = GetBool(tough, "isToughnessBroken", false),
                    ["skill"] = GetInt(firstSkill, "skillId"),
                    ["clip"] = (clip as UnityEngine.Object)?.name ?? ""
                });
            }
        }

        var weapons = new JArray();
        if (GetVal(moduleCtrl, "weapons") is IList weapList)
        {
            foreach (var w in weapList)
            {
                if (w == null || !GetBool(w, "ActiveSelf", true)) continue;
                var tst = GetVal(w, "tsTransform");
                var pos = GetTSVector2(tst, "Position");
                var col = GetVal(w, "dtCollider");
                string typeName = w.GetType().Name;
                string kind = typeName.Contains("Laser", StringComparison.Ordinal) ? "laser"
                    : typeName.Contains("Bomb", StringComparison.Ordinal) ? "bomb"
                    : typeName.Contains("Rotate", StringComparison.Ordinal) ? "rotate"
                    : "bullet";

                var obj = new JObject
                {
                    ["id"] = GetLong(w, "Id"),
                    ["own"] = GetLong(w, "ownerId"),
                    ["kind"] = kind,
                    ["x"] = R(pos.x.AsDouble()),
                    ["z"] = R(pos.y.AsDouble()),
                    ["rot"] = R(GetFP(tst, "Rotation")),
                    ["r"] = R(GetFP(col, "Radius")),
                    ["w"] = R(GetFP(col, "ColliderWidth")),
                    ["l"] = R(GetFP(col, "ColliderLength")),
                    ["shape"] = GetInt(col, "ColliderShape")
                };

                if (kind == "laser")
                {
                    var ptsArr = new JArray();
                    if (GetVal(w, "_points") is IList pts)
                    {
                        foreach (var pt in pts)
                        {
                            if (pt == null) continue;
                            var pv = GetVal(pt, "position");
                            if (pv is Vector3 v3)
                                ptsArr.Add(new JArray(R(v3.x), R(v3.z)));
                        }
                    }
                    if (ptsArr.Count > 0) obj["pts"] = ptsArr;
                    obj["maxLen"] = R(GetFP(w, "maxLaserLength"));
                }
                else if (kind == "bomb")
                {
                    var tp = GetTSVector2(w, "targetPosition");
                    obj["tx"] = R(tp.x.AsDouble());
                    obj["tz"] = R(tp.y.AsDouble());
                    obj["bShape"] = GetInt(w, "shape");
                    obj["innerR"] = R(GetFP(w, "fanInnerRadius"));
                    obj["outerR"] = R(GetFP(w, "fanOuterRadius"));
                    obj["angle"] = R(GetFP(w, "fanAngle"));
                }
                else if (kind == "rotate")
                {
                    obj["r"] = R(GetFP(w, "current_radius") > 0 ? GetFP(w, "current_radius") : GetFP(w, "shape_radius"));
                    obj["innerR"] = R(GetFP(w, "shape_innerRadius"));
                    obj["angle"] = R(GetFP(w, "shape_angle"));
                }
                else if (GetBool(w, "isRangeHit", false))
                {
                    obj["bShape"] = GetInt(w, "shape");
                    double dr = GetFP(w, "damageRadius");
                    if (dr > 0) obj["r"] = R(dr);
                    double dw = GetFP(w, "damageWidth");
                    double dh = GetFP(w, "damageHeight");
                    if (dw > 0) obj["w"] = R(dw);
                    if (dh > 0) obj["l"] = R(dh);
                }

                weapons.Add(obj);
            }
        }

        var aoes = new JArray();
        if (GetVal(moduleCtrl, "areaEffects") is IList aoeList)
        {
            foreach (var a in aoeList)
            {
                if (a == null || GetBool(a, "Finished", false)) continue;
                var owner = GetVal(a, "owner");
                var hitPos = InvokeTSVector2(a, "GetHitPos");
                double hitRot = InvokeFP(a, "GetHitRot");
                aoes.Add(new JObject
                {
                    ["id"] = GetLong(a, "Id"),
                    ["own"] = owner != null ? GetLong(owner, "Id") : 0L,
                    ["x"] = R(hitPos.x.AsDouble()),
                    ["z"] = R(hitPos.y.AsDouble()),
                    ["rot"] = R(hitRot),
                    ["shape"] = GetInt(a, "hitBoxShape"),
                    ["r"] = R(InvokeFP(a, "GetAreaRadius")),
                    ["innerR"] = R(InvokeFP(a, "GetAreaInnerRadius")),
                    ["angle"] = R(GetFP(a, "hitBoxAngle")),
                    ["w"] = R(InvokeFP(a, "GetAreaWidth")),
                    ["l"] = R(InvokeFP(a, "GetAreaLength")),
                    ["active"] = GetBool(a, "RunningLogic", true),
                    ["left"] = R(GetFP(a, "_leftTime"))
                });
            }
        }

        var frame = new JObject
        {
            ["f"] = frameIndex,
            ["t"] = R(combatTimeSec),
            ["wt"] = R(realTimeSec),
            ["actors"] = actors,
            ["summons"] = summons,
            ["monsters"] = monsters,
            ["weapons"] = weapons,
            ["aoes"] = aoes
        };

        if (_pendingHits.Count > 0)
        {
            frame["hits"] = new JArray(_pendingHits);
            _pendingHits.Clear();
        }
        if (_pendingCasts.Count > 0)
        {
            frame["casts"] = new JArray(_pendingCasts);
            _pendingCasts.Clear();
        }
        if (_pendingSwings.Count > 0)
        {
            frame["swings"] = new JArray(_pendingSwings);
            _pendingSwings.Clear();
        }

        _frames.Add(frame);
        _sampleCount++;
    }

    public void WriteToFile()
    {
        string full = Path.GetFullPath(_outputPath);
        string dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var root = new JObject
        {
            ["meta"] = Meta,
            ["frames"] = _frames
        };
        File.WriteAllText(full, root.ToString(Formatting.None), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private void HandleHit(
        object fromActor, object toActor, object hitCfg,
        int skillLevel, bool isCrit, bool isDot,
        int hudColor, FDP[] outParams, long finalDamage)
    {
        if (finalDamage <= 0) return;
        var fromPos = GetTSVector2(GetVal(fromActor, "tsTransform"), "Position");
        var toPos = GetTSVector2(GetVal(toActor, "tsTransform"), "Position");
        _pendingHits.Add(new JObject
        {
            ["t"] = R(_combatTimeProvider?.Invoke() ?? 0.0),
            ["att"] = GetInt(fromActor, "dataID"),
            ["attId"] = fromActor != null ? GetLong(fromActor, "Id") : 0L,
            ["def"] = GetInt(toActor, "dataID"),
            ["fx"] = R(fromPos.x.AsDouble()),
            ["fz"] = R(fromPos.y.AsDouble()),
            ["tx"] = R(toPos.x.AsDouble()),
            ["tz"] = R(toPos.y.AsDouble()),
            ["dmg"] = finalDamage,
            ["crit"] = isCrit,
            ["dot"] = isDot,
            ["skill"] = GetInt(hitCfg, "skillId_"),
            ["slot"] = GetInt(hitCfg, "skillSlotType_"),
            ["elem"] = GetInt(hitCfg, "elementType_")
        });
    }

    private void HandleSpawnSkill(int skillId)
    {
        if (skillId >= 10000000)
            _pendingCasts.Add(skillId);
    }

    private void HandleHitBox(object hitBox, int shape, TSVector2 pos, FP rot, FP r, FP innerR, FP angle, FP w, FP l)
    {
        if (_pendingSwings.Count >= 40) return;
        var actor = GetVal(hitBox, "Actor");
        var hitOwner = GetVal(hitBox, "owner");
        bool isAoe = hitOwner != null && hitOwner.GetType().Name.Contains("AreaEffect", StringComparison.Ordinal);

        object resolvedOwner = actor;
        if (resolvedOwner == null && hitOwner != null)
        {
            var cur = hitOwner;
            for (int depth = 0; depth < 3 && cur != null; depth++)
            {
                if (GetInt(cur, "dataID") > 0)
                {
                    resolvedOwner = cur;
                    break;
                }
                cur = GetVal(cur, "owner");
            }
        }

        long ownerId = resolvedOwner != null ? GetLong(resolvedOwner, "Id") : 0L;
        if (ownerId == 0 && hitOwner != null)
            ownerId = GetLong(hitOwner, "ownerId");

        var swing = new JObject
        {
            ["att"] = resolvedOwner != null ? GetInt(resolvedOwner, "dataID") : 0,
            ["shape"] = shape,
            ["x"] = R(pos.x.AsDouble()),
            ["z"] = R(pos.y.AsDouble()),
            ["rot"] = R(rot.AsDouble()),
            ["r"] = R(r.AsDouble()),
            ["innerR"] = R(innerR.AsDouble()),
            ["angle"] = R(angle.AsDouble()),
            ["w"] = R(w.AsDouble()),
            ["l"] = R(l.AsDouble())
        };
        if (ownerId != 0)
            swing["own"] = ownerId;
        if (isAoe)
            swing["aoe"] = true;
        _pendingSwings.Add(swing);
    }

    private (double cur, double max) ReadUltEnergy(object player)
    {
        var skillCd = GetVal(player, "playerSkillCd");
        if (GetVal(skillCd, "skillInfos") is IList infos)
        {
            double bestMax = 0, bestCur = 0;
            foreach (var info in infos)
            {
                if (info == null) continue;
                double tot = GetFDP(info, "totalEnergy");
                if (tot > bestMax)
                {
                    bestMax = tot;
                    bestCur = GetFDP(info, "currentEnergy");
                }
            }
            if (bestMax > 0) return (bestCur, bestMax);
        }
        return (0, 0);
    }

    private static double R(double v) => double.IsFinite(v) ? Math.Round(v, 2) : 0.0;

    private MemberCache CacheFor(Type t)
    {
        if (!_memberCache.TryGetValue(t, out var mc))
        {
            mc = new MemberCache();
            _memberCache[t] = mc;
        }
        return mc;
    }

    private object GetVal(object obj, string name)
    {
        if (obj == null) return null;
        var t = obj.GetType();
        var mc = CacheFor(t);
        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
        if (!mc.Props.TryGetValue(name, out var pi))
        {
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                pi = cur.GetProperty(name, bf | BindingFlags.DeclaredOnly);
                if (pi != null && pi.GetIndexParameters().Length == 0) break;
                pi = null;
            }
            mc.Props[name] = pi;
        }
        if (pi != null)
        {
            try { return pi.GetValue(obj); } catch { return null; }
        }
        if (!mc.Fields.TryGetValue(name, out var fi))
        {
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                fi = cur.GetField(name, bf | BindingFlags.DeclaredOnly);
                if (fi != null) break;
            }
            mc.Fields[name] = fi;
        }
        if (fi != null)
        {
            try { return fi.GetValue(obj); } catch { return null; }
        }
        return null;
    }

    private MethodInfo GetMethod(object obj, string name)
    {
        if (obj == null) return null;
        var t = obj.GetType();
        var mc = CacheFor(t);
        if (!mc.Methods.TryGetValue(name, out var mi))
        {
            const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                mi = cur.GetMethod(name, bf | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (mi != null) break;
            }
            mc.Methods[name] = mi;
        }
        return mi;
    }

    private int GetInt(object obj, string name)
    {
        var v = GetVal(obj, name);
        if (v == null) return 0;
        try { return Convert.ToInt32(v); } catch { return 0; }
    }

    private long GetLong(object obj, string name)
    {
        var v = GetVal(obj, name);
        if (v == null) return 0L;
        try { return Convert.ToInt64(v); } catch { return 0L; }
    }

    private bool GetBool(object obj, string name, bool fallback)
    {
        var v = GetVal(obj, name);
        return v is bool b ? b : fallback;
    }

    private double GetFP(object obj, string name)
    {
        var v = GetVal(obj, name);
        if (v is FP fp) return fp.AsDouble();
        if (v is float f) return f;
        if (v is double d) return d;
        return 0.0;
    }

    private double GetFDP(object obj, string name)
    {
        var v = GetVal(obj, name);
        if (v is FDP fdp) return fdp.AsDouble();
        if (v is FP fp) return fp.AsDouble();
        return 0.0;
    }

    private TSVector2 GetTSVector2(object obj, string name)
        => GetVal(obj, name) is TSVector2 v ? v : TSVector2.zero;

    private TSVector2 InvokeTSVector2(object obj, string methodName)
    {
        var mi = GetMethod(obj, methodName);
        if (mi == null) return TSVector2.zero;
        try { return mi.Invoke(obj, null) is TSVector2 v ? v : TSVector2.zero; }
        catch { return TSVector2.zero; }
    }

    private double InvokeFP(object obj, string methodName)
    {
        var mi = GetMethod(obj, methodName);
        if (mi == null) return 0.0;
        try
        {
            var r = mi.Invoke(obj, null);
            return r is FP fp ? fp.AsDouble() : 0.0;
        }
        catch { return 0.0; }
    }
}

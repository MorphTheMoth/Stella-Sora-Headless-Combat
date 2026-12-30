using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TrueSync;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Writes exact ss_jsonlog.txt NDJSON output compatible with Stella-Sora-Combat-Logger/Log Viewer.
/// </summary>
public sealed class CombatLogWriter : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly Assembly _hotfixAssembly;
    private readonly Type _actorType;
    private readonly object _dataController;
    private readonly MethodInfo _getOnceAttribute;
    private readonly MethodInfo _getOnceAttributeValue;
    private readonly MethodInfo _resolveValueConfig;
    private readonly MethodInfo _resolveSummonSource;
    private readonly Dictionary<object, List<JObject>> _appliedHittedEffects = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, SummonLink> _summonLinks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, JArray> _playerEffectSnapshots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, EffectCapture> _weaponEffects = new();
    private readonly Dictionary<object, EffectCapture> _areaEffects = new();
    private readonly Dictionary<int, int> _effectInstanceConfig = new();
    private readonly Dictionary<(string ActorId, int Id), EffectInstanceInfo> _effectInstances = new();
    private EffectCapture _actorEffectsSnapshot;
    private PendingEnergy _pendingEnergy;
    private readonly Stack<EnergyObservation> _energyObservations = new();

    private sealed record PendingEnergy(object Actor, int SkillId, int AttackId,
        long RawFp, long GainedFp, bool HasPool, long PoolCurAfterFp, long PoolMaxFp, string Reason);
    private sealed record EnergyObservation(object Actor, int SkillId, int AttackId,
        long RawFp, bool Duplicate, object Pool, long BeforeFp, long MaximumFp);
    private sealed record EffectCapture(object Source, string Time, Dictionary<int, JObject> Effects);
    private sealed record EffectInstanceInfo(int ConfigId, int LevelTypeData, int LevelData,
        int SourceType, int ValueConfigId, long Damage, string OwnerId);
    private sealed record SummonLink(int Type, object Player, JArray Effects, bool UseSummonHit);

    private long _gameTimeRaw;
    private long _combatStartRaw;
    private bool _combatStartSet;
    private bool _combatStartExplicit;
    private readonly bool[] _holdLogged = new bool[5];
    private bool _lastMoving;

    public int HitCount { get; private set; }
    public long TotalDamage { get; private set; }
    public string OutputPath { get; }

    public CombatLogWriter(string outputPath, Assembly hotfixAssembly)
    {
        OutputPath = outputPath;
        _hotfixAssembly = hotfixAssembly;
        _actorType = hotfixAssembly?.GetType("AdventureActor");
        var dataType = hotfixAssembly?.GetType("HotfixDataController");
        if (dataType != null)
        {
            _dataController = typeof(Singleton<>).MakeGenericType(dataType).GetProperty("Instance")?.GetValue(null);
            _getOnceAttribute = dataType.GetMethod("GetOnceAdditionalAttribute", new[] { typeof(int) });
            _getOnceAttributeValue = dataType.GetMethod("GetOnceAdditionalAttributeValue", new[] { typeof(int) });
            _resolveValueConfig = hotfixAssembly.GetType("CommonHelper")?.GetMethod("GetValueConfigIdByLevelType", BindingFlags.Public | BindingFlags.Static);
            _resolveSummonSource = hotfixAssembly.GetType("ActorHelper")?.GetMethod("IsUseHitFromSummon", BindingFlags.Public | BindingFlags.Static);
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _writer = new StreamWriter(outputPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = false
        };
        _writer.WriteLine($"=== JSON log started {DateTime.Now:HH:mm:ss} ===");
    }

    public void Attach()
    {
        CombatLogHooks.OnUpdateLogic += HandleUpdateLogic;
        CombatLogHooks.OnSpawnSkill += HandleSpawnSkill;
        CombatLogHooks.OnButtonInput += HandleButtonInput;
        CombatLogHooks.OnAssistSkillInput += HandleAssistSkillInput;
        CombatLogHooks.OnMovementInput += HandleMovementInput;
        CombatLogHooks.OnAddEnergy += HandleAddEnergy;
        CombatLogHooks.OnAddEnergyExit += HandleAddEnergyExit;
        CombatLogHooks.OnCalculateNormalDamageExit += HandleCalculateNormalDamage;
        CombatLogHooks.OnBuffExcuteExit += HandleBuffExcute;
        CombatLogHooks.OnBuffEndEntry += HandleBuffEnd;
        CombatLogHooks.OnEffectInitExit += HandleEffectInit;
        CombatLogHooks.OnEffectClearEntry += HandleEffectClear;
        CombatLogHooks.OnHittedAttriFixEntry += HandleHittedAttriFix;
        CombatLogHooks.OnSetPlayerSummonAttrExit += HandleSetPlayerSummonAttr;
        CombatLogHooks.OnWeaponSetupExit += HandleWeaponSetup;
        CombatLogHooks.OnWeaponSetupExitWithOwner += HandleWeaponSetupWithOwner;
        CombatLogHooks.OnAreaCopyBattleDataExit += HandleAreaCopyBattleData;
        CombatLogHooks.OnGetBothAllInfoExit += HandleGetBothAllInfo;
        CombatLogHooks.OnSavePlayerSnapshotExit += HandlePlayerSnapshot;
        CombatLogHooks.OnBattleStart += HandleBattleStart;
        CombatLogHooks.OnBuffEffectInitExit += HandleBuffEffectInit;
        CombatLogHooks.OnParseSummonCfgExit += HandleParseSummonCfg;
    }

    public void Detach()
    {
        CombatLogHooks.OnUpdateLogic -= HandleUpdateLogic;
        CombatLogHooks.OnSpawnSkill -= HandleSpawnSkill;
        CombatLogHooks.OnButtonInput -= HandleButtonInput;
        CombatLogHooks.OnAssistSkillInput -= HandleAssistSkillInput;
        CombatLogHooks.OnMovementInput -= HandleMovementInput;
        CombatLogHooks.OnAddEnergy -= HandleAddEnergy;
        CombatLogHooks.OnAddEnergyExit -= HandleAddEnergyExit;
        CombatLogHooks.OnCalculateNormalDamageExit -= HandleCalculateNormalDamage;
        CombatLogHooks.OnBuffExcuteExit -= HandleBuffExcute;
        CombatLogHooks.OnBuffEndEntry -= HandleBuffEnd;
        CombatLogHooks.OnEffectInitExit -= HandleEffectInit;
        CombatLogHooks.OnEffectClearEntry -= HandleEffectClear;
        CombatLogHooks.OnHittedAttriFixEntry -= HandleHittedAttriFix;
        CombatLogHooks.OnSetPlayerSummonAttrExit -= HandleSetPlayerSummonAttr;
        CombatLogHooks.OnWeaponSetupExit -= HandleWeaponSetup;
        CombatLogHooks.OnWeaponSetupExitWithOwner -= HandleWeaponSetupWithOwner;
        CombatLogHooks.OnAreaCopyBattleDataExit -= HandleAreaCopyBattleData;
        CombatLogHooks.OnGetBothAllInfoExit -= HandleGetBothAllInfo;
        CombatLogHooks.OnSavePlayerSnapshotExit -= HandlePlayerSnapshot;
        CombatLogHooks.OnBattleStart -= HandleBattleStart;
        CombatLogHooks.OnBuffEffectInitExit -= HandleBuffEffectInit;
        CombatLogHooks.OnParseSummonCfgExit -= HandleParseSummonCfg;
    }

    public void MarkCombatStart(int timeLimitSeconds = 180)
    {
        _combatStartRaw = _gameTimeRaw;
        _combatStartSet = true;
        _combatStartExplicit = true;
        WriteLine(new JObject
        {
            ["Type"] = "Timer Start",
            ["Time"] = "00:00.000",
            ["PreFight"] = FormatTimeRaw(_combatStartRaw),
            ["TimeLeft"] = timeLimitSeconds
        });
    }

    public void WriteReset(string resetId = "headless-1")
    {
        _gameTimeRaw = 0;
        _combatStartRaw = 0;
        _combatStartSet = false;
        _combatStartExplicit = false;
        HitCount = 0;
        TotalDamage = 0;
        _appliedHittedEffects.Clear();
        _summonLinks.Clear();
        _playerEffectSnapshots.Clear();
        _weaponEffects.Clear();
        _areaEffects.Clear();
        _effectInstanceConfig.Clear();
        _effectInstances.Clear();
        _actorEffectsSnapshot = null;
        _pendingEnergy = null;
        _energyObservations.Clear();
        Array.Clear(_holdLogged, 0, _holdLogged.Length);
        _lastMoving = false;

        WriteLine(new JObject
        {
            ["Type"] = "Reset",
            ["Time"] = "00:00.000",
            ["ResetId"] = resetId,
            ["Simulated"] = true
        });
    }

    public void WriteRecord(string recordJson)
    {
        var obj = JObject.Parse(recordJson);
        obj["Type"] = "Record";
        obj["Time"] = CurrentTimeString();
        WriteLine(obj);
    }

    private void HandleUpdateLogic(FP delta)
    {
        _gameTimeRaw += delta.RawValue;
    }

    private void HandleSpawnSkill(int skillId)
    {
        if (skillId < 10000000 || !_combatStartSet) return;
        WriteLine(new JObject
        {
            ["Type"] = "Skill Cast",
            ["Time"] = CurrentTimeString(),
            ["SkillId"] = skillId
        });
    }

    private static string ActionKeyName(int actionKey) => actionKey switch
    {
        1 => "A",
        2 => "B",
        3 => "C",
        4 => "D",
        _ => null
    };

    private static string ButtonStateName(int buttonState) => buttonState switch
    {
        1 => "Press",
        2 => "Click",
        3 => "Hold",
        4 => "Cancel",
        _ => null
    };

    private void HandleButtonInput(int actionKey, int buttonState, bool isSimulative)
    {
        string keyName = ActionKeyName(actionKey);
        string stateName = ButtonStateName(buttonState);
        if (keyName == null || stateName == null) return;

        if (buttonState == 3)
        {
            if (_holdLogged[actionKey]) return;
            _holdLogged[actionKey] = true;
        }
        else
        {
            _holdLogged[actionKey] = false;
        }

        var obj = new JObject
        {
            ["Type"] = "Input",
            ["Time"] = CurrentTimeString(),
            ["Kind"] = "Button",
            ["Key"] = keyName,
            ["State"] = stateName
        };
        if (isSimulative) obj["Sim"] = true;
        WriteLine(obj);
    }

    private void HandleAssistSkillInput(object actor, int actionKey)
    {
        if (actionKey != 2 && actionKey != 4) return;
        string keyName = ActionKeyName(actionKey);
        if (keyName == null) return;
        WriteLine(new JObject
        {
            ["Type"] = "Input",
            ["Time"] = CurrentTimeString(),
            ["Kind"] = "Assist",
            ["Actor"] = FormatActorId(actor),
            ["Key"] = keyName
        });
    }

    private void HandleMovementInput(object actor, bool hasInput)
    {
        if (actor == null || !_combatStartSet) return;
        object canInputObj = GetFieldOrProp(actor, "canInput");
        if (canInputObj is bool canInput && !canInput) return;
        if (hasInput == _lastMoving) return;
        _lastMoving = hasInput;
        WriteLine(new JObject
        {
            ["Type"] = "Input",
            ["Time"] = CurrentTimeString(),
            ["Kind"] = "Move",
            ["Moving"] = hasInput
        });
    }

    private void HandleAddEnergy(object playerCtrl, int uniqueAttackId, FP energy, object actor, int skillId)
    {
        bool duplicate = playerCtrl != null
            && GetFieldOrProp(playerCtrl, "_alreadyAddedEnergy") is IList ids
            && ids.Contains(uniqueAttackId);

        object pool = null;
        if (actor != null && skillId > 0)
            pool = ResolveSkillEnergyPool(actor, skillId);

        FP before = GetFieldOrProp(pool, "curEnergy") is FP current ? current : FP.Zero;
        FP maximum = GetFieldOrProp(pool, "maxEnergy") is FP max ? max : FP.Zero;
        _energyObservations.Push(new EnergyObservation(actor, skillId, uniqueAttackId,
            energy.RawValue, duplicate, pool, before.RawValue, maximum.RawValue));
    }

    private void HandleAddEnergyExit(object playerCtrl, int uniqueAttackId, FP energy, object actor, int skillId)
    {
        if (_energyObservations.Count == 0) return;
        var observed = _energyObservations.Pop();
        long after = GetFieldOrProp(observed.Pool, "curEnergy") is FP current
            ? current.RawValue : observed.BeforeFp;
        long gained = observed.Duplicate ? 0 : observed.Pool != null
            ? after - observed.BeforeFp : observed.RawFp;
        string reason = observed.Duplicate ? "duplicate"
            : observed.Pool == null ? "uncapped"
            : observed.MaximumFp <= 0 ? "expired"
            : gained <= 0 && observed.RawFp > 0 ? "capped"
            : gained < observed.RawFp ? "partial" : "ok";
        _pendingEnergy = new PendingEnergy(observed.Actor, observed.SkillId, observed.AttackId,
            observed.RawFp, gained, observed.Pool != null, after, observed.MaximumFp, reason);
    }

    private static object ResolveSkillEnergyPool(object actor, int skillId)
    {
        object cd = GetFieldOrProp(actor, "playerSkillCd");
        if (cd == null) return null;
        object dict = GetFieldOrProp(cd, "dicSkillEnergy");
        if (dict is IDictionary table)
            return table.Contains(skillId) ? table[skillId] : null;
        var method = cd.GetType().GetMethod("GetSkillEnergyInfo", new[] { typeof(int) });
        return method?.Invoke(cd, new object[] { skillId });
    }

    private void HandleBattleStart()
    {
        // LEVEL_START_TIMING owns the combat clock when it fired; this is a
        // fallback for modes that never dispatch that event.
        if (_combatStartExplicit) return;
        _combatStartRaw = _gameTimeRaw;
        _combatStartSet = true;
    }

    private void WriteBuffEvent(string action, string subType, int configId, object owner,
        object fromActor, int? stacks, int? reason)
    {
        var obj = new JObject
        {
            ["Action"] = action,
            ["ConfigId"] = configId
        };
        if (owner != null) obj["Owner"] = FormatActorId(owner);
        if (reason.HasValue && reason.Value >= 0)
        {
            obj["Reason"] = reason.Value;
            obj["ReasonName"] = BuffReasonName(action == "Add", reason.Value);
        }
        if (fromActor != null) obj["Source"] = FormatActorId(fromActor);
        if (stacks.HasValue && stacks.Value > 0) obj["Stacks"] = stacks.Value;
        obj["SubType"] = subType;
        obj["Time"] = CurrentTimeString();
        obj["Type"] = "Buff";
        WriteLine(obj);
    }

    private static string BuffReasonName(bool isAdd, int reason) => isAdd
        ? reason switch { 0 => "Normal", 1 => "BuffNum", 2 => "GroupIdBySort", 3 => "BuffInstanceLimit", _ => "?" }
        : reason switch { 0 => "Normal", 1 => "ReycleClear", 2 => "BuffNum", 3 => "TimeFinish", 4 => "PrimeState", 5 => "GroupIdBySort", 6 => "BuffInstanceLimit", _ => "?" };

    private void HandleBuffEffectInit(object owner, object fromActor, object buffEffectConfig, int buffUid)
    {
        int configId = GetInt(buffEffectConfig, "id_");
        if (configId == 0) configId = GetNestedInt(buffEffectConfig, "buffEffectConfig", "id_");
        WriteBuffEvent("Add", "Buff", configId, owner, fromActor, null, null);
    }

    private void HandleBuffExcute(object buffEntity, int addType, object fromActor)
    {
        if (buffEntity == null) return;
        int cfgId = GetNestedInt(buffEntity, "buffConfig", "id_");
        int stacks = GetInt(buffEntity, "buffNum");
        object owner = GetBuffOwner(buffEntity) ?? fromActor;
        WriteBuffEvent("Add", "Buff", cfgId, owner, fromActor, stacks, addType);
    }

    private void HandleBuffEnd(object buffEntity, int removeType)
    {
        if (buffEntity == null) return;
        if (GetBool(buffEntity, "removed")) return;
        int cfgId = GetNestedInt(buffEntity, "buffConfig", "id_");
        int stacks = GetInt(buffEntity, "buffNum");
        object owner = GetBuffOwner(buffEntity);
        WriteBuffEvent("Remove", "Buff", cfgId, owner, null, stacks, removeType);
    }

    private void HandleEffectInit(object effect)
    {
        if (effect == null) return;
        int cfgId = GetEffectConfigId(effect);
        object owner = GetFieldOrProp(effect, "_owner") ?? GetFieldOrProp(effect, "owner");
        object from = GetFieldOrProp(effect, "_fromActor") ?? GetFieldOrProp(effect, "fromActor");

        int instanceId = GetInt(effect, "id");
        if (instanceId > 0 && cfgId > 0)
        {
            _effectInstanceConfig[instanceId] = cfgId;
            string ownerId = owner != null ? FormatActorId(owner) : null;
            if (!string.IsNullOrEmpty(ownerId) && ownerId != "null")
            {
                var effectCfg = GetEffectConfig(effect);
                var valueCfg = GetEffectValueConfig(effect);
                _effectInstances[(ownerId, instanceId)] = new EffectInstanceInfo(
                    cfgId,
                    GetInt(effectCfg, "levelTypeData_"),
                    GetInt(effectCfg, "levelData_"),
                    GetInt(effect, "sourceType"),
                    GetInt(valueCfg, "id_"),
                    0,
                    ownerId);
            }
        }
        WriteBuffEvent("Add", "Effect", cfgId, owner, from, null, null);
    }

    private void HandleEffectClear(object effectBase)
    {
        if (effectBase == null) return;
        object eff = GetFieldOrProp(effectBase, "_effect");
        if (eff == null) return;
        int cfgId = GetEffectConfigId(eff);
        object owner = GetFieldOrProp(eff, "_owner") ?? GetFieldOrProp(eff, "owner");
        object from = GetFieldOrProp(eff, "_fromActor") ?? GetFieldOrProp(eff, "fromActor");
        WriteBuffEvent("Remove", "Effect", cfgId, owner, from, null, null);
    }

    private void HandleHittedAttriFix(object fix)
    {
        if (fix == null) return;
        object eff = GetFieldOrProp(fix, "_effect");
        int cfgId = eff != null ? GetEffectConfigId(eff) : 0;
        if (cfgId <= 0) return;
        if (!_appliedHittedEffects.TryGetValue(eff, out var rows))
            _appliedHittedEffects[eff] = rows = new List<JObject>();
        rows.Add(MakeEffectRow(eff, cfgId));
    }

    private void HandleSetPlayerSummonAttr(object monster, object player, bool isSnapshot)
    {
        if (monster == null || player == null) return;
        // Live inheritance captures effects at summon time; snapshot inheritance
        // resolves the player's saved battle-start effects at hit time.
        bool useSummonHit = _summonLinks.TryGetValue(monster, out var existing) && existing.UseSummonHit;
        _summonLinks[monster] = new SummonLink(
            isSnapshot ? 2 : 1,
            player,
            isSnapshot ? null : CapturePlayerEffects(player),
            useSummonHit);
    }

    private void HandleParseSummonCfg(object summonInfo, object cfgData)
    {
        if (summonInfo == null) return;
        bool useSummonHit = cfgData != null && GetBool(cfgData, "useSummonHit");
        object minion = GetFieldOrProp(summonInfo, "_Entity_k__BackingField")
            ?? GetFieldOrProp(summonInfo, "Entity")
            ?? GetFieldOrProp(summonInfo, "_Entity")
            ?? GetFieldOrProp(summonInfo, "_actor");
        if (minion == null) return;
        if (_summonLinks.TryGetValue(minion, out var existing))
            _summonLinks[minion] = existing with { UseSummonHit = useSummonHit };
        else
            _summonLinks[minion] = new SummonLink(0, null, null, useSummonHit);
    }

    private void HandlePlayerSnapshot(object player)
    {
        if (player != null) _playerEffectSnapshots[player] = CapturePlayerEffects(player);
    }

    private static JArray CapturePlayerEffects(object player)
    {
        var records = new JArray();
        var entries = GetFieldOrProp(GetFieldOrProp(player, "attributeList"), "entries") as Array;
        if (GetFieldOrProp(GetFieldOrProp(player, "effectManage"), "effectsDict") is not IDictionary effects)
            return records;
        foreach (DictionaryEntry item in effects)
        {
            object effect = item.Value;
            if (effect == null || GetBool(effect, "removed")) continue;
            foreach (object stackEntry in EnumerateEffectStackBottomToTop(GetFieldOrProp(effect, "_effectStack")))
            {
                object parent = GetFieldOrProp(stackEntry, "_effect");
                if (parent == null) continue;
                int configId = GetEffectConfigId(parent);
                if (configId == 0) continue;
                object valueConfig = GetEffectValueConfig(parent);
                int attribute = GetInt(valueConfig, "effectTypeFirstSubtype_");
                int parameter = GetInt(valueConfig, "effectTypeSecondSubtype_");
                object entry = attribute > 0 && attribute < 0x61 && entries != null && attribute < entries.Length
                    ? entries.GetValue(attribute) : null;
                var row = MakeEffectRow(parent, configId);
                row["effectType"] = 12;
                row["attrType"] = attribute;
                row["attributeType"] = attribute;
                row["parameterType"] = parameter;
                row["baseStatOnSnapshot"] = ReadFdp(entry, "origin") + ReadFdp(entry, "baseAmend");
                row["pctStatOnSnapshot"] = ReadFdp(entry, "percentAmend");
                row["fromOwnerSnapshot"] = true;
                records.Add(row);
            }
        }
        return records;
    }

    private void HandleWeaponSetup(object weapon) => CaptureEffects(_weaponEffects, weapon, null);
    private void HandleWeaponSetupWithOwner(object weapon, object owner) => CaptureEffects(_weaponEffects, weapon, owner);
    private void HandleAreaCopyBattleData(object area) => CaptureEffects(_areaEffects, area, null);
    private void HandleGetBothAllInfo(object actor)
    {
        object source = GetStaticField(_actorType, "fromActorTemp");
        _actorEffectsSnapshot = new EffectCapture(source, CurrentTimeString(),
            CollectEffectRows(source, requireStackAlive: true));
    }

    private void CaptureEffects(Dictionary<object, EffectCapture> captures, object entity, object explicitSource)
    {
        if (entity == null) return;
        object sourceEntity = explicitSource
            ?? GetFieldOrProp(entity, "owner")
            ?? GetFieldOrProp(entity, "_owner")
            ?? GetFieldOrProp(entity, "_owner_k__BackingField")
            ?? GetFieldOrProp(entity, "_fxPlayer_k__BackingField")
            ?? GetFieldOrProp(entity, "fxPlayer");
        object source = sourceEntity;
        if (source != null && _resolveSummonSource != null)
        {
            object[] args = { source, null };
            if (_resolveSummonSource.Invoke(null, args) is true && args[1] != null)
                source = args[1];
        }
        captures[entity] = new EffectCapture(source, CurrentTimeString(),
            CollectEffectRows(source, requireStackAlive: false));
    }

    private static Dictionary<int, JObject> CollectEffectRows(object source, bool requireStackAlive)
    {
        var records = new Dictionary<int, JObject>();
        if (source == null) return records;
        if (GetFieldOrProp(GetFieldOrProp(source, "effectManage"), "effectsDict") is not IDictionary dict)
            return records;
        foreach (DictionaryEntry item in dict)
        {
            object effect = item.Value;
            if (effect == null || GetBool(effect, "removed")) continue;
            if (requireStackAlive && !EffectStackAlive(effect)) continue;
            int id = GetInt(effect, "id");
            records[id] = MakeEffectRow(effect, GetEffectConfigId(effect));
        }
        return records;
    }

    private void HandleCalculateNormalDamage(
        object fromActor,
        object toActor,
        object hitCfg,
        int skillLevelZeroBased,
        bool isCrit,
        bool isDot,
        int hudColor,
        FDP[] outParams,
        long finalDamage)
    {
        HitCount++;
        TotalDamage += finalDamage;

        double D(int idx, int decimals = 4)
            => outParams != null && idx < outParams.Length ? Math.Round(outParams[idx].AsDouble(), decimals) : 0.0;

        int hitType = 1;
        object damageTypeValue = GetStaticField(_actorType, "damageTypeTemp");
        if (damageTypeValue is int damageTypeInt) hitType = damageTypeInt;
        else if (damageTypeValue != null && damageTypeValue.GetType().IsEnum)
            hitType = Convert.ToInt32(damageTypeValue);

        object fromWeapon = GetStaticField(_actorType, "fromWeaponTemp");
        object fromArea = GetStaticField(_actorType, "fromAreaTemp");
        object fromInfo = GetStaticField(_actorType, "fromAdditionalAttrInfo");
        object toInfo = GetStaticField(_actorType, "toAdditionalAttrInfo");

        EffectCapture capture = null;
        if (hitType == 2 && fromWeapon != null) _weaponEffects.TryGetValue(fromWeapon, out capture);
        if (capture == null && hitType == 5 && fromArea != null) _areaEffects.TryGetValue(fromArea, out capture);
        if (capture == null && _actorEffectsSnapshot != null) capture = _actorEffectsSnapshot;

        var hitObj = new JObject
        {
            ["Type"] = "Hit",
            ["Time"] = CurrentTimeString()
        };
        if (capture != null) hitObj["SnapshotAt"] = capture.Time;
        if (fromActor != null) hitObj["Attacker"] = FormatActorId(fromActor);
        if (toActor != null) hitObj["Defender"] = FormatActorId(toActor);
        hitObj["HitType"] = hitType;

        if (hitCfg != null)
        {
            var hitCfgObj = new JObject
            {
                ["hitDamageId"] = GetInt(hitCfg, "id_") != 0 ? GetInt(hitCfg, "id_") : GetInt(hitCfg, "Id"),
                ["levelTypeData"] = GetInt(hitCfg, "levelTypeData_") != 0 ? GetInt(hitCfg, "levelTypeData_") : GetInt(hitCfg, "LevelTypeData"),
                ["levelData"] = GetInt(hitCfg, "levelData_") != 0 ? GetInt(hitCfg, "levelData_") : GetInt(hitCfg, "LevelData"),
                ["mainOrSupport"] = GetInt(hitCfg, "mainOrSupport_") != 0 ? GetInt(hitCfg, "mainOrSupport_") : GetInt(hitCfg, "MainOrSupport"),
                ["sourceType"] = GetInt(hitCfg, "sourceType_") != 0 ? GetInt(hitCfg, "sourceType_") : GetInt(hitCfg, "SourceType"),
                ["damageType"] = GetInt(hitCfg, "damageType_") != 0 ? GetInt(hitCfg, "damageType_") : GetInt(hitCfg, "DamageType"),
                ["effectType"] = GetInt(hitCfg, "effectType_") != 0 ? GetInt(hitCfg, "effectType_") : GetInt(hitCfg, "EffectType"),
                ["elementType"] = GetInt(hitCfg, "elementType_") != 0 ? GetInt(hitCfg, "elementType_") : GetInt(hitCfg, "ElementType"),
                ["damageBonusType"] = GetInt(hitCfg, "damageBonusType_") != 0 ? GetInt(hitCfg, "damageBonusType_") : GetInt(hitCfg, "DamageBonusType"),
                ["skillId"] = GetInt(hitCfg, "skillId_") != 0 ? GetInt(hitCfg, "skillId_") : GetInt(hitCfg, "SkillId"),
                ["skillSlotType"] = GetInt(hitCfg, "skillSlotType_") != 0 ? GetInt(hitCfg, "skillSlotType_") : GetInt(hitCfg, "SkillSlotType"),
                ["energyCharge"] = GetInt(hitCfg, "energyCharge_") != 0 ? GetInt(hitCfg, "energyCharge_") : GetInt(hitCfg, "EnergyCharge")
            };
            string hitInfo = (GetFieldOrProp(hitCfg, "hitdamageInfo_") ?? GetFieldOrProp(hitCfg, "HitdamageInfo")) as string;
            if (hitInfo != null) hitCfgObj["info"] = hitInfo;
            hitObj["HitConfig"] = hitCfgObj;
        }

        hitObj["DamageParams"] = new JObject
        {
            ["skillLevel"] = skillLevelZeroBased + 1,
            ["isCrit"] = isCrit,
            ["isDot"] = isDot,
            ["hudColor"] = hudColor,
            ["skillPercentAmend"] = D(0, 6),
            ["talentGroupPercentAmend"] = D(1),
            ["skillAbsAmend"] = D(2),
            ["talentGroupAbsAmend"] = D(3),
            ["perkIntensityRatio"] = D(4),
            ["slotDmgRatio"] = D(5),
            ["fromEE"] = D(6),
            ["erAmend"] = D(7),
            ["defAmend"] = D(8),
            ["rcdSlotDmgRatio"] = D(9),
            ["toEERCD"] = D(10),
            ["skillIntensityRatio"] = D(11),
            ["toughnessBrokenDmgRatio"] = D(12),
            ["critRatio"] = D(13),
            ["envAmendRatio"] = D(14),
            ["finalDamage"] = finalDamage
        };

        if (fromActor != null)
        {
            hitObj["AttackerStats"] = BuildStatsSnapshot(fromInfo, hitCfg);
            var attackerSpecial = BuildSpecialAttrsSnapshot(fromActor);
            if (attackerSpecial != null) hitObj["AttackerSpecial"] = attackerSpecial;
            hitObj["AttackerBuffs"] = BuildBuffSnapshot(fromActor);
            var attackerEffects = BuildEffectSnapshot(fromActor, capture);
            if (attackerEffects != null) hitObj["AttackerEffects"] = attackerEffects;
            var attackerDict = BuildAdditionalAttributeSnapshot(
                GetStaticField(_actorType, "fromAdditionalAttrDict") as IDictionary, fromActor, hitCfg, fromInfo);
            if (attackerDict.Count > 0) hitObj["AttackerAttrDict"] = attackerDict;
        }
        if (toActor != null)
        {
            hitObj["DefenderStats"] = BuildStatsSnapshot(toInfo, hitCfg);
            var defenderSpecial = BuildSpecialAttrsSnapshot(toActor);
            if (defenderSpecial != null) hitObj["DefenderSpecial"] = defenderSpecial;
            hitObj["DefenderBuffs"] = BuildBuffSnapshot(toActor);
            var defenderEffects = BuildEffectSnapshot(toActor, null);
            if (defenderEffects != null) hitObj["DefenderEffects"] = defenderEffects;
            var defenderDict = BuildAdditionalAttributeSnapshot(
                GetStaticField(_actorType, "toAdditionalAttrDict") as IDictionary, toActor, hitCfg, toInfo);
            if (defenderDict.Count > 0) hitObj["DefenderAttrDict"] = defenderDict;
        }

        if (isDot && GetInt(hitCfg, "energyCharge_") > 0)
        {
            hitObj["Energy"] = new JObject
            {
                ["raw"] = Math.Round(GetInt(hitCfg, "energyCharge_") / 10000.0, 4),
                ["gained"] = 0.0,
                ["reason"] = "dot"
            };
        }
        else if (!isDot && _pendingEnergy != null && ReferenceEquals(_pendingEnergy.Actor, fromActor)
            && (hitCfg == null || _pendingEnergy.SkillId == GetInt(hitCfg, "skillId_")))
        {
            var pending = _pendingEnergy;
            _pendingEnergy = null;
            if (pending.RawFp > 0 || pending.GainedFp > 0)
            {
                var en = new JObject
                {
                    ["raw"] = Math.Round(pending.RawFp / 4294967296.0, 4),
                    ["gained"] = Math.Round(pending.GainedFp / 4294967296.0, 4),
                    ["reason"] = pending.Reason
                };
                if (pending.HasPool)
                {
                    en["poolCur"] = Math.Round(pending.PoolCurAfterFp / 4294967296.0, 4);
                    en["poolMax"] = Math.Round(pending.PoolMaxFp / 4294967296.0, 4);
                }
                en["attackId"] = pending.AttackId;
                hitObj["Energy"] = en;
            }
        }

        if (fromActor != null && _summonLinks.TryGetValue(fromActor, out var summon))
        {
            hitObj["SummonAttrType"] = summon.Type;
            hitObj["UseSummonHit"] = summon.UseSummonHit;
        }

        _appliedHittedEffects.Clear();
        WriteLine(hitObj);
    }

    private static object GetBuffOwner(object buff)
        => GetFieldOrProp(GetFieldOrProp(buff, "_buffCom"), "OwnerActor");

    private JArray BuildAdditionalAttributeSnapshot(IDictionary entries, object actor, object hitConfig, object attributeInfo = null)
    {
        var rows = new JArray();
        if (entries == null) return rows;
        foreach (DictionaryEntry item in entries)
        {
            if (item.Key is not int id || item.Value is not int stacks) continue;
            var row = new JObject { ["attrId"] = id, ["stacks"] = stacks };
            if (actor != null && _dataController != null && _getOnceAttribute != null && _resolveValueConfig != null)
            {
                object config = _getOnceAttribute.Invoke(_dataController, new object[] { id });
                if (config != null)
                {
                    int baseId = GetInt(config, "id_");
                    int levelType = GetInt(config, "levelTypeData_");
                    int levelData = GetInt(config, "levelData_");
                    var enumType = _resolveValueConfig.GetParameters()[2].ParameterType;
                    int valueId = (int)_resolveValueConfig.Invoke(null, new[] { actor, (object)baseId, Enum.ToObject(enumType, levelType), levelData });
                    row["valueConfigId"] = valueId;
                    object valueConfig = _getOnceAttributeValue?.Invoke(_dataController, new object[] { valueId });
                    if (valueConfig != null && attributeInfo != null && hitConfig != null)
                    {
                        var applicable = ApplicableAttributeSlots(valueConfig, hitConfig, attributeInfo, valueId);
                        if (applicable != null)
                        {
                            int activeCount = 0;
                            foreach (var slot in applicable) if (slot.Applies) activeCount++;
                            if (activeCount == 0 && applicable.Count > 0) continue;
                            if (activeCount < applicable.Count)
                            {
                                // A single config can mix global and element-specific slots.
                                // The viewer's normal expansion would reintroduce the slots
                                // that did not apply to this hit, so provide its supported
                                // pre-enriched per-slot form for this case.
                                foreach (var slot in applicable)
                                {
                                    if (!slot.Applies) continue;
                                    var itemRow = (JObject)row.DeepClone();
                                    itemRow["configId"] = id;
                                    itemRow["name"] = id.ToString();
                                    itemRow["slotNum"] = slot.Number;
                                    itemRow["attrType"] = slot.Attribute;
                                    itemRow["subType"] = slot.Parameter;
                                    itemRow["value"] = slot.Value / 10000.0;
                                    itemRow["_dictEnriched"] = true;
                                    rows.Add(itemRow);
                                }
                                continue;
                            }
                        }
                    }
                }
            }
            rows.Add(row);
        }
        return rows;
    }

    private sealed record AttributeSlot(int Number, int Attribute, int Parameter, int Value, bool Applies);

    private static List<AttributeSlot> ApplicableAttributeSlots(object valueConfig, object hitConfig, object attributeInfo, int valueId)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var elementCheck = attributeInfo.GetType().GetMethod("IsElementCombineAttr", flags);
        var damageCheck = attributeInfo.GetType().GetMethod("IsDamageTypeCombineAttr", flags);
        if (elementCheck == null || damageCheck == null) return null;

        bool IsCombined(MethodInfo method, int attribute, int type)
        {
            var parameters = method.GetParameters();
            return (bool)method.Invoke(attributeInfo, new[] {
                Enum.ToObject(parameters[0].ParameterType, attribute),
                Enum.ToObject(parameters[1].ParameterType, type), (object)valueId });
        }

        int hitElement = GetInt(hitConfig, "elementType_");
        int hitDamageType = GetInt(hitConfig, "damageType_");
        var slots = new List<AttributeSlot>();
        for (int i = 1; i <= 3; i++)
        {
            int attribute = GetInt(valueConfig, $"attributeType{i}_");
            int parameter = GetInt(valueConfig, $"parameterType{i}_");
            int value = GetInt(valueConfig, $"value{i}_");
            if (attribute == 0 || value == 0) continue;
            int element = GetInt(valueConfig, $"elementType{i}_");
            int damageType = GetInt(valueConfig, $"damageType{i}_");
            bool matches = IsCombined(elementCheck, attribute, element)
                ? element == hitElement
                : !IsCombined(damageCheck, attribute, damageType) || damageType == hitDamageType;
            slots.Add(new AttributeSlot(i, attribute, parameter, value, matches));
        }
        return slots;
    }

    private static JObject BuildBuffSnapshot(object actor)
    {
        var list = GetFieldOrProp(GetFieldOrProp(actor, "buffComponent"), "BuffList") as IList;
        if (list == null) return new JObject { ["buffCount"] = 0, ["buffs"] = new JArray() };

        var buffs = new JArray();
        foreach (var buff in list)
        {
            if (buff == null) continue;
            buffs.Add(new JObject
            {
                ["configId"] = GetNestedInt(buff, "buffConfig", "id_"),
                ["stacks"] = GetInt(buff, "buffNum"),
                ["totalTime"] = Math.Round(ReadFp(buff, "configBuffTime"), 2),
                ["leftTime"] = Math.Round(ReadFp(buff, "buffLeftTime"), 2)
            });
        }
        return new JObject { ["buffCount"] = list.Count, ["buffs"] = buffs };
    }

    private static JObject MakeEffectRow(object effect, int configId)
    {
        var row = new JObject
        {
            ["configId"] = configId,
            ["valueConfigId"] = GetInt(GetEffectValueConfig(effect), "id_"),
            ["sourceType"] = GetInt(effect, "sourceType"),
            ["damage"] = GetLong(effect, "Damage")
        };
        object owner = GetFieldOrProp(effect, "_owner");
        if (owner != null) row["owner"] = FormatActorId(owner);
        return row;
    }

    private JObject BuildCapturedEffectSnapshot(EffectCapture capture)
        => BuildEffectSnapshot(capture?.Source, capture);

    private JObject BuildEffectSnapshot(object resolveActor, EffectCapture capture)
    {
        object managerActor = resolveActor ?? capture?.Source;
        if (managerActor == null) return null;
        object manager = GetFieldOrProp(managerActor, "effectManage");
        if (manager == null) return null;
        if (GetFieldOrProp(manager, "effectsDict") is not IDictionary dict) return null;

        var rows = new JArray();
        AppendInheritedEffects(rows, resolveActor ?? managerActor);

        if (capture != null)
        {
            var liveById = new Dictionary<int, object>();
            foreach (DictionaryEntry item in dict)
            {
                object effect = item.Value;
                if (effect == null || GetBool(effect, "removed")) continue;
                liveById[GetInt(effect, "id")] = effect;
            }
            object managerOwnedActor = GetFieldOrProp(manager, "_actor") ?? managerActor;
            string actorId = managerOwnedActor != null ? FormatActorId(managerOwnedActor) : "";
            foreach (var pair in capture.Effects)
            {
                bool usedLive = false;
                if (liveById.TryGetValue(pair.Key, out object effect))
                {
                    int baseConfigId = GetEffectConfigId(effect);
                    if (!IsEffectAlive(effect))
                    {
                        // Registered but dormant: skip the entry AND the instance fallback.
                        usedLive = true;
                    }
                    else if (AppendEffectRows(rows, effect, baseConfigId))
                    {
                        usedLive = true;
                    }
                }
                if (!usedLive)
                {
                    var fallback = BuildInstanceFallbackRow(pair.Key, actorId)
                        ?? pair.Value?.DeepClone() as JObject;
                    if (fallback != null) rows.Add(fallback);
                }
            }
        }
        else
        {
            foreach (DictionaryEntry entry in dict)
            {
                object effect = entry.Value;
                if (effect == null || GetBool(effect, "removed")) continue;
                int baseConfigId = GetEffectConfigId(effect);
                if (!IsEffectAlive(effect)) continue;
                AppendEffectRows(rows, effect, baseConfigId);
            }
        }

        var timeTriggers = new JArray();
        if (GetFieldOrProp(manager, "_timeTriggerEffects") is IEnumerable timeEffects)
        {
            foreach (object effect in timeEffects)
            {
                if (effect == null) continue;
                object config = GetFieldOrProp(effect, "effectConfig")
                    ?? GetFieldOrProp(effect, "_effectConfig_k__BackingField");
                int trigger = GetInt(config, "trigger_");
                if (trigger == 3 || trigger == 5) continue;
                if (!EffectStackAlive(effect)) continue;
                timeTriggers.Add(new JObject
                {
                    ["id"] = GetInt(effect, "id"),
                    ["configId"] = GetInt(config, "id_"),
                    ["sourceType"] = GetInt(effect, "sourceType"),
                    ["effectType"] = GetInt(effect, "_effectType")
                });
            }
        }
        return new JObject
        {
            ["liveCount"] = dict.Count,
            ["effects"] = rows,
            ["timeTriggerEffects"] = timeTriggers
        };
    }

    private void AppendInheritedEffects(JArray rows, object actor)
    {
        if (actor == null) return;
        if (!_summonLinks.TryGetValue(actor, out var summon)) return;
        JArray inherited = summon.Effects;
        if (summon.Type == 2 && summon.Player != null)
        {
            if (!_playerEffectSnapshots.TryGetValue(summon.Player, out inherited))
                inherited = null;
        }
        if (inherited == null) return;
        foreach (var row in inherited)
            if (row != null) rows.Add(row.DeepClone());
    }

    private JObject BuildInstanceFallbackRow(int instanceId, string actorId)
    {
        EffectInstanceInfo info = null;
        if (!string.IsNullOrEmpty(actorId)
            && _effectInstances.TryGetValue((actorId, instanceId), out var scoped))
        {
            info = scoped;
        }
        else if (_effectInstanceConfig.TryGetValue(instanceId, out int cfgId))
        {
            info = new EffectInstanceInfo(cfgId, 0, 0, 0, 0, 0, null);
        }
        if (info == null) return null;
        var row = new JObject
        {
            ["configId"] = info.ConfigId,
            ["valueConfigId"] = info.ValueConfigId,
            ["sourceType"] = info.SourceType,
            ["damage"] = info.Damage
        };
        if (!string.IsNullOrEmpty(info.OwnerId) && info.OwnerId != "null")
            row["owner"] = info.OwnerId;
        return row;
    }

    private bool IsEffectAlive(object effect)
        => EffectStackAlive(effect) || _appliedHittedEffects.ContainsKey(effect);

    private static bool EffectStackAlive(object effect)
    {
        object stack = GetFieldOrProp(effect, "_effectStack");
        if (stack == null) return false;
        if (stack is ICollection collection) return collection.Count > 0;
        if (stack is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
                if (item != null) return true;
        }
        return false;
    }

    private bool AppendEffectRows(JArray rows, object effect, int baseConfigId)
    {
        bool any = false;
        foreach (object stackEntry in EnumerateEffectStackBottomToTop(GetFieldOrProp(effect, "_effectStack")))
        {
            object parent = stackEntry != null ? GetFieldOrProp(stackEntry, "_effect") : null;
            if (parent == null) continue;
            rows.Add(MakeEffectRow(parent, baseConfigId));
            any = true;
        }
        // Per-hit attribute fixes can pop their stack before damage is logged,
        // while their changes still remain in the damage calculation's overlay.
        if (!any && _appliedHittedEffects.TryGetValue(effect, out var applied))
        {
            foreach (var row in applied) rows.Add(row.DeepClone());
            any = applied.Count > 0;
        }
        return any;
    }

    // The reference logger walks the Stack<T> backing array from index 0..size-1
    // (bottom-to-top); IEnumerable on Stack<T> yields top-to-bottom instead.
    private static IEnumerable<object> EnumerateEffectStackBottomToTop(object stack)
    {
        if (stack is not IEnumerable enumerable) yield break;
        var items = new List<object>();
        foreach (object item in enumerable) items.Add(item);
        for (int i = items.Count - 1; i >= 0; i--) yield return items[i];
    }

    private static bool NearZero(double v) => v > -1e-7 && v < 1e-7;

    private static JObject BuildSpecialAttrsSnapshot(object actor)
    {
        if (actor == null) return null;
        object list = GetFieldOrProp(actor, "specialAttributeList");
        if (list == null) return null;
        if (GetFieldOrProp(list, "entries") is not Array entries) return null;

        var sattrs = new JArray();
        int count = Math.Min(entries.Length, 64);
        for (int i = 0; i < count; i++)
        {
            object entry = entries.GetValue(i);
            if (entry == null) continue;
            double current = ReadFdp(entry, "current");
            int maxType = GetInt(entry, "max_type");
            if (NearZero(current) && maxType == 0) continue;
            sattrs.Add(new JObject
            {
                ["id"] = i,
                ["current"] = Math.Round(current, 6),
                ["maxType"] = maxType
            });
        }
        return new JObject { ["specialAttrs"] = sattrs };
    }

    private static JObject BuildStatsSnapshot(object attrInfo, object hitConfig)
    {
        var arr = new JArray();
        var attrList = attrInfo != null ? GetFieldOrProp(attrInfo, "attributeList") : null;
        var entries = attrList != null ? GetFieldOrProp(attrList, "entries") as Array : null;
        if (entries == null) return new JObject();
        var baseOverlay = new double[98];
        var absOverlay = new double[98];
        var pctOverlay = new double[98];
        if (GetFieldOrProp(attrInfo, "attributeWithElementOrDamageTypeDict") is IDictionary overlays)
        {
            int hitElement = GetInt(hitConfig, "elementType_");
            int hitDamage = GetInt(hitConfig, "damageType_");
            foreach (DictionaryEntry overlay in overlays)
            {
                if (overlay.Key is not int key || overlay.Value is not FDP value) continue;
                int attribute = (key >> 16) & 0xff;
                if (attribute >= baseOverlay.Length) continue;
                bool isElement = ((key >> 24) & 0xff) != 0;
                int type = (key >> 8) & 0xff;
                if (hitConfig != null && type != (isElement ? hitElement : hitDamage)) continue;
                switch (key & 3)
                {
                    case 0: baseOverlay[attribute] += value.AsDouble(); break;
                    case 1: absOverlay[attribute] += value.AsDouble(); break;
                    case 2: pctOverlay[attribute] += value.AsDouble(); break;
                }
            }
        }

        for (int id = 0; id < 98; id++)
        {
            var e = id < entries.Length ? entries.GetValue(id) : null;
            if (e == null) { arr.Add(new JObject()); continue; }

            double o = ReadFdp(e, "origin");
            double b = ReadFdp(e, "baseAmend") + baseOverlay[id];
            double p = ReadFdp(e, "percentAmend") + pctOverlay[id];
            double a = ReadFdp(e, "absAmend") + absOverlay[id];
            if (NearZero(o) && NearZero(b) && NearZero(p) && NearZero(a))
            {
                arr.Add(new JObject());
                continue;
            }
            var jo = new JObject { ["id"] = id };
            if (!NearZero(o)) jo["origin"] = Math.Round(o, 4);
            if (!NearZero(b)) jo["base"] = Math.Round(b, 4);
            if (!NearZero(p)) jo["pct"] = Math.Round(p, 4);
            if (!NearZero(a)) jo["abs"] = Math.Round(a, 4);
            arr.Add(jo);
        }

        return new JObject { ["attrs"] = arr };
    }

    private string CurrentTimeString()
        => FormatTimeRaw(_combatStartSet ? Math.Max(0, _gameTimeRaw - _combatStartRaw) : _gameTimeRaw);

    private static string FormatTimeRaw(long fpRaw)
    {
        double sec = fpRaw / 4294967296.0;
        if (sec < 0) sec = 0;
        int totalMs = (int)Math.Round(sec * 1000.0);
        int mins = totalMs / 60000;
        int secs = (totalMs % 60000) / 1000;
        int ms = totalMs % 1000;
        return $"{mins:D2}:{secs:D2}.{ms:D3}";
    }

    private static string FormatActorId(object actor)
    {
        if (actor == null) return "null";
        var attrList = GetFieldOrProp(actor, "attributeList");
        bool isPlayer = attrList != null && GetBool(attrList, "isBelongToPlayer");
        int dataId = GetInt(actor, "dataID");
        if (dataId == 0) dataId = GetInt(actor, "_dataID_k__BackingField");
        int skinId = GetInt(actor, "skinID");
        if (skinId == 0) skinId = GetInt(actor, "skinId");
        if (skinId == 0) skinId = GetInt(actor, "_skinID_k__BackingField");
        return isPlayer ? $"p:{dataId}" : $"e:{skinId}";
    }

    private void WriteLine(JObject obj)
    {
        _writer.WriteLine(obj.ToString(Formatting.None));
    }

    public void Flush() => _writer.Flush();

    public void Dispose()
    {
        Detach();
        _writer.Flush();
        _writer.Dispose();
    }

    private static object GetStaticField(Type t, string name)
        => t?.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);

    private static object GetEffectConfig(object effect)
        => GetFieldOrProp(effect, "effectConfig") ?? GetFieldOrProp(effect, "_effectConfig_k__BackingField");

    private static object GetEffectValueConfig(object effect)
        => GetFieldOrProp(effect, "effectValueConfig") ?? GetFieldOrProp(effect, "_effectValueConfig_k__BackingField");

    private static int GetEffectConfigId(object effect)
        => GetInt(GetEffectConfig(effect), "id_");

    private static object GetFieldOrProp(object obj, string name)
    {
        if (obj == null) return null;
        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        for (Type t = obj.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, bf | BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(obj);
            var p = t.GetProperty(name, bf | BindingFlags.DeclaredOnly);
            if (p != null) return p.GetValue(obj);
        }
        return null;
    }

    private static int GetInt(object obj, string name)
    {
        var v = GetFieldOrProp(obj, name);
        return v is int i ? i : (v is long l ? (int)l : (v != null && v.GetType().IsEnum ? Convert.ToInt32(v) : 0));
    }

    private static long GetLong(object obj, string name)
    {
        var v = GetFieldOrProp(obj, name);
        return v is long l ? l : v is int i ? i : 0;
    }

    private static bool GetBool(object obj, string name)
        => GetFieldOrProp(obj, name) is bool b && b;

    private static int GetNestedInt(object obj, string childName, string leafName)
        => GetInt(GetFieldOrProp(obj, childName), leafName);

    private static double ReadFdp(object obj, string fieldName)
    {
        var v = GetFieldOrProp(obj, fieldName);
        return v is FDP fdp ? fdp.AsDouble() : 0.0;
    }

    private static double ReadFp(object obj, string fieldName)
    {
        var v = GetFieldOrProp(obj, fieldName);
        return v is FP fp ? fp.AsDouble() : 0.0;
    }
}

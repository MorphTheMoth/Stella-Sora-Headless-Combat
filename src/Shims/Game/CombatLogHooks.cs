using System;
using TrueSync;

/// <summary>
/// Static instrumentation bridge inside Game.dll so load-time dnlib weaving of Hotfix.dec.dll
/// needs zero extra AssemblyRefs.
/// </summary>
public static class CombatLogHooks
{
    public static Action<FP> OnUpdateLogic;
    public static Action<int> OnSpawnSkill;
    public static Action<int, int, bool> OnButtonInput;
    public static Action<object, int> OnAssistSkillInput;
    public static Action<object, bool> OnMovementInput;
    public static Action<object, int, FP, object, int> OnAddEnergy;
    public static Action<object, int, FP, object, int> OnAddEnergyExit;
    public static Action<object, object, object, int, bool, bool, int, FDP[], long> OnCalculateNormalDamageExit;
    public static Action<object, int, object> OnBuffExcuteExit;
    public static Action<object, int> OnBuffEndEntry;
    public static Action<object> OnEffectInitExit;
    public static Action<object> OnEffectClearEntry;
    public static Action<object> OnHittedAttriFixEntry;
    public static Action<object> OnWeaponSetupExit;
    public static Action<object, object> OnWeaponSetupExitWithOwner;
    public static Action<object> OnAreaCopyBattleDataExit;
    public static Action<object> OnGetBothAllInfoExit;
    public static Action<object> OnSavePlayerSnapshotExit;
    public static Action<object, object, bool> OnSetPlayerSummonAttrExit;
    public static Action OnBattleStart;
    public static Action<object, object, object, int> OnBuffEffectInitExit;
    public static Action<object, object> OnParseSummonCfgExit;
    public static Action<object, int, TSVector2, FP, FP, FP, FP, FP, FP> OnHitBoxAreaHit;

    public static bool HasHitBoxSubscribers => OnHitBoxAreaHit != null;

    public static void FireUpdateLogic(FP logicDeltaTime) => OnUpdateLogic?.Invoke(logicDeltaTime);
    public static void FireSpawnSkill(int skillId) => OnSpawnSkill?.Invoke(skillId);
    public static void FireButtonInput(int actionKey, int buttonState, bool isSimulative)
        => OnButtonInput?.Invoke(actionKey, buttonState, isSimulative);
    public static void FireAssistSkillInput(object actor, int actionKey)
        => OnAssistSkillInput?.Invoke(actor, actionKey);
    public static void FireMovementInput(object actor, bool hasInput)
        => OnMovementInput?.Invoke(actor, hasInput);
    public static void FireAddEnergy(object playerCtrl, int uniqueAttackId, FP energy, object actor, int skillId)
        => OnAddEnergy?.Invoke(playerCtrl, uniqueAttackId, energy, actor, skillId);
    public static void FireAddEnergyExit(object playerCtrl, int uniqueAttackId, FP energy, object actor, int skillId)
        => OnAddEnergyExit?.Invoke(playerCtrl, uniqueAttackId, energy, actor, skillId);
    public static void FireCalculateNormalDamageExit(
        object fromActor, object toActor, object hitCfg,
        int skillLevel, bool isCrit, bool isDot,
        int hudColor, FDP[] outParams, long finalDamage)
        => OnCalculateNormalDamageExit?.Invoke(fromActor, toActor, hitCfg, skillLevel, isCrit, isDot, hudColor, outParams, finalDamage);
    public static void FireBuffExcuteExit(object buffEntity, int addType, object fromActor)
        => OnBuffExcuteExit?.Invoke(buffEntity, addType, fromActor);
    public static void FireBuffEndEntry(object buffEntity, int removeType)
        => OnBuffEndEntry?.Invoke(buffEntity, removeType);
    public static void FireEffectInitExit(object effect) => OnEffectInitExit?.Invoke(effect);
    public static void FireEffectClearEntry(object effectBase) => OnEffectClearEntry?.Invoke(effectBase);
    public static void FireHittedAttriFixEntry(object fix) => OnHittedAttriFixEntry?.Invoke(fix);
    public static void FireWeaponSetupExit(object weapon) => OnWeaponSetupExit?.Invoke(weapon);
    public static void FireWeaponSetupExitWithOwner(object weapon, object owner)
        => OnWeaponSetupExitWithOwner?.Invoke(weapon, owner);
    public static void FireAreaCopyBattleDataExit(object area) => OnAreaCopyBattleDataExit?.Invoke(area);
    public static void FireGetBothAllInfoExit(object actor) => OnGetBothAllInfoExit?.Invoke(actor);
    public static void FireSavePlayerSnapshotExit(object player) => OnSavePlayerSnapshotExit?.Invoke(player);
    public static void FireSetPlayerSummonAttrExit(object monster, object player, bool isSnapshot)
        => OnSetPlayerSummonAttrExit?.Invoke(monster, player, isSnapshot);
    public static void FireBattleStart() => OnBattleStart?.Invoke();
    public static void FireBuffEffectInitExit(object owner, object fromActor, object buffEffectConfig, int buffUid)
        => OnBuffEffectInitExit?.Invoke(owner, fromActor, buffEffectConfig, buffUid);
    public static void FireParseSummonCfgExit(object summonInfo, object cfgData)
        => OnParseSummonCfgExit?.Invoke(summonInfo, cfgData);
    public static void FireHitBoxRect(object hitBox, FP width, FP length, TSVector2 pos, FP rot)
        => OnHitBoxAreaHit?.Invoke(hitBox, 0, pos, rot, FP.Zero, FP.Zero, FP.Zero, width, length);
    public static void FireHitBoxCircle(object hitBox, FP radius, FP innerRadius, TSVector2 pos)
        => OnHitBoxAreaHit?.Invoke(hitBox, 1, pos, FP.Zero, radius, innerRadius, FP.Zero, FP.Zero, FP.Zero);
    public static void FireHitBoxFan(object hitBox, FP angle, FP radius, FP innerRadius, TSVector2 pos, FP rot)
        => OnHitBoxAreaHit?.Invoke(hitBox, 2, pos, rot, radius, innerRadius, angle, FP.Zero, FP.Zero);

    public static void ResetAll()
    {
        OnUpdateLogic = null;
        OnSpawnSkill = null;
        OnButtonInput = null;
        OnAssistSkillInput = null;
        OnMovementInput = null;
        OnAddEnergy = null;
        OnAddEnergyExit = null;
        OnCalculateNormalDamageExit = null;
        OnBuffExcuteExit = null;
        OnBuffEndEntry = null;
        OnEffectInitExit = null;
        OnEffectClearEntry = null;
        OnHittedAttriFixEntry = null;
        OnWeaponSetupExit = null;
        OnWeaponSetupExitWithOwner = null;
        OnAreaCopyBattleDataExit = null;
        OnGetBothAllInfoExit = null;
        OnSavePlayerSnapshotExit = null;
        OnSetPlayerSummonAttrExit = null;
        OnBattleStart = null;
        OnBuffEffectInitExit = null;
        OnParseSummonCfgExit = null;
        OnHitBoxAreaHit = null;
    }
}

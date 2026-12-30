using System;
using System.Collections;
using System.Reflection;
using TrueSync;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Optional positioning helper for Wraith (char 143), whose AIScript.Character._14301 switches
/// between melee (Atk_Jian, sword skill) and ranged (Atk_Qiang, bullet skill) at
/// DistanceWithRadius(target) == 3.3m while Character.json advertises RANGED (10.0m).
/// </summary>
public sealed class WraithRangeController
{
    public const int WraithCharId = 143;
    public const double SwitchAttackModeDistance = 3.3;
    public const double MeleeAttackRangeCap = 3.25;
    public const double MeleeSkillAutoRange = 3.0;
    public const double MeleeStopPadding = 0.20;
    public const double MeleeStopMin = 1.8;
    public const double MeleeStopMax = 2.25;
    public const double MeleeReplayEnterRange = 2.0;
    public const double MeleeReplayExitRange = 2.6;
    public const double RangedMinDistance = 4.0;
    public const double RangedResumeDistance = 5.0;
    public const double RangedReplayStopDistance = 7.5;
    public const double RangedStrafeMinDistance = 4.5;
    public const double AutoExtraStopDistance = 1.0;

    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly WraithRangeMode _mode;
    private readonly object _ctrl;
    private readonly object _pc;
    private readonly PropertyInfo _monsterActorsProp;
    private readonly PropertyInfo _activedActorProp;
    private readonly FieldInfo _moveHasInputField;
    private readonly FieldInfo _moveDirField;

    private bool _backingOff;
    private bool _closingIn;
    private bool _drivingSyntheticMove;

    public WraithRangeController(
        WraithRangeMode mode,
        Assembly hotfixAssembly,
        object adventureModuleController,
        object playerController)
    {
        _mode = mode;
        _ctrl = adventureModuleController;
        _pc = playerController;

        var moduleType = hotfixAssembly?.GetType("AdventureModuleController");
        _monsterActorsProp = moduleType?.GetProperty("monsterActors", AllInstance);

        var pcType = hotfixAssembly?.GetType("AdventurePlayerController");
        _activedActorProp = pcType?.GetProperty("ActivedPlayerActor", AllInstance);
        _moveHasInputField = pcType?.GetField("_movementHasInputBuffer", AllInstance);
        _moveDirField = pcType?.GetField("_movementInputDirectionBuffer", AllInstance);
    }

    /// <summary>
    /// Computes the melee attackRange written onto Wraith's ActorSearchTarget so that
    /// FullAutoBattle (which subtracts extraStopDistance=1.0) stops outside collider overlap
    /// while staying strictly below distance_SwitchAttackMode (3.3m).
    /// </summary>
    public static double ComputeMeleeAttackRange(double actorRadius, double targetRadius)
    {
        double rSum = Math.Max(0.0, actorRadius) + Math.Max(0.0, targetRadius);
        double desiredStop = Math.Clamp(rSum + MeleeStopPadding, MeleeStopMin, MeleeStopMax);
        return Math.Min(MeleeAttackRangeCap, desiredStop + AutoExtraStopDistance);
    }

    public static bool ShouldBackOffInRangedMode(double distanceWithRadius, bool currentlyBackingOff)
    {
        if (!currentlyBackingOff && distanceWithRadius < RangedMinDistance)
            return true;
        if (currentlyBackingOff && distanceWithRadius >= RangedResumeDistance)
            return false;
        return currentlyBackingOff;
    }

    public static bool ShouldCloseInMeleeFallback(double distanceWithRadius, bool currentlyClosingIn)
    {
        if (!currentlyClosingIn && distanceWithRadius > MeleeReplayExitRange)
            return true;
        if (currentlyClosingIn && distanceWithRadius <= MeleeReplayEnterRange)
            return false;
        return currentlyClosingIn;
    }

    public static bool IsWraithActor(object actor)
    {
        if (actor == null) return false;
        var dataId = GetFieldOrProp(actor, "dataID");
        return dataId != null && Convert.ToInt32(dataId) == WraithCharId;
    }

    public static TSVector2 ComputeUnitDirection(TSVector2 from, TSVector2 to, TSVector2 fallback)
    {
        double dx = (to.x - from.x).AsDouble();
        double dy = (to.y - from.y).AsDouble();
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4) return fallback;
        return new TSVector2(FP.FromFloat((float)(dx / len)), FP.FromFloat((float)(dy / len)));
    }

    public void BeforeLogicTick(bool combatTimerStarted, bool isPaused, bool isReplayMode)
    {
        if (_mode == WraithRangeMode.Auto || isPaused || _ctrl == null || _pc == null)
            return;

        if (!combatTimerStarted)
        {
            ReleaseSyntheticMoveIfOwned();
            return;
        }

        var actor = _activedActorProp?.GetValue(_pc);
        if (!IsWraithActor(actor))
        {
            ReleaseSyntheticMoveIfOwned();
            return;
        }

        var target = ResolveTarget(actor);
        if (target == null)
        {
            ReleaseSyntheticMoveIfOwned();
            return;
        }

        double distWithRadius = ComputeDistanceWithRadius(actor, target);

        if (_mode == WraithRangeMode.Melee)
        {
            double actorRadius = ReadColliderRadius(actor, 0.5);
            double targetRadius = ReadColliderRadius(target, 1.5);
            double desiredAtkRange = ComputeMeleeAttackRange(actorRadius, targetRadius);

            var searchInfo = GetFieldOrProp(actor, "actorSearchTargetInfo");
            SetFieldOrProp(searchInfo, "attackRange", FP.FromFloat((float)desiredAtkRange));

            if (!isReplayMode)
            {
                var actorInfo = GetFieldOrProp(actor, "actorInfo");
                FP skillRange = FP.FromFloat((float)MeleeSkillAutoRange);
                SetFieldOrProp(actorInfo, "skillSemiAutoRng", skillRange);
                SetFieldOrProp(actorInfo, "ultimateSemiAutoRng", skillRange);

                // Safety fallback for giant bosses (rSum > MeleeStopMax) where TrackMove may stop early.
                double rSum = actorRadius + targetRadius;
                if (rSum > MeleeStopMax)
                {
                    _closingIn = ShouldCloseInMeleeFallback(distWithRadius, _closingIn);
                    if (_closingIn)
                    {
                        var dir = ComputeUnitDirection(ReadPosition(actor), ReadPosition(target), new TSVector2(FP.Zero, FP.One));
                        SetSyntheticMove(true, dir);
                    }
                    else
                    {
                        ReleaseSyntheticMoveIfOwned();
                    }
                }
                else
                {
                    _closingIn = false;
                    ReleaseSyntheticMoveIfOwned();
                }
            }
            return;
        }

        // WraithRangeMode.Ranged: keep native 10.0m attackRange; in Replay mode LogInputReplayDriver
        // owns synthetic movement so it never conflicts with hold/strafe logic.
        if (isReplayMode)
            return;

        _backingOff = ShouldBackOffInRangedMode(distWithRadius, _backingOff);
        if (_backingOff)
        {
            var awayDir = ComputeUnitDirection(ReadPosition(target), ReadPosition(actor), new TSVector2(FP.Zero, -FP.One));
            SetSyntheticMove(true, awayDir);
        }
        else
        {
            ReleaseSyntheticMoveIfOwned();
        }
    }

    private void SetSyntheticMove(bool hasInput, TSVector2 dir)
    {
        _moveHasInputField?.SetValue(_pc, hasInput);
        _moveDirField?.SetValue(_pc, dir);
        _drivingSyntheticMove = hasInput;
    }

    private void ReleaseSyntheticMoveIfOwned()
    {
        if (!_drivingSyntheticMove) return;
        _moveHasInputField?.SetValue(_pc, false);
        _moveDirField?.SetValue(_pc, TSVector2.zero);
        _drivingSyntheticMove = false;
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

    private static double ReadColliderRadius(object entity, double fallback)
    {
        var col = GetFieldOrProp(entity, "dtCollider");
        var rad = GetFieldOrProp(col, "Radius");
        return rad is FP fp && fp.AsDouble() > 0.0 ? fp.AsDouble() : fallback;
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

    private static TSVector2 ReadPosition(object entity)
    {
        var tr = GetFieldOrProp(entity, "tsTransform");
        var pos = GetFieldOrProp(tr, "Position");
        return pos is TSVector2 v ? v : TSVector2.zero;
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
}

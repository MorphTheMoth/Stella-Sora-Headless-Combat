using System;
using System.Collections;
using TrueSync;
using UnityEngine;

public class LockStepManager : MonoBehaviour
{
    public static LockStepManager Instance { get; protected set; }
    public static FP time { get; protected set; }
    public static FP unscaledTime { get; protected set; }
    public static FP fixedDeltaTime { get; protected set; } = FP.FromFloat(0.0333f);
    public static FP deltaTime { get; protected set; }
    public static FP unscaledDeltaTime { get; protected set; }
    public static int frameCount { get; protected set; }

    public Action onUpdate;
    protected int _pausedRC;
    protected FP _globalTimeScale = FP.One;
    protected FP _globalPerformTimeScale = FP.One;
    protected FP _globalTimeScaleMultiplier = FP.One;
    protected FP _logicTimeScale = FP.One;
    protected bool _inSettlementPerform;

    public bool paused => _pausedRC > 0;

    public static FP globalTimeScale
    {
        get => Instance != null ? Instance._globalTimeScale : FP.One;
        set
        {
            if (Instance == null || Instance._inSettlementPerform) return;
            Instance._globalTimeScale = value;
            Instance.OnTimeScaleChanged();
        }
    }

    public static FP globalPerformTimeScale
    {
        get => Instance != null ? Instance._globalPerformTimeScale : FP.One;
        set
        {
            if (Instance == null || Instance._inSettlementPerform) return;
            Instance._globalPerformTimeScale = value;
            Instance.OnTimeScaleChanged();
        }
    }

    public static FP globalTimeScaleMultiplier
    {
        get => Instance != null ? Instance._globalTimeScaleMultiplier : FP.One;
        set
        {
            if (Instance == null || Instance._inSettlementPerform) return;
            Instance._globalTimeScaleMultiplier = value;
            Instance.OnTimeScaleChanged();
        }
    }

    public static FP logicTimeScale
    {
        get => Instance != null ? Instance._logicTimeScale : FP.One;
        set
        {
            if (Instance == null) return;
            Instance._logicTimeScale = value;
            Instance.OnTimeScaleChanged();
        }
    }

    public static bool InSettlementPerform
    {
        get => Instance != null && Instance._inSettlementPerform;
        set { if (Instance != null) Instance._inSettlementPerform = value; }
    }

    public void Pause() { if (++_pausedRC == 1) OnPause(); }
    public void Resume() { if (--_pausedRC == 0) OnResume(); }

    public virtual void Reset()
    {
        unscaledDeltaTime = FP.Zero;
        deltaTime = FP.Zero;
        unscaledTime = FP.Zero;
        time = FP.Zero;
        frameCount = 0;
        _pausedRC = 0;
    }

    protected virtual void OnPause() { }
    protected virtual void OnResume() { }
    protected virtual void OnTimeScaleChanged() { }
}

namespace TrueSync
{
    public interface ICoroutineOwner
    {
        public static readonly FP UseDefaultDeltaTime = new FP(-FP.ONE);
        bool IsCoroutineAlive();
        bool IsCoroutineRunning();
        FP GetCoroutineDeltaTime();
    }

    public class CoroutineNode
    {
        public static readonly object YieldContinue = new object();
        public IEnumerator fiber;
        public ICoroutineOwner owner;
        public string tag;
        public bool finished;
        public int waitForFrame = -1;
        public FP waitForTime = new FP(-FP.ONE);
        public CoroutineNode waitForCoroutine;
        internal CoroutineNode listPrevious;
        internal CoroutineNode listNext;

        public CoroutineNode(IEnumerator fiber, ICoroutineOwner owner)
        {
            this.fiber = fiber;
            this.owner = owner;
        }
    }

    public class CoroutineScheduler : ICoroutineOwner
    {
        private CoroutineNode _first;
        public int frameCount;

        public bool IsCoroutineAlive() => true;
        public bool IsCoroutineRunning() => true;
        public FP GetCoroutineDeltaTime() => ICoroutineOwner.UseDefaultDeltaTime;

        public CoroutineNode StartCoroutine(IEnumerator fiber, ICoroutineOwner owner = null, bool runImmediately = true)
        {
            if (fiber == null) return null;
            owner ??= this;
            var node = new CoroutineNode(fiber, owner);
            if (_first != null)
            {
                node.listNext = _first;
                _first.listPrevious = node;
            }
            _first = node;

            if (!runImmediately) return node;
            UpdateCoroutine(node);
            return node.finished ? null : node;
        }

        public void UpdateAllCoroutines(FP deltaTime)
        {
            frameCount++;
            for (var routine = _first; routine != null; routine = routine.listNext)
            {
                if (routine.finished) continue;
                if (routine.owner == null || !routine.owner.IsCoroutineAlive())
                {
                    StopCoroutine(routine);
                    continue;
                }
                if (!routine.owner.IsCoroutineRunning())
                    continue;

                if (routine.waitForFrame > 0)
                {
                    if (--routine.waitForFrame == 0)
                    {
                        routine.waitForFrame = -1;
                        UpdateCoroutine(routine);
                    }
                }
                else if (routine.waitForTime > FP.Zero)
                {
                    FP dt = routine.owner.GetCoroutineDeltaTime();
                    if (dt == ICoroutineOwner.UseDefaultDeltaTime) dt = deltaTime;
                    routine.waitForTime -= dt;
                    if (routine.waitForTime <= FP.Zero)
                    {
                        routine.waitForTime = -FP.One;
                        UpdateCoroutine(routine);
                    }
                }
                else if (routine.waitForCoroutine != null)
                {
                    if (routine.waitForCoroutine.finished)
                    {
                        routine.waitForCoroutine = null;
                        UpdateCoroutine(routine);
                    }
                }
                else
                {
                    UpdateCoroutine(routine);
                }
            }
        }

        private void UpdateCoroutine(CoroutineNode node)
        {
            while (node.fiber != null)
            {
                bool hasNext = node.fiber.MoveNext();
                if (node.finished) return;
                if (!hasNext) break;
                object cur = node.fiber.Current;
                if (cur == null) { node.waitForFrame = 1; return; }
                if (cur is int f) { node.waitForFrame = f; return; }
                if (cur is float s) { node.waitForTime = (FP)s; return; }
                if (cur is FP fp) { node.waitForTime = fp; return; }
                if (cur is CoroutineNode other) { node.waitForCoroutine = other; return; }
                if (ReferenceEquals(cur, CoroutineNode.YieldContinue)) continue;
                throw new ArgumentException($"CoroutineScheduler: Unexpected coroutine yield type: {cur.GetType()}");
            }
            StopCoroutine(node);
        }

        public void StopCoroutine(CoroutineNode node)
        {
            if (node == null || node.finished) return;
            node.finished = true;
            if (ReferenceEquals(_first, node)) _first = node.listNext;
            if (node.listPrevious != null) node.listPrevious.listNext = node.listNext;
            if (node.listNext != null) node.listNext.listPrevious = node.listPrevious;
            node.listPrevious = null;
            // Intentionally keep node.listNext intact so active iteration continues safely.
            node.fiber = null;
            node.owner = null;
            node.tag = null;
        }

        public int StopCoroutinesByOwner(ICoroutineOwner owner)
        {
            if (owner == null) return 0;
            int count = 0;
            for (var n = _first; n != null; n = n.listNext)
            {
                if (!n.finished && ReferenceEquals(n.owner, owner))
                {
                    StopCoroutine(n);
                    count++;
                }
            }
            return count;
        }

        public void StopAllCoroutines()
        {
            for (var node = _first; node != null;)
            {
                var next = node.listNext;
                StopCoroutine(node);
                node = next;
            }
            frameCount = 0;
        }
    }
}

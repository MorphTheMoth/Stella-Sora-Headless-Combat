using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using TrueSync;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace StellaSoraHeadless.Host;

public sealed class SimulationResult
{
    public int FramesSimulated { get; set; }
    public double SimulatedSeconds { get; set; }
    public int HitCount { get; set; }
    public long TotalDamage { get; set; }
    public string OutputLogPath { get; set; } = "";
    public string ReplayOutputPath { get; set; } = "";
    public int ReplayFrames { get; set; }
    public ReplayTelemetry ReplayStats { get; set; }
    public TimeSpan Elapsed { get; set; }
    public bool Completed { get; set; }
    public bool PlayerDefeated { get; set; }
    public bool Failed { get; set; } = true;
    public List<string> Diagnostics { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Orchestrates a deterministic headless 3-minute Auto Mode run against Dummy 1
/// (ScoreBossLevel 1 / Monster 6310010) using live decrypted Hotfix.dll, data.arcx,
/// and .unity3d AssetBundles.
/// </summary>
public static class SimulationRunner
{
    private const float FixedStep = 0.0333f;
    private const int SafetyMaxFrames = 7500;

    public static SimulationResult Run(
        BuildConfig build,
        HeadlessPaths paths,
        string outputLogPath,
        bool enableWeaving = true,
        HotfixLoadContext existingContext = null,
        int? maxFrames = null,
        bool traceStubs = false,
        string replayOutputPath = null)
    {
        var sw = Stopwatch.StartNew();
        var phaseTimer = Stopwatch.StartNew();
        var result = new SimulationResult { OutputLogPath = outputLogPath };

        if (build?.Stage == null || !string.Equals(build.Stage.Mode, "ScoreBoss", StringComparison.OrdinalIgnoreCase)
            || build.Stage.LevelId <= 0 || build.Stage.TimeLimit <= 0)
        {
            result.Diagnostics.Add("A ScoreBoss stage with a positive level and time limit is required; other stage modes are not implemented.");
            result.Elapsed = sw.Elapsed;
            return result;
        }
        if (!BuildImporter.TryParseUltTimeline(build.UltTimeline, out var ultPlayType))
        {
            result.Diagnostics.Add($"Invalid UltTimeline '{build.UltTimeline}'; expected none|full|once|three (or notl|tl|everyTime|dayOnce|dayThree).");
            result.Elapsed = sw.Elapsed;
            return result;
        }
        if (!LogInputReplayParser.TryParseReplayMoveMode(build.ReplayMoveMode, out var replayMoveMode))
        {
            result.Diagnostics.Add($"Invalid ReplayMoveMode '{build.ReplayMoveMode}'; expected auto|still|strafe.");
            result.Elapsed = sw.Elapsed;
            return result;
        }
        if (!BuildImporter.TryParseWraithMode(build.WraithMode, out var wraithMode))
        {
            result.Diagnostics.Add($"Invalid WraithMode '{build.WraithMode}'; expected auto|melee|ranged.");
            result.Elapsed = sw.Elapsed;
            return result;
        }
        bool useInputReplay = !string.IsNullOrWhiteSpace(build.ReplayLogPath);
        paths.Validate();
        Time.fixedDeltaTime = FixedStep;
        Time.deltaTime = FixedStep;
        Time.unscaledDeltaTime = FixedStep;
        Time.maximumDeltaTime = 0.1f;
        Time.frameCount = 0;

        int loggedUnityLines = 0;
        int loggedCriticalLines = 0;
        bool missingCombatResource = false;
        bool runtimeException = false;
        var prevForcedSeed = TSRandom.ForcedSeed;
        TSRandom.ForcedSeed = build.Seed;
        TSRandom.instance = TSRandom.New(build.Seed);
        using var seedScope = new CleanupAction(() => TSRandom.ForcedSeed = prevForcedSeed);
        var prevLogHandler = UnityEngine.Debug.LogHandler;
        using var logHandlerScope = new CleanupAction(() => UnityEngine.Debug.LogHandler = prevLogHandler);
        UnityEngine.Debug.LogHandler = msg =>
        {
            prevLogHandler?.Invoke(msg);
            if (msg.Contains("子弹资源不存在") || msg.Contains("射击时子弹预制体为空")
                || msg.Contains("asset is empty") || msg.Contains("gameobject is empty")
                || msg.Contains("模型资源 配置项为空"))
            {
                missingCombatResource = true;
            }
            if (msg.Contains("[Unity ERROR]") && msg.Contains("Exception"))
            {
                if (!runtimeException && loggedUnityLines >= 30)
                    result.Diagnostics.Add(msg);
                runtimeException = true;
            }
            bool isCriticalWarning = msg.Contains("[Hydrator WARN]")
                || msg.Contains("[Handoff WARN]")
                || msg.Contains("[Hydrator]")
                || msg.Contains("[GameData WARN]")
                || msg.Contains("[Unity ERROR]");
            if (isCriticalWarning)
            {
                if (loggedCriticalLines < 200)
                {
                    loggedCriticalLines++;
                    result.Diagnostics.Add(msg);
                    if (!msg.Contains("[Hydrator] Preload stale path miss", StringComparison.Ordinal))
                        result.Warnings.Add(msg);
                }
            }
            else if (loggedUnityLines < 30 && (msg.Contains("ERROR") || msg.Contains("WARN")))
            {
                loggedUnityLines++;
                result.Diagnostics.Add(msg);
            }
        };

        MonoBehaviour.ClearCoroutinesForReset();
        MonoBehaviour.ClearPlayerLoopDiagnostics();
        PlayerPrefs.DeleteAll();

        if (!GameDataController.Instance.loaded)
            GameDataController.Instance.OpenArchive(paths.DataArcxPath);

        TimeSpan? weavingTime = null;
        byte[] WeaveCombatHooks(byte[] bytes)
        {
            var timer = Stopwatch.StartNew();
            var woven = CombatLoggerWeaver.Weave(bytes);
            weavingTime = timer.Elapsed;
            return woven;
        }
        var ctx = existingContext ?? HotfixLoadContext.Load(
            paths,
            enableWeaving ? WeaveCombatHooks : null,
            enableWeaving ? "combat-logger" : "compat-only");

        var asm = ctx.HotfixAssembly;
        result.Diagnostics.Add($"Runtime loading: {phaseTimer.Elapsed.TotalMilliseconds:F0} ms.");
        if (existingContext == null && ctx.CachePath != null)
            result.Diagnostics.Add(ctx.LoadedFromCache
                ? $"Hotfix cache hit: {ctx.CachePath}."
                : $"Hotfix cache miss; updated {ctx.CachePath}.");
        if (weavingTime.HasValue)
            result.Diagnostics.Add($"Combat instrumentation: {weavingTime.Value.TotalMilliseconds:F0} ms.");
        phaseTimer.Restart();
        HybridCLRManager.RegisterHotfixAssembly(asm);
        if (traceStubs)
            SetShimTracing(true, clear: true);
        if (enableWeaving && CombatLoggerWeaver.LastReport.WovenHooks.Count > 0)
        {
            result.Diagnostics.Add($"Weaved {CombatLoggerWeaver.LastReport.WovenHooks.Count} hooks (skipped {CombatLoggerWeaver.LastReport.SkippedOptional.Count} optional).");
            if (weavingTime.HasValue)
                result.Diagnostics.Add($"Instrumentation patch: {CombatLoggerWeaver.LastReport.PatchTime.TotalMilliseconds:F0} ms; write: {CombatLoggerWeaver.LastReport.WriteTime.TotalMilliseconds:F0} ms.");
        }

        // Bootstrap core MonoSingleton services before scene load / EnterScoreBossFloor.
        EnsureCoreServices(asm);

        int[] teamIds = build.Team.Select(c => c.Id).ToArray();
        ReplayScript earlyReplayScript = null;
        if (useInputReplay)
        {
            earlyReplayScript = LogInputReplayParser.Load(build.ReplayLogPath, asm, teamIds);
            if (!build.UltTimelineExplicit && earlyReplayScript.SuggestsFullTimeline)
            {
                ultPlayType = UIGameSystemSetup.TimeLinePlayType.everyTime;
                result.Diagnostics.Add("Ult timeline mode inferred from source log: full.");
            }
        }

        using var hydrator = new AssetBundleHydrator(paths, asm);
        hydrator.RegisterWithGameLoaders();
        result.Diagnostics.Add($"Hydrator loaded {hydrator.RouteRules.Count} res_meta routing rules.");

        // Configure ult timeline mode (default: deterministic NoTL).
        UIGameSystemSetup.Instance.PlayType = ultPlayType;
        result.Diagnostics.Add($"Ult timeline mode: {ultPlayType}.");
        if (wraithMode != WraithRangeMode.Auto)
            result.Diagnostics.Add($"Wraith range mode: {wraithMode}.");

        bool phase1Applied = false, phase2Applied = false, handoffFailed = false;
        if (!build.Stage.ToughnessPct.HasValue && !string.IsNullOrWhiteSpace(build.SourceLogPath))
        {
            var inferredTough = BuildImporter.TryInferToughnessPctFromLog(build.SourceLogPath, asm);
            if (inferredTough.HasValue)
            {
                build.Stage.ToughnessPct = inferredTough.Value;
                result.Diagnostics.Add($"Inferred ToughnessPct={inferredTough.Value} from source combat log.");
            }
        }
        // 1. Apply Dummy 1 table patches matching Logger Dll/dummy.cpp.
        if (!ApplyDummy1Patches(asm, build.Stage, result.Diagnostics))
            handoffFailed = true;

        // 2. Compute build stats & Phase 2 effects directly from live HotfixDataController.
        var computed = BuildImporter.ComputeBuild(build, asm);
        result.Diagnostics.Add($"Build computed: {computed.Characters.Count} chars, score={computed.BuildScore}, rankId={computed.BuildRankId}, secSkills={computed.ActiveSecondarySkillIds.Count}, phase2Effects={computed.Phase2Effects.Count}.");
        result.Diagnostics.Add($"Services and build setup: {phaseTimer.Elapsed.TotalMilliseconds:F0} ms.");
        phaseTimer.Restart();

        // 3. Attach combat log writer & emit Reset + Record.
        CombatLogHooks.ResetAll();
        using var writer = new CombatLogWriter(outputLogPath, asm);
        writer.Attach();
        writer.WriteReset($"headless-{build.Seed}");
        writer.WriteRecord(BuildImporter.BuildRecordJson(computed));

        bool combatTimerStarted = false;
        FP combatStartTime = FP.FromFloat(0);
        float replayWallClock = 0f;
        float combatStartWallTime = 0f;
        using var schematic = !string.IsNullOrWhiteSpace(replayOutputPath)
            ? new SchematicRecorder(replayOutputPath, () => combatTimerStarted ? (LockStepManager.time - combatStartTime).AsDouble() : 0.0)
            : null;
        schematic?.Attach();

        // 4. Wire Phase 1 (AdventureModuleEnter) & Phase 2 (LoadLevelRefresh) handoff on LuaManager.
        var prevLuaHandler = LuaManager.OnEventFired;
        LuaManager.OnEventFired = (evtName, args) =>
        {
            prevLuaHandler?.Invoke(evtName, args);
            if (evtName == "AdventureModuleEnter")
            {
                result.Diagnostics.Add("Phase 1: AdventureModuleEnter fired.");
                phase1Applied = ApplyPhase1BuildHandoff(asm, computed, result.Diagnostics);
                handoffFailed |= !phase1Applied;
            }
            else if (evtName == "LoadLevelRefresh")
            {
                result.Diagnostics.Add("Phase 2: LoadLevelRefresh fired.");
                phase2Applied = ApplyPhase2BuildHandoff(asm, computed, result.Diagnostics);
                handoffFailed |= !phase2Applied;
            }
            else if (evtName == "LEVEL_START_TIMING" && !combatTimerStarted)
            {
                combatTimerStarted = true;
                combatStartTime = LockStepManager.time;
                combatStartWallTime = replayWallClock;
                writer.MarkCombatStart(build.Stage.TimeLimit);
                result.Diagnostics.Add($"Combat timer started at {combatStartTime.AsDouble():F2}s.");
            }
        };

        try
        {
            // 5. Boot ScoreBossFloor & AdventureModuleController.
            var helperType = asm.GetType("AdventureModuleHelper");
            var moduleType = asm.GetType("AdventureModuleController");
            if (helperType == null || moduleType == null)
            {
                result.Diagnostics.Add("Missing AdventureModuleHelper or AdventureModuleController in Hotfix.dll.");
                return FinalizeResult(result, writer, sw);
            }

            var enterM = helperType.GetMethod("EnterScoreBossFloor", BindingFlags.Public | BindingFlags.Static);
            if (enterM != null)
            {
                try
                {
                    var ps = enterM.GetParameters();
                    if (ps.Length == 2)
                        enterM.Invoke(null, new object[] { build.Stage.LevelId, teamIds });
                    else
                        enterM.Invoke(null, new object[] { build.Stage.LevelId, teamIds.ToList() });
                    result.Diagnostics.Add($"Entered ScoreBossFloor({build.Stage.LevelId}, [{string.Join(",", teamIds)}]).");
                }
                catch (Exception ex)
                {
                    result.Diagnostics.Add($"EnterScoreBossFloor threw: {ex.InnerException?.ToString() ?? ex.ToString()}");
                    return FinalizeResult(result, writer, sw);
                }
            }
            else
            {
                result.Diagnostics.Add("EnterScoreBossFloor was not found.");
                return FinalizeResult(result, writer, sw);
            }

            // Pre-open adventure bundle and load the real AdventureModuleScene.
            hydrator.OpenBundleByName("adventure");
            var advScene = hydrator.LoadScene("AdventureModuleScene", LoadSceneMode.Single);
            result.Diagnostics.Add($"Loaded scene '{advScene.name}'.");
            result.Diagnostics.Add($"Scene setup: {phaseTimer.Elapsed.TotalMilliseconds:F0} ms.");
            phaseTimer.Restart();
            // Combat actors read debug flags during LateUpdate, even in a
            // headless session. Keep the singleton but disable its input loop.
            var debugType = asm.GetType("AdventureModuleDebugHelper");
            if (debugType != null && typeof(SceneSingleton<>).MakeGenericType(debugType)
                    .GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) == null)
            {
                var debugObject = new GameObject("AdventureModuleDebugHelper");
                var debugHelper = (Behaviour)debugObject.AddComponent(debugType);
                debugHelper.enabled = false;
            }
            // Attack interruption also informs the FX manager. Its empty handler
            // lists are sufficient until an effect actually registers a handler.
            var fxType = asm.GetType("AdventureFXManager");
            if (fxType != null && typeof(SceneSingleton<>).MakeGenericType(fxType)
                    .GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) == null)
                new GameObject("AdventureFXManager").AddComponent(fxType);
            foreach (var sname in new[] { "AdventureLevelObjPoolMgr", "DeterministicCollisionManager", "AdventurePlayerController", "AdventureIndicatorController", "AdventureHUDController" })
            {
                var st = asm.GetType(sname);
                var inst = st != null
                    ? typeof(SceneSingleton<>).MakeGenericType(st).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                    : null;
                result.Diagnostics.Add($"  SceneSingleton<{sname}> = {(inst != null ? "OK" : "NULL")}");
                // Prevent ChangeVirtualCamera NRE on Ultra skill end (e.g. char 160).
                if (sname == "AdventurePlayerController" && inst != null && st != null)
                {
                    const BindingFlags camBf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    var beaconF = st.GetField("cameraBeacon", camBf);
                    var beacon = beaconF?.GetValue(inst) as UnityEngine.Transform;
                    if (beaconF != null && beacon == null)
                    {
                        beacon = new GameObject("HeadlessCameraBeacon").transform;
                        beaconF.SetValue(inst, beacon);
                    }
                    var vcamF = st.GetField("playerMainVCam", camBf);
                    var vcam = vcamF?.GetValue(inst);
                    if (vcamF != null && vcam == null)
                    {
                        vcam = new GameObject("HeadlessMainVCam").AddComponent(vcamF.FieldType);
                        vcamF.SetValue(inst, vcam);
                    }
                    if (vcam != null && beacon != null)
                    {
                        var followProp = vcam.GetType().GetProperty("Follow", camBf);
                        if (followProp != null && followProp.GetValue(vcam) == null)
                            followProp.SetValue(vcam, beacon);
                        var lookAtProp = vcam.GetType().GetProperty("LookAt", camBf);
                        if (lookAtProp != null && lookAtProp.GetValue(vcam) == null)
                            lookAtProp.SetValue(vcam, beacon);
                    }
                }
            }

            // Ensure AdventureLevelObjPoolMgr exists (not always present in AdventureModuleScene static hierarchy).
            var poolMgrType = asm.GetType("AdventureLevelObjPoolMgr");
            if (poolMgrType != null)
            {
                var poolSsType = typeof(SceneSingleton<>).MakeGenericType(poolMgrType);
                if (poolSsType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) == null)
                {
                    var poolGo = GameObject.Find("==== ObjectPool ====") ?? new GameObject("AdventureLevelObjPoolMgr");
                    poolGo.AddComponent(poolMgrType);
                    result.Diagnostics.Add("Attached AdventureLevelObjPoolMgr to '" + poolGo.name + "'.");
                }
            }

            if (!PathologicalGames.PoolManager.Pools.TryGetValue("Timeline", out var tlPool) || tlPool == null)
            {
                var tlGo = new GameObject("Timeline");
                var objPoolRoot = GameObject.Find("==== ObjectPool ====");
                if (objPoolRoot != null)
                    tlGo.transform.SetParent(objPoolRoot.transform, false);
                tlPool = tlGo.AddComponent<PathologicalGames.SpawnPool>();
                tlPool.poolName = "Timeline";
                PathologicalGames.PoolManager.Pools["Timeline"] = tlPool;
            }

            // Locate the hydrated AdventureModuleController (fallback to creating one if absent).
            var moduleSingletonType = typeof(ModuleController<>).MakeGenericType(moduleType);
            object ctrl = moduleSingletonType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (ctrl == null)
            {
                var findM = typeof(UnityEngine.Object).GetMethod("FindObjectOfType", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (findM != null)
                    ctrl = findM.MakeGenericMethod(moduleType).Invoke(null, null);
            }
            if (ctrl == null)
            {
                result.Diagnostics.Add("AdventureModuleController not found in AdventureModuleScene; creating fallback instance.");
                var go = new GameObject("AdventureModuleController");
                ctrl = go.AddComponent(moduleType);
            }
            else
            {
                result.Diagnostics.Add($"Found hydrated AdventureModuleController on '{((Component)ctrl).gameObject?.name}'.");
            }

            if (ctrl is not IEventDispatcher combatEvents)
            {
                result.Diagnostics.Add("AdventureModuleController does not expose its combat event dispatcher.");
                return FinalizeResult(result, writer, sw);
            }
            using var combatEnd = new CombatEndTracker(combatEvents);

            var onEnterM = moduleType.GetMethod("OnEnter", BindingFlags.Public | BindingFlags.Instance);
            if (onEnterM != null)
            {
                try
                {
                    onEnterM.Invoke(ctrl, new object[] { new Action(() => result.Diagnostics.Add("AdventureModuleController.OnEnter callback completed.")) });
                }
                catch (Exception ex)
                {
                    result.Diagnostics.Add($"AdventureModuleController.OnEnter threw: {ex.InnerException?.ToString() ?? ex.ToString()}");
                    return FinalizeResult(result, writer, sw);
                }
            }
            else
            {
                result.Diagnostics.Add("AdventureModuleController.OnEnter was not found.");
                return FinalizeResult(result, writer, sw);
            }

            // Step coroutines briefly so DelayCallBack -> CloseLoadingView -> LevelStart completes.
            // Clear gameRecorder after each step because Nova.Client.Recorder protobuf stubs have null RepeatedFields.
            var gameRecorderField = moduleType.GetField("gameRecorder", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < 4; i++)
            {
                try
                {
                    Time.frameCount++;
                    gameRecorderField?.SetValue(ctrl, null);
                    MonoBehaviour.StepAllCoroutines(FixedStep, FixedStep);
                    gameRecorderField?.SetValue(ctrl, null);
                }
                catch (Exception ex)
                {
                    result.Diagnostics.Add($"Warmup coroutine step {i} threw: {ex.InnerException?.ToString() ?? ex.ToString()}");
                    return FinalizeResult(result, writer, sw);
                }
            }

            // Report incomplete initialization instead of fabricating its combat state.
            var isInitProp = moduleType.GetProperty("isModuleInit", BindingFlags.Public | BindingFlags.Instance);
            if (isInitProp != null && isInitProp.GetValue(ctrl) is false)
            {
                result.Diagnostics.Add("AdventureModuleController initialization did not complete.");
                return FinalizeResult(result, writer, sw);
            }

            // The game upload recorder is absent in this host. Combat logging
            // uses separate hooks, so avoid constructing upload-only protobufs.
            moduleType.GetProperty("uploadDamageData", BindingFlags.Public | BindingFlags.Instance)?.SetValue(ctrl, false);
            result.Diagnostics.Add($"Combat initialization: {phaseTimer.Elapsed.TotalMilliseconds:F0} ms.");
            phaseTimer.Restart();

            // Enable Auto Mode (matches AutoBattleCtrl.lua), or keep only FullAutoBattle
            // initially for walk-in when replaying inputs/casts from a combat log.
            try
            {
                if (useInputReplay)
                {
                    var semiM = helperType.GetMethod("SetSemiAutoBattleMode", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null);
                    var ultM = helperType.GetMethod("SetAutoCastUltimateSkill", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null);
                    if (semiM == null || ultM == null)
                        throw new MissingMethodException(helperType.FullName, "SetSemiAutoBattleMode/SetAutoCastUltimateSkill");
                    semiM.Invoke(null, new object[] { false });
                    ultM.Invoke(null, new object[] { false });
                    moduleType.GetField("FullAutoBattle", BindingFlags.Public | BindingFlags.Instance)?.SetValue(ctrl, true);
                }
                else
                {
                    foreach (string methodName in new[] { "SetSemiAutoBattleMode", "SetAutoCastUltimateSkill" })
                    {
                        var method = helperType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static,
                            null, new[] { typeof(bool) }, null);
                        if (method == null)
                            throw new MissingMethodException(helperType.FullName, methodName);
                        method.Invoke(null, new object[] { true });
                    }
                }
            }
            catch (Exception ex)
            {
                result.Diagnostics.Add($"Could not enable auto mode: {ex.InnerException?.Message ?? ex.Message}");
                return FinalizeResult(result, writer, sw);
            }

            // 6. Deterministic LockStep loop.
            var lockStep = UnityEngine.Object.FindObjectOfType<StandaloneLockStepManager>();
            int frameLimit = Math.Min(SafetyMaxFrames, (int)Math.Ceiling((build.Stage.TimeLimit + Math.Max(30, build.Stage.TimeLimit / 4)) / FixedStep));
            if (maxFrames.HasValue)
                frameLimit = Math.Min(frameLimit, Math.Max(0, maxFrames.Value));
            FP targetSeconds = FP.FromFloat(build.Stage.TimeLimit);

            if (lockStep != null)
            {
                bool loopFailed = false;
                FP lastLogicTime = LockStepManager.time;
                int stalledFrames = 0;
                var playerCtrlType = asm.GetType("AdventurePlayerController");
                var playerCtrlSingleton = playerCtrlType != null
                    ? (asm.GetType("SceneSingleton`1") ?? typeof(MonoSingleton<>).Assembly.GetType("SceneSingleton`1"))?.MakeGenericType(playerCtrlType)
                    : null;
                var inBattleField = moduleType.GetField("InBattleState", BindingFlags.Public | BindingFlags.Instance);
                var monsterActorsProp = moduleType.GetProperty("monsterActors", BindingFlags.Public | BindingFlags.Instance);
                var semiAutoField = moduleType.GetField("SemiAutoBattle", BindingFlags.Public | BindingFlags.Instance)
                    ?? (MemberInfo)moduleType.GetProperty("SemiAutoBattle", BindingFlags.Public | BindingFlags.Instance);
                var fullAutoField = moduleType.GetField("FullAutoBattle", BindingFlags.Public | BindingFlags.Instance)
                    ?? (MemberInfo)moduleType.GetProperty("FullAutoBattle", BindingFlags.Public | BindingFlags.Instance);

                var isPauseProp = moduleType.GetProperty("isPause", BindingFlags.Public | BindingFlags.Instance);
                var driveUpdateM = moduleType.GetMethod("DriveUpdate", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var handleEndOfLogicFrameM = moduleType.GetMethod("HandleActionsOnEndOfLogicFrame", BindingFlags.Public | BindingFlags.Instance);
                float scaledTime = 0f;
                float unscaledTime = 0f;
                Time.time = 0f;
                Time.unscaledTime = 0f;

                result.Diagnostics.Add($"Running LockStep loop for up to {frameLimit} frames ({build.Stage.TimeLimit}s limit).");
                schematic?.CaptureMeta(asm, ctrl, build);
                var pcInst = playerCtrlSingleton?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)?.GetValue(null);
                LogInputReplayDriver replayDriver = null;
                ReplayScript replayScript = earlyReplayScript;
                WraithRangeMode effectiveWraithMode = wraithMode;
                if (replayScript != null)
                {
                    result.Diagnostics.Add($"Loaded replay script [{replayScript.SourceMode}]: {replayScript.Actions.Count} actions, {replayScript.MoveTransitions.Count} move transitions, filtered(warmup={replayScript.WarmupFilteredCount}, unmapped={replayScript.UnmappedSkillCastsFilteredCount}).");
                    if (replayScript.InferredUltTimelineDelay.HasValue)
                    {
                        result.Diagnostics.Add($"Replay source ult cast-to-hit median delay: {replayScript.InferredUltTimelineDelay.Value:F2}s (suggestedFull={replayScript.SuggestsFullTimeline}, active --ult-timeline={ultPlayType}).");
                    }
                    if (wraithMode == WraithRangeMode.Auto && replayScript.SuggestsWraithMelee.HasValue)
                    {
                        effectiveWraithMode = replayScript.SuggestsWraithMelee.Value ? WraithRangeMode.Melee : WraithRangeMode.Ranged;
                        result.Diagnostics.Add($"Wraith range mode inferred from source log: {effectiveWraithMode}.");
                    }
                }
                WraithRangeController wraithController = effectiveWraithMode != WraithRangeMode.Auto
                    ? new WraithRangeController(effectiveWraithMode, asm, ctrl, pcInst)
                    : null;
                if (replayScript != null)
                    replayDriver = new LogInputReplayDriver(replayScript, replayMoveMode, asm, ctrl, pcInst, result.Diagnostics, effectiveWraithMode);
                using var replayScope = replayDriver;
                for (int f = 0; f < frameLimit; f++)
                {
                    replayWallClock += FixedStep;
                    try
                    {
                        bool isPaused = lockStep.paused;
                        float scaledStep = isPaused ? 0f : FixedStep;
                        double tCombatBefore = combatTimerStarted ? (LockStepManager.time - combatStartTime).AsDouble() : 0.0;
                        wraithController?.BeforeLogicTick(combatTimerStarted, isPaused, isReplayMode: useInputReplay);
                        replayDriver?.BeforeLogicTick(tCombatBefore, combatTimerStarted, isPaused);
                        Time.frameCount++;
                        Time.deltaTime = scaledStep;
                        Time.unscaledDeltaTime = FixedStep;
                        if (!isPaused)
                        {
                            scaledTime += scaledStep;
                            Time.time = scaledTime;
                            lockStep.LogicFixedUpdate();
                        }
                        double tCombatAfter = combatTimerStarted ? (LockStepManager.time - combatStartTime).AsDouble() : 0.0;
                        replayDriver?.AfterLogicTick(tCombatAfter, combatTimerStarted, isPaused);
                        unscaledTime += FixedStep;
                        Time.unscaledTime = unscaledTime;
                        MonoBehaviour.RunUpdatePhase();
                        if (driveUpdateM != null)
                            driveUpdateM.Invoke(ctrl, null);
                        else if (isPauseProp?.GetValue(ctrl) is true)
                            handleEndOfLogicFrameM?.Invoke(ctrl, null);
                        MonoBehaviour.StepAllCoroutines(scaledStep, FixedStep);
                        MonoBehaviour.RunLateUpdatePhase();
                    }
                    catch (Exception ex)
                    {
                        loopFailed = true;
                        result.Diagnostics.Add($"LockStep frame {f} threw: {ex.InnerException?.ToString() ?? ex.ToString()}");
                        try
                        {
                            var pc = playerCtrlSingleton?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)?.GetValue(null);
                            var player = pc?.GetType().GetProperty("ActivedPlayerActor")?.GetValue(pc);
                            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                            var actorType = asm.GetType("AdventureActor");
                            var attack = actorType?.GetField("_attackFSM", flags)?.GetValue(player);
                            var attackType = asm.GetType("ActorAttackFSM");
                            var combo = attackType?.GetField("currentCombo", flags)?.GetValue(attack);
                            var clip = attackType?.GetField("currentComboClip", flags)?.GetValue(attack);
                            var animator = actorType?.GetProperty("animatorController", flags)?.GetValue(player);
                            result.Diagnostics.Add($"  Player attack context: actor={player != null}, fsm={attack != null}, combo={combo != null}, clip={clip != null}, animator={animator != null}.");
                        }
                        catch (Exception contextError)
                        {
                            result.Diagnostics.Add($"  Attack context unavailable: {contextError.Message}");
                        }
                        break;
                    }
                    result.FramesSimulated = f + 1;
                    result.SimulatedSeconds = LockStepManager.time.AsDouble();
                    if (schematic != null && (f % SchematicRecorder.SampleEveryFrames == 0))
                    {
                        var pcForReplay = playerCtrlSingleton?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)?.GetValue(null);
                        double tReplay = combatTimerStarted ? (LockStepManager.time - combatStartTime).AsDouble() : 0.0;
                        double tWall = combatTimerStarted ? Math.Max(0.0, replayWallClock - combatStartWallTime) : 0.0;
                        schematic.SampleFrame(f, tReplay, tWall, ctrl, pcForReplay);
                    }
                    if (combatTimerStarted)
                    {
                        if (LockStepManager.time > lastLogicTime)
                        {
                            lastLogicTime = LockStepManager.time;
                            stalledFrames = 0;
                        }
                        else if (++stalledFrames >= 300)
                        {
                            loopFailed = true;
                            result.Diagnostics.Add($"LockStep time stalled for {stalledFrames} consecutive frames at t={LockStepManager.time.AsDouble():F2}s.");
                            break;
                        }
                    }
                    bool timeLimitReached = combatTimerStarted && LockStepManager.time - combatStartTime >= targetSeconds;
                    bool isFinal = timeLimitReached || combatEnd.Finished || combatEnd.PlayerDefeated || f == frameLimit - 1;
                    if (f == 0 || f == 100 || f == 300 || f == 1000 || isFinal)
                    {
                        try
                        {
                            var pc = playerCtrlSingleton?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)?.GetValue(null);
                            var player = pc?.GetType().GetProperty("ActivedPlayerActor", BindingFlags.Public | BindingFlags.Instance)?.GetValue(pc)
                                ?? pc?.GetType().GetField("ActivedPlayerActor", BindingFlags.Public | BindingFlags.Instance)?.GetValue(pc);
                            object pPos = null, pState = null, maxSpd = null, atkTarget = null;
                            bool? hasPath = null, isStopped = null;
                            object dest = null;
                            if (player != null)
                            {
                                var pt = player.GetType();
                                var tst = pt.GetProperty("tsTransform")?.GetValue(player) ?? pt.GetField("tsTransform")?.GetValue(player);
                                pPos = tst?.GetType().GetProperty("Position")?.GetValue(tst);
                                pState = pt.GetProperty("movementState")?.GetValue(player) ?? pt.GetField("movementState")?.GetValue(player);
                                var movAgent = pt.GetField("movAgent", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(player)
                                    ?? pt.GetProperty("movAgent")?.GetValue(player);
                                if (movAgent != null)
                                {
                                    maxSpd = movAgent.GetType().GetProperty("maxSpeed")?.GetValue(movAgent);
                                    hasPath = movAgent.GetType().GetProperty("hasPath")?.GetValue(movAgent) as bool?;
                                    isStopped = movAgent.GetType().GetProperty("isStopped")?.GetValue(movAgent) as bool?;
                                    dest = movAgent.GetType().GetProperty("destination")?.GetValue(movAgent);
                                }
                                atkTarget = pt.GetProperty("attackTarget")?.GetValue(player) ?? pt.GetField("attackTarget")?.GetValue(player);
                            }
                            var inBattle = inBattleField?.GetValue(ctrl);
                            var semiAuto = semiAutoField is FieldInfo sf ? sf.GetValue(ctrl) : (semiAutoField as PropertyInfo)?.GetValue(ctrl);
                            var fullAuto = fullAutoField is FieldInfo ff ? ff.GetValue(ctrl) : (fullAutoField as PropertyInfo)?.GetValue(ctrl);
                            var monsters = monsterActorsProp?.GetValue(ctrl) as System.Collections.IList;
                            string mInfo = monsters != null ? monsters.Count.ToString() : "null";
                            if (monsters != null && monsters.Count > 0 && monsters[0] != null)
                            {
                                var m0 = monsters[0];
                                var mId = m0.GetType().GetProperty("dataID")?.GetValue(m0) ?? m0.GetType().GetField("dataID")?.GetValue(m0);
                                var mHpInfo = m0.GetType().GetProperty("actorHealthInfo")?.GetValue(m0) ?? m0.GetType().GetField("actorHealthInfo")?.GetValue(m0);
                                var mHp = mHpInfo?.GetType().GetProperty("hp")?.GetValue(mHpInfo) ?? mHpInfo?.GetType().GetField("hp")?.GetValue(mHpInfo);
                                mInfo = $"{monsters.Count} (id={mId}, hp={mHp})";
                            }
                            result.Diagnostics.Add($"  [Frame {f} t={result.SimulatedSeconds:F2}s] pc={(pc != null)} p={(player != null)} pos={pPos} state={pState} maxSpd={maxSpd} path={hasPath} stop={isStopped} dest={dest} target={(atkTarget != null)} inBattle={inBattle} auto=({semiAuto},{fullAuto}) monsters={mInfo} hits={writer.HitCount} dmg={writer.TotalDamage}");
                            {
                                const BindingFlags AllI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
                                object Get(object o, string n)
                                {
                                    if (o == null) return null;
                                    for (var t = o.GetType(); t != null; t = t.BaseType)
                                    {
                                        var fi = t.GetField(n, AllI | BindingFlags.DeclaredOnly);
                                        if (fi != null) return fi.GetValue(o);
                                        var pi = t.GetProperty(n, AllI | BindingFlags.DeclaredOnly);
                                        if (pi != null && pi.GetIndexParameters().Length == 0) return pi.GetValue(o);
                                    }
                                    return null;
                                }
                                var lvl = Get(ctrl, "levelInstance");
                                var waves = Get(lvl, "monsterSpawnWaves") as System.Collections.IList;
                                string wInfo = "null";
                                if (waves != null)
                                {
                                    var parts = new List<string>();
                                    foreach (var w in waves)
                                    {
                                        var kids = Get(w, "childrenGizmos") as System.Collections.IList;
                                        string kInfo = kids == null ? "null" : string.Join("|", kids.Cast<object>().Select(k =>
                                        {
                                            var gk = Get(k, "childrenGizmos") as System.Collections.IList;
                                            return $"{k?.GetType().Name}(en={Get(k, "isSpawnEnabled")},act={Get(k, "isSpawnActived")},logicAct={Get(k, "logicActived")},kids={gk?.Count.ToString() ?? "null"})";
                                        }));
                                        parts.Add($"{(w as Component)?.name}:{w.GetType().Name}(en={Get(w, "isSpawnEnabled")},trig={Get(w, "isTriggerActived")},active={Get(w, "ActiveSelf")},enabledGizmo={(Get(w, "enabledGizmo") as Component)?.name},kids=[{kInfo}])");
                                    }
                                    wInfo = $"{waves.Count} [{string.Join("; ", parts)}]";
                                }
                                result.Diagnostics.Add($"  [Frame {f}] advState={Get(ctrl, "adventureLevelState")} isPause={Get(ctrl, "isPause")} lvl={lvl?.GetType().Name} levelStatus={Get(lvl, "levelStatus")} waves={wInfo}");
                            }
                            if (f == 0 || f == 100)
                            {
                                var movAgent = player?.GetType().GetField("movAgent", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(player)
                                    ?? player?.GetType().GetProperty("movAgent")?.GetValue(player);
                                if (movAgent != null)
                                {
                                    var mt = movAgent.GetType();
                                    var vel2d = mt.GetField("velocity2D", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(movAgent);
                                    var simPos = mt.GetField("simulatedPosition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(movAgent);
                                    var acc = mt.GetField("acceleration", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(movAgent);
                                    var mode = mt.GetProperty("movementMode")?.GetValue(movAgent);
                                    var canMove = mt.GetField("canMove", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(movAgent);
                                    var haveNavCut = mt.GetField("haveNavCut", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(movAgent);
                                    var en = (movAgent as Behaviour)?.isActiveAndEnabled;
                                    var updPos = mt.GetField("updatePosition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(movAgent);
                                    var trPos = (movAgent as Component)?.transform?.position;
                                    result.Diagnostics.Add($"  [Frame {f}] mov: en={en} canMove={canMove} navCut={haveNavCut} mode={mode} vel2d={vel2d} acc={acc} simPos={simPos} updPos={updPos} trPos={trPos}");
                                    if (f == 0 || f == 100)
                                    {
                                        result.Diagnostics.Add($"  [Frame {f}] calls: movUpd={Pathfinding.AIBase.MovementUpdateCalls} richAIUpd={Pathfinding.RichAI.RichAIMovUpdCalls} calcAcc={Pathfinding.Util.MovementUtilities.CalcAccelCalls}({Pathfinding.Util.MovementUtilities.LastCalcAccel}) finalMov={Pathfinding.AIBase.FinalMovementCalls}(vel={Pathfinding.AIBase.LastFinalVel2D} next={Pathfinding.AIBase.LastFinalNextPos})");
                                    }
                                    if (f == 0)
                                    {
                                        var ldt = player.GetType().GetProperty("LogicDeltaTime")?.GetValue(player);
                                        var lue = player.GetType().GetProperty("logicUpdateEnabled")?.GetValue(player)
                                            ?? player.GetType().GetField("logicUpdateEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(player);
                                        var d = new TSVector2(FP.Zero, (FP)100);
                                        var tv = new TSVector2(FP.Zero, (FP)7);
                                        var testAcc = Pathfinding.Util.MovementUtilities.CalculateAccelerationToReachPoint(d, tv, TSVector2.zero, (FP)99999, (FP)360, (FP)7, TSVector2.up);
                                        result.Diagnostics.Add($"  [Frame 0] player.LogicDeltaTime={ldt} logicUpdateEnabled={lue} testAcc={testAcc} d.mag={d.magnitude}");
                                    }
                                }
                            }
                            if (!combatTimerStarted && (f == 100 || isFinal))
                            {
                                var triggerType = asm.GetType("TriggerCom");
                                var findTriggers = typeof(UnityEngine.Object).GetMethod("FindObjectsOfType", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null);
                                var triggers = triggerType == null ? null : findTriggers?.MakeGenericMethod(triggerType).Invoke(null, new object[] { true }) as Array;
                                foreach (var trigger in triggers?.Cast<object>() ?? Enumerable.Empty<object>())
                                {
                                    if (trigger is not Component component || component.gameObject?.name != "CloseDoor") continue;
                                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                                    var conditions = triggerType.GetField("triggerConditions", flags)?.GetValue(trigger) as Array;
                                    var task = triggerType.GetField("triggerTask", flags)?.GetValue(trigger);
                                    string conditionStates = string.Join(", ", (conditions?.Cast<object>() ?? Enumerable.Empty<object>()).Where(c => c != null).Select(c =>
                                        $"{c.GetType().Name}:{c.GetType().GetField("isTriggered", flags)?.GetValue(c)}"));
                                    result.Diagnostics.Add($"  [Frame {f}] CloseDoor conditions=[{conditionStates}] task={task?.GetType().GetField("_triggerCount", flags)?.GetValue(task)}/{task?.GetType().GetField("_taskCount", flags)?.GetValue(task)}");
                                }
                            }
                            if (f == 0)
                            {
                                var phM = moduleType.GetMethod("GetActivePlaceHolderPosition", BindingFlags.Public | BindingFlags.Instance);
                                if (phM != null)
                                {
                                    var args = new object[] { default(TSVector2) };
                                    bool hasPh = (bool)(phM.Invoke(ctrl, args) ?? false);
                                    result.Diagnostics.Add($"  [Frame 0] activePlaceHolder={hasPh} pos={args[0]}");
                                }
                                var trigType = asm.GetType("TriggerCom");
                                if (trigType != null)
                                {
                                    var findAllM = typeof(UnityEngine.Object).GetMethod("FindObjectsOfType", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null);
                                    var trigs = findAllM?.MakeGenericMethod(trigType).Invoke(null, new object[] { true }) as Array;
                                    result.Diagnostics.Add($"  [Frame 0] TriggerCom count={trigs?.Length ?? -1}");
                                    if (trigs != null)
                                    {
                                        foreach (var t in trigs)
                                        {
                                            if (t is not Component tc) continue;
                                            var st = trigType.GetField("state", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(t);
                                            var conds = trigType.GetField("triggerConditions", BindingFlags.Public | BindingFlags.Instance)?.GetValue(t) as Array;
                                            var task = trigType.GetField("triggerTask", BindingFlags.Public | BindingFlags.Instance)?.GetValue(t);
                                            string condDesc = conds == null ? "null" : string.Join(",", conds.Cast<object>().Select(c => c == null ? "null" : c.GetType().Name));
                                            var cells = task?.GetType().GetField("taskCells")?.GetValue(task) as Array;
                                            string cellDesc = cells == null ? "null" : string.Join(",", cells.Cast<object>().Select(c => c?.GetType().Name ?? "null"));
                                            result.Diagnostics.Add($"    Trigger '{tc.gameObject?.name}' active={tc.gameObject?.activeInHierarchy} state={st} conds=[{condDesc}] task={task?.GetType().Name ?? "null"} cells=[{cellDesc}]");
                                            if (tc.gameObject?.name == "CloseDoor" && conds != null)
                                            {
                                                foreach (var condition in conds)
                                                {
                                                    if (condition == null) continue;
                                                    var ct = condition.GetType();
                                                    var colliderList = ct.GetField("colliders")?.GetValue(condition) as System.Collections.IList;
                                                    var triggerState = ct.GetField("currentSate", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(condition);
                                                    var triggered = ct.GetField("isTriggered", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(condition);
                                                    result.Diagnostics.Add($"      {ct.Name}: state={triggerState} triggered={triggered} colliders={colliderList?.Count.ToString() ?? "n/a"}");
                                                }
                                            }
                                        }
                                    }
                                }
                                var mspType = asm.GetType("MonsterSpawnPointGizmo");
                                if (mspType != null)
                                {
                                    var findAllM = typeof(UnityEngine.Object).GetMethod("FindObjectsOfType", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null);
                                    var msps = findAllM?.MakeGenericMethod(mspType).Invoke(null, new object[] { true }) as Array;
                                    result.Diagnostics.Add($"  [Frame 0] MonsterSpawnPointGizmo count={msps?.Length ?? -1}");
                                    if (msps != null)
                                    {
                                        foreach (var m in msps)
                                        {
                                            if (m is not Component mc) continue;
                                            var mid = mspType.GetField("monsterID", BindingFlags.Public | BindingFlags.Instance)?.GetValue(m);
                                            var enSp = mspType.GetProperty("isSpawnEnabled", BindingFlags.Public | BindingFlags.Instance)?.GetValue(m);
                                            var actSp = mspType.GetProperty("isSpawnActived", BindingFlags.Public | BindingFlags.Instance)?.GetValue(m);
                                            var stSp = mspType.GetField("spawnMonsterState", BindingFlags.Public | BindingFlags.Instance)?.GetValue(m);
                                            var rRng = mspType.GetField("refRng", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(m);
                                            var uid = mspType.GetProperty("spawnMonsterUniqueID", BindingFlags.Public | BindingFlags.Instance)?.GetValue(m);
                                            var curEnt = mspType.GetField("curSpawnMonsterEntity", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(m);
                                            var ban = moduleType.GetProperty("banMonsterSpawn", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ctrl);
                                            var mPos = mc.transform?.position ?? Vector3.zero;
                                            result.Diagnostics.Add($"    MSP '{mc.gameObject?.name}' active={mc.gameObject?.activeInHierarchy} monsterID={mid} enabled={enSp} actived={actSp} state={stSp} uid={uid} curEnt={(curEnt != null)} ban={ban} refRng={rRng} pos=({mPos.x:F2},{mPos.y:F2},{mPos.z:F2})");
                                        }
                                    }
                                }
                                var tcsType = asm.GetType("TriggerColliderSingle");
                                if (tcsType != null)
                                {
                                    var findAllM = typeof(UnityEngine.Object).GetMethod("FindObjectsOfType", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null);
                                    var tcss = findAllM?.MakeGenericMethod(tcsType).Invoke(null, new object[] { true }) as Array;
                                    result.Diagnostics.Add($"  [Frame 0] TriggerColliderSingle count={tcss?.Length ?? -1}");
                                    if (tcss != null)
                                    {
                                        foreach (var s in tcss)
                                        {
                                            if (s is not Component sc) continue;
                                            var tst = tcsType.GetProperty("tsTransform")?.GetValue(s);
                                            var pos = tst?.GetType().GetProperty("Position")?.GetValue(tst);
                                            var col = tcsType.GetField("dtCollider", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(s)
                                                ?? sc.GetComponent(asm.GetType("DeterministicCollider"));
                                            var cShape = col?.GetType().GetProperty("ShapeType")?.GetValue(col) ?? col?.GetType().GetField("shapeType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(col);
                                            var cRad = col?.GetType().GetProperty("Radius")?.GetValue(col);
                                            var cLayer = col?.GetType().GetField("layer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(col);
                                            var cAct = col?.GetType().GetProperty("ActiveSelf")?.GetValue(col);
                                            var cListener = col?.GetType().GetProperty("collisionListener", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(col);
                                            result.Diagnostics.Add($"    TCS '{sc.gameObject?.name}' active={sc.gameObject?.activeInHierarchy} pos={pos} col={(col != null)} shape={cShape} rad={cRad} layer={cLayer} cAct={cAct} listener={(cListener?.GetType().Name ?? "null")}");
                                        }
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            result.Diagnostics.Add($"  [Frame {f}] diag error: {ex.Message}");
                        }
                    }
                    if (timeLimitReached || combatEnd.Finished || combatEnd.PlayerDefeated)
                    {
                        if (schematic != null)
                        {
                            var pcForReplay = playerCtrlSingleton?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)?.GetValue(null);
                            double tReplay = combatTimerStarted ? (LockStepManager.time - combatStartTime).AsDouble() : 0.0;
                            double tWall = combatTimerStarted ? Math.Max(0.0, replayWallClock - combatStartWallTime) : 0.0;
                            schematic.SampleFrame(f, tReplay, tWall, ctrl, pcForReplay);
                        }
                        break;
                    }
                }
                if (!phase1Applied || !phase2Applied)
                    result.Diagnostics.Add("Combat setup did not complete both build handoffs.");
                bool exhaustedFrameBudget = result.FramesSimulated >= frameLimit && (!maxFrames.HasValue || maxFrames.Value > frameLimit);
                if (!combatTimerStarted && exhaustedFrameBudget)
                    result.Diagnostics.Add("Combat timer did not start before the frame budget was exhausted.");
                // A Unity message exception is caught by the shim so other behaviours can run.
                // Zero PlayerLoop exceptions are silently tolerated.
                bool playerLoopFailed = MonoBehaviour.PlayerLoopErrors.Count > 0;
                if (playerLoopFailed)
                    result.Diagnostics.Add("A player-loop message failed; the combat result may be incomplete.");
                if (missingCombatResource)
                    result.Diagnostics.Add("A combat projectile resource was missing; damage results are incomplete.");
                if (runtimeException)
                    result.Diagnostics.Add("The game logged an exception; combat results may be incomplete.");
                result.Failed = loopFailed || playerLoopFailed || missingCombatResource || runtimeException || handoffFailed || !phase1Applied || !phase2Applied
                    || (!combatTimerStarted && exhaustedFrameBudget && !combatEnd.Finished && !combatEnd.PlayerDefeated);
                result.PlayerDefeated = combatEnd.PlayerDefeated;
                result.Completed = !result.Failed && (combatEnd.Finished || combatEnd.PlayerDefeated
                    || (combatTimerStarted && LockStepManager.time - combatStartTime >= targetSeconds));
                if (replayDriver != null)
                {
                    double finalCombatTime = combatTimerStarted ? (LockStepManager.time - combatStartTime).AsDouble() : 0.0;
                    replayDriver.FinalizeRemaining(finalCombatTime);
                    result.ReplayStats = replayDriver.Stats;
                }
                if (combatEnd.PlayerDefeated)
                    result.Diagnostics.Add("The active player was defeated.");
                else if (combatEnd.Finished)
                    result.Diagnostics.Add("The game reported that combat finished.");
                if (schematic != null)
                {
                    schematic.WriteToFile();
                    result.ReplayOutputPath = replayOutputPath;
                    result.ReplayFrames = schematic.FrameCount;
                    result.Diagnostics.Add($"Schematic replay: {schematic.FrameCount} frames -> {replayOutputPath}");
                }
                result.Diagnostics.Add($"Combat loop: {phaseTimer.Elapsed.TotalMilliseconds:F0} ms.");
            }
            else
            {
                result.Diagnostics.Add("StandaloneLockStepManager was not attached during OnEnter (full scene boot stopped early).");
            }
        }
        finally
        {
            if (traceStubs)
            {
                DumpShimTrace(result.Diagnostics);
                SetShimTracing(false, clear: false);
            }
            if (MonoBehaviour.PlayerLoopErrors.Count > 0)
            {
                result.Diagnostics.Add($"[PlayerLoop] {MonoBehaviour.PlayerLoopErrors.Count} message(s) threw:");
                foreach (var kv in MonoBehaviour.PlayerLoopErrors.OrderByDescending(k => k.Value).Take(40))
                    result.Diagnostics.Add($"  [PlayerLoop] {kv.Value,6}x  {kv.Key}");
            }
            LuaManager.OnEventFired = prevLuaHandler;
        }

        return FinalizeResult(result, writer, sw);
    }

    private sealed class CleanupAction(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private static void SetShimTracing(bool enabled, bool clear)
    {
        foreach (var loadedAsm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var traceType = loadedAsm.GetType("__ShimTrace", throwOnError: false);
            if (traceType == null) continue;
            traceType.GetField("Enabled", BindingFlags.Public | BindingFlags.Static)?.SetValue(null, enabled);
            if (clear)
            {
                var calls = traceType.GetField("Calls", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as Dictionary<string, int>;
                calls?.Clear();
            }
        }
    }

    private static void DumpShimTrace(List<string> diagnostics)
    {
        var entries = new List<(string Asm, string Sig, int Count)>();
        foreach (var loadedAsm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var traceType = loadedAsm.GetType("__ShimTrace", throwOnError: false);
            if (traceType == null) continue;
            var calls = traceType.GetField("Calls", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as Dictionary<string, int>;
            if (calls == null || calls.Count == 0) continue;
            string asmName = loadedAsm.GetName().Name ?? "unknown";
            foreach (var kv in calls)
                entries.Add((asmName, kv.Key, kv.Value));
        }
        entries.Sort((a, b) => b.Count.CompareTo(a.Count));
        diagnostics.Add($"[StubTrace] {entries.Count} unique stubs called:");
        foreach (var e in entries.Take(60))
            diagnostics.Add($"  [StubTrace] {e.Count,6}x  [{e.Asm}] {e.Sig}");
    }

    private static void EnsureCoreServices(Assembly asm)
    {
        var servicesGo = GameObject.Find("HeadlessServices") ?? new GameObject("HeadlessServices");
        EnsureSingleton<GameController>(servicesGo);
        EnsureSingleton<LuaManager>(servicesGo);
        EnsureSingleton<SceneLoaderController>(servicesGo);
        EnsureSingleton<HybridCLRManager>(servicesGo);
        EnsureSingleton<ClientManager>(servicesGo);
        EnsureSingleton<GameCameraStackManager>(servicesGo);
        if (AstarPath.active == null)
            AstarPath.active = servicesGo.AddComponent<AstarPath>();

        var resMgrType = typeof(BundleHandler).Assembly.GetType("ResourceManager");
        if (resMgrType != null)
        {
            var msType = typeof(MonoSingleton<>).MakeGenericType(resMgrType);
            if (msType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) == null)
                servicesGo.AddComponent(resMgrType);
        }

        var wwiseType = typeof(GameController).Assembly.GetType("WwiseAudioManager")
            ?? typeof(BundleHandler).Assembly.GetType("WwiseAudioManager");
        if (wwiseType != null)
        {
            var msType = typeof(MonoSingleton<>).MakeGenericType(wwiseType);
            if (msType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) == null)
                servicesGo.AddComponent(wwiseType);
        }

        var preloadType = asm?.GetType("AdventureModulePreloadAssetsMrg");
        if (preloadType != null)
        {
            var msType = typeof(MonoSingleton<>).MakeGenericType(preloadType);
            var existing = msType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (existing == null)
                servicesGo.AddComponent(preloadType);
        }
    }

    private static T EnsureSingleton<T>(GameObject host) where T : MonoSingleton<T>
    {
        var existing = MonoSingleton<T>.Instance;
        return existing != null ? existing : host.AddComponent<T>();
    }

    private static SimulationResult FinalizeResult(SimulationResult result, CombatLogWriter writer, Stopwatch sw)
    {
        writer.Flush();
        sw.Stop();
        result.HitCount = writer.HitCount;
        result.TotalDamage = writer.TotalDamage;
        result.Elapsed = sw.Elapsed;
        return result;
    }

    private static readonly HashSet<string> NonDtoCharAttrKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "AtkSpd", "MoveSpd", "ToughnessBrokenDmg",
        "NormalSuppress", "SkillSuppress", "UltraSuppress", "MarkSuppress",
        "SummonSuppress", "ProjectileSuppress", "OtherSuppress",
        "RcdMarkDmgRatio", "EnergyMax", "ShieldMax"
    };

    private static readonly Dictionary<string, long> NeutralAttrBaselines = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RcdMarkDmgRatio"] = 10000L
    };

    private static bool ApplyDummy1Patches(Assembly asm, StageConfig stage, List<string> diag)
    {
        try
        {
            var hdcType = asm.GetType("HotfixDataController");
            if (hdcType == null)
            {
                diag.Add("[Handoff WARN] Dummy 1 patch failed: HotfixDataController not found.");
                return false;
            }
            var hdc = typeof(Singleton<>).MakeGenericType(hdcType).GetProperty("Instance")!.GetValue(null)!;

            int toughPct = stage.ToughnessPct ?? 0;
            var getAdjLong = hdcType.GetMethod("GetMonsterValueTempleteAdjust", new[] { typeof(long) });
            var getAdjInt = getAdjLong == null ? hdcType.GetMethod("GetMonsterValueTempleteAdjust", new[] { typeof(int) }) : null;
            var adj = getAdjLong != null
                ? getAdjLong.Invoke(hdc, new object[] { 6310010L })
                : getAdjInt?.Invoke(hdc, new object[] { 6310010 });
            if (adj != null)
            {
                var beforeTmpl = adj.GetType().GetProperty("TemplateId")?.GetValue(adj);
                var beforeTough = adj.GetType().GetProperty("ToughnessRatio")?.GetValue(adj);
                SetPropOrField(adj, "TemplateId", 9078, diag);
                int newToughRatio = toughPct == 0 ? -10000 : (toughPct - 100) * 100;
                SetPropOrField(adj, "ToughnessRatio", newToughRatio, diag);
                diag.Add($"Patched Dummy 1 MonsterValueTempleteAdjust[6310010]: TemplateId {beforeTmpl}->9078, ToughnessRatio {beforeTough}->{newToughRatio} (ToughnessPct={toughPct}).");
            }
            else
            {
                diag.Add("[Handoff WARN] Dummy 1 patch warning: MonsterValueTempleteAdjust[6310010] not found.");
                return false;
            }

            // Copy per-level HpFix from Season 14 Blitz group 1021 onto Dummy 1 group 1001 (leave AtkFix and ENVAMENDFix untouched).
            var getModM = hdcType.GetMethod("GetMonsterValueTempleteModify", new[] { typeof(long) });
            if (getModM != null)
            {
                int patchedRows = 0;
                for (int lv = 1; lv <= 100; lv++)
                {
                    var srcRow = getModM.Invoke(hdc, new object[] { 1021000L + lv });
                    var dstRow = getModM.Invoke(hdc, new object[] { 1001000L + lv });
                    if (srcRow == null || dstRow == null) continue;
                    var hpFix = srcRow.GetType().GetProperty("HpFix")?.GetValue(srcRow);
                    if (hpFix != null)
                        SetPropOrField(dstRow, "HpFix", Convert.ToInt64(hpFix), diag);
                    var srcToughFix = srcRow.GetType().GetProperty("ToughnessFix")?.GetValue(srcRow);
                    long wantToughFix = toughPct <= 0 || srcToughFix == null
                        ? 0L
                        : (Convert.ToInt64(srcToughFix) * toughPct) / 100L;
                    SetPropOrField(dstRow, "ToughnessFix", wantToughFix, diag);
                    patchedRows++;
                }
                diag.Add($"Patched Dummy 1 MonsterValueTempleteModify group 1001 from 1021 ({patchedRows} levels).");
            }

            var getMonM = hdcType.GetMethod("GetMonster", new[] { typeof(int) });
            var mon = getMonM?.Invoke(hdc, new object[] { 6310010 });
            if (mon != null)
            {
                SetPropOrField(mon, "ToughnessBrokenTime", toughPct == 0 ? 0 : 100000, diag);
                SetPropOrField(mon, "IsToughnessRecorver", toughPct > 0, diag);
                if (stage.ModelSkin.HasValue && stage.ModelSkin.Value > 0)
                    SetPropOrField(mon, "FAId", stage.ModelSkin.Value, diag);
            }
            return true;
        }
        catch (Exception ex)
        {
            diag.Add($"[Handoff WARN] Dummy 1 patch warning: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
    }

    private static bool ApplyPhase1BuildHandoff(Assembly asm, ComputedBuild computed, List<string> diag)
    {
        var helperType = asm.GetType("AdventureModuleHelper");
        if (helperType == null)
        {
            diag.Add("[Handoff WARN] Cannot hand off build: AdventureModuleHelper not found.");
            return false;
        }

        var perkType = asm.GetType("Lua2CSharpInfo_TPPerkInfo");
        var setPerks = perkType != null ? helperType.GetMethod("ChangePersonalPerkIds", BindingFlags.Public | BindingFlags.Static,
            null, new[] { perkType.MakeArrayType(), typeof(int), typeof(bool) }, null) : null;
        if (perkType == null || setPerks == null)
        {
            diag.Add("Cannot hand off build: potential information type or ChangePersonalPerkIds is missing.");
            return false;
        }
        try
        {
            foreach (var character in computed.Characters)
            {
                var perks = Array.CreateInstance(perkType, character.EffectivePotentials.Count);
                int index = 0;
                foreach (var potential in character.EffectivePotentials)
                {
                    var info = Activator.CreateInstance(perkType);
                    SetPropOrField(info, "perkId", potential.Key, diag);
                    SetPropOrField(info, "nCount", potential.Value, diag);
                    perks.SetValue(info, index++);
                }
                setPerks.Invoke(null, new object[] { perks, character.CharId, false });
            }
        }
        catch (Exception ex)
        {
            diag.Add($"Cannot hand off build: potential information failed: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }

        var discType = asm.GetType("Lua2CSharpInfo_DiscInfo");
        var skillType = asm.GetType("Lua2CSharpInfo_DiscSkillInfo");
        var setDiscs = discType != null ? helperType.GetMethod("SetDiscInfo", BindingFlags.Public | BindingFlags.Static,
            null, new[] { discType.MakeArrayType() }, null) : null;
        if (discType == null || skillType == null || setDiscs == null)
        {
            diag.Add("Cannot hand off build: disc information types or SetDiscInfo are missing.");
            return false;
        }
        try
        {
            var discs = Array.CreateInstance(discType, computed.MainDiscs.Count);
            for (int i = 0; i < computed.MainDiscs.Count; i++)
            {
                var disc = computed.MainDiscs[i];
                var info = Activator.CreateInstance(discType);
                SetPropOrField(info, "discId", disc.Id, diag);
                SetPropOrField(info, "discLevel", disc.Level, diag);
                SetPropOrField(info, "discScript", disc.Script, diag);
                var skills = Array.CreateInstance(skillType, disc.Skills.Count);
                for (int j = 0; j < disc.Skills.Count; j++)
                {
                    var skill = Activator.CreateInstance(skillType);
                    SetPropOrField(skill, "skillId", disc.Skills[j].Id, diag);
                    SetPropOrField(skill, "skillLevel", disc.Skills[j].Level, diag);
                    skills.SetValue(skill, j);
                }
                SetPropOrField(info, "skillInfos", skills, diag);
                discs.SetValue(info, i);
            }
            setDiscs.Invoke(null, new object[] { discs });
        }
        catch (Exception ex)
        {
            diag.Add($"Cannot hand off build: disc information failed: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }

        var hdcType = asm.GetType("HotfixDataController");
        var hdc = hdcType != null ? typeof(Singleton<>).MakeGenericType(hdcType).GetProperty("Instance")?.GetValue(null) : null;
        var getCharM = hdcType?.GetMethod("GetCharacter", new[] { typeof(int) });
        var charAttrType = asm.GetType("Lua2CSharpInfo_CharAttribute");
        var setAttribute = charAttrType == null ? null : helperType.GetMethod("SetActorAttribute", BindingFlags.Public | BindingFlags.Static,
            null, new[] { typeof(int), charAttrType }, null);
        if (setAttribute == null)
        {
            diag.Add("Cannot hand off build: SetActorAttribute signature was not found.");
            return false;
        }

        for (int characterIndex = 0; characterIndex < computed.Characters.Count; characterIndex++)
        {
            var ch = computed.Characters[characterIndex];
            if (ch.EffectiveSkills == null || ch.EffectiveSkills.Length != 4)
            {
                diag.Add($"Character {ch.CharId} needs four skill levels; attribute handoff skipped.");
                return false;
            }
            var info = Activator.CreateInstance(charAttrType);
            if (info == null)
            {
                diag.Add($"[Handoff WARN] Cannot hand off build: failed creating {charAttrType.FullName} for char {ch.CharId}.");
                return false;
            }

            foreach (var kv in ch.RawAttrs)
                SetPropOrField(info, kv.Key, (int)kv.Value, diag, NonDtoCharAttrKeys);
            SetPropOrField(info, "actorLevel", ch.Level, diag);
            SetPropOrField(info, "breakCount", ch.Advance, diag);
            SetPropOrField(info, "activeTalentInfos", new List<bool>(ch.TalentKeyNodes), diag);
            // The game uses Normal/Skill/Ultimate for the main actor and
            // Normal/Assist/Ultimate for support actors.
            SetPropOrField(info, "SkillLevel", new[] { ch.EffectiveSkills[0], ch.EffectiveSkills[characterIndex == 0 ? 1 : 2], ch.EffectiveSkills[3] }, diag);

            int skinId = 0;
            var charData = getCharM?.Invoke(hdc, new object[] { ch.CharId });
            if (charData != null)
            {
                var p = charData.GetType().GetProperty("DefaultSkinId", BindingFlags.Instance | BindingFlags.Public);
                if (p != null) skinId = Convert.ToInt32(p.GetValue(charData));
            }
            if (skinId > 0)
                SetPropOrField(info, "skinId", skinId, diag);

            try
            {
                setAttribute.Invoke(null, new[] { (object)ch.CharId, info });
            }
            catch (Exception ex)
            {
                diag.Add($"SetActorAttribute({ch.CharId}) warning: {ex.InnerException?.Message ?? ex.Message}");
                return false;
            }
        }
        return true;
    }

    private static bool ApplyPhase2BuildHandoff(Assembly asm, ComputedBuild computed, List<string> diag)
    {
        var helperType = asm.GetType("AdventureModuleHelper");
        var noteType = asm.GetType("Lua2CSharpInfo_NoteInfo");
        var setNotes = noteType != null ? helperType?.GetMethod("SetNoteInfo", BindingFlags.Public | BindingFlags.Static,
            null, new[] { noteType.MakeArrayType() }, null) : null;
        if (setNotes == null)
        {
            diag.Add("Cannot apply Phase 2 effects: SetNoteInfo signature was not found.");
            return false;
        }
        try
        {
            var notes = Array.CreateInstance(noteType, computed.Config.Notes.Count);
            int index = 0;
            foreach (var note in computed.Config.Notes)
            {
                var info = Activator.CreateInstance(noteType);
                SetPropOrField(info, "noteId", note.Key, diag);
                SetPropOrField(info, "noteCount", note.Value, diag);
                notes.SetValue(info, index++);
            }
            setNotes.Invoke(null, new object[] { notes });
        }
        catch (Exception ex)
        {
            diag.Add($"Cannot apply Phase 2 effects: note handoff failed: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
        var setEffect = helperType?.GetMethod("SetActorEffect", BindingFlags.Public | BindingFlags.Static,
            null, new[] { typeof(int), typeof(int), typeof(int), typeof(long), typeof(bool), typeof(bool) }, null);
        if (setEffect == null)
        {
            diag.Add("Cannot apply Phase 2 effects: SetActorEffect signature was not found.");
            return false;
        }
        int applied = 0;
        int skippedMissingEffect = 0;
        bool success = true;
        var dataType = asm.GetType("HotfixDataController");
        var dataInstance = dataType != null ? typeof(Singleton<>).MakeGenericType(dataType).GetProperty("Instance")?.GetValue(null) : null;
        var getEffectM = dataType?.GetMethod("GetEffect", new[] { typeof(int) });
        foreach (var eff in computed.Phase2Effects)
        {
            try
            {
                // Match live Lua UTILS.AddEffect: absent Effect.bin rows are skipped transparently.
                if (getEffectM != null && dataInstance != null && getEffectM.Invoke(dataInstance, new object[] { eff.EffectId }) == null)
                {
                    skippedMissingEffect++;
                    diag.Add($"[GameData WARN] Skipped effect {eff.EffectId} for character {eff.CharId} ({eff.Source}): absent in Effect.bin (matches live Lua UTILS.AddEffect).");
                    continue;
                }
                int remaining = eff.RemainTimes ?? ResolveEffectRemainingTimes(asm, eff.EffectId, eff.Level);
                if (remaining == 0)
                {
                    diag.Add($"Skipped effect {eff.EffectId} for character {eff.CharId}: no uses remain.");
                    continue;
                }
                int id = (int)setEffect.Invoke(null, new object[] { eff.CharId, eff.EffectId, remaining, 0L, true, true });
                if (id != 0) applied++;
                else
                {
                    diag.Add($"Effect {eff.EffectId} was not applied to character {eff.CharId} ({eff.Source}).");
                    success = false;
                }
            }
            catch (Exception ex)
            {
                diag.Add($"Effect {eff.EffectId} for character {eff.CharId} failed: {ex.InnerException?.Message ?? ex.Message}");
                success = false;
            }
        }
        diag.Add($"Applied {applied} of {computed.Phase2Effects.Count} Phase 2 effects"
            + (skippedMissingEffect > 0 ? $" (skipped {skippedMissingEffect} absent in Effect.bin)." : "."));
        return success;
    }

    private static int ResolveEffectRemainingTimes(Assembly asm, int effectId, int level)
    {
        var dataType = asm.GetType("HotfixDataController") ?? throw new InvalidOperationException("HotfixDataController missing.");
        var data = typeof(Singleton<>).MakeGenericType(dataType).GetProperty("Instance")?.GetValue(null)
            ?? throw new InvalidOperationException("HotfixDataController instance missing.");
        var effect = dataType.GetMethod("GetEffect", new[] { typeof(int) })?.Invoke(data, new object[] { effectId })
            ?? throw new InvalidOperationException("Effect configuration missing.");
        int levelType = GetRequiredIntMember(effect, "LevelTypeData");
        // UTILS.AddEffect selects the limit using the source's level. The game
        // resolves the effect's behavior level separately when applying it.
        int valueId = levelType == 0 ? effectId : checked(effectId + level * 10);
        var effectValue = dataType.GetMethod("GetEffectValue", new[] { typeof(int) })?.Invoke(data, new object[] { valueId })
            ?? throw new InvalidOperationException($"Effect value configuration {valueId} missing.");
        int limit = GetRequiredIntMember(effectValue, "TakeEffectLimit");
        return limit == 0 ? -1 : limit;
    }

    private static int GetRequiredIntMember(object instance, string name)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
        var type = instance.GetType();
        object value = type.GetProperty(name, flags)?.GetValue(instance) ?? type.GetField(name, flags)?.GetValue(instance);
        if (value == null) throw new InvalidOperationException($"{type.Name}.{name} missing.");
        return Convert.ToInt32(value);
    }

    public static void SetPropOrField(object obj, string name, object value, List<string> diag = null, IReadOnlySet<string> optionalMissingNames = null)
    {
        if (obj == null) return;
        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase;
        var p = obj.GetType().GetProperty(name, bf);
        if (p != null && p.CanWrite)
        {
            try
            {
                object converted = value == null || p.PropertyType.IsInstanceOfType(value)
                    ? value
                    : Convert.ChangeType(value, p.PropertyType);
                p.SetValue(obj, converted);
            }
            catch (Exception ex)
            {
                string msg = $"[Handoff WARN] Failed setting {obj.GetType().Name}.{name}: {ex.Message}";
                diag?.Add(msg);
                UnityEngine.Debug.LogWarning(msg);
            }
            return;
        }
        var f = obj.GetType().GetField(name, bf) ?? obj.GetType().GetField(char.ToLowerInvariant(name[0]) + name.Substring(1) + "_", bf);
        if (f != null)
        {
            try
            {
                object converted = value == null || f.FieldType.IsInstanceOfType(value)
                    ? value
                    : Convert.ChangeType(value, f.FieldType);
                f.SetValue(obj, converted);
            }
            catch (Exception ex)
            {
                string msg = $"[Handoff WARN] Failed setting {obj.GetType().Name}.{name}: {ex.Message}";
                diag?.Add(msg);
                UnityEngine.Debug.LogWarning(msg);
            }
            return;
        }

        if (optionalMissingNames != null && optionalMissingNames.Contains(name))
        {
            long neutral = NeutralAttrBaselines.GetValueOrDefault(name, 0L);
            bool isNeutral = value == null
                || (value is int iv && iv == neutral)
                || (value is long lv && lv == neutral)
                || (value is bool bv && !bv && neutral == 0L);
            if (isNeutral) return;
        }
        string missingMsg = $"[Handoff WARN] Missing member {obj.GetType().Name}.{name} (value={value}).";
        diag?.Add(missingMsg);
        UnityEngine.Debug.LogWarning(missingMsg);
    }
}

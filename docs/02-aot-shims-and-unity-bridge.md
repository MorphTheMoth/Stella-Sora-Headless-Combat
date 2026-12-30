# 02 — AOT Shims & Unity Bridge

The headless host implements **5 functional shim assemblies** (`~239` combat `TypeRef`s, `~1,137` direct `MemberRef`s — of which `~250` are `Nova.Client.Recorder` DTOs and `~150+` are no-op visual/audio/Lua calls). All other referenced assemblies (`~39`) are either `.NET 10` BCL, NuGet drop-ins (`Google.Protobuf` 3.x, `LitJson`, `Newtonsoft.Json`), or hygiene-patched `DummyDll` fallbacks.

Every shim assembly must preserve the exact simple assembly name, public type names, namespaces, field layouts (for value types read across the boundary), and member signatures referenced by `Hotfix.dec.dll`. Cross-check each signature against `<LOGGER_DIR>/decompilation/versions/2.0.0/dumper/dump.cs` and exact behavior against `decompilation/versions/2.0.0/decompiled.c`.

## 1. `TrueSync` Shim (Highest Fidelity — Bit-Exact Determinism)

`TrueSync.dll` (`302` TypeDefs; `37` `TypeRef`s, `301` `MemberRef`s from `Hotfix.dec.dll`) is the single most important AOT dependency for bit-exact parity with the live game.

### 1.1 Fixed-Point Math & PRNG
- **`FP`** (Q31.32 signed 64-bit fixed-point, `public long _serializedValue`, `ONE = 1L << 32`): implement all arithmetic, comparison, conversion, trig, `Sqrt`, `Abs`, `Clamp`, `Lerp`, `FromFloat`/`FromDouble`, `IsInfinity`, and `IsNaN`. Verify rounding/overflow semantics against `decompilation/versions/2.0.0/decompiled.c`.
- **`FDP`** (Q40.24 fixed-point, `1L << 24 = 16,777,216`, matching `logging.cpp:38-39`): used throughout `AttributeList`, `ActorAdditionalAttrInfo`, and `CommonHelper.CalculateNormalDamage`. Must match `FromConfigFloat`, `FromPercent`, multiplication/division scaling, and truncation rules verbatim from `decompiled.c`.
- **Geometry & curve types:** `TSVector`, `TSVector2`, `TSQuaternion` (incl. 4-arg `.ctor`), `TSMath` (`Min`, `Max`, `Clamp`, `Sqrt`, `Sin`, `Cos`, `Atan2`, `Acos`, `Lerp`), `TSRect`, `TSAnimationCurve` (evaluates baked `ComboClip` root motion `rootMotionSides/Vertical/Forward` and `rootMotionRotateQuaternionX/Y/Z/W`), `TSBezierCurve2D`, `TSFloatEase`, `EaseType`, `TrueSyncExtensions`.
- **`TSRandom`** (MT19937 deterministic PRNG): `TSRandom.instance` is initialized in `AdventureModuleController.OnEnter` (`Hotfix.decompiled.cs:29285-29360`); expose a host hook to pin the seed per run.

### 1.2 LockStep & Coroutine Runtime
- **`LockStepManager : MonoBehaviour`** (`dump.cs:303`): holds static/instance `Instance`, `time`, `unscaledTime`, `fixedDeltaTime`, `deltaTime`, `unscaledDeltaTime`, `frameCount`, `globalTimeScale`, `logicTimeScale`, `_globalPerformTimeScale`, `_globalTimeScaleMultiplier`, `paused`, `onUpdate`, and `Reset()`.
- **`CoroutineScheduler` / `CoroutineNode` / `ICoroutineOwner`** (`dump.cs:974, 998, 1067`): deterministic combat coroutine scheduler ticked by `AdventureModuleController.LockStepUpdate()` (`Hotfix.decompiled.cs:32232`). Must support all yield values used by hotfix scripts:
  - `null` (1 logic tick)
  - `int` (N logic ticks)
  - `float` / `FP` (duration in seconds, **subtracting elapsed delta cleanly without truncating waits**)
  - `CoroutineNode` (wait until child coroutine completes)
  - `CoroutineNode.YieldContinue`
  - **Per-owner time scale:** call `ICoroutineOwner.GetCoroutineDeltaTime()` per coroutine (`AdventureActor` returns `LogicDeltaTime`), so hit-freeze (`logicTimeScale == 0`) automatically pauses that actor's skill coroutines while keeping global timers accurate.

### 1.3 `TrueSync.Physics2D` (Deterministic 2D Collision)
Used directly by `Hotfix`'s `DeterministicCollisionManager` (`Hotfix.decompiled.cs:175606`), `DeterministicCollider` (`:175032`), `DeterministicCollisionQuadTreeNode`, and `HitBox` (`:42871`) for **all** circle/ring/fan/rectangle/single-target hit detection and overlap checks:
- Types referenced (`17` `TypeRef`s): `AABB`, `Shape`, `ShapeType`, `CircleShape`, `PolygonShape`, `EdgeShape`, `Vertices`, `PolygonTools` (`CreateRectangle`), `Transform`, `Rot`, `Distance` (`ComputeDistance`), `DistanceInput`, `DistanceOutput`, `DistanceProxy`, `SimplexCache`, `RayCastInput`, `RayCastOutput`, `MathUtils`, `Settings`.
- Implement using standard Box2D/Farseer GJK + raycast math in `FP` (exact match to `TrueSync`'s pure-C# implementation in `decompiled.c`).

## 2. `UnityEngine` Shims (`CoreModule`, `PhysicsModule`, `AnimationModule`, `JSONSerializeModule`)

### 2.1 `UnityEngine.Object` Fake-Null & Scene Graph
- **`UnityEngine.Object`:** MUST implement Unity's overloaded `op_Implicit(Object)`, `op_Equality(Object, Object)`, and `op_Inequality(Object, Object)` checking both managed `null` and an internal `_destroyed` flag. (`DummyDll` stubs return `false`, which silently breaks every `if (x != null)` and `if (!actor)` check across `Hotfix.dec.dll`.) Also implement `Instantiate` (deep-cloning `GameObject` hierarchies, `Transform`s, and `MonoBehaviour`/`ScriptableObject` serialized fields), `Destroy`/`DestroyImmediate`, and `FindObjectsOfType<T>()` (backed by a per-scene registry required by `PlayerSpawnPointGizmo`, `MonsterSpawnWaveGizmo`, `TriggerCom`, etc.).
- **`GameObject`, `Component`, `Behaviour`, `MonoBehaviour`, `ScriptableObject`:** implement `AddComponent<T>()`, `AddComponent(Type)`, `GetComponent<T>()`, `GetComponentInChildren<T>()`, `GetComponentInParent<T>()`, `GetComponents*`, `SetActive`, `activeSelf`, `activeInHierarchy`, `layer`, `tag`, `name`, and Unity lifecycle dispatch (`Awake`, `OnEnable`, `Start`, `OnDisable`, `OnDestroy`). Note: `GameObject.Instantiate` on an inactive prefab must preserve inactive state until `SetActive(true)` triggers `OnEnable`.
- **Deterministic Unity Coroutine Runner on `MonoBehaviour`:** unlike skills/buffs (which use `TrueSync.CoroutineScheduler`), several spawn/level classes call `MonoBehaviour.StartCoroutine` with `WaitForSeconds` / `WaitForSecondsRealtime` / `WaitForEndOfFrame`: `InfinityTowerMonsterSpawnGroupGizmo` (`L66529, L66567`), `PlayerSpawnPointGizmo` (`L67017, L68342`), `MonsterSpawnWaveGizmo` (`L68946`), `Task_PlayBGM` (`L106624`), `AutoBattleBalanceLevelController.DoAutoBattleMode` (`L79532`), and `AdventureModuleController.DelayCallBack` (`L31711`). Tick this runner deterministically once per LockStep frame using `LockStepManager.deltaTime` / `unscaledDeltaTime`.

### 2.2 Critical Coupling #1 — `Transform` Read-Back vs `VisualSmooth`
`AdventureActor` (`Hotfix.decompiled.cs:11550`) and `AdventureWeapon` (`:48809`) set `tsTransform.transformSyncEnabled = false`, deferring `UnityEngine.Transform` updates to `VisualSmooth.OnVisualUpdate()` (`:54278`, normally called on render frames via `DriveUpdate`). **Yet combat logic reads `UnityEngine.Transform` directly during logic ticks:**
- `ActorAttackFSM.OnAreaEffectEvent()` (`:4205-4210`): reads `attackTarget.transform.position` and `transform.position`/`forward`/`right`.
- `WeaponFeatureFinishTriggerArea` (`:50526`), `WeaponFeatureHitTriggerArea` (`:50595`), `WeaponFeatureIntermittentTriggerAreaEffect` (`:50736`), `AreaEffect_GenerateAreaEffectComponent` (`:38116`): read `transform.rotation` and `transform.position.y`.
- `AdventureBullet.GetDamageRadius/Width/Height/Fan*` (`:45429-45467`), `AdventureBulletBase.GetDamageArea()` (`:45608`), `WeaponFeatureBlockBullet` (`:50188`), and `DeterministicCollider.LoadFromUnityCollider` (`:175234`): read `transform.localScale` / `transform.lossyScale`.

**Requirement:** Implement full parent/child `Transform` math (`position`/`localPosition`, `rotation`/`localRotation`, `localScale`/`lossyScale`, `forward`/`right`/`up`, `Find`, `SetParent`, `TransformPoint`, `InverseTransformPoint`) AND synchronously mirror `TrueSyncTransform` → `Transform` during logic ticks (either by running `VisualSmooth` sync / `DriveUpdate` once per LockStep tick or forcing `transformSyncEnabled = true`).

### 2.3 Critical Coupling #2 — `Animator` / `AnimatorOverrideController` (`AnimationModule`)
Combat hit timing does **not** depend on `Animator` (it advances mathematically via `ComboClip` + `FP` timers; `ActorAttackFSM` `:3506-3518` explicitly handles `comboClip.animationClip == null`), and `OnAnimationStateTransformation` (`:2852`) has `0` overrides. However, **two live combat feedback paths read `Animator`:**
1. **Support Actor Despawn (`AdventureActor.IsInLeaveState`, `Hotfix.decompiled.cs:12082-12093`):**
   ```csharp
   public bool IsInLeaveState()
   {
       if (animatorController.defaultAnimatorControllerPlayable.GetCurrentAnimatorStateInfo(0).shortNameHash != AnimationStateNames.LeaveStateHash)
           return false;
       if (this is PlayerAdventureActor playerAdventureActor)
           playerAdventureActor.isAssistStartLeave = false;
       return true;
   }
   ```
   Called from `AdventurePlayerController.CheckAssistActorDeActive()` (`:94170`). If `animatorController == null`, this throws `NullReferenceException`; if stubbed to always return `false`, `isAssistStartLeave` never clears and **assist actors never leave the field**. The shim must track state transitions when `PlayLeaveAnim()` fires and return `LeaveStateHash` on the leave state so supports despawn cleanly.
2. **Monster Stun / Toughness-Break Clip Lengths (`AdventureActor.CheckUseSpecialLostControlClip`, `:12255-12277`):** inspects `AnimatorOverrideController.GetOverrides(...)` for `"Special_Lostcontrol_Start_Anim"` and `"Special_Lostcontrol_End_Anim"`, storing `specialLostControlStartClipLen` / `specialLostControlEndClipLen = clip.length`, which extend `EnterLostControl()` (`:17823`, `:18419`). Populate these `AnimationClip.length` values from the monster actor asset bundle (`mons_<name>.unity3d`) during hydration.
3. `HasAnimingAnimationReady()` (`:15095`) already returns `true` when `animatorController == null`.

### 2.4 Critical Coupling #3 — `UnityEngine.PhysicsModule`
- **Collider data holders:** `Collider`, `CapsuleCollider`, `SphereCollider`, `BoxCollider`, `MeshCollider` must store serialized `m_Radius`, `m_Height`, `m_Center`, `m_Size`, `m_Direction`, and `m_Enabled`, because `DeterministicCollider.LoadFromUnityCollider(GetComponent<Collider>(), applyTransformScale: true)` (`:175234`) reads them to build fixed-point `TrueSync.Physics2D` shapes.
- **`Physics.Raycast`:** only **4** combat-adjacent calls exist across the entire 1.2M-line hotfix:
  1. `CommonHelper.GetNavmeshLayerHeight` (`:52698`) — downward terrain Y probe on layer `2048` (walkable) / `16` (fly).
  2. `DeterministicMovementAgent.IsGroundAbove` (`:91414`) — ground-penetration Y probe.
  3. `ILRuntimeAPI.Raycast` (`:707820`) — obstacle check on layer `2048` (`IsObstacleBetweenActorAndTargetAndPreventNormalAttack`).
  4. `SkillScript_Ultra.DoUpdateLogic` (`:1113305`) — downward ground check on layer `2048`.
  Phase 1 (flat ScoreBoss/Training arena): return hit at `y = 0` for downward ground probes and `false` (no obstacle) for line-of-sight rays. Phase 2 (multi-height or obstacle stages): intersect triangles from `==== Navigation ====` `MeshCollider` meshes.

### 2.5 Core Math, Time, Scene & Misc
Implement standard managed equivalents for `Vector2`, `Vector3`, `Vector4`, `Quaternion`, `Matrix4x4`, `Mathf`, `Bounds`, `Rect`, `Color`, `Color32` (with explicit `[FieldOffset(0)]` on `rgba`), `AnimationCurve`/`Keyframe`, `Time` (`time`, `unscaledTime`, `deltaTime`, `unscaledDeltaTime`, `fixedDeltaTime = 0.0333f`, `maximumDeltaTime = 0.1f`, `frameCount`, `realtimeSinceStartup`), `Debug` (routed to host logger), `Random`, `LayerMask`, `Screen` (`sleepTimeout`), `Application` (`dataPath`), `Scene`, and `SceneManager` (`GetSceneByName`, `MoveGameObjectToScene`, `GetRootGameObjects`).

## 3. `GameFramework` Shim

Small, clean infrastructure assembly (`307` TypeDefs; `55` `TypeRef`s, `111` `MR(TR)` + `87` `MR(TS)` from `Hotfix.dec.dll`):
- **Singletons:** `Singleton<T>` (pure C#), `SceneSingleton<T> : MonoBehaviour`, `MonoSingleton<T> : MonoBehaviour`. Ensure clean reset/teardown between consecutive headless runs.
- **Event bus:** `IEvent`, `BaseEvent`, `GeneralEvent`, `GeneralEventWithReturnData`, `EventDelegate`, `EventDispatchMode`, `IEventDispatcher`, `EventDispatcher`, `EventDispatchManager` (used heavily for `LEVEL_START_TIMING`, `MONSTER_SPAWN_BEFORE`, `MONSTER_SPAWN`, `ADVENTURE_BATTLE_PLAYER_DIED`, `ADVENTURE_ACTOR_CASTSKILL`, etc.).
- **Pooling:** `PathologicalGames.PoolManager`, `SpawnPool`, `PrefabPool`, and `ObjectPoolUtils` (`31` calls in Hotfix — simple keyed object reuse pool backed by `Object.Instantiate` / `SetActive`).
- **Utilities:** `TimerManager` / `Timer` / `TimerEvent` (ticked deterministically per LockStep frame), `BezierCurve3D`, `MathMisc`, `FrameworkMiscUtils`, `TransformExtensions`, `GZipUtils`, `NovaLogger` / `LogManager` / `Logger`.

## 4. `Game` Shim

Most of `2.0.0/Game.dll` (`951` TypeDefs) is UI, Wwise, XLua, SDK, HTTP, and rendering. The combat-reachable subset is small:

- **`StandaloneLockStepManager : LockStepManager`** (`decompiled.c:4165197-4165580`): drives `LogicFixedUpdate()` using Unity's `Fixed Timestep = 0.0333f` (`0.0333000011742115`, read directly from `StellaSora_Data/data.unity3d`, ~30.03 Hz) and `Maximum Allowed Timestep = 0.1f`. Exact step math:
  ```csharp
  frameCount++;
  FP scale = _globalTimeScale * _globalPerformTimeScale * _globalTimeScaleMultiplier;
  unscaledDeltaTime = TSMath.Max(FP.Zero, fixedDeltaTime * scale);
  unscaledTime += unscaledDeltaTime;
  deltaTime = TSMath.Max(FP.Zero, unscaledDeltaTime * logicTimeScale);
  time += deltaTime;
  onUpdate?.Invoke(); // -> AdventureModuleController.LockStepUpdate()
  ```
  In headless mode, call `LogicFixedUpdate()` directly in a tight `while` loop — zero wall-clock waiting!
- **Base abstractions:** `ModuleController<T> : MonoBehaviour, IModuleController`, `BehaviourFSM<T>`, `IBehaviourState<T>`, `IActorBehaviourState`, `GameController` (holds `metaData` / RNG), `AdventureRuntime` (`IAdventurePlayerRuntime`, `IAdventureIndicatorRuntime`), `AdventureStateProxy`, `AdventureGlobalState`, `StringParamHelper` (4 methods — string→int/FP/FDP parsing used by `ScoreBossLevelController`, `TrainingLevelController`, etc.), `GameMathUtils` (`YAxisSkewTransformPointByLine`, `Combine<T>`, `CloneList<T>`).
- **`GameDataController`:** exposes `binFormatEnabled = true`, `isLQA = true`, `Config_Map`, `GetConfig(key)`, and `LoadCommonBinData(path, ...)` backed by `DataArcxLoader` (see [03-data-assets-and-build-pipeline.md](03-data-assets-and-build-pipeline.md)).
- **`GameResourceLoader` & `SceneLoaderController`:** routes asset paths through `AssetBundleHydrator` (see [03-data-assets-and-build-pipeline.md](03-data-assets-and-build-pipeline.md)) and invokes `LoadSceneAsync` callbacks synchronously once hydrated.
- **`HybridCLRManager` & `LocalTypeCache`:** implements `LoadLocalTypes(string)` via `hotfixAssembly.GetType(typeString)` and caches resolved `MethodInfo`s (`initMethod`, `enableMethod`, `updateMethod`, etc.).
- **`UIGameSystemSetup`:** expose `Instance.PlayType = TimeLinePlayType.none` (`Hotfix.decompiled.cs:52858`) so player ults take `<id>_Ultra_NoTL` (deterministic `FrozenTime` combo event) instead of waiting on `PlayableDirector` cutscenes.
- **`InputManager` / `CrossPlatformInputManager`:** always report no manual input (`HasMovementInput() == false`) in Auto Mode.
- **`LuaManager`:** no-op `FireEvent` / `FireEntityEvent` with an optional callback hook so the host can observe `"LoadLevelRefresh"`, `"ScoreBoss_Gameplay_Time"`, `"ScoreBoss_Result_Time"`, `"Training_Time"`, etc. without embedding `xlua.dll`.
- **`Nova.Client.Recorder` / `Recorders` (`+23` nested protobuf DTOs, `~250` of `Game`'s `427` combat `MemberRef`s):** minimal stub/in-memory DTOs (or unused if `StartRecord` is skipped).
- **No-op stubs:** `WwiseAudioManager`, `HybirdAnimatorController` (except the `LeaveState` + `Special_Lostcontrol` bridge above), `AnimationSlotConfigComponent`, `GameCameraStackManager`, `GameRenderUtils`, `InGameActorVisualControlComponent`, `ClientManager`.

## 5. `AstarPathfindingProject` Shim

`DeterministicMovementAgent` (`Hotfix.decompiled.cs:90962`) inherits from `Pathfinding.RichAI : AIBase : VersionedMonoBehaviour : MonoBehaviour`. Across strict core combat, `Hotfix.dec.dll` touches `32` `TypeRef`s (`148` direct `MemberRef`s): `AstarPath`, `RichAI`, `AIBase`, `VersionedMonoBehaviour`, `Seeker`, `ABPath`, `NavmeshBase`, `NNConstraint`, `GraphNode`, `PathUtilities`, `NavmeshCut`, `RVOController`, `RVOSimulator`, `Simulator`, `IAgent`.

- **Phase 1 (flat unobstructed Dummy 1 / Training arena):** straight-line steering in `FP`/`TSVector`, `ClampToNavmesh` clamping to arena bounds/radius (read from scene bounds), `LinecastNavmeshGraph` returning unobstructed, `RVOSimulator.active` returning `null` (already null-guarded in `LockStepUpdate`: `if (active != null) active.GetSimulator().Update()`), and `QueryPositionWalkable/Reachable` returning `true` inside arena bounds.
- **Phase 2 (arbitrary multi-obstacle arenas):** deserialize `navigationdata.bytes` (`TextAsset` already present in `roguelike_2_miniboss_005_assets.unity3d`!) or wrap the real open-source A\* Pathfinding Project navmesh/linecast logic.

## 6. Safe-to-No-Op Systems & Timeline Caveat

Purely fire-and-forget systems safe to leave as Tier-3 `DummyDll` stubs or no-ops:
- **VFX / Particles:** `AdventureFXPlayer`, `AdventureFXManager` (except timeline methods below), `AdventureEarlyWarningFXPlayer` (`_earlyWarningTime` already counts down in `FP` independently at `:35308`), `AdventureSelfFXHandler`, `ParticleSystem`, `AdventurePlayerFeedbackEffectController`.
- **Audio / UI / Camera / Rendering / Cloth / Spine:** Wwise (`AK.Wwise.*`), `AdventureHUDController`, `AdventureIndicatorController`, `AdventureMiniMapController`, `Cinemachine*`, `MagicaCloth`, `DOTween` (camera shake/UI/visual `nRootShake` only; `DOTween.ManualUpdate` is a safe no-op), `Spine` (`0` combat usages — UI Lua wrappers only).
- **CRITICAL Timeline / `PlayableDirector` caveat:**
  - **Player Ults:** `AdventureSkillTimelinePlayer.Play` (`:188062-188196`) pauses LockStep and ticks `_director.duration` via `Time.unscaledDeltaTime` before firing `_onTimelineComplete`. Bypass completely by setting `UIGameSystemSetup.Instance.PlayType = TimeLinePlayType.none` (`PlayTimeline.Play` `:710934` calls `OnCannotPlay()` → `<id>_Ultra_NoTL`).
  - **Boss / Level Cutscenes:** `AdventureMonsterTimelinePlayer` (`:187870`), `PerformManager.PlayTimelinePerform` (`:91906`), and `TimelinePerformPlayer` (`:92458`) also pause logic, set boss invincible, fire `TimelinePerformMarker` signals at `_director.time`, and invoke `onComplete`. The stub **must** fire any markers and invoke `onComplete` (immediately or after duration) or boss AI / level start will deadlock.

## 7. `DummyDll` Hygiene Patcher (`DummyDllHygiene.cs`)

Before passing Tier-3 fallback `DummyDll/*.dll` files into `HotfixLoadContext`, a load-time `dnlib` pass fixes Il2CppDumper metadata issues that otherwise cause `ReflectionTypeLoadException` under CoreCLR:
1. **`UnityEngine.Color32`:** set explicit layout and `[FieldOffset(0)]` on `rgba`.
2. **Missing explicit interface implementations:** synthesize empty `ret` method stubs for `ISerializationCallbackReceiver.OnBeforeSerialize` / `OnAfterDeserialize` (e.g. `UnityEngine.Timeline.MarkerList`, `Pathfinding.RichAI`, `Pathfinding.RVO.RVOSimulator`, `DeterministicMovementBlocker`) and `INotification.Initialize` (`TimelinePerformMarker`).
3. **`.ctor` base calls:** rewrite `ret`-only instance `.ctor`s on `DummyDll` types where needed so subclassing from `Hotfix.dll` passes JIT verification.

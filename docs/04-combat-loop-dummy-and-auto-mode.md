# 04 — Combat Loop, Dummy & Auto Mode

This document describes how a headless 3-minute Auto Mode run executes inside `Hotfix.dec.dll`, how Dummy 1 matches `Stella-Sora-Combat-Logger/Logger Dll/dummy.cpp` exactly, and how Auto Mode AI operates.

## 1. End-to-End Stage Boot & LockStep Execution Loop

### 1.1 Lifecycle Sequence
1. `AdventureModuleHelper.EnterScoreBossFloor(1, team)` (`Hotfix.decompiled.cs:87067`) sets `loadType = BootConfigLoadType.ScoreBoss_Fromal`, resets `GameTeamConfig`, and writes `AdventureGameContext.LevelLoadParam`.
2. `AdventureModuleController.OnEnter(callback)` (`:29285-29360`):
   - Fires `"AdventureModuleEnter"` (Phase 1 build handoff; see [03-data-assets-and-build-pipeline.md](03-data-assets-and-build-pipeline.md)).
   - Sets `sceneLimitZone` (`256×256` `TSRect` for ScoreBoss/StarTower-sized arenas).
   - Attaches `StandaloneLockStepManager` (`:29322`) and hooks `standaloneLockStepManager.onUpdate += LockStepUpdate`.
   - Initializes `TSRandom.instance`, `DeterministicCollisionManager.Instance.Initialize(worldSize, cellSize)`, and `logicCoroutineScheduler = new CoroutineScheduler()`.
   - Calls `LoadLevel()` (`:31625`), which creates `ScoreBossLevelController` (`:217340`) via `_levelManagerAdapter.LoadLevelController()` (`:771459`).
3. `ScoreBossLevelController.Load()` (`:217371`) + `LevelLoadComplete()` (`:217403`): loads `floorData.SceneName` and `floorData.ConfigPrefabName`, registers `TriggerCom`s and `AdventureLevelTeleporter`s, and calls `HandleNavigation(...)`.
4. `InitLevel()` (`:31826`) → `LockStepManager.Instance.Reset()` → `LevelLogicInit()` (`:31786`): enables `DeterministicCollider`s, initializes trigger gizmos and spawn points (spawning the 3 players and monster wave).
5. `LevelStart()` (`:31847`): initializes `ScoreBossLevelController` (`totalTime = 0`, `timeing = 0`, `levelTotalTime = Config["ScoreBossTimeLimit"]` = `180`), fires `"LoadLevelRefresh"` (Phase 2 build handoff), enables FateCard/Disc scripts, runs `SaveGroupAttributeSnapshot()`, spawns carried-over summons, and calls `InitAutoBattle()`.
6. **Enable Auto Mode** (same two calls Lua's `AutoBattleCtrl.lua` makes):
   ```csharp
   AdventureModuleHelper.SetSemiAutoBattleMode(true);
   AdventureModuleHelper.SetAutoCastUltimateSkill(true);
   ```
   (And pin `UIGameSystemSetup.Instance.PlayType = TimeLinePlayType.none` so player ults use deterministic `<id>_Ultra_NoTL`.)
7. Level trigger `Task_LevelTimeing` (`:106045-106055`) dispatches `"LEVEL_START_TIMING"`, invoking `ScoreBossLevelController.StartTiming()` (`:217515-217519`), setting `isStartTime = true` and recording `LockStepManager.frameCount`.
8. Tight headless loop calls `standaloneLockStepManager.LogicFixedUpdate()` until `ScoreBossLevelController` emits `AdventureMsgBattleFinishEvent` (`totalTime >= 180`, boss `BOSSRUSH` declared dead, or player died) — approximately **5,405 frames** for 180 s at `0.0333f` s/frame (plus brief pre-fight trigger frames).

### 1.2 Exact Tick Rate & Per-Frame Order
From `StellaSora_Data/data.unity3d` `TimeManager`:
- `Fixed Timestep` = **`0.0333f`** (`0.0333000011742115`, ~`30.03 Hz` — **not** exact `1/30 = 0.03333333f`).
- `Maximum Allowed Timestep` = **`0.1f`**.

Each call to `AdventureModuleController.LockStepUpdate()` (`Hotfix.decompiled.cs:32232-32270`) runs in this exact order:
```csharp
if (isPause) return;
instance.lockCollidersListUpdate = true;
if (adventureLevelState == AdventureLevelState.LevelStart || adventureLevelState == AdventureLevelState.BattleEnd)
{
    TimeControlUpdate();                                                    // updates logicTimeScale & globalTimeScale
    logicCoroutineScheduler.UpdateAllCoroutines(LockStepManager.deltaTime); // TrueSync deterministic coroutines
    SceneSingleton<ActorGroupManager>.Instance.UpdateActorGroups();         // -> AdventurePlayerController.LogicUpdate() (:93640)
    Singleton<TriggerManager>.Instance.LogicUpdate();
    LevelLogicUpdate();                                                     // -> levelInstance.UpdateLogic(deltaTime) (:75535)
    DOTween.ManualUpdate((float)LockStepManager.deltaTime, (float)LockStepManager.unscaledDeltaTime);
    CollisionDetectionSolve(_collisionDetectionEntities);                   // quadtree contact/separation
    if (active != null) active.GetSimulator().Update();                     // RVO avoidance (null-guarded)
    SceneSingleton<AdventurePlayerController>.Instance?.UpdateSwitchTargetCD(LockStepManager.deltaTime);
}
instance.lockCollidersListUpdate = false;
instance.UpdateCollidersList();
UpdateLogicTimesList();            // RemoveNoActiveEntities
HandleActionsOnEndOfLogicFrame();  // deferred Pause/Resume
```
Inside `AdventureLevelController.UpdateLogic` (`:75535`), `UpdateLogicEntities()` ticks every active `LogicEntity` (`PlayerAdventureActor.OnLogicUpdate` `:25158`: `_primeFSM`, `UpdateParallelAI`, `playerSkillCd.UpdateSkillCD`, `buffComponent.LogicUpdate`, `effectManage.LogicUpdate`, `actorSkillManage.LogicUpdate`, `_attackFSM`, `_movementFSM`). Immediately after (or inside `VisualSmooth`), mirror `TrueSyncTransform` → `UnityEngine.Transform` and tick the deterministic `MonoBehaviour` coroutine queue.

**Hit-freeze fidelity:** Because `LogicEntity.LogicUpdate` (`:53549`) sets `LogicDeltaTime = ignoreGlobalLogicTimeScale ? unscaledDeltaTime : deltaTime * Max(0, logicTimeScale)`, hit-stop freeze frames automatically pause combo timers, actor coroutines, and skill animations when `logicTimeScale == 0`.

## 2. Training Dummy Configuration

### 2.1 Primary Target — Logger Dummy 1 (`ScoreBossLevel 1`, `Monster 6310010`)
Matches the default `Alt+1` test dummy in `Stella-Sora-Combat-Logger/Logger Dll/dummy.cpp` and `proxy.cpp:176-399`:
- **Stage:** `ScoreBossLevel = 1`, `FloorId = 1001001`, scene `Levels/Roguelike/Roguelike_2/Roguelike_2_MiniBoss_005`, config prefab `Roguelike_MiniBoss_DaWuGui_Test.prefab`.
- **Monster:** `6310010` (King Glopo III / `50081DaShiLaiMu`), `EpicLv = 7` (`BOSSRUSH`), `BloodType = 7`, `Faction = 3`, `Weight = 5`, `BlockPriority = 4`, `ScoreBossAbility = 100000` (no effects/tags).
- **Element & Resistances (`MonsterValueTempleteAdjust[6310010]`):** `EET = 7` (neutral), **`WeakEET = [1, 2, 3, 4, 5, 6]`** (weak to all 6 elements), **`WERFix..DERFix = 250`** (250 resistance to all 6 elements).
- **Stationary Super-Armor AI:** `FCId = 5008199` (`MonsterAI[5008199]` has no `ActionAIPath`; only `ActionBranchIds: [500819901]` → `SkillId: 9999994` → `AIScript.Monster.Common.Skill_TestAttack_1Damage`, `Hotfix.decompiled.cs:807634-807655`):
  ```csharp
  while (true) {
      SetSuperArmorEnable();
      DirectDamage(GetCurrentPlayer(), 1, null);
      yield return WaitTime(1);
  }
  ```
  It stays stationary with permanent super armor and deals `1` direct damage/s (preserving on-damaged triggers).
- **Geometry (`MonsterSkin[5008101]`):** `ModelScale = 15000` (`1.5×`), `ColliderScale = 10000` (`1.0×`), `CapsuleCollider` `m_Radius = 1.0`, `m_Height = 3.0` (`mons_50081dashilaimu.unity3d`).
- **Exact `dummy.cpp` / `proxy.cpp` table patches (apply directly to `HotfixDataController`'s loaded dictionaries before `LevelStart`):**
  1. Auto-detect latest Blitz season from `ScoreBossControl` (Season 14: `Monster 6310290`, `TemplateId 9078`, `Modify GroupId 1021`).
  2. Rewrite `MonsterValueTempleteAdjust[6310010].templateId_` from `7871` → `9078` (`Hp = 2,533,781`, `Atk = 4,800`, `Def = 500`, `Toughness = 295,000,000` at Lv 1), leaving `EET`, `WeakEET`, and all 6 `250` resistances intact.
  3. Copy per-level `hpFix_` from Group `1021` (Lv `1..100`) onto Dummy 1's Group `1001` (`1001001..1001100`). Leave **`AtkFix = 0` and `ENVAMENDFix = 0`**, so `ENVAMEND` stays `1.0` across all boss levels (confirmed in live `test.sslog.gz`: `ATK=4800`, `DEF=500`, `MAXHP=2533781`, `Res[11..16]=250`, `TOUGHNESS_MAX=0`, `ENVAMEND=1.0`).
  4. **Toughness mode (`toughnessPct ∈ {0, 50, 75, 100, 110, 125, 140, 160, 200, 300}`, default `0` = OFF):**
     - `0`: `Adjust.toughnessRatio_ = -10000` (`TOUGHNESS_MAX = 0`), `Modify.toughnessFix_ = 0`, `Monster.toughnessBrokenTime_ = 0`, `isToughnessRecorver_ = false`.
     - `> 0`: `Adjust.toughnessRatio_ = (toughPct - 100) * 100`, `Modify.toughnessFix_ = (srcTough * toughPct) / 100`, `Monster.toughnessBrokenTime_ = 100000` (10 s), `isToughnessRecorver_ = true`.
  5. **Optional model skin swap:** overwrite `Monster[6310010].fAId_` among the 9 hitbox skins supported by `dummy.cpp:314-315` (`5008101`, `9912101`, `9912102`, `5054101`, `3093101`, `7000101`, `7200101`, `1651001`, `5058101`).
- **Duration & stop conditions (`ScoreBossLevelController`, `:217450-217527`):** `levelTotalTime = Config["ScoreBossTimeLimit"]` (`180` s). Stops on `totalTime >= 180` (`Success`), `BOSSRUSH` declared dead (`Success`, though boss rush monsters normally roll over HP bars via `ModifyBattleAttr`), or player died (`Failed`).

### 2.2 Secondary Supported Targets
- **`TrainingLevelController` (`Hotfix.decompiled.cs:773910`):** entered via `AdventureModuleHelper.EnterDynamic(floorId, team, TrainingDummy, {autoEnergy, autoSkillCd, timeLimit})`. Supports periodic auto-energy / auto-CD resets every 1 s (`UpdateAutoAssist`).
- **`AutoBattleBalanceLevelController` (`:79381`):** the developers' own 180 s auto-battle benchmark controller (calls `SetSemiAutoBattleMode(true)` + `SetAutoCastUltimateSkill(true)` after 1 s and refunds boss HP on hit). Useful reference for comparing boot/lifecycle assumptions.
- **Standard ScoreBoss floors:** e.g., `ScoreBossLevel 12` / `13` (`MiniBoss_BingXiangGuai_Test_Lv1/Lv2`, active AI) or live season Blitz bosses.

## 3. Auto Mode Mechanics (100% Inside `Hotfix.dll`)

### 3.1 Activation
`Lua/Game/UI/Battle/AutoBattleCtrl.lua` only calls two static methods on `AdventureModuleHelper` (`Hotfix.decompiled.cs:85778-85788`):
- `SetSemiAutoBattleMode(true)` — sets **both** `AdventureModuleController.SemiAutoBattle = true` **and** `FullAutoBattle = true`.
- `SetAutoCastUltimateSkill(true)` — sets `AdventureModuleController.AutoCastUltimateSkill = true` (already `true` by default).

### 3.2 Exact Active Behavior (`AdventurePlayerController.UpdateAutoBattle`, `:94746-95320`)
Ticked every LockStep frame from `AdventurePlayerController.LogicUpdate()` (`:93640`):
- **Skill / Support / Ultimate casting — `ProcessAutoCastSkill()` (`:94796-94940`):**
  - Evaluates Main (`ActivedPlayerActor`), then `SecondSlotActorId`, then `FirstSlotActorId`.
  - **Immediate bypass:** if Main's ready skill has `!skill.CheckSkillInterval` (`Skill.json`), it casts immediately without waiting for priority or the cross-actor interval.
  - **6-slot priority order:** (1) Assist `Support`, (2) Main `Support`, (3) Assist `Balance`, (4) Main `Vanguard`, (5) Assist `Vanguard`, (6) Main `Balance`. *(Note: Slot 2 is evaluated before Slot 1, so if both assists share the same `jobClass`, Slot 1 overwrites Slot 2 in `autoBattleReadyInfoDict`.)*
  - **Cross-actor throttle:** casts immediately if `lastCastSkillActorId == 0 || lastCastSkillActorId == actor.dataID`; otherwise waits until `LockStepManager.time - lastCastSkillTime > AutoBattleDifferentActorSkillInterval` (`1f`, `:28700`).
  - **Per-actor skill choice (`GetActorReadySkillKey`, `:94970-94999`):** always checks **Ultimate (`ActionKey.D`) before Skill (`ActionKey.B`)**.
    - Ultimate gates: `AutoCastUltimateSkill`, `CheckActionCondition(D)`, `CheckMonsterInfoForUltimateSkill()` (`monsterActors.Count > 3` OR any alive `Boss`/`ELITE`), range (`ultimateSemiAutoRng` for main / `hearAttackRange` for assist), and `autoCast` readiness (`CheckIsSkillExecutableWhenSemiAutoBattle()`).
    - Skill gates: `CheckActionCondition(B)`, range (`skillSemiAutoRng` / `hearAttackRange`), and `autoCast` readiness.
    - Respects per-character `SetActionCondition(key, canCast, holdTime)` and dispatches `HoldActionKeyB(holdTime)` as a logic coroutine when `holdTime > 0`.
- **Movement / Pursuit — `ProcessBattleTrace()` (`:95057-95265`):** picks `attackTarget` (or nearest alive confront monster), computes `stopDistance = attackRange` (`−1` for `RANGED`, `0` if obstacle blocks normal attack), and calls `ActivedPlayerActor.TrackMove(target, stopDistance, enableNavigation: true, ...)` with `traceMoveAcc = 300` (guarded by `NavMoveAccGuard`). Cancels if `disableMove`, `dodgeButtonHold`, or running skill is not movable.
- **Normal Attacks:** **not** fired by `UpdateAutoBattle()`; every character's `AIScript.Character.<id>.Action.MainLoop()` auto-fires normal attacks in both manual and auto mode whenever `attackTarget != null`, `aimMode == AimAtAttackTarget`, distance `< GetAttackRange(_actor)`, and ammo `> 0` (when applicable).
- **Target Lock:** driven by `ActorSearchTarget.GetLockingConfrontActor(useInputDirection: true)` (`:9009-9096`): Taunt → Vision fan → Hearing circle → sticky `_defaultSelect` → nearest.
- **Skill Aiming:** `SkillAdvancedBase.DefaultLookAt` (`:731385`) and `CommonUtils.GetMainControlSkillDirection` (`:759906`) aim at `attackTarget` when `SemiAutoBattle == true`.
- **Dodge / Dash (`ActionKey.A`):** active Auto Mode **never** dodges or dashes.

### 3.3 Pitfall — Dead Legacy Auto Battle Code
Do **not** wire `AdventureAutoBattleController` (`:96938`), `AdventureAutoBattleConfig` (`:96882`), or `AdventureAutoBattleCommands` (`:96640`, which defines unused `AutoBattleCommand_Dodge`/`Attack`). `AutoBattleCommand_SkillBase.Execute` (`:96750`) calls `AdventurePlayerController.AutoBattle_InsertNewOperation`, whose body at `:96538` is empty (`{ }`).

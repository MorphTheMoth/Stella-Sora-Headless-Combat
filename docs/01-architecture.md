# 01 — Architecture

`StellaSoraHeadless` hosts Stella Sora's raw `Hotfix.dll` inside a `.NET 10` process via a custom `AssemblyLoadContext`, supplying minimal AOT shims, binary config tables, and hydrated Unity asset bundles so the game's own combat engine runs headlessly without wall-clock waiting.

## 1. Host Boot Pipeline

1. **Decrypt & Normalize (`CdphDecryptor`, `PeHeaderFixer`):** Reads `<GAME_DIR>/Persistent_Store/Scripts/Hotfix.dll` in memory using `opstable.json`, fixes the PE32 optional header fields (`BaseOfData = 0`, `ImageBase = 0x10000000`, `SectionAlignment = FileAlignment = 0x200`, aligned `SizeOfCode`/`SizeOfRawData`/`SizeOfImage`, `COR20.Flags = 0x1`) so CoreCLR's `AssemblyLoadContext.LoadFromStream` accepts the image.
2. **Load-Time IL Weaving (`HeadlessCompatibilityWeaver`, `CombatLoggerWeaver`):** Uses `dnlib` before loading `Hotfix.dll` to patch headless compatibility hooks and weave combat-logger instrumentation directly into the hotfix assembly.
3. **Assembly Resolution (`HotfixLoadContext`):** Resolves `Hotfix.dll`'s dependencies across four tiers (see §2).
4. **Data & Assets (`GameDataController`, `AssetBundleHydrator`):** Opens `Persistent_Store/Tables/data.arcx` directly for `HotfixDataController` protobuf tables and hydrates `.unity3d` asset bundles on demand via `AssetsTools.NET` TypeTrees.
5. **Simulation & Output (`BuildImporter`, `SimulationRunner`, `CombatLogWriter`):** Computes player base stats, runs the 2-phase init handshake, drives `StandaloneLockStepManager.LogicFixedUpdate()` in a tight loop (`0.0333f` s/tick), and writes `ss_jsonlog.txt` NDJSON (plus optional schematic replay or `.sslog.gz` upload).

## 2. Dependency Tiers

| Tier | Assemblies | Strategy |
| --- | --- | --- |
| **0 — .NET 10 BCL** | `mscorlib`, `System`, `System.Core`, `System.Data` | Delegate directly to `AssemblyLoadContext.Default`. |
| **1 — NuGet Drop-Ins** | `Google.Protobuf` (3.x), `LitJson`, `Newtonsoft.Json` | Standard NuGet packages matched by simple name (`K4os.Compression.LZ4`, `AssetsTools.NET`, and `dnlib` support host infrastructure). |
| **2 — Functional Shims** | `TrueSync`, `UnityEngine.CoreModule`, `UnityEngine.PhysicsModule`, `UnityEngine.AnimationModule`, `UnityEngine.JSONSerializeModule`, `GameFramework`, `Game`, `AstarPathfindingProject` | Minimal `.NET 10` C# shim assemblies matching exact names, layouts, and member signatures (see [02-aot-shims-and-unity-bridge.md](02-aot-shims-and-unity-bridge.md)). Build-time `ShimCompleter` fills any unimplemented non-combat stubs from `DummyDll`. |
| **3 — `DummyDll` Fallbacks** | Visual/UI/audio/tooling assemblies (`UnityEngine.UI`, `Cinemachine`, `DOTween`, `AK.Wwise.*`, `Live2D`, `Spine`, `NPOI`, etc.) | Loaded from `DummyDll/` after `DummyDllHygiene` patches layout/interface metadata issues. |

## 3. Subsystem Ownership

| Subsystem | Inside `Hotfix.dll` | Provided by Shims / Host |
| --- | --- | --- |
| **Lockstep, Entities & Coroutines** | `LogicEntity`, `LogicComponent`, `LogicMonoComponent`, `TrueSyncTransform`, `AdventureTimeControlManager`, `AdventureModuleController.LockStepUpdate` | `TrueSync` (`LockStepManager`, `CoroutineScheduler`, `FP`/`FDP`, `TSVector*`, `TSRandom`), `Game` (`StandaloneLockStepManager`), `GameFramework` (`EventDispatchManager`, `TimerManager`, `Singleton<T>`, `PoolManager`) |
| **Level Controllers & Actors** | `AdventureModuleController`, `ScoreBossLevelController`, `TrainingLevelController`, `AdventureActor`, `PlayerAdventureActor`, `MonsterAdventureActor`, `Actor*FSM` | `Game` (`ModuleController<T>`, `BehaviourFSM<T>`, `GameResourceLoader`, `SceneLoaderController`, `HybridCLRManager`, `LuaManager`), `UnityEngine` (`Object`, `GameObject`, `Transform`, `MonoBehaviour`, `Animator`) |
| **Effects, Buffs, Attributes, Damage** | `AdventureEffect`, `BuffEntity`, `BuffCom`, `AttributeList`, `ActorAdditionalAttrInfo`, `CommonHelper` | `TrueSync` (`FP`/`FDP`), `Game` (`StringParamHelper`) |
| **Weapons, AreaEffects, Collision, Nav** | `AdventureWeapon`, `AdventureBullet*`, `WeaponFeature*`, `AreaEffectEntity`, `HitBox`, `ComboGroup`/`ComboClip`, `DeterministicCollisionManager`, `DeterministicMovementAgent` | `TrueSync.Physics2D`, `AstarPathfindingProject`, `UnityEngine.PhysicsModule` |
| **Config Tables & AI** | `HotfixDataController`, `Nova.Hotfix.*` protobufs, `AdventurePlayerController` (Auto Mode), `AIScript.*` | `GameDataController` (`data.arcx` loader), `Google.Protobuf`, `HybridCLRManager.LoadLocalTypes` |

## 4. Solution Layout

```text
StellaSoraHeadless/
├── Directory.Build.props
├── data/                                    # Bundled opstable.json + DummyDll/ metadata stubs
├── ui.sh / view_logs.sh
├── src/
│   ├── Cli/                                 # CLI entrypoint (Program.cs) + local Web UI server (UiServer.cs)
│   ├── Host/                                # Decryptor, PE fixer, weavers, ALC, data.arcx & bundle hydrator,
│   │                                        # BuildImporter, SimulationRunner, LogInputReplay, CombatLogWriter, HubUploader
│   ├── Shims/
│   │   ├── TrueSync/                        # Fixed-point math, PRNG, LockStepManager, CoroutineScheduler, Physics2D
│   │   ├── UnityEngine.CoreModule/          # Object (fake-null), GameObject, Transform, MonoBehaviour, Time, Scene
│   │   ├── UnityEngine.PhysicsModule/       # Collider data holders + Physics.Raycast
│   │   ├── UnityEngine.AnimationModule/     # Animator / AnimatorOverrideController (leave-state + stun clip lengths)
│   │   ├── UnityEngine.JSONSerializeModule/ # JsonUtility
│   │   ├── GameFramework/                   # Singletons, EventDispatchManager, TimerManager, PoolManager, utilities
│   │   ├── Game/                            # StandaloneLockStepManager, GameDataController, ResourceLoader, FSM, LuaManager
│   │   └── AstarPathfindingProject/         # RichAI, AIBase, Seeker, AstarPath, NavmeshBase, RVOController
│   └── Ui/                                  # Static web UI (index.html, app.js, schematic.js, styles.css)
├── verification/StellaSoraHeadless.Verification/  # Integration, rotation, determinism & input-replay tests
└── tools/
    ├── audit_log.py                         # Simulation log auditor
    ├── sweep_all.py                         # Multi-character sweep runner
    ├── moghub_parity.py / run_moghub_sim.sh # Live MogHub log parity comparison
    ├── sslog_decode.py                      # .sslog.gz decoder
    ├── ShimAuditor/                         # Static Hotfix.dll vs shim audit & patch diff tool
    └── ShimCompleter/                       # Build-time DummyDll stub completion for Tier-2 shims
```

# 03 — Data, Assets & Build Pipeline

Stella Sora's combat simulation consumes three external inputs: (1) static protobuf config tables from `data.arcx`, (2) Unity prefab/combo/weapon/stage data from `.unity3d` asset bundles, and (3) player build state from `Nebula-Record-Builder` (or a combat log).

## 1. Static Config Tables (`Persistent_Store/Tables/data.arcx` → `HotfixDataController`)

`HotfixDataController` (`Hotfix.decompiled.cs:112358-167247`) lazily caches every table. When `GameDataController.binFormatEnabled == true` (shipping game), each getter calls `Load<Table>Bin()` → `Singleton<GameDataController>.Instance.LoadCommonBinData("bin/<Table>.bytes", Add<Table>Bin, ...)` → `<Table>.Parser.ParseFrom(byte[] data)` using standard `Google.Protobuf` 3.x binary deserialization. Setting `isLQA = true` skips localization JSON overlays (`Handle<Table>Language()`).

All raw tables live in a single `27 MB` archive: `<GAME_DIR>/Persistent_Store/Tables/data.arcx` (`1,106` entries containing `bin/<Table>.bytes` and `language/<lang>/<Table>.json`; no `json/*.json`).

### 1.1 Verified 3-Layer Binary Format

1. **Layer 1 — `.arcx` Archive (`GameFramework.dll::Archive` / `ArchiveUtil`, `dump.cs:1054372-1054710`, `decompiled.c:3682518-3686954`):**
   - `24`-byte LE header: `magic = 0x5241421A` (`\x1aBAR`), `version = 102` (`0x66`), `flag = 0x111` (`HEADER_FLAG_COMPRESS=1 | HEADER_FLAG_ENCRYPTED=16 | ENTRY_FLAG_COMPRESS=256`; `ENTRY_FLAG_ENCRYPTED=4096` is `false` on `data.arcx`), `originSize = 22120`, `size = 20787`, `entryCount = 1106`.
   - Directory blob (offset `24`, length `size`): XOR cyclically with UTF-8 bytes of `ArchiveUtil.KEY_STR = "&^^%#$#_$!@![]<_>?GHBFR_7481SDR_"`, then raw **LZ4 block** decompress (`K4os.Compression.LZ4.LZ4Codec.Decode`) to `originSize`.
   - Directory table: `entryCount × 20`-byte LE structs (`uint64 hash, uint32 offset, uint32 originSize, uint32 size`). Lookup hash = `XXHash64(filepath.ToLowerInvariant().Replace('\\', '/'), seed = 0)`.
   - Entry payload at `offset` (length `size`): XOR first only if `flag & 4096`, then raw LZ4 block decompress to `originSize`.
2. **Layer 2 — Per-File Decryption (`GameFramework.dll::AC` / `Xta.XTA`, `dump.cs:1056183-1056236, 1062936`, `decompiled.c:3702675-3703034, 3785954`):**
   - Standard **XXTEA decrypt** (`DELTA = 0x9E3779B9`, trailing `uint32` original length).
   - 16-byte key: `AC.__CK = MD5(BitConverter.GetBytes(0xFF * 0xFF))` = `MD5(struct.pack("<i", 65025))` (`AC.__kx = 0xff, __ky = 0xff`).
   - `LoadTableBinData` returns decrypted raw bytes; `LoadTableData` additionally strips UTF-8 BOM (`EF BB BF`) and decodes UTF-8.
3. **Layer 3 — `bin/*.bytes` Framing (`GameDataController_LoadCommonBinData`, `decompiled.c:3673079-3673440`):**
   - `int32 magic = 0x39354` (`234324`), `int16 verLen` + UTF-8 `"0.1.0.2"`, `byte hasPrimaryKey` (`1` keyed, `0` list), `byte keyType` (`1` = `int32`, `2` = `int64`, else = `int16`-len UTF-8 string), `int32 rowCount`.
   - Repeated `rowCount` times: `[key if hasPrimaryKey == 1]` + `int16 protoLen` + `protoLen` raw Protobuf bytes → passed straight to `<Table>.Parser.ParseFrom(data)`.

> **Why NOT `<SS_DATA_DIR>/EN/bin/*.json`:** Datamine JSONs are primary-key-indexed maps (`{"103": {"Id": 103, ...}}`), whereas `HotfixDataController.Load*Json()` calls `table_<Table>.Parser.ParseJson(text)` expecting Protobuf JSON with a `"list"` array (`Hotfix.decompiled.cs:323167`). Reading `data.arcx` directly needs zero conversion glue and always matches the installed `Hotfix.dll`.

## 2. Unity Asset Bundle Hydration (`.unity3d` → Live Objects)

### 2.1 Bundle Resolution & Routing
- **Search order (`BundleManifestResolver`):** Mirrors `GameFramework.dll::DownloadStore.LoadAssetBundleFromFile` using `Persistent_Store/*.mani` (`ss_win.mani`), `<GAME_DIR>/file_versions.dat`, and `StellaSora_Data/StreamingAssets/InstallResource/install_resource_manifest.mani`:
  1. `Patch_Store/AssetBundles/` (if present in `Patch_Store/*.mani` and validated by `file_versions.dat`).
  2. `Persistent_Store/AssetBundles/` (only if present on disk and validated against `ss_win.mani` via `file_versions.dat` + byte size, preventing stale pre-2.0 files from shadowing newer base bundles).
  3. `StellaSora_Data/StreamingAssets/InstallResource/` (when `install_resource_manifest.mani` matches `ss_win.mani`).
  Falls back to `Persistent_Store` → `InstallResource` when manifests are absent.
- **Asset path → bundle name:** `Persistent_Store/AssetBundles/res_meta.unity3d` contains `GameResourceConfig` (`MonoBehaviour`) with **41 `assetRouteConfigs` rules** (e.g., `Assets/AssetBundles/Actor/Character/` → `char_*`, `sub=1`; `Assets/AssetBundles/Actor/Monster/` → `mons_*`, `sub=1`; `Assets/AssetBundles/Global/` → `global`, etc.).
- **Asset path → object `PathID`:** each `.unity3d` bundle's `AssetBundle` object contains `m_Container`, mapping lowercased asset paths (e.g., `assets/assetbundles/levels/roguelike/roguelike_2/roguelike_2_miniboss_005/roguelike_miniboss_dawugui_test.prefab`) directly to `m_PathID`.

### 2.2 Generic TypeTree-Driven Deserializer (`AssetsTools.NET`)
Shipping `.unity3d` bundles carry embedded Unity TypeTrees (`_enable_type_tree = True`) on their `MonoBehaviour`s. `AssetBundleHydrator` reads serialized objects directly via `AssetsTools.NET` using each bundle's TypeTree, reflectively instantiating and populating live `GameObject` trees, `Transform`s, `CapsuleCollider`/`BoxCollider`/`SphereCollider`s, `TextAsset`s (`navigationdata.bytes`), `AnimatorOverrideController` clip lengths, and any `Hotfix` `MonoBehaviour`/`ScriptableObject` component (`ComboGroup`, `ComboClip`, `AdventureBullet*`, `WeaponFeature*`, `AreaEffectEntity`, `AreaEffect_*Component`, `ActorRelatedResourceConfig`, `AdventureModuleConfigureData`, `PlayerSpawnPointGizmo`, `MonsterSpawnWaveGizmo`, `TriggerCom`, `DeterministicCollider`, `AdventureObstacle`). `PPtr` cross-object references inside a bundle resolve via `(m_FileID, m_PathID)` to cached hydrated instances; visual-only `PPtr`s (meshes, textures, materials, particle prefabs, audio banks) resolve safely to `null`.

### 2.3 Required Combat Bundles

1. **`adventuremodulescene.unity3d`:** `AdventureModuleConfigureData` (`Hotfix.decompiled.cs:28451`) — global combat constants (`Combat_HitboxContinuousDamageDetectInterval`, `Combat_HitboxDamageImmuneDuration`, `AutoBattleDifferentActorSkillInterval`, `FrozenTime_Scale`, `CommonRelatedResourceConfig`, `TriggerElementMarkCD`, `ToughnessBroken*`, hit-freeze defaults).
2. **`char_<id>.unity3d`:** player and summon actor prefabs (`<id>_actor.prefab`, summon actor prefabs) → `CapsuleCollider` hurtbox radius/height/center + prefab scale.
3. **`char_<id>_configs.unity3d`:** `ActorRelatedResourceConfig` (`relatedresource.asset`, `:8327`) — alias → prefab path tables for `bullets`, `areaEffects`, `timelines`, `summons`, `drops`.
4. **`char_<id>_combos*.unity3d`:** `ComboGroup` + `ComboClip`s (`activeNormalizedTimeRange`, `hitBox*`, `hitDamageId`, `hitFlags`, `hitFeatureData`, `playSpeed`, `animationLength`, baked `TSAnimationCurve` root motion, `skillAllowOtherSkillExecuteNormalizedTime`).
5. **`char_<id>_weapons*.unity3d` (FULL decode):** `AdventureWeapon`, `AdventureBullet*` (11+ subclasses: `hitDamageId`, `hitFlags`, `delayMove`, `moveSpeed`, `acceleratedVelocity`, `lifeTime`, `damageImmuneDuration`, `isRangeHit`, `shape`, `damageRadius/Width/Height/fan*`, `canBeBlock`, `heightClass`, tags), `WeaponFeature*` (21 subclasses), `AreaEffectEntity`, and `AreaEffect_*Component` (14 subclasses, incl. `AreaEffect_AttackComponent`, `BuffComponent`, `DiffuseComponent`, `FollowComponent`, `GenerateAreaEffectComponent`, `PullComponent`, `MoveComponent`).
6. **`mons_<name>.unity3d`:** monster/boss actor prefabs → `CapsuleCollider` hurtbox + `AnimatorOverrideController` clip lengths for `Special_Lostcontrol_Start_Anim` / `Special_Lostcontrol_End_Anim`.
7. **`mons_<name>_combo.unity3d`:** monster/boss `ComboGroup` + `ComboClip`s (e.g., `mons_31301jijuxie_combo.unity3d` has 30 clips).
8. **`mons_<name>_configs.unity3d`:** monster `ActorRelatedResourceConfig`.
9. **`mons_<name>_weapon.unity3d`:** monster/boss area effects & bullets (e.g., `mons_31301jijuxie_weapon.unity3d` has `47` `AreaEffectEntity`, `36` `AreaEffect_AttackComponent`, `27` `AreaEffect_BuffComponent`, `23` `AreaEffect_FollowComponent`, `16` `AreaEffect_GenerateAreaEffectComponent`).
10. **Stage bundles (`<scene>.unity3d` + `<scene>_assets.unity3d`):** e.g., `roguelike_2_miniboss_005.unity3d` + `_assets.unity3d` (`traininglevels_01*` for TrainingDummy). Contains `navigationdata.bytes` (`TextAsset`), `ConfigPrefabName` prefabs (`PlayerSpawnPointGizmo`, `MonsterSpawnWaveGizmo`/`Scheme`/`Group`/`PointGizmo`, `TriggerCom`/`TriggerTask`, `AdventurePlaceHolder`), static `AdventureObstacle`s, and `==== Navigation ====` meshes. *(Timelines `char_<id>_timeline.unity3d` are optional if `PlayType = TimeLinePlayType.none`.)*

## 3. Build Input (`Nebula-Record-Builder` → Stat Calculation → 2-Phase C# Init)

### 3.1 `Nebula-Record-Builder` Outputs & Gaps
`Record-Builder` is a downstream sync of `Nebula-Record-Builder` with `VANILLA_MODE = true` (`index.html:1097`), hiding Record/Disc/Note/Emblem outputs. Always target **`Nebula-Record-Builder`** (`<NEBULA_RECORD_BUILDER_DIR>/`).

There is no JSON file export button (state only sits in `localStorage` as `nebulaBuildState` / `nrb-saved-builds`, shaped by `js/main.js:5-22`). The user-facing outputs are:
1. **"Copy All" Nebula command block** (`js/output.js:55-82`, `js/ui.js:1218-1225`, `js/potentials.js:737-771`, `js/edit-characters.js:161-264`, verified against `Nebula/.../CommandArgs.java:143-198` and `BuildCommand`/`DiscCommand`/`EmblemCommand`/`CharacterCommand`):
   ```text
   build 103 107 108 212005 211006 211005 210001 510301:1 510305:6 90011:20 90012:20 90019:20 @10001
   disc 212005 lv90 a8 c5 @10001
   disc 211006 lv90 a8 c0 @10001
   disc 211005 lv90 a8 c0 @10001
   emblem 103 1 101 205 309 412 @10001
   c 103 s10 t5 f30 @10001
   ```
   *(Disc slots `0..2` are Main discs, `3..5` are Sub discs; `c` is crescendo/star `0..5 = copies - 1`; `emblem` slots `1..3` have 4 `CharGemAttrValue.Id` affixes each; Nebula's `BuildCommand` also accepts base64 preset codes via `args.parsePresetCode`.)*
2. **Base64 Potential Preset Code (`packPotentials()`, `js/output.js:218-252`):** 3 × `uint32` char IDs + bit-packed potential levels (1 bit specific, 3 bits normal/common).
3. **Share URL params (`js/record-image.js:640-720`, `js/emblems-url.js`):** `?png=`/`?r=` (potentials), `&e=` (emblems `charId:id1.id2.id3.id4/e2/e3;...`), `&m=` (melody notes `noteId:cnt;...`). Discs and char progression are **not** in the URL.

**Gaps to fill with defaults in our importer:** `Nebula-Record-Builder`'s UI omits character `level` (default `90`), character `advance`/ascension (default `8`), uniform vs per-slot skill levels (default `s` applied to all 4), and boss/stage selection (default Dummy 1). Also note `rollDefaultEmblem` in the builder fills blank emblem slots with random filler affixes — our importer should treat omitted emblems as empty unless explicitly given.

**Canonical Simulator JSON Schema:**
- `team`: 3 characters `{ id, level, advance, skills[4], talent (0..5), affinity (0..30), emblems[3][4] }` (`CharGemAttrValue` IDs)
- `discs`: up to 6 `{ id, level, phase (ascension, e.g. 8), star (0..5) }` (indices `0..2` Main, `3..5` Sub)
- `potentials`: `{ [potentialId]: level }`
- `notes`: `{ [noteId]: count }` (IDs `90011..90023`)
- `stage`: `{ mode: "ScoreBoss"|"TrainingDummy", levelId, monsterLevel?, toughnessPct?, modelSkin?, timeLimit? }`
- `seed`: `int` (for `TSRandom.instance`)

### 3.2 Responsibility Split & Exact Base-Stat Formula

**Nebula computes zero combat stats.** `StarTowerBuild` (`Nebula/.../StarTowerBuild.java:142-190`) only derives active `SecondarySkill` IDs (from main discs + note counts) and `StarTowerBuildRank` (`score` = potential scores + `noteCount * 15` + active secondary skill scores). In the live client, **Lua pre-calculates all player base stats** before handing them to C#, while C# calculates all monster/boss stats directly from tables.

`BuildImporter` must replicate `PlayerCharData:CalCharacterAttrBattle` (`StellaSoraData Makostar/Lua/GameCore/Data/DataClass/PlayerCharData.lua:2116-2314`) for every key in `AllEnum.AttachAttr` (`AllEnum.lua:275-335`):
1. **Character base:** `Attribute[tostring(charId * 100000 + advance * 1000 + level)]` (`utils.lua:973`), with `bPlayer` fields overridden from `Character[charId]`.
2. **+ All 6 equipped discs (Main `1–3` AND Sub `4–6`):** (`DiscData.lua:196-240`)
   - `Attribute[tostring(disc.AttrBaseGroupId * 1000 + phase * 100 + level)]` (`utils.lua:977`)
   - `+ DiscExtraAttribute[tostring(disc.AttrExtraGroupId * 10 + star)]` (`utils.lua:985`, when `star > 0 && AttrExtraGroupId > 0`).
3. **+ Build Rank base:** (`PlayerBuildData.lua:597-633`)
   - `Attribute[tostring(rank.AttrBaseGroupId * 100000 + rank.Level)]` (`utils.lua:969`).
4. **+ Emblem `BASE_VALUE` random attrs:** (`EquipmentDataEx.lua:87-129`, `PlayerCharData.lua:2179-2209`)
   - Only affixes with `AttrType in {ATTR_FIX (12), PLAYER_ATTR_FIX}` and `AttrTypeSecondSubtype == BASE_VALUE (1)` (overclock resolves `TypeId * 100 + upgradeCount + Level`).
   - **Unit scaling** (`ConfigData.IntFloatPrecision = 1.0E-4`, `ConfigData.lua:6`): `CfgValue = value / 0.0001`. Flat stats add `CfgValue * 0.0001` (raw `value`); percent stats (`bPercent == true`, e.g. `CritRate`, `WEE`) add `CfgValue` (`value * 10000`, myriad scale where `10000 = 100%`).
   - Final `math.floor(...)` into the 86-field `Lua2CSharpInfo_CharAttribute` (`Hotfix.decompiled.cs:33272-33447`).
5. **Effective skill levels** (`PlayerCharData.lua:469-499, 2167-2172`): `tbSkillLevel[1..4] = baseSkillLvs[1..4] + talentEnhanced + emblemEnhanced`. Main (`idx == 1`) drops slot 3 → `[Normal, Skill, Ult]`; Supports (`idx == 2, 3`) drop slot 2 → `[Normal, Assist, Ult]`.
6. **Effective potential levels** (`PlayerCharData.lua:441-458`, `PlayerTalentData.lua:143-155`, `EquipmentDataEx.lua:136-146`): `nCount = buildLevel + talentEnhanced + emblemEnhanced`.

### 3.3 Exact 2-Phase Lua → C# Combat Initialization Sequence

Both `ScoreBossLevel.lua` and `PlayerTrainingData.lua` execute this exact handshake (replicated directly in `SimulationRunner.cs` — zero Lua needed):

1. **Phase 0 (Pre-scene):** call `AdventureModuleHelper.EnterScoreBossFloor(levelId, team)` (`Hotfix.decompiled.cs:87067`) — or `EnterDynamic(floorId, team, TrainingDummy, {autoEnergy, autoSkillCd, timeLimit})` (`:87089`) — then trigger `AdventureModuleController.OnEnter(...)` (`:29285`).
2. **Phase 1 (On `AdventureModuleEnter` event, fired at `:29302` — BEFORE `LoadLevel` / actor spawn):**
   - `AdventureModuleHelper.ChangePersonalPerkIds(Lua2CSharpInfo_TPPerkInfo[] infos, int actorId, false)` (`:86171`) — effective potential levels per character.
   - `AdventureModuleHelper.SetDiscInfo(Lua2CSharpInfo_DiscInfo[] discInfos)` (`:86183`) — **Main discs (slots `1–3`) ONLY**: `{ discId, discLevel, discScript = Disc.SkillScript, skillInfos = [{MainSkillId, 1}, ...active {SecondarySkill.Id, Level}] }`.
   - `AdventureModuleHelper.SetActorAttribute(int actorId, Lua2CSharpInfo_CharAttribute actorInfo)` (`:86198`) — populates `SetActorLevelInfo`, `SetActorBreakCountInfo`, `SetActorInitAttribute`, and `SetActorTalentActiveInfo` (`List<bool>` of Fate `1..5` `KeyNode` flags).
3. **Phase 1.5 (C# `LoadLevel` → `InitLevel` → `LevelLogicInit`, `:31626-31845`):**
   - Instantiates `ScoreBossLevelController` (`:217340`) or `TrainingLevelController` (`:773910`).
   - `PlayerAdventureActor.LoadData` (`:24603-24742`) applies `Lua2CSharpInfo_CharAttribute`, `ADD_ENERGY` (`EnergyConvRatio`), `FRONT_ADD_ENERGY` (`EnergyEfficiency`), and `playerSkillCd.SetSkillSlotBaseLevel`.
   - Spawns monsters/bosses and computes their stats entirely in C# via `MonsterAdventureActor.SetRoguelikeAttrInfo` (`:22394`), `SetAttrInfo` (`:22480`), and `ModifyBattleAttr` (`:22418`).
4. **Phase 2 (On `LoadLevelRefresh` event, fired at `:31858` — AFTER players exist, BEFORE `EnableDiscScripts`):**
   - `AdventureModuleHelper.SetNoteInfo(Lua2CSharpInfo_NoteInfo[] noteInfos)` (`:86188`).
   - `AdventureModuleHelper.SetActorEffect(charId, effectId, remainTimes, 0)` (`:86221`, matching `PlayerBuildData:GetBuildAllEft` `:513-595` and `UTILS.AddBuildEffect` `:1798-1884`) applied **to all 3 characters**:
     - Per-char: **Affinity** (`CharAffinityTemplate` → `AffinityLevel.Effect[]`), unlocked **Talent** (`Talent.EffectId[]`), **Potential** (`Potential.EffectId1..4`), and non-`BASE_VALUE` **Emblem** (`CharGemAttrValue.EffectId`).
     - Team-wide (applied to every char): **Main discs (`1–3`)** (`MainSkill.EffectId` + active `SecondarySkill.EffectId` + `DiscCompositeAttribute.EffectId`), **Sub discs (`4–6`)** (`DiscCompositeAttribute.EffectId` **only**), and **Notes** (`SubNoteSkill[noteId].EffectId[]`).
   - Immediately after `LoadLevelRefresh` returns (`:31859-31865`), C# runs `EnableFateCardThemeManager()`, `EnableDiscScripts()` (`:95944`, instantiating an `AIAdapter` per main disc script), `SaveGroupAttributeSnapshot()`, `SummonMonsters()`, and `InitAutoBattle()`.
   - C# later resolves scaled `EffectValue` / `BuffValue` / `ScriptParameter` rows dynamically via `CommonHelper.GetValueConfigIdByLevelType` (`:52900-52935`: `mainConfigId + level * 10`).

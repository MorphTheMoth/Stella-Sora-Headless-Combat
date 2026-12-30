# 00 — Data Sources & Repos

`StellaSoraHeadless` reads live game binaries, config tables, and asset bundles directly from your local Stella Sora install (zero-copy). Metadata stubs (`data/DummyDll/`) and `data/opstable.json` are bundled in the repo so builds and runs work out of the box without a separate decompilation checkout.

## 1. Runtime Data Sources

| Input | Default Path | Role |
| --- | --- | --- |
| Hotfix assembly | `<GAME_DIR>/Persistent_Store/Scripts/Hotfix.dll` | CDPH-encrypted combat engine, AI, Auto Mode, `HotfixDataController`, and `Nova.Hotfix.*` protobufs |
| Config tables | `<GAME_DIR>/Persistent_Store/Tables/data.arcx` | All binary protobuf tables (`bin/*.bytes`, 3-layer `.arcx` + XXTEA + `0x39354` framing) and `language/en_US/*.json` |
| Asset bundles (overlay) | `<GAME_DIR>/Persistent_Store/AssetBundles/` | Patched `.unity3d` bundles and `res_meta.unity3d` (`GameResourceConfig` route rules) |
| Asset bundles (base) | `<GAME_DIR>/StellaSora_Data/StreamingAssets/InstallResource/` | Base `.unity3d` bundles (`adventure.unity3d`, combos, weapons, actors, stages) |
| CDPH opcode table | `data/opstable.json` (bundled) | VM opcode semantics used to decrypt `Hotfix.dll` in memory |
| AOT stub metadata | `data/DummyDll/` (bundled) | Tier-3 fallback assemblies and build-time `ShimCompleter` stub metadata |
| Output combat log | `outputs/ss_jsonlog.txt` (or `--out <path>`) | Drop-in NDJSON log read directly by `Log Viewer` |

## 2. Related Repos

| Name | Upstream Remote | Used For |
| --- | --- | --- |
| `Stella-Sora-Combat-Logger` | https://github.com/MorphTheMoth/Stella-Sora-Combat-Logger.git | `Log Viewer`, reference `saved logs/`, upstream `opstable.json` & `DummyDll/` |
| `Nebula-Record-Builder` | https://github.com/MorphTheMoth/Nebula-Record-Builder.git | Build input command-block / share-URL format |
| `Nebula` | https://github.com/MorphTheMoth/Nebula | Reference only (`StarTowerBuild` secondary-skill & score formulas) |
| `StellaSoraData` | https://github.com/AutumnVN/ss-data | Reference JSON tables only (runtime reads `data.arcx` directly) |
| `StellaSoraData Makostar` | https://github.com/MakoStar/ss-lua | Reference Lua combat init & `CalCharacterAttrBattle` formulas only |

## 3. Configuration (`config.json` & CLI Flags)

Running the CLI or `./view_logs.sh` without `config.json` auto-creates a template at the repo root (gitignored):
- `gameDir` — game install root (`<GAME_DIR>`); overridable with `--game-dir`
- `logViewerExe` — path to `Stella-Sora-Combat-Logger`'s `log_viewer` binary (used by `./view_logs.sh`)
- Optional overrides (rarely needed): `loggerDir` (`--logger-dir`), `opstablePath`, `dummyDllDir`, `enLangDir`

## 4. Update Behavior

- **Normal hotfix patch (`2.x → 2.y`):** update the game via Steam; no copies or code edits needed.
- **Major client update (`GameAssembly.dll` bump):** refresh `data/DummyDll/` (and `data/opstable.json` only if the `"Hello, HybridCLR"` key check fails), rebuild so `ShimCompleter` picks up any new stub members, and add only newly called AOT methods if any fail.

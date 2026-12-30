# Usage & Tools

## 1. Running Simulations (CLI)

All simulation output produced by agents must go in `outputs/saved logs/` using a timestamped filename so runs are preserved and selectable in `./view_logs.sh`:

```bash
OUT="outputs/saved logs/$(date +%Y%m%d-%H%M%S)-team127-125-107.txt"
dotnet run --project src/Cli -c Release -- --team 127,125,107 --out "$OUT"
python3 tools/audit_log.py "$OUT" --save
```

### Build Inputs
- `--nebula <file.txt>` — `Nebula-Record-Builder` command block (reference build: `outputs/builds/team127-125-107.nebula.txt`).
- `--from-log <file.sslog.gz|.txt>` — import team order, discs, notes, potentials, skills, and emblems directly from a live or saved combat log `Record` event.
- `--build <file.json>` — canonical `BuildConfig` JSON.
- `--team <c1,c2,c3>` — quick team preset (optional `--discs <d1,...>`).

### Common Overrides & Modes
- **Build overrides** (work with any input mode): `--disc id:lv[:phase[:star]],..`, `--potentials id:lv,..`, `--notes id:cnt,..`, `--emblem "char:slot:a1,a2,a3,a4;.."`, `--level N`, `--advance N`, `--skills N`, `--affinity N`, `--talent N|c:t,..`.
- **Stage & fight options:** `--stage scoreboss:<id>` (default `scoreboss:1`), `--toughness <pct>` (default `0` = OFF), `--time-limit <sec>` (default `180`), `--seed <int>` (default `42`), `--ult-timeline none|full|once|three`, `--wraith-mode auto|melee|ranged`, `--max-frames <N>`.
- **Input replay:** `--replay-inputs <file>` (or `--follow-log` with `--from-log`), `--replay-move auto|still|strafe`.
- **Outputs & diagnostics:** `--out <path>`, `--replay <path.json>` (10 Hz schematic replay), `--trace-stubs`, `--dump-catalog`, `--upload` (`--public`, `--hub-url`, `--title`, `--author`).
- **Path overrides:** `--game-dir <path>`, `--logger-dir <path>`.

Run `dotnet run --project src/Cli -c Release -- --help` for the complete flag list.

## 2. Auditing & Viewing Logs

Audit every simulation run:

```bash
python3 tools/audit_log.py "outputs/saved logs/<file>.txt" --save
python3 tools/audit_log.py "outputs/saved logs/<file>.txt" --section record,emblems
```

- `--save` also writes `outputs/audit.txt`.
- Exit code `2` indicates a `FAIL` finding; investigate or explain every `FAIL`/`WARN`.
- To inspect damage breakdowns, timelines, and marginal effect/emblem impact visually, run `./view_logs.sh` (or `view_logs.bat` on Windows), which launches `Stella-Sora-Combat-Logger`'s Log Viewer pointed at `outputs/`.

## 3. Local Web UI

```bash
./ui.sh       # Windows: ui.bat
# Equivalent to: dotnet run --project src/Cli -c Release -- --ui [--port 38500] [--no-open]
```

## 4. Build & Verification

```bash
dotnet build src/Cli -c Release
dotnet test verification/StellaSoraHeadless.Verification -c Release
```

## 5. Repository Tools (`tools/`)

| Tool | Purpose |
| --- | --- |
| `tools/audit_log.py` | Audits a simulation NDJSON log for record integrity, emblems, buffs, energy, and anomalies. |
| `tools/sweep_all.py` | Runs character/build sweeps across the roster to catch regressions or crashes. |
| `tools/moghub_parity.py` & `tools/run_moghub_sim.sh` | Replays/compares simulations against live MogHub logs for parity checks. |
| `tools/sslog_decode.py` | Decodes compressed `.sslog.gz` logs to NDJSON for inspection. |
| `tools/ShimAuditor/` | Static audit of `Hotfix.dll` vs Tier-2 shims, `data.arcx`, and bundles; also diffs `Hotfix.dll` across game updates (see [tools/ShimAuditor/README.md](../tools/ShimAuditor/README.md)). |
| `tools/ShimCompleter/` | Build-time tool that completes missing non-combat stubs on Tier-2 shim DLLs from `DummyDll/`. |

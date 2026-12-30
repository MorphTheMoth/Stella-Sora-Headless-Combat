# AGENTS.md

## Rules

- **Save simulation logs** to `outputs/saved logs/<YYYYMMDD-HHMMSS>-<short-label>.txt` (`--out`).
- **Audit every run** with `python3 tools/audit_log.py "<log>" --save` and report/investigate any `FAIL` (exit code `2`) or `WARN` findings.

See [docs/usage-and-tools.md](docs/usage-and-tools.md) for exact commands, CLI flags, build inputs, and tool usage.

## Documentation

- [docs/00-data-sources-and-repos.md](docs/00-data-sources-and-repos.md) — live data paths, `config.json`, sibling repos
- [docs/01-architecture.md](docs/01-architecture.md) — host boot pipeline, shim tiers, solution layout
- [docs/02-aot-shims-and-unity-bridge.md](docs/02-aot-shims-and-unity-bridge.md) — AOT shim contracts and Unity couplings
- [docs/03-data-assets-and-build-pipeline.md](docs/03-data-assets-and-build-pipeline.md) — `data.arcx`, asset bundle hydration, build import & stats
- [docs/04-combat-loop-dummy-and-auto-mode.md](docs/04-combat-loop-dummy-and-auto-mode.md) — LockStep loop, Dummy 1 setup, Auto Mode
- [docs/usage-and-tools.md](docs/usage-and-tools.md) — CLI, log auditing, web UI, tools, and tests

## Repo Map

- `src/Cli` — CLI entrypoint (`--help`) and local Web UI server (`./ui.sh`)
- `src/Host` — `Hotfix.dll` decrypt/load/weave, `data.arcx` & bundle hydrator, build importer, simulation runner, log writer
- `src/Shims` — Tier-2 AOT shims (`TrueSync`, `UnityEngine.*`, `GameFramework`, `Game`, `AstarPathfindingProject`)
- `src/Ui` — frontend assets for `./ui.sh`
- `data/` — bundled `opstable.json` and `DummyDll/` metadata stubs
- `verification/StellaSoraHeadless.Verification` — integration, determinism, and rotation test suite
- `tools/` — `audit_log.py`, `sweep_all.py`, `moghub_parity.py`, `run_moghub_sim.sh`, `sslog_decode.py`, `ShimAuditor`, `ShimCompleter`
- `outputs/builds/` — reference builds (e.g. `team127-125-107.nebula.txt`); `outputs/saved logs/` — saved simulation logs (`./view_logs.sh`)

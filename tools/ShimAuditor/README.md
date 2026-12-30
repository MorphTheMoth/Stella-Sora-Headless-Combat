# ShimAuditor

Programmatic static audit and catalog tool for `StellaSoraHeadless`. Maps every external call, field reference, inheritance edge, AssetBundle schema/dependency, weaver target, host reflection contract, enum alignment, `data.arcx` table, and character kit in `Hotfix.dll` against the built Tier-2 shims and Tier-3 `DummyDll`s.

## Prerequisites

Build `src/Cli` first so `ShimCompleter` has run on the Tier-2 shim DLLs (`__ShimCompletedMarker` present in `Game.dll`):

```bash
dotnet build src/Cli -c Release
```

## Common Commands

### Full live audit (`2.3.0` + AssetBundles + `data.arcx`)

```bash
dotnet run --project tools/ShimAuditor -c Release --no-build -- \
  --md outputs/shim-audit.md \
  --json outputs/shim-audit.json
```

### CI / Gate mode

Returns exit code `2` when blocking issues remain:

```bash
# Fail only on P0 Critical, broken weavers, contract failures, or missing/bad data.arcx tables
dotnet run --project tools/ShimAuditor -c Release --no-build -- --skip-bundles --fail-on critical

# Fail on any P0/P1/P2 blocking finding
dotnet run --project tools/ShimAuditor -c Release --no-build -- --skip-bundles --fail-on blocking
```

### Game-update diff (`old Hotfix.dll` -> `new Hotfix.dll`)

Whenever a new `Hotfix.dll` drops, compare it against the previous build to see new `AssemblyRef`/`TypeRef`/direct `MemberRef` rows, newly added characters and their readiness, newly introduced blocking calls, contract regressions, and enum drift:

```bash
dotnet run --project tools/ShimAuditor -c Release --no-build -- \
  --hotfix "/path/to/new/Hotfix.dll" \
  --diff "/path/to/old/Hotfix.dec.dll" \
  --skip-bundles \
  --md outputs/shim-diff.md \
  --json outputs/shim-diff.json
```

### Track progress against a baseline snapshot

```bash
dotnet run --project tools/ShimAuditor -c Release --no-build -- \
  --skip-bundles \
  --baseline outputs/shim-audit.json \
  --md outputs/shim-progress.md
```

## Curating `allowlist.json`

All presentation/audio/UI/Lua/Recorder/non-combat exclusions live in `tools/ShimAuditor/allowlist.json`:

- `bfsExcludedHotfixTypes`: Hotfix type names excluded from combat BFS (still scanned in full-DLL metrics).
- `memberRules`: scoped by `assembly`, `typePrefix`, `memberPrefix`, and optional `callerPrefix`.
  - When `callerPrefix` is set, **all** callers must match that prefix so a real combat caller is never hidden behind a UI/debug caller.
  - `allowInternalCall` defaults to `false` so unstripped `InternalCall`/`PInvoke` crash bombs and `ShadowingAutoStub`s are never silently suppressed (only enabled for `XLua.CSObjectWrap.` calling `XLua.LuaDLL.`).

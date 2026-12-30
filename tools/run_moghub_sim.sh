#!/usr/bin/env bash
# Run a deterministic replay simulation for a MogHub sample log.
# Usage: tools/run_moghub_sim.sh <log_id_or_path> [label] [extra CLI args...]
# Saves the simulation NDJSON log under outputs/saved logs/ (AGENTS.md rule)
# and its console output under outputs/parity/console/.
# Limits concurrent simulations to SLOTS (default 5) via flock.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LOG_ARG="${1:?usage: run_moghub_sim.sh <log_id_or_path> [label] [extra args...]}"
LABEL="${2:-replay}"
shift 2 || true

if [[ "$LOG_ARG" == */* ]]; then
  LIVE="$LOG_ARG"
  BASENAME="$(basename "$LOG_ARG")"
  ID="${BASENAME%%.*}"
else
  ID="$LOG_ARG"
  LIVE="$ROOT/outputs/moghub_samples/${ID}.sslog.gz"
fi
if [[ ! -f "$LIVE" ]]; then
  echo "Live log not found: $LIVE" >&2
  exit 2
fi

STAMP="$(date +%Y%m%d-%H%M%S)"
mkdir -p "$ROOT/outputs/saved logs" "$ROOT/outputs/parity/console" "/tmp/opencode/moghub-sim-locks"
OUT="$ROOT/outputs/saved logs/${STAMP}-moghub-${ID}-${LABEL}-$$.txt"
CONSOLE="$ROOT/outputs/parity/console/${STAMP}-moghub-${ID}-${LABEL}-$$.console.txt"
CLI="$ROOT/src/Cli/bin/Release/net10.0/StellaSoraHeadless.Cli.dll"
SLOTS="${MOGHUB_SIM_SLOTS:-5}"

rc=75
while :; do
  for slot in $(seq 1 "$SLOTS"); do
    # subshell holds slot lock; returns 75 if lock busy, otherwise dotnet exit code
    rc=0
    ( if flock -n 9; then exec dotnet exec "$CLI" --from-log "$LIVE" --follow-log --time-limit 179 --out "$OUT" "$@" >"$CONSOLE" 2>&1; else exit 75; fi ) 9>"/tmp/opencode/moghub-sim-locks/slot${slot}" || rc=$?
    if [[ "$rc" -ne 75 ]]; then
      break 2
    fi
  done
  sleep 2
done

echo "SIM_RC=$rc"
echo "SIM_OUT=$OUT"
echo "SIM_CONSOLE=$CONSOLE"
if [[ -f "$CONSOLE" ]]; then
  echo "--- console tail ---"
  tail -n 25 "$CONSOLE" || true
fi
exit "$rc"

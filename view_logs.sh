#!/usr/bin/env bash
# Starts the Stella Sora Combat Logger "Log Viewer" using ./outputs as its log folder.
# Usage: ./view_logs.sh [extra log_viewer args, e.g. -port 8080]
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CONFIG="$HERE/config.json"

if [[ ! -f "$CONFIG" ]]; then
  printf '{\n  "gameDir": "",\n  "logViewerExe": ""\n}\n' > "$CONFIG"
  echo "Created $CONFIG. Set \"logViewerExe\" and re-run." >&2
  exit 1
fi

VIEWER_EXE="$(python3 -c 'import json, sys
try:
    print(json.load(open(sys.argv[1], encoding="utf-8")).get("logViewerExe") or "")
except Exception:
    print("")
' "$CONFIG")"

if [[ -z "$VIEWER_EXE" ]]; then
  echo "logViewerExe is not set in $CONFIG" >&2
  exit 1
fi

if [[ ! -f "$VIEWER_EXE" ]]; then
  echo "Log Viewer executable not found: $VIEWER_EXE" >&2
  exit 1
fi

OUT_DIR="$HERE/outputs"
mkdir -p "$OUT_DIR"
touch "$OUT_DIR/ss_jsonlog.txt"

cd "$(dirname "$VIEWER_EXE")"
exec "$VIEWER_EXE" "$OUT_DIR/ss_jsonlog.txt" -local "$@"

#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

port=38500
no_open=0
args=("$@")
for ((i = 0; i < ${#args[@]}; i++)); do
  case "${args[i]}" in
    --port)
      if ((i + 1 < ${#args[@]})); then
        port="${args[i + 1]}"
      fi
      ;;
    --no-open)
      no_open=1
      ;;
  esac
done

url="http://127.0.0.1:${port}/"

dotnet run --project src/Cli -c Release -- --ui --no-open "$@" &
server_pid=$!
trap 'kill "$server_pid" 2>/dev/null || true' EXIT INT TERM

if ((no_open == 0)); then
  for _ in $(seq 1 120); do
    if curl -fsS "$url" >/dev/null 2>&1; then
      break
    fi
    sleep 0.5
  done
  xdg-open "$url" >/dev/null 2>&1 || true
fi

wait "$server_pid"

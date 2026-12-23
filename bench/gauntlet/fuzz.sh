#!/usr/bin/env bash
# Fuzz every endpoint in the API contract with Schemathesis against a running sandbox stack
# (docker compose up). Any 5xx fails. Two passes, because a tenant key and an agent's run token
# reach different endpoints.
# Usage: bench/gauntlet/fuzz.sh <output-dir> [seconds-per-pass=60] [api-url=http://localhost:8080]
set -euo pipefail
mkdir -p "$1"; out="$(cd "$1" && pwd)"; seconds="${2:-60}"; url="${3:-http://localhost:8080}"
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
cd "$work" # Schemathesis keeps its example database in the current directory

field() { python3 -c "import json, sys; print(json.load(sys.stdin)['$1'])"; }
key=$(curl -sf -X POST "$url/v1/sandbox/demo-key" | field key)
token=$(curl -sf -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
  -d '{"name":"fuzz","trustedRecipients":["fuzz@example.test"]}' "$url/v1/agent-runs" | field token)

fuzz() { # name, credential, then extra options
  local name="$1" credential="$2"; shift 2
  uvx "schemathesis==4.36.5" run "$url/openapi/v1.json" --url "$url" -H "Authorization: Bearer $credential" \
    --checks not_a_server_error --max-time "$seconds" --seed "${SEED:-1}" --no-color \
    --report junit --report-junit-path "$out/fuzz-$name.xml" "$@"
}

# demo-key is limited to five an hour, and batch would fill the queue with thousands of messages.
status=0
fuzz tenant "$key" --exclude-path-regex '^/v1/(agent/|sandbox/(demo-key|batch))' || status=1
fuzz agent "$token" --include-path-regex '^/v1/agent/' || status=1
exit "$status"

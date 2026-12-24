#!/usr/bin/env bash
# Accept-path load test from a clean slate, so runs are comparable:
#   fresh database, worker stopped (the accept path alone, as if workers ran elsewhere),
#   API and PostgreSQL pinned to 2 vCPU each, N fresh tenants with a high quota.
# Usage: bench/run-load.sh <tenants> <label> [rates=500,750,1000,1250,1500]
# Writes bench/results/load/<label>.json. Keys live in a temp dir that is deleted afterwards.
#   RELAY_SRC=<checkout>   test the service from another checkout (its API image must be built);
#                          the load generator is always this one, so both sides get the same load
#   COMMIT_DELAY_US=4000   make every commit wait that long before its flush, as on a slow disk
set -euo pipefail
cd "$(dirname "$0")/.."
tenants="$1"; label="$2"; rates="${3:-500,750,1000,1250,1500}"
src="$(cd "${RELAY_SRC:-.}" && pwd)"; delay="${COMMIT_DELAY_US:-0}"
compose=(docker compose -f "$src/compose.yaml" -f "$src/bench/stack/compose.bench.yaml")
keys=$(mktemp -d)
cleanup() { rm -rf "$keys"; "${compose[@]}" down -v --remove-orphans >/dev/null 2>&1 || true; }
trap cleanup EXIT

"${compose[@]}" down -v --remove-orphans >/dev/null 2>&1
"${compose[@]}" up -d postgres mailpit api >/dev/null 2>&1
docker update --cpus 2 "$("${compose[@]}" ps -q postgres)" >/dev/null
for _ in $(seq 1 60); do curl -sf -o /dev/null http://localhost:8080/health && break; sleep 1; done

condition=""
if [ "$delay" -gt 0 ]; then
  "${compose[@]}" exec -T postgres psql -q -U relay -d relay \
    -c "ALTER SYSTEM SET commit_delay = $delay" -c "ALTER SYSTEM SET commit_siblings = 0" -c "SELECT pg_reload_conf()" >/dev/null
  condition=", commits delayed $delay us"
fi

export ConnectionStrings__Relay="Host=localhost;Port=5433;Database=relay;Username=relay;Password=relay_local_dev"
dotnet build "$src/tools/Relay.Cli" -v q >/dev/null
relay() { dotnet run --no-build --project "$src/tools/Relay.Cli" -- "$@"; }
for i in $(seq 1 "$tenants"); do
  relay keys create --tenant "load-$i" | awk '/^API key:/{print $3}' >> "$keys/keys.txt"
  relay tenants quota --tenant "load-$i" --daily 100000000 >/dev/null
done

dotnet run -c Release --project bench/LoadTest -- --url http://localhost:8080 --keys-file "$keys/keys.txt" --rates "$rates" \
  --label "api 2 vCPU, postgres 2 vCPU, $tenants tenant(s), worker stopped, fresh database$condition" --out "bench/results/load/$label.json"

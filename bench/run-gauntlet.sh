#!/usr/bin/env bash
# The Gauntlet: attack the current code in every way we know, then write one report.
#   attacks     wrong clocks, poison requests, injection, one tenant against another
#   fuzz        every endpoint in the API contract, against the real stack (ports 5173, 8080, 5433, 1025, 8025)
#   MailChaos   lost and duplicated mail under injected faults, with a new seed each day
#   agents      AgentMailBench: prompt injection, retry storms, runaway blasts
#   mutation    only with --mutation: would the unit tests notice a bug?
# Usage: bench/run-gauntlet.sh [--quick] [--mutation] [--out bench/results/gauntlet/latest.json]
# --quick uses 300 messages and 10 s of fuzzing per pass. Needs Docker, the .NET SDK and uv.
set -uo pipefail # no -e: one failing part must not hide the others; report.py fails the run
cd "$(dirname "$0")/.."
quick=false mutation=false out=bench/results/gauntlet/latest.json
while [ $# -gt 0 ]; do
  case "$1" in
    --quick) quick=true ;;
    --mutation) mutation=true ;;
    --out) out="$2"; shift ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac
  shift
done

run=$(mktemp -d)
seed=$(date -u +%Y%m%d)
stack=(docker compose -p gauntlet -f compose.yaml -f bench/stack/compose.bench.yaml)
trap '"${stack[@]}" down -v >/dev/null 2>&1; rm -rf "$run"' EXIT
$quick && chaos=(--quick) || chaos=()
$quick && seconds=10 || seconds=60

echo "== build"
dotnet build Relay.slnx -c Release -v q || exit 1

echo "== attacks"
dotnet test tests/Relay.IntegrationTests -c Release --no-build --filter "FullyQualifiedName~.Gauntlet." \
  --logger "trx;LogFileName=attacks.trx" --results-directory "$run"

echo "== fuzz"
"${stack[@]}" up -d --build --wait postgres mailpit && "${stack[@]}" up -d --build api worker
for _ in $(seq 1 60); do curl -sf -o /dev/null http://localhost:8080/health && break; sleep 1; done
SEED="$seed" bench/gauntlet/fuzz.sh "$run" "$seconds"
"${stack[@]}" down -v >/dev/null 2>&1

echo "== MailChaos (seed $seed)"
dotnet run -c Release --no-build --project bench/MailChaos -- ${chaos[@]+"${chaos[@]}"} --seed "$seed" --out "$run/mailchaos.json"

echo "== agents"
dotnet run -c Release --no-build --project bench/AgentMailBench -- --out "$run/agentmailbench.json"

expect=attacks,fuzz,mailchaos,agents
if $mutation; then
  echo "== mutation"
  expect+=,mutation
  MUTATION_OUT="$run/mutation" bench/run-mutation.sh && cp "$run/mutation/summary.json" "$run/mutation.json"
fi

python3 -I bench/gauntlet/report.py "$run" "$out" --expect "$expect"

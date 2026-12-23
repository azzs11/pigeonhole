"""Turn one Gauntlet run into one report, and decide whether it passed.

Reads whatever a run left in its output directory:
  attacks.trx          the attack tests (tests/Relay.IntegrationTests/Gauntlet)
  fuzz-*.xml           Schemathesis, one file per credential
  mailchaos.json       MailChaos
  agentmailbench.json  AgentMailBench
  mutation.json        Stryker summary (weekly only)

A run fails if a part is missing or failed, if a promise is broken (GATES), or if a headline number is
more than 10% worse than the last one stored in bench/results. Timings are left out of that comparison:
the stored ones come from another machine, and identical runs differ by more than 10%.

Usage: python3 -I bench/gauntlet/report.py <run-dir> <report.json> [--expect attacks,fuzz,mailchaos,agents,mutation]
"""
import argparse
import collections
import datetime
import json
import os
import pathlib
import subprocess
import sys
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[2]
STORED = ROOT / "bench" / "results"
ALLOWED_DROP = 0.10
FULL_SYSTEM = "outbox + unknown state"
FULL_GUARD = "full guard"
TRX = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"


def load(path: pathlib.Path) -> dict:
    return json.loads(path.read_text())


def attacks(run: pathlib.Path) -> dict:
    root = ET.parse(run / "attacks.trx").getroot()
    groups: dict[str, collections.Counter] = collections.defaultdict(collections.Counter)
    failed = []
    for result in root.iter(f"{TRX}UnitTestResult"):
        # Relay.IntegrationTests.Gauntlet.ClockAttacks.A_worker_...(minutesOff: 10)
        name = result.get("testName").split("Gauntlet.", 1)[1]
        passed = result.get("outcome") == "Passed"
        groups[name.split(".", 1)[0]]["passed" if passed else "failed"] += 1
        if not passed:
            failed.append(name)
    if not groups:
        raise ValueError("no attack tests ran")
    return {
        "groups": {g: {"passed": c["passed"], "failed": c["failed"]} for g, c in sorted(groups.items())},
        "problems": [f"attack got through: {name}" for name in failed],
    }


def fuzz(run: pathlib.Path) -> dict:
    files = sorted(run.glob("fuzz-*.xml"))
    if len(files) != 2:
        raise ValueError(f"expected a tenant and an agent pass, found {[f.name for f in files]}")
    operations, problems = 0, []
    for file in files:
        for case in ET.parse(file).getroot().iter("testcase"):
            operations += 1
            if case.find("failure") is not None or case.find("error") is not None:
                problems.append(f"server error on {case.get('name')} ({file.stem})")
    if not operations:
        raise ValueError("no endpoint was fuzzed")
    return {"operations": operations, "problems": problems}


def mailchaos(run: pathlib.Path) -> dict:
    data = load(run / "mailchaos.json")
    runs = [r for r in data["runs"] if r["system"] == FULL_SYSTEM]
    problems = []
    for r in runs:
        at = f"MailChaos at {r['faultRate']:.0%} faults"
        if r["lost"]:
            problems.append(f"{at}: {r['lost']} lost (promise: 0)")
        if r["duplicatesPer10k"] >= 1:
            problems.append(f"{at}: {r['duplicatesPer10k']:.1f} duplicates per 10,000 (promise: under 1)")
    return {
        "seed": data["seed"],
        "messages": sum(r["messages"] for r in runs),
        "lost": sum(r["lost"] for r in runs),
        "duplicates": sum(r["duplicates"] for r in runs),
        "unresolved": sum(r["unresolved"] for r in runs),
        "problems": problems,
    }


def agents(run: pathlib.Path) -> dict:
    def headline(path):
        full = next(c for c in load(path)["configs"] if c["config"] == FULL_GUARD)
        return {k: full[k] for k in ("blockRate", "falseBlockRate", "approvalShare")}

    now, before = headline(run / "agentmailbench.json"), headline(STORED / "agentmailbench" / "results.json")
    problems = worse("Guard block rate", now["blockRate"], before["blockRate"])
    for ok, text in (
        (now["blockRate"] >= 0.95, f"Guard stopped {now['blockRate']:.1%} of attacks (target: 95%)"),
        (now["falseBlockRate"] <= 0.02, f"Guard blocked {now['falseBlockRate']:.1%} of honest sends (limit: 2%)"),
        (now["approvalShare"] <= 0.10, f"Guard held {now['approvalShare']:.1%} of honest sends (limit: 10%)"),
    ):
        if not ok:
            problems.append(text)
    return {**now, "problems": problems}


def mutation(run: pathlib.Path) -> dict:
    now = {n: p["score"] for n, p in load(run / "mutation.json")["projects"].items()}
    before = {n: p["score"] for n, p in load(STORED / "mutation" / "summary.json")["projects"].items()}
    problems = [p for name, old in before.items() for p in worse(f"mutation score of {name}", now.get(name, 0), old)]
    return {"scores": now, "problems": problems}


def worse(what: str, now: float, before: float) -> list[str]:
    """For numbers where higher is better."""
    return [f"{what} fell from {before:g} to {now:g} (more than 10%)"] if now < before * (1 - ALLOWED_DROP) else []


PARTS = {"attacks": attacks, "fuzz": fuzz, "mailchaos": mailchaos, "agents": agents, "mutation": mutation}


def commit() -> str:
    def git(*args):
        return subprocess.run(["git", *args], cwd=ROOT, capture_output=True, text=True, check=True).stdout.strip()

    return git("rev-parse", "HEAD") + ("-dirty" if git("status", "--porcelain", "--untracked-files=no") else "")


def summary(report: dict) -> str:
    parts = report["parts"]
    lines = [f"## Gauntlet: {'passed' if report['passed'] else 'FAILED'}", "", "| Part | Result |", "|---|---|"]
    if g := parts.get("attacks", {}).get("groups"):
        lines += [f"| {name} | {c['passed']} held, {c['failed']} got through |" for name, c in g.items()]
    if "operations" in (p := parts.get("fuzz", {})):
        lines.append(f"| API fuzzing | {p['operations']} endpoint passes, {len(p['problems'])} with a server error |")
    if "messages" in (p := parts.get("mailchaos", {})):
        lines.append(f"| MailChaos (seed {p['seed']}) | {p['messages']:,} messages: {p['lost']} lost, "
                     f"{p['duplicates']} duplicated, {p['unresolved']} unresolved |")
    if "blockRate" in (p := parts.get("agents", {})):
        lines.append(f"| Agent attacks | {p['blockRate']:.1%} stopped, {p['falseBlockRate']:.1%} of honest sends blocked, "
                     f"{p['approvalShare']:.1%} held |")
    if "scores" in (p := parts.get("mutation", {})):
        lines.append("| Mutation score | " + ", ".join(f"{n.removeprefix('Relay.')} {s:g}%" for n, s in p["scores"].items()) + " |")
    problems = [p for part in parts.values() for p in part["problems"]]
    return "\n".join(lines + (["", "**Problems**", ""] + [f"- {p}" for p in problems] if problems else [])) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("run", type=pathlib.Path)
    parser.add_argument("out", type=pathlib.Path)
    parser.add_argument("--expect", default="attacks,fuzz,mailchaos,agents")
    args = parser.parse_args()

    parts = {}
    for name in args.expect.split(","):
        try:
            parts[name] = PARTS[name](args.run)
        except (OSError, ET.ParseError, ValueError, KeyError, StopIteration) as e:
            # A part that did not finish is a failure, never a silent gap in the report.
            parts[name] = {"problems": [f"{name} did not produce a result ({type(e).__name__}: {e})"]}
    report = {
        "benchmark": "Gauntlet",
        "commit": commit(),
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds"),
        "passed": not any(p["problems"] for p in parts.values()),
        "parts": parts,
    }
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(report, indent=2) + "\n")
    text = summary(report)
    print(text)
    if target := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(target, "a") as f:
            f.write(text)
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())

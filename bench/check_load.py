"""Weekly gate for the load test: does this code accept more than 10% fewer requests than the baseline?

Both sides must come from the same machine, in alternating rounds, because runners differ. Scores each round by
the best rate it completed over its steps, and compares the medians over the rounds. The rounds with one tenant
are only reported: the same code can run clean or collapse there (docs/testing.md, section 5.3).
Usage: python3 -I bench/check_load.py <results-dir>   (base-tenants-<n>-r<round>.json, head-tenants-<n>-r<round>.json)
"""
import json
import pathlib
import re
import statistics
import sys

TOLERANCE = 0.10


def completed_per_second(report: dict) -> float:
    """Best over the steps of accepted requests / time until the last answer. A queue makes that time longer."""
    return max(step["ok"] / (report["secondsPerStep"] + step["max"] / 1000) if step["ok"] else 0 for step in report["steps"])


def scores(folder: pathlib.Path, side: str) -> dict[int, list[float]]:
    rounds: dict[int, list[float]] = {}
    for file in sorted(folder.glob(f"{side}-tenants-*-r*.json")):
        tenants = int(re.fullmatch(rf"{side}-tenants-(\d+)-r\d+", file.stem)[1])
        rounds.setdefault(tenants, []).append(completed_per_second(json.loads(file.read_text())))
    return rounds


def main(folder: pathlib.Path) -> int:
    base, head = scores(folder, "base"), scores(folder, "head")
    if not any(t > 1 for t in base) or base.keys() != head.keys() or any(len(base[t]) != len(head[t]) for t in base):
        print(f"need the same rounds for both sides, with several tenants, in {folder}, got base {base} and head {head}")
        return 1
    failed = False
    for tenants in sorted(base):
        before, now = statistics.median(base[tenants]), statistics.median(head[tenants])
        worse = now < before * (1 - TOLERANCE)
        gated = tenants > 1
        failed |= worse and gated
        rounds = " ".join(f"{b:.0f}/{h:.0f}" for b, h in zip(base[tenants], head[tenants]))
        verdict = "not gated" if not gated else "WORSE" if worse else "ok"
        print(f"{tenants} tenant(s): {now:.0f} requests/s, baseline {before:.0f} -> {verdict}   (rounds, base/head: {rounds})")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(pathlib.Path(sys.argv[1])))

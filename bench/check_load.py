"""Weekly gate for the load test: has the rate the API sustains dropped by more than 10%?

A rate is sustained if nothing failed and p99 stayed under a second. Past its limit the API may queue
requests instead of failing them, so errors alone would miss it. Compares the median over the rounds, because
single rounds on shared runners vary; for the same reason latency below that limit is not compared.
Usage: python3 -I bench/check_load.py <stored-dir> <new-dir>   (directories of ci-tenants-<n>-r<round>.json)
"""
import json
import pathlib
import re
import statistics
import sys


QUEUEING_MS = 1000


def sustained(folder: pathlib.Path) -> dict[int, float]:
    rounds: dict[int, list[int]] = {}
    for file in sorted(folder.glob("ci-tenants-*-r*.json")):
        tenants = int(re.fullmatch(r"ci-tenants-(\d+)-r\d+", file.stem)[1])
        clean = 0
        for step in json.loads(file.read_text())["steps"]:
            if step["errors"] or step["p99"] >= QUEUEING_MS:
                break
            clean = step["rate"]
        rounds.setdefault(tenants, []).append(clean)
    return {t: statistics.median(r) for t, r in rounds.items()}


stored, new = (sustained(pathlib.Path(d)) for d in sys.argv[1:3])
if not stored:
    sys.exit(f"no stored results in {sys.argv[1]}")
failed = False
for tenants, before in stored.items():
    now = new.get(tenants)
    bad = now is None or now < before * 0.9
    failed |= bad
    print(f"{tenants} tenant(s): {now if now is not None else 'no result'} requests/s sustained, stored {before} -> {'WORSE' if bad else 'ok'}")
sys.exit(1 if failed else 0)

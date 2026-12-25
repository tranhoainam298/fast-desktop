"""Repeated isolated IPC library self-tests; never use the production pipe.

The executable's --ipc-self-test creates random private test endpoints and
does not launch the controller or daemon. Repeating it across independent
processes detects intermittent races in that test seam, not production daemon
queue/concurrency or cross-account ACL behavior.
"""
from __future__ import annotations

import argparse
import concurrent.futures
import json
import math
from pathlib import Path
import re
import statistics
import sys
import time

from test_gesture_contracts import DEFAULT_EXE, run_owned, sha256_file, utc, require

EXPECTED_ASSERTIONS = 21


def trial(exe, index):
    started = time.monotonic()
    result = {"trial": index, "status": "FAIL"}
    try:
        process = run_owned(exe, "--ipc-self-test", timeout=15)
        lines = [line for line in process.stdout.splitlines() if line.startswith("PASS ")]
        match = re.search(r"(\d+)\s*/\s*(\d+)\s+IPC self-tests passed\.", process.stdout)
        passed = (
            process.returncode == 0 and match is not None
            and int(match[1]) == int(match[2]) == EXPECTED_ASSERTIONS
            and len(lines) == EXPECTED_ASSERTIONS and len(set(lines)) == EXPECTED_ASSERTIONS
        )
        result.update(
            exit_code=process.returncode,
            assertions=len(lines),
            status="PASS" if passed else "FAIL",
        )
        if not passed:
            # Self-test diagnostic output only, no physical device data.
            result["failure_stdout"] = process.stdout[:8192]
            result["failure_stderr"] = process.stderr[:8192]
    except Exception as exc:
        result["details"] = f"{type(exc).__name__}: {exc}"
    result["duration_ms"] = round((time.monotonic() - started) * 1000, 3)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=DEFAULT_EXE)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--runs", type=int, default=40)
    parser.add_argument("--workers", type=int, default=4)
    args = parser.parse_args()
    if not (1 <= args.workers <= 8 and args.workers <= args.runs <= 200):
        parser.error("Require 1-8 workers and at most 200 runs, with runs >= workers.")
    try:
        exe = args.exe.resolve(strict=True)
        output = args.evidence.resolve()
        require(not output.exists(), "Evidence path already exists; use a fresh file")
        output.parent.mkdir(parents=True, exist_ok=True)
        before_hash = sha256_file(exe)
    except Exception as exc:
        print(f"Preflight failed: {exc}", file=sys.stderr)
        return 1

    started_utc = utc()
    started = time.monotonic()
    with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as pool:
        rows = list(pool.map(lambda index: trial(exe, index), range(args.runs)))
    durations = sorted(row["duration_ms"] for row in rows)
    failures = [row for row in rows if row["status"] != "PASS"]
    unchanged = sha256_file(exe) == before_hash
    executed = sum(row.get("assertions", 0) for row in rows)
    complete = executed == args.runs * EXPECTED_ASSERTIONS and not failures and unchanged
    report = {
        "schema_version": 1, "mode": "non-gui-ipc-repeat",
        "binary_sha256": before_hash, "binary_unchanged": unchanged,
        "status": "PASS" if complete else "FAIL",
        "scope": "Repeated isolated IPC self-tests; random private named pipe and absent random pipe only; no daemon or desktop; not production queue stress",
        "started_at_utc": started_utc, "finished_at_utc": utc(),
        "duration_s": round(time.monotonic() - started, 3),
        "workers": args.workers, "total_runs": args.runs,
        "passed_runs": args.runs - len(failures),
        "assertions_executed": executed, "expected_assertions_per_run": EXPECTED_ASSERTIONS,
        "p50_run_ms": statistics.median(durations),
        "p95_run_ms": durations[math.ceil(.95 * len(durations)) - 1],
        "failures": failures, "runs": rows,
    }
    with output.open("x", encoding="utf-8") as stream:
        json.dump(report, stream, ensure_ascii=False, indent=2)
    print(json.dumps({key: value for key, value in report.items() if key != "runs"},
                     ensure_ascii=False, indent=2))
    return 0 if complete else 1


if __name__ == "__main__":
    sys.exit(main())

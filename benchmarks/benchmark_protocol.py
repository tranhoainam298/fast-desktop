"""Measure only local MCP stdio round trips (ping and tools/list).

These are warm-process measurements including JSON/framing overhead. No daemon,
real desktop, GUI automation, screenshots or cross-agent work is benchmarked.
Do not treat the results as native dispatch/agent latency.
"""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import statistics
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tests"))
from test_gesture_contracts import McpProcess, initialize_legacy, sha256_file, utc, verify_tools, require

DEFAULT_EXE = ROOT / "dist/bin/fast-desktop.exe"


def stats(values):
    ordered = sorted(values)
    return {
        "count": len(values),
        "p50_ms": statistics.median(values),
        "p95_ms": ordered[math.ceil(.95 * len(values)) - 1],
        "min_ms": min(values),
        "max_ms": max(values),
        "mean_ms": statistics.fmean(values),
        "raw_samples_ms": values,
    }


def bench(exe, count, warmup):
    result = {
        "schema_version": 1, "mode": "non-gui-protocol-benchmark",
        "binary_sha256": sha256_file(exe), "started_at_utc": utc(),
        "warmup_per_metric": warmup, "measured_samples_per_metric": count,
        "scope": "Warm MCP stdio protocol only; no daemon or desktop actions.",
        "metrics": {},
    }
    with McpProcess(exe) as mcp:
        initialize_legacy(mcp)
        for method in ("ping", "tools/list"):
            samples = []
            for index in range(warmup + count):
                start = time.perf_counter_ns()
                response = mcp.request(f"{method}-{index}", method, timeout=10)
                elapsed = (time.perf_counter_ns() - start) / 1_000_000
                require("result" in response and "error" not in response, f"Failed {method}")
                if method == "tools/list":
                    verify_tools(response["result"])
                if index >= warmup:
                    samples.append(round(elapsed, 6))
            result["metrics"][method] = stats(samples)
    result["finished_at_utc"] = utc()
    result["status"] = "COMPLETE"
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=DEFAULT_EXE)
    parser.add_argument("--samples", type=int, default=30)
    parser.add_argument("--warmup", type=int, default=5)
    parser.add_argument("--evidence", type=Path)
    args = parser.parse_args()
    if not 30 <= args.samples <= 1000 or not 1 <= args.warmup <= 100:
        parser.error("Require 30-1000 measured samples, 1-100 warmup")
    try:
        exe = args.exe.resolve(strict=True)
        result = bench(exe, args.samples, args.warmup)
        if args.evidence:
            args.evidence.parent.mkdir(parents=True, exist_ok=True)
            with args.evidence.open("x", encoding="utf-8") as f:
                json.dump(result, f, indent=2)
        print(json.dumps(result, indent=2))
        return 0
    except Exception as exc:
        print(f"Benchmark failed: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())

"""Schema-negative matrix across all 14 tools and both MCP protocol eras.

This opt-in test requires the scoped daemon absent before and after *every*
negative call. It requests no valid desktop action. It never starts a daemon,
opens a GUI fixture, or sends an accepted action to an existing daemon.
Use a freshly published executable and fresh evidence pathname.
"""
from __future__ import annotations

import argparse
import copy
import json
from pathlib import Path
import sys
import time

from test_gesture_contracts import (
    DEFAULT_EXE, EXPECTED_TOOLS, LEGACY, MODERN, McpProcess, initialize_legacy,
    query_pipe_name, assert_pipe_absent, sha256_file, utc, require, verify_tools,
)

DEFAULT_ARGUMENTS = {
    "window": "FastDesktop_Nonexistent_Test",
    "query": "FastDesktop_Nonexistent_Test",
    "target": "FastDesktop_Nonexistent_Test",
    "element": "NOT_REAL",
    "text": "synthetic",
    "combo": "ctrl+a",
    "url": "https://example.invalid/",
    "direction": "up",
    "actions": [{"action": "status"}],
}
WRONG_TYPES = {
    "integer": "not-an-int",
    "number": "not-a-number",
    "string": False,
    "boolean": "not-a-bool",
    "array": {},
    "object": [],
}


def default_value(name, rule):
    """Synthetic baseline; never submitted without a deliberate mutation."""
    if name in DEFAULT_ARGUMENTS:
        return copy.deepcopy(DEFAULT_ARGUMENTS[name])
    kind = rule.get("type")
    if kind in ("integer", "number"):
        return max(rule.get("minimum", 0), min(0, rule.get("maximum", 0)))
    if kind == "boolean":
        return False
    if kind == "string":
        return "synthetic"
    if kind == "array":
        return [{"action": "status"}]
    raise AssertionError(f"No synthetic baseline for field {name!r}, type {kind!r}")


def malformed_cases(tool):
    """Generate invalid arguments from advertised schema, not valid UI cases."""
    schema = tool["inputSchema"]
    props = schema["properties"]
    required = schema["required"]
    basic = {key: default_value(key, props[key]) for key in required}
    if tool["name"] == "fast_desktop_scroll":
        basic["deltaY"] = 1
    yield ("unknown-property", {**basic, "__invalid_unadvertised__": True})
    for key in required:
        args = copy.deepcopy(basic)
        args.pop(key)
        yield (f"missing:{key}", args)
    for key, rule in props.items():
        kind = rule.get("type")
        if kind in WRONG_TYPES:
            yield (f"wrong-type:{key}", {**basic, key: WRONG_TYPES[kind]})
        if "minimum" in rule:
            yield (f"below-min:{key}", {**basic, key: rule["minimum"] - 1})
        if "maximum" in rule:
            yield (f"above-max:{key}", {**basic, key: rule["maximum"] + 1})
        if rule.get("minLength", 0) > 0:
            yield (f"empty:{key}", {**basic, key: ""})
        if "maxLength" in rule:
            yield (f"oversized:{key}", {**basic, key: "X" * (rule["maxLength"] + 1)})
        if "enum" in rule:
            yield (f"bad-enum:{key}", {**basic, key: "NOT_AN_ENUM"})
        if rule.get("minItems", 0) > 0:
            yield (f"empty-array:{key}", {**basic, key: []})
        if "maxItems" in rule:
            yield (f"oversized-array:{key}", {
                **basic, key: [{"action": "status"}] * (rule["maxItems"] + 1)})


def run_matrix(exe, report):
    pipe = query_pipe_name(exe)
    assert_pipe_absent(pipe)
    meta = {
        "io.modelcontextprotocol/protocolVersion": MODERN,
        "io.modelcontextprotocol/clientCapabilities": {},
    }
    for era in ("legacy", "modern"):
        with McpProcess(exe) as mcp:
            if era == "legacy":
                initialize_legacy(mcp)
                params = {}
            else:
                discover = mcp.request("discover", "server/discover", {"_meta": meta})
                require("result" in discover and MODERN in discover["result"].get("supportedVersions", []),
                        "Modern discovery failed")
                params = {"_meta": meta}
            result = mcp.request(f"{era}-list", "tools/list", params)["result"]
            verify_tools(result)
            require({tool["name"] for tool in result["tools"]} == EXPECTED_TOOLS,
                    "Unexpected tool schema")
            for tool in result["tools"]:
                for case, args in malformed_cases(tool):
                    assert_pipe_absent(pipe)
                    request_id = f"{era}:{tool['name']}:{case}"
                    response = mcp.request(request_id, "tools/call", {
                        **params, "name": tool["name"], "arguments": args}, timeout=10)
                    assert_pipe_absent(pipe)
                    code = response.get("error", {}).get("code")
                    passed = code == -32602 and "result" not in response
                    report["cases"].append({
                        "era": era, "tool": tool["name"], "case": case, "code": code,
                        "status": "PASS" if passed else "FAIL",
                    })
    assert_pipe_absent(pipe)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ack-no-daemon", action="store_true",
                        help="Confirm the scoped daemon is stopped; absence is also checked programmatically.")
    parser.add_argument("--exe", type=Path, default=DEFAULT_EXE)
    parser.add_argument("--evidence", type=Path, required=True)
    args = parser.parse_args()
    if not args.ack_no_daemon:
        print("REFUSED: --ack-no-daemon must be explicitly supplied.", file=sys.stderr)
        return 2
    try:
        exe = args.exe.resolve(strict=True)
        output = args.evidence.resolve()
        require(not output.exists(), "Evidence path already exists; use a fresh file")
        output.parent.mkdir(parents=True, exist_ok=True)
        before_hash = sha256_file(exe)
    except Exception as exc:
        print(f"Preflight failed: {exc}", file=sys.stderr)
        return 1

    report = {
        "schema_version": 1, "mode": "non-gui-schema-negative-matrix",
        "binary_sha256": before_hash, "status": "FAIL",
        "scope": "Both MCP eras, deliberately invalid schema arguments only; no daemon or desktop operation",
        "started_at_utc": utc(), "cases": [],
    }
    started = time.monotonic()
    try:
        run_matrix(exe, report)
    except Exception as exc:
        report["fatal_error"] = f"{type(exc).__name__}: {exc}"
    try:
        report["binary_unchanged"] = sha256_file(exe) == before_hash
    except OSError:
        report["binary_unchanged"] = False

    report["finished_at_utc"] = utc()
    report["duration_s"] = round(time.monotonic() - started, 3)
    report["total"] = len(report["cases"])
    report["failures"] = [row for row in report["cases"] if row["status"] == "FAIL"]
    report["passed"] = report["total"] - len(report["failures"])
    coverage = {(row["era"], row["tool"]) for row in report["cases"]}
    report["covered_era_tool_pairs"] = len(coverage)
    expected_pairs = {(era, name) for era in ("legacy", "modern") for name in EXPECTED_TOOLS}
    # Pin the currently audited 14-tool matrix count. Schema changes require
    # review and explicit update rather than silently reducing test coverage.
    complete = report["total"] == 316 and coverage == expected_pairs
    if complete and not report["failures"] and not report.get("fatal_error") and report["binary_unchanged"]:
        report["status"] = "PASS"
    with output.open("x", encoding="utf-8") as stream:
        json.dump(report, stream, ensure_ascii=False, indent=2)
    print(json.dumps({key: value for key, value in report.items() if key != "cases"},
                     ensure_ascii=False, indent=2))
    return 0 if report["status"] == "PASS" else 1


if __name__ == "__main__":
    sys.exit(main())

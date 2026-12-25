"""Fail-closed read-only Fast Desktop protocol and IPC regression tests.

No daemon is started and no valid GUI input, capture, keyboard, pointer, UIA
or focus action is requested. The only valid tool call is status (read-only).
Negative tests of capture/effectful methods require the scoped pipe to be
absent before and after each request; all their arguments are deliberately
invalid. Other tests are protocol-invalid or pure discovery.
"""
from __future__ import annotations

import argparse
import ctypes
import hashlib
import json
import os
from pathlib import Path
import queue
import re
import subprocess
import sys
import threading
import time
from datetime import datetime, timezone

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_EXE = ROOT / "dist" / "bin" / "fast-desktop.exe"
LEGACY = "2024-11-05"
MODERN = "2026-07-28"
CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
EXPECTED_TOOLS = {
    "fast_desktop_status", "fast_desktop_drag", "fast_desktop_scroll",
    "fast_desktop_swipe", "fast_desktop_focus", "fast_desktop_click",
    "fast_desktop_type", "fast_desktop_key", "fast_desktop_navigate",
    "fast_desktop_click_element", "fast_desktop_list_windows", "fast_desktop_inspect_window",
    "fast_desktop_screenshot", "fast_desktop_batch",
}


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def utc():
    return datetime.now(timezone.utc).isoformat()


def sha256_file(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def run_owned(exe, *args, timeout=30):
    """Only wait on and terminate the child we actually spawned."""
    return subprocess.run(
        [str(exe), *args], capture_output=True, text=True, encoding="utf-8",
        errors="strict", timeout=timeout, creationflags=CREATE_NO_WINDOW,
    )


class McpProcess:
    def __init__(self, exe):
        self.process = subprocess.Popen(
            [str(exe), "--mcp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, encoding="utf-8", text=True, errors="strict",
            bufsize=1, creationflags=CREATE_NO_WINDOW,
        )
        self.lines = queue.Queue()
        self.stderr = []
        self.threads = [
            threading.Thread(target=self._stdout, daemon=True),
            threading.Thread(target=self._stderr, daemon=True),
        ]
        for thread in self.threads:
            thread.start()

    def _stdout(self):
        try:
            for line in self.process.stdout:
                self.lines.put(line)
        except Exception as exc:
            self.lines.put(exc)
        finally:
            self.lines.put(None)

    def _stderr(self):
        try:
            for line in self.process.stderr:
                if len(self.stderr) < 30:
                    self.stderr.append(line[:500])
        except Exception:
            pass

    def send_raw(self, line):
        require(self.process.poll() is None, "MCP exited before request")
        self.process.stdin.write(line + "\n")
        self.process.stdin.flush()

    def send(self, value):
        self.send_raw(json.dumps(value, ensure_ascii=False, separators=(",", ":")))

    def read(self, timeout=15):
        try:
            line = self.lines.get(timeout=timeout)
        except queue.Empty as exc:
            raise AssertionError("Timed out waiting for MCP stdout response") from exc
        require(line is not None, f"MCP stdout closed: {self.process.poll()}")
        if isinstance(line, Exception):
            raise line
        try:
            value = json.loads(line)
        except json.JSONDecodeError as exc:
            raise AssertionError("Non-JSON data on MCP stdout") from exc
        require(isinstance(value, dict) and value.get("jsonrpc") == "2.0",
                "Response was not a JSON-RPC 2.0 object")
        return value

    def request(self, request_id, method, params=None, timeout=15):
        request = {"jsonrpc": "2.0", "id": request_id, "method": method}
        if params is not None:
            request["params"] = params
        self.send(request)
        response = self.read(timeout)
        require("id" in response and response["id"] == request_id
                and type(response["id"]) is type(request_id),
                f"Response id not preserved: expected {request_id!r}, got {response.get('id')!r}")
        return response

    def close(self):
        if self.process.stdin and not self.process.stdin.closed:
            try:
                self.process.stdin.close()
            except (BrokenPipeError, OSError):
                pass
        try:
            result = self.process.wait(timeout=5)
            require(result == 0, f"MCP exit status {result}")
        except subprocess.TimeoutExpired as exc:
            self.process.kill()
            self.process.wait(timeout=5)
            raise AssertionError("MCP process did not stop after stdin EOF") from exc
        finally:
            for thread in self.threads:
                thread.join(timeout=2)
            self.process.stdout.close()
            self.process.stderr.close()

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, traceback):
        try:
            self.close()
        except Exception:
            if exc_type is None:
                raise
        return False


def rpc_error(response, code):
    require("result" not in response and response.get("error", {}).get("code") == code,
            f"Expected JSON-RPC error {code}, got {response}")
    return response["error"]["message"]


def tool_payload(response):
    result = response.get("result")
    require(isinstance(result, dict) and result.get("isError") is True,
            f"Expected tool execution error, got {response}")
    content = result.get("content", [])
    require(len(content) >= 1 and content[0].get("type") == "text",
            "Tool error missing text content")
    value = json.loads(content[0]["text"])
    code = value.get("errorCode") or value.get("ErrorCode") or value.get("error")
    return code


def query_pipe_name(exe):
    result = run_owned(exe, "--pipe-name", timeout=10)
    require(result.returncode == 0, "--pipe-name did not succeed")
    pipe = result.stdout.strip()
    require(re.fullmatch(r"fast_desktop_ipc_v2_S-\d+(?:-\d+)+_\d+", pipe) is not None,
            "Unexpected scoped pipe name")
    return pipe


def assert_pipe_absent(pipe):
    """Fail rather than contact a live daemon; no pipe connection attempted."""
    if os.name != "nt":
        raise AssertionError("Windows required")
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    wait = kernel32.WaitNamedPipeW
    wait.argtypes = [ctypes.c_wchar_p, ctypes.c_ulong]
    wait.restype = ctypes.c_int
    path = r"\\.\pipe" + "\\" + pipe
    ctypes.set_last_error(0)
    available = wait(path, 0)
    error = ctypes.get_last_error()
    # ERROR_FILE_NOT_FOUND = 2; ERROR_PATH_NOT_FOUND = 3. Busy, access denied,
    # timeout or any other condition may indicate a live daemon: fail closed.
    require(not available and error in (2, 3),
            f"Scoped daemon pipe not known absent (WaitNamedPipe error={error}); stop it explicitly before testing")
    return "Scoped pipe absent; no daemon contacted"


def initialize_legacy(mcp):
    response = mcp.request(1, "initialize", {
        "protocolVersion": LEGACY, "capabilities": {},
        "clientInfo": {"name": "fast-desktop-contract-tests", "version": "1"},
    })
    result = response.get("result", {})
    require(result.get("protocolVersion") == LEGACY, "Legacy handshake mismatch")
    require(result.get("serverInfo", {}).get("name") == "fast-desktop", "Wrong server name")
    mcp.send({"jsonrpc": "2.0", "method": "notifications/initialized"})
    return result


def verify_tools(result):
    tools = result.get("tools", [])
    names = {tool.get("name") for tool in tools}
    require(len(tools) == len(names) and names == EXPECTED_TOOLS,
            f"Expected unique 14-tool schema, got {sorted(names)}")
    for tool in tools:
        schema = tool.get("inputSchema", {})
        require(schema.get("type") == "object", f"{tool['name']}: input schema not object")
    screens = next(t for t in tools if t["name"] == "fast_desktop_screenshot")
    require("target" in screens["inputSchema"].get("required", []),
            "Capture must require explicit target")
    key = next(t for t in tools if t["name"] == "fast_desktop_key")
    require(key["inputSchema"]["properties"]["combo"].get("maxLength") == 128,
            "Key-combo schema must bound total length to 128 characters")
    focus = next(t for t in tools if t["name"] == "fast_desktop_focus")
    require(focus["inputSchema"].get("required") == ["query"],
            "Direct focus must require query (legacy target is only a batch alias)")
    inspect = next(t for t in tools if t["name"] == "fast_desktop_inspect_window")["inputSchema"]
    require(inspect["required"] == ["window"] and inspect["additionalProperties"] is False,
            "Observation must require explicit window and reject unknown arguments")
    for name, limit in (("maxNodes", 128), ("maxDepth", 8), ("timeoutMs", 1500)):
        require(inspect["properties"][name]["maximum"] == limit, f"inspect {name} bound")
    return {"tool_count": len(tools)}


class Evidence:
    def __init__(self, exe, mode, output):
        self.output = output
        self.data = {
            "schema_version": 1, "mode": mode,
            "binary_sha256": sha256_file(exe),
            "binary_companions": {}, "status": "FAIL",
            "checks": [], "started_at_utc": utc(),
        }
        # Framework-dependent test builds may have a companion assembly; record
        # it rather than misrepresenting the executable hash as the whole build.
        for ext in (".dll", ".runtimeconfig.json", ".deps.json"):
            companion = exe.with_name(exe.stem + ext)
            if companion.is_file():
                self.data["binary_companions"][companion.name] = sha256_file(companion)

    def check(self, name, action):
        started = time.monotonic()
        try:
            details = action()
            row = {"name": name, "status": "PASS", "details": details}
        except Exception as exc:
            row = {"name": name, "status": "FAIL", "details": str(exc)}
        row["duration_ms"] = round((time.monotonic() - started) * 1000, 3)
        self.data["checks"].append(row)
        print(f"[{row['status']}] {name}", flush=True)
        if row["status"] == "FAIL":
            print(f"  {row['details']}", file=sys.stderr, flush=True)
            return False
        return True

    def finish(self):
        if self.data["checks"] and all(x["status"] == "PASS" for x in self.data["checks"]):
            self.data["status"] = "PASS"
        self.data["finished_at_utc"] = utc()
        if self.output:
            self.output.parent.mkdir(parents=True, exist_ok=True)
            # Do not overwrite an existing release evidence file.
            with self.output.open("x", encoding="utf-8") as f:
                json.dump(self.data, f, ensure_ascii=False, indent=2)
        print(json.dumps(self.data, ensure_ascii=False, indent=2))
        return 0 if self.data["status"] == "PASS" else 1


def run_suite(exe, evidence):
    # Verify no physical UI even if contract tests expose a regression. All
    # syntactically valid tool requests below ask for status only; no GUI input
    # actions, screenshot capture or daemon launch are present in this suite.
    def ipc_self_test():
        result = run_owned(exe, "--ipc-self-test", timeout=45)
        require(result.returncode == 0, f"IPC self-test failed ({result.returncode})")
        lines = result.stdout.splitlines()
        match = re.search(r"(\d+)\s*/\s*(\d+)\s+IPC self-tests passed", result.stdout)
        require(match is not None and int(match[1]) == int(match[2]) and int(match[1]) >= 5,
                "IPC self-test did not return consistent non-empty test evidence")
        require(sum(bool(re.search(r"\bPASS\b", line, re.I)) for line in lines) >= int(match[1]),
                "IPC self-test has fewer named PASS lines than claimed")
        return {"assertions": int(match[1]), "lines": lines[:100]}
    evidence.check("IPC_SELF_TEST", ipc_self_test)

    pipe = query_pipe_name(exe)
    absent = evidence.check("SCOPED_DAEMON_ABSENT", lambda: assert_pipe_absent(pipe))

    with McpProcess(exe) as mcp:
        evidence.check("LEGACY_INITIALIZE", lambda: initialize_legacy(mcp))
        evidence.check("LEGACY_TOOL_SCHEMA", lambda: verify_tools(
            mcp.request(2, "tools/list")["result"]))
        evidence.check("PING_ROUND_TRIP", lambda: mcp.request("ping-1", "ping")["result"])

        def malformed_json():
            mcp.send_raw('{"jsonrpc":"2.0","method":')
            response = mcp.read()
            require("id" in response and response["id"] is None, "Parse error id must be null")
            rpc_error(response, -32700)
            return "Parse error without fabricated id"
        evidence.check("MALFORMED_JSON", malformed_json)

        def invalid_request():
            mcp.send_raw("[]")
            response = mcp.read()
            require("id" in response and response["id"] is None, "Invalid request id must be null")
            rpc_error(response, -32600)
            return "Invalid request rejected"
        evidence.check("INVALID_JSONRPC_REQUEST", invalid_request)
        evidence.check("UNKNOWN_REQUEST_ID", lambda: rpc_error(
            mcp.request("unknown-1", "fastdesktop/unknown"), -32601))

        def unknown_notification():
            mcp.send({"jsonrpc": "2.0", "method": "notifications/fastdesktop-unknown"})
            # An unexpected response would be received before the barrier ping.
            mcp.request("notification-barrier", "ping")
            return "No response to unknown notification"
        evidence.check("UNKNOWN_NOTIFICATION_NO_REPLY", unknown_notification)

        evidence.check("MALFORMED_PARAMS_ID", lambda: rpc_error(
            mcp.request("bad-params", "tools/call", {
                "name": "fast_desktop_status", "arguments": []}), -32602))

        def unknown_tool():
            result = mcp.request("unknown-tool", "tools/call", {
                "name": "fast_desktop_this_does_not_exist", "arguments": {}})
            if "error" in result:
                rpc_error(result, -32602)
            else:
                require(tool_payload(result) in ("UNKNOWN_ACTION", "UNKNOWN_TOOL", "INVALID_ARGUMENT"),
                        "Unknown tool was not rejected")
            return "Unknown tool rejected without a recognized action"
        evidence.check("UNKNOWN_TOOL", unknown_tool)

        def invalid_mcp_args():
            # All batch entries are non-GUI even if schema validation regresses.
            cases = [
                ("status-unexpected-arg", "fast_desktop_status", {"unexpected": True}),
                ("batch-unknown-action", "fast_desktop_batch",
                 {"actions": [{"action": "status"}, {"action": "unknown"}], "stopOnError": False}),
                ("batch-nested", "fast_desktop_batch",
                 {"actions": [{"action": "batch", "actions": [{"action": "status"}]}]}),
                ("batch-empty", "fast_desktop_batch", {"actions": []}),
                ("batch-oversized", "fast_desktop_batch", {"actions": [{"action": "status"}] * 51}),
                ("batch-malformed-entry", "fast_desktop_batch", {"actions": ["not valid JSON"]}),
            ]
            for case_id, name, args in cases:
                response = mcp.request(case_id, "tools/call", {"name": name, "arguments": args})
                rpc_error(response, -32602)
            return {"rejected_before_dispatch": [case[0] for case in cases]}
        evidence.check("MCP_INVALID_ACTION_PREFLIGHT", invalid_mcp_args)

        if absent:
            def invalid_mcp_capture():
                # Every screenshot request is deliberately invalid. Do NOT run
                # these negative cases if any live daemon is present.
                for case_id, args in (
                    ("capture-missing-target", {}),
                    ("capture-empty-target", {"target": ""}),
                    ("capture-whitespace-target", {"target": "   "}),
                ):
                    assert_pipe_absent(pipe)
                    response = mcp.request(case_id, "tools/call", {
                        "name": "fast_desktop_screenshot", "arguments": args})
                    rpc_error(response, -32602)
                    assert_pipe_absent(pipe)
                return "Missing, empty, whitespace target rejected before dispatch"
            evidence.check("MCP_CAPTURE_EXPLICIT_TARGET_REQUIRED", invalid_mcp_capture)

            def invalid_effectful_args():
                # Schema-invalid actions only, with absent daemon checked
                # before and after every request. The URLs are synthetic
                # intentionally invalid values, not external destinations.
                cases = [
                    ("inspect-missing-window", "fast_desktop_inspect_window", {}),
                    ("inspect-blank-window", "fast_desktop_inspect_window", {"window": "   "}),
                    ("inspect-fullscreen", "fast_desktop_inspect_window", {"window": "fullscreen"}),
                    ("inspect-too-many", "fast_desktop_inspect_window", {"window": "Nonexistent", "maxNodes": 129}),
                    ("inspect-too-deep", "fast_desktop_inspect_window", {"window": "Nonexistent", "maxDepth": 9}),
                    ("inspect-value-request", "fast_desktop_inspect_window", {"window": "Nonexistent", "includeValues": True}),
                    ("inspect-batch", "fast_desktop_batch", {"actions": [{"action": "inspect_window", "window": "Nonexistent"}]}),
                    ("key-combo-too-long", "fast_desktop_key", {"combo": "x" * 129}),
                    ("focus-direct-legacy-alias", "fast_desktop_focus",
                     {"target": "FastDesktop_Nonexistent_Fixture"}),
                    ("batch-url-non-http", "fast_desktop_batch",
                     {"actions": [{"action": "navigate", "url": "file:///nonexistent-fixture"}]}),
                    ("batch-url-credentials", "fast_desktop_batch",
                     {"actions": [{"action": "navigate", "url": "https://test-user:test-pass@example.invalid/"}]}),
                ]
                for case_id, name, args in cases:
                    assert_pipe_absent(pipe)
                    response = mcp.request(case_id, "tools/call", {"name": name, "arguments": args})
                    rpc_error(response, -32602)
                    assert_pipe_absent(pipe)
                return {"rejected_before_dispatch": [case[0] for case in cases]}
            evidence.check("MCP_EFFECTFUL_ARGUMENT_PREFLIGHT", invalid_effectful_args)

            def no_daemon_mcp():
                assert_pipe_absent(pipe)
                response = mcp.request("safe-status", "tools/call", {
                    "name": "fast_desktop_status", "arguments": {}}, timeout=15)
                require(tool_payload(response) == "DAEMON_UNAVAILABLE", "Wrong absent-daemon result")
                assert_pipe_absent(pipe)
                return "MCP status failed closed; pipe remains absent"
            evidence.check("MCP_NO_DAEMON_FAIL_CLOSED", no_daemon_mcp)
        else:
            evidence.check("MCP_CAPTURE_EXPLICIT_TARGET_REQUIRED", lambda: require(False, "Daemon absence not proven"))
            evidence.check("MCP_EFFECTFUL_ARGUMENT_PREFLIGHT", lambda: require(False, "Daemon absence not proven"))
            evidence.check("MCP_NO_DAEMON_FAIL_CLOSED", lambda: require(False, "Daemon absence not proven"))

    if absent:
        def invalid_cli_capture():
            for args in (("screenshot",), ("screenshot", ""), ("screenshot", "   ")):
                assert_pipe_absent(pipe)
                process = run_owned(exe, *args, timeout=15)
                value = json.loads(process.stdout)
                code = value.get("errorCode") or value.get("ErrorCode") or value.get("error")
                require(process.returncode != 0 and code == "INVALID_ARGUMENT",
                        f"CLI missing/blank screenshot target must fail before IPC, got {value}")
                assert_pipe_absent(pipe)
            return "Missing, empty, whitespace target fail closed with nonzero exit"
        evidence.check("CLI_CAPTURE_EXPLICIT_TARGET_REQUIRED", invalid_cli_capture)

        def invalid_cli_syntax():
            # Deliberately malformed or unrecognized requests. No desktop-
            # capable action is syntactically valid in this negative matrix.
            cases = [
                ("inspect-missing-window", ("inspect-window",)),
                ("inspect-fullscreen", ("inspect-window", "fullscreen")),
                ("inspect-limit", ("inspect-window", "Nonexistent", "129")),
                ("missing-batch", ("batch",)),
                ("malformed-batch-json", ("batch", '[{"action":')),
                ("unknown-command", ("fastdesktop-nonexistent-command",)),
            ]
            for case_id, args in cases:
                assert_pipe_absent(pipe)
                process = run_owned(exe, *args, timeout=15)
                value = json.loads(process.stdout)
                code = value.get("errorCode") or value.get("ErrorCode") or value.get("error")
                require(process.returncode != 0 and code == "INVALID_ARGUMENT",
                        f"{case_id}: expected invalid syntax rejected before IPC, got {value}")
                assert_pipe_absent(pipe)
            return {"rejected_before_dispatch": [case[0] for case in cases]}
        evidence.check("CLI_INVALID_SYNTAX_PREFLIGHT", invalid_cli_syntax)

        def no_daemon_cli():
            assert_pipe_absent(pipe)
            process = run_owned(exe, "status", timeout=15)
            result = json.loads(process.stdout)
            code = result.get("errorCode") or result.get("ErrorCode") or result.get("error")
            require(process.returncode != 0 and code == "DAEMON_UNAVAILABLE", f"CLI must fail closed and exit nonzero, got {result}")
            assert_pipe_absent(pipe)
            return {"error": code, "exit_code": process.returncode}
        evidence.check("CLI_NO_DAEMON_FAIL_CLOSED", no_daemon_cli)
    else:
        evidence.check("CLI_CAPTURE_EXPLICIT_TARGET_REQUIRED", lambda: require(False, "Daemon absence not proven"))
        evidence.check("CLI_INVALID_SYNTAX_PREFLIGHT", lambda: require(False, "Daemon absence not proven"))
        evidence.check("CLI_NO_DAEMON_FAIL_CLOSED", lambda: require(False, "Daemon absence not proven"))

    with McpProcess(exe) as modern:
        meta = {
            "io.modelcontextprotocol/protocolVersion": MODERN,
            "io.modelcontextprotocol/clientCapabilities": {},
        }
        def discover():
            result = modern.request("modern-discover", "server/discover", {"_meta": meta})["result"]
            require(MODERN in result.get("supportedVersions", []), "Modern protocol not advertised by discovery")
            require(LEGACY in result.get("supportedVersions", []), "Legacy version not advertised")
            require(result.get("resultType") == "complete", "Stateless resultType missing")
            return {"supported_versions": result["supportedVersions"]}
        evidence.check("MODERN_DISCOVERY", discover)
        evidence.check("MODERN_TOOL_SCHEMA", lambda: verify_tools(
            modern.request("modern-list", "tools/list", {"_meta": meta})["result"]))
        bad_meta = dict(meta)
        bad_meta["io.modelcontextprotocol/protocolVersion"] = "2099-01-01"
        evidence.check("MODERN_UNSUPPORTED_VERSION", lambda: rpc_error(
            modern.request("modern-bad-version", "tools/list", {"_meta": bad_meta}), -32022))
        evidence.check("MODERN_INCOMPLETE_METADATA", lambda: rpc_error(
            modern.request("modern-missing-version", "tools/list", {
                "_meta": {"io.modelcontextprotocol/clientCapabilities": {}}}), -32602))

    def oversized_frame():
        process = subprocess.run([str(exe), "--mcp"], input=b"\r" * (1024 * 1024 + 1) + b"\n",
                                 capture_output=True, timeout=10, creationflags=CREATE_NO_WINDOW)
        responses = [json.loads(line.decode("utf-8")) for line in process.stdout.splitlines() if line.strip()]
        require(len(responses) == 1 and responses[0].get("id") is None,
                "Oversized frame must produce one null-id error and stop")
        rpc_error(responses[0], -32700)
        return "CR-only oversized frame rejected without action"
    evidence.check("OVERSIZED_FRAME_REJECTED", oversized_frame)
    evidence.check("NO_DAEMON_CREATED", lambda: assert_pipe_absent(pipe))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=DEFAULT_EXE)
    parser.add_argument("--evidence", type=Path)
    args = parser.parse_args()
    try:
        exe = args.exe.resolve(strict=True)
        evidence = Evidence(exe, "non-gui", args.evidence)
        try:
            run_suite(exe, evidence)
        except Exception as exc:
            evidence.check("SUITE_COMPLETION", lambda: require(False, f"Suite aborted: {exc}"))
        return evidence.finish()
    except Exception as exc:
        print(f"Test preflight/evidence failure: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())

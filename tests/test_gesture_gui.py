"""Explicit opt-in GUI smoke test, only on a disposable isolated Windows VM.

This test is NOT part of default CI. The flag is an operator assertion; the
program cannot prove that a workstation has no active user or sensitive data.
Never run on a normal interactive user's desktop. It only calls one fixture
button via UIA; extra gesture, clipboard, and race coverage remains unverified.
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid

from test_gesture_contracts import (
    Evidence, McpProcess, ROOT, DEFAULT_EXE, require, initialize_legacy,
    query_pipe_name, assert_pipe_absent, CREATE_NO_WINDOW, sha256_file,
)


def stop_owned(process):
    if process is None or process.poll() is not None:
        return
    process.terminate()
    try:
        process.wait(timeout=5)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=5)


def read_fixture(path, pid, title, timeout=10, predicate=lambda _: True):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            # Atomic file publish; retry temporary absence/reader race only.
            data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            time.sleep(.05)
            continue
        require(data.get("pid") == pid and data.get("title") == title,
                "Fixture state belongs to another process")
        if data.get("ready") and predicate(data):
            return data
        time.sleep(.05)
    raise AssertionError("Fixture did not publish expected observed state before deadline")


def payload(response):
    result = response.get("result", {})
    require(result.get("isError") is False, f"MCP call failed: {response}")
    data = result.get("content", [])
    require(data and data[0].get("type") == "text", "Missing tool result")
    return json.loads(data[0]["text"])


def call(mcp, number, name, args):
    return payload(mcp.request(number, "tools/call", {
        "name": name, "arguments": args}, timeout=15))


def run_gui(exe, fixture, evidence):
    pipe = query_pipe_name(exe)
    assert_pipe_absent(pipe)
    title = "FastDesktop_TestFixture_" + uuid.uuid4().hex
    daemon = app = None
    with tempfile.TemporaryDirectory(prefix="fast-desktop-fixture-") as directory:
        state = Path(directory) / "state.json"
        try:
            # Both PIDs are owned by this test. Never kill processes by name.
            daemon = subprocess.Popen(
                [str(exe), "daemon"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL, creationflags=CREATE_NO_WINDOW)
            app = subprocess.Popen(
                [str(fixture), "--ack-isolated-desktop", "--state", str(state), "--title", title])
            data = read_fixture(state, app.pid, title)
            require(data.get("hwnd", 0) > 0, "Fixture HWND unavailable")
            evidence.check("FIXTURE_READY", lambda: {"unique_title": title, "pid": data["pid"]})
            with McpProcess(exe) as mcp:
                initialize_legacy(mcp)
                # Read-only readiness check, do not send input until exact
                # unique fixture identity has been independently matched.
                deadline = time.monotonic() + 10
                status = None
                while time.monotonic() < deadline and daemon.poll() is None:
                    try:
                        status = call(mcp, "ready", "fast_desktop_status", {})
                        break
                    except AssertionError:
                        time.sleep(.2)
                require(status and status.get("pid") == daemon.pid,
                        "MCP connected to a daemon not started by this test")
                evidence.check("OWNED_DAEMON_READY", lambda: {"pid": daemon.pid})

                windows = call(mcp, "windows", "fast_desktop_list_windows", {})
                matches = [w for w in windows if w.get("Title", w.get("title")) == title]
                require(len(matches) == 1, "Expected exactly one fixture title")
                w = matches[0]
                require(w.get("ProcessId", w.get("processId")) == app.pid
                        and w.get("Hwnd", w.get("hwnd")) == data["hwnd"],
                        "Fixture PID/HWND not matched")
                evidence.check("FIXTURE_IDENTITY", lambda: {"exact_hwnd": data["hwnd"]})

                # Focus the already identity-verified window. A focus mismatch
                # aborts immediately, before any UIA interaction.
                focus = call(mcp, "focus-fixture", "fast_desktop_focus", {"query": title})
                details = focus.get("Details", focus.get("details", {})) or {}
                require(focus.get("Status", focus.get("status")) == "VERIFIED"
                        and details.get("isForeground") is True
                        and details.get("hwnd") == data["hwnd"],
                        "Focus did not verify exact fixture HWND")
                evidence.check("EXACT_FIXTURE_FOREGROUND", lambda: {"hwnd": data["hwnd"]})

                # Read-only, explicit same fixture window; no input or private values.
                snapshot = call(mcp, "inspect-fixture", "fast_desktop_inspect_window", {
                    "window": title, "maxNodes": 64, "maxDepth": 5, "timeoutMs": 1500})
                require(snapshot.get("Status", snapshot.get("status")) == "VERIFIED",
                        "Fixture observation not verified")
                observation = snapshot.get("Details", snapshot.get("details", {})) or {}
                require(observation.get("hwnd") == data["hwnd"] and observation.get("processId") == app.pid,
                        "Observation must match fixture identity")
                require(0 < observation.get("visitedNodes", 0) <= 64, "Observation visit limit exceeded")
                buttons = [e for e in observation.get("elements", [])
                           if e.get("name") == "FastDesktop fixture button" or e.get("automationId") == "TestButton"]
                require(len(buttons) == 1 and buttons[0].get("enabled") is True,
                        "Visible unique fixture button missing from observation")
                evidence.check("FIXTURE_OBSERVATION_VERIFIED", lambda: {
                    "hwnd": observation["hwnd"], "visited_nodes": observation["visitedNodes"]})

                # The only effectful control action in this test. UIA targets the exact unique
                # fixture window; no coordinates, no clicks/type on other apps.
                click = call(mcp, "uia-button", "fast_desktop_click_element", {
                    "window": title, "element": "FastDesktop fixture button", "timeoutMs": 1500})
                require(click.get("Status", click.get("status")) in ("DISPATCHED", "VERIFIED"),
                        "UIA fixture button was not dispatched")
                observed = read_fixture(
                    state, app.pid, title,
                    predicate=lambda x: x.get("buttonClicks") == data.get("buttonClicks", 0) + 1)
                evidence.check("UIA_BUTTON_OBSERVED_ONCE", lambda: {
                    "button_clicks_before": data["buttonClicks"],
                    "button_clicks_after": observed["buttonClicks"],
                })
        finally:
            stop_owned(app)
            stop_owned(daemon)
    evidence.check("OWNED_PROCESSES_STOPPED", lambda: assert_pipe_absent(pipe))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ack-isolated-desktop", action="store_true")
    parser.add_argument("--exe", type=Path, default=DEFAULT_EXE)
    parser.add_argument("--fixture", type=Path, default=ROOT / "tests/TestFixture/bin/Release/net10.0-windows/TestFixture.exe")
    parser.add_argument("--evidence", type=Path)
    args = parser.parse_args()
    if not args.ack_isolated_desktop or os.environ.get("FAST_DESKTOP_GUI_TEST_ISOLATED_VM") != "1":
        print("REFUSED: run only in a disposable, authorized Windows VM with explicit isolation opt-in.", file=sys.stderr)
        return 2
    try:
        exe = args.exe.resolve(strict=True)
        fixture = args.fixture.resolve(strict=True)
        evidence = Evidence(exe, "isolated-gui", args.evidence)
        evidence.data["fixture_sha256"] = sha256_file(fixture)
        try:
            run_gui(exe, fixture, evidence)
        except Exception as exc:
            evidence.check("GUI_SUITE_COMPLETION", lambda: require(False, f"GUI suite aborted: {exc}"))
        return evidence.finish()
    except Exception as exc:
        print(f"GUI preflight/evidence failure: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())

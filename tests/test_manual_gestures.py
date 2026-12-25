"""Explicit, visible manual gesture smoke. Only sends input to a new owned fixture.
No external windows, global shortcuts, full-screen captures or release certification.
"""
from __future__ import annotations

import argparse
import ctypes
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import tempfile
import time
import uuid
import zlib

from test_gesture_contracts import (McpProcess, CREATE_NO_WINDOW, assert_pipe_absent,
    initialize_legacy, query_pipe_name, require, sha256_file)
from test_gesture_gui import read_fixture, stop_owned
from test_manual_observe import call, status_of, details_of


def png_info(path):
    with path.open("rb") as f:
        require(f.read(8) == b"\x89PNG\r\n\x1a\n", "PNG signature")
        size = None
        while True:
            header = f.read(8)
            require(len(header) == 8, "Incomplete PNG")
            length, typ = struct.unpack(">I4s", header)
            require(length <= 32 * 1024 * 1024, "Unexpected PNG chunk")
            data, crc = f.read(length), f.read(4)
            require(len(data) == length and len(crc) == 4 and
                    zlib.crc32(typ+data) == struct.unpack(">I", crc)[0], "PNG chunk CRC")
            if typ == b"IHDR":
                size = struct.unpack(">II", data[:8])
            if typ == b"IEND":
                require(size is not None and not f.read(1), "Bad PNG ending")
                return size


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--ack-visible-demo", action="store_true")
    p.add_argument("--identity-selector",action="store_true",help="Also check exact HWND/PID selector and reject mismatched PID")
    p.add_argument("--exe", type=Path, required=True)
    p.add_argument("--fixture", type=Path, required=True)
    p.add_argument("--evidence", type=Path, required=True)
    args = p.parse_args()
    require(args.ack_visible_demo, "Explicit visible-fixture authorization required")
    require(not args.evidence.exists(), "Fresh evidence path required")
    exe, fixture = args.exe.resolve(strict=True), args.fixture.resolve(strict=True)
    pipe = query_pipe_name(exe)
    assert_pipe_absent(pipe)
    companions=[fixture.with_suffix(".dll"),fixture.with_suffix(".deps.json"),fixture.with_suffix(".runtimeconfig.json")]
    fixture_hashes={f.name:sha256_file(f) for f in companions if f.is_file()}
    require(fixture.with_suffix(".dll").name in fixture_hashes,"Framework-dependent fixture DLL missing")
    report = {"scope": "owned visible WinForms fixture; native input and capture (not VM certification)",
              "binary_sha256": sha256_file(exe), "fixture_sha256": sha256_file(fixture),
              "fixture_companions":fixture_hashes,
              "checks": {}, "action_ms": {}, "result": "FAIL"}
    checks = report["checks"]
    title = "FastDesktop_Gestures_" + uuid.uuid4().hex
    daemon = app = None
    shot = None
    try:
        with tempfile.TemporaryDirectory(prefix="fast-desktop-gestures-") as td:
            state = Path(td)/"state.json"
            try:
                daemon = subprocess.Popen([str(exe), "daemon"], stdin=subprocess.DEVNULL,
                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=CREATE_NO_WINDOW)
                startup = subprocess.STARTUPINFO()
                startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                startup.wShowWindow = 1
                app = subprocess.Popen([str(fixture), "--ack-visible-demo", title, "--state", str(state)],
                    stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                    startupinfo=startup)
                initial = read_fixture(state, app.pid, title)
                with McpProcess(exe) as mcp:
                    initialize_legacy(mcp)
                    req = 10
                    def tool(action, payload, ok=True):
                        nonlocal req
                        req += 1
                        d, size = call(mcp, req, action, payload, allow_error=not ok)
                        if isinstance(d, dict) and "DurationMs" in d:
                            report["action_ms"].setdefault(action, []).append(d["DurationMs"])
                        if ok and isinstance(d, dict) and "Status" in d:
                            require(status_of(d) in ("DISPATCHED","VERIFIED"),
                                    action+": "+str(d.get("ErrorCode")))
                        return d
                    def read(pred=lambda _: True):
                        return read_fixture(state, app.pid, title, predicate=pred)
                    def owned():
                        windows = tool("list_windows", {})
                        match = [w for w in windows if w.get("Title") == title and
                                 w.get("ProcessId") == app.pid and w.get("Hwnd") == initial["hwnd"]]
                        require(len(match)==1,"Fixture identity mismatch")
                        return match[0]
                    require(tool("status",{})["pid"]==daemon.pid,"Unexpected daemon")
                    checks["status"] = True
                    deadline=time.monotonic()+5
                    while True:
                        try:
                            owned()
                            break
                        except AssertionError:
                            if time.monotonic()>deadline: raise
                            time.sleep(.15)
                    checks["list_windows"] = True
                    f=tool("focus",{"query":title},ok=False)
                    require(status_of(f)=="VERIFIED" and details_of(f)["hwnd"]==initial["hwnd"],"Focus not granted; no input")
                    checks["focus"]=True
                    if args.identity_selector:
                        row=owned(); identity=f'hwnd:{row["Hwnd"]}:{row["ProcessId"]}'
                        wrong=f'hwnd:{row["Hwnd"]}:{row["ProcessId"]+1}'
                        before_identity=read()
                        result=tool("click",{"target":wrong,**before_identity["buttonCenter"]},ok=False)
                        require(status_of(result) not in ("DISPATCHED","VERIFIED") and read()["clicks"]==before_identity["clicks"],"Mismatched PID was not rejected")
                        observed=tool("inspect_window",{"window":identity})
                        require(details_of(observed)["hwnd"]==row["Hwnd"],"Exact selector resolved the wrong window")
                        checks["exact_selector_and_wrong_pid_guard"]=True
                    view=tool("inspect_window",{"window":title})
                    require(details_of(view)["hwnd"]==initial["hwnd"] and
                            any(e.get("name")=="QA action" for e in details_of(view)["elements"]),"Missing observed button")
                    checks["inspect_window"]=True
                    # Both semantic and physical clicks must independently increment owned state.
                    tool("click_element",{"window":title,"element":"QA action"})
                    read(lambda d:d["clicks"]==1)
                    checks["click_element"]=True
                    pos=read()["buttonCenter"]
                    require(owned()["IsForeground"],"Focus lost before pointer click")
                    tool("click",{"target":title,**pos})
                    read(lambda d:d["clicks"]==2)
                    checks["click"]=True
                    pos=read()["editCenter"]
                    tool("click",{"target":title,**pos})
                    read(lambda d:d["editFocused"])
                    phrase="Xin chào Việt Nam 😀"
                    clipboard_sequence=ctypes.WinDLL("user32",use_last_error=True).GetClipboardSequenceNumber
                    clipboard_before=clipboard_sequence()
                    tool("type",{"target":title,"text":phrase})
                    read(lambda d:d["text"]==phrase)
                    checks["type_unicode_vietnamese_emoji"]=True
                    require(clipboard_sequence()==clipboard_before,"Clipboard sequence changed during typing (contents never read)")
                    checks["clipboard_sequence_unchanged_during_type"]=True
                    tool("key",{"target":title,"combo":"ctrl+a"})
                    tool("key",{"target":title,"combo":"backspace"})
                    read(lambda d:d["text"]=="")
                    checks["key_ctrl_a_backspace"]=True
                    batch = tool("batch",{"actions":[{"action":"type","target":title,"text":"batch-ok"},
                                                    {"action":"key","target":title,"combo":"end"}]})
                    require(batch.get("success") is True and len(batch["results"])==2,"Batch response failed")
                    read(lambda d:d["text"]=="batch-ok")
                    checks["batch_ordered"]=True
                    denied=tool("navigate",{"browser":title,"url":"https://example.invalid/"},ok=False)
                    require(denied.get("ErrorCode")=="UNSUPPORTED_BROWSER" and read()["text"]=="batch-ok","Navigation to nonbrowser was not refused")
                    checks["navigate_refuses_non_browser"]=True
                    blocked=tool("batch",{"actions":[{"action":"focus","query":"NeverExists_"+uuid.uuid4().hex},
                                       {"action":"click","target":title,**read()["buttonCenter"]}],"stopOnError":True},ok=False)
                    require(blocked.get("success") is False and
                            blocked["results"][1].get("Status")=="NOT_EXECUTED" and read()["clicks"]==2,
                            "Batch stop-on-error failed")
                    checks["batch_stop_on_error"]=True
                    # Two independent MCP clients may submit effects concurrently; both effects must
                    # run on the same owned fixture, exactly once each. No global coordinates involved.
                    require(owned()["IsForeground"],"Fixture lost focus before contention test")
                    with McpProcess(exe) as other:
                        initialize_legacy(other)
                        require(call(other,50,"status",{})[0]["pid"]==daemon.pid,"Second client wrong daemon")
                        simultaneous={"window":title,"element":"QA action"}
                        with ThreadPoolExecutor(max_workers=2) as pool:
                            futures=[pool.submit(call,mcp,10001,"click_element",simultaneous),
                                     pool.submit(call,other,10002,"click_element",simultaneous)]
                            results=[future.result()[0] for future in futures]
                        require(all(status_of(r)=="DISPATCHED" for r in results),"Concurrent fixture actions not dispatched")
                    read(lambda d:d["clicks"]==4)
                    checks["two_clients_effects_exactly_once_each"]=True
                    # All pointer paths are verified against the live owned panel rectangle.
                    d=read();w=owned();panel=d["panel"];require(w["IsForeground"],"Not foreground")
                    fx=panel["x"]+panel["width"]//4; fy=panel["y"]+panel["height"]//2
                    tx=panel["x"]+3*panel["width"]//4
                    before=read()
                    tool("drag",{"target":title,"fromX":fx-w["X"],"fromY":fy-w["Y"],
                        "toX":tx-w["X"],"toY":fy-w["Y"],"durationMs":200})
                    read(lambda d:d["downs"]==before["downs"]+1 and d["ups"]==before["ups"]+1
                         and d["heldMoves"]>before["heldMoves"])
                    checks["drag"]=True
                    before=read();w=owned()
                    cx=w["X"]+w["Width"]//2;cy=w["Y"]+w["Height"]//2;rx=int(w["Width"]*.1)
                    require(panel["x"]<cx-rx<cx+rx<panel["x"]+panel["width"] and
                            panel["y"]<cy<panel["y"]+panel["height"],"Swipe path outside fixture panel")
                    tool("swipe",{"target":title,"direction":"right","durationMs":200,"distance":.2})
                    read(lambda d:d["downs"]==before["downs"]+1 and d["ups"]==before["ups"]+1
                         and d["heldMoves"]>before["heldMoves"])
                    checks["swipe"]=True
                    before=read();w=owned();require(before["surfaceFocused"],"Panel not focused")
                    centerX=panel["x"]+panel["width"]//2-w["X"];centerY=panel["y"]+panel["height"]//2-w["Y"]
                    tool("scroll",{"target":title,"x":centerX,"y":centerY,"deltaY":120})
                    read(lambda d:d["wheelEvents"]>before["wheelEvents"] and d["wheelDelta"]==before["wheelDelta"]+120)
                    checks["scroll_vertical"]=True
                    before=read()
                    tool("scroll",{"target":title,"x":centerX,"y":centerY,"deltaX":120})
                    read(lambda d:d["horizontalEvents"]>before["horizontalEvents"] and d["horizontalDelta"]==before["horizontalDelta"]+120)
                    checks["scroll_horizontal"]=True
                    name="qa-gesture-"+uuid.uuid4().hex+".png"
                    expected=Path(os.environ["LOCALAPPDATA"])/"FastDesktop"/"Screenshots"/name
                    require(not expected.exists(),"Capture output already exists")
                    shot=expected
                    capture=tool("screenshot",{"target":title,"outputPath":name,"maxWidth":480,"maxHeight":360})
                    info=details_of(capture)
                    require(Path(info["path"]).resolve()==expected.resolve(),"Screenshot path mismatch")
                    dims=png_info(expected)
                    require(dims==(info["width"],info["height"]) and dims[0]<=480 and dims[1]<=360,"Capture dimension mismatch")
                    digest=sha256_file(expected)
                    duplicate=tool("screenshot",{"target":title,"outputPath":name},ok=False)
                    require(duplicate.get("ErrorCode")=="OUTPUT_PATH_DENIED" and sha256_file(expected)==digest,"Overwrite not rejected")
                    traversal=tool("screenshot",{"target":title,"outputPath":"../"+name},ok=False)
                    require(traversal.get("ErrorCode")=="OUTPUT_PATH_DENIED","Traversal not rejected")
                    report["capture_dimensions"]=dims
                    checks["screenshot_png_crc_no_overwrite_traversal"]=True
                    # Foreground is intentionally lost by the owned fixture only.
                    (Path(td)/"minimize.signal").touch()
                    deadline=time.monotonic()+5
                    while time.monotonic()<deadline:
                        w=owned()
                        actual=read()
                        # Windows may briefly report an iconic HWND as the foreground; it is
                        # still not a valid input target. Require independently observed iconic state.
                        if w["IsMinimized"] and actual.get("minimized"):break
                        time.sleep(.1)
                    else:
                        report["minimize_diagnostic"]={"os_minimized":w["IsMinimized"],"os_foreground":w["IsForeground"],
                            "fixture_minimized":actual.get("minimized"),"fixture_requested":actual.get("minimizeRequested")}
                        raise AssertionError("Own fixture did not minimize")
                    report["minimized_foreground_flag"]=w["IsForeground"]
                    for action,payload in [
                        ("click",{"target":title,**pos}),("click_element",{"window":title,"element":"QA action"}),
                        ("type",{"target":title,"text":"DENIED"}),("key",{"target":title,"combo":"end"}),
                        ("drag",{"target":title,"fromX":10,"fromY":10,"toX":20,"toY":20}),
                        ("scroll",{"target":title,"x":10,"y":10,"deltaY":120}),
                        ("swipe",{"target":title,"direction":"right"}),("inspect_window",{"window":title}),
                        ("screenshot",{"target":title,"outputPath":"blocked-"+uuid.uuid4().hex+".png"}),
                    ]:
                        blocked=tool(action,payload,ok=False)
                        require(status_of(blocked) not in ("VERIFIED","DISPATCHED"),"Background "+action+" accepted")
                    require(read()["text"]=="batch-ok" and read()["clicks"]==4,"Rejected background actions changed fixture")
                    checks["nine_background_actions_rejected"]=True
            finally:
                stop_owned(app);stop_owned(daemon)
                if shot is not None and shot.exists():
                    # Exact generated leaf only; never recurse or delete elsewhere.
                    require(shot.name.startswith("qa-gesture-") and shot.parent.resolve()==
                            (Path(os.environ["LOCALAPPDATA"])/"FastDesktop"/"Screenshots").resolve(),
                            "Refuse screenshot cleanup outside known directory")
                    shot.unlink()
        assert_pipe_absent(pipe)
        require(sha256_file(fixture)==report["fixture_sha256"] and
                {f.name:sha256_file(f) for f in companions if f.is_file()}==fixture_hashes,
                "Fixture binary changed during tests")
        checks["fixture_hashes_unchanged"]=True
        checks["owned_processes_and_capture_cleaned"]=True
        report["result"]="PASS"
    except Exception as exc:
        report["error"]=str(exc)
    finally:
        args.evidence.parent.mkdir(parents=True,exist_ok=True)
        with args.evidence.open("x",encoding="utf-8") as f:json.dump(report,f,indent=2)
        print(json.dumps(report,indent=2))
    return 0 if report["result"]=="PASS" else 1


if __name__=="__main__":
    raise SystemExit(main())

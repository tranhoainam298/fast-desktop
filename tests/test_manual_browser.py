"""Opt-in browser navigation smoke against a private loopback HTTP fixture.
Creates an empty disposable Chromium browser profile, never a personal/default profile.
"""
from __future__ import annotations

import argparse
import ctypes
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import subprocess
import tempfile
import threading
import time
import uuid

from test_gesture_contracts import (McpProcess, CREATE_NO_WINDOW, assert_pipe_absent,
    initialize_legacy, query_pipe_name, require, sha256_file)
from test_gesture_gui import stop_owned
from test_manual_observe import call, status_of, details_of


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ack-visible-demo", action="store_true")
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--chrome", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    args = parser.parse_args()
    require(args.ack_visible_demo, "Explicit authorization for a new visible browser profile is required")
    require(not args.evidence.exists(), "Fresh evidence required")
    exe, chrome = args.exe.resolve(strict=True), args.chrome.resolve(strict=True)
    require(chrome.name.lower() in ("chrome.exe","msedge.exe"), "Expected Chrome or Microsoft Edge executable")
    pipe = query_pipe_name(exe)
    assert_pipe_absent(pipe)
    nonce = uuid.uuid4().hex
    landing, goal = "FastDesktop Landing " + nonce, "FastDesktop Reached " + nonce
    seen = {"/landing/"+nonce: threading.Event(), "/goal/"+nonce: threading.Event()}

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path not in seen:
                self.send_error(404)
                return
            title = landing if self.path.startswith("/landing/") else goal
            body = ("<!doctype html><meta charset=utf-8><title>"+title+
                    "</title><h1>"+title+"</h1><p>Owned local navigation fixture.</p>").encode()
            self.send_response(200)
            self.send_header("Content-Type","text/html; charset=utf-8")
            self.send_header("Cache-Control","no-store")
            self.send_header("Content-Length",str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            seen[self.path].set()
        def log_message(self,*args):
            pass

    report = {"scope":"new disposable Chrome profile, private loopback HTTP fixture; no account or external site",
              "binary_sha256":sha256_file(exe),"checks":{},"result":"FAIL"}
    checks = report["checks"]
    daemon = app = server = None
    owned_hwnd = None
    try:
        with tempfile.TemporaryDirectory(prefix="fast-desktop-browser-") as directory:
            profile = Path(directory)/"profile"
            try:
                server = ThreadingHTTPServer(("127.0.0.1",0), Handler)
                port = server.server_port
                threading.Thread(target=server.serve_forever,daemon=True).start()
                base = f"http://127.0.0.1:{port}"
                daemon = subprocess.Popen([str(exe),"daemon"],stdin=subprocess.DEVNULL,
                    stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,creationflags=CREATE_NO_WINDOW)
                startup = subprocess.STARTUPINFO()
                startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                startup.wShowWindow=1
                app = subprocess.Popen([str(chrome),"--user-data-dir="+str(profile),
                    "--no-first-run","--no-default-browser-check","--disable-background-mode",
                    "--disable-extensions","--disable-sync","--disable-background-networking","--mute-audio",
                    "--no-proxy-server","--new-window",base+"/landing/"+nonce],
                    stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,startupinfo=startup)
                require(seen["/landing/"+nonce].wait(20),"Owned Chrome did not load the landing fixture")
                checks["independent_landing_http"]=True
                with McpProcess(exe) as mcp:
                    initialize_legacy(mcp)
                    req=100
                    def tool(action,args,ok=True):
                        nonlocal req
                        req+=1
                        data,_=call(mcp,req,action,args,allow_error=not ok)
                        return data
                    require(tool("status",{})["pid"]==daemon.pid,"Wrong daemon")
                    def own_title(prefix):
                        deadline=time.monotonic()+12
                        while time.monotonic()<deadline:
                            windows=tool("list_windows",{})
                            matches=[w for w in windows if w.get("Title","").startswith(prefix)
                                     and w.get("ProcessId")==app.pid]
                            if len(matches)==1:return matches[0]
                            if app.poll() is not None:break
                            time.sleep(.25)
                        raise AssertionError("Owned Chrome title/PID not independently matched")
                    win=own_title(landing)
                    owned_hwnd=win["Hwnd"]
                    checks["owned_browser_identity"]=True
                    focus=tool("focus",{"query":win["Title"]},ok=False)
                    require(status_of(focus)=="VERIFIED" and details_of(focus)["hwnd"]==owned_hwnd,
                            "Browser did not become foreground; no navigation sent")
                    clipboard_sequence=ctypes.WinDLL("user32",use_last_error=True).GetClipboardSequenceNumber
                    clipboard_before=clipboard_sequence()
                    nav=tool("navigate",{"browser":win["Title"],"url":base+"/goal/"+nonce,"verifyLoaded":True},ok=False)
                    report["navigate_status"]=status_of(nav)
                    report["navigate_error"]=nav.get("ErrorCode")
                    report["navigate_action_ms"]=nav.get("DurationMs")
                    require(status_of(nav)=="DISPATCHED","Navigation not fully dispatched")
                    require(details_of(nav).get("verificationStatus")=="NOT_VERIFIED",
                            "Native server must not claim URL verified")
                    require(seen["/goal/"+nonce].wait(15),"Independent goal HTTP not received")
                    arrived=own_title(goal)
                    require(arrived["Hwnd"]==owned_hwnd,"Browser window identity changed")
                    checks["navigate_independently_loaded"]=True
                    require(clipboard_sequence()==clipboard_before,"Clipboard sequence changed during navigation (contents never read)")
                    checks["clipboard_sequence_unchanged_during_navigate"]=True
                    observation=tool("inspect_window",{"window":arrived["Title"],"maxNodes":24,"maxDepth":3},ok=False)
                    report["browser_observe_status"]=status_of(observation)
                    report["browser_observe_nodes"]=details_of(observation).get("visitedNodes")
                    report["browser_observe_elements"]=len(details_of(observation).get("elements",[]))
            finally:
                # Close the verified owned window normally. Do not kill by executable name or touch other profiles.
                if app is not None and app.poll() is None and owned_hwnd:
                    user32=ctypes.WinDLL("user32",use_last_error=True)
                    p=ctypes.c_uint()
                    user32.GetWindowThreadProcessId(ctypes.c_void_p(owned_hwnd),ctypes.byref(p))
                    if p.value==app.pid:
                        user32.PostMessageW(ctypes.c_void_p(owned_hwnd),0x0010,0,0)
                        try:app.wait(timeout=8)
                        except subprocess.TimeoutExpired:pass
                stop_owned(app)
                stop_owned(daemon)
                if server:
                    server.shutdown()
                    server.server_close()
        assert_pipe_absent(pipe)
        checks["owned_browser_daemon_and_profile_cleaned"]=True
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

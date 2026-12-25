"""Opt-in desktop application smoke in fresh owned windows, using temporary synthetic files.
Never uses an existing personal Notepad or Calculator session; Explorer requires a fresh HWND.
"""
from __future__ import annotations
import argparse
import ctypes
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time
import uuid

from test_gesture_contracts import McpProcess, CREATE_NO_WINDOW, assert_pipe_absent, initialize_legacy, query_pipe_name, require, sha256_file
from test_gesture_gui import stop_owned
from test_manual_observe import call, status_of, details_of

user32=ctypes.WinDLL("user32",use_last_error=True)
kernel32=ctypes.WinDLL("kernel32",use_last_error=True)
kernel32.OpenProcess.argtypes=[ctypes.c_uint,ctypes.c_int,ctypes.c_uint]
kernel32.OpenProcess.restype=ctypes.c_void_p
kernel32.QueryFullProcessImageNameW.argtypes=[ctypes.c_void_p,ctypes.c_uint,ctypes.c_wchar_p,ctypes.POINTER(ctypes.c_uint)]
kernel32.CloseHandle.argtypes=[ctypes.c_void_p]
user32.GetWindowThreadProcessId.argtypes=[ctypes.c_void_p,ctypes.POINTER(ctypes.c_uint)]
user32.PostMessageW.argtypes=[ctypes.c_void_p,ctypes.c_uint,ctypes.c_size_t,ctypes.c_ssize_t]

def proc_name(pid):
    handle=kernel32.OpenProcess(0x1000,0,pid)
    if not handle:return ""
    try:
        buf=ctypes.create_unicode_buffer(32768);sz=ctypes.c_uint(len(buf))
        return Path(buf.value).name.lower() if kernel32.QueryFullProcessImageNameW(handle,0,buf,ctypes.byref(sz)) else ""
    finally:kernel32.CloseHandle(handle)

def close_owned(w):
    if not w:return
    pid=ctypes.c_uint()
    user32.GetWindowThreadProcessId(ctypes.c_void_p(w["Hwnd"]),ctypes.byref(pid))
    if pid.value==w["ProcessId"]:
        user32.PostMessageW(ctypes.c_void_p(w["Hwnd"]),0x10,0,0)

def open_visible(cmd):
    si=subprocess.STARTUPINFO();si.dwFlags|=subprocess.STARTF_USESHOWWINDOW;si.wShowWindow=1
    return subprocess.Popen(cmd,stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,startupinfo=si)

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--ack-visible-demo",action="store_true")
    p.add_argument("--exe",type=Path,required=True)
    p.add_argument("--evidence",type=Path,required=True)
    p.add_argument("--only-calculator",action="store_true")
    p.add_argument("--identity-target",action="store_true",help="Use candidate hwnd:HWND:PID selector only for owned windows")
    args=p.parse_args()
    require(args.ack_visible_demo,"Explicit authorization required")
    require(not args.evidence.exists(),"Fresh evidence path required")
    exe=args.exe.resolve(strict=True);pipe=query_pipe_name(exe);assert_pipe_absent(pipe)
    report={"scope":"fresh test-only Notepad document, new temporary Explorer window, empty Calculator session; no personal content",
            "binary_sha256":sha256_file(exe),"apps":{}}
    nonce=uuid.uuid4().hex[:12];daemon=None
    try:
        with tempfile.TemporaryDirectory(prefix="fast-desktop-apps-") as folder:
            work=Path(folder);textfile=work/("FastDesktopNote_"+nonce+".txt")
            textfile.write_text("OWNED QA DOCUMENT",encoding="utf-8")
            parent=work/("FastDesktopFolder_"+nonce);parent.mkdir()
            child=parent/("FastDesktopChild_"+nonce);child.mkdir()
            try:
                daemon=subprocess.Popen([str(exe),"daemon"],stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,creationflags=CREATE_NO_WINDOW)
                with McpProcess(exe) as mcp:
                    initialize_legacy(mcp);seq=700
                    def tool(name,args,ok=True):
                        nonlocal seq
                        seq+=1
                        data,_=call(mcp,seq,name,args,allow_error=not ok)
                        if ok and isinstance(data,dict) and "Status" in data:
                            require(status_of(data) in ("DISPATCHED","VERIFIED"),name+" failed: "+str(data.get("ErrorCode")))
                        return data
                    require(tool("status",{})["pid"]==daemon.pid,"Wrong daemon")
                    def windows():return tool("list_windows",{})
                    def select_new(before,predicate,timeout=12):
                        end=time.monotonic()+timeout
                        while time.monotonic()<end:
                            matches=[w for w in windows() if w["Hwnd"] not in before and predicate(w)]
                            if len(matches)==1:return matches[0]
                            time.sleep(.25)
                        raise AssertionError("New uniquely identified window unavailable")
                    def exact(w):
                        matches=[x for x in windows() if x["Hwnd"]==w["Hwnd"] and x["ProcessId"]==w["ProcessId"]]
                        require(len(matches)==1,"Owned window no longer exists")
                        return matches[0]
                    def query(w):
                        return f'hwnd:{w["Hwnd"]}:{w["ProcessId"]}' if args.identity_target else w["Title"]
                    def foreground(w):
                        new=exact(w)
                        d=tool("focus",{"query":query(new)},ok=False)
                        require(status_of(d)=="VERIFIED" and details_of(d)["hwnd"]==w["Hwnd"],"Windows declined focus; no input sent")
                        return exact(w)
                    def observe(w):
                        d=tool("inspect_window",{"window":query(exact(w)),"maxNodes":128,"maxDepth":8},ok=False)
                        return d,details_of(d).get("elements",[])
                    def wait_until(pred,timeout=6):
                        end=time.monotonic()+timeout
                        while time.monotonic()<end:
                            if pred():return True
                            time.sleep(.15)
                        return False

                    if not args.only_calculator:
                        # Notepad: refuse existing personal sessions, work only in uniquely named scratch file.
                        r={};report["apps"]["Notepad"]=r;app=None;w=None
                        try:
                            before=windows();require(not any(proc_name(x["ProcessId"])=="notepad.exe" for x in before),"Existing Notepad window; skipped to protect user")
                            ids={x["Hwnd"] for x in before}
                            app=open_visible([str(Path(os.environ["WINDIR"])/"System32/notepad.exe"),str(textfile)])
                            w=select_new(ids,lambda x:textfile.stem in x["Title"] and proc_name(x["ProcessId"])=="notepad.exe")
                            w=foreground(w)
                            ob,controls=observe(w);r["inspect_status"]=status_of(ob);r["controls"]=len(controls)
                            # An exact scratch-file window is mandatory before every input.
                            expected="Fast Desktop QA - tiếng Việt - 😀"
                            for action,payload in [("key",{"combo":"ctrl+a"}),("type",{"text":expected}),("key",{"combo":"ctrl+s"})]:
                                current=exact(w);require(textfile.stem in current["Title"] and current["IsForeground"] and not current["IsMinimized"],"Scratch document no longer foreground")
                                tool(action,{"target":query(current),**payload})
                            def saved():
                                try:return textfile.read_text(encoding="utf-8-sig")==expected
                                except (OSError,UnicodeError):return False
                            require(wait_until(saved),"Independent scratch file content did not match")
                            r["independent_file_match"]=True;r["result"]="PASS"
                        except Exception as exc:r["result"]="FAIL_OR_BLOCKED";r["error"]=str(exc)
                        finally:
                            close_owned(w)
                            if app and app.poll() is None:
                                try:app.wait(timeout=5)
                                except subprocess.TimeoutExpired:
                                    if w and app.pid==w["ProcessId"]:stop_owned(app)

                        # Explorer: shell PID can predate the test; require a fresh exact HWND and only the scratch folder.
                        r={};report["apps"]["Explorer"]=r;w=None
                        try:
                            ids={x["Hwnd"] for x in windows()}
                            launcher=open_visible([str(Path(os.environ["WINDIR"])/"explorer.exe"),"/n,"+str(parent)])
                            w=select_new(ids,lambda x:parent.name in x["Title"] and proc_name(x["ProcessId"])=="explorer.exe")
                            w=foreground(w);ob,controls=observe(w);r["inspect_status"]=status_of(ob);r["controls"]=len(controls)
                            # The only navigation is into an existing synthetic child directory.
                            for action,payload in [("key",{"combo":"ctrl+l"}),("type",{"text":str(child)}),("key",{"combo":"enter"})]:
                                current=exact(w);require(parent.name in current["Title"] and current["IsForeground"] and not current["IsMinimized"],"Scratch Explorer window changed")
                                tool(action,{"target":query(current),**payload})
                            require(wait_until(lambda:child.name in exact(w)["Title"]), "Explorer child title not observed")
                            r["independent_child_window"]=True;r["result"]="PASS"
                        except Exception as exc:r["result"]="FAIL_OR_BLOCKED";r["error"]=str(exc)
                        finally:close_owned(w)

                    # Calculator: no existing user window; read UIA names/automation IDs only; do not guess input.
                    r={};report["apps"]["Calculator"]=r;w=None;app=None
                    try:
                        before=windows()
                        require(not any(proc_name(x["ProcessId"]) in ("calculatorapp.exe","calc.exe") or
                            x["Title"].casefold() in ("calculator","máy tính") for x in before),"Existing calculator session; skipped")
                        ids={x["Hwnd"] for x in before}
                        app=open_visible([str(Path(os.environ["WINDIR"])/"System32/calc.exe")])
                        w=select_new(ids,lambda x:proc_name(x["ProcessId"]) in ("calculatorapp.exe","calc.exe") or
                                     (proc_name(x["ProcessId"])=="applicationframehost.exe" and x["Title"].casefold() in ("calculator","máy tính")))
                        w=foreground(w);ob,controls=observe(w);r["inspect_status"]=status_of(ob);r["controls"]=len(controls)
                        # Read only visible buttons exposed by this provider; calculator results are document/text and omitted.
                        required_ids=["clearButton","num7Button","plusButton","num8Button","equalButton"]
                        selectors={}
                        for i in required_ids:
                            matches=[e for e in controls if e.get("automationId")==i and e.get("enabled")]
                            if len(matches)==1:selectors[i]=i
                        r["selectors_found"]=list(selectors)
                        if len(selectors)==len(required_ids):
                            for i in required_ids:
                                current=exact(w);require(current["IsForeground"] and not current["IsMinimized"],"Calculator not foreground")
                                tool("click_element",{"window":query(current),"element":selectors[i]})
                            r["invocations_dispatched"]=5
                            r["result"]="DISPATCHED_NOT_VALUE_VERIFIED"
                        else:
                            # Provider may expose only the frame. Safe fallback: numeric keys in the
                            # newly created calculator, then explicitly capture only its own window.
                            for key in ("esc","7","8"):
                                current=exact(w)
                                require(current["IsForeground"] and not current["IsMinimized"],"Calculator lost focus")
                                result=tool("key",{"target":query(current),"combo":key},ok=False)
                                r.setdefault("key_results",[]).append({"combo":key,"status":status_of(result),"error":result.get("ErrorCode",result.get("errorCode"))})
                                require(status_of(result)=="DISPATCHED","Calculator key rejected: "+str(result.get("ErrorCode",result.get("errorCode"))))
                            time.sleep(.3)
                            current=exact(w);require(current["IsForeground"] and not current["IsMinimized"],"Calculator lost focus before capture")
                            name="qa-calculator-"+nonce+".png"
                            shot=tool("screenshot",{"target":query(current),"outputPath":name,"maxWidth":640,"maxHeight":640})
                            meta=details_of(shot)
                            expect=Path(os.environ["LOCALAPPDATA"])/"FastDesktop"/"Screenshots"/name
                            require(Path(meta["path"]).resolve()==expect.resolve(),"Unexpected calculator capture path")
                            r["capture_leaf"]=name
                            r["capture_sha256"]=sha256_file(expect)
                            r["expected_display"]="78"
                            r["result"]="KEYS_DISPATCHED_VALUE_NEEDS_VISUAL_CHECK"
                    except Exception as exc:r["result"]="FAIL_OR_BLOCKED";r["error"]=str(exc)
                    finally:close_owned(w)
            finally:stop_owned(daemon)
        assert_pipe_absent(pipe);report["owned_daemon_stopped"]=True
    except Exception as exc:report["fatal_error"]=str(exc)
    finally:
        args.evidence.parent.mkdir(parents=True,exist_ok=True)
        with args.evidence.open("x",encoding="utf-8") as f:json.dump(report,f,indent=2,ensure_ascii=False)
        print(json.dumps(report,indent=2,ensure_ascii=True))
    return 0 if report.get("owned_daemon_stopped") else 1

if __name__=="__main__":
    raise SystemExit(main())

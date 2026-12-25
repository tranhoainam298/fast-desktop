"""Opt-in Word/Excel smoke. Uses new synthetic local documents, never personal files.
Requires installed Word/Excel and python-docx/openpyxl; no macros or external data.
"""
from __future__ import annotations
import argparse,json,os,subprocess,tempfile,time,uuid
from pathlib import Path
from docx import Document
from openpyxl import Workbook,load_workbook
from test_gesture_contracts import McpProcess, CREATE_NO_WINDOW, assert_pipe_absent, initialize_legacy, query_pipe_name, require, sha256_file
from test_gesture_gui import stop_owned
from test_manual_observe import call, status_of, details_of
from test_manual_desktop_apps import proc_name, close_owned, open_visible

def main():
    p=argparse.ArgumentParser(description=__doc__);p.add_argument("--ack-visible-demo",action="store_true")
    p.add_argument("--exe",type=Path,required=True);p.add_argument("--office-dir",type=Path,required=True)
    p.add_argument("--evidence",type=Path,required=True);a=p.parse_args()
    require(a.ack_visible_demo and not a.evidence.exists(),"Explicit new visible test and evidence path required")
    exe=a.exe.resolve(strict=True);office=a.office_dir.resolve(strict=True);pipe=query_pipe_name(exe);assert_pipe_absent(pipe)
    report={"scope":"two new synthetic office documents, no existing user session or external documents","binary_sha256":sha256_file(exe),"apps":{}}
    daemon=None;nonce=uuid.uuid4().hex[:12]
    try:
        with tempfile.TemporaryDirectory(prefix="fast-desktop-office-") as td:
            td=Path(td)
            word=td/("FastDesktopWord_"+nonce+".docx");doc=Document();doc.add_paragraph("OWNED QA DOC");doc.save(word)
            excel=td/("FastDesktopExcel_"+nonce+".xlsx");wb=Workbook();wb.active["A1"]=1;wb.save(excel);wb.close()
            try:
                daemon=subprocess.Popen([str(exe),"daemon"],stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,creationflags=CREATE_NO_WINDOW)
                with McpProcess(exe) as m:
                    initialize_legacy(m);seq=900
                    def tool(action,payload,ok=True):
                        nonlocal seq
                        seq+=1;d,_=call(m,seq,action,payload,allow_error=True)
                        if ok and isinstance(d,dict) and "Status" in d:
                            require(status_of(d) in ("DISPATCHED","VERIFIED"),action+": "+str(d.get("ErrorCode")))
                        return d
                    require(tool("status",{})["pid"]==daemon.pid,"Wrong daemon")
                    def wins():return tool("list_windows",{})
                    def exact(w):
                        matches=[x for x in wins() if x["Hwnd"]==w["Hwnd"] and x["ProcessId"]==w["ProcessId"]]
                        require(len(matches)==1,"Owned window vanished")
                        return matches[0]
                    for appname,appfile,source,steps,verify in [
                        ("Word","WINWORD.EXE",word,[("key",{"combo":"ctrl+a"}),("type",{"text":"Fast Desktop QA tiếng Việt "+nonce}),("key",{"combo":"ctrl+s"})],
                         lambda: "Fast Desktop QA tiếng Việt "+nonce in "\n".join(x.text for x in Document(word).paragraphs)),
                        ("Excel","EXCEL.EXE",excel,[("key",{"combo":"ctrl+home"}),("type",{"text":"9876"}),("key",{"combo":"enter"}),("key",{"combo":"ctrl+s"})],
                         lambda: excel_cell(excel)==9876)]:
                        r={};report["apps"][appname]=r;proc=None;w=None
                        try:
                            before=wins();require(not any(proc_name(x["ProcessId"])==appfile.lower() for x in before),"Existing personal app session; refused")
                            ids={x["Hwnd"] for x in before}
                            apppath=(office/appfile).resolve(strict=True)
                            proc=open_visible([str(apppath),str(source)])
                            end=time.monotonic()+20
                            while time.monotonic()<end:
                                matching=[x for x in wins() if x["Hwnd"] not in ids and source.stem in x["Title"] and proc_name(x["ProcessId"])==appfile.lower()]
                                if len(matching)==1:w=matching[0];break
                                time.sleep(.3)
                            require(w is not None,"Fresh scratch document window unavailable; no input")
                            f=tool("focus",{"query":w["Title"]},ok=False)
                            require(status_of(f)=="VERIFIED" and details_of(f)["hwnd"]==w["Hwnd"],"Focus not verified; no input")
                            ob=tool("inspect_window",{"window":w["Title"],"maxNodes":64,"maxDepth":5},ok=False)
                            r["inspect_status"]=status_of(ob);r["controls"]=len(details_of(ob).get("elements",[]))
                            for action,payload in steps:
                                c=exact(w);require(source.stem in c["Title"] and c["IsForeground"] and not c["IsMinimized"],"Exact scratch document no longer foreground")
                                tool(action,{"target":c["Title"],**payload})
                            end=time.monotonic()+8
                            while time.monotonic()<end:
                                try:
                                    if verify():break
                                except (OSError,ValueError,KeyError):pass
                                time.sleep(.25)
                            else:raise AssertionError("Saved scratch document did not independently match")
                            r["independent_document_match"]=True;r["result"]="PASS"
                        except Exception as exc:r["result"]="FAIL_OR_BLOCKED";r["error"]=str(exc)
                        finally:
                            close_owned(w)
                            if proc and proc.poll() is None:
                                try:proc.wait(timeout=8)
                                except subprocess.TimeoutExpired:
                                    if w and proc.pid==w["ProcessId"]:stop_owned(proc)
            finally:stop_owned(daemon)
        assert_pipe_absent(pipe);report["owned_daemon_stopped"]=True
    except Exception as exc:report["fatal_error"]=str(exc)
    finally:
        a.evidence.parent.mkdir(parents=True,exist_ok=True)
        with a.evidence.open("x",encoding="utf-8") as f:json.dump(report,f,indent=2,ensure_ascii=False)
        print(json.dumps(report,indent=2,ensure_ascii=True))
    return 0 if report.get("owned_daemon_stopped") else 1

def excel_cell(path):
    book=load_workbook(path,read_only=True)
    try:return book.active["A1"].value
    finally:book.close()

if __name__=="__main__":raise SystemExit(main())

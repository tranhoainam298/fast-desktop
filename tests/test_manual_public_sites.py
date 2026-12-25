"""Visible external-site smoke via standalone candidate, disposable Chrome profile.
Read-only visits; no account, forms, posts, likes, CAPTCHA or media playback.
"""
import argparse, ctypes, json, os, subprocess, tempfile, time, uuid
from pathlib import Path
from test_gesture_contracts import McpProcess, CREATE_NO_WINDOW, assert_pipe_absent, initialize_legacy, query_pipe_name, require, sha256_file
from test_gesture_gui import stop_owned
from test_manual_observe import call, status_of, details_of

PAGES=[('YouTube','https://www.youtube.com/results?search_query=League+of+Legends','youtube'),('Facebook','https://www.facebook.com/','facebook'),('TikTok','https://www.tiktok.com/','tiktok'),('GitHub','https://github.com/','github'),('Wikipedia','https://en.wikipedia.org/wiki/Computer','computer'),('Microsoft','https://www.microsoft.com/','microsoft')]

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--ack-visible-demo', action='store_true');p.add_argument('--exe',type=Path,required=True);p.add_argument('--chrome',type=Path,required=True);p.add_argument('--evidence',type=Path,required=True)
    a=p.parse_args();require(a.ack_visible_demo and not a.evidence.exists(),'explicit visible authorized fresh run required')
    exe=a.exe.resolve(strict=True);chrome=a.chrome.resolve(strict=True);pipe=query_pipe_name(exe);assert_pipe_absent(pipe)
    nonce=uuid.uuid4().hex[:10];report={'binary_sha256':sha256_file(exe),'scope':'new disposable public browser profile; native navigation and read-only gestures; no signed-in accounts; browser muted; no intentional playback','sites':{}}
    daemon=app=None;hwnd=None
    try:
        with tempfile.TemporaryDirectory(prefix='fast-desktop-web-public-') as td:
            try:
                daemon=subprocess.Popen([str(exe),'daemon'],stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,creationflags=CREATE_NO_WINDOW)
                si=subprocess.STARTUPINFO();si.dwFlags|=subprocess.STARTF_USESHOWWINDOW;si.wShowWindow=1
                title='FastDesktop Public QA '+nonce
                app=subprocess.Popen([str(chrome),'--user-data-dir='+str(Path(td)/'profile'),'--no-first-run','--no-default-browser-check','--disable-background-mode','--disable-extensions','--disable-sync','--mute-audio','--new-window','data:text/html,<title>'+title+'</title><h1>Owned public browser test</h1>'],stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,startupinfo=si)
                with McpProcess(exe) as mcp:
                    initialize_legacy(mcp);seq=100
                    def tool(action,args,ok=True):
                        nonlocal seq;seq+=1;data,_=call(mcp,seq,action,args,allow_error=not ok);return data
                    require(tool('status',{})['pid']==daemon.pid,'wrong daemon')
                    def owned():
                        rows=[w for w in tool('list_windows',{}) if w.get('ProcessId')==app.pid and (hwnd is None or w.get('Hwnd')==hwnd)]
                        require(len(rows)==1,'owned browser identity ambiguous or missing');return rows[0]
                    end=time.monotonic()+20
                    while time.monotonic()<end:
                        try:
                            w=owned()
                            if title in w['Title']:break
                        except AssertionError:pass
                        time.sleep(.25)
                    else:raise RuntimeError('owned Chrome landing not observed')
                    hwnd=w['Hwnd'];focus=tool('focus',{'query':w['Title']},False);require(status_of(focus)=='VERIFIED' and details_of(focus)['hwnd']==hwnd,'owned browser did not focus')
                    root=Path(os.environ['LOCALAPPDATA'])/'FastDesktop'/'Screenshots'
                    def exact_foreground():
                        w=owned();require(w['IsForeground'] and not w['IsMinimized'],'owned browser lost foreground');return w
                    def shot(label):
                        w=exact_foreground();leaf=f'qa-public-{nonce}-{label}.png';v=tool('screenshot',{'target':w['Title'],'outputPath':leaf,'maxWidth':1000,'maxHeight':750},False);require(status_of(v)=='VERIFIED' or status_of(v)=='DISPATCHED','capture rejected');dest=root/leaf;require(Path(details_of(v)['path']).resolve()==dest.resolve(),'capture path unexpected');return {'leaf':leaf,'sha256':sha256_file(dest)}
                    for label,url,keyword in PAGES:
                        row={};report['sites'][label]=row
                        try:
                            w=exact_foreground();v=tool('navigate',{'browser':w['Title'],'url':url,'verifyLoaded':True},False);row['navigate_status']=status_of(v);row['navigate_ms']=v.get('DurationMs');require(status_of(v)=='DISPATCHED','native navigate rejected')
                            end=time.monotonic()+16
                            while time.monotonic()<end:
                                w=exact_foreground()
                                if keyword.lower() in w['Title'].lower().removesuffix(' - google chrome'):break
                                time.sleep(.3)
                            else:raise RuntimeError('expected title not observed; site access may be blocked')
                            row['observed_title']=w['Title'];time.sleep(2)
                            w=exact_foreground();v=tool('inspect_window',{'window':w['Title'],'maxNodes':128,'maxDepth':8,'timeoutMs':1500},False);row['inspect_status']=status_of(v);row['controls']=len(details_of(v).get('elements',[]))
                            row['before']=shot(label.lower()+'-before')
                            w=exact_foreground();center=(w['Width']//2,w['Height']*2//3)
                            v=tool('scroll',{'target':w['Title'],'x':center[0],'y':center[1],'deltaY':-600},False);row['scroll_status']=status_of(v);row['scroll_ms']=v.get('DurationMs');time.sleep(1.3);row['after']=shot(label.lower()+'-after');row['screen_changed']=row['before']['sha256']!=row['after']['sha256'];row['result']='NAVIGATED_SCROLL_DISPATCHED_PENDING_VISUAL_QA' if status_of(v)=='DISPATCHED' else 'NAVIGATED_SCROLL_REJECTED'
                            # Return to top only on owned page, no buttons or forms.
                            w=exact_foreground();tool('key',{'target':w['Title'],'combo':'ctrl+home'},False);time.sleep(.7)
                        except Exception as e:row['result']='FAIL_OR_BLOCKED';row['error']=str(e)
            finally:
                if app is not None and app.poll() is None and hwnd:
                    u=ctypes.WinDLL('user32',use_last_error=True);pid=ctypes.c_uint();u.GetWindowThreadProcessId(ctypes.c_void_p(hwnd),ctypes.byref(pid))
                    if pid.value==app.pid:
                        u.PostMessageW(ctypes.c_void_p(hwnd),0x10,0,0)
                        try:app.wait(timeout=8)
                        except subprocess.TimeoutExpired:pass
                stop_owned(app);stop_owned(daemon)
        assert_pipe_absent(pipe);report['owned_processes_stopped']=True
    except Exception as e:report['fatal_error']=str(e)
    finally:
        with a.evidence.open('x',encoding='utf-8') as f:json.dump(report,f,indent=2)
        print(json.dumps(report,indent=2))
    return 0 if report.get('owned_processes_stopped') else 1
if __name__=='__main__':raise SystemExit(main())
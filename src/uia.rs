use std::{io::{Read,Write}, process::{Child,Command,Stdio}, sync::{Mutex,atomic::{AtomicBool,Ordering},mpsc}, thread,time::{Duration,Instant}};
use std::os::windows::process::CommandExt;
use serde_json::{Value,json};
use windows::{core::Interface, Win32::{
    Foundation::{HWND,RECT}, System::{Com::*,SystemInformation::GetSystemTime},
    UI::{Accessibility::*,WindowsAndMessaging::*}
}};
use crate::{common::{self,Context},native};

// Own every worker process until its exit is observed. If termination cannot be
// confirmed, retain the handle, permanently quarantine this daemon, and never
// dispatch another action. The main ActionRouter must consult this state.
static QUARANTINED:AtomicBool=AtomicBool::new(false);
static WORKER:Mutex<Option<Child>>=Mutex::new(None);
pub fn is_quarantined()->bool{QUARANTINED.load(Ordering::Acquire)}

fn finish_worker(slot:&mut Option<Child>)->bool {
    let Some(child)=slot.as_mut() else {return true};
    if matches!(child.try_wait(),Ok(Some(_))) {*slot=None;return true;}
    let _=child.kill();
    let end=Instant::now()+Duration::from_millis(500);
    loop {
        if matches!(child.try_wait(),Ok(Some(_))) {*slot=None;return true;}
        if Instant::now()>=end {QUARANTINED.store(true,Ordering::Release);return false;}
        thread::sleep(Duration::from_millis(5));
    }
}
fn unknown(action:&str,start:Instant)->Value {
    common::result(action,"UNKNOWN_OUTCOME",Some("UNKNOWN_OUTCOME"),"Worker outcome uncertain; inspect state before retry.",start.elapsed(),None)
}
fn observation_failure(action:&str,start:Instant)->Value {
    common::result(action,"FAILED",Some("OBSERVATION_UNAVAILABLE"),"UI Automation observation unavailable; no snapshot returned.",start.elapsed(),None)
}
fn worker_failure(action:&str,start:Instant,code:&str)->Value {
    common::result(action,"FAILED",Some(code),"UI Automation did not invoke the target element.",start.elapsed(),None)
}
fn caller_failure(action:&str,start:Instant,code:&str)->Value {
    common::result(action,"FAILED",Some(code),"Explicit authorized unique foreground target required.",start.elapsed(),None)
}
fn rect_for(hwnd:i64,pid:u32)->Option<RECT> {
    if hwnd==0||pid==0||!native::authorized(){return None}
    let h=HWND(hwnd as *mut _);
    unsafe {
        let mut actual=0;
        if !IsWindow(Some(h)).as_bool()||!IsWindowVisible(h).as_bool()||IsIconic(h).as_bool()||
            IsHungAppWindow(h).as_bool()||GetForegroundWindow()!=h||GetWindowThreadProcessId(h,Some(&mut actual))==0||actual!=pid{return None}
        let mut rect=RECT::default();
        if GetWindowRect(h,&mut rect).is_err()||rect.right<=rect.left||rect.bottom<=rect.top{return None;}
        Some(rect)
    }
}
fn same_rect(a:&RECT,b:&RECT)->bool{(a.left,a.top,a.right,a.bottom)==(b.left,b.top,b.right,b.bottom)}
fn rect_json(r:&RECT)->Value{json!({"x":r.left,"y":r.top,"width":i64::from(r.right)-i64::from(r.left),"height":i64::from(r.bottom)-i64::from(r.top)})}
fn now_utc()->String {
    let t=unsafe{GetSystemTime()};
    format!("{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:03}Z",t.wYear,t.wMonth,t.wDay,t.wHour,t.wMinute,t.wSecond,t.wMilliseconds)
}
pub fn execute(action:&str,args:&Value,ctx:&Context)->Value {
    let start=Instant::now();
    let inspect=action=="inspect_window";
    let q=common::str_arg(args,"window");
    let element=common::str_arg(args,"element");
    let ms=common::int_arg(args,"timeoutMs",1500);
    let max_nodes=common::int_arg(args,"maxNodes",24);
    let max_depth=common::int_arg(args,"maxDepth",3);
    if (!inspect&&action!="click_element")||q.trim().is_empty()||q.encode_utf16().count()>512||q.eq_ignore_ascii_case("fullscreen")||
       (!inspect&&(element.trim().is_empty()||element.encode_utf16().count()>512))||!(100..=1500).contains(&ms)||
       !(1..=128).contains(&max_nodes)||!(1..=8).contains(&max_depth) {
        return common::fail(action,"INVALID_ARGUMENT","Explicit window, selector and bounded limits required.")
    }
    if ctx.expired(){return common::timeout(action,false);}
    if is_quarantined(){return common::fail(action,"DESKTOP_QUARANTINED","Worker exit unconfirmed. Restart only after confirming exit.");}
    let Ok(mut slot)=WORKER.lock() else {QUARANTINED.store(true,Ordering::Release);return common::fail(action,"DESKTOP_QUARANTINED","Worker state unavailable.");};
    if is_quarantined()||slot.is_some(){return common::fail(action,"DESKTOP_QUARANTINED","Worker state unavailable.");}
    let Ok(w)=native::find_window(q,true) else{return caller_failure(action,start,"TARGET_NOT_FOREGROUND")};
    let Some(rect)=rect_for(w.hwnd,w.pid) else{return caller_failure(action,start,"TARGET_NOT_FOREGROUND")};
    if rect_json(&rect)!=json!({"x":w.x,"y":w.y,"width":w.width,"height":w.height}){return caller_failure(action,start,"TARGET_CHANGED")}
    let deadline=ctx.deadline.min(start+Duration::from_millis(ms as u64));
    let remaining=deadline.saturating_duration_since(Instant::now()).as_millis();
    if ctx.expired()||remaining==0{return common::timeout(action,false);}
    let Ok(exe)=std::env::current_exe() else{return worker_failure(action,start,"WORKER_ERROR")};
    let req=json!({"action":action,"hwnd":w.hwnd,"pid":w.pid,"bounds":rect_json(&rect),"element":element,"maxNodes":max_nodes,"maxDepth":max_depth,"timeoutMs":remaining.min(1500)});
    let Ok(child)=Command::new(exe).arg("uia-worker-server").stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::null()).creation_flags(0x08000000).spawn() else{return worker_failure(action,start,"WORKER_ERROR")};
    *slot=Some(child);
    let stdin=slot.as_mut().unwrap().stdin.take();
    let stdout=slot.as_mut().unwrap().stdout.take();
    let (tx,rx)=mpsc::sync_channel(1);
    let request=req.to_string();
    thread::spawn(move || {
        let out=(||->Option<Value>{
            let mut input=stdin?;
            let mut output=stdout?;
            input.write_all(request.as_bytes()).ok()?;
            drop(input);
            let mut bytes=Vec::new();
            output.by_ref().take((common::MAX_FRAME+1) as u64).read_to_end(&mut bytes).ok()?;
            if bytes.len()>common::MAX_FRAME{return None;}
            serde_json::from_slice(&bytes).ok()
        })();
        let _=tx.send(out);
    });
    let reply=loop {
        let left=deadline.saturating_duration_since(Instant::now());
        if ctx.expired()||left.is_zero(){break None;}
        match rx.recv_timeout(left.min(Duration::from_millis(10))) {
            Ok(v)=>break v,
            Err(mpsc::RecvTimeoutError::Timeout)=>{},
            Err(_)=>break None
        }
    };
    if !finish_worker(&mut slot){return if inspect{observation_failure(action,start)}else{unknown(action,start)};}
    let Some(reply)=reply else{return if inspect{observation_failure(action,start)}else{unknown(action,start)};};
    if inspect {
        if ctx.expired()||Instant::now()>=deadline||!rect_for(w.hwnd,w.pid).is_some_and(|r|same_rect(&r,&rect)){
            return caller_failure(action,start,"TARGET_CHANGED")
        }
        if reply["status"]=="VERIFIED"&&reply["details"]["hwnd"]==w.hwnd&&reply["details"]["processId"]==w.pid&&reply["details"]["bounds"]==rect_json(&rect){
            return common::result(action,"VERIFIED",None,"Bounded observation; not proof of clickability.",start.elapsed(),Some(reply["details"].clone()))
        }
        return observation_failure(action,start)
    }
    match reply["status"].as_str() {
        Some("DISPATCHED")=>common::result(action,"DISPATCHED",None,"UI Automation action dispatched.",start.elapsed(),None),
        Some("FAILED")=>worker_failure(action,start,reply["errorCode"].as_str().unwrap_or("WORKER_ERROR")),
        _=>unknown(action,start)
    }
}

struct ComGuard;
impl Drop for ComGuard {fn drop(&mut self){unsafe{CoUninitialize()}}}
fn init_com()->windows::core::Result<ComGuard>{
    unsafe{CoInitializeEx(None,COINIT_MULTITHREADED).ok()?;} Ok(ComGuard)
}
fn failed(code:&str)->Value{json!({"status":"FAILED","errorCode":code})}
fn unconfirmed()->Value{json!({"status":"UNKNOWN_OUTCOME","errorCode":"UNKNOWN_OUTCOME"})}
struct Scan<'a>{
    hwnd:i64,pid:u32,rect:RECT,deadline:Instant,root:&'a IUIAutomationElement,automation:&'a IUIAutomation,
    walker:IUIAutomationTreeWalker,visited:usize,cap:usize,depth_cap:usize,limited:bool,
    inspect:bool,selector:String,names:Vec<IUIAutomationElement>,ids:Vec<IUIAutomationElement>,nodes:Vec<Value>,
}
impl Scan<'_>{
    fn stable(&self)->bool{Instant::now()<self.deadline&&rect_for(self.hwnd,self.pid).is_some_and(|r|same_rect(&r,&self.rect))}
    fn check(&self)->Result<(),&'static str>{if self.stable(){Ok(())}else{Err("TARGET_CHANGED_OR_TIMEOUT")}}
    fn trust(&self,e:&IUIAutomationElement)->Result<bool,&'static str> {
        self.check()?;
        unsafe{Ok(e.CurrentProcessId().map_err(|_|"UIA_EXCEPTION")? as u32==self.pid&&!e.CurrentIsPassword().map_err(|_|"UIA_EXCEPTION")?.as_bool())}
    }
    fn bounds(&self,e:&IUIAutomationElement)->Result<Option<RECT>,&'static str>{
        self.check()?;
        let r=unsafe{e.CurrentBoundingRectangle()}.map_err(|_|"UIA_EXCEPTION")?;
        if r.right<=r.left||r.bottom<=r.top||r.left<self.rect.left||r.top<self.rect.top||r.right>self.rect.right||r.bottom>self.rect.bottom{return Ok(None)}
        if unsafe{e.CurrentIsOffscreen()}.map_err(|_|"UIA_EXCEPTION")?.as_bool(){return Ok(None)}
        Ok(Some(r))
    }
    fn relative(&self,e:&IUIAutomationElement,which:u8)->Result<Option<IUIAutomationElement>,&'static str>{
        self.check()?;
        let mut raw=std::ptr::null_mut();
        // Preserve HRESULT/null distinction: a successful null means no child, while a
        // provider failure is NOT an end-of-tree and may not establish uniqueness.
        unsafe {
            let v=self.walker.vtable();
            let f=match which {0=>v.GetFirstChildElement,1=>v.GetNextSiblingElement,_=>v.GetParentElement};
            f(self.walker.as_raw(),e.as_raw(),&mut raw).ok().map_err(|_|"UIA_EXCEPTION")?;
            Ok(if raw.is_null(){None}else{Some(IUIAutomationElement::from_raw(raw))})
        }
    }
    fn walk(&mut self,e:IUIAutomationElement,d:usize,parent:Option<usize>)->Result<(),&'static str>{
        self.check()?;
        if self.visited>=self.cap{self.limited=true;return Ok(())}
        self.visited+=1;
        if !self.trust(&e)? {return if d==0{Err("TARGET_UNAVAILABLE")}else{Ok(())};}
        let mut next_parent=parent;
        let ty=unsafe{e.CurrentControlType()}.map_err(|_|"UIA_EXCEPTION")?;
        if d>0 {
            let bounds=self.bounds(&e)?;
            let is_control=unsafe{e.CurrentIsControlElement()}.map_err(|_|"UIA_EXCEPTION")?.as_bool();
            let label=labelled(ty)&&is_control;
            // Only read selector-bearing interaction controls, never text, edit,
            // document, custom nodes or password/foreign subtrees.
            let (name,id)=if label&&(!self.inspect||bounds.is_some()) {
                unsafe {(e.CurrentName().map_err(|_|"UIA_EXCEPTION")?.to_string(),e.CurrentAutomationId().map_err(|_|"UIA_EXCEPTION")?.to_string())}
            } else {(String::new(),String::new())};
            if !self.inspect&&label {
                if equivalent(&name,&self.selector){self.names.push(e.clone());}
                if equivalent(&id,&self.selector){self.ids.push(e.clone());}
            }
            if self.inspect&&is_control {
                if let Some(r)=bounds {
                    let index=self.nodes.len()+1;
                    self.nodes.push(json!({"index":index,"parentIndex":parent,"depth":d,"controlType":type_name(ty),
                        "name":safe_label(&name),"automationId":safe_label(&id),
                        "enabled":unsafe{e.CurrentIsEnabled()}.map_err(|_|"UIA_EXCEPTION")?.as_bool(),
                        "keyboardFocusable":unsafe{e.CurrentIsKeyboardFocusable()}.map_err(|_|"UIA_EXCEPTION")?.as_bool(),
                        "hasKeyboardFocus":unsafe{e.CurrentHasKeyboardFocus()}.map_err(|_|"UIA_EXCEPTION")?.as_bool(),"bounds":rect_json(&r)}));
                    next_parent=Some(index);
                }
            }
        }
        let mut child=self.relative(&e,0)?;
        if d>=self.depth_cap {self.limited|=child.is_some();return Ok(())}
        while let Some(c)=child {
            if self.visited>=self.cap {self.limited=true;break}
            self.walk(c.clone(),d+1,next_parent)?;
            child=self.relative(&c,1)?;
        }
        Ok(())
    }
    fn eligible(&self,e:&IUIAutomationElement)->Result<bool,&'static str>{
        if !self.trust(e)?||self.bounds(e)?.is_none()||!unsafe{e.CurrentIsEnabled()}.map_err(|_|"UIA_EXCEPTION")?.as_bool(){return Ok(false)}
        // Revalidate ancestry and root identity before dispatch. A changed or
        // reparented provider cannot escape the explicit root.
        let mut current=Some(e.clone());
        for _ in 0..=128{
            let Some(node)=current else{return Ok(false)};
            if !self.trust(&node)?{return Ok(false);}
            if unsafe{self.automation.CompareElements(&node,self.root)}.map_err(|_|"UIA_EXCEPTION")?.as_bool(){return Ok(self.stable());}
            current=self.relative(&node,2)?;
        }
        Ok(false)
    }
}
fn equivalent(a:&str,b:&str)->bool{!a.is_empty()&&a.to_lowercase()==b.to_lowercase()}
fn safe_label(s:&str)->Option<&str>{if s.trim().is_empty()||s.encode_utf16().count()>256{None}else{Some(s)}}
fn labelled(t:UIA_CONTROLTYPE_ID)->bool{
    matches!(t.0,50000|50002|50003|50005|50007|50011|50013|50019|50024|50031)
}
fn type_name(t:UIA_CONTROLTYPE_ID)->String{
    let n=match t.0{50000=>"Button",50001=>"Calendar",50002=>"CheckBox",50003=>"ComboBox",50004=>"Edit",50005=>"Hyperlink",50006=>"Image",50007=>"ListItem",50008=>"List",50009=>"Menu",50010=>"MenuBar",50011=>"MenuItem",50012=>"ProgressBar",50013=>"RadioButton",50014=>"ScrollBar",50015=>"Slider",50016=>"Spinner",50017=>"StatusBar",50018=>"Tab",50019=>"TabItem",50020=>"Text",50021=>"ToolBar",50022=>"ToolTip",50023=>"Tree",50024=>"TreeItem",50025=>"Custom",50026=>"Group",50027=>"Thumb",50028=>"DataGrid",50029=>"DataItem",50030=>"Document",50031=>"SplitButton",50032=>"Window",50033=>"Pane",50034=>"Header",50035=>"HeaderItem",50036=>"Table",50037=>"TitleBar",50038=>"Separator",50039=>"SemanticZoom",50040=>"AppBar",_=>"Unknown"};
    format!("ControlType.{n}")
}
fn worker_request(v:&Value)->Result<Value,&'static str>{
    let started=Instant::now();
    let action=v["action"].as_str().ok_or("INVALID_WORKER_CONTEXT")?;
    let inspect=action=="inspect_window";
    if !inspect&&action!="click_element"{return Err("INVALID_WORKER_CONTEXT")}
    let hwnd=v["hwnd"].as_i64().ok_or("INVALID_WORKER_CONTEXT")?;
    let pid=v["pid"].as_u64().and_then(|n|u32::try_from(n).ok()).ok_or("INVALID_WORKER_CONTEXT")?;
    let timeout=v["timeoutMs"].as_u64().filter(|n|(1..=1500).contains(n)).ok_or("INVALID_WORKER_CONTEXT")?;
    let max_nodes=v["maxNodes"].as_u64().filter(|n|(1..=128).contains(n)).ok_or("INVALID_WORKER_CONTEXT")? as usize;
    let max_depth=v["maxDepth"].as_u64().filter(|n|(1..=8).contains(n)).ok_or("INVALID_WORKER_CONTEXT")? as usize;
    let selector=v["element"].as_str().ok_or("INVALID_WORKER_CONTEXT")?;
    if !inspect&&(selector.trim().is_empty()||selector.encode_utf16().count()>512){return Err("INVALID_WORKER_CONTEXT")}
    let rect=rect_for(hwnd,pid).ok_or("TARGET_UNAVAILABLE")?;
    if v["bounds"]!=rect_json(&rect){return Err("TARGET_CHANGED")}
    let _com=init_com().map_err(|_|"UIA_EXCEPTION")?;
    let automation:IUIAutomation=unsafe{CoCreateInstance(&CUIAutomation,None,CLSCTX_INPROC_SERVER)}.map_err(|_|"UIA_EXCEPTION")?;
    let root=unsafe{automation.ElementFromHandle(HWND(hwnd as *mut _))}.map_err(|_|"AUTOMATION_ELEMENT_NULL")?;
    let walker=unsafe{automation.RawViewWalker()}.map_err(|_|"UIA_EXCEPTION")?;
    let mut scan=Scan{hwnd,pid,rect,deadline:started+Duration::from_millis(timeout),root:&root,automation:&automation,walker,
        visited:0,cap:if inspect{max_nodes}else{4096},depth_cap:if inspect{max_depth}else{128},limited:false,inspect,selector:selector.to_string(),names:vec![],ids:vec![],nodes:vec![]};
    scan.walk(root.clone(),0,None)?;
    scan.check()?;
    if inspect{return Ok(json!({"status":"VERIFIED","details":{"hwnd":hwnd,"processId":pid,"observedAtUtc":now_utc(),"bounds":rect_json(&rect),
        "visitedNodes":scan.visited,"maxNodes":max_nodes,"maxDepth":max_depth,"mayBeTruncated":scan.limited,"elements":scan.nodes,
        "limitations":"Raw-tree visit cap counts all examined nodes including root. Same-process controls; no password subtree, editable values or document text. Provider-reported visibility only. Snapshot indices not durable; selectors may not be unique."}}))}
    if scan.limited{return Err("ELEMENT_SEARCH_LIMIT")}
    let matches=if scan.names.is_empty(){&scan.ids}else{&scan.names};
    if matches.len()!=1{return Err(if matches.is_empty(){"ELEMENT_NOT_FOUND"}else{"AMBIGUOUS_ELEMENT"})}
    let target=&matches[0];
    if !scan.eligible(target)?{return Err("ELEMENT_UNAVAILABLE")}
    // Toggle first for checkbox-like elements; never synthesize physical clicks.
    if let Ok(toggle)=unsafe{target.GetCurrentPatternAs::<IUIAutomationTogglePattern>(UIA_TogglePatternId)} {
        if !scan.eligible(target)?{return Err("TARGET_CHANGED")}
        return Ok(if unsafe{toggle.Toggle()}.is_ok(){json!({"status":"DISPATCHED","method":"TOGGLE"})}else{unconfirmed()})
    }
    if let Ok(invoke)=unsafe{target.GetCurrentPatternAs::<IUIAutomationInvokePattern>(UIA_InvokePatternId)} {
        if !scan.eligible(target)?{return Err("TARGET_CHANGED")}
        return Ok(if unsafe{invoke.Invoke()}.is_ok(){json!({"status":"DISPATCHED","method":"INVOKE"})}else{unconfirmed()})
    }
    Err("UNSUPPORTED_ELEMENT_PATTERN")
}
pub fn worker_main()->i32 {
    if !native::authorized(){return 1;}
    let mut bytes=Vec::new();
    if std::io::stdin().take((common::MAX_FRAME+1) as u64).read_to_end(&mut bytes).is_err()||bytes.len()>common::MAX_FRAME{return 1;}
    let Ok(v)=serde_json::from_slice::<Value>(&bytes)else{return 1};
    let result=worker_request(&v).unwrap_or_else(failed);
    if std::io::stdout().write_all(result.to_string().as_bytes()).is_err(){return 1;}
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]fn private_noninteractive_labels_omitted(){for t in [50004,50020,50025,50030]{assert!(!labelled(UIA_CONTROLTYPE_ID(t)));}}
    #[test]fn label_bounds(){assert_eq!(safe_label("  "),None);assert_eq!(safe_label(&"x".repeat(257)),None);assert_eq!(safe_label("Button"),Some("Button"));}
    #[test]fn malformed_worker_rejected_prior_to_native_access(){assert_eq!(worker_request(&json!({})).unwrap_err(),"INVALID_WORKER_CONTEXT");assert_eq!(worker_request(&json!({"action":"click"})).unwrap_err(),"INVALID_WORKER_CONTEXT");}
}

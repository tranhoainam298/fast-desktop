//! Authorized local-desktop input. No desktop switching, clipboard, or elevation.
use crate::common::{self, Context, result, str_arg, int_arg};
use serde_json::{Value, json};
use std::{ffi::c_void, mem::size_of, path::Path, thread, time::{Duration, Instant}};
use windows::{
    core::{BOOL, PWSTR},
    Win32::{
        Foundation::{HANDLE, HWND, LPARAM, POINT, RECT, CloseHandle},
        System::{StationsAndDesktops::*, RemoteDesktop::*, Threading::*},
        UI::{WindowsAndMessaging::*, Input::KeyboardAndMouse::*},
    },
};

#[derive(Clone, Debug)]
pub struct Window {
    pub hwnd: i64, pub pid: u32, pub x: i32, pub y: i32, pub width: i32, pub height: i32,
    pub foreground: bool, pub minimized: bool, pub title: String, pub class_name: String,
}
impl Window {
    fn handle(&self) -> HWND { HWND(self.hwnd as usize as *mut c_void) }
    fn json(&self) -> Value {
        json!({"Hwnd":self.hwnd,"ProcessId":self.pid,"Title":self.title,"ClassName":self.class_name,
               "X":self.x,"Y":self.y,"Width":self.width,"Height":self.height,
               "IsForeground":self.foreground,"IsMinimized":self.minimized})
    }
}
fn object_name(h: HANDLE) -> Option<String> {
    let mut b = [0u16; 256];
    unsafe { GetUserObjectInformationW(h, UOI_NAME, Some(b.as_mut_ptr().cast()), (b.len()*2) as _, None).ok()?; }
    Some(String::from_utf16_lossy(&b[..b.iter().position(|&c|c==0).unwrap_or(b.len())]))
}
pub fn authorized() -> bool {
    unsafe {
        let Ok(station)=GetProcessWindowStation() else{return false};
        let Ok(desktop)=GetThreadDesktop(GetCurrentThreadId()) else{return false};
        if !object_name(HANDLE(station.0)).is_some_and(|n|n.eq_ignore_ascii_case("WinSta0")) ||
           !object_name(HANDLE(desktop.0)).is_some_and(|n|n.eq_ignore_ascii_case("Default")) {return false}
        let mut session=0;
        if ProcessIdToSessionId(std::process::id(), &mut session).is_err() || session==0 {return false}
        let mut state=PWSTR::null(); let mut len=0;
        if WTSQuerySessionInformationW(None,session,WTSConnectState,&mut state,&mut len).is_err(){return false}
        let active=!state.0.is_null() && len>=4 && state.0.cast::<i32>().read_unaligned()==0;
        if !state.0.is_null(){WTSFreeMemory(state.0.cast())}
        if !active{return false}
        let Ok(input)=OpenInputDesktop(DESKTOP_CONTROL_FLAGS(0),false,DESKTOP_READOBJECTS) else{return false};
        let ok=object_name(HANDLE(input.0)).is_some_and(|n|n.eq_ignore_ascii_case("Default"));
        let _=CloseDesktop(input);
        ok
    }
}
pub fn screen_bounds()->(i32,i32,i32,i32) {
    unsafe {(GetSystemMetrics(SM_XVIRTUALSCREEN),GetSystemMetrics(SM_YVIRTUALSCREEN),
             GetSystemMetrics(SM_CXVIRTUALSCREEN),GetSystemMetrics(SM_CYVIRTUALSCREEN))}
}
fn pid(hwnd:HWND)->u32 {let mut n=0;unsafe {if GetWindowThreadProcessId(hwnd,Some(&mut n))==0{0}else{n}}}
fn geometry(hwnd:HWND)->Option<(i32,i32,i32,i32)> {
    let mut r=RECT::default();
    unsafe {GetWindowRect(hwnd,&mut r).ok()?;}
    let w=r.right.checked_sub(r.left)?;let h=r.bottom.checked_sub(r.top)?;
    (w>0 && h>0).then_some((r.left,r.top,w,h))
}
fn matches(w:&Window)->bool {unsafe {IsWindow(Some(w.handle())).as_bool() && IsWindowVisible(w.handle()).as_bool() && pid(w.handle())==w.pid && w.pid!=0}}
pub fn still_foreground(w:&Window)->bool {unsafe {matches(w) && GetForegroundWindow()==w.handle() && !IsIconic(w.handle()).as_bool()}}
fn window_geometry(w:&Window)->bool {geometry(w.handle())==Some((w.x,w.y,w.width,w.height))}
unsafe extern "system" fn enum_cb(hwnd:HWND,param:LPARAM)->BOOL {
    unsafe {
        if !IsWindow(Some(hwnd)).as_bool() || !IsWindowVisible(hwnd).as_bool(){return BOOL(1)}
        let mut title=[0u16;512]; let mut class=[0u16;256];
        let n=GetWindowTextW(hwnd,&mut title);if n<=0{return BOOL(1)}
        let cn=GetClassNameW(hwnd,&mut class);let p=pid(hwnd);
        if p==0 || cn<=0{return BOOL(1)}
        if let Some((x,y,width,height))=geometry(hwnd) {
            if width<=30 || height<=30{return BOOL(1)}
            let title=String::from_utf16_lossy(&title[..n as usize]);
            if title.trim().is_empty(){return BOOL(1)}
            let list=&mut *(param.0 as *mut Vec<Window>);
            list.push(Window{hwnd:hwnd.0 as usize as i64,pid:p,x,y,width,height,title,
                class_name:String::from_utf16_lossy(&class[..cn as usize]),
                foreground:GetForegroundWindow()==hwnd,minimized:IsIconic(hwnd).as_bool()});
        }
        BOOL(1)
    }
}
fn list_windows()->Result<Vec<Window>,String>{
    if !authorized(){return Err("DESKTOP_UNAVAILABLE".into())}
    let mut out=Vec::new();
    unsafe {
        let desk=GetThreadDesktop(GetCurrentThreadId()).map_err(|_|"DESKTOP_UNAVAILABLE")?;
        EnumDesktopWindows(Some(desk),Some(enum_cb),LPARAM((&mut out as *mut Vec<Window>) as isize))
            .map_err(|_|"DESKTOP_ENUMERATION_FAILED")?;
    }
    Ok(out)
}
fn parse_window_identity(query:&str)->Result<Option<(i64,u32)>,String>{
    let Some(id)=query.strip_prefix("hwnd:") else{return Ok(None)};
    let Some((h,p))=id.split_once(':') else{return Err("INVALID_TARGET".into())};
    if h.is_empty()||p.is_empty()||!h.bytes().all(|b|b.is_ascii_digit())||!p.bytes().all(|b|b.is_ascii_digit()) {return Err("INVALID_TARGET".into())}
    let h=h.parse::<i64>().map_err(|_|"INVALID_TARGET")?;
    let p=p.parse::<u32>().map_err(|_|"INVALID_TARGET")?;
    if h<=0||p==0{return Err("INVALID_TARGET".into())}
    Ok(Some((h,p)))
}
pub fn find_window(query:&str,exact:bool)->Result<Window,String> {
    if query.trim().is_empty(){return Err("INVALID_TARGET".into())}
    let query=query.to_lowercase();let identity=parse_window_identity(&query)?;let list=list_windows()?;
    if let Some((hwnd,pid))=identity {
        return list.into_iter().find(|w|w.hwnd==hwnd&&w.pid==pid).ok_or_else(||"TARGET_NOT_FOUND".into());
    }

    for kind in 0..if exact{2}else{3} {
        let mut found=list.iter().filter(|w| match kind {
            0=>w.title.to_lowercase()==query,1=>w.class_name.to_lowercase()==query,
            _=>w.title.to_lowercase().contains(&query)||w.class_name.to_lowercase().contains(&query)
        });
        if let Some(w)=found.next(){return if found.next().is_some(){Err("AMBIGUOUS_TARGET".into())}else{Ok(w.clone())}}
    }
    Err("TARGET_NOT_FOUND".into())
}
fn target(args:&Value)->Result<Window,String> {
    let w=if let Some(q)=args.get("target").and_then(Value::as_str){find_window(q,false)?}
    else {let hwnd=unsafe{GetForegroundWindow()};list_windows()?.into_iter().find(|w|w.handle()==hwnd).ok_or("TARGET_NOT_FOREGROUND")?};
    if still_foreground(&w){Ok(w)}else{Err("TARGET_NOT_FOREGROUND".into())}
}
fn guard(ctx:&Context)->Result<(),String>{
    if ctx.expired(){return Err("QUEUE_TIMEOUT".into())}
    if !authorized(){return Err("DESKTOP_UNAVAILABLE".into())}
    if ctx.expired(){return Err("QUEUE_TIMEOUT".into())}
    Ok(())
}
fn pause(ctx:&Context,d:Duration)->Result<(),String>{
    let end=Instant::now()+d;
    while Instant::now()<end {
        if ctx.expired(){return Err("QUEUE_TIMEOUT".into())}
        thread::sleep(end.saturating_duration_since(Instant::now()).min(Duration::from_millis(5)));
    }
    if ctx.expired(){Err("QUEUE_TIMEOUT".into())}else{Ok(())}
}
fn pressed(vk:i32)->bool{unsafe{(GetAsyncKeyState(vk) as u16)&0x8000!=0}}
fn modifiers()->bool{[0x10,0x11,0x12,0x5b,0x5c,0xa0,0xa1,0xa2,0xa3,0xa4,0xa5].into_iter().any(pressed)}
fn mouse_pressed()->bool{[1,2,4,5,6].into_iter().any(pressed)}
fn dispatch(inputs:&[INPUT])->usize{unsafe{SendInput(inputs,size_of::<INPUT>() as i32) as usize}}
fn key_input(vk:u16,up:bool,unicode:bool)->INPUT{
    let scan=if unicode{vk}else{(unsafe{MapVirtualKeyW(vk as u32,MAPVK_VK_TO_VSC)}) as u16};
    let mut flags=if up{KEYEVENTF_KEYUP}else{KEYBD_EVENT_FLAGS(0)};
    if unicode {flags|=KEYEVENTF_UNICODE}
    else {if scan!=0{flags|=KEYEVENTF_SCANCODE}
        if matches!(vk,0x21..=0x28|0x2d|0x2e|0x5b|0x5c){flags|=KEYEVENTF_EXTENDEDKEY}}
    INPUT{r#type:INPUT_KEYBOARD,Anonymous:INPUT_0{ki:KEYBDINPUT{wVk:VIRTUAL_KEY(if unicode||scan!=0{0}else{vk}),
        wScan:scan,dwFlags:flags,time:0,dwExtraInfo:0}}}
}
fn send_keys(keys:&[u16],unicode:bool,ctx:&Context)->Result<(),(String,bool)>{
    let mut inputs=Vec::with_capacity(keys.len()*2);
    inputs.extend(keys.iter().map(|&k|key_input(k,false,unicode)));
    inputs.extend(keys.iter().rev().map(|&k|key_input(k,true,unicode)));
    if ctx.expired(){return Err(("QUEUE_TIMEOUT".into(),false))}
    let n=dispatch(&inputs);
    if n!=inputs.len(){
        let held=n.min(keys.len()).saturating_sub(n.saturating_sub(keys.len()));
        if held>0 {let release=keys[..held].iter().rev().map(|&k|key_input(k,true,unicode)).collect::<Vec<_>>();let _=dispatch(&release);}
        return Err(("SENDINPUT_FAILED".into(),n>0))
    }
    Ok(())
}
fn error(action:&str,e:&str,changed:bool,start:Instant)->Value{
    let (status,code,msg)=if changed{("UNKNOWN_OUTCOME","UNKNOWN_OUTCOME","Action may have partially completed; inspect state before retrying.")}
        else if e=="QUEUE_TIMEOUT"{("NOT_EXECUTED",e,"Request expired before input.")}
        else{("FAILED",e,"Target or input rejected before dispatch.")};
    result(action,status,Some(code),msg,start.elapsed(),None)
}
fn keyboard_guard(w:&Window,ctx:&Context)->Result<(),String>{
    guard(ctx)?;
    if !still_foreground(w){return Err("TARGET_CHANGED".into())}
    if modifiers(){return Err("MODIFIER_ALREADY_PRESSED".into())}
    if ctx.expired(){return Err("QUEUE_TIMEOUT".into())}
    Ok(())
}
fn parse_vk(s:&str)->Option<u16>{
    let s=s.trim().to_ascii_lowercase();
    Some(match s.as_str(){
        "ctrl"|"control"=>0x11,"alt"=>0x12,"shift"=>0x10,"win"|"windows"=>0x5b,
        "enter"|"return"=>0x0d,"esc"|"escape"=>0x1b,"tab"=>0x09,
        "backspace"=>0x08,"delete"|"del"=>0x2e,"space"=>0x20,
        "up"=>0x26,"down"=>0x28,"left"=>0x25,"right"=>0x27,"home"=>0x24,"end"=>0x23,
        "pageup"=>0x21,"pagedown"=>0x22,
        _ if s.len()==1&&s.as_bytes()[0].is_ascii_alphanumeric()=>s.as_bytes()[0].to_ascii_uppercase() as u16,
        _ if s.starts_with('f')=>{let n:u16=s[1..].parse().ok()?;if !(1..=12).contains(&n){return None}0x6f+n},
        _=>return None
    })
}
fn key_core(w:&Window,keys:&[u16],ctx:&Context)->Result<(),(String,bool)>{
    keyboard_guard(w,ctx).map_err(|e|(e,false))?;
    if keys.iter().any(|&k|pressed(k as i32)){return Err(("KEY_ALREADY_PRESSED".into(),false))}
    if ctx.expired(){return Err(("QUEUE_TIMEOUT".into(),false))}
    send_keys(keys,false,ctx)?;
    if process_basename(w).as_deref()==Some("notepad") {pause(ctx,Duration::from_millis(35)).map_err(|e|(e,true))} else {Ok(())}
}
fn type_core(w:&Window,text:&str,ctx:&Context)->Result<usize,(String,bool)>{
    if text.encode_utf16().count()>4096{return Err(("INVALID_ARGUMENT".into(),false))}
    let mut count=0;
    let interval=if process_basename(w).as_deref()==Some("notepad"){12}else{2};
    for c in text.chars(){
        keyboard_guard(w,ctx).map_err(|e|(e,count>0))?;
        let mut units=[0u16;2];let keys=c.encode_utf16(&mut units);
        send_keys(keys,true,ctx).map_err(|(e,partial)|(e,partial||count>0))?;
        count+=keys.len();
        // Modern Notepad drops/duplicates faster Unicode events; retain a measured conservative cadence there.
        if let Err(e)=pause(ctx,Duration::from_millis(interval)){return Err((e,count>0))}
    }
    Ok(count)
}
fn focus_core(w:&Window,ctx:&Context,start:Instant)->Value{
    let mut changed=false;
    let perform=|| unsafe {IsHungAppWindow(w.handle()).as_bool() };
    if let Err(e)=guard(ctx){return error("focus",&e,false,start)}
    if !matches(w)||perform(){return error("focus","TARGET_UNAVAILABLE",false,start)}
    if unsafe{IsIconic(w.handle()).as_bool()} {
        changed=unsafe{ShowWindowAsync(w.handle(),SW_RESTORE).as_bool()};
        let end=Instant::now()+Duration::from_millis(250);
        while changed&&Instant::now()<end&&unsafe{IsIconic(w.handle()).as_bool()} {
            if let Err(e)=guard(ctx).and_then(|_|pause(ctx,Duration::from_millis(15))){return error("focus",&e,changed,start)}
            if !matches(w){break}
        }
        if !matches(w)||unsafe{IsIconic(w.handle()).as_bool()} {
            return result("focus",if changed{"UNKNOWN_OUTCOME"}else{"FAILED"},
                Some(if changed{"UNKNOWN_OUTCOME"}else{"TARGET_RESTORE_INCOMPLETE"}),"Restore not confirmed; activate the exact window manually.",
                start.elapsed(),Some(json!({"hwnd":w.hwnd,"isForeground":false,"requiresUserActivation":true})));
        }
    }
    if !still_foreground(w) {
        if let Err(e)=guard(ctx){return error("focus",&e,changed,start)}
        if !matches(w){return error("focus","TARGET_CHANGED",changed,start)}
        changed|=unsafe{SetForegroundWindow(w.handle()).as_bool()};
    }
    let end=Instant::now()+Duration::from_millis(300);
    while Instant::now()<end&&!still_foreground(w){
        if let Err(e)=guard(ctx).and_then(|_|pause(ctx,Duration::from_millis(15))){return error("focus",&e,changed,start)}
    }
    if let Err(e)=guard(ctx){return error("focus",&e,changed,start)}
    if still_foreground(w){result("focus","VERIFIED",None,"Exact foreground verified.",start.elapsed(),Some(json!({"hwnd":w.hwnd,"isForeground":true})))}
    else{result("focus",if changed{"UNKNOWN_OUTCOME"}else{"FAILED"},Some(if changed{"UNKNOWN_OUTCOME"}else{"FOREGROUND_LOCK_PREVENTED"}),
        "Foreground not confirmed. Activate the intended window manually.",start.elapsed(),Some(json!({"hwnd":w.hwnd,"isForeground":false,"requiresUserActivation":true})))}
}
fn within((x,y,w,h):(i32,i32,i32,i32),p:(i32,i32))->bool {
    w>0&&h>0&&p.0>=x&&p.1>=y&&(p.0 as i64)<x as i64+w as i64&&(p.1 as i64)<y as i64+h as i64
}
fn point_guard(w:&Window,p:(i32,i32),ctx:&Context,bounds:(i32,i32,i32,i32))->Result<(),String>{
    guard(ctx)?;
    if !still_foreground(w)||!window_geometry(w)||screen_bounds()!=bounds{return Err("TARGET_CHANGED".into())}
    if !within(bounds,p)||!within((w.x,w.y,w.width,w.height),p){return Err("COORDINATES_OUT_OF_BOUNDS".into())}
    if unsafe{GetAncestor(WindowFromPoint(POINT{x:p.0,y:p.1}),GA_ROOT)}!=w.handle(){return Err("TARGET_OCCLUDED".into())}
    if modifiers(){return Err("MODIFIER_ALREADY_PRESSED".into())}
    if ctx.expired(){return Err("QUEUE_TIMEOUT".into())}
    Ok(())
}
fn position(w:&Window,x:i32,y:i32,relative:bool)->Result<(i32,i32),String>{
    if !relative{return Ok((x,y))}
    if !within((0,0,w.width,w.height),(x,y)){return Err("COORDINATES_OUT_OF_BOUNDS".into())}
    Ok((w.x.checked_add(x).ok_or("COORDINATES_OUT_OF_BOUNDS")?,w.y.checked_add(y).ok_or("COORDINATES_OUT_OF_BOUNDS")?))
}
fn mouse_event(p:(i32,i32),flags:MOUSE_EVENT_FLAGS,data:u32,b:(i32,i32,i32,i32))->INPUT{
    let dx=((p.0 as i64-b.0 as i64) as f64*65535.0/(b.2-1) as f64).round() as i32;
    let dy=((p.1 as i64-b.1 as i64) as f64*65535.0/(b.3-1) as f64).round() as i32;
    INPUT{r#type:INPUT_MOUSE,Anonymous:INPUT_0{mi:MOUSEINPUT{dx,dy,mouseData:data,
       dwFlags:flags|MOUSEEVENTF_MOVE|MOUSEEVENTF_MOVE_NOCOALESCE|MOUSEEVENTF_ABSOLUTE|MOUSEEVENTF_VIRTUALDESK,time:0,dwExtraInfo:0}}}
}
fn prepare_pointer(w:&Window,p:(i32,i32),ctx:&Context,b:(i32,i32,i32,i32))->Result<(),String>{
    point_guard(w,p,ctx,b)?;
    if mouse_pressed(){return Err("POINTER_ALREADY_PRESSED".into())}
    // Move independently before pressing; GUI frameworks can coalesce a combined move+down.
    if dispatch(&[mouse_event(p,MOUSE_EVENT_FLAGS(0),0,b)])!=1{return Err("SENDINPUT_FAILED".into())}
    pause(ctx,Duration::from_millis(12))?;
    point_guard(w,p,ctx,b)?;
    let mut observed=POINT::default();
    if unsafe{GetCursorPos(&mut observed)}.is_err() || observed.x.abs_diff(p.0)>1 || observed.y.abs_diff(p.1)>1{return Err("POINTER_MOVED".into())}
    if mouse_pressed(){return Err("POINTER_ALREADY_PRESSED".into())}
    Ok(())
}
fn release_mouse(up:MOUSE_EVENT_FLAGS)->bool{
    let event=INPUT{r#type:INPUT_MOUSE,Anonymous:INPUT_0{mi:MOUSEINPUT{dwFlags:up,..Default::default()}}};
    dispatch(&[event])==1
}
fn button(name:&str)->Option<(MOUSE_EVENT_FLAGS,MOUSE_EVENT_FLAGS)>{
    match name{"left"=>Some((MOUSEEVENTF_LEFTDOWN,MOUSEEVENTF_LEFTUP)),"right"=>Some((MOUSEEVENTF_RIGHTDOWN,MOUSEEVENTF_RIGHTUP)),
        "middle"=>Some((MOUSEEVENTF_MIDDLEDOWN,MOUSEEVENTF_MIDDLEUP)),_=>None}
}
fn pointer_action(action:&str,args:&Value,ctx:&Context,start:Instant)->Value{
    let w=match target(args){Ok(w)=>w,Err(e)=>return error(action,&e,false,start)};
    let b=screen_bounds();if b.2<2||b.3<2{return error(action,"DESKTOP_UNAVAILABLE",false,start)}
    let rel=args.get("target").is_some()&&action!="click";
    let name=args.get("button").and_then(Value::as_str).unwrap_or("left");
    let Some((down,up))=button(name) else{return error(action,"INVALID_ARGUMENT",false,start)};
    let getp=|x,y|position(&w,x,y,rel);
    if action=="click"||action=="scroll"{
        let p=match getp(int_arg(args,"x",0),int_arg(args,"y",0)){Ok(p)=>p,Err(e)=>return error(action,&e,false,start)};
        let mut changed=false;let count=int_arg(args,"count",1);let dy=int_arg(args,"deltaY",0);let dx=int_arg(args,"deltaX",0);
        if action=="click"&&!(1..=10).contains(&count)||action=="scroll"&&(dy.unsigned_abs()>12000||dx.unsigned_abs()>12000||dy==0&&dx==0){
            return error(action,"INVALID_ARGUMENT",false,start)
        }
        if action=="click" {
            for i in 0..count {
                if let Err(e)=prepare_pointer(&w,p,ctx,b){return error(action,&e,changed,start)}
                if ctx.expired(){return error(action,"QUEUE_TIMEOUT",changed,start)}
                let n=dispatch(&[mouse_event(p,down,0,b),mouse_event(p,up,0,b)]);
                if n==1{let _=release_mouse(up);}
                if n!=2{return error(action,"SENDINPUT_FAILED",changed||n>0,start)}
                changed=true;
                if i<count-1{if let Err(e)=pause(ctx,Duration::from_millis(20)){return error(action,&e,changed,start)}}
            }
        } else {
            for (delta,flag) in [(dy,MOUSEEVENTF_WHEEL),(dx,MOUSEEVENTF_HWHEEL)] {
                if delta==0{continue}
                if let Err(e)=point_guard(&w,p,ctx,b){return error(action,&e,changed,start)}
                if mouse_pressed(){return error(action,"POINTER_ALREADY_PRESSED",changed,start)}
                if dispatch(&[mouse_event(p,flag,delta as u32,b)])!=1{return error(action,"SENDINPUT_FAILED",changed,start)}
                changed=true;
            }
        }
        return result(action,"DISPATCHED",None,"Pointer action dispatched.",start.elapsed(),Some(json!({"x":p.0,"y":p.1,"targetHwnd":w.hwnd})));
    }
    let duration=int_arg(args,"durationMs",300);
    if !(80..=2000).contains(&duration){return error(action,"INVALID_ARGUMENT",false,start)}
    if ctx.remaining()<Duration::from_millis(duration as u64){return error(action,"QUEUE_TIMEOUT",false,start)}
    let (sx,sy,ex,ey)=if action=="swipe" {
        let d=args.get("distance").and_then(Value::as_f64).unwrap_or(0.5);
        if !d.is_finite()||!(0.1..=0.8).contains(&d){return error(action,"INVALID_ARGUMENT",false,start)}
        let (x,y)=(w.width/2,w.height/2);let dx=(w.width as f64*d/2.0) as i32;let dy=(w.height as f64*d/2.0) as i32;
        match str_arg(args,"direction"){"left"=>(x+dx,y,x-dx,y),"right"=>(x-dx,y,x+dx,y),
            "up"=>(x,y+dy,x,y-dy),"down"=>(x,y-dy,x,y+dy),_=>return error(action,"INVALID_ARGUMENT",false,start)}
    }else{(int_arg(args,"fromX",0),int_arg(args,"fromY",0),int_arg(args,"toX",0),int_arg(args,"toY",0))};
    let a=match getp(sx,sy){Ok(p)=>p,Err(e)=>return error(action,&e,false,start)};
    let z=match getp(ex,ey){Ok(p)=>p,Err(e)=>return error(action,&e,false,start)};
    if let Err(e)=point_guard(&w,z,ctx,b).and_then(|_|point_guard(&w,a,ctx,b)){return error(action,&e,false,start)}
    if let Err(e)=prepare_pointer(&w,a,ctx,b){return error(action,&e,false,start)}
    if ctx.expired(){return error(action,"QUEUE_TIMEOUT",false,start)}
    if dispatch(&[mouse_event(a,down,0,b)])!=1{return error(action,"SENDINPUT_FAILED",false,start)}
    if let Err(e)=pause(ctx,Duration::from_millis(8)){let _=release_mouse(up);return error(action,&e,true,start)}
    let motion=Instant::now();let frames=(duration/8).max(2);
    let mut failure=None;
    for i in 1..=frames {
        let p=((a.0 as f64+(z.0 as f64-a.0 as f64)*i as f64/frames as f64).round() as i32,
               (a.1 as f64+(z.1 as f64-a.1 as f64)*i as f64/frames as f64).round() as i32);
        let wait=Duration::from_millis((duration*i/frames) as u64).saturating_sub(motion.elapsed());
        if let Err(e)=pause(ctx,wait).and_then(|_|point_guard(&w,p,ctx,b)){failure=Some(e);break}
        if dispatch(&[mouse_event(p,MOUSE_EVENT_FLAGS(0),0,b)])!=1{failure=Some("SENDINPUT_FAILED".into());break}
    }
    if failure.is_none(){if let Err(e)=pause(ctx,Duration::from_millis(8)){failure=Some(e)}}
    if !release_mouse(up){return error(action,"RELEASE_FAILED",true,start)}
    if let Some(e)=failure{return error(action,&e,true,start)}
    result(action,"DISPATCHED",None,"Pointer gesture dispatched.",start.elapsed(),Some(json!({"targetHwnd":w.hwnd,"durationMs":duration})))
}
fn process_basename(w:&Window)->Option<String>{
    unsafe {
        let Ok(h)=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,false,w.pid) else{return None};
        let mut b=[0u16;1024];let mut n=b.len() as u32;
        let ok=QueryFullProcessImageNameW(h,PROCESS_NAME_WIN32,PWSTR(b.as_mut_ptr()),&mut n).is_ok();let _=CloseHandle(h);
        if !ok || n as usize>b.len(){return None}
        let path=String::from_utf16_lossy(&b[..n as usize]);
        Path::new(&path).file_stem().and_then(|p|p.to_str()).map(str::to_ascii_lowercase)
    }
}
fn browser_process(w:&Window)->bool{
    process_basename(w).is_some_and(|n|matches!(n.as_str(),"chrome"|"msedge"|"firefox"|"brave"|"opera"|"vivaldi"|"chromium"|"waterfox"|"floorp"|"zen"|"arc"|"thorium"))
}
pub fn execute(action:&str,args:&Value,ctx:&Context)->Value{
    let start=Instant::now();
    if ctx.expired(){return common::timeout(action,false)}
    if action=="status"{
        let (x,y,width,height)=screen_bounds();
        return json!({"version":common::VERSION,"pid":std::process::id(),"desktop":{"X":x,"Y":y,"Width":width,"Height":height},"capabilities":common::CAPABILITIES})
    }
    if let Err(e)=guard(ctx){return error(action,&e,false,start)}
    match action {
        "list_windows"=>match list_windows(){Ok(w)=>json!(w.iter().map(Window::json).collect::<Vec<_>>()),Err(e)=>error(action,&e,false,start)},
        "focus"=>match find_window(args.get("query").and_then(Value::as_str).unwrap_or(str_arg(args,"target")),false){
            Ok(w)=>focus_core(&w,ctx,start),Err(e)=>error(action,&e,false,start)},
        "key"|"type"=>{
            let w=match target(args){Ok(w)=>w,Err(e)=>return error(action,&e,false,start)};
            if action=="key"{
                let keys=match str_arg(args,"combo").split('+').map(parse_vk).collect::<Option<Vec<_>>>(){Some(k)=>k,None=>return error(action,"INVALID_ARGUMENT",false,start)};
                if keys.is_empty()||keys.len()>8||keys.iter().enumerate().any(|(i,k)|keys[..i].contains(k)){return error(action,"INVALID_ARGUMENT",false,start)}
                match key_core(&w,&keys,ctx){Ok(())=>result(action,"DISPATCHED",None,"Key combo dispatched.",start.elapsed(),None),Err((e,c))=>error(action,&e,c,start)}
            }else{match type_core(&w,str_arg(args,"text"),ctx){Ok(n)=>result(action,"DISPATCHED",None,"Text dispatched.",start.elapsed(),Some(json!({"length":n,"totalEvents":2*n}))),Err((e,c))=>error(action,&e,c,start)}}
        }
        "click"|"drag"|"scroll"|"swipe"=>pointer_action(action,args,ctx,start),
        "navigate"=>{
            let raw=str_arg(args,"url");
            if raw.len()>4096||raw.chars().any(char::is_control){return error(action,"INVALID_URL_SCHEME",false,start)}
            let Ok(url)=url::Url::parse(raw) else{return error(action,"INVALID_URL_SCHEME",false,start)};
            if !matches!(url.scheme(),"http"|"https")||!url.username().is_empty()||url.password().is_some()||url.as_str().len()>4096{
                return error(action,"INVALID_URL_SCHEME",false,start)}
            let w=match find_window(args.get("browser").and_then(Value::as_str).unwrap_or("Chrome"),false){Ok(w)=>w,Err(e)=>return error(action,&e,false,start)};
            if !browser_process(&w){return error(action,"UNSUPPORTED_BROWSER",false,start)}
            let f=focus_core(&w,ctx,start);
            if common::status(&f)!=Some("VERIFIED"){return result(action,common::status(&f).unwrap_or("UNKNOWN_OUTCOME"),common::code(&f),"Browser focus not confirmed.",start.elapsed(),f.get("Details").cloned())}
            if let Err((e,c))=key_core(&w,&[0x11,0x4c],ctx){return error(action,&e,c,start)}
            if let Err(e)=pause(ctx,Duration::from_millis(60)){return error(action,&e,true,start)}
            if let Err((e,_))=type_core(&w,url.as_str(),ctx){return error(action,&e,true,start)}
            if let Err((e,_))=key_core(&w,&[0x0d],ctx){return error(action,&e,true,start)}
            result(action,"DISPATCHED",None,"Navigation dispatched; page load not verified.",start.elapsed(),Some(json!({"verificationStatus":"NOT_VERIFIED"})))
        }
        _=>error(action,"UNKNOWN_ACTION",false,start),
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test] fn key_parser(){assert_eq!(parse_vk("CTRL"),Some(0x11));assert_eq!(parse_vk("F12"),Some(0x7b));assert_eq!(parse_vk("F13"),None);assert_eq!(parse_vk("A"),Some(0x41));assert_eq!(parse_vk("!"),None);}
    #[test] fn strict_window_identity(){assert_eq!(parse_window_identity("hwnd:32777:123").unwrap(),Some((32777,123)));assert_eq!(parse_window_identity("Calculator").unwrap(),None);for s in ["hwnd:","hwnd:0:1","hwnd:5:0","hwnd:+5:1","hwnd:5:1:2","hwnd:9223372036854775808:1","hwnd:1:4294967296"]{assert!(parse_window_identity(s).is_err())}}
    #[test] fn coordinate_exclusive(){assert!(within((-100,-20,200,40),(-100,-20)));assert!(!within((-100,-20,200,40),(100,0)));assert!(!within((i32::MAX,0,1,1),(0,0)));}
    #[test] fn utf16_pair_flags(){let e=key_input(0xd83d,false,true);let u=unsafe{e.Anonymous.ki};assert_eq!(u.wScan,0xd83d);assert_eq!(u.wVk.0,0);assert_eq!(u.dwFlags,KEYEVENTF_UNICODE);}
}

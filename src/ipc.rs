use crate::common::{Context, MAX_FRAME};
use crossbeam_channel::{bounded, Receiver, Sender, TrySendError};
use serde_json::{json, Value};
use std::{
    mem::{size_of, MaybeUninit},
    panic::{catch_unwind, AssertUnwindSafe},
    sync::{Arc, atomic::{AtomicBool, AtomicU8, AtomicU64, Ordering}},
    thread,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
use windows::{
    core::{PCWSTR, PWSTR},
    Win32::{
        Foundation::*,
        Security::{
            Authorization::{ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1},
            GetTokenInformation, IsValidSid, PSID, PSECURITY_DESCRIPTOR, SECURITY_ATTRIBUTES,
            TOKEN_ELEVATION, TOKEN_ELEVATION_TYPE, TOKEN_INFORMATION_CLASS, TOKEN_MANDATORY_LABEL,
            TOKEN_QUERY, TOKEN_USER, TokenElevation, TokenElevationType, TokenIntegrityLevel, TokenSessionId, TokenUser,
        },
        Storage::FileSystem::{CreateFileW, ReadFile, WriteFile, FILE_FLAG_OVERLAPPED, FILE_FLAG_FIRST_PIPE_INSTANCE,
            FILE_SHARE_NONE, OPEN_EXISTING, PIPE_ACCESS_DUPLEX, SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT},
        System::{
            IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED},
            Pipes::*,
            Threading::{CreateEventW, CreateMutexW, GetCurrentProcess, GetCurrentProcessId, OpenProcess,
                OpenProcessToken, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE, ReleaseMutex, WaitForSingleObject},
        },
    },
};

const CONNECT_TIMEOUT: Duration = Duration::from_millis(1000);
const IO_TIMEOUT: Duration = Duration::from_millis(5000);
const MIN_TIMEOUT_MS: u64 = 50;
const MAX_TIMEOUT_MS: u64 = 60_000;
const DEFAULT_TIMEOUT_MS: u64 = 8000;
const MAX_CLIENTS: usize = 16;
const QUEUE_CAPACITY: usize = 100;
const POLL: Duration = Duration::from_millis(10);

type ResultStr<T> = Result<T, String>;
type Dispatch = fn(&str, &Value, &Context) -> Value;

fn error(code: &str, message: &str) -> Value {
    json!({"status":"FAILED","errorCode":code,"error":code,"message":message})
}
fn expired_before() -> Value {
    error("TIMEOUT_BEFORE_START", "The queued request expired before dispatch; no action was started.")
}
fn uncertain() -> Value {
    error("UNKNOWN_OUTCOME", "The request may have executed or may still be running; observe state before continuing. No automatic retry.")
}
fn unavailable() -> Value {
    error("DAEMON_UNAVAILABLE", "No authorized daemon connection was established in the current Windows session.")
}
fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(Some(0)).collect()
}
fn is_win(e: &windows::core::Error, code: WIN32_ERROR) -> bool {
    e.code().0 as u32 == 0x80070000 | code.0
}
fn is_cancelled(flag: &AtomicBool, deadline: Instant) -> bool {
    flag.load(Ordering::Acquire) || Instant::now() >= deadline
}

// Windows kernel object handles can be transferred to our worker thread; each
// handle is owned once. No borrowed handle is closed, shared, or impersonated.
struct Owned(HANDLE);
unsafe impl Send for Owned {}
impl Owned {
    fn new(h: HANDLE) -> ResultStr<Self> {
        if h.is_invalid() { Err("Invalid Windows handle".into()) } else { Ok(Self(h)) }
    }
    fn raw(&self) -> HANDLE { self.0 }
}
impl Drop for Owned {
    fn drop(&mut self) { unsafe { let _ = CloseHandle(self.0); } }
}

struct LocalMemory(*mut core::ffi::c_void);
impl Drop for LocalMemory {
    fn drop(&mut self) { if !self.0.is_null() { unsafe { let _ = LocalFree(Some(HLOCAL(self.0))); } } }
}

#[derive(Clone, Debug, PartialEq, Eq)]
struct Identity {
    sid: String,
    session: u32,
    elevated: u32,
    elevation_type: i32,
    integrity: String,
}
fn open_token(process: HANDLE) -> ResultStr<Owned> {
    let mut token=HANDLE::default();
    unsafe { OpenProcessToken(process, TOKEN_QUERY, &mut token) }
        .map_err(|_|"Process token could not be verified".to_string())?;
    Owned::new(token)
}
fn token_fixed<T: Copy>(token: HANDLE, class: TOKEN_INFORMATION_CLASS) -> ResultStr<T> {
    let mut data=MaybeUninit::<T>::uninit();
    let mut len=0;
    unsafe {
        GetTokenInformation(token, class, Some(data.as_mut_ptr().cast()), size_of::<T>() as u32, &mut len)
            .map_err(|_|"Token property unavailable".to_string())?;
        if len < size_of::<T>() as u32 { return Err("Incomplete token property".into()); }
        Ok(data.assume_init())
    }
}
fn token_buffer(token: HANDLE, class: TOKEN_INFORMATION_CLASS) -> ResultStr<Vec<usize>> {
    let mut len=0u32;
    unsafe { let _=GetTokenInformation(token,class,None,0,&mut len); }
    if len == 0 || len > 65536 { return Err("Invalid token information size".into()); }
    // usize allocation gives TOKEN_USER/TOKEN_MANDATORY_LABEL required alignment.
    let mut buffer=vec![0usize;(len as usize).div_ceil(size_of::<usize>())];
    let bytes=buffer.len()*size_of::<usize>();
    unsafe { GetTokenInformation(token,class,Some(buffer.as_mut_ptr().cast()),bytes as u32,&mut len) }
        .map_err(|_|"Token property unavailable".to_string())?;
    if len==0 || len as usize>bytes { return Err("Invalid token information length".into()); }
    Ok(buffer)
}
fn sid_string(sid: PSID) -> ResultStr<String> {
    if sid.is_invalid() || !unsafe { IsValidSid(sid).as_bool() } { return Err("Invalid SID".into()); }
    let mut p=PWSTR::null();
    unsafe { ConvertSidToStringSidW(sid,&mut p) }.map_err(|_|"SID conversion failed".to_string())?;
    let _memory=LocalMemory(p.0.cast());
    let s=unsafe { p.to_string() }.map_err(|_|"Invalid SID string".to_string())?;
    // A SID from Windows is safe to embed in a local pipe name and SDDL; validate
    // characters anyway and never accept a caller-specified SID.
    if !s.starts_with("S-") || !s[2..].bytes().all(|b|b.is_ascii_digit() || b==b'-') {
        return Err("Malformed SID".into());
    }
    Ok(s)
}
fn identity_from_token(token: HANDLE) -> ResultStr<Identity> {
    let user=token_buffer(token,TokenUser)?;
    let label=token_buffer(token,TokenIntegrityLevel)?;
    if user.len()*size_of::<usize>() < size_of::<TOKEN_USER>() ||
        label.len()*size_of::<usize>() < size_of::<TOKEN_MANDATORY_LABEL>() { return Err("Short identity buffer".into()); }
    let user_sid=unsafe { (*(user.as_ptr() as *const TOKEN_USER)).User.Sid };
    let integrity_sid=unsafe { (*(label.as_ptr() as *const TOKEN_MANDATORY_LABEL)).Label.Sid };
    let elevation=token_fixed::<TOKEN_ELEVATION>(token,TokenElevation)?;
    let elevation_type=token_fixed::<TOKEN_ELEVATION_TYPE>(token,TokenElevationType)?;
    Ok(Identity{
        sid:sid_string(user_sid)?,
        session:token_fixed::<u32>(token,TokenSessionId)?,
        elevated:elevation.TokenIsElevated,
        elevation_type:elevation_type.0,
        integrity:sid_string(integrity_sid)?,
    })
}
fn current_identity() -> ResultStr<Identity> {
    let token=open_token(unsafe{GetCurrentProcess()})?;
    identity_from_token(token.raw())
}
pub fn pipe_name() -> ResultStr<String> {
    let id=current_identity()?;
    Ok(format!("fast_desktop_ipc_v2_{}_{}",id.sid,id.session))
}
fn full_pipe(name: &str) -> Vec<u16> { wide(&format!(r"\\.\pipe\{}",name)) }

// Full duplex I/O is native local Win32 overlapped. All buffer and OVERLAPPED
// lifetimes outlive completion, including cancellation; CancelIoEx alone does
// NOT authorize freeing the outstanding buffer.
struct Overlap { event: Owned, ov: OVERLAPPED }
impl Overlap {
    fn new() -> ResultStr<Self> {
        let event=Owned::new(unsafe{CreateEventW(None,true,false,PCWSTR::null())}
            .map_err(|_|"Cannot create I/O completion event".to_string())?)?;
        let ov=OVERLAPPED { hEvent:event.raw(), ..Default::default() };
        Ok(Self{event,ov})
    }
    fn finish(&mut self, handle: HANDLE, initial: windows::core::Result<()>,
              deadline: Instant, cancel: &AtomicBool) -> ResultStr<u32> {
        match initial {
            Ok(())=>{},
            Err(e) if is_win(&e,ERROR_IO_PENDING)=>{
                loop {
                    if is_cancelled(cancel,deadline) {
                        // Wait for kernel completion after requesting cancellation;
                        // local overlapped named pipe I/O supports CancelIoEx.
                        unsafe {
                            let _=CancelIoEx(handle,Some(&self.ov));
                            let mut n=0;
                            let _=GetOverlappedResult(handle,&self.ov,&mut n,true);
                        }
                        return Err("I/O deadline or cancellation".into());
                    }
                    let remaining=deadline.saturating_duration_since(Instant::now());
                    let wait_ms=remaining.as_millis().clamp(1,10) as u32;
                    let wait=unsafe{WaitForSingleObject(self.event.raw(),wait_ms)};
                    if wait==WAIT_OBJECT_0 { break; }
                    if wait!=WAIT_TIMEOUT {
                        unsafe {
                            let _=CancelIoEx(handle,Some(&self.ov));
                            let mut n=0;
                            let _=GetOverlappedResult(handle,&self.ov,&mut n,true);
                        }
                        return Err("I/O wait failed".into());
                    }
                }
            },
            Err(_)=>return Err("I/O operation failed".into()),
        }
        let mut transferred=0;
        unsafe{GetOverlappedResult(handle,&self.ov,&mut transferred,false)}
            .map_err(|_|"I/O completion failed".to_string())?;
        Ok(transferred)
    }
}
fn read_chunk(handle: HANDLE, data: &mut [u8], deadline: Instant,cancel:&AtomicBool)->ResultStr<usize>{
    if is_cancelled(cancel,deadline){return Err("I/O deadline or cancellation".into());}
    let mut op=Overlap::new()?;
    let initial=unsafe{ReadFile(handle,Some(data),None,Some(&mut op.ov))};
    Ok(op.finish(handle,initial,deadline,cancel)? as usize)
}
fn write_frame(handle:HANDLE,data:&[u8],deadline:Instant,cancel:&AtomicBool)->ResultStr<()>{
    let mut offset=0;
    while offset<data.len(){
        if is_cancelled(cancel,deadline){return Err("I/O deadline or cancellation".into());}
        let mut op=Overlap::new()?;
        let initial=unsafe{WriteFile(handle,Some(&data[offset..]),None,Some(&mut op.ov))};
        let n=op.finish(handle,initial,deadline,cancel)? as usize;
        if n==0 || n>data.len()-offset{return Err("Incomplete pipe write".into());}
        offset+=n;
    }
    // Do not call FlushFileBuffers: it can wait indefinitely for a client to
    // consume data. Completed overlapped writes and bounded client reads suffice.
    Ok(())
}

#[derive(Default)]
struct Frame { bytes:Vec<u8>, wire:usize }
impl Frame{
    fn feed(&mut self,input:&[u8],limit:usize)->ResultStr<Option<String>>{
        if input.is_empty(){return Err("No complete newline-terminated IPC frame".into());}
        for (i,&b) in input.iter().enumerate(){
            self.wire+=1;
            if self.wire>limit{return Err("IPC frame exceeds byte limit".into());}
            if b!=b'\n'{self.bytes.push(b);continue;}
            if i+1!=input.len(){return Err("Only one frame accepted per connection".into());}
            if self.bytes.last()==Some(&b'\r'){self.bytes.pop();}
            if self.bytes.is_empty(){return Err("Empty IPC frame".into());}
            return String::from_utf8(std::mem::take(&mut self.bytes)).map(Some)
                .map_err(|_|"Invalid UTF-8 IPC frame".into());
        }
        Ok(None)
    }
}
fn read_frame(handle:HANDLE,deadline:Instant,cancel:&AtomicBool)->ResultStr<String>{
    let mut parser=Frame::default();
    let mut buf=[0u8;8192];
    loop{
        let n=read_chunk(handle,&mut buf,deadline,cancel)?;
        if let Some(line)=parser.feed(&buf[..n],MAX_FRAME)?{return Ok(line);}
    }
}
fn encode_frame(value:&Value)->ResultStr<Vec<u8>>{
    let mut bytes=serde_json::to_vec(value).map_err(|_|"Invalid JSON".to_string())?;
    if bytes.len()>=MAX_FRAME{return Err("Payload exceeds 1 MiB wire limit".into());}
    bytes.push(b'\n');Ok(bytes)
}

fn validate_request(value:&Value)->ResultStr<(&str,&Value,u64)>{
    let obj=value.as_object().ok_or("Request must be an unambiguous JSON object")?;
    let action=obj.get("action").and_then(Value::as_str).filter(|a|!a.trim().is_empty())
        .ok_or("Request must include a non-empty action string")?;
    static EMPTY:std::sync::LazyLock<Value>=std::sync::LazyLock::new(||json!({}));
    let args=obj.get("args").unwrap_or(&EMPTY);
    if !args.is_object(){return Err("args must be a JSON object".into());}
    let timeout=obj.get("timeoutMs");
    let deadline=obj.get("deadlineMs");
    if timeout.is_some() && deadline.is_some(){return Err("Supply only one request timeout".into());}
    let ms=match timeout.or(deadline){
        Some(v)=>v.as_u64().filter(|n|(*n>=MIN_TIMEOUT_MS)&&(*n<=MAX_TIMEOUT_MS))
            .ok_or("Invalid request timeout")?,
        None=>DEFAULT_TIMEOUT_MS
    };
    Ok((action,args,ms))
}
fn parse_request(line:&str)->ResultStr<Value>{
    let value=crate::mcp::parse_unique(line)?;
    validate_request(&value)?;
    Ok(value)
}

struct PipeSecurity { memory:LocalMemory }
impl PipeSecurity{
    fn new(id:&Identity)->ResultStr<Self>{
        // The DACL denies NETWORK and grants only this Windows user. Reject remote
        // clients at creation too. Identity/session/integrity are checked again
        // from kernel pipe peer information before reading a request.
        let sddl=wide(&format!("O:{}D:P(D;;GA;;;NU)(A;;GA;;;{})",id.sid,id.sid));
        let mut sd=PSECURITY_DESCRIPTOR::default();
        unsafe{ConvertStringSecurityDescriptorToSecurityDescriptorW(PCWSTR(sddl.as_ptr()),SDDL_REVISION_1,&mut sd,None)}
            .map_err(|_|"Cannot create user-restricted pipe security".to_string())?;
        if sd.is_invalid(){return Err("Invalid pipe security descriptor".into());}
        Ok(Self{memory:LocalMemory(sd.0)})
    }
    fn attrs(&self)->SECURITY_ATTRIBUTES{
        SECURITY_ATTRIBUTES{nLength:size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor:self.memory.0,bInheritHandle:false.into()}
    }
}
fn new_server(name:&str,security:&PipeSecurity,first:bool,max:u32)->ResultStr<Owned>{
    let path=full_pipe(name);
    let flags=PIPE_ACCESS_DUPLEX|FILE_FLAG_OVERLAPPED|
        if first{FILE_FLAG_FIRST_PIPE_INSTANCE}else{Default::default()};
    let attr=security.attrs();
    let handle=unsafe{CreateNamedPipeW(PCWSTR(path.as_ptr()),flags,
        PIPE_TYPE_BYTE|PIPE_READMODE_BYTE|PIPE_WAIT|PIPE_REJECT_REMOTE_CLIENTS,max,64*1024,64*1024,0,Some(&attr))};
    Owned::new(handle).map_err(|_|"Cannot create authorized local named pipe".into())
}
fn accept(server:&Owned,deadline:Option<Instant>,cancel:&AtomicBool)->ResultStr<()>{
    let mut op=Overlap::new()?;
    let initial=unsafe{ConnectNamedPipe(server.raw(),Some(&mut op.ov))};
    if initial.as_ref().err().is_some_and(|e|is_win(e,ERROR_PIPE_CONNECTED)){return Ok(());}
    // No daemon request timeout before a connection arrives. An absolute, long
    // listener lifetime is safe; only the private self-test specifies a short cap.
    let end=deadline.unwrap_or_else(||Instant::now()+Duration::from_secs(24*60*60));
    op.finish(server.raw(),initial,end,cancel)?;
    Ok(())
}
fn connect(name:&str,deadline:Instant,cancel:&AtomicBool)->ResultStr<Owned>{
    let path=full_pipe(name);
    loop{
        if is_cancelled(cancel,deadline){return Err("Connection deadline or cancellation".into());}
        let attempt=unsafe{CreateFileW(PCWSTR(path.as_ptr()),GENERIC_READ.0|GENERIC_WRITE.0,
            FILE_SHARE_NONE,None,OPEN_EXISTING,FILE_FLAG_OVERLAPPED|SECURITY_SQOS_PRESENT|SECURITY_IDENTIFICATION,None)};
        match attempt{
            Ok(h)=>return Owned::new(h),
            Err(e) if is_win(&e,ERROR_PIPE_BUSY)||is_win(&e,ERROR_FILE_NOT_FOUND)=>{
                thread::sleep(POLL.min(deadline.saturating_duration_since(Instant::now())));
            }
            Err(_)=>return Err("Denied or unavailable local pipe".into())
        }
    }
}
fn local_client(handle:HANDLE)->bool{
    let mut name=[0u16;256];
    let ok=unsafe{GetNamedPipeClientComputerNameW(handle,PWSTR(name.as_mut_ptr()),name.len() as u32)};
    let err=unsafe{GetLastError()};
    !ok.as_bool() && err==ERROR_PIPE_LOCAL
}
fn verify_peer(handle:HANDLE,server_side:bool,expected:&Identity)->ResultStr<()>{
    if server_side&&!local_client(handle){return Err("Client locality not verifiable".into());}
    let mut pid=0u32;
    let mut session=0u32;
    unsafe{
        if server_side{
            GetNamedPipeClientSessionId(handle,&mut session).map_err(|_|"Client session unavailable")?;
            GetNamedPipeClientProcessId(handle,&mut pid).map_err(|_|"Client PID unavailable")?;
        }else{
            GetNamedPipeServerSessionId(handle,&mut session).map_err(|_|"Server session unavailable")?;
            GetNamedPipeServerProcessId(handle,&mut pid).map_err(|_|"Server PID unavailable")?;
        }
    }
    if pid==0||session!=expected.session{return Err("Peer session differs".into());}
    // Process token query does not impersonate peer or access any desktop.
    // A live process handle is kept through the second kernel PID observation.
    let process=Owned::new(unsafe{OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|PROCESS_SYNCHRONIZE,false,pid)}
        .map_err(|_|"Peer process identity unavailable")?)?;
    let token=open_token(process.raw())?;
    let observed=identity_from_token(token.raw())?;
    let mut again=0u32;
    unsafe{
        if server_side{GetNamedPipeClientProcessId(handle,&mut again)}else{GetNamedPipeServerProcessId(handle,&mut again)}
            .map_err(|_|"Pipe peer identity changed")?;
    }
    if again!=pid||observed!=*expected||unsafe{WaitForSingleObject(process.raw(),0)}!=WAIT_TIMEOUT{
        return Err("Peer user, session, elevation or integrity differs/unverifiable".into());
    }
    Ok(())
}

pub fn client_call(request:Value,timeout:Duration)->Value{
    client_call_cancelled(request,timeout,Arc::new(AtomicBool::new(false)))
}
pub fn client_call_cancelled(mut request:Value,timeout:Duration,cancel:Arc<AtomicBool>)->Value{
    let timeout_ms=timeout.as_millis();
    if timeout_ms<MIN_TIMEOUT_MS as u128||timeout_ms>MAX_TIMEOUT_MS as u128{
        return error("INVALID_ARGUMENT","Request timeout outside 50–60000 ms.");
    }
    let requested=match validate_request(&request){
        Ok((_,_,ms))=>ms,Err(_)=>return error("INVALID_ARGUMENT","Invalid IPC request.")
    };
    // Explicit request timeout may narrow the API caller's budget; otherwise keep
    // the API deadline. Do not confuse nested action-specific timeoutMs with IPC.
    let timeout_ms=if request.get("timeoutMs").is_some()||request.get("deadlineMs").is_some(){
        (timeout_ms as u64).min(requested)
    }else{timeout_ms as u64};
    request.as_object_mut().unwrap().remove("deadlineMs");
    request["timeoutMs"]=json!(timeout_ms);
    let frame=match encode_frame(&request){Ok(frame)=>frame,Err(_)=>return error("PAYLOAD_TOO_LARGE","Payload exceeds 1 MiB wire limit.")};
    let expected=match current_identity(){Ok(id)=>id,Err(_)=>return unavailable()};
    let name=format!("fast_desktop_ipc_v2_{}_{}",expected.sid,expected.session);
    let timeout=Duration::from_millis(timeout_ms);
    let end=Instant::now()+timeout+IO_TIMEOUT*2;
    let client=match connect(&name,Instant::now()+CONNECT_TIMEOUT.min(timeout),&cancel){
        Ok(h)=>h,Err(_)=>return unavailable()
    };
    if verify_peer(client.raw(),false,&expected).is_err(){return unavailable();}
    if cancel.load(Ordering::Acquire){return unavailable();}
    // Once write begins, even a failure cannot prove that the server never got
    // a complete frame. Never retry automatically or fall back to desktop.
    if write_frame(client.raw(),&frame,(Instant::now()+IO_TIMEOUT).min(end),&cancel).is_err(){return uncertain();}
    match read_frame(client.raw(),end,&cancel)
        .and_then(|line|crate::mcp::parse_unique(&line)){
        Ok(v) if v.is_object()||v.is_array()=>v,
        _=>uncertain()
    }
}

const PENDING:u8=0;
const RUNNING:u8=1;
const COMPLETED:u8=2;
const EXPIRED:u8=3;
struct Request{
    value:Value,
    ctx:Context,
    state:AtomicU8,
    response:Sender<Value>,
    sequence:u64,
}
impl Request{
    fn new(value:Value,ms:u64,sequence:u64)->(Arc<Self>,Receiver<Value>){
        let (response,rx)=bounded(1);
        (Arc::new(Self{value,ctx:Context::new(Duration::from_millis(ms)),
            state:AtomicU8::new(PENDING),response,sequence}),rx)
    }
    fn expire(&self)->Value{
        self.ctx.cancelled.store(true,Ordering::Release);
        if self.state.compare_exchange(PENDING,EXPIRED,Ordering::AcqRel,Ordering::Acquire).is_ok(){expired_before()}
        else{match self.state.load(Ordering::Acquire){EXPIRED=>expired_before(),_=>uncertain()}}
    }
    fn try_start(&self)->bool{
        if self.ctx.expired(){
            let resp=self.expire();let _=self.response.try_send(resp);return false;
        }
        if self.state.compare_exchange(PENDING,RUNNING,Ordering::AcqRel,Ordering::Acquire).is_err(){return false;}
        if self.ctx.expired(){
            let _=self.response.try_send(self.expire());return false;
        }
        true
    }
    fn complete(&self,value:Value){
        // Send before marking completion so timeout can retrieve a definitive
        // response that already exists. If timeout wins, unknown is conservative.
        let _=self.response.try_send(value);
        self.state.store(COMPLETED,Ordering::Release);
    }
}
fn start_scheduler(dispatch:Dispatch, require_desktop:bool)->Sender<Arc<Request>>{
    let (tx,rx)=bounded::<Arc<Request>>(QUEUE_CAPACITY);
    thread::spawn(move||{
        while let Ok(item)=rx.recv(){
            if !item.try_start(){continue;}
            let result=catch_unwind(AssertUnwindSafe(||{
                if item.ctx.expired(){return expired_before();}
                let (action,args,_)=match validate_request(&item.value){Ok(v)=>v,Err(_)=>return error("INVALID_ARGUMENT","Invalid request.")};
                let action=action.to_ascii_lowercase();
                if action=="ping"{
                    return json!({"pong":true,"pid":unsafe{GetCurrentProcessId()},"sequenceId":item.sequence,
                        "timestampUnixMs":SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_millis()});
                }
                if require_desktop&&!crate::native::authorized(){
                    return error("UNAUTHORIZED_DESKTOP","The authorized interactive desktop is unavailable.");
                }
                dispatch(&action,args,&item.ctx)
            })).unwrap_or_else(|_|uncertain());
            item.complete(result);
        }
    });
    tx
}
fn peer_disconnected_or_extra(handle:HANDLE)->bool{
    let mut available=0u32;
    unsafe{PeekNamedPipe(handle,None,0,None,Some(&mut available),None)}.is_err()||available>0
}
fn process_connection(pipe:Owned,queue:&Sender<Arc<Request>>,sequence:&AtomicU64){
    let io_cancel=AtomicBool::new(false);
    let line=match read_frame(pipe.raw(),Instant::now()+IO_TIMEOUT,&io_cancel){
        Ok(line)=>line,Err(_)=>return
    };
    let request=match parse_request(&line){
        Ok(v)=>v,Err(_)=>{
            if let Ok(bytes)=encode_frame(&error("INVALID_ARGUMENT","Malformed or ambiguous JSON request.")){
                let _=write_frame(pipe.raw(),&bytes,Instant::now()+IO_TIMEOUT,&io_cancel);
            }
            return
        }
    };
    if peer_disconnected_or_extra(pipe.raw()){return;}
    let ms=validate_request(&request).unwrap().2;
    let (item,rx)=Request::new(request,ms,sequence.fetch_add(1,Ordering::Relaxed)+1);
    let mut result=match queue.try_send(item.clone()){
        Ok(())=>loop{
            match rx.recv_timeout(POLL.min(item.ctx.remaining())){
                Ok(v)=>break v,
                Err(crossbeam_channel::RecvTimeoutError::Disconnected)=>break uncertain(),
                Err(crossbeam_channel::RecvTimeoutError::Timeout)=>{}
            }
            // On peer disconnect or an invalid extra frame, cancel pending work.
            // A native call already started cannot necessarily be rolled back.
            if peer_disconnected_or_extra(pipe.raw()){let _=item.expire();return;}
            if item.ctx.expired(){
                if let Ok(v)=rx.try_recv(){break v;}
                break item.expire();
            }
        },
        Err(TrySendError::Full(_))=>error("SERVER_BUSY","The bounded action queue is full; no action was started."),
        Err(TrySendError::Disconnected(_))=>error("DAEMON_UNAVAILABLE","Action scheduler unavailable; no action was started."),
    };
    if peer_disconnected_or_extra(pipe.raw()){return;}
    let bytes=match encode_frame(&result){
        Ok(b)=>b,Err(_)=>{result=uncertain();encode_frame(&result).unwrap()}
    };
    let _=write_frame(pipe.raw(),&bytes,Instant::now()+IO_TIMEOUT,&io_cancel);
}

struct Slot { sender:Sender<()> }
impl Drop for Slot{fn drop(&mut self){let _=self.sender.try_send(());}}
struct DaemonMutex(Owned);
impl Drop for DaemonMutex{fn drop(&mut self){unsafe{let _=ReleaseMutex(self.0.raw());}}}
pub fn run_daemon(dispatch:Dispatch)->ResultStr<()>{
    if !crate::native::authorized(){return Err("Start daemon only on an authorized interactive WinSta0/Default desktop".into());}
    let identity=current_identity()?;
    let name=format!("fast_desktop_ipc_v2_{}_{}",identity.sid,identity.session);
    let mutex_name=wide(&format!(r"Local\{}_daemon",name));
    let raw=unsafe{CreateMutexW(None,true,PCWSTR(mutex_name.as_ptr()))}
        .map_err(|_|"Daemon singleton could not be acquired")?;
    let existing=unsafe{GetLastError()}==ERROR_ALREADY_EXISTS;
    let owned=Owned::new(raw)?;
    if existing{return Err("A daemon already owns this user/session endpoint".into());}
    let _mutex=DaemonMutex(owned);
    let security=PipeSecurity::new(&identity)?;
    let queue=start_scheduler(dispatch,true);
    let sequence=Arc::new(AtomicU64::new(0));
    let (slot_tx,slot_rx)=bounded::<()>(MAX_CLIENTS);
    for _ in 0..MAX_CLIENTS{slot_tx.send(()).map_err(|_|"Cannot initialize handler slots")?;}
    let cancel=AtomicBool::new(false);
    let mut first=true;
    loop{
        slot_rx.recv().map_err(|_|"Handler slots unavailable")?;
        let slot=Slot{sender:slot_tx.clone()};
        let server=new_server(&name,&security,first,MAX_CLIENTS as u32)?;
        first=false;
        // Keep one listener instance only, plus at most 15 handlers while
        // accepting. All handlers and the listener are counted by this gate.
        if accept(&server,None,&cancel).is_err(){drop(slot);continue;}
        if verify_peer(server.raw(),true,&identity).is_err(){drop(slot);continue;}
        let tx=queue.clone();let seq=sequence.clone();
        thread::Builder::new().name("fast-desktop-ipc-client".into()).spawn(move||{
            let _slot=slot;
            process_connection(server,&tx,&seq);
        }).map_err(|_|"Client worker could not be created")?;
    }
}

pub fn self_test()->i32{
    match self_test_inner(){Ok(())=>0,Err(e)=>{eprintln!("IPC self-test failed: {e}");1}}
}
fn self_test_inner()->ResultStr<()>{
    let mut passed=0usize;
    macro_rules! check{($test:expr,$name:expr)=>{{
        if !$test{return Err(format!("FAIL {}",$name));}
        passed+=1;println!("PASS {}",$name);
    }}}
    check!(Frame::default().feed(b"{\"a\":1}\r\n",32)?==Some("{\"a\":1}".into()),"CRLF UTF-8 frame");
    let mut partial=Frame::default();check!(partial.feed(b"{}",16)?.is_none()&&partial.feed(b"",16).is_err(),"EOF incomplete");
    check!(Frame::default().feed(b"\r\r\r\r\n",4).is_err(),"CR byte flood");
    check!(Frame::default().feed(&[0xc0,0x80,b'\n'],16).is_err(),"Invalid UTF-8");
    check!(Frame::default().feed(b"{}\n{}\n",16).is_err(),"Multiple frames rejected");
    check!(Frame::default().feed(b"{}\n",2).is_err(),"Wire limit includes terminator");
    let (pending,_)=Request::new(json!({}),1000,1);
    let ep=pending.expire();
    check!(ep["errorCode"]=="TIMEOUT_BEFORE_START"&&!pending.try_start(),"Expired item cannot start");
    let (running,rx)=Request::new(json!({}),1000,2);
    check!(running.try_start(),"Pending transitions to running");
    let er=running.expire();running.complete(json!({"ok":true}));let _=rx.try_recv();
    check!(er["errorCode"]=="UNKNOWN_OUTCOME","Started timeout remains uncertain");
    let (done,rx)=Request::new(json!({}),1000,3);
    check!(done.try_start(),"Normal dispatch starts");
    done.complete(json!({"ok":true}));let _=done.expire();
    check!(rx.try_recv().is_ok_and(|v|v["ok"]==true),"Completed result preserved");
    check!(validate_request(&json!({"action":"ping","timeoutMs":-1})).is_err(),"Negative timeout rejected");
    check!(validate_request(&json!({"action":"ping","timeoutMs":MAX_TIMEOUT_MS+1})).is_err(),"Unbounded timeout rejected");
    check!(validate_request(&json!({"action":"ping","args":[]})).is_err(),"Invalid args rejected");
    check!(parse_request("{\"action\":\"ping\",\"action\":\"ping\"}").is_err(),"Duplicate action keys rejected");
    check!(parse_request("{\"action\":\"ping\",\"args\":{\"x\":1,\"x\":2}}").is_err(),"Nested duplicate keys rejected");
    // Only random private pipe endpoints. Never start daemon or perform GUI I/O.
    let identity=current_identity()?;
    let name=format!("fast_desktop_rust_selftest_{}_{}",unsafe{GetCurrentProcessId()},SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_nanos());
    let security=PipeSecurity::new(&identity)?;
    let server=new_server(&name,&security,true,1)?;
    let client=connect(&name,Instant::now()+IO_TIMEOUT,&AtomicBool::new(false))?;
    accept(&server,Some(Instant::now()+IO_TIMEOUT),&AtomicBool::new(false))?;
    check!(verify_peer(server.raw(),true,&identity).is_ok()&&verify_peer(client.raw(),false,&identity).is_ok(),"Named-pipe peer identities and sessions verified");
    check!(local_client(server.raw()),"Operating system identifies peer as local");
    let reader=thread::spawn(move||{
        let frame=read_frame(server.raw(),Instant::now()+IO_TIMEOUT,&AtomicBool::new(false));
        let idle=read_frame(server.raw(),Instant::now()+Duration::from_millis(100),&AtomicBool::new(false));
        (frame,idle,server)
    });
    write_frame(client.raw(),b"{\"test\":true}\n",Instant::now()+IO_TIMEOUT,&AtomicBool::new(false))?;
    let (frame,idle,_server)=reader.join().map_err(|_|"Reader self-test panicked")?;
    check!(frame?=="{\"test\":true}","Isolated named-pipe complete frame");
    check!(idle.is_err(),"Idle pipe read cancelled by total deadline");
    let absent=format!("{}_absent",name);
    check!(connect(&absent,Instant::now()+Duration::from_millis(100),&AtomicBool::new(false)).is_err(),"Absent isolated pipe connect deadline");
    println!("{passed}/{passed} IPC self-tests passed.");
    Ok(())
}

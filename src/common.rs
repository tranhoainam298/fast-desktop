use serde_json::{Value,json};
use std::sync::{Arc,atomic::{AtomicBool,Ordering}};
use std::time::{Duration,Instant};
pub const VERSION:&str=env!("CARGO_PKG_VERSION");
pub const CAPABILITIES:[&str;13]=["focus","click","type","key","drag","swipe","scroll","screenshot","list_windows","navigate","click_element","inspect_window","batch"];
pub const MAX_FRAME:usize=1024*1024;
#[derive(Clone)]
pub struct Context {pub deadline: Instant,pub cancelled: Arc<AtomicBool>}
impl Context {
    pub fn new(timeout:Duration)->Self {Self{deadline:Instant::now()+timeout,cancelled:Arc::new(AtomicBool::new(false))}}
    pub fn expired(&self)->bool { self.cancelled.load(Ordering::Acquire)||Instant::now()>=self.deadline }
    pub fn remaining(&self)->Duration { self.deadline.saturating_duration_since(Instant::now()) }
}
pub fn result(action:&str,status:&str,error:Option<&str>,message:&str,elapsed:Duration,details:Option<Value>)->Value{
    json!({"Action":action,"Status":status,"ErrorCode":error,"Message":message,"DurationMs":elapsed.as_secs_f64()*1000.0,"Details":details})
}
pub fn fail(action:&str,code:&str,message:&str)->Value {result(action,"FAILED",Some(code),message,Duration::ZERO,None)}
pub fn status(v:&Value)->Option<&str>{v.get("Status").or_else(||v.get("status")).and_then(Value::as_str)}
pub fn code(v:&Value)->Option<&str>{v.get("ErrorCode").or_else(||v.get("errorCode")).and_then(Value::as_str)}
pub fn timeout(action:&str,started:bool)->Value { result(action,if started{"UNKNOWN_OUTCOME"}else{"NOT_EXECUTED"},Some(if started{"UNKNOWN_OUTCOME"}else{"QUEUE_TIMEOUT"}),if started{"Action outcome uncertain; inspect state before retry."}else{"Request expired before dispatch."},Duration::ZERO,None) }
pub fn str_arg<'a>(args:&'a Value,k:&str)->&'a str {args.get(k).and_then(Value::as_str).unwrap_or("")}
pub fn int_arg(args:&Value,k:&str,default:i32)->i32 {args.get(k).and_then(Value::as_i64).and_then(|n|i32::try_from(n).ok()).unwrap_or(default)}

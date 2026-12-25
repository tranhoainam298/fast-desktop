use crate::common::{Context, MAX_FRAME, VERSION};
use serde::de::{self, DeserializeSeed, MapAccess, SeqAccess, Visitor};
use serde_json::{json, Map, Value};
use std::{
    collections::HashMap,
    fmt,
    io::{self, BufReader, Read, Write},
    sync::{Arc, Mutex, OnceLock, atomic::{AtomicBool, Ordering}},
    time::Duration,
};

const LEGACY: &str = "2024-11-05";
const MODERN: &str = "2026-07-28";
const VERSION_KEY: &str = "io.modelcontextprotocol/protocolVersion";
const CAP_KEY: &str = "io.modelcontextprotocol/clientCapabilities";
const SERVER_KEY: &str = "io.modelcontextprotocol/serverInfo";
const MAX_PENDING: usize = 16;

// Reject duplicate keys at every nesting level, before dispatch. Explicit depth
// bound also covers arrays and legacy batch string objects.
struct UniqueSeed { depth: usize, max_depth: usize }
struct UniqueVisitor { depth: usize, max_depth: usize }
impl<'de> DeserializeSeed<'de> for UniqueSeed {
    type Value = Value;
    fn deserialize<D: serde::Deserializer<'de>>(self, d: D) -> Result<Value, D::Error> {
        if self.depth > self.max_depth { return Err(de::Error::custom("JSON depth limit")); }
        d.deserialize_any(UniqueVisitor { depth: self.depth, max_depth: self.max_depth })
    }
}
impl<'de> Visitor<'de> for UniqueVisitor {
    type Value = Value;
    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result { f.write_str("bounded JSON without duplicate keys") }
    fn visit_bool<E: de::Error>(self, n: bool) -> Result<Value,E> { Ok(json!(n)) }
    fn visit_i64<E: de::Error>(self, n: i64) -> Result<Value,E> { Ok(json!(n)) }
    fn visit_u64<E: de::Error>(self, n: u64) -> Result<Value,E> { Ok(json!(n)) }
    fn visit_f64<E: de::Error>(self, n: f64) -> Result<Value,E> {
        serde_json::Number::from_f64(n).map(Value::Number).ok_or_else(|| E::custom("invalid number"))
    }
    fn visit_str<E: de::Error>(self, s: &str) -> Result<Value,E> { Ok(Value::String(s.into())) }
    fn visit_string<E: de::Error>(self, s: String) -> Result<Value,E> { Ok(Value::String(s)) }
    fn visit_none<E: de::Error>(self) -> Result<Value,E> { Ok(Value::Null) }
    fn visit_unit<E: de::Error>(self) -> Result<Value,E> { Ok(Value::Null) }
    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Value,A::Error> {
        let mut items=Vec::new();
        while let Some(item)=seq.next_element_seed(UniqueSeed{depth:self.depth+1,max_depth:self.max_depth})? { items.push(item); }
        Ok(Value::Array(items))
    }
    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Value,A::Error> {
        let mut fields=Map::new();
        while let Some(key)=map.next_key::<String>()? {
            if fields.contains_key(&key) { return Err(de::Error::custom("duplicate JSON property")); }
            fields.insert(key,map.next_value_seed(UniqueSeed{depth:self.depth+1,max_depth:self.max_depth})?);
        }
        Ok(Value::Object(fields))
    }
}
fn parse_depth(s:&str,max_depth:usize)->Result<Value,String>{
    let mut d=serde_json::Deserializer::from_str(s);
    let result=UniqueSeed{depth:0,max_depth}.deserialize(&mut d).map_err(|_|"Invalid JSON".to_owned())?;
    d.end().map_err(|_|"Invalid JSON".to_owned())?;
    Ok(result)
}
pub fn parse_unique(s:&str)->Result<Value,String>{
    if s.len() > MAX_FRAME { return Err("Frame too large".into()); }
    parse_depth(s,64)
}

fn string(max:i32)->Value { json!({"type":"string","minLength":1,"maxLength":max}) }
fn choice(max:i32,choices:&[&str])->Value { json!({"type":"string","minLength":1,"maxLength":max,"enum":choices}) }
fn integer(min:i32,max:i32)->Value { json!({"type":"integer","minimum":min,"maximum":max}) }
fn coordinate()->Value {integer(i32::MIN,i32::MAX)}
fn boolean()->Value {json!({"type":"boolean"})}
fn number(min:f64,max:f64)->Value {json!({"type":"number","minimum":min,"maximum":max})}
fn tool(action:&str,description:&str,properties:Value,required:&[&str])->Value{
    json!({"name":format!("fast_desktop_{action}"),"description":description,"inputSchema":{
        "type":"object","properties":properties,"additionalProperties":false,"required":required
    }})
}
pub fn tools_definition()->Vec<Value>{
    vec![
        tool("status","Daemon version, capabilities and physical virtual screen bounds.",json!({}),&[]),
        tool("list_windows","List visible top-level windows with snapshot foreground/minimized flags. For duplicate titles, pass hwnd:<Hwnd>:<ProcessId> as the target/query/window; foreground and identity guards still apply.",json!({}),&[]),
        tool("inspect_window","Read a bounded UI Automation snapshot of the explicit unique foreground window, without focus or input. Visible same-process controls only; excludes password subtrees and editable values. Labels may contain private text; use only when authorized. Defaults: 24 visited nodes, depth 3; expand when truncated. Snapshot IDs are not durable handles.",json!({
            "window":string(512),"maxNodes":integer(1,128),"maxDepth":integer(1,8),"timeoutMs":integer(100,1500)}),&["window"]),
        tool("focus","Request foreground for an unambiguous window and verify the exact target. Windows may require manual activation; do not bypass.",json!({"query":string(512)}),&["query"]),
        tool("click","Click physical screen coordinates. Optional target requires that foreground window.",json!({
            "x":coordinate(),"y":coordinate(),"target":string(512),"button":choice(8,&["left","right","middle"]),"count":integer(1,10)}),&["x","y"]),
        tool("type","Type Unicode text into the active element. Optional target requires that foreground window.",json!({"text":string(4096),"target":string(512)}),&["text"]),
        tool("key","Send a key combination; optional target requires that foreground window.",json!({"combo":string(128),"target":string(512)}),&["combo"]),
        tool("drag","Drag in physical screen pixels, or window-relative with target; stop if focus or geometry changes.",json!({
            "target":string(512),"fromX":coordinate(),"fromY":coordinate(),"toX":coordinate(),"toY":coordinate(),
            "durationMs":integer(80,2000),"button":choice(8,&["left","right","middle"])}),&["fromX","fromY","toX","toY"]),
        tool("scroll","Scroll at physical screen coordinates, or window-relative with target. Positive deltaY means up.",json!({
            "target":string(512),"x":coordinate(),"y":coordinate(),"deltaY":integer(-12000,12000),"deltaX":integer(-12000,12000)}),&["x","y"]),
        tool("swipe","Directional pointer drag on a unique foreground window.",json!({
            "target":string(512),"direction":choice(8,&["up","down","left","right"]),"durationMs":integer(80,2000),"distance":number(0.1,0.8)}),&["target","direction"]),
        tool("navigate","Dispatch navigation to an HTTP(S) URL. Inspect verificationStatus; dispatch is not proof of loading.",json!({
            "browser":string(512),"url":string(4096),"verifyLoaded":boolean()}),&["url"]),
        tool("click_element","Invoke a uniquely identified interactive control with a bounded, isolated UIA worker.",json!({
            "window":string(512),"element":string(512),"timeoutMs":integer(100,1500)}),&["window","element"]),
        tool("screenshot","Capture a unique foreground window or explicitly requested fullscreen. PNG is created only in LocalAppData/FastDesktop/Screenshots.",json!({
            "target":string(512),"outputPath":string(1024),"maxWidth":integer(64,8192),"maxHeight":integer(64,8192)}),&["target"]),
        tool("batch","Execute up to 50 structurally prevalidated actions under one shared deadline. Runtime target checks occur per action. No nested batches or rollback; stop on uncertain outcome.",json!({
            "actions":{"type":"array","minItems":1,"maxItems":50,"items":{"anyOf":[
                {"type":"object","properties":{"action":string(64)},"required":["action"]},string(16384)]}},
            "stopOnError":boolean()}),&["actions"]),
    ]
}
fn check_rule(key:&str,value:&Value,rule:&Value)->Result<(),String>{
    let invalid=||format!("Invalid argument '{key}'.");
    if value.is_null(){return Err(invalid())}
    match rule["type"].as_str(){
        Some("string")=>{
            let s=value.as_str().ok_or_else(invalid)?;
            let len=s.encode_utf16().count() as i64;
            if len<rule["minLength"].as_i64().unwrap_or(0)||len>rule["maxLength"].as_i64().unwrap_or(4096)||s.trim().is_empty(){return Err(invalid())}
            if let Some(choices)=rule["enum"].as_array(){if !choices.iter().any(|v|v.as_str()==Some(s)){return Err(invalid())}}
        },
        Some("integer")=>{
            let n=value.as_i64().ok_or_else(invalid)?;
            if i32::try_from(n).is_err()||n<rule["minimum"].as_i64().unwrap_or(i32::MIN as i64)||n>rule["maximum"].as_i64().unwrap_or(i32::MAX as i64){return Err(invalid())}
        },
        Some("number")=>{
            let n=value.as_f64().ok_or_else(invalid)?;
            if !n.is_finite()||n<rule["minimum"].as_f64().unwrap_or(f64::MIN)||n>rule["maximum"].as_f64().unwrap_or(f64::MAX){return Err(invalid())}
        },
        Some("boolean")=>{if !value.is_boolean(){return Err(invalid())}},
        Some("array")=>{
            let n=value.as_array().ok_or_else(invalid)?.len() as u64;
            if n<rule["minItems"].as_u64().unwrap_or(0)||n>rule["maxItems"].as_u64().unwrap_or(50){return Err(invalid())}
        },
        _=>return Err(invalid()),
    }
    Ok(())
}

// Used by CLI, IPC, MCP and every batch step. Legacy alias is normalized in place.
pub fn validate(action:&str,args:&mut Value,allow_batch:bool,allow_focus_alias:bool)->Result<(),String>{
    if !args.is_object(){return Err("Arguments must be an object.".into())}
    if action=="sleep"{
        return if args.as_object().unwrap().len()==1&&args["ms"].as_i64().is_some_and(|n|(0..=5000).contains(&n)){
            Ok(())
        }else{Err("Sleep requires integer ms in 0..5000.".into())};
    }
    if !allow_batch&&matches!(action,"batch"|"inspect_window"){return Err("Nested batch or observation in batch unsupported.".into())}
    let name=format!("fast_desktop_{action}");
    let t=tools_definition().into_iter().find(|x|x["name"].as_str()==Some(name.as_str())).ok_or_else(||"Unknown action.".to_owned())?;
    let schema=&t["inputSchema"];
    if allow_focus_alias&&action=="focus"{
        let obj=args.as_object_mut().unwrap();
        if !obj.contains_key("query"){if let Some(target)=obj.remove("target"){obj.insert("query".into(),target);}}
    }
    let obj=args.as_object().unwrap();
    for r in schema["required"].as_array().unwrap(){
        let key=r.as_str().unwrap();
        if !obj.contains_key(key){return Err(format!("Missing required argument '{key}'."))}
    }
    for (key,value) in obj{
        let rule=schema["properties"].get(key).ok_or_else(||format!("Unknown argument '{key}'."))?;
        check_rule(key,value,rule)?;
    }
    match action {
        "navigate"=>{
            let raw=args["url"].as_str().unwrap();
            // Reject controls and credentials before parsing; URL crate normalizes
            // special-scheme backslashes/whitespace, which must not hide userinfo.
            let url=url::Url::parse(raw).map_err(|_|"Use an absolute HTTP(S) URL without credentials or controls.".to_owned())?;
            let authority=raw.split_once("://").map(|(_,rest)|rest.split(['/', '?', '#']).next().unwrap_or(""));
            if raw.chars().any(char::is_control)||raw.contains('\\')||raw.trim()!=raw||
                !authority.is_some_and(|v|!v.is_empty()&&!v.contains('@'))||
                !matches!(url.scheme(),"http"|"https")||url.host_str().is_none()||
                !url.username().is_empty()||url.password().is_some()||url.as_str().encode_utf16().count()>4096 {
                return Err("Use an absolute HTTP(S) URL without credentials or controls.".into());
            }
        },
        "inspect_window"=>{if args["window"].as_str().unwrap().trim().eq_ignore_ascii_case("fullscreen"){return Err("Inspect requires an explicit window title or class, not fullscreen.".into())}},
        "scroll"=>{if args["deltaX"].as_i64().unwrap_or(0)==0&&args["deltaY"].as_i64().unwrap_or(0)==0{return Err("Scroll requires nonzero wheel delta.".into())}},
        "batch"=>{parse_batch(&args["actions"])?;},
        _=>{},
    }
    Ok(())
}

pub fn parse_batch(items:&Value)->Result<Vec<(String,Value)>,String>{
    let items=items.as_array().ok_or_else(||"Batch must be an array.".to_owned())?;
    if !(1..=50).contains(&items.len()){return Err("Use 1 to 50 actions.".into())}
    let mut out=Vec::with_capacity(items.len());
    for entry in items{
        let mut cmd=if let Some(old)=entry.as_str(){
            if old.encode_utf16().count()>16384{return Err("Batch command too long.".into())}
            parse_depth(old,16)?
        }else{entry.clone()};
        let action=cmd.as_object_mut().and_then(|o|o.remove("action"))
            .and_then(|v|v.as_str().map(|s|s.to_ascii_lowercase()))
            .filter(|s|!s.trim().is_empty()&&s.encode_utf16().count()<=64)
            .ok_or_else(||"Every batch entry requires a valid action object.".to_owned())?;
        validate(&action,&mut cmd,false,true)?;
        out.push((action,cmd));
    }
    Ok(out)
}

fn error(id:Value,code:i32,message:&str)->Value{json!({"jsonrpc":"2.0","id":id,"error":{"code":code,"message":message}})}
fn server_info()->Value{json!({"name":"fast-desktop","version":VERSION})}
fn capabilities()->Value{json!({"tools":{"listChanged":false}})}
fn response(id:Value,mut result:Value,modern:bool,cacheable:bool)->Value{
    if modern{
        result["resultType"]=json!("complete");
        result["_meta"]=json!({(SERVER_KEY):server_info()});
        if cacheable{result["ttlMs"]=json!(0);result["cacheScope"]=json!("private")}
    }
    json!({"jsonrpc":"2.0","id":id,"result":result})
}
fn id_key(id:&Value)->Option<String>{
    if let Some(n)=id.as_i64(){return Some(format!("n:{n}"))}
    id.as_str().map(|s|format!("s:{s}"))
}
fn read_frame(reader:&mut impl Read)->io::Result<Option<String>>{
    let mut bytes=Vec::new();
    let mut one=[0u8;1];
    loop{
        match reader.read(&mut one){
            Ok(0) if bytes.is_empty()=>return Ok(None),
            Ok(0)=>return Err(io::Error::new(io::ErrorKind::InvalidData,"partial frame")),
            Ok(_)=>{
                if one[0]==b'\n'{
                    if bytes.last()==Some(&b'\r'){bytes.pop();}
                    return String::from_utf8(bytes).map(Some).map_err(|_|io::Error::new(io::ErrorKind::InvalidData,"invalid UTF-8"));
                }
                if bytes.len()>=MAX_FRAME{return Err(io::Error::new(io::ErrorKind::InvalidData,"oversized frame"))}
                bytes.push(one[0]);
            }
            Err(e) if e.kind()==io::ErrorKind::Interrupted=>continue,
            Err(e)=>return Err(e),
        }
    }
}
type Pending=Arc<Mutex<HashMap<String,Arc<AtomicBool>>>>;
type Writer=Arc<Mutex<io::Stdout>>;
fn known_tool(name: &str) -> bool {
    static TOOLS: OnceLock<Vec<Value>> = OnceLock::new();
    TOOLS.get_or_init(tools_definition).iter().any(|t|t["name"].as_str()==Some(name))
}
fn write_tool_list(writer: &Writer, id: &Value, modern: bool) {
    static LEGACY_RESULT: OnceLock<String> = OnceLock::new();
    static MODERN_RESULT: OnceLock<String> = OnceLock::new();
    let cached = if modern { &MODERN_RESULT } else { &LEGACY_RESULT };
    let encoded = cached.get_or_init(|| {
        response(Value::Null, json!({"tools":tools_definition()}), modern, true)["result"].to_string()
    });
    // Both pieces are serialized JSON; user IDs cannot inject another frame.
    let line = format!("{{\"jsonrpc\":\"2.0\",\"id\":{},\"result\":{}}}\n", id, encoded);
    if let Ok(mut w) = writer.lock() {
        let _ = w.write_all(line.as_bytes()).and_then(|_| w.flush());
    }
}
fn write_reply(writer:&Writer,message:Value){
    if let Ok(mut w)=writer.lock(){let _=writeln!(w,"{message}").and_then(|_|w.flush());}
}
struct Work {id:Value,key:String,action:String,args:Value,modern:bool,ctx:Context}
struct Protocol{initialized:bool,ready:bool,pending:Pending,writer:Writer,send:crossbeam_channel::Sender<Work>}
impl Protocol{
    fn reply(&self,value:Value){write_reply(&self.writer,value)}
    fn process(&mut self,line:&str){
        let req=match parse_unique(line){Ok(v)=>v,Err(_)=>{self.reply(error(Value::Null,-32700,"Parse error."));return}};
        let Some(obj)=req.as_object()else{self.reply(error(Value::Null,-32600,"Invalid request (expected single object)."));return};
        let has_id=obj.contains_key("id");
        let id=req["id"].clone();
        let method=req["method"].as_str().unwrap_or("");
        if req["jsonrpc"].as_str()!=Some("2.0")||method.is_empty()||(has_id&&id_key(&id).is_none()){
            self.reply(error(Value::Null,-32600,"Invalid JSON-RPC request."));return;
        }
        if !has_id{
            if method=="notifications/initialized"&&self.initialized{self.ready=true}
            else if method=="notifications/cancelled"{
                if let Some(key)=id_key(&req["params"]["requestId"]){
                    if let Ok(p)=self.pending.lock(){if let Some(flag)=p.get(&key){flag.store(true,Ordering::Release)}}
                }
            }
            return
        }
        if obj.contains_key("params")&&!req["params"].is_object(){self.reply(error(id,-32602,"params must be an object."));return}
        let params=&req["params"];
        let key=id_key(&id).unwrap();
        if self.pending.lock().unwrap().contains_key(&key){self.reply(error(id,-32600,"Request ID already in flight."));return}
        let meta=&params["_meta"];
        let modern=method=="server/discover"||meta.as_object().is_some_and(|m|m.contains_key(VERSION_KEY)||m.contains_key(CAP_KEY));
        if modern{
            let requested=meta[VERSION_KEY].as_str();
            if requested.is_none()||!meta[CAP_KEY].is_object(){self.reply(error(id,-32602,"Modern MCP requires per-request protocolVersion and clientCapabilities."));return}
            if requested!=Some(MODERN){
                let mut r=error(id,-32022,"Unsupported protocol version");
                r["error"]["data"]=json!({"supported":[MODERN,LEGACY],"requested":requested});
                self.reply(r);return
            }
            if method=="server/discover"{
                self.reply(response(id,json!({"supportedVersions":[MODERN,LEGACY],"capabilities":capabilities(),
                    "instructions":"Local stdio only. Desktop actions require the authorized resident daemon. Do not retry an uncertain action automatically."}),true,true));return
            }
        }else if method=="initialize"{
            if self.initialized{self.reply(error(id,-32600,"Already initialized."));return}
            if params["protocolVersion"].as_str().is_none()||!params["capabilities"].is_object()||
                params["clientInfo"]["name"].as_str().is_none()||params["clientInfo"]["version"].as_str().is_none(){
                self.reply(error(id,-32602,"initialize requires protocolVersion, capabilities and clientInfo."));return
            }
            self.initialized=true;
            self.reply(response(id,json!({"protocolVersion":LEGACY,"capabilities":capabilities(),"serverInfo":server_info()}),false,false));return
        }
        if !modern&&method=="ping"{self.reply(response(id,json!({}),false,false));return}
        if !matches!(method,"tools/list"|"tools/call"){self.reply(error(id,-32601,"Method not found."));return}
        if !modern&&!self.ready{self.reply(error(id,-32600,"Complete initialize and notifications/initialized before using tools."));return}
        if method=="tools/list"{
            if params.as_object().is_some_and(|p|p.contains_key("cursor")){self.reply(error(id,-32602,"Invalid cursor; all tools fit in one page."));return}
            write_tool_list(&self.writer,&id,modern);return
        }
        let Some(tool)=params["name"].as_str()else{self.reply(error(id,-32602,"tools/call requires a name and object arguments."));return};
        if params.as_object().is_some_and(|p|p.contains_key("arguments"))&&!params["arguments"].is_object(){
            self.reply(error(id,-32602,"tools/call requires a name and object arguments."));return;
        }
        let Some(action)=tool.strip_prefix("fast_desktop_").filter(|_|known_tool(tool))else{
            self.reply(error(id,-32602,"Unknown tool."));return
        };
        let mut args=params.get("arguments").cloned().unwrap_or_else(||json!({}));
        if let Err(e)=validate(action,&mut args,true,false){self.reply(error(id,-32602,&e));return}
        let ctx=Context::new(Duration::from_secs(8));
        {
            let mut p=self.pending.lock().unwrap();
            if p.len()>=MAX_PENDING{drop(p);self.reply(error(id,-32603,"Tool queue full or closed."));return}
            p.insert(key.clone(),ctx.cancelled.clone());
        }
        let work=Work{id:id.clone(),key:key.clone(),action:action.into(),args,modern,ctx};
        if self.send.try_send(work).is_err(){
            self.pending.lock().unwrap().remove(&key);
            self.reply(error(id,-32603,"Tool queue full or closed."));
        }
    }
}
fn tool_error(v:&Value)->bool{
    if v.is_array(){return false}
    if !v.is_object(){return true}
    ["error","ErrorCode","errorCode"].iter().any(|k|v.get(*k).is_some_and(|x|!x.is_null()))||
        v["success"].as_bool()==Some(false)||
        v.get("Status").or_else(||v.get("status")).and_then(Value::as_str).is_some_and(|s|!matches!(s,"DISPATCHED"|"VERIFIED"|"OK"))
}
pub fn run_mcp(){
    let writer=Arc::new(Mutex::new(io::stdout()));
    let pending:Pending=Arc::new(Mutex::new(HashMap::new()));
    let (send,recv)=crossbeam_channel::bounded::<Work>(MAX_PENDING);
    let worker_writer=writer.clone();
    let worker_pending=pending.clone();
    let worker=std::thread::spawn(move||{
        while let Ok(work)=recv.recv(){
            if !work.ctx.cancelled.load(Ordering::Acquire){
                let remaining=work.ctx.remaining();
                let content=if remaining.is_zero(){json!({"status":"NOT_EXECUTED","errorCode":"QUEUE_TIMEOUT","message":"Tool expired before dispatch."})}
                    else{crate::ipc::client_call_cancelled(json!({"action":work.action,"args":work.args}),remaining,work.ctx.cancelled.clone())};
                let content=if content.is_object()||content.is_array(){content}else{json!({"errorCode":"INVALID_DAEMON_RESPONSE"})};
                // Serialize notification cancellation and result emission by holding
                // pending lock. No response after a processed cancellation.
                let mut p=worker_pending.lock().unwrap();
                if !work.ctx.cancelled.load(Ordering::Acquire){
                    write_reply(&worker_writer,response(work.id,json!({"content":[{"type":"text","text":content.to_string()}],"isError":tool_error(&content)}),work.modern,false));
                }
                p.remove(&work.key);
            }else{worker_pending.lock().unwrap().remove(&work.key);}
        }
    });
    let mut protocol=Protocol{initialized:false,ready:false,pending:pending.clone(),writer:writer.clone(),send};
    let mut input=BufReader::new(io::stdin().lock());
    loop{
        match read_frame(&mut input){
            Ok(Some(line))=>protocol.process(&line),
            Ok(None)=>break,
            Err(e)=>{if e.kind()==io::ErrorKind::InvalidData{write_reply(&writer,error(Value::Null,-32700,"Invalid or oversized UTF-8 message frame; connection closed."))}break},
        }
    }
    for flag in pending.lock().unwrap().values(){flag.store(true,Ordering::Release)}
    drop(protocol);
    let _=worker.join();
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test] fn duplicate_and_depth(){
        assert!(parse_unique(r#"{"a":1,"a":2}"#).is_err());
        assert!(parse_unique(r#"{"a":[{"x":1,"x":2}]}"#).is_err());
        assert!(parse_unique(&format!("{}0{}","[".repeat(65),"]".repeat(65))).is_err());
        assert!(parse_unique("{} {}").is_err());
        assert_eq!(parse_unique(r#"{"x":[null,true,1,1.5,"a"]}"#).unwrap(),json!({"x":[null,true,1,1.5,"a"]}));
    }
    #[test] fn frame_bounds(){
        assert_eq!(read_frame(&mut &b"{ }\r\n"[..]).unwrap(),Some("{ }".into()));
        assert!(read_frame(&mut &b"{}"[..]).is_err());
        assert!(read_frame(&mut &b"\xff\n"[..]).is_err());
        let large=vec![b'\r';MAX_FRAME+1];assert!(read_frame(&mut large.as_slice()).is_err());
    }
    #[test] fn schema_validation(){
        assert_eq!(tools_definition().len(),14);
        assert!(validate("inspect_window",&mut json!({"window":"fullscreen"}),true,false).is_err());
        assert!(validate("scroll",&mut json!({"x":0,"y":0}),true,false).is_err());
        assert!(validate("click",&mut json!({"x":1.0,"y":0}),true,false).is_err());
        assert!(validate("navigate",&mut json!({"url":"file:///x"}),true,false).is_err());
        assert!(validate("navigate",&mut json!({"url":"https://user:pass@example.invalid/"}),true,false).is_err());
        let mut alias=json!({"target":"window"});assert!(validate("focus",&mut alias,true,false).is_err());
        assert!(validate("focus",&mut alias,true,true).is_ok());assert_eq!(alias,json!({"query":"window"}));
        assert!(parse_batch(&json!([{"action":"status"},{"action":"inspect_window","window":"Window"}])).is_err());
        assert!(parse_batch(&json!([r#"{"action":"status","action":"click"}"#])).is_err());
        assert!(parse_batch(&json!([{"action":"sleep","ms":0},{"action":"status"}])).is_ok());
    }
}

mod common;
mod native;
mod capture;
mod mcp;
mod ipc;
mod uia;

use serde_json::{Value,Map,json};
use std::{fs, io::Read, path::Path, process::ExitCode, sync::atomic::{AtomicU64,Ordering}, time::{Duration,Instant,SystemTime,UNIX_EPOCH}};
use common::{Context, result, fail, status, code, timeout};

fn json_exit(v:Value)->ExitCode {
    println!("{}",v);
    let failure = code(&v).is_some_and(|x| !x.is_empty()) ||
        v.get("error").is_some_and(|x| !x.is_null()) ||
        matches!(status(&v),Some("FAILED"|"NOT_EXECUTED"|"UNKNOWN_OUTCOME")) ||
        v.get("success").and_then(Value::as_bool)==Some(false);
    if failure {ExitCode::FAILURE} else {ExitCode::SUCCESS}
}
fn cli_error(s:&str)->ExitCode {
    json_exit(json!({"status":"FAILED","errorCode":"INVALID_ARGUMENT","message":s}))
}
fn dispatch(action:&str,args:&Value,ctx:&Context)->Value {
    if ctx.expired(){return timeout(action,false)}
    if !native::authorized(){return fail(action,"ACCESS_DENIED","Desktop access denied.")}
    if !matches!(action,"status"|"list_windows") && uia::is_quarantined(){
        return result(action,"UNKNOWN_OUTCOME",Some("UNKNOWN_OUTCOME"),
            "UI Automation worker exit could not be confirmed. Desktop actions quarantined for this daemon lifetime; inspect state manually, do not replay.",Duration::ZERO,None)
    }
    let mut args=args.clone();
    if let Err(err)=mcp::validate(action,&mut args,true,true){
        if action=="batch"{return json!({"success":false,"error":"INVALID_BATCH","message":err})}
        return fail(action,"INVALID_ARGUMENT",&err)
    }
    if ctx.expired(){return timeout(action,false)}
    match action {
        "status" => {
            let (x,y,width,height)=native::screen_bounds();
            json!({"version":common::VERSION,"pid":std::process::id(),
                "desktop":{"X":x,"Y":y,"Width":width,"Height":height,"Left":x,"Top":y,"Right":x.saturating_add(width),"Bottom":y.saturating_add(height)},
                "capabilities":common::CAPABILITIES})
        },
        "batch"=>run_batch(&args,ctx),
        "sleep"=>{
            let ms=args["ms"].as_u64().unwrap_or(0);
            let wait=Instant::now()+Duration::from_millis(ms);
            while Instant::now()<wait {
                if ctx.expired(){return timeout(action,true)}
                std::thread::sleep(wait.saturating_duration_since(Instant::now()).min(Duration::from_millis(5)));
            }
            if ctx.expired(){return timeout(action,true)}
            result(action,"DISPATCHED",None,"Slept",Duration::from_millis(ms),None)
        },
        "inspect_window"|"click_element"=>uia::execute(action,&args,ctx),
        "screenshot"=>capture::screenshot(&args,ctx),
        "focus"|"click"|"key"|"type"|"scroll"|"drag"|"swipe"|"navigate"|"list_windows"=>native::execute(action,&args,ctx),
        _=>fail(action,"UNKNOWN_ACTION","Unknown action.")
    }
}
fn run_batch(args:&Value,ctx:&Context)->Value {
    static SEQ:AtomicU64=AtomicU64::new(0);
    let id=format!("{:016x}{:016x}",SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_nanos() as u64,SEQ.fetch_add(1,Ordering::Relaxed));
    let begin=Instant::now();
    let commands=match mcp::parse_batch(&args["actions"]){Ok(x)=>x,Err(err)=>return json!({"batchId":id,"success":false,"error":"INVALID_BATCH","message":err})};
    let stop=args.get("stopOnError").and_then(Value::as_bool).unwrap_or(true);
    let mut failed=false;let mut uncertain=false;let mut results=Vec::with_capacity(commands.len());
    for (name,params) in commands {
        if ctx.expired()||uncertain||(failed&&stop) {
            failed=true;
            let err=if uncertain{"ABORTED_UNKNOWN_OUTCOME"}else if ctx.expired(){"QUEUE_TIMEOUT"}else{"ABORTED_PREVIOUS_FAILURE"};
            results.push(result(&name,"NOT_EXECUTED",Some(err),"Skipped remaining action.",Duration::ZERO,None));continue
        }
        let value=dispatch(&name,&params,ctx);
        if status(&value).is_some_and(|s| s!="DISPATCHED"&&s!="VERIFIED"){
            failed=true;
            if status(&value)==Some("UNKNOWN_OUTCOME")||code(&value)==Some("UNKNOWN_OUTCOME"){uncertain=true}
        }
        results.push(value);
    }
    json!({"batchId":id,"success":!failed,"totalDurationMs":begin.elapsed().as_secs_f64()*1000.0,"results":results})
}

fn parse_cli(a:&[String])->Result<(String,Value),String>{
    let cmd=a[0].to_lowercase();
    let mut p=Map::new();
    let need=|min,usage:&str|if a.len()<min {Err(usage.to_string())}else{Ok(())};
    let num=|i:usize|->Result<Value,String>{a.get(i).and_then(|s|s.parse::<i32>().ok()).map(Value::from).ok_or_else(||"Invalid or unreadable command.".to_string())};
    let action=match cmd.as_str(){
        "status"=>"status","list"=>"list_windows","ping"=>"ping",
        "focus"=>{need(2,"Usage: focus <query>")?;p.insert("query".into(),json!(a[1]));"focus"},
        "click"=>{need(3,"Usage: click <x> <y> [button] [count]")?;p.insert("x".into(),num(1)?);p.insert("y".into(),num(2)?);if a.len()>3{p.insert("button".into(),json!(a[3]));}if a.len()>4{p.insert("count".into(),num(4)?);}"click"},
        "type"=>{need(2,"Usage: type <text>")?;p.insert("text".into(),json!(a[1..].join(" "))); "type"},
        "key"=>{need(2,"Usage: key <combo>")?;p.insert("combo".into(),json!(a[1]));"key"},
        "drag"=>{need(5,"Usage: drag <fromX> <fromY> <toX> <toY> [durationMs] [target]")?;for (idx,k) in ["fromX","fromY","toX","toY"].iter().enumerate(){p.insert((*k).into(),num(idx+1)?);}if a.len()>5{p.insert("durationMs".into(),num(5)?);}if a.len()>6{p.insert("target".into(),json!(a[6]));}"drag"},
        "scroll"=>{need(4,"Usage: scroll <x> <y> <deltaY> [deltaX] [target]")?;for (idx,k) in ["x","y","deltaY"].iter().enumerate(){p.insert((*k).into(),num(idx+1)?);}if a.len()>4{p.insert("deltaX".into(),num(4)?);}if a.len()>5{p.insert("target".into(),json!(a[5]));}"scroll"},
        "swipe"=>{need(3,"Usage: swipe <target> <up|down|left|right> [durationMs] [distance]")?;p.insert("target".into(),json!(a[1]));p.insert("direction".into(),json!(a[2]));if a.len()>3{p.insert("durationMs".into(),num(3)?);}if a.len()>4{let n=a[4].parse::<f64>().map_err(|_|"Invalid or unreadable command.")?;if !n.is_finite(){return Err("Invalid or unreadable command.".into())}p.insert("distance".into(),json!(n));}"swipe"},
        "navigate"=>{need(3,"Usage: navigate <browserQuery> <url> [--verify]")?;p.insert("browser".into(),json!(a[1]));p.insert("url".into(),json!(a[2]));if a.get(3).is_some_and(|x|x=="--verify"||x=="-v"){p.insert("verifyLoaded".into(),json!(true));}"navigate"},
        "click-element"=>{need(3,"Usage: click-element <windowQuery> <elementName>")?;p.insert("window".into(),json!(a[1]));p.insert("element".into(),json!(a[2]));"click_element"},
        "inspect-window"=>{if a.len()<2||a.len()>5||a[1].trim().is_empty(){return Err("Usage: inspect-window <windowQuery> [maxNodes] [maxDepth] [timeoutMs]".into())}p.insert("window".into(),json!(a[1]));for (idx,key) in ["maxNodes","maxDepth","timeoutMs"].iter().enumerate(){if a.len()>idx+2{p.insert((*key).into(),num(idx+2)?);}}"inspect_window"},
        "screenshot"=>{if a.get(1).is_none_or(|x|x.trim().is_empty()){return Err("Usage: screenshot <explicit-window-target|fullscreen> [outputPath]".into())}p.insert("target".into(),json!(a[1]));if a.len()>2{p.insert("outputPath".into(),json!(a[2]));}"screenshot"},
        "batch"=>{need(2,"Usage: batch <actionsJsonStringOrFilePath>")?;let mut text=a[1].clone();if Path::new(&text).is_file(){
            let file=fs::File::open(&text).map_err(|_|"Invalid or unreadable command.")?;let mut b=Vec::new();file.take(common::MAX_FRAME as u64).read_to_end(&mut b).map_err(|_|"Invalid or unreadable command.")?;
            if b.len()>=common::MAX_FRAME{return Err("Batch file exceeds the 1 MiB limit.".into())}
            text=String::from_utf8(b).map_err(|_|"Invalid or unreadable command.")?.trim_start_matches('\u{feff}').to_string();
        }if text.len()>=common::MAX_FRAME{return Err("Batch exceeds the 1 MiB limit.".into())}
        let value=mcp::parse_unique(&text).map_err(|_|"Invalid or unreadable command.")?;
        p.insert("actions".into(),value);"batch"},
        _=>return Err("Unknown command.".into())
    };
    let mut value=Value::Object(p);
    if action!="ping" {mcp::validate(action,&mut value,true,false)?;}
    Ok((action.to_string(),value))
}
fn main()->ExitCode {
    unsafe { let _ = windows::Win32::UI::HiDpi::SetProcessDpiAwarenessContext(windows::Win32::UI::HiDpi::DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); }
    let args=std::env::args().skip(1).collect::<Vec<_>>();
    match args.first().map(String::as_str){
        None|Some("--mcp"|"serve")=>{mcp::run_mcp();ExitCode::SUCCESS},
        Some("--ipc-self-test")=>ExitCode::from(if ipc::self_test()==0 {0}else{1}),
        Some("--pipe-name")=>match ipc::pipe_name(){Ok(s)=>{println!("{s}");ExitCode::SUCCESS},Err(e)=>cli_error(&e)},
        Some("uia-worker-server")=>{
            if !native::authorized(){eprintln!("UIA worker requires the authorized interactive desktop.");return ExitCode::FAILURE}
            ExitCode::from(if uia::worker_main()==0{0}else{1})
        },
        Some("uia-worker")=>cli_error("Use click-element through the authorized daemon; the direct worker is disabled."),
        Some("daemon"|"--daemon")=>{
            if !native::authorized(){eprintln!("Start the daemon in the explicitly authorized interactive WinSta0\\Default desktop.");return ExitCode::FAILURE}
            match ipc::run_daemon(dispatch){Ok(())=>ExitCode::SUCCESS,Err(e)=>{eprintln!("Daemon could not start: {e}");ExitCode::FAILURE}}
        },
        Some("--benchmark"|"benchmark"|"--benchmark-json")=>json_exit(json!({"status":"FAILED","errorCode":"UNSAFE_LEGACY_BENCHMARK_DISABLED","message":"Use isolated fixture tests; arbitrary desktop input is not a benchmark."})),
        Some(_)=>match parse_cli(&args){Ok((action,params))=>json_exit(ipc::client_call(json!({"action":action,"args":params}),Duration::from_secs(8))),Err(e)=>cli_error(&e)}
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test] fn bad_cli_has_no_dispatch(){
        for argv in [vec!["screenshot"],vec!["screenshot",""],vec!["inspect-window","fullscreen"],vec!["batch","["],vec!["not-a-command"]]{
            let a:Vec<String>=argv.into_iter().map(str::to_string).collect();
            assert!(parse_cli(&a).is_err());
        }
    }
}

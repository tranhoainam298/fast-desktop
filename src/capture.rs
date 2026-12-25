use crate::{common::{self, Context}, native};
use image::{ImageEncoder, RgbImage, codecs::png::PngEncoder, imageops::FilterType};
use serde_json::{Value, json};
use std::{
    ffi::{OsStr, c_void},
    fs::{self, File, OpenOptions},
    io::Write,
    os::windows::{fs::{MetadataExt, OpenOptionsExt}, io::AsRawHandle},
    path::{Component, Path, PathBuf, Prefix},
    sync::atomic::{AtomicU64, Ordering},
    time::Instant,
};
use windows::Win32::{
    Foundation::{HANDLE, HWND, RECT},
    Graphics::Gdi::*,
    Storage::FileSystem::{BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
        GetFinalPathNameByHandleW, GETFINALPATHNAMEBYHANDLE_FLAGS},
    System::{Com::CoTaskMemFree, SystemInformation::GetSystemTime},
    UI::{HiDpi::{DPI_AWARENESS_CONTEXT, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
        SetThreadDpiAwarenessContext},
        Shell::{FOLDERID_LocalAppData, KNOWN_FOLDER_FLAG, SHGetKnownFolderPath},
        WindowsAndMessaging::{GetWindowRect, GetWindowThreadProcessId}},
};

const ACTION: &str = "screenshot";
const DENIED: &str = "OUTPUT_PATH_DENIED";
const REPARSE: u32 = 0x400;
const DIRECTORY: u32 = 0x10;
const BACKUP_SEMANTICS: u32 = 0x02000000;
const OPEN_REPARSE_POINT: u32 = 0x00200000;
static SEQ: AtomicU64 = AtomicU64::new(0);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct Bounds { x:i32, y:i32, width:i32, height:i32 }
impl Bounds {
    fn from_tuple((x,y,width,height):(i32,i32,i32,i32))->Self { Self{x,y,width,height} }
    fn intersection(self, other:Self)->Option<Self> {
        let x = self.x.max(other.x);
        let y = self.y.max(other.y);
        let right = (i64::from(self.x)+i64::from(self.width))
            .min(i64::from(other.x)+i64::from(other.width));
        let bottom = (i64::from(self.y)+i64::from(self.height))
            .min(i64::from(other.y)+i64::from(other.height));
        let width = i32::try_from(right-i64::from(x)).ok()?;
        let height = i32::try_from(bottom-i64::from(y)).ok()?;
        (width>0 && height>0).then_some(Self{x,y,width,height})
    }
    fn allocation_ok(self)->bool {
        self.width>0 && self.height>0 && self.width<=16384 && self.height<=16384
            && i64::from(self.width)*i64::from(self.height)<=32_000_000
    }
}

struct DpiGuard(DPI_AWARENESS_CONTEXT);
impl DpiGuard {
    fn physical()->Result<Self,&'static str>{
        let prev=unsafe{SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)};
        if prev.0.is_null(){Err("DESKTOP_UNAVAILABLE")}else{Ok(Self(prev))}
    }
}
impl Drop for DpiGuard {
    fn drop(&mut self){unsafe{let _=SetThreadDpiAwarenessContext(self.0);}}
}

struct ScreenDc(HDC);
impl Drop for ScreenDc {
    fn drop(&mut self){unsafe{let _=ReleaseDC(None,self.0);}}
}
struct MemoryDc(HDC);
impl Drop for MemoryDc {
    fn drop(&mut self){unsafe{let _=DeleteDC(self.0);}}
}
struct Bitmap(HBITMAP);
impl Drop for Bitmap {
    fn drop(&mut self){unsafe{let _=DeleteObject(HGDIOBJ(self.0.0));}}
}
struct Selected(HDC,HGDIOBJ);
impl Drop for Selected {
    fn drop(&mut self){unsafe{let _=SelectObject(self.0,self.1);}}
}

fn window_bounds(w:&native::Window)->Bounds{
    Bounds{x:w.x,y:w.y,width:w.width,height:w.height}
}

fn unchanged(w:&native::Window)->bool{
    if !native::still_foreground(w) { return false; }
    let hwnd=HWND(w.hwnd as isize as *mut c_void);
    let mut pid=0u32;
    let mut r=RECT::default();
    unsafe {
        if GetWindowThreadProcessId(hwnd,Some(&mut pid))==0 || pid!=w.pid ||
            GetWindowRect(hwnd,&mut r).is_err() {return false;}
    }
    r.left==w.x && r.top==w.y && i64::from(r.right)-i64::from(r.left)==i64::from(w.width)
        && i64::from(r.bottom)-i64::from(r.top)==i64::from(w.height)
}

fn capture_pixels(bounds: Bounds, window:Option<&native::Window>, screen:Bounds, ctx:&Context)
    ->Result<RgbImage,&'static str> {
    let screen_dc=ScreenDc(unsafe{GetDC(None)});
    if screen_dc.0.0.is_null(){return Err("CAPTURE_FAILED");}
    let memory_dc=MemoryDc(unsafe{CreateCompatibleDC(Some(screen_dc.0))});
    if memory_dc.0.0.is_null(){return Err("CAPTURE_FAILED");}
    // Top-down 32-bit DIB: scanlines are width*4, no padding/vertical flip.
    let info=BITMAPINFO{
        bmiHeader: BITMAPINFOHEADER{
            biSize:std::mem::size_of::<BITMAPINFOHEADER>() as u32,
            biWidth:bounds.width,
            biHeight:-bounds.height,
            biPlanes:1,
            biBitCount:32,
            biCompression:BI_RGB.0,
            ..Default::default()
        },
        ..Default::default()
    };
    let mut bits=std::ptr::null_mut::<c_void>();
    let bitmap=Bitmap(unsafe{
        CreateDIBSection(Some(screen_dc.0),&info,DIB_RGB_COLORS,&mut bits,None,0)
            .map_err(|_|"CAPTURE_FAILED")?
    });
    if bits.is_null(){return Err("CAPTURE_FAILED");}
    let previous=unsafe{SelectObject(memory_dc.0,HGDIOBJ(bitmap.0.0))};
    if previous.0.is_null() || previous.0 as isize == -1 {return Err("CAPTURE_FAILED");}
    let _selected=Selected(memory_dc.0,previous);
    if ctx.expired(){return Err("REQUEST_EXPIRED");}
    if !native::authorized(){return Err("DESKTOP_UNAVAILABLE");}
    if Bounds::from_tuple(native::screen_bounds())!=screen || window.is_some_and(|w|!unchanged(w)){
        return Err("TARGET_CHANGED");
    }
    // This is visible display pixels, not occlusion-free window rendering.
    // Overlays, including other programs intersecting the rectangle, can appear.
    unsafe {
        BitBlt(memory_dc.0,0,0,bounds.width,bounds.height,Some(screen_dc.0),bounds.x,bounds.y,SRCCOPY)
            .map_err(|_|"CAPTURE_FAILED")?;
        if !GdiFlush().as_bool(){return Err("CAPTURE_FAILED");}
    }
    if !native::authorized(){return Err("DESKTOP_UNAVAILABLE");}
    if Bounds::from_tuple(native::screen_bounds())!=screen || window.is_some_and(|w|!unchanged(w)){
        return Err("TARGET_CHANGED");
    }
    if ctx.expired(){return Err("REQUEST_EXPIRED");}
    let count=(bounds.width as usize)*(bounds.height as usize);
    let bgrx=unsafe{std::slice::from_raw_parts(bits.cast::<u8>(),count*4)};
    let mut rgb=Vec::with_capacity(count*3);
    for pixel in bgrx.chunks_exact(4){rgb.extend_from_slice(&[pixel[2],pixel[1],pixel[0]]);}
    RgbImage::from_raw(bounds.width as u32,bounds.height as u32,rgb).ok_or("CAPTURE_FAILED")
}

fn local_appdata()->Result<PathBuf,&'static str> {
    let ptr=unsafe{SHGetKnownFolderPath(&FOLDERID_LocalAppData,KNOWN_FOLDER_FLAG(0),None)}
        .map_err(|_|DENIED)?;
    let value=unsafe{ptr.to_string()};
    unsafe{CoTaskMemFree(Some(ptr.0.cast()));}
    let path=PathBuf::from(value.map_err(|_|DENIED)?);
    if !normal_absolute(&path){return Err(DENIED);}
    Ok(path)
}
fn normal_absolute(path:&Path)->bool {
    let mut comps=path.components();
    matches!(comps.next(),Some(Component::Prefix(p)) if matches!(p.kind(),Prefix::Disk(_)))
        && matches!(comps.next(),Some(Component::RootDir))
        && comps.all(|c| matches!(c,Component::Normal(_)))
}
fn path_equal(a:&Path,b:&Path)->bool {
    match (a.to_str(),b.to_str()) {
        (Some(x),Some(y))=>x.replace('/',"\\").eq_ignore_ascii_case(&y.replace('/',"\\")),
        _=>false
    }
}
fn filename_ok(name:&str)->bool {
    let bytes=name.as_bytes();
    if bytes.len()<5 || bytes.len()>124 || !name.to_ascii_lowercase().ends_with(".png") ||
        !bytes[0].is_ascii_alphanumeric() ||
        !bytes.iter().all(|b|b.is_ascii_alphanumeric() || b"_.-".contains(b)){
        return false;
    }
    let stem=name.split('.').next().unwrap_or("").to_ascii_uppercase();
    !matches!(stem.as_str(),"CON"|"PRN"|"AUX"|"NUL") &&
        !(stem.len()==4 && (stem.starts_with("COM")||stem.starts_with("LPT"))
            && (b'1'..=b'9').contains(&stem.as_bytes()[3]))
}
fn utc_strings()->(String,String) {
    let s=unsafe{GetSystemTime()};
    let formatted=format!("{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:03}Z",
        s.wYear,s.wMonth,s.wDay,s.wHour,s.wMinute,s.wSecond,s.wMilliseconds);
    let compact=format!("{:04}{:02}{:02}_{:02}{:02}{:02}{:03}",
        s.wYear,s.wMonth,s.wDay,s.wHour,s.wMinute,s.wSecond,s.wMilliseconds);
    (formatted,compact)
}
fn resolve_path(dir:&Path, supplied:Option<&str>)->Result<PathBuf,&'static str>{
    let generated;
    let text=match supplied{
        Some(x)=>x,
        None=>{
            let (_,stamp)=utc_strings();
            generated=format!("screenshot_{}_{}_{}.png",stamp,std::process::id(),SEQ.fetch_add(1,Ordering::Relaxed));
            &generated
        }
    };
    // Reject all literal traversal, device/UNC paths and non-leaf relative paths,
    // including ones which would normalize back inside the directory.
    let path=Path::new(text);
    let leaf=if normal_absolute(path){
        if !path.parent().is_some_and(|p|path_equal(p,dir)){return Err(DENIED);}
        if text.split(['\\','/']).any(|c|c=="."||c==".."){return Err(DENIED);}
        path.file_name().and_then(OsStr::to_str).ok_or(DENIED)?
    }else{
        if text.contains(['\\','/',':']){return Err(DENIED);}
        text
    };
    if !filename_ok(leaf){return Err(DENIED);}
    let result=dir.join(leaf);
    match fs::symlink_metadata(&result){
        Err(e) if e.kind()==std::io::ErrorKind::NotFound=>Ok(result),
        _=>Err(DENIED),
    }
}

fn check_open_path(file:&File,expected:&Path,want_directory:bool)->bool{
    let h=HANDLE(file.as_raw_handle());
    let mut info=BY_HANDLE_FILE_INFORMATION::default();
    let mut buf=vec![0u16;32768];
    let count=unsafe{
        if GetFileInformationByHandle(h,&mut info).is_err(){return false;}
        GetFinalPathNameByHandleW(h,&mut buf,GETFINALPATHNAMEBYHANDLE_FLAGS(0))
    } as usize;
    if count==0 || count>=buf.len() || info.dwFileAttributes&REPARSE!=0 ||
        ((info.dwFileAttributes&DIRECTORY!=0)!=want_directory){return false;}
    if !want_directory && info.nNumberOfLinks!=1{return false;}
    let Ok(actual)=String::from_utf16(&buf[..count]) else{return false;};
    let Some(actual)=actual.strip_prefix(r"\\?\") else{return false;};
    // The allowed directory is a local drive path, never UNC/device namespace.
    let actual=Path::new(actual);
    normal_absolute(actual) && path_equal(actual,expected)
}

fn open_directory(path:&Path)->Result<File,&'static str>{
    let meta=fs::symlink_metadata(path).map_err(|_|DENIED)?;
    if !meta.is_dir() || meta.file_attributes()&REPARSE!=0 {return Err(DENIED);}
    // Hold handles without FILE_SHARE_DELETE from ancestors to leaf. This
    // prevents directory rename/delete during final file creation and write.
    let file=OpenOptions::new().access_mode(0).share_mode(3)
        .custom_flags(BACKUP_SEMANTICS|OPEN_REPARSE_POINT)
        .open(path).map_err(|_|DENIED)?;
    if !check_open_path(&file,path,true){return Err(DENIED);}
    Ok(file)
}

fn hold_capture_directory(local:&Path)->Result<Vec<File>,&'static str>{
    let mut held=Vec::new();
    let mut ancestors:Vec<_>=local.ancestors().filter(|p|!p.as_os_str().is_empty()).collect();
    ancestors.reverse();
    for path in ancestors{held.push(open_directory(path)?);}
    let mut path=local.to_path_buf();
    for component in ["FastDesktop","Screenshots"]{
        path.push(component);
        match fs::create_dir(&path){
            Ok(())=>{},
            Err(e) if e.kind()==std::io::ErrorKind::AlreadyExists=>{},
            Err(_)=>return Err(DENIED),
        }
        held.push(open_directory(&path)?);
    }
    Ok(held)
}

fn error_result(code:&str,start:Instant)->Value{
    common::result(ACTION,"FAILED",Some(code),"Capture stopped; no image is returned.",
        start.elapsed(),None)
}
pub fn screenshot(args:&Value,ctx:&Context)->Value{
    let start=Instant::now();
    let target=common::str_arg(args,"target");
    if target.trim().is_empty() || target.encode_utf16().count()>512{
        return error_result("INVALID_TARGET",start);
    }
    let dimension=|key|match args.get(key){
        None=>Some(1280),
        Some(v)=>v.as_i64().filter(|i|(64..=8192).contains(i)).map(|i|i as u32),
    };
    let (Some(max_width),Some(max_height))=(dimension("maxWidth"),dimension("maxHeight")) else {
        return error_result("INVALID_ARGUMENT",start);
    };
    let output=match args.get("outputPath"){
        None|Some(Value::Null)=>None,
        Some(Value::String(s)) if s.encode_utf16().count()<=1024=>Some(s.as_str()),
        _=>return error_result("INVALID_ARGUMENT",start),
    };
    if ctx.expired(){return common::timeout(ACTION,false);}
    let Ok(_dpi)=DpiGuard::physical() else{return error_result("DESKTOP_UNAVAILABLE",start);};
    if !native::authorized(){return error_result("DESKTOP_UNAVAILABLE",start);}
    let result=(||->Result<Value,&'static str>{
        let local=local_appdata()?;
        let directory=local.join("FastDesktop").join("Screenshots");
        let path=resolve_path(&directory,output)?;
        let screen=Bounds::from_tuple(native::screen_bounds());
        let window=if target.eq_ignore_ascii_case("fullscreen"){None}
        else{
            let w=native::find_window(target,true).map_err(|e|match e.as_str(){
                "AMBIGUOUS_TARGET"=>"AMBIGUOUS_TARGET",
                "DESKTOP_UNAVAILABLE"=>"DESKTOP_UNAVAILABLE",
                "DESKTOP_ENUMERATION_FAILED"=>"DESKTOP_ENUMERATION_FAILED",
                _=>"TARGET_NOT_FOUND"
            })?;
            if w.minimized{return Err("TARGET_MINIMIZED");}
            if !native::still_foreground(&w){return Err("TARGET_NOT_FOREGROUND");}
            if !unchanged(&w){return Err("TARGET_CHANGED");}
            Some(w)
        };
        let bounds=if let Some(w)=window.as_ref(){
            screen.intersection(window_bounds(w)).ok_or("DESKTOP_UNAVAILABLE")?
        }else{screen};
        if bounds.width<=0||bounds.height<=0{return Err("DESKTOP_UNAVAILABLE");}
        if !bounds.allocation_ok(){return Err("CAPTURE_TOO_LARGE");}
        let original=capture_pixels(bounds,window.as_ref(),screen,ctx)?;
        let (captured_at,_)=utc_strings();
        let scale=1.0f64.min(f64::from(max_width)/f64::from(bounds.width))
            .min(f64::from(max_height)/f64::from(bounds.height));
        let width=(f64::from(bounds.width)*scale).round().max(1.0) as u32;
        let height=(f64::from(bounds.height)*scale).round().max(1.0) as u32;
        let resized=if original.width()==width&&original.height()==height{original}
            else{image::imageops::resize(&original,width,height,FilterType::CatmullRom)};
        let mut png=Vec::new();
        PngEncoder::new(&mut png).write_image(resized.as_raw(),width,height,image::ExtendedColorType::Rgb8)
            .map_err(|_|"CAPTURE_FAILED")?;
        if ctx.expired(){return Err("REQUEST_EXPIRED");}
        if !native::authorized(){return Err("DESKTOP_UNAVAILABLE");}
        let _held=hold_capture_directory(&local)?;
        if ctx.expired(){return Err("REQUEST_EXPIRED");}
        if !native::authorized(){return Err("DESKTOP_UNAVAILABLE");}
        let mut file=OpenOptions::new().write(true).create_new(true).share_mode(0)
            .custom_flags(OPEN_REPARSE_POINT).open(&path).map_err(|_|DENIED)?;
        if !check_open_path(&file,&path,false){return Err(DENIED);}
        if ctx.expired(){return Ok(common::timeout(ACTION,true));}
        if !native::authorized(){return Err("DESKTOP_UNAVAILABLE");}
        if file.write_all(&png).and_then(|_|file.flush()).is_err(){
            return Ok(common::result(ACTION,"UNKNOWN_OUTCOME",Some("UNKNOWN_OUTCOME"),
                "Output write may be partial; inspect the output before retry.",start.elapsed(),None));
        }
        if ctx.expired(){return Ok(common::timeout(ACTION,true));}
        Ok(common::result(ACTION,"DISPATCHED",None,
            "Visible screen pixels captured (overlays may be visible).",start.elapsed(),Some(json!({
                "path":path.to_string_lossy(),"width":width,"height":height,
                "screenX":bounds.x,"screenY":bounds.y,"screenWidth":bounds.width,
                "screenHeight":bounds.height,"scaleX":f64::from(bounds.width)/f64::from(width),
                "scaleY":f64::from(bounds.height)/f64::from(height),
                "captureMethod":"visible-screen","capturedAtUtc":captured_at
            }))))
    })();
    match result{
        Ok(v)=>v,
        Err("REQUEST_EXPIRED")=>common::timeout(ACTION,false),
        Err(code)=>error_result(code,start),
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn capture_bounds_and_scaling_budget(){
        let a=Bounds{x:-1920,y:0,width:3840,height:1080};
        let b=Bounds{x:-2000,y:20,width:120,height:100};
        assert_eq!(a.intersection(b),Some(Bounds{x:-1920,y:20,width:40,height:100}));
        assert!(a.allocation_ok());
        assert!(!Bounds{x:0,y:0,width:16384,height:16384}.allocation_ok());
    }
    #[test]
    fn filenames_fail_closed(){
        for name in ["a.png","a-1.PNG","screenshot_123.png"]{assert!(filename_ok(name));}
        for name in ["../x.png","CON.png","com4.PNG","x.png:ads","x.jpg",".x.png","a/b.png","x.png "]{
            assert!(!filename_ok(name),"{name}");
        }
    }
}

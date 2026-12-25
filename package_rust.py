"""Create a deterministic allowlisted Rust preview archive from an exact executable and committed public source."""
import argparse, hashlib, pathlib, subprocess, sys, zipfile
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parent/'tests'))
from test_rust_release_privacy import REQUIRED, content_findings, native_pe, zip_findings, source_findings

def digest(data): return hashlib.sha256(data).hexdigest()

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--exe',type=Path,required=True);p.add_argument('--expected-sha256',required=True);p.add_argument('--output',type=Path,required=True)
    a=p.parse_args();repo=Path(__file__).resolve().parent
    if a.output.exists(): raise SystemExit('Output directory must be fresh')
    exe=a.exe.resolve(strict=True)
    if exe.name!='fast-desktop.exe':raise SystemExit('Expected fast-desktop.exe')
    binary=exe.read_bytes();sha=digest(binary)
    if sha!=a.expected_sha256.lower() or native_pe(binary) or content_findings(binary,pe=True):raise SystemExit('Executable SHA/PE/privacy validation failed')
    findings, _, _=source_findings(repo)
    if findings:raise SystemExit('Committed source privacy validation failed')
    if subprocess.check_output(['git','status','--porcelain','--untracked-files=no'],cwd=repo).strip():raise SystemExit('Commit reviewed source before creating ZIP')
    data={'fast-desktop.exe':binary,'SHA256SUMS.txt':f'{sha}  fast-desktop.exe\n'.encode()}
    for name in sorted(REQUIRED-data.keys()):data[name]=subprocess.check_output(['git','show',f'HEAD:{name}'],cwd=repo)
    a.output.mkdir(parents=True,exist_ok=False);zip_path=a.output/'fast-desktop-windows-x64.zip'
    with zipfile.ZipFile(zip_path,'x',compression=zipfile.ZIP_DEFLATED,compresslevel=9) as z:
        for name,body in sorted(data.items()):
            i=zipfile.ZipInfo(name,date_time=(1980,1,1,0,0,0));i.compress_type=zipfile.ZIP_DEFLATED;i.external_attr=0o100644<<16;z.writestr(i,body)
    findings,actual=zip_findings(zip_path.read_bytes(),sha,repo)
    if findings or actual!=sha:raise SystemExit('ZIP validation failed; do not distribute')
    zip_sha=digest(zip_path.read_bytes());(a.output/'SHA256SUMS.txt').write_text(f'{zip_sha}  {zip_path.name}\n',encoding='ascii',newline='\n');print(f'PASS: {zip_path.name} SHA256 {zip_sha}; binary SHA256 {sha}')
if __name__=='__main__':main()

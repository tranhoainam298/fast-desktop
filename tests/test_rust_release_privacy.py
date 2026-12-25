"""Fail-closed, read-only Rust binary/source or public release ZIP privacy gate.

This is a disclosure/release-packaging check, not a security or license audit.
No desktop actions, no executable launches, no extraction of archive entries.
"""
from __future__ import annotations

import argparse
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import re
import stat
import struct
import subprocess
import sys
import zipfile

from test_package_privacy import MAX_ENTRY_BYTES, MAX_ARCHIVE_BYTES, scan_content

NOTICE_FILES = {"THIRD_PARTY_NOTICES.md", "third-party-notices/rust-std/COPYRIGHT-library.html"} | {
    "third-party-notices/rust-std/licenses/" + name for name in (
        "Apache-2.0.txt", "BSD-2-Clause.txt", "CC-BY-SA-4.0.txt", "GCC-exception-3.1.txt",
        "GPL-2.0-only.txt", "GPL-3.0-or-later.txt", "ISC.txt", "LLVM-exception.txt",
        "MIT.txt", "NCSA.txt", "OFL-1.1.txt", "Unicode-3.0.txt"
    )
}
REQUIRED = {"fast-desktop.exe", "LICENSE", "README.md", "SECURITY.md", "SHA256SUMS.txt"} | NOTICE_FILES
OPTIONAL = {"release-manifest.json"}
MAX_SOURCE_BYTES = 128 * 1024 * 1024
PRIVATE_SUFFIXES = {".pdb", ".pem", ".pfx", ".key", ".log", ".zip", ".exe", ".dll", ".pyc"}
PRIVATE_PARTS = {
    ".git", ".vs", ".idea", "artifacts", "target", "__pycache__", "node_modules",
    "logs", "screenshots", "backups", "publish", "obj", "bin"
}
PII_PATTERNS = {
    # Strictly flag addresses that identify a private profile directory, not documented examples.
    "browser_profile_path": re.compile(r"(?i)(?:AppData[/\\]Local[/\\](?:Google[/\\]Chrome|Microsoft[/\\]Edge)[/\\]User Data[/\\](?:Default|Profile\s+\d+))"),
    "bearer_credential": re.compile(r"(?i)\bBearer\s+[A-Za-z0-9._~-]{32,}"),
    "private_email": re.compile(r"(?i)\b[A-Z0-9._%+\-]+@(?:gmail|outlook|hotmail|yahoo)\.com\b"),
}


def sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def content_findings(data: bytes, *, pe: bool = False, public_notice: bool = False) -> set[str]:
    result = set(scan_content(data, pe=pe))
    views = [data.decode("latin-1"), data.decode("utf-8", errors="ignore")]
    if pe or b"\x00" in data:
        views.extend(data[i:].decode("utf-16-le", errors="ignore") for i in (0, 1))
    result.update(k for k, p in PII_PATTERNS.items() if not (public_notice and k=="private_email") and any(p.search(v) for v in views))
    return result


def native_pe(data: bytes) -> set[str]:
    """Require native Win64 PE executable; no CLR image or .NET apphost exemption."""
    findings = content_findings(data, pe=True)
    try:
        offset = struct.unpack_from("<I", data, 0x3C)[0]
        if data[:2] != b"MZ" or data[offset:offset+4] != b"PE\0\0":
            raise ValueError
        coff = offset + 4
        machine, sections = struct.unpack_from("<HH", data, coff)
        optional_size, flags = struct.unpack_from("<HH", data, coff + 16)
        optional = coff + 20
        if machine != 0x8664 or not sections or not flags & 0x0002 or flags & 0x2000:
            raise ValueError
        if optional + optional_size + 40 * sections > len(data) or optional_size < 112:
            raise ValueError
        if struct.unpack_from("<H", data, optional)[0] != 0x20B:
            raise ValueError
        dirs = struct.unpack_from("<I", data, optional+108)[0]
        if dirs > (optional_size-112)//8:
            raise ValueError
        if dirs > 14 and struct.unpack_from("<II", data, optional+112+14*8) != (0,0):
            findings.add("managed_clr_directory")
        # Existing scanner only exempts the pinned Microsoft C# apphost record;
        # this Rust gate must not accept that record or an embedded self-contained CLR.
        if b"corehost\\apphost\\standalone\\apphost.pdb" in data:
            findings.add("dotnet_apphost_record")
    except (ValueError,struct.error):
        findings.add("not_native_win64_pe")
    return findings


def read_bounded(path: Path, limit: int = MAX_ENTRY_BYTES) -> bytes:
    if path.is_symlink() or not path.is_file() or path.stat().st_size > limit:
        raise ValueError("unsafe file")
    with path.open("rb") as stream:
        data = stream.read(limit+1)
    if len(data)>limit:
        raise ValueError("oversized file")
    return data


def safe_name(name: str) -> bool:
    p = PurePosixPath(name)
    return bool(name) and not (p.is_absolute() or ".." in p.parts or "\\" in name or
                              ":" in name or any(ord(c)<32 for c in name) or
                              p.as_posix()!=name)


def zip_findings(data: bytes, expected_sha: str | None, repo: Path | None = None) -> tuple[list[dict[str,str]], str]:
    findings=[]
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        infos=z.infolist()
        if any(i.file_size>MAX_ENTRY_BYTES for i in infos) or sum(i.file_size for i in infos)>MAX_ARCHIVE_BYTES:
            raise ValueError("oversized archive")
        names=[i.filename for i in infos]
        if len({n.casefold() for n in names})!=len(names) or not REQUIRED.issubset(names) or set(names)-(REQUIRED|OPTIONAL):
            raise ValueError("unexpected or missing archive entries")
        blobs={}
        for i in infos:
            if not safe_name(i.filename) or i.is_dir() or stat.S_ISLNK(i.external_attr>>16) or i.flag_bits&1:
                raise ValueError("unsafe archive entry")
            raw=z.read(i)
            if len(raw)!=i.file_size:
                raise ValueError("archive length mismatch")
            blobs[i.filename]=raw
        binary=blobs["fast-desktop.exe"]
        digest=sha(binary)
        if expected_sha and digest!=expected_sha:
            findings.append({"entry":"fast-desktop.exe","finding":"wrong_binary_digest"})
        for name,raw in blobs.items():
            hits=native_pe(raw) if name=="fast-desktop.exe" else content_findings(raw,public_notice=name in NOTICE_FILES)
            for hit in sorted(hits):
                findings.append({"entry":name,"finding":hit})
            if name!="fast-desktop.exe" and not raw.strip():
                findings.append({"entry":name,"finding":"empty_release_document"})
        # Require standard sha256sum syntax and verify every listed payload. At minimum
        # the binary must be listed; never allow a path to escape the archive.
        checksums={}
        for line in blobs["SHA256SUMS.txt"].decode("ascii").splitlines():
            m=re.fullmatch(r"([a-fA-F0-9]{64}) [ *]([A-Za-z0-9_./-]+)",line)
            if not m or m[2] in checksums or m[2] not in blobs or m[2]=="SHA256SUMS.txt":
                raise ValueError("malformed checksum manifest")
            checksums[m[2]]=m[1].lower()
        if checksums.get("fast-desktop.exe")!=digest:
            findings.append({"entry":"SHA256SUMS.txt","finding":"missing_or_wrong_binary_checksum"})
        for name,expected in checksums.items():
            if sha(blobs[name])!=expected:
                findings.append({"entry":"SHA256SUMS.txt","finding":"payload_checksum_mismatch"})
        # Bind documentation and third-party notices byte-for-byte to the committed
        # tree; do not silently accept arbitrary modified license/README payloads.
        if repo is not None:
            for name in REQUIRED-{"fast-desktop.exe","SHA256SUMS.txt"}:
                committed=subprocess.run(["git","-C",str(repo),"show","HEAD:"+name],stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,check=True,timeout=30).stdout
                if committed!=blobs[name]:
                    findings.append({"entry":name,"finding":"does_not_match_committed_source"})
        if "release-manifest.json" in blobs:
            manifest=json.loads(blobs["release-manifest.json"])
            if not isinstance(manifest,dict) or manifest.get("binary_sha256","").lower()!=digest:
                findings.append({"entry":"release-manifest.json","finding":"wrong_binary_digest"})
    return findings,digest


def source_findings(repo: Path, ref: str = "HEAD") -> tuple[list[dict[str,str]],str,int]:
    """Scan committed git blob payloads, never untracked/private generated outputs."""
    def git(*args: str)->bytes:
        p=subprocess.run(["git","-C",str(repo),*args],stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,check=True,timeout=30)
        return p.stdout
    if not (ref=="HEAD" or re.fullmatch("[0-9a-fA-F]{7,64}",ref)):
        raise ValueError("source revision must be HEAD or commit digest")
    revision=git("rev-parse","--verify",ref+"^{commit}").decode("ascii").strip()
    if not re.fullmatch("[0-9a-f]{40,64}",revision):
        raise ValueError("bad source revision")
    tree=git("ls-tree","-r","-l","-z",revision)
    findings=[]; total=0; examined=0
    for entry in tree.split(b"\0"):
        if not entry:
            continue
        meta,name_raw=entry.split(b"\t",1)
        mode,kind,oid,size=meta.decode("ascii").split()
        name=name_raw.decode("utf-8"); p=PurePosixPath(name)
        if not safe_name(name) or kind!="blob" or mode not in {"100644","100755"}:
            raise ValueError("unsafe git tree entry")
        if p.suffix.lower() in PRIVATE_SUFFIXES or any(x.casefold() in PRIVATE_PARTS for x in p.parts) or p.name.startswith(".env"):
            findings.append({"entry":f"source-blob-{oid[:12]}","finding":"private_artifact_type"})
        count=int(size); total+=count
        if count>MAX_ENTRY_BYTES or total>MAX_SOURCE_BYTES:
            raise ValueError("source size limit")
        raw=git("cat-file","blob",oid)
        if len(raw)!=count:
            raise ValueError("source blob size mismatch")
        for hit in sorted(content_findings(name_raw+b"\0"+raw,public_notice=name in NOTICE_FILES)):
            findings.append({"entry":f"source-blob-{oid[:12]}","finding":hit})
        examined+=1
    if examined<1:
        raise ValueError("empty source tree")
    return findings,revision,examined


def self_test()->None:
    assert "not_native_win64_pe" in native_pe(b"not an executable")
    assert "windows_user_path" in content_findings(("C:"+"/"+"Users"+"/"+"PrivateProfile/build/path").encode())
    assert "private_email" in content_findings(("private-sample"+"@gmail"+".com").encode())
    # Minimal synthetic PE headers exercise archive gate without executing anything.
    pe=bytearray(1024)
    pe[:2]=b"MZ"
    struct.pack_into("<I",pe,0x3C,128)
    pe[128:132]=b"PE\0\0"
    struct.pack_into("<HH",pe,132,0x8664,1)
    struct.pack_into("<HH",pe,148,240,2)
    struct.pack_into("<H",pe,152,0x20B)
    struct.pack_into("<I",pe,260,16)
    binary=bytes(pe)
    digest=sha(binary)
    assert not native_pe(binary)
    struct.pack_into("<II",pe,152+112+14*8,1,1)
    assert "managed_clr_directory" in native_pe(bytes(pe))
    docs={name:b"public notice" for name in REQUIRED}
    docs["fast-desktop.exe"]=binary
    docs["SHA256SUMS.txt"]=(digest+"  fast-desktop.exe\n").encode()
    def archive_with(entries:dict[str,bytes])->bytes:
        stream=io.BytesIO()
        with zipfile.ZipFile(stream,"w") as z:
            for name,raw in entries.items():
                z.writestr(name,raw)
        return stream.getvalue()
    good=archive_with(docs)
    assert zip_findings(good,digest)==([],digest)
    assert any(x["finding"]=="wrong_binary_digest" for x in zip_findings(good,"0"*64)[0])
    bad_digest=dict(docs,**{"SHA256SUMS.txt":("0"*64+"  fast-desktop.exe\n").encode()})
    assert any(x["finding"]=="missing_or_wrong_binary_checksum" for x in zip_findings(archive_with(bad_digest),digest)[0])
    for entries in (dict(docs,**{"../escape":b"x"}),{k:v for k,v in docs.items() if k!="LICENSE"},
                    dict(docs,**{"FAST-DESKTOP.EXE":binary})):
        try:
            zip_findings(archive_with(entries),None)
        except ValueError:
            pass
        else:
            raise AssertionError("unsafe or incomplete archive accepted")
    assert not safe_name("a/../b") and not safe_name("a\\b") and safe_name("README.md")


def main()->int:
    p=argparse.ArgumentParser(description=__doc__)
    t=p.add_mutually_exclusive_group(required=True)
    t.add_argument("--exe",type=Path)
    t.add_argument("--zip",type=Path)
    t.add_argument("--source-tree",type=Path)
    t.add_argument("--self-test",action="store_true")
    p.add_argument("--expected-sha256")
    p.add_argument("--source-revision",default="HEAD",help="Commit hash to scan with --source-tree (default: HEAD)")
    p.add_argument("--repo",type=Path,default=Path(__file__).resolve().parents[1],help="Committed release repo for ZIP document/notice byte matching")
    a=p.parse_args()
    try:
        expected=a.expected_sha256.lower() if a.expected_sha256 else None
        if expected and (not re.fullmatch("[0-9a-f]{64}",expected) or not (a.exe or a.zip)):
            raise ValueError("invalid expected hash")
        out={"schema":1}
        findings=[]
        if a.self_test:
            self_test();out["scope"]="self-test"
        elif a.exe:
            data=read_bounded(a.exe);digest=sha(data)
            findings=[{"entry":"fast-desktop.exe","finding":h} for h in sorted(native_pe(data))]
            if expected and digest!=expected:
                findings.append({"entry":"fast-desktop.exe","finding":"wrong_binary_digest"})
            out.update(scope="native-executable",binary_sha256=digest,binary_size=len(data))
        elif a.zip:
            data=read_bounded(a.zip,MAX_ARCHIVE_BYTES)
            findings,digest=zip_findings(data,expected,a.repo)
            out.update(scope="public-release-zip",archive_sha256=sha(data),binary_sha256=digest)
        else:
            findings,commit,count=source_findings(a.source_tree,a.source_revision)
            out.update(scope="committed-source",commit=commit,blobs_examined=count)
        out.update(status="FAIL" if findings else "PASS",findings=findings)
        print(json.dumps(out))
        return int(bool(findings))
    except (OSError,ValueError,zipfile.BadZipFile,AssertionError,subprocess.SubprocessError,RuntimeError,TypeError):
        # Avoid leaking local paths or secret values from exception text.
        print(json.dumps({"schema":1,"scope":"rust-release-privacy","status":"FAIL","error":"invalid, unsafe or unreadable input"}))
        return 1


if __name__=="__main__":
    sys.exit(main())

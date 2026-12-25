"""Read-only privacy checks for a local preview executable or ZIP (no GUI)."""
from __future__ import annotations

import argparse
import json
from pathlib import Path, PurePosixPath
import re
import stat
import struct
import sys
import zipfile

MAX_ENTRY_BYTES = 64 * 1024 * 1024
MAX_ARCHIVE_BYTES = 256 * 1024 * 1024
REQUIRED_ZIP = {
    "README.md", "SECURITY.md", "CONTRIBUTING.md", "fast-desktop.csproj",
    "global.json", "packages.lock.json", "build.ps1",
    "create_package.ps1", "verify_release_evidence.ps1",
    ".github/workflows/windows-ci.yml",
    "docs/VERIFICATION.md", "docs/media/fast-desktop-hero.svg",
    "tests/test_package_privacy.py", "tests/test_gesture_contracts.py",
    "tests/test_gesture_gui.py", "tests/test_manual_observe.py",
    "tests/test_manual_gestures.py", "tests/test_manual_browser.py",
    "tests/ManualGestureFixture/ManualGestureFixture.csproj", "tests/ManualGestureFixture/Program.cs",
    "tests/test_invalid_matrix.py", "tests/test_ipc_repeat.py", "tests/test_modifier_guard.ps1",
    "tests/TestFixture/TestFixture.csproj", "tests/TestFixture/Program.cs",
    "tests/ManualFixture.ps1", "tests/sdk-client/package.json",
    "tests/sdk-client/package-lock.json", "tests/sdk-client/smoke.mjs",
    "tests/sdk-client/stress.mjs", "tests/IpcStressHarness/Program.cs",
    "tests/IpcStressHarness/IpcStressHarness.csproj",
    "candidate/fast-desktop.exe", "candidate/build-manifest.json",
    "candidate/non-gui.json",
}
# One public CI path is inherited unchanged from the pinned Microsoft
# .NET 10.0.16 Windows x64 apphost in SDK 10.0.405. Confirmed by comparing
# the RSDS identifier, age and complete path with the SDK's own apphost.exe
# (SHA-256 ae8f9f4deaf8ccbcac32d7513062d3847d14a7b46cbd883bd2edd6afa5d49796).
# This allowlist is exact, not a wildcard for private absolute PDB paths.
PINNED_APPHOST_CODEVIEW = (
    bytes.fromhex("525344534908e2700468f34d9aec15c9155a6e7201000000")
    + rb"C:\a\_work\1\s\src\runtime\artifacts\obj\win-x64.Release\corehost\apphost\standalone\apphost.pdb"
    + b"\0"
)


def is_pinned_upstream_codeview(record: bytes) -> bool:
    return record == PINNED_APPHOST_CODEVIEW


PATTERNS = {
    # Permit lexical public/placeholder paths, not an actual user home.
    "windows_user_path": re.compile(
        r"(?i)[A-Z]:[/\\]+(?:Users|Documents and Settings)[/\\]+"
        r"(?!(?:Public|Default|<[^>]+>|%[^%]+%)[/\\])[^\x00\r\n\s/\\<>{}%]+"
    ),
    "posix_user_path": re.compile(
        r"(?i)(?:^|[\x00\s'\"])/(?:home|Users)/[^/\x00\r\n\s<>{}%]+"
    ),
    "private_key": re.compile(
        r"-----BEGIN (?:RSA |EC |OPENSSH |DSA |ENCRYPTED )?PRIVATE KEY-----"
    ),
    "common_token": re.compile(
        r"(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,}"
        r"|sk-(?:proj-)?[A-Za-z0-9_-]{30,}|AIza[A-Za-z0-9_-]{35}"
        r"|AKIA[A-Z0-9]{16})"
    ),
}


def codeview_paths(data: bytes) -> list[str]:
    """Read PE debug directory; return absolute CodeView PDB path flags only."""
    problems = []
    if not data.startswith(b"MZ"):
        return ["invalid_pe"]
    try:
        pe_offset = struct.unpack_from("<I", data, 0x3C)[0]
        if data[pe_offset:pe_offset + 4] != b"PE\0\0":
            raise ValueError("Not a PE")
        coff = pe_offset + 4
        count = struct.unpack_from("<H", data, coff + 2)[0]
        optional_size = struct.unpack_from("<H", data, coff + 16)[0]
        optional = coff + 20
        magic = struct.unpack_from("<H", data, optional)[0]
        if magic not in (0x10B, 0x20B):
            raise ValueError("Unsupported optional header")
        directories = optional + (96 if magic == 0x10B else 112)
        num_dirs = struct.unpack_from("<I", data, directories - 4)[0]
        if num_dirs <= 6:
            return []
        if directories + 7 * 8 > optional + optional_size:
            raise ValueError("Truncated data directories")
        debug_rva, debug_size = struct.unpack_from("<II", data, directories + 6 * 8)
        if not debug_rva and not debug_size:
            return []
        if not debug_rva or not debug_size or debug_size % 28:
            raise ValueError("Invalid debug directory")
        section_start = optional + optional_size
        debug_off = None
        for idx in range(count):
            off = section_start + 40 * idx
            _, virtual, raw_size, raw_ptr = struct.unpack_from("<IIII", data, off + 8)
            if virtual <= debug_rva and debug_rva + debug_size <= virtual + raw_size:
                debug_off = raw_ptr + (debug_rva - virtual)
                break
        if debug_off is None or debug_off + debug_size > len(data):
            raise ValueError("Debug directory outside file")
        for off in range(debug_off, debug_off + debug_size, 28):
            _, _, _, _, kind, size, _, ptr = struct.unpack_from("<IIHHIIII", data, off)
            if kind != 2:
                continue
            if ptr + size > len(data):
                raise ValueError("Truncated CodeView record")
            record = data[ptr:ptr + size]
            if record.startswith(b"RSDS"):
                pdb = record[24:]
            elif record.startswith(b"NB10"):
                pdb = record[16:]
            else:
                continue
            path = pdb.split(b"\0", 1)[0].decode("latin-1")
            if re.match(r"^(?:[A-Za-z]:[/\\]|[/\\])", path):
                if not is_pinned_upstream_codeview(record):
                    problems.append("absolute_codeview_path")
    except (struct.error, ValueError):
        problems.append("invalid_pe_debug_directory")
    return problems


def scan_content(data: bytes, *, pe: bool = False) -> list[str]:
    # Latin-1 covers ASCII embedded in PE/bundle bytes; both UTF-16 alignments
    # catch embedded wide strings. Never print matched secret or path values.
    views = [data.decode("latin-1")]
    if pe or b"\x00" in data:
        views.extend(data[i:].decode("utf-16-le", errors="ignore") for i in (0, 1))
    hits = [name for name, pattern in PATTERNS.items()
            if any(pattern.search(view) for view in views)]
    if pe:
        hits.extend(codeview_paths(data))
    return sorted(set(hits))


def scan_zip(path: Path) -> list[dict[str, str]]:
    findings = []
    with zipfile.ZipFile(path) as archive:
        infos = archive.infolist()
        if sum(i.file_size for i in infos) > MAX_ARCHIVE_BYTES:
            raise ValueError("Archive exceeds review size limit")
        if any(i.file_size > MAX_ENTRY_BYTES for i in infos):
            raise ValueError("Archive contains an oversized entry")
        names = [i.filename for i in infos]
        if len({n.casefold() for n in names}) != len(names):
            raise ValueError("Duplicate archive entry (case-insensitive)")
        missing = REQUIRED_ZIP - set(names)
        if missing:
            raise ValueError("Missing required entries: " + ", ".join(sorted(missing)))
        if archive.testzip() is not None:
            raise ValueError("Archive CRC failure")
        for info in infos:
            name = info.filename
            p = PurePosixPath(name)
            if (p.is_absolute() or ".." in p.parts or "\\" in name or ":" in name
                    or stat.S_ISLNK(info.external_attr >> 16)):
                raise ValueError("Unsafe archive entry name or symlink")
            if info.is_dir():
                continue
            if p.suffix.lower() in {".pdb", ".pem", ".key"} or p.name == ".env":
                findings.append({"entry": name, "finding": "private_artifact_type"})
            for hit in scan_content(archive.read(info), pe=p.suffix.lower() == ".exe"):
                findings.append({"entry": name, "finding": hit})
    return findings


def self_test() -> None:
    sample = "C:" + "\\Users\\Example Person\\build\\file.pdb"
    assert "windows_user_path" in scan_content(sample.encode())
    assert "windows_user_path" in scan_content(b"X" + sample.encode("utf-16-le"))
    assert not scan_content(b"C:/path/to/fresh-build/fast-desktop.exe")
    assert "common_token" in scan_content(("gh" + "p_" + "Z" * 36).encode())
    assert "private_key" in scan_content(("-----BEGIN " + "PRIVATE KEY-----").encode())
    assert "invalid_pe" in scan_content(b"dummy", pe=True)
    assert is_pinned_upstream_codeview(PINNED_APPHOST_CODEVIEW)
    assert not is_pinned_upstream_codeview(
        PINNED_APPHOST_CODEVIEW[:4] + b"X" + PINNED_APPHOST_CODEVIEW[5:])
    assert not is_pinned_upstream_codeview(
        PINNED_APPHOST_CODEVIEW.replace(b"apphost.pdb", b"other.pdb"))



def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("--exe", type=Path)
    target.add_argument("--zip", type=Path)
    target.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    try:
        if args.self_test:
            self_test()
            findings = []
            scope = "self-test"
        elif args.exe:
            if args.exe.stat().st_size > MAX_ENTRY_BYTES:
                raise ValueError("Executable exceeds review size limit")
            findings = [{"entry": args.exe.name, "finding": hit}
                        for hit in scan_content(args.exe.read_bytes(), pe=True)]
            scope = "executable"
        else:
            findings = scan_zip(args.zip)
            scope = "archive"
        print(json.dumps({"scope": scope, "status": "FAIL" if findings else "PASS",
                          "findings": findings}))
        return int(bool(findings))
    except (OSError, ValueError, zipfile.BadZipFile, AssertionError):
        # Do not echo OS errors: they can contain an absolute private path.
        print(json.dumps({"scope": "privacy-check", "status": "FAIL",
                          "error": "missing, malformed or unsafe input"}))
        return 1


if __name__ == "__main__":
    sys.exit(main())

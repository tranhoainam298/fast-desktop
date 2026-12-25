# Test scope and safety

The default suite runs strictly non-GUI protocol and isolated IPC assertions:

    pwsh -File tests/run_all_tests.ps1 -ExePath <published-executable> -OutputDir <new-output-directory>

It requires Windows, Python 3 standard library, a built candidate, and no running
Fast Desktop daemon in the current scoped session. It starts only owned
short-lived MCP/CLI subprocesses and the pure `--ipc-self-test` test seam. The
only valid tool call is read-only status, guarded by scoped pipe checks;
no focus, pointer, keyboard, screenshot or actual UI operation is sent.

It writes `test_results.json` with the executable SHA-256, named per-check
status, UTC times and actual details. Existing evidence files are never
overwritten. Framework-dependent builds also record hashes of companion files.
Any failed assertion or missing evidence returns a nonzero exit code. A
non-GUI pass does not prove interactive GUI, cross-account ACL enforcement,
focus under competing applications, CLI integration in other clients, or
end-to-end agent performance.

## Optional isolated GUI smoke

Only an operator in a disposable Windows VM with no active user's work or
sensitive data can opt in. The flags are an operator assertion, not a
technical guarantee that the machine is isolated. Never run this on a normal
desktop.

1. Build `tests/TestFixture/TestFixture.csproj` using the .NET 10 SDK.
2. Stop any Fast Desktop daemon normally (do not kill unrelated processes).
3. Set `FAST_DESKTOP_GUI_TEST_ISOLATED_VM=1` in the isolated VM.
4. Run:

       python -B tests/test_gesture_gui.py --ack-isolated-desktop --exe <published-executable> --fixture <built-TestFixture.exe> --evidence <new-evidence.json>

The harness launches only its own fixture/daemon, checks exact unique title,
PID, HWND and foreground before UIA interaction, and requires a physical
fixture state change on the one button action. It stops only its own PIDs.
It does not establish comprehensive desktop safety or production readiness.

The historical mutation runner is retired (it overwrote installed files and
ran live GUI tests). No previous counts are claimed as current release proof.

## Benchmark

    pwsh -File benchmarks/run_final_benchmarks.ps1 -ExePath <published-executable> -EvidencePath <new-file.json>

Measures only warm-process MCP stdio ping and tool-list round trips (30 samples
plus warm-up by default), not desktop action latency or agent end-to-end speed.

## Opt-in visible fixture smoke (not isolated GUI gate)

```powershell
python -B tests/test_manual_observe.py --ack-visible-demo --exe artifacts/local-preview/fast-desktop.exe --evidence artifacts/local-preview/manual-observe.json
```

Only run when authorized to display a disposable test window. Two independent MCP clients read its bounded accessibility snapshot; one invokes a single fixture button while the other verifies the changed state. A synthetic password/edit canary must not appear in results. The fixture self-minimizes, checks both observation and input are rejected, and verifies safe restoration. The test stops its own processes and will not bypass Windows foreground policy. Use a fresh evidence path for each run. This is a narrow manual smoke, not full isolated GUI release certification.

## Comprehensive preview tests

Run only with no candidate daemon for non-GUI checks:

```powershell
python -B tests/test_invalid_matrix.py --ack-no-daemon --exe artifacts/local-preview/fast-desktop.exe --evidence artifacts/local-preview/input-matrix.json
python -B tests/test_ipc_repeat.py --exe artifacts/local-preview/fast-desktop.exe --evidence artifacts/local-preview/ipc-repeat-stress.json --workers 4 --runs 40
python -B tests/test_rust_release_privacy.py --self-test
python -B tests/test_rust_release_privacy.py --exe artifacts/local-preview/fast-desktop.exe --expected-sha256 <sha>
```

Visible, opt-in scratch fixtures (no personal data; never run concurrently against one physical desktop):

```powershell
dotnet build tests/ManualGestureFixture/ManualGestureFixture.csproj -c Release -warnaserror
python -B tests/test_manual_gestures.py --ack-visible-demo --exe artifacts/local-preview/fast-desktop.exe --fixture tests/ManualGestureFixture/bin/Release/net10.0-windows/ManualGestureFixture.exe --evidence artifacts/local-preview/gesture-matrix.json
python -B tests/test_manual_browser.py --ack-visible-demo --exe artifacts/local-preview/fast-desktop.exe --chrome <absolute-chrome-exe> --evidence artifacts/local-preview/browser-loopback.json
python -B tests/test_manual_desktop_apps.py --ack-visible-demo --exe artifacts/local-preview/fast-desktop.exe --evidence artifacts/local-preview/desktop-apps.json
```

Optional Office smoke requires locally installed Word/Excel and existing python-docx/openpyxl packages. It creates two new test documents and independently verifies saved values: use `tests/test_manual_office.py --ack-visible-demo --exe <candidate.exe> --office-dir <office-install-directory> --evidence <fresh-json>`. These are exploratory app compatibility checks, not universal UIA certification. If Calculator captures a targeted image, review it locally and clean only that unique test PNG; do not share raw desktop captures.

The .NET 10 SDK is required only to build optional WinForms **test fixtures**; it is not needed to run the standalone Rust product. `--identity-selector` and `--identity-target` exercise the Rust HWND/PID targeting and mismatched-PID refusal. `test_manual_public_sites.py` visits public pages in a fresh disposable Chrome profile; it does not sign in or write account data.

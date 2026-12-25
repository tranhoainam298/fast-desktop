<h1 align="center">Fast Desktop</h1>

<p align="center">
  <img src="docs/media/fast-desktop-hero.svg" alt="Fast Desktop architecture: a trusted local MCP bridge, authorized resident daemon, and Windows desktop." width="100%">
</p>

<p align="center">
  <strong>Native Windows desktop control for local MCP agents.</strong><br>
  Inspect a window, act on it, capture the result. Keep desktop access local and explicit.
</p>

<p align="center">
  <a href="#quickstart">Quickstart</a> ·
  <a href="#what-can-it-do">Tools</a> ·
  <a href="#observe-act-verify">Workflow</a> ·
  <a href="#how-it-works">Architecture</a> ·
  <a href="#measured-results">Results</a> ·
  <a href="#safety-and-limits">Safety</a> ·
  <a href="#documentation">Docs</a>
</p>

> [!IMPORTANT]
> **2.4.0-preview.1 — Windows x64.** The verified-08 build passes all 14 public tools in controlled, real desktop tests, plus protocol and release checks. This is a preview, not a stable or production-certified release. Full isolated GUI regression remains open. Source is MIT-licensed.

## Why Fast Desktop?

**Give an AI agent a real Windows desktop toolkit, not just a screenshot and a guess.**

| | The difference |
| :--- | :--- |
| **Fast local control** | Native Win32 input and a persistent Windows UI Automation worker, not one heavyweight process per command. Warm `tools/list` p50 ~0.20 ms; observed warm UIA round-trip p50 ~47 ms on the tested fixture. |
| **Less visual overhead** | Read a compact, bounded control snapshot first; capture pixels only when needed. Default 24 visited nodes, about 2.6 KB JSON in the test — not a guaranteed token count. |
| **14 practical tools** | Focus, inspect, click, Unicode typing, key combinations, drag, swipe, scroll, browser navigation, UIA invocation, screenshots, batches and diagnostics. |
| **Multi-agent, one safe input lane** | Concurrent MCP clients share a local daemon with serialized actions and target checks. Two independent effect requests were counted exactly once each in the fixture. |
| **Verified, not advertised** | 35 live fixture checks, 316 invalid requests, 840 IPC repeat assertions and 800 SDK requests passed for the exact reviewed binary. |
| **Local and permission-aware** | No cloud desktop, remote HTTP service or API key required by this tool. No automatic focus bypass, hidden startup service or clipboard overwrite. |

**MIT-licensed source · Windows x64 · Local MCP over stdio · Preview 08**

## What can it do?

Fast Desktop is a C# / Win32 automation bridge for trusted local MCP clients. A resident daemon executes approved desktop operations in the user's interactive Windows session; the client speaks JSON-RPC over stdio.

| Capability | What the agent can request |
| :--- | :--- |
| **Observe** | Discover bounded UI Automation control names, state and geometry; list windows, check daemon status, or capture an explicit target. |
| **Target** | Focus an unambiguous window and invoke a uniquely identified UI Automation control. |
| **Interact** | Click, drag, scroll, swipe, type Unicode text, and send key combinations. |
| **Navigate** | Dispatch an HTTP(S) URL to the intended browser; inspect whether loading was verified. |
| **Sequence** | Run an ordered batch of up to 50 structurally validated actions under a shared deadline. |

MCP tool names use the `fast_desktop_` prefix. The verified-08 binary advertises **14 tools**, including the new inspect_window. Always discover the running schema. Legacy MCP 2024-11-05 and modern 2026-07-28 discovery have been exercised with the official JavaScript MCP SDK. This does not establish compatibility with every real agent host.

## Quickstart

### Easiest: paste one prompt into your local AI agent

Works as instructions for a trusted **local** coding agent that can run Windows commands and configure an MCP client. It is not a remote service or a permission bypass.

```text
Set up Fast Desktop from https://github.com/tranhoainam298/fast-desktop
on my Windows x64 machine. Read README.md and SECURITY.md first.
Check Git, PowerShell 7 and the pinned .NET 10 SDK; if any prerequisite is
missing, tell me what I need to install or use the official vendor setup
with my permission. Clone the repo into a new workspace, build a fresh
preview using build.ps1, verify the binary with the privacy scanner and
run the non-GUI contracts. Use dist/scripts/install.ps1 to generate the
stdio MCP configuration for my local client; preserve my existing config
and do not overwrite any installed binary. Ask before changing the MCP
configuration or starting desktop control. Start the authorized local
daemon, connect the client, and verify status and tools/list. Report the
actual build path and a safe test result. Do not elevate privileges,
expose ports, or automate unrelated windows.
```

The agent needs a local execution environment and an MCP client that supports stdio. A hosted chat alone cannot access your Windows desktop.

### Manual setup (one build command, then connect)

If the prerequisites below are already installed, open PowerShell 7 in a workspace with Git:

```powershell
git clone https://github.com/tranhoainam298/fast-desktop.git; if ($LASTEXITCODE -eq 0) { Set-Location fast-desktop; pwsh -File ./build.ps1 -OutputDirectory artifacts/local-preview; if ($LASTEXITCODE -eq 0) { pwsh -File ./dist/scripts/install.ps1 -ExePath (Resolve-Path ./artifacts/local-preview/fast-desktop.exe).Path } }
```

This builds the preview and prints the JSON/TOML snippets to merge into your own client. It deliberately does not silently change the client, start the daemon, or replace an existing installation.

### 1. Build from source

Requirements: Windows x64 with an authorized interactive desktop, [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows), the pinned **.NET 10 SDK 10.0.405**, and .NET 10 Windows Desktop Runtime (10.0.16 or compatible supported patch). Python 3 is needed for contract tests. The build uses the reviewed NuGet lockfile and produces a framework-dependent executable.

From your trusted source checkout:

```powershell
dotnet --version
pwsh -File ./build.ps1 -OutputDirectory artifacts/local-preview
```

Use a **fresh** output directory. The build writes `fast-desktop.exe` and a hash-bound `build-manifest.json`. It never replaces an installed executable.

### 2. Start the local daemon

In an authorized interactive Windows session, deliberately launch it:

```powershell
$exe = (Resolve-Path ./artifacts/local-preview/fast-desktop.exe).Path
& $exe daemon
```

Keep that terminal open. Do not elevate to administrator or expose the daemon to a network.

### 3. Inspect before acting

In a second terminal, from the same checkout:

```powershell
$exe = (Resolve-Path ./artifacts/local-preview/fast-desktop.exe).Path
& $exe status
& $exe list
```

These commands inspect the daemon and visible windows; they do not send mouse or keyboard input. You can also run the read-only doctor to check the executable hash, Windows architecture, daemon version and advertised action capabilities without listing window titles or capturing the screen:

```powershell
pwsh -File ./dist/scripts/doctor.ps1 -ExePath $exe
```

Doctor does not start a daemon or edit settings. Verify the exact intended window before requesting a GUI action.

### 4. Connect a trusted MCP client

Print portable config examples, without modifying any user settings:

```powershell
pwsh -File ./dist/scripts/install.ps1 -ExePath $exe
```

For a client that accepts JSON stdio configuration, the entry looks like this:

```json
{
  "mcpServers": {
    "fast-desktop": {
      "command": "C:/path/to/fresh-build/fast-desktop.exe",
      "args": ["--mcp"]
    }
  }
}
```

Replace the example path with your verified executable. Manually merge only your new entry. Reconnect the client and inspect its actual `tools/list` first. Stop the daemon with Ctrl+C when finished.

[Codex and other local clients](docs/MCP_INTEGRATION.md) · [Troubleshooting](docs/TROUBLESHOOTING.md) · [Security policy](SECURITY.md)

## Just tell your agent what to do

Once connected, you don't need to memorize tool JSON. Ask in the same natural language you normally use:

- **Browse:** "Open YouTube in my test browser, search for League of Legends highlights, then scroll down once. Tell me what changed."
- **Excel:** "Open my test workbook, write 123 in A1, save the file and verify it. Do not edit my other workbooks."
- **Word:** "Open this scratch document, type a short Vietnamese paragraph, save and verify it."
- **File Explorer:** "Open this folder, navigate to its subfolder, and show me the result. Do not delete or move files."
- **Inspect:** "Read the controls in this active window. Use a targeted screenshot only if the accessibility tree cannot identify the control."

Ask the agent to confirm the intended window and independently verify results. The local MCP host supplies permission; requests involving payments, posting, deletion, or other sensitive actions still require appropriate authorization. Multiple agents can submit requests at once, but one physical desktop has a single foreground input lane.

## Observe, act, verify

A safe workflow starts from state, not coordinates. For example, in a disposable test window with a known button, a trusted MCP client can use these actual tool argument shapes:

| Step | Tool | Example arguments |
| :--- | :--- | :--- |
| Observe | `fast_desktop_list_windows` | `{}` |
| Confirm target and focus | `fast_desktop_focus` | `{"query":"My Test Window"}` |
| Inspect controls | `fast_desktop_inspect_window` | `{"window":"My Test Window","maxNodes":24,"maxDepth":3,"timeoutMs":1500}` |
| Act on the authorized fixture | `fast_desktop_click_element` | `{"window":"My Test Window","element":"Run test"}` |
| Verify control state | `fast_desktop_inspect_window` | `{"window":"My Test Window","maxNodes":24,"maxDepth":3}` |

The window and button names are illustrative: replace them with uniquely identified controls from your authorized test fixture, and inspect each response before proceeding. Check the intended effect independently. If the running build advertises `fast_desktop_inspect_window`, it can help discover accessible controls in the foreground window; support and coverage depend on the build and accessibility provider. Otherwise, inspect an explicitly targeted screenshot and map its image coordinates correctly before any input.

In a build that advertises the inspection capability, an explicitly authorized, unique **foreground** fixture can also be inspected from the CLI:

```powershell
& $exe inspect-window 'Exact unique title' 24 3 1500
```

The default is 24 visited nodes and depth 3; expand only when the snapshot is truncated or insufficient. The hard limits are 128 visited nodes, depth 8 and 1,500 ms timeout. The root and non-emitted nodes count toward the visit budget. This is a bounded read-only accessibility snapshot, not permission to act on every returned control. Confirm the actual build capability first.

### Token-conscious by design

Discover tools once per connection, avoid repeated full window lists, and start with a small read-only UIA snapshot instead of a series of screenshots. Use a targeted screenshot only for visually complex or inaccessible controls. Re-observe after a meaningful state change; batch short known-safe sequences, not blind retries. The UIA snapshot omits editable values, document text and password subtrees. These bounds reduce unnecessary payload, but no fixed token or end-to-end speed saving is claimed: model tokenization and UI provider latency vary.

Do not infer a successful click from dispatch status alone. If the target changes, a permission is not granted, or the operation times out with uncertain outcome, stop and re-observe. See [targeting and image geometry](docs/MCP_INTEGRATION.md).

## How it works

```text
Trusted local MCP client
         │  JSON-RPC / stdio
         ▼
Fast Desktop bridge (--mcp)
         │  local named pipe
         ▼
Authorized resident daemon
         │  bounded queue / shared deadlines
         ▼
Win32 + isolated UI Automation worker
         │
         ▼
Interactive Windows desktop
```

The client and desktop worker are separate processes. Requests pass bounded validation and scheduling, and desktop work is serialized. A missing authorized daemon fails closed rather than silently falling back to local input.

**Dispatch is not completion.** A queued request may expire without executing. A native action may already have started when the caller times out. An uncertain outcome requires observing the target again, not replaying the input. If a UIA worker cannot be confirmed exited, the daemon quarantines desktop actions for its lifetime; status and window listing remain diagnostic. Do not restart before manually checking prior effects.

[Architecture details](docs/ARCHITECTURE.md) · [MCP integration](docs/MCP_INTEGRATION.md)

## Measured results

Actual measurements from the **verified-08 preview binary**, December 25, 2026. The full report identifies the executable SHA-256 and test scope. These results do not transfer automatically to future builds.

| Check | Observed result |
| :--- | :--- |
| Fresh locked .NET 10 Release build | Passed, warnings-as-errors |
| Non-GUI MCP/CLI regression groups | **24/24** passed |
| Nested IPC self-test | **21/21** passed; **840/840** assertions over 40 repeat runs |
| Malformed-input matrix | **316/316** rejected across 14 tools and both MCP eras |
| Modifier predicate (pure, no native input) | **25/25** passed |
| Official MCP SDK negotiation | **3/3** modes passed; all 14 tools advertised |
| Independent stdio SDK stress | **800/800** requests passed, 0 errors |
| Real fixture matrix (all 14 tools) | **21/21 + 9/9 + 5/5** checks across owned WinForms and Chrome |
| Executable / archive privacy scan | Exact tested candidate passes; no local developer PDB path |
| Hash-bound preview gate | Passed; binary and source match tested manifest |

The eight-client stdio stress run (100 `tools/list` requests each, four in flight per client) measured:

| p50 | p95 | Max | Aggregate wall time |
| ---: | ---: | ---: | ---: |
| 6.81 ms | 20.75 ms | 143.47 ms | 545.24 ms |

Warm single-client stdio ping p50/p95: 0.049/0.072 ms; tools/list p50/p95: 0.201/0.382 ms (30 measured samples each).

These are local **protocol-only** measurements, not native desktop input speed, shared GUI throughput, or an agent end-to-end latency guarantee.

### Real desktop tools (verified-08)

**All 14 public tools exercised** across 35 checks: controlled gestures (21), two-client UIA (9), and Chrome loopback navigation (5). Verified actual Vietnamese + emoji typing, key combinations, clicks, drag/swipe, vertical + horizontal scrolling, batch stop-on-error, PNG CRC/dimensions, path traversal/overwrite rejection, and nine minimized-window actions refused. Clipboard sequence stayed unchanged during typing and navigation; contents were never read. Two independent MCP clients submitted effects concurrently onto one owned fixture; independently observed exactly two invocations, one per request.

30 warm UIA observations through MCP: action p50/p95 **45.0/57.0 ms**, round-trip **46.9/58.3 ms**. Two sample snapshots were 2,580 and 2,579 UTF-8 bytes; the default visits at most 24 nodes (not a token count). UI providers and cold startup vary; no universal latency guarantee.

| Real app | Verified outcome |
| :--- | :--- |
| WinForms | All native input/observation/capture paths above |
| Chrome | New empty profile navigated to owned loopback page; independent HTTP request and exact new title confirmed |
| Notepad | Unicode text in a scratch document saved and independently read back; UIA returned 6 controls |
| File Explorer | Opened a new scratch folder and navigated to its child; UIA observation unavailable, keyboard path succeeded |
| Word | Edited and saved a new synthetic DOCX, independently parsed matching text; UIA 24 controls |
| Excel | Edited and saved a new synthetic XLSX, independently parsed matching cell; UIA 60 controls |
| Calculator | Provider exposed only 3 controls; no calculator button selectors; key/foreground attempts refused. Full operation not verified |

One desktop **does not provide parallel physical input across apps**. Independent clients can submit concurrently; the daemon serializes actions and checks the live target. A minimized window can still have a transient OS foreground flag; both `IsForeground` and **not** `IsMinimized` must hold. Separate workflows need coordination and re-observation, not forced foreground tricks.

See [test instructions](tests/README.md) for the explicit opt-in visible fixture and optional app checks; automated CI never controls the user's desktop.

### Earlier controlled desktop demonstrations (verified-04)

- A fresh owned test window was matched by exact identity, focus verified, and its UIA button invoked. Independent fixture state recorded exactly **one** activation and the label `PASS`.
- Temporary, logged-out Chrome profiles navigated to YouTube search and TikTok Explore and scrolled visible content. Targeted screenshots confirmed the page changes. One changing target was safely rejected rather than blindly retried.

These demonstrations use the previous verified-04 preview build and do not publish private screen pixels. They are useful evidence of a working local path, **not** a substitute for isolated GUI regression.

[Full verification and caveats](docs/VERIFICATION.md) · [Benchmark methodology](docs/PERFORMANCE.md)

## Reproduce the proof

On a clean test Windows runner **with no Fast Desktop daemon running**, after the build above:

```powershell
python -B tests/test_gesture_contracts.py --exe artifacts/local-preview/fast-desktop.exe --evidence artifacts/local-preview/non-gui.json
if ($LASTEXITCODE -ne 0) { throw "Contract suite failed" }

& ./artifacts/local-preview/fast-desktop.exe --ipc-self-test
if ($LASTEXITCODE -ne 0) { throw "IPC self-test failed" }

pwsh -File ./verify_release_evidence.ps1 -Preview -BuildDirectory artifacts/local-preview -TestEvidence artifacts/local-preview/non-gui.json
```

The preview gate verifies source and binary hashes, fresh evidence, and each mandatory assertion. The [independent SDK suite](tests/sdk-client/README.md) and [IPC stress harness](tests/IpcStressHarness/README.md) provide additional checks. CI describes unattended non-GUI validation; a GitHub-hosted run has not yet been observed here.

## Safety and limits

- **Local and authorized.** Stdio and a local named pipe; no HTTP server, public daemon, background service, or privilege-elevation workflow.
- **Input is powerful.** Multiple clients still share one desktop. Batch ordering is not a transaction, and input cannot be rolled back. Static validation does not establish live target state or consent.
- **Protect screenshots.** An explicit target is required. Fullscreen is an explicit choice, not a fallback. Keep local images and logs private.
- **Preview scope.** Full isolated GUI regression, cross-account/remote IPC isolation, broad independent-workflow contention, multiple physical monitors, and specific agent-host integration remain unverified. The split trailing-frame receipt was also inconclusive in the exact-source IPC harness.

Read [SECURITY.md](SECURITY.md) before connecting a client. Do not bypass permission or sandbox boundaries to make a request work.

## Documentation

| Start here | Learn more |
| :--- | :--- |
| [Integration and usage](docs/MCP_INTEGRATION.md) | Local MCP setup, tool discovery, targeting and errors |
| [Architecture](docs/ARCHITECTURE.md) | Source layout, IPC and desktop trust boundaries |
| [Verification report](docs/VERIFICATION.md) | Measured results, evidence and remaining gaps |
| [Performance](docs/PERFORMANCE.md) | What is measured and why |
| [Troubleshooting](docs/TROUBLESHOOTING.md) | Build, focus, timeout and connection problems |
| [Release checklist](docs/RELEASING.md) | Gates for a stable release |
| [Contributing](CONTRIBUTING.md) | Changes, test expectations and contribution scope |

## Licensing

Released under the [MIT License](LICENSE) at the repository owner's direction. Dependencies and third-party material retain their own licenses. See [source provenance](docs/PROVENANCE.md).

**If Fast Desktop helps you, give the repository a ⭐.**

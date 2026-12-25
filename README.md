<h1 align="center">Fast Desktop</h1>

<p align="center">
  <img src="docs/media/fast-desktop-hero.svg" alt="Fast Desktop: a local MCP bridge to the Windows desktop" width="100%">
</p>

<p align="center"><strong>Real Windows control for AI agents. Native Rust. One executable.</strong></p>

<p align="center">
  <a href="https://github.com/tranhoainam298/fast-desktop/releases/tag/v2.5.0-alpha.1"><img alt="Download Windows preview" src="https://img.shields.io/badge/Download-Windows%20x64-0078D4?style=for-the-badge"></a>
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/License-MIT-22C55E?style=for-the-badge"></a>
  <img alt="Rust" src="https://img.shields.io/badge/Rust-native-CE422B?style=for-the-badge">
  <img alt="MCP 14 tools" src="https://img.shields.io/badge/MCP-14%20tools-0EA5E9?style=for-the-badge">
</p>

<p align="center">
  <a href="#why-fast-desktop">Why Fast Desktop</a> &nbsp;|&nbsp;
  <a href="#quickstart">Quickstart</a> &nbsp;|&nbsp;
  <a href="#fourteen-mcp-tools">Tools</a> &nbsp;|&nbsp;
  <a href="#measured-not-guessed">Benchmarks</a> &nbsp;|&nbsp;
  <a href="SECURITY.md">Security</a>
</p>

Fast Desktop turns a trusted local **Model Context Protocol (MCP)** client into a native Windows desktop automation agent. Inspect accessible controls, click and type, navigate applications, and verify what actually changed. No .NET runtime, cloud desktop or Fast Desktop API key is required.

> **2.5.0-alpha.1 / Windows x64.** The Rust edition has passed controlled protocol and live desktop checks. It remains a preview, not a stable security certification.

## Why Fast Desktop?

### Native Rust, small deployment

A single native executable connects MCP to Win32, GDI and Windows UI Automation. No Electron shell, Python runtime or .NET installation is needed to run Fast Desktop itself. The tested standalone binary was approximately **1.26 MiB**. A local client can connect over stdio while the explicitly started daemon handles desktop operations.

### Fast by design, with concrete measurements

The Rust implementation caches immutable tool schemas and avoids repeated serialization work. On the measured sequential tools/list workload, the median protocol request was **0.078 ms**, versus **0.209 ms** in the earlier C# build. That is **2.69x** faster for this benchmark, not a blanket speed claim. Desktop/provider latency and model reasoning still matter.

### Observe controls, not just pixels

A bounded UI Automation snapshot can return accessible control labels, states and geometry without requiring a screenshot at each step. Start with a small snapshot, expand only if needed, and capture pixels for visually complex or inaccessible controls. Two observations in the reviewed Rust fixture measured 2,426 and 2,435 UTF-8 bytes of JSON; size depends on the application. No fixed token reduction is promised.

### Native desktop actions beyond browser automation

| Area | Example capabilities |
| :--- | :--- |
| **Windows applications** | Focus exact windows, discover controls, invoke eligible buttons, and verify state |
| **Input** | Unicode text, keyboard shortcuts, clicks, drag, swipe, horizontal and vertical scroll |
| **Visual** | Capture a uniquely identified foreground window, resize PNG, map image coordinates to screen coordinates |
| **Navigation** | Dispatch valid HTTP(S) URLs to the intended browser and check the result |
| **Sequences** | Preflight and execute ordered batches, with deadlines and stop-on-uncertain-outcome behavior |

### Multiple agents, one coordinated desktop

Concurrent connections are supported through a bounded local request path. Physical input is serialized rather than sent by independent agents at the same instant. The SDK stress test completed **800/800** requests across eight independent MCP clients; a separate live fixture verified one client's action and the independently observed result from another client. This is shared desktop coordination, not eight virtual desktops or atomic workflows.

### Explicit local trust boundary

The bridge uses local stdio and a user/session-scoped named pipe. Missing daemon, invalid inputs, ambiguous targets and disallowed foreground state fail closed. Use a PID-bound `hwnd:<Hwnd>:<ProcessId>` selector when an application has multiple windows with the same title. No public web endpoint, background service or privilege-elevation workflow is needed.

## Quickstart

### Easiest: ask your local coding agent

Copy this prompt to your trusted local MCP-capable coding agent:

```text
Set up Fast Desktop on my Windows x64 computer using the Rust preview
from https://github.com/tranhoainam298/fast-desktop/releases.
Read README.md and SECURITY.md. Download the Windows ZIP, verify its
published SHA-256, extract to a new directory, and add a local stdio MCP
entry without overwriting any existing settings. Run the non-GUI IPC
self-test first. Ask before starting desktop control, then show me how
to inspect an authorized test window.
```

### Manual: download, connect, run

**1.** Download the [Windows x64 ZIP](https://github.com/tranhoainam298/fast-desktop/releases/download/v2.5.0-alpha.1/fast-desktop-windows-x64.zip) and [SHA-256 checksum](https://github.com/tranhoainam298/fast-desktop/releases/download/v2.5.0-alpha.1/SHA256SUMS.txt). Compare the downloaded ZIP's SHA-256 with the published checksum before extracting. Use a fresh folder, for example `%LOCALAPPDATA%\Programs\FastDesktop\rust-preview`.

```powershell
Get-FileHash .\fast-desktop-windows-x64.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
$folder = Join-Path $env:LOCALAPPDATA 'Programs\FastDesktop\rust-preview'
Expand-Archive .\fast-desktop-windows-x64.zip -DestinationPath $folder
$exe = Join-Path $folder 'fast-desktop.exe'
& $exe --ipc-self-test
```

The self-test does not control the desktop. Do not continue if the hashes differ or the self-test reports a failure. Start the daemon deliberately once you authorize this interactive session; stop an older Fast Desktop daemon yourself first, because versions can share the scoped pipe.

```powershell
& $exe daemon
```

Keep that terminal open. Do not elevate to administrator. Ctrl+C stops the owned daemon when you finish.

**2.** Add a local stdio MCP entry to your client. Use the absolute path to your verified executable; the example below is illustrative. Merge the entry rather than replacing the entire configuration.

```json
{
  "mcpServers": {
    "fast-desktop": {
      "command": "C:/path/to/fast-desktop.exe",
      "args": ["--mcp"]
    }
  }
}
```

The repository includes starter configurations for local Codex, Antigravity and Claude Desktop-style clients; compatibility depends on the MCP client and its supported transport. For a client using TOML (such as Codex), the equivalent entry is:

```toml
[mcp_servers.fast-desktop]
command = 'C:\path\to\fast-desktop.exe'
args = ["--mcp"]
```

Reconnect your client and discover the actual tool schema. A remote-only MCP client cannot connect directly to this local stdio bridge.

**3.** From a second terminal, try read-only CLI commands before authorizing input:

```powershell
$exe = Join-Path $env:LOCALAPPDATA 'Programs\FastDesktop\rust-preview\fast-desktop.exe'
& $exe status
& $exe list
```

Try a simple request on a disposable app: **"Inspect my test Notepad window, type Hello into it, and verify the text."** The agent should identify the exact target, inspect or capture it, and verify the effect after acting.

## Fourteen MCP tools

| Observe | Interact | Coordinate |
| :--- | :--- | :--- |
| `status` | `focus` | `batch` |
| `list_windows` | `click`, `click_element` | `navigate` |
| `inspect_window` | `type`, `key` | |
| `screenshot` | `drag`, `swipe`, `scroll` | |

Every tool has the `fast_desktop_` prefix. Always use the schema advertised by the running executable.

## Real workflows to try

Once you have authorized a test window, ask the agent to:

> **Research in a browser:** "Open a public documentation page in my test browser, inspect the page and scroll to a relevant heading."

> **Work with an application:** "Type a Vietnamese sentence into my disposable Notepad file, save it and verify the saved text."

> **Use an office application:** "Enter 123 in A1 of my scratch Excel workbook and verify the saved value."

> **Manage a test folder:** "Navigate to the named child folder in this Explorer window and verify its title."

> **Work with a code editor:** "Open my scratch file in the VS Code test window, add a comment, and verify the saved file."

These are examples of an observe, act and verify workflow, not permission to edit unrelated documents or perform external actions. Provider coverage varies. Keep meaningful verification after each mutation.

## Measured, not guessed

Actual Windows x64 results from the tested Rust candidate (see [exact-hash verification report](RUST_GUI_QA.md)):

| Workload | Result |
| :--- | ---: |
| Warm sequential MCP tools/list, median | **0.078 ms** |
| Same workload vs previous C# median (0.209 ms) | **2.69x faster** |
| Warm UIA observation, median round-trip | **93.3 ms** |
| Protocol contracts | **24/24** |
| Deliberately invalid MCP arguments rejected | **316/316** |
| Isolated IPC self-test repeats | **840/840 assertions** |
| Concurrent SDK listTools requests | **800/800** |
| Three fresh owned GUI fixture runs | **66/66 checks** |
| Two-client UIA observation / effect | **9/9** |

The live app benchmarks above are from the experimental binary identified in the linked report. The exact release executable independently passed 66/66 fresh GUI fixture checks, and the same non-GUI regression suite. The warm protocol benchmark is **not** desktop action or model latency. The tested one-shot Rust UIA worker is slower than the earlier C# worker on this fixture; input settling trades some latency for reliability.

**Real-app checks:** Chrome, Edge, Notepad, File Explorer, Calculator, Word, Excel, VS Code and WinForms. Scratch inputs and saved documents were checked independently; browser navigation and scrolling were exercised in disposable sessions. Full cross-account/session, multi-monitor and adversarial GUI tests remain open.

## How it works

```text
Trusted local MCP client
          | JSON-RPC / stdio
          v
Rust MCP bridge (fast-desktop.exe --mcp)
          | scoped local named pipe
          v
Authorized daemon (serialized desktop action lane)
          | Win32 / bounded isolated UIA worker / GDI
          v
Interactive Windows desktop
```

The same executable supports the bridge, daemon, CLI and isolated UIA worker. The targeted screenshot is a crop of visible display pixels, not occlusion-free window rendering. Dispatch does not guarantee completion: if a target changes or an action returns an uncertain result, observe again rather than repeating the input.

## Build from source

For Windows developers with Rustup and the MSVC C++ build tools / Windows SDK:

```powershell
git clone https://github.com/tranhoainam298/fast-desktop.git
cd fast-desktop
rustup toolchain install 1.100.0 --profile minimal
cargo +1.100.0 test --locked
cargo +1.100.0 build --release --locked
```

The resulting executable is `target/release/fast-desktop.exe`. For a privacy-remapped distribution build use `pwsh -File build.ps1 -OutputDirectory artifacts/my-fresh-build`. End users of a reviewed binary ZIP do not need the Rust toolchain.

## Safety and limits

Use only a trusted local client with the desktop owner's permission. A screenshot captures visible display pixels, so overlays can contain unrelated information. Multiple agents share one real desktop; batches are not transactions. On failed target verification, timeout, or uncertain outcome, re-observe instead of replaying input. See [SECURITY.md](SECURITY.md) and the [verification report](RUST_GUI_QA.md).

## License

[MIT](LICENSE). Third-party crate and Rust standard-library attribution is included in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and the downloadable ZIP. If Fast Desktop helps you build better local desktop agents, a GitHub star helps others discover the project.

<p align="center">
  <a href="https://github.com/tranhoainam298/fast-desktop">Star the repository</a>
  &nbsp;|&nbsp;
  <a href="https://github.com/tranhoainam298/fast-desktop/issues">Report a reproducible issue</a>
</p>

<h1 align="center">Fast Desktop</h1>

<p align="center">
  <img src="docs/media/fast-desktop-hero.svg" alt="Fast Desktop — local Windows MCP automation" width="100%">
</p>

<p align="center">
  <strong>Give your AI agent a real Windows desktop toolkit.</strong><br>
  Native Windows automation · Compact UI observations · Local MCP · No API key
</p>

<p align="center">
  <a href="#quickstart"><strong>Get started</strong></a> ·
  <a href="#what-can-it-do">14 tools</a> ·
  <a href="#just-tell-your-agent-what-to-do">Examples</a> ·
  <a href="#measured-results">Performance</a> ·
  <a href="#documentation">Docs</a>
</p>

<p align="center">
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/License-MIT-green"></a>
  <img alt="Windows x64" src="https://img.shields.io/badge/Windows-x64-blue">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-purple">
  <img alt="MCP tools" src="https://img.shields.io/badge/MCP-14%20tools-0ea5e9">
  <img alt="Current version" src="https://img.shields.io/badge/Version-2.4.0--preview.1-orange">
</p>

## Why Fast Desktop?

**Stop making your agent guess from screenshots. Let it inspect, act, and verify directly on Windows.**

Fast Desktop connects a trusted local AI agent to native Windows controls through MCP. It uses a persistent daemon and Windows UI Automation to keep desktop actions lightweight and precise.

| | Built for agents |
| :--- | :--- |
| ⚡ **Fast local control** | Native Win32 input and a warm UI Automation worker. No heavyweight process launch for every action. |
| 🧠 **Token-conscious observation** | Discover control names, state and geometry in compact JSON. Capture screenshots only when visual context is needed. |
| 🖥️ **Real desktop interaction** | Work with windows, browsers, documents, spreadsheets and native controls through 14 tools. |
| 🤝 **Multi-agent coordination** | Independent MCP clients submit requests concurrently; one daemon serializes physical desktop input and verifies targets. |
| 🔒 **Local-first** | No cloud desktop, API key, remote service or administrative permission required by Fast Desktop. |
| 🧪 **Measured performance** | Every public tool exercised in real fixtures, with reproducible MCP, input and IPC tests. |

## Quickstart

### Paste one prompt into your AI agent

```text
Install Fast Desktop from https://github.com/tranhoainam298/fast-desktop
on my Windows x64 computer.

Read README.md and SECURITY.md. Check prerequisites (Git, PowerShell 7,
and the pinned .NET 10 SDK). Clone to a new workspace, build with build.ps1,
run the non-GUI tests, and use dist/scripts/install.ps1 to configure my
local stdio MCP client. Preserve my existing configuration and binaries.
Ask me before enabling desktop control or modifying client settings.
Start the authorized daemon, verify Fast Desktop's status and tools/list,
then perform a safe test on a disposable window. Report the result.
```

That's it. A local coding agent can guide the build, configuration and first test for you.

<details>
<summary><strong>Prefer PowerShell? Build in one command</strong></summary>

Prerequisites: [Git](https://git-scm.com/download/win), [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows), the [.NET SDK 10.0.405](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) pinned in `global.json`, and .NET 10 Windows Desktop Runtime. Python 3 is needed for contract tests.

```powershell
git clone https://github.com/tranhoainam298/fast-desktop.git; if ($LASTEXITCODE -eq 0) { Set-Location fast-desktop; pwsh -File ./build.ps1 -OutputDirectory artifacts/local-preview; if ($LASTEXITCODE -eq 0) { pwsh -File ./dist/scripts/install.ps1 -ExePath (Resolve-Path ./artifacts/local-preview/fast-desktop.exe).Path } }
```

Merge the generated JSON or TOML configuration into your local MCP client. Then start the daemon in an authorized interactive Windows session:

```powershell
$exe = (Resolve-Path ./artifacts/local-preview/fast-desktop.exe).Path
& $exe daemon
```

In a second terminal, check that it is ready:

```powershell
& (Resolve-Path ./artifacts/local-preview/fast-desktop.exe).Path status
```

Keep the daemon terminal open while you use Fast Desktop. See the [MCP integration guide](docs/MCP_INTEGRATION.md) for client configuration and the doctor command.

</details>

## Just tell your agent what to do

No need to memorize tool parameters. After connecting your local MCP client, ask naturally:

> "Open YouTube in my test browser, search for League of Legends highlights, scroll down and tell me what changed."

> "Open this test Excel workbook, enter 123 in A1, save it and verify the value."

> "Write a Vietnamese paragraph in this scratch Word document and save it."

> "Open this folder, navigate to its subfolder and show me the result."

Verified application workflows on our Windows test machine:

| Application | Demonstrated workflow |
| :--- | :--- |
| Chrome | Navigate and independently verify a loaded page |
| Word | Type, save and verify DOCX content |
| Excel | Edit, save and verify workbook cell values |
| Notepad | Type Unicode text and verify the saved file |
| File Explorer | Navigate from an owned folder to its child |
| WinForms | Inspect, click, type, key, drag, swipe, scroll, capture and batch |

## What can it do?

| Tool | Action |
| :--- | :--- |
| `status` | Check daemon readiness |
| `list_windows` | Discover windows and foreground state |
| `focus` | Activate and verify a target window |
| `inspect_window` | Read a bounded accessibility snapshot |
| `click` | Click physical screen coordinates |
| `click_element` | Invoke a uniquely identified UI control |
| `type` | Enter Unicode text, including Vietnamese |
| `key` | Send keyboard combinations |
| `drag` | Drag within a target-safe path |
| `swipe` | Perform a directional gesture |
| `scroll` | Scroll horizontally or vertically |
| `navigate` | Navigate a browser to an HTTP(S) URL |
| `screenshot` | Capture the requested window/screen |
| `batch` | Execute an ordered sequence of up to 50 actions |

Every MCP tool uses the `fast_desktop_` prefix. Discover the running schemas through your client.

## Measured results

<p align="center">
  <strong>0.20 ms</strong> warm MCP list-tools p50 &nbsp;·&nbsp;
  <strong>46.9 ms</strong> warm UI observation round-trip p50 &nbsp;·&nbsp;
  <strong>~2.6 KB</strong> example UI snapshot
</p>

| Verification | Result |
| :--- | ---: |
| Real desktop public tools exercised | **14 / 14** |
| Controlled GUI checks | **35 / 35** |
| Non-GUI contract groups | **24 / 24** |
| Invalid requests rejected | **316 / 316** |
| Repeated isolated IPC assertions | **840 / 840** |
| Concurrent SDK list-tools requests | **800 / 800** |

Measured on the verified-08 Windows x64 preview, with 30 warm observation samples. Protocol latency, UI latency and payload bytes are separate measurements; they are not universal end-to-end speed or token guarantees. Full results, methodology and exact binary identity: [Verification](docs/VERIFICATION.md).

## How it works

```text
AI agent (MCP client)
        │  stdio / JSON-RPC
        ▼
Fast Desktop bridge
        │  local named pipe
        ▼
Persistent local daemon
        │  serialized input + UIA worker
        ▼
Windows applications
```

Multiple local agents can issue tool requests concurrently. Desktop input shares a single verified foreground window at a time, while the daemon coordinates requests. Use independent app-specific APIs or separate authorized desktop environments for truly simultaneous physical input.

## Documentation

- [MCP integration and configuration](docs/MCP_INTEGRATION.md)
- [Architecture](docs/ARCHITECTURE.md)
- [Verification and benchmark methodology](docs/VERIFICATION.md)
- [Performance](docs/PERFORMANCE.md)
- [Troubleshooting](docs/TROUBLESHOOTING.md)
- [Security and responsible use](SECURITY.md)
- [Contributing](CONTRIBUTING.md)

Use Fast Desktop in an authorized local Windows session with a trusted MCP client. Inspect the intended window before acting and verify the result afterwards. See the documentation for provider-specific compatibility, test scope and security boundaries.

## License

[MIT License](LICENSE) — free to use, modify and share under the license terms.

<p align="center">
  <strong>If Fast Desktop helps you, give the repository a ⭐.</strong>
</p>

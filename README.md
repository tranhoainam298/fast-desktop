<h1 align="center">Fast Desktop</h1>

<p align="center">
  <img src="docs/media/fast-desktop-hero.svg" alt="Fast Desktop" width="100%">
</p>

<p align="center"><strong>Give your AI agent a real Windows desktop toolkit.</strong></p>

<p align="center">
  <a href="LICENSE"><img alt="MIT" src="https://img.shields.io/badge/License-MIT-green"></a>
  <img alt="Windows x64" src="https://img.shields.io/badge/Windows-x64-blue">
  <img alt="MCP" src="https://img.shields.io/badge/MCP-14%20tools-0ea5e9">
  <img alt="Version" src="https://img.shields.io/badge/Version-2.4.0--preview.1-orange">
</p>

**Fast Desktop** brings native Windows automation to local AI agents through MCP — fast, lightweight and without requiring a cloud desktop or API key.

## ⚡ Why Fast Desktop?

- **Native speed:** Win32 input and a persistent UI Automation worker.
- **Less token overhead:** compact UI observations instead of constant screenshots.
- **14 tools:** inspect, focus, click, type, keyboard, drag, swipe, scroll, navigate, screenshot, batch and more.
- **Multi-agent ready:** concurrent requests, one coordinated physical desktop input lane.
- **Local-first:** run on your own Windows machine with your trusted MCP client.

## 🚀 Install with one prompt

Paste this into your local AI coding agent:

```text
Set up Fast Desktop from https://github.com/tranhoainam298/fast-desktop
on my Windows computer. Read the README and SECURITY.md, check the
prerequisites, build from source, configure my local stdio MCP client,
and verify that the tools work. Preserve my existing settings and
ask before enabling desktop control. Show me how to use it.
```

Prefer manual setup? See the [installation and MCP configuration guide](docs/MCP_INTEGRATION.md). Requires Windows x64, Git, PowerShell 7 and the pinned .NET 10 SDK.

## 💬 Just ask your agent

> "Open YouTube, search for League of Legends highlights and scroll down."

> "Fill A1 in my test Excel workbook with 123 and save it."

> "Open my document in Word, type a Vietnamese paragraph and save it."

> "Open this folder in File Explorer and show me its contents."

**Tested workflows:** Chrome · Word · Excel · Notepad · File Explorer · WinForms.

## 📊 Performance

| Benchmark | Result |
| :--- | ---: |
| Warm MCP tools/list p50 | **0.20 ms** |
| Warm UI observation round-trip p50 | **46.9 ms** |
| Example compact UI snapshot | **~2.6 KB** |
| Public tools exercised | **14/14** |
| Controlled GUI checks | **35/35** |
| Invalid input cases rejected | **316/316** |
| Isolated IPC repeat assertions | **840/840** |
| Concurrent SDK requests | **800/800** |

Measured on the verified-08 Windows x64 preview. [Full benchmark results and test scope](docs/VERIFICATION.md).

## 📚 Documentation

[Setup & MCP](docs/MCP_INTEGRATION.md) · [Architecture](docs/ARCHITECTURE.md) · [Benchmarks](docs/VERIFICATION.md) · [Troubleshooting](docs/TROUBLESHOOTING.md) · [Security](SECURITY.md)

Use a trusted local MCP client and authorized Windows session. Verify the target before interacting.

**License:** [MIT](LICENSE).

<p align="center"><strong>If you find Fast Desktop useful, please give it a ⭐.</strong></p>

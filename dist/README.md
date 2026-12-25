# Fast Desktop candidate distribution

Build from the repository root using Rust 1.100.0 (Windows x64 MSVC). `build.ps1` writes a fresh candidate directory under `artifacts`; this folder does not contain a preapproved binary.

To configure an MCP client, specify the exact fresh binary path to `scripts/install.ps1`. The script only prints local stdio config snippets; you apply them manually. Stop the daemon by closing its authorized interactive console, and remove only your own Fast Desktop configuration entry manually.

Use a trusted client, explicit permission, current target verification, and a disposable fixture for interactive tests. No remote daemon or elevation is supported.

See [root README](../README.md), [security policy](../SECURITY.md), and [release checklist](../docs/RELEASING.md).

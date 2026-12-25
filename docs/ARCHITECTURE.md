# Rust architecture

One native Windows x64 executable runs as a local stdio MCP bridge, explicitly launched interactive daemon, CLI, or bounded UI Automation worker. The executable contains no C# runtime or fallback.

- `src/mcp.rs`: legacy/modern JSON-RPC discovery, schema validation, bounded input frames and deadlines; cached immutable tools/list results.
- `src/ipc.rs`: user/session-scoped native named pipe, peer identity checks, local-only ACL and bounded queue, overlapped cancellable I/O. Actual desktop dispatch is serialized across clients.
- `src/native.rs`: live foreground, window identity, geometry and modifier checks, Win32 keyboard/mouse dispatch, explicit `hwnd:<Hwnd>:<ProcessId>` targeting, scroll/drag/swipe and browser navigation. Input settling is intentional where measured app compatibility requires it.
- `src/uia.rs`: bounded read-only tree inspection and eligible control invocation via one-shot isolated COM worker. On an unconfirmed worker exit, desktop actions are quarantined; no automatic replay of uncertain side effects.
- `src/capture.rs`: GDI visible-screen capture and PNG resizing, explicit target and bounded output, destination path and collision checks.
- `src/common.rs`, `src/main.rs`: common result/status/version contract, CLI and daemon dispatch.

Clients share one desktop, not multiple isolated virtual desktops. A batch is ordered, not atomic. Screen coordinates are physical virtual-desktop pixels for clicks; targeted scroll/drag use window-relative coordinates as specified by discovered tool schemas. Never infer click coordinates from resized images without the returned geometry.

[Security boundary](../SECURITY.md) | [Integration](MCP_INTEGRATION.md) | [Verification](VERIFICATION.md)

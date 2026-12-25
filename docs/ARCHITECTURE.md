# Architecture

The local architecture has two roles. The MCP bridge reads JSON-RPC over standard input/output, validates request shape and relays supported tool requests. The resident daemon is a separate explicitly started process on the authorized interactive Windows desktop. It serializes desktop work via bounded scheduling, dispatches Win32/Uia operations through its desktop worker, and returns structured results.

```text
Trusted local MCP client
        | stdio JSON-RPC
Local bridge (--mcp)
        | local named-pipe IPC
Authorized interactive daemon
        | bounded scheduling / deadline handling
Desktop controller + UI Automation worker
        | Windows desktop APIs
User's interactive desktop
```

No server is reachable over HTTP. The intended security boundary is one authenticated Windows user and session; there is no sandbox between trusted same-user clients. Cross-session access and fallback input without the daemon are unsupported.

## Source organization

- `Program.cs`: entry points and mode selection.
- `McpServer.cs`: MCP request dispatch, contracts and response formatting.
- `IpcBridge.cs`: named-pipe client/server and scheduling.
- `ActionRouter.cs`: dispatch, validation and batch processing.
- `DesktopController.cs`, `NativeMethods.cs`: interactive desktop, Win32 and UIA operations.
- `PointerActions.cs`, `ScreenCapture.cs`: targeted pointer actions and image capture.

Read code for exact limits. The pipe connection phase is separately capped at 1,000 ms (or the shorter request timeout); it is not the native action deadline. Batch preflight checks input structure and static argument values, not the live target state. A queued request can be discarded before starting; once input/native execution has begun, the outcome can be uncertain and hardware input cannot be rolled back. A timeout, focus loss or failed verification must be surfaced as such.

## Testing boundary

The non-GUI CI gate tests the bridge/protocol contract and IPC logic but cannot certify physical pointer behavior, Unicode typing, window focus, all monitor layouts, or multi-agent orchestration. Test those only on an authorized dedicated interactive Windows fixture.

# Security policy

Fast Desktop controls the logged-in user's screen and physical input. Treat it like granting that user desktop control. Use it only with the owner's informed permission, trusted MCP clients, and authorized GUI workflows.

## Deployment boundary

- Local stdio bridge and local named-pipe daemon only. Do not expose the pipe, wrap it in a public HTTP endpoint, bridge it across users/sessions, or use it to defeat sandbox or app permission boundaries.
- Run in the intended interactive user session; no elevated service/admin rights. A daemon unavailable or a desktop/session/ACL mismatch must be treated as a stop, not an invitation to bypass isolation.
- OS user/session isolation is not isolation between processes of the same trusted user. A hostile same-user process is outside this application's trust boundary; do not run the daemon alongside untrusted software.
- Prefer a specific target window. Verify the identity/focus and visible state immediately before a sensitive operation. Physical input still shares one desktop.
- A screenshot requires an explicit target; omitting it is invalid. Use fullscreen only when explicitly requested and authorized. A targeted screenshot is a crop of visible screen pixels, not isolated window content; notifications and always-on-top overlays may expose unrelated pixels. A screenshot may contain private information. Save only to the configured screenshot area, protect the files and redact before sharing. Remove unrelated personal data from logs.
- Do not install a skill that claims control of arbitrary desktops merely because a client imported it.

## Timeout and concurrency

An action that has already started may complete despite a caller timeout. A timeout or UNKNOWN_OUTCOME is not proof of cancellation or successful completion. If a worker cannot be positively confirmed exited, the daemon quarantines desktop actions for its lifetime; only read-only status/window lists remain. Do not restart without manually checking potential prior effects. Never automatically retry a non-idempotent operation; re-observe the target and get consent where needed. FIFO serialization of submissions does not make independent user workflows atomic. Batch preflight checks the request structure and statically checkable argument values, not live window state or the authorization of future steps. The pipe connection cap is 1,000 ms (or a shorter request timeout); it is separate from action execution and response timing.

## Reporting issues

Report security issues privately to the repository owner. Include a minimal reproduction using a disposable test fixture, version, and error codes; do not publish credentials, screenshots containing private data, private logs, or an exploit before the owner has reviewed the issue.

No production security assurance or vulnerability-free claim is made. Before a stable release, perform Windows-runtime, IPC isolation, permission, concurrency, and controlled GUI regression validation against its exact binary.

UI Automation invokes only eligible visible, same-process controls within the verified foreground target, and excludes password subtrees. Physical user input/focus may change between native checks; no atomic guarantee. Existing held modifier keys cause a fail-closed rejection rather than modifying user input state.

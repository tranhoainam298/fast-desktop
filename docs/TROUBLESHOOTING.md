# Troubleshooting

- **DAEMON_UNAVAILABLE**: confirm the intended binary is running in the locally authorized interactive user session and exactly the correct configuration is set. The connect phase is capped at 1,000 ms (or a shorter requested timeout), separately from execution/response timing. Do not try a local fallback or bypass permissions.
- **Desktop/session errors**: stop and rerun from the intended Windows user session when authorized. Do not increase desktop access rights or run as administrator to bypass isolation.
- **Timeout / UNKNOWN_OUTCOME**: an already-started action may have completed. Inspect the actual app state before making another request; do not blindly retry.
- **TARGET_NOT_FOUND / focus lost**: re-list windows and retry only after verifying the exact target belongs to the intended workflow.
- **Screenshot unavailable**: supply an explicit target; verify a named target is unique, foreground and visible and output is inside the allowed screenshot directory; do not fall back to full-screen capture without an explicit request.
- **Client discovery/handshake failures**: inspect the client and server's negotiated/supported protocol; don't silently claim compatibility. Standard output is reserved for JSON-RPC messages, diagnostics go to standard error.
- **Build fails**: use a fresh output directory and the supported .NET 10 SDK. The build status is not a release gate. Check dependency audit findings instead of suppressing them.
- **Old installed version**: the candidate is separate from any client-installed version. Compare the actual binary/version and config; never overwrite an installed binary to diagnose a candidate.

Share only sanitized diagnostic logs with the project owner.

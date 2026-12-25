# Troubleshooting

- **No daemon:** verify that your trusted Windows executable and configured MCP command refer to the same build. Run `fast-desktop.exe status`. Start `fast-desktop.exe daemon` yourself in the authorized interactive user session, not elevated. Stop only your own older daemon normally if it conflicts. Do not bypass access checks.
- **Duplicate titles:** call list_windows and use `hwnd:<Hwnd>:<ProcessId>` from the fresh snapshot. Recheck focus before input; a selector is not permission.
- **UIA missing controls or timeout:** try a bounded observation, then authorized targeted screenshot if necessary. An incomplete tree is not proof a control is absent, and a dispatched event is not verification. If timeout or unknown outcome, inspect instead of retrying.
- **Coordinates:** capture the exact foreground window, inspect the image and returned dimensions. Targeted scroll/drag are window-relative; click is physical screen coordinates. Do not guess from resized screenshots.
- **Version/connection:** `--ipc-self-test` exercises isolated pipes only; it does not prove GUI operation. Check that the local client supports a discovered MCP version and uses `--mcp`. A skill alone does not connect the desktop.

Use the non-mutating helper `pwsh -File dist/scripts/doctor.ps1 -ExePath <trusted-exe>`; it does not launch a daemon. Report reproducible problems without private screen or file data. See [SECURITY.md](../SECURITY.md).

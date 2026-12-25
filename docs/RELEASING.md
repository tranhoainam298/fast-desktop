# Release checklist (not completed by a build)

The candidate may be reviewed privately; no public repository or binary release is authorized by this document. A preview and a stable release have different gates.

## Preview validation

- Fresh .NET 10 build using the pinned SDK and reviewed NuGet lock file (review and regenerate it deliberately when upgrading the SDK); exact executable SHA-256 and checked source manifest.
- Non-GUI protocol/scheduling tests with evidence tied to that executable.
- Dependency audit, secret/privacy scan, portable config templates.
- No stale benchmark claims, generated binaries, screenshots, local logs or user paths in source.

A preview package can be assembled locally for review only after hash-bound non-GUI test evidence passes. It is not a stable release or permission to distribute.

## Stable release gate (all required)

- Verified GUI regression on an authorized dedicated interactive Windows test host, using a disposable fixture and the exact same binary; confirm multi-window targeting, input safety, timeout-before/after-start behavior, Unicode, screenshots, and recovery.
- Verify real local MCP-client compatibility, IPC isolation, same-session restrictions and simultaneous-agent contention.
- Resolve any remaining dependency vulnerabilities, security findings and known incomplete tests.
- Verify contributor ownership and licensing; obtain owner's approval for the license and public distribution.
- Review resulting archive, developer paths, secrets and included license/third-party notices.

CLI packaging and verifier reject absent, mismatched, failing, incomplete, duplicate, or stale evidence; the isolated GUI suite is only a narrow smoke check, not full GUI or multi-client regression. Automated success cannot replace the manual security/ownership review. Do not label the result production-ready merely because source compiles or CI passes.

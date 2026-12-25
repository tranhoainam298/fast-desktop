# Contributing

This is an MIT-licensed preview. Contribute only code that you have the right to distribute under [MIT](LICENSE), and retain applicable third-party notices.

1. Use an isolated checkout. Do not edit a user's installed binary, MCP configuration, startup entries or personal skill directory.
2. Build a fresh artifact with pinned Rust 1.100.0. Run non-GUI tests first; keep logs and hashes with that artifact.
3. Keep Windows input, IPC, timeout and error handling fail-closed. Do not add remote/public desktop control, automatic privilege elevation, desktop isolation bypass, or hidden persistence.
4. Interactive tests require explicit authorization, an isolated Windows test desktop, and a disposable fixture. Never use normal applications or user data in CI.
5. Do not commit build outputs, credentials, logs, personal paths, screenshots, or stale result files. Record measured and unmeasured claims distinctly.
6. Use inline comments for any changed security boundaries and add regression assertions for the behavior.

See the [release checklist](docs/RELEASING.md). Tests, benchmarks and documentation must refer to the exact build.

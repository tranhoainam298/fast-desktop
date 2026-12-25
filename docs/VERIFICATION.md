# Verification

The 2.5.0-alpha.1 Rust port uses the established protocol, input and IPC regression tests, plus independent SDK clients and authorized live tests. See [RUST_GUI_QA.md](../RUST_GUI_QA.md) for measured Rust desktop and protocol results, known limits, and exact build provenance. No GUI checks run on GitHub's hosted runner.

Default non-GUI: 24 contract cases, 316 invalid request cases, 40 independent IPC repeats (21 assertions each), and 3 SDK modes with 800 concurrent listTools requests. Each suite checks binary identity and scoped daemon absence. Rust unit tests verify parsers, bounds, path handling and identity selection. The release ZIP privacy scanner binds the native PE and exact public archive contents to the reviewed source and SHA-256. See [tests](../tests/README.md).

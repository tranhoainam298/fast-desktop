# Provenance and licensing

Fast Desktop's project source is MIT-licensed; retained third-party crate and Rust standard-library notices ship with the binary distribution. `Cargo.lock` records the reviewed dependency versions and checksums; `THIRD_PARTY_NOTICES.md` and `third-party-notices/` retain the applicable upstream attribution. The Rust main runtime is standalone; any C# in `tests/` is a test-only WinForms fixture, not shipped as application code or a runtime fallback.

Git history retains the previous C# preview. Published artifacts must be new, checksum-verified releases, not overwritten historical executables. This is an independent project; no sponsorship or endorsement by OpenAI, Anthropic, Google, Microsoft or other named clients is implied.

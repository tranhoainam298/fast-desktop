# Performance and benchmark methodology

No throughput or sub-15-ms claim is made for this candidate. Historical 2.2 figures are not transferable to an updated build, and native dispatch time is not the user-visible completion time.

For each build, record exact executable SHA-256, source revision, Windows version, machine, .NET version, operation, warm-up, raw sample count, p50/p95, min/max, errors, and whether physical GUI fixture actions were verified. Separate:

1. Native dispatch: requested input reaches the Windows API.
2. Local IPC: transport + scheduling + response.
3. MCP: client request through the bridge to response.
4. End-to-end: app-level completion observed on a controlled fixture.

Exclude failed samples from latency summaries only if their failures are reported and retained. Do not replace missing benchmark data with older results or a hardcoded estimate.

The default benchmark must be non-GUI and bounded. Any input benchmark requires a disposable isolated interactive desktop and explicit permission. Never use active Chrome/IDE or the user's foreground application. Run a sample of authorized physical tests separately from any performance assertion.

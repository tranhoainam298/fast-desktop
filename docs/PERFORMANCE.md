# Performance

Fast Desktop uses cached static MCP schemas and native Windows APIs to reduce local protocol overhead. In a Windows x64 A/B benchmark of 750 warm sequential tools/list requests per version, the experimental Rust build measured median **0.0778 ms**, against **0.20895 ms** in the previous C# preview (2.69x for this workload). The Rust warmed two-client UIA fixture measured ~93.3 ms MCP round trip, slower than the former warm C# worker; the now-isolated worker starts per action. Input settling improves reliability at a deliberate latency cost.

Do not quote protocol milliseconds as end-to-end agent or GUI latency. Run a comparable benchmark with `python benchmarks/benchmark_protocol.py --exe <candidate.exe>` and see script options. Read [verification](VERIFICATION.md) for scopes and [RUST_GUI_QA](../RUST_GUI_QA.md) for the reviewed experimental baseline. The previous C# binary and new Rust binary must be independently hash-bound for A/B measurements.

# Current preview verification - verified-08, 2026-12-25

Binary SHA-256: 06e7eafc47c45a351334a201cfab2422d600d42a46b1fe22a1844a2efb859edc.

Production corrections from previous audits: reject held modifiers across keyboard/pointer input; uncertain async restore/focus stops follow-on actions; reject foreign-PID/password/offscreen/bounds-unsafe UIA elements; if worker termination cannot be confirmed, quarantine desktop actions and retain owned process handle. Release debug symbols disabled to remove private developer build path; exact nonprivate Microsoft pinned apphost record is permitted by scanner, not arbitrary absolute paths. Source modifier predicate 25/25 pure tests; quarantine static invariants reviewed, native kill-denial not induced on user's desktop.

## Exact binary evidence

- Locked .NET 10.0.405 Release build (warnings-as-errors); 24/24 non-GUI groups including 21/21 nested IPC assertions, 316/316 deliberately invalid requests across all 14 tools and both legacy/modern eras, no daemon contacted. 40/40 isolated IPC self-test repeats, 840/840 assertions, four workers. SDK 3/3 modes, 800/800 concurrent listTools calls across 8 local clients; protocol p50/p95 6.81/20.75 ms. Warm 30-sample ping p50/p95 0.049/0.072 ms and tools/list 0.201/0.382 ms.
- Manual gesture fixture: 21/21 independently checked results. All tool paths except positive browser navigation (separate test); Unicode Vietnamese + supplementary emoji, key combo, physical/UIA clicks, batch ordered and stop-on-error, drag, swipe, vertical/horizontal scroll, two concurrent MCP clients each one actual button invocation, screenshot resize/CRC/no overwrite/path traversal, nine rejected background actions; clipboard sequence unchanged without reading contents; fixture apphost and companion DLL/config hashes unchanged. On Windows an iconic target can transiently retain the foreground flag; safety guard still refused every background action. Output PNG was cleaned.
- Manual two-client observation fixture: 9/9 passed; exactly one effect observed by independent app state, second client observed disabled button, editable/password canaries omitted, minimized input denied, normal restore verified. 30 warm observations action p50/p95 45.0/57.0 ms; round-trip 46.9/58.3 ms; two snapshots 2,580/2,579 JSON bytes. These are not exact token counts or model latency.
- Browser navigation: 5/5 passed in new empty Chrome profile, local loopback-only server independently confirmed loading and exact HWND title, clipboard sequence unchanged, processes/profile cleaned; observed browser UIA 3 elements. No external music/site fetch or login.
- Additional real-app checks: Notepad scratch file independently saved and matched Unicode text (UIA 6 controls); Explorer fresh scratch folder navigated to known child (UIA read refused, target-bound keyboard succeeded); Word scratch DOCX independently matched saved text (UIA 24 controls); Excel scratch XLSX independently matched A1 (UIA 60 controls). Calculator only 3 provider elements; expected selector IDs unavailable, subsequent key/focus attempts refused, no claim of calculator effect. All own test windows/daemon ended, prior installed version untouched.
- Privacy scan on exact exe and ZIP; no raw screenshots or personal document data packaged. Only exact pinned Microsoft 10.0.16 apphost CodeView record is allowed, public CI build path from SDK, not local user's path. Heuristic scan is not a comprehensive secrets guarantee.

All 14 public tools covered in live narrow fixtures, not certification across all apps/versions. No full isolated VM suite, actual foreign-account/remote ACL, locked-session, hardware-input interference, multi-monitor or deliberately failed native worker termination tests. Screenshot is visible-screen capture and may contain overlays.

Evidence files in artifacts/verified-08: non-gui.json, input-matrix.json, ipc-repeat-stress.json, sdk-smoke.json, sdk-stress.json, benchmark.json, gesture-matrix-bound.json, manual-mcp-observe-benchmark.json, browser-loopback.json; exploratory desktop-apps-visual.json, calculator-key-diagnostic.json and office-apps.json are local-only. Do not conflate previous candidate evidence.

---

# Previous preview verification - verified-06, 2026-12-25

Binary SHA-256: d0597dc7719066ec235c1f8ec2ea17eb00ab9d8874f11336a0416824d236cb8d.

- Locked .NET 10.0.405 Release publish; 24/24 non-GUI groups, 21/21 nested IPC assertions; 14-tool discovery. Official SDK 3/3 modes, 800/800 calls across 8 clients, no errors; p50/p95 5.82/16.87 ms (parallel protocol listTools). Warm stdio ping p50/p95 0.059/0.097 ms, tools/list 0.209/0.335 ms.
- Local CLI WinForms observation test: PASS; exactly one owned foreground target; 10 visited nodes, 6 returned elements, response 2,107 UTF-8 bytes. Hidden editable/password synthetic canaries absent. One click independently counted, disabled state subsequently observed; visit cap and wrong target rejection passed. Ten subsequent warm observations: median approximately 44 ms (range 35.8–48.7 ms). This is action duration returned by the daemon, not agent wall-clock time.
- Local second WinForms focus test: PASS; initial focus verified, default inspection 24 nodes/depth 3; fixture self-minimized and list reported minimized=true / foreground=false, inspect and click both returned TARGET_NOT_FOREGROUND, independent clicks remained zero; restore VERIFIED and normal observation resumed.
- Reproducible manual MCP test: 9/9 checks PASS (tests/test_manual_observe.py, explicit visible fixture opt-in). Two independent stdio clients inspected the same owned control concurrently, observed 12 visited nodes each and 2,580/2,579 bytes of JSON data, and neither received synthetic private canaries. Client A dispatched one click; fixture counted exactly one; client B independently saw disabled state. Fixture minimized; both read and input rejected; restored and re-observed. Both clients, daemon and fixture stopped. Earlier attempts correctly failed closed when Windows refused activation; one test fixture writer had an invalid null backup argument and caused UNKNOWN_OUTCOME (zero independently recorded clicks). The fixture writer was corrected using NullString; fresh fixture test passed. No automatic replay of uncertain actions.
- Actual raw logs in artifacts/verified-06/manual-mcp-observe-04.json, artifacts/manual-observe06-*/result.json, artifacts/manual-focus06-*/result.json. The manual test is not a full isolated GUI suite, gives no all-provider/monitor/cross-account guarantee, and does not authorize public distribution.
- Focus now waits for asynchronous restore before requesting foreground, verifies exact HWND/PID, exposes foreground/minimized snapshot flags, and provides requiresUserActivation when Windows declines. No privilege escalation, focus override, unrelated app input or old installed version changes.

---

# Previous preview verification - verified-05, 2026-12-25

Binary SHA-256: d62ac648aaced74fab6068967648026f540d03984dbfc6e9629948e605b5fa43.

- Locked .NET 10.0.405 Release publish and hash-bound preview gate: PASS.
- 24/24 non-GUI groups, including 21/21 IPC self-tests, 14-tool discovery, inspection preflight (missing/blank/fullscreen target, oversized count/depth, value request, batch), and invalid CLI inspection tests.
- Official JavaScript MCP SDK 2.6.0: 3/3 modes pass, each lists 14 tools; 800/800 listTools requests across eight independent stdio clients, zero errors, p50 7.10 ms/p95 18.75 ms/max 143.51 ms.
- Warm stdio benchmark 30 samples after 5 warmups: ping p50/p95 0.072/0.104 ms, tools/list p50/p95 0.237/0.332 ms. These measure protocol only, not UIA, visual perception, native input or model latency.
- New inspect_window: explicit unique foreground title/class, standalone only; isolated bounded UIA worker, 1–128 visited nodes and depth 1–8, timeout 100–1,500 ms; reports provider-controlled bounds/state/selected labels, excludes password subtrees and editable values. New doctor helper verified absent/responding daemon modes, version and capabilities. A disposable WinForms fixture was matched by exact PID/HWND, but Windows did not grant focus; tool refused to act. Live observation/control regression remains unverified, and the new opt-in isolated GUI test must be run on a dedicated authorized VM. No desktop focus bypass.
- Logs under artifacts/verified-05; candidate and prior installed version remain separate. Historical evidence below is not automatically applicable to this binary.

---

# Current preview verification — verified-04, 2026-12-25

Current binary SHA-256: 162a360e0d09a6dfd3b5194d47a0972165e9a60a7721019166a3e54e73497551.
Fresh .NET 10.0.405 locked Release build (Windows x64): PASS, warnings-as-errors. NuGet audit found no advisories for the packages resolved at test time. Existing installed 2.3.0 was not modified.

- 24/24 named non-GUI MCP/CLI regression groups passed twice (independent second run, same binary). Nested IPC self-test: 21/21.
- Official @modelcontextprotocol/client 2.6.0: 3/3 connection modes passed. Legacy and modern each advertised all 13 tools. No-daemon fails closed in approximately 1.05 s for MCP, compared with approximately 5.06 s on verified-03. npm audit reported zero vulnerabilities.
- Eight independent SDK stdio bridges (four legacy and four modern), four requests in flight per client, 100 tools/list each: 800/800 passed, zero errors. Request p50 6.028 ms, p95 13.22 ms, max 148.215 ms; wall 474.363 ms. Protocol only, not input actions.
- Warm legacy stdio benchmark, 30 samples after five warmups per metric: ping p50/p95 0.05/0.077 ms; tools/list p50/p95 0.208/0.362 ms.
- Isolated real named-pipe request handler with fake desktop action linked to production IpcBridge.cs: 16/16 assertions passed. 16 simultaneous clients, each action exactly once, peak active fake action 1, slots recovered; eight queued expired calls never dispatched, one running call returned UNKNOWN_OUTCOME; duplicate JSON rejected and queue recovered. Split extra-frame receipt in this exact-source harness was inconclusive (connection closed before completion); separate instrumented test-copy diagnostic saw the monitor read one extra byte and cancel before action. This does not prove remote/cross-account isolation or GUI behavior.
- Fixed regressions beyond verified-03: explicit screenshot target required in CLI; modern metadata missing version rejected; key schema limit aligned; direct focus requires query; static URL scheme/credentials rejected at batch preflight; duplicate keys rejected in IPC; separate connection cap 1,000 ms.
- Hash-bound preview gate passes. Full GUI/native input, multiple agents contending for the actual desktop, ACL cross-account/remote tests, and testing through specific agent hosts remain unverified. No VM available on this Windows Home test machine. No production or stable claim.

Reproduce: build.ps1; tests/test_gesture_contracts.py; tests/sdk-client (npm ci, smoke.mjs, stress.mjs); tests/IpcStressHarness; benchmarks/run_final_benchmarks.ps1. Logs and JSON are under artifacts/verified-04 and excluded from source control. Do not publish until ownership, license and distribution decision are confirmed.

---
# Preview verification report — 2026-12-25

This evidence is tied only to the verified-03 binary. Later source revisions and rebuilt binaries require fresh test evidence; do not transfer the counts or latency metrics below to them. Candidate version at measurement: 2.4.0-preview.1. Target: Windows x64, framework-dependent. SDK: 10.0.405, WindowsDesktop runtime: 10.0.16.
Binary SHA-256: 1cec5c7b9617aad99411c6a6f28c76e086aaed4b2139110e9e522e7dab8cead4.

| Check | Actual outcome |
|---|---|
| Fresh locked Release publish, warnings-as-errors | PASS |
| Application package vulnerability audit (current configured NuGet sources) | No reported vulnerable packages |
| Non-GUI MCP/CLI contract suite | 18/18 PASS |
| Nested independent IPC self-test | 19/19 PASS |
| Source/binary SHA and evidence gate | PASS (preview only) |
| Recovered WinForms fixture compilation (.NET 10, Release) | PASS, 0 warnings/errors |
| Warm MCP ping P50/P95 (30 samples, 5 warmups) | 0.12 / 0.142 ms |
| Warm tools/list P50/P95 (30 samples, 5 warmups) | 0.338 / 0.47 ms |

The preview tests exercised native local named-pipe framing/deadlines using an isolated random pipe, failure when the scoped daemon is absent, JSON-RPC errors, 13 tool schemas, legacy 2024-11-05 and modern 2026-07-28 discovery, and bounded oversize handling. No physical GUI actions, live daemon controlling the desktop, or production installation changes were performed. Timing only measures warm stdio protocol, not desktop latency or agent end-to-end speed.

Reproduce with build.ps1, tests/test_gesture_contracts.py, --ipc-self-test, verify_release_evidence.ps1 -Preview, benchmarks/run_final_benchmarks.ps1, using a fresh artifacts subdirectory. Raw evidence on the test host is in artifacts/verified-03 (ignored by Git). The isolated-GUI fixture is built but has not been executed. Cross-user/remote rejection, multi-agent contention, UI Automation, screenshots, focus, actual input/clipboard behavior and real MCP client compatibility still need authorized end-to-end tests. No stable release, issue, or license is implied.

## Independent official JavaScript MCP SDK (additional local checks)

The same verified-03 executable above was tested using the official @modelcontextprotocol/client 2.6.0 SDK and its locked npm dependencies on Windows, Node.js 24.11.1/npm 11.6.2. This is a non-GUI check separate from the application's own Python contract suite.

| Mode | Actual SDK result |
|---|---|
| Legacy 2024-11-05 negotiation | PASS, 13 tools, legacy ping, status safely fails without daemon |
| Auto negotiated modern protocol | PASS, modern era, 13 tools, repeated tools/list, status safely fails without daemon |
| Pinned 2026-07-28 negotiation | PASS, modern era, 13 tools, repeated tools/list, status safely fails without daemon |
| npm dependency audit | 0 reported vulnerabilities at the time of audit |

The initial test harness incorrectly attempted legacy ping in both modern modes. The SDK correctly rejected that call as METHOD_NOT_SUPPORTED_BY_PROTOCOL_VERSION; the first run therefore passed 1/3 modes. The harness was corrected to rerun tools/list in modern mode and then all 3/3 passed, without changing this binary. This is a harness correction, not a server-side fix.

The independent stdio stress test ran eight separate SDK client connections spawning independent stdio bridge processes (four legacy and four modern), 100 tools/list requests each, four in-flight requests per client. **800/800 succeeded**, zero errors. Measured request latency p50 **9.3001 ms**, p95 **27.7555 ms**, maximum **181.5346 ms**, aggregate wall time **675.0394 ms**. These are protocol-only timings on this particular machine; they include concurrent bridge work and are not a native-input benchmark, daemon contention test, or broad speed guarantee.

Raw records in artifacts/sdk-client-check/{sdk-smoke.json,sdk-smoke-final.json,stress.json} remain local; the reusable tests and pinned manifests are in tests/sdk-client. Windows CI is configured to rerun both scripts and dependency audit after the no-daemon Python contract suite, but a GitHub-hosted run has not yet been observed. Real GUI actions and daemon contention across simultaneous agents are still unverified.
## Additional real desktop demonstration (not the isolated GUI regression suite)

Date: 2026-12-25. Exact verified-04 preview binary SHA-256: 162a360e0d09a6dfd3b5194d47a0972165e9a60a7721019166a3e54e73497551. In the authorized interactive desktop, a temporary preview daemon successfully started, returned version 2.4.0-preview.1 and listed four windows. A fresh owned WinForms demo was matched by HWND and process ID, focus returned VERIFIED, UIA invoked its unique button once, and independent fixture state recorded precisely one activation and the label PASS. Targeted screenshot confirmed the result.

A separate temporary Chrome profile without login was opened for a browser demonstration. Fast Desktop navigation dispatched to YouTube search results and TikTok Explore. The first TikTok scrolling attempt safely returned NOT_EXECUTED/TARGET_NOT_FOUND when the tab title changed during page loading; no blind retry occurred. A new attempt verified the unique browser HWND/process and stable page title across consecutive observations. After navigation, real scroll input on both YouTube and TikTok succeeded; before/after targeted screenshots confirmed distinctly changed visible content and scroll positions. Original browser tabs and profiles were not used. The temporary browser profiles and all owned live demo processes were closed/cleaned. No public interaction was sent.

This is observed live end-to-end evidence for local startup, window listing/focus, one UIA button invocation, browser navigation, pointer scrolling and scoped screenshots. It is not broad GUI coverage, proof of native-input performance, cross-user isolation, simultaneous real desktop input, or release certification. Full isolated regression remains required. Detailed local demo logs and screenshots remain untracked; no user desktop pixels are published in this repository.

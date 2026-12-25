# Official MCP SDK checks (non-GUI)

Independent client-side regression tests using the official JavaScript client package, @modelcontextprotocol/client 2.6.0, from the reviewed npm lockfile. The test scripts were copied verbatim from the measured local run; they do not call native pointer, keyboard, screenshot, focus or UIA tools.

**Safety precondition:** Use a clean test Windows runner or a disposable local test session. The scoped Fast Desktop daemon must be absent, and no genuine desktop task should be in progress. Run the project's non-GUI Python contract suite first and require its SCOPED_DAEMON_ABSENT and NO_DAEMON_CREATED checks to pass. Do not start, stop, kill, replace or reconfigure an installed daemon to run these checks. If the absence precondition cannot be satisfied, skip and report that limitation. The smoke check explicitly expects fast_desktop_status to fail closed without the daemon; that call is non-mutating even if a race changes daemon availability.

From the project root after a fresh build, choose its exact candidate directory (artifacts/verified-03 is just an example). Node.js 24.x and npm are required. The measured local run used Node.js 24.11.1 and npm 11.6.2. Use a supported patch and the package-lock.json, not a floating SDK release.

    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_ROOT = Split-Path -Parent (Get-Command dotnet -ErrorAction Stop).Source
    $env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
    Push-Location tests/sdk-client
    try {
        npm ci --ignore-scripts --no-fund --no-audit
        if ($LASTEXITCODE -ne 0) { throw 'Locked SDK install failed.' }
        npm audit --audit-level=low
        if ($LASTEXITCODE -ne 0) { throw 'SDK dependency audit failed.' }
    } finally { Pop-Location }
    node tests/sdk-client/smoke.mjs artifacts/verified-03/fast-desktop.exe artifacts/verified-03/sdk-smoke.json
    if ($LASTEXITCODE -ne 0) { throw 'Official SDK smoke failed.' }
    node tests/sdk-client/stress.mjs artifacts/verified-03/fast-desktop.exe artifacts/verified-03/sdk-stress.json
    if ($LASTEXITCODE -ne 0) { throw 'Official SDK stress failed.' }

For a separately located portable .NET runtime, set DOTNET_ROOT and DOTNET_ROOT_X64 to its verified runtime directory rather than a system dotnet shortcut. Installation and audit contact the configured package registry for dependencies/advisories. MCP tests subsequently use only local stdio. No app telemetry, push, publish or artifact upload is part of this suite. Output evidence goes into Git-ignored artifacts/ and contains the actual executable SHA-256. Do not commit node_modules or generated results.

Smoke validates legacy, automatic modern discovery, and pinned 2026-07-28 modern negotiation. A legacy client can ping; the modern era intentionally does not offer ping and uses a repeated tools/list instead. Stress exercises eight independent stdio bridges (alternating legacy/modern) with 100 tools/list requests each, four in flight per client. This tests transport/protocol concurrency, not throughput of shared native desktop input, daemon scheduling under live GUI contention, or real-client GUI compatibility. Results and limitations for the previously measured candidate are in docs/VERIFICATION.md.

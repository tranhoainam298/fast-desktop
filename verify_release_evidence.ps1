[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$TestEvidence,
    [string]$GuiEvidence,
    [switch]$Preview,
    [switch]$OwnerApprovedStableRelease
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = [IO.Path]::GetFullPath($PSScriptRoot)
$build = (Resolve-Path -LiteralPath $BuildDirectory -ErrorAction Stop).ProviderPath
$manifestPath = Join-Path $build 'build-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw 'Missing fresh build manifest.' }
$m = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($m.schema -ne 1 -or $m.status -ne 'BUILD_ONLY_NOT_RELEASE_VERIFIED' -or $m.binary -ne 'fast-desktop.exe') { throw 'Invalid build manifest.' }
if ($m.sdk -notmatch '^10\.' -or $m.binary_sha256 -notmatch '^[a-fA-F0-9]{64}$') { throw 'Invalid SDK or binary digest.' }
$created = [DateTimeOffset]::Parse($m.createdUtc, [Globalization.CultureInfo]::InvariantCulture)
if ($created -gt [DateTimeOffset]::UtcNow.AddMinutes(5)) { throw 'Manifest date is invalid.' }
$bin = Join-Path $build $m.binary
if (-not (Test-Path -LiteralPath $bin -PathType Leaf)) { throw 'Missing binary.' }
$hash = (Get-FileHash -LiteralPath $bin -Algorithm SHA256).Hash
if ($hash -ne $m.binary_sha256 -or (Get-Item -LiteralPath $bin).Length -ne $m.binary_size) { throw 'Binary mismatch.' }
$expected = @(Get-ChildItem -LiteralPath $root -File | Where-Object { $_.Extension -in '.cs','.csproj' -or $_.Name -in 'packages.lock.json','global.json' } | Select-Object -ExpandProperty Name | Sort-Object)
$recorded = @($m.sources | ForEach-Object { [string]$_.path } | Sort-Object)
if ($expected.Count -lt 9 -or $expected.Count -ne $recorded.Count -or (Compare-Object $expected $recorded)) { throw 'Incomplete or stale source manifest.' }
foreach ($entry in $m.sources) {
    if ([IO.Path]::GetFileName($entry.path) -ne $entry.path) { throw 'Invalid manifest source path.' }
    $candidate = Join-Path $root $entry.path
    if ((Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash -ne $entry.sha256) { throw "Source hash changed: $($entry.path)" }
}
function Assert-Evidence([string]$path, [string]$mode) {
    if (-not $path -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $mode evidence." }
    $e = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($e.schema_version -ne 1 -or $e.mode -ne $mode -or $e.binary_sha256 -ne $hash -or $e.status -ne 'PASS') { throw "Wrong binary, mode, or failed $mode evidence." }
    $start = [DateTimeOffset]::Parse($e.started_at_utc, [Globalization.CultureInfo]::InvariantCulture)
    $finish = [DateTimeOffset]::Parse($e.finished_at_utc, [Globalization.CultureInfo]::InvariantCulture)
    if ($start -lt $created -or $finish -lt $start -or $finish -gt [DateTimeOffset]::UtcNow.AddMinutes(5)) { throw "Stale or invalid $mode evidence time." }
    $checks = @($e.checks)
    if ($checks.Count -lt 1 -or @($checks | Where-Object { $_.status -ne 'PASS' -or [string]::IsNullOrWhiteSpace($_.name) }).Count -gt 0) { throw "Incomplete $mode checks." }
    if (@($checks | Select-Object -ExpandProperty name -Unique).Count -ne $checks.Count) { throw "Repeated $mode check names." }
    $required = if ($mode -eq 'non-gui') {
        @('IPC_SELF_TEST','SCOPED_DAEMON_ABSENT','LEGACY_INITIALIZE','LEGACY_TOOL_SCHEMA','PING_ROUND_TRIP','MALFORMED_JSON','INVALID_JSONRPC_REQUEST','UNKNOWN_REQUEST_ID','UNKNOWN_NOTIFICATION_NO_REPLY','MALFORMED_PARAMS_ID','UNKNOWN_TOOL','MCP_NO_DAEMON_FAIL_CLOSED','CLI_NO_DAEMON_FAIL_CLOSED','MODERN_DISCOVERY','MODERN_TOOL_SCHEMA','MODERN_UNSUPPORTED_VERSION','OVERSIZED_FRAME_REJECTED','NO_DAEMON_CREATED','MCP_INVALID_ACTION_PREFLIGHT','MCP_CAPTURE_EXPLICIT_TARGET_REQUIRED','CLI_CAPTURE_EXPLICIT_TARGET_REQUIRED','CLI_INVALID_SYNTAX_PREFLIGHT','MCP_EFFECTFUL_ARGUMENT_PREFLIGHT','MODERN_INCOMPLETE_METADATA')
    } else {
        if ($e.fixture_sha256 -notmatch '^[a-fA-F0-9]{64}$') { throw 'Missing or invalid fixture digest.' }
        @('FIXTURE_READY','OWNED_DAEMON_READY','FIXTURE_IDENTITY','EXACT_FIXTURE_FOREGROUND','FIXTURE_OBSERVATION_VERIFIED','UIA_BUTTON_OBSERVED_ONCE','OWNED_PROCESSES_STOPPED')
    }
    $names = @($checks | Select-Object -ExpandProperty name)
    foreach ($name in $required) { if ($name -notin $names) { throw "Missing $mode assertion: $name" } }
}
Assert-Evidence $TestEvidence 'non-gui'
if ($Preview) {
    if ($OwnerApprovedStableRelease) { throw 'Use either stable approval or preview, not both.' }
    Write-Host 'Preview only: source and executable hashes match; recent passing non-GUI evidence recorded.'
    Write-Host 'Not a stable release; do not distribute without verified rights and explicit approval.'
}
else {
    if (-not $OwnerApprovedStableRelease) { throw 'Stable release requires explicit owner approval after manual review.' }
    if (-not (Test-Path -LiteralPath (Join-Path $root 'LICENSE') -PathType Leaf)) { throw 'No owner-approved LICENSE present.' }
    Assert-Evidence $GuiEvidence 'isolated-gui'
    Write-Host 'Hash-bound non-GUI and narrow isolated-GUI smoke evidence match. This is not production certification; full independent Windows and cross-agent regression, provenance/security review and release checklist still required.'
}

# Assemble a local preview review archive only. Never publishes or touches installed runtime.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][switch]$Preview,
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$TestEvidence,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $Preview) { throw 'This command supports explicitly requested local preview packages only.' }
$root = [IO.Path]::GetFullPath($PSScriptRoot)
$artifacts = [IO.Path]::GetFullPath((Join-Path $root 'artifacts'))
$build = (Resolve-Path -LiteralPath $BuildDirectory -ErrorAction Stop).ProviderPath
& (Join-Path $root 'verify_release_evidence.ps1') -BuildDirectory $build -TestEvidence $TestEvidence -Preview
$dest = if ([IO.Path]::IsPathRooted($Destination)) { [IO.Path]::GetFullPath($Destination) } else { [IO.Path]::GetFullPath((Join-Path $root $Destination)) }
if ([IO.Path]::GetDirectoryName($dest) -ne $artifacts -or [IO.Path]::GetExtension($dest) -ne '.zip') { throw 'Destination must be a new .zip directly under artifacts/.' }
if (Test-Path -LiteralPath $dest) { throw 'Destination already exists; use a new name.' }
if ((Get-Item -LiteralPath $artifacts).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked artifact paths are unsupported.' }
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$entries = [ordered]@{}
foreach ($file in (Get-ChildItem -LiteralPath $root -File | Where-Object { $_.Extension -in '.cs','.csproj' -or $_.Name -in 'README.md','SECURITY.md','CONTRIBUTING.md','LICENSE','build.ps1','verify_release_evidence.ps1','create_package.ps1','create_zip.ps1','create_final_package.ps1','global.json','packages.lock.json' })) {
    $entries[$file.Name] = $file.FullName
}
# Deliberate filename allowlist prevents personal logs, generated files and historical outputs.
foreach ($dir in 'docs','skills','dist/configs','dist/scripts') {
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $root $dir) -Recurse -File | Where-Object { $_.Extension -in '.md','.json','.toml','.ps1','.bat' })) {
        $name = [IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
        $entries[$name] = $file.FullName
    }
}
foreach ($name in 'docs/media/fast-desktop-hero.svg','dist/README.md','references/SETUP.md','tests/test_gesture_contracts.py','tests/test_gesture_gui.py','tests/test_manual_observe.py','tests/test_manual_gestures.py','tests/test_manual_browser.py','tests/test_manual_desktop_apps.py','tests/test_manual_office.py','tests/ManualGestureFixture/ManualGestureFixture.csproj','tests/ManualGestureFixture/Program.cs','tests/test_invalid_matrix.py','tests/test_ipc_repeat.py','tests/test_modifier_guard.ps1','tests/test_package_privacy.py','tests/ManualFixture.ps1','tests/README.md','tests/run_all_tests.ps1','tests/run_mutation_tests.ps1','tests/TestFixture/Program.cs','tests/TestFixture/TestFixture.csproj','tests/sdk-client/smoke.mjs','tests/sdk-client/stress.mjs','tests/IpcStressHarness/Program.cs','tests/IpcStressHarness/IpcStressHarness.csproj','tests/IpcStressHarness/README.md','tests/sdk-client/package.json','tests/sdk-client/package-lock.json','tests/sdk-client/README.md','benchmarks/run_final_benchmarks.ps1','benchmarks/benchmark_protocol.py','references/mcp-tools-2.3.0.json','.gitignore','.gitattributes','.github/workflows/windows-ci.yml','.github/dependabot.yml') {
    $f = Join-Path $root $name
    if (-not (Test-Path -LiteralPath $f -PathType Leaf)) { throw "Required source absent: $name" }
    $entries[$name] = $f
}
$entries['candidate/fast-desktop.exe'] = Join-Path $build 'fast-desktop.exe'
$entries['candidate/build-manifest.json'] = Join-Path $build 'build-manifest.json'
$entries['candidate/non-gui.json'] = (Resolve-Path -LiteralPath $TestEvidence -ErrorAction Stop).ProviderPath
foreach ($proofName in 'sdk-smoke.json','sdk-stress.json','benchmark.json','non-gui-independent.json','manual-mcp-observe-benchmark.json','gesture-matrix-bound.json','browser-loopback.json','input-matrix.json','ipc-repeat-stress.json') {
    $proofFile = Join-Path $build $proofName
    if (Test-Path -LiteralPath $proofFile -PathType Leaf) {
        $proof = Get-Content -LiteralPath $proofFile -Raw | ConvertFrom-Json
        $manifest = Get-Content -LiteralPath (Join-Path $build 'build-manifest.json') -Raw | ConvertFrom-Json
        if ($proof.binary_sha256 -ne $manifest.binary_sha256) { throw "Mismatched optional evidence: $proofName" }
        $props = @($proof.PSObject.Properties.Name)
        switch ($proofName) {
            'sdk-smoke.json' { if ('cases' -notin $props -or @($proof.cases).Count -ne 3 -or @($proof.cases | Where-Object { -not $_.pass }).Count) { throw 'SDK smoke evidence did not pass.' } }
            'sdk-stress.json' { if ($proof.ok -ne $proof.expected -or $proof.expected -ne 800 -or @($proof.errors).Count) { throw 'SDK stress evidence incomplete.' } }
            'benchmark.json' { if ($proof.status -ne 'COMPLETE') { throw 'Benchmark evidence incomplete.' } }
            { $_ -in 'manual-mcp-observe-benchmark.json','gesture-matrix-bound.json','browser-loopback.json' } {
                if ($proof.result -ne 'PASS' -or @($proof.checks.PSObject.Properties).Count -lt 1 -or @($proof.checks.PSObject.Properties | Where-Object { $_.Value -ne $true }).Count) { throw "Manual evidence failed: $proofName" }
            }
            default { if ($proof.status -ne 'PASS') { throw "Optional evidence failed: $proofName" } }
        }
        $entries["candidate/$proofName"] = $proofFile
    }
}
# CreateNew prevents destructive overwrite. Incomplete zip gets a .partial extension.
$temp = $dest + '.partial'
if (Test-Path -LiteralPath $temp) { throw 'Previous partial archive exists. Choose a new destination.' }
$stream = [IO.File]::Open($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try {
    $zip = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$true)
    try {
        foreach ($name in $entries.Keys) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$entries[$name],$name,[IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $zip.Dispose() }
} finally { $stream.Dispose() }
# Scan the completed temporary archive before naming it as a verified review package.
& python -B (Join-Path $root 'tests/test_package_privacy.py') --zip $temp
if ($LASTEXITCODE -ne 0) { throw 'Package privacy check failed; retained as .partial for local debugging.' }
[IO.File]::Move($temp,$dest)
Write-Host "Local preview archive created: $dest"
Get-FileHash -LiteralPath $dest -Algorithm SHA256
Write-Host 'This archive is a local binary review preview, not a public binary release.'

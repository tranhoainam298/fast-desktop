# Default release checks are deliberately non-GUI and fail closed.
[CmdletBinding()]
param(
    [string]$ExePath = (Join-Path $PSScriptRoot '..\dist\bin\fast-desktop.exe'),
    [string]$OutputDir = ''
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $ExePath).Path
if (-not $OutputDir) {
    $OutputDir = Join-Path $PSScriptRoot ('results\simulation-' + [Guid]::NewGuid().ToString('N'))
}
$target = [IO.Path]::GetFullPath($OutputDir)
if (Test-Path -LiteralPath (Join-Path $target 'test_results.json')) {
    throw 'Existing test evidence must not be overwritten. Use a new output directory.'
}
New-Item -ItemType Directory -Path $target -Force | Out-Null
$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) { throw 'Python 3 is required (no third-party packages).' }
& $python.Source -B (Join-Path $PSScriptRoot 'test_gesture_contracts.py') --exe $exe --evidence (Join-Path $target 'test_results.json')
$code = $LASTEXITCODE
Write-Host "Non-GUI test results: $(Join-Path $target 'test_results.json')"
Write-Host 'Interactive GUI, cross-user ACL, cross-session and real-agent latency: NOT RUN by this suite.'
exit $code

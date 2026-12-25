# Safe benchmark; no daemon, real window, pointer, keyboard, or screenshot.
[CmdletBinding()]
param(
    [string]$ExePath = (Join-Path $PSScriptRoot '..\dist\bin\fast-desktop.exe'),
    [string]$EvidencePath = '',
    [ValidateRange(30,1000)][int]$Samples = 30,
    [ValidateRange(1,100)][int]$Warmup = 5
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $ExePath).Path
if (-not $EvidencePath) {
    $EvidencePath = Join-Path $PSScriptRoot ('results\protocol-' + [Guid]::NewGuid().ToString('N') + '.json')
}
$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) { throw 'Python 3 is required (no third-party packages).' }
& $python.Source -B (Join-Path $PSScriptRoot 'benchmark_protocol.py') --exe $exe --samples $Samples --warmup $Warmup --evidence $EvidencePath
$code = $LASTEXITCODE
Write-Host "Non-GUI protocol benchmark: $EvidencePath"
exit $code

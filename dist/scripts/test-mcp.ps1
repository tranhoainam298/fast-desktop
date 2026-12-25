[CmdletBinding()]
param([Parameter(Mandatory)][string]$ExePath,[Parameter(Mandatory)][string]$EvidencePath)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $ExePath -ErrorAction Stop).ProviderPath
$test = Join-Path $PSScriptRoot '../../tests/test_gesture_contracts.py'
& python $test --exe $exe --evidence $EvidencePath
if ($LASTEXITCODE -ne 0) { throw "Non-GUI contract test failed: $LASTEXITCODE" }

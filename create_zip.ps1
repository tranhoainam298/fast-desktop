# Compatibility wrapper: all archive creation is explicit, local preview only.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][switch]$Preview,
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$TestEvidence,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'create_package.ps1') -Preview:$Preview -BuildDirectory $BuildDirectory -TestEvidence $TestEvidence -Destination $Destination

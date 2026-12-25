# Non-mutating configuration helper; no installation or daemon launch.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ExePath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$exe = Get-Item -LiteralPath (Resolve-Path -LiteralPath $ExePath -ErrorAction Stop).ProviderPath
if ($exe.PSIsContainer -or $exe.Name -ne 'fast-desktop.exe') { throw 'Choose the exact Fast Desktop candidate executable.' }
$entry = [ordered]@{ command = $exe.FullName; args = @('--mcp') }
Write-Host 'JSON client example (merge only your entry into existing config manually):'
[ordered]@{ mcpServers = [ordered]@{ 'fast-desktop' = $entry } } | ConvertTo-Json -Depth 5
# Encode the executable path as a TOML basic string with JSON string escaping.
$quoted = $exe.FullName.Replace('\','/') | ConvertTo-Json -Compress
Write-Host 'Codex TOML example:'
Write-Output '[mcp_servers.fast-desktop]'
Write-Output ("command = " + $quoted)
Write-Output 'args = ["--mcp"]'
Write-Output 'startup_timeout_sec = 15'
Write-Output 'tool_timeout_sec = 60'
Write-Host 'No files or settings were changed. Run only in the authorized interactive session.'

# Read-only diagnostics for a trusted local Fast Desktop executable.
# This script never starts a daemon, changes config, enumerates window titles or captures screenshots.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ExePath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$exe = Get-Item -LiteralPath (Resolve-Path -LiteralPath $ExePath).ProviderPath
if ($exe.PSIsContainer -or $exe.Name -ne 'fast-desktop.exe') { throw 'Select the trusted Fast Desktop executable.' }
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Fast Desktop requires Windows.' }
$report = [ordered]@{
    binary_sha256 = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    os = 'Windows'
    architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    daemon = 'unknown'
    version = $null
    capabilities = @()
    next_step = $null
}
$si = [Diagnostics.ProcessStartInfo]::new()
$si.FileName = $exe.FullName
$si.ArgumentList.Add('status')
$si.UseShellExecute = $false
$si.CreateNoWindow = $true
$si.RedirectStandardOutput = $true
$si.RedirectStandardError = $true
$p = [Diagnostics.Process]::new()
$p.StartInfo = $si
try {
    if (-not $p.Start()) { throw 'Could not start trusted binary.' }
    $stdout = $p.StandardOutput.ReadToEndAsync()
    $stderr = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit(6000)) {
        $p.Kill()
        $null = $p.WaitForExit(1000)
        $report.daemon = 'probe_timeout'
        $report.next_step = 'Check the local runtime and daemon session. Do not replay GUI actions.'
    } else {
        $raw = $stdout.GetAwaiter().GetResult()
        $null = $stderr.GetAwaiter().GetResult()
        $response = $null
        try { $response = $raw | ConvertFrom-Json -AsHashtable -ErrorAction Stop } catch {}
        if ($response -is [System.Collections.IDictionary] -and $response.Contains('version') -and $response.Contains('capabilities')) {
            $report.daemon = 'responding'
            $report.version = $response.version
            $report.capabilities = @($response.capabilities)
            $report.next_step = 'Discover MCP tools through your configured local client before acting.'
        } elseif ($response -is [System.Collections.IDictionary] -and $response.Contains('errorCode') -and $response.errorCode -eq 'DAEMON_UNAVAILABLE') {
            $report.daemon = 'unavailable'
            $report.next_step = 'If authorized, start the same executable with daemon in your interactive session, then rerun doctor.'
        } else {
            $report.daemon = 'probe_failed'
            $report.next_step = 'Check the trusted standalone Rust executable, matching binary/daemon, and the local permission boundary.'
        }
    }
} catch {
    $report.daemon = 'probe_failed'
    $report.next_step = 'Check executable trust, the trusted standalone Rust executable, and the local permission boundary.'
} finally {
    $p.Dispose()
}
$report | ConvertTo-Json -Depth 5
if ($report.daemon -ne 'responding') { exit 1 }

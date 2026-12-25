[CmdletBinding()]
param(
    [string]$OutputDirectory = ("artifacts/candidate-" + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)),
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows build required.' }
$root = [IO.Path]::GetFullPath($PSScriptRoot)
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $root 'artifacts'))
if (-not (Test-Path -LiteralPath $artifactRoot)) { New-Item -ItemType Directory -Path $artifactRoot | Out-Null }
if ((Get-Item -LiteralPath $artifactRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked artifact directories are unsupported.' }
$out = if ([IO.Path]::IsPathRooted($OutputDirectory)) { [IO.Path]::GetFullPath($OutputDirectory) } else { [IO.Path]::GetFullPath((Join-Path $root $OutputDirectory)) }
if (-not $out.StartsWith($artifactRoot + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'Output directory must be under artifacts/.' }
if (Test-Path -LiteralPath $out) { throw 'Choose a fresh output directory. Existing builds will not be overwritten.' }
# Require a direct child of artifacts to prevent unexpected link traversal.
if ([IO.Path]::GetDirectoryName($out) -ne $artifactRoot) { throw 'Use a direct child of artifacts/.' }
$project = Join-Path $root 'fast-desktop.csproj'
if (-not (Test-Path -LiteralPath (Join-Path $root 'packages.lock.json') -PathType Leaf)) { throw 'Missing packages.lock.json; obtain the reviewed lock file before rebuilding.' }
$files = @(Get-ChildItem -LiteralPath $root -File | Where-Object { $_.Extension -in '.cs','.csproj' -or $_.Name -in 'packages.lock.json','global.json' } | Sort-Object Name)
if (($files | Where-Object Extension -eq '.cs').Count -lt 8) { throw 'Source files missing.' }
$before = @($files | ForEach-Object { [ordered]@{ path = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } })
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
Push-Location $root
try {
    $sdk = & $Dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdk -notmatch '^10\.') { throw "A supported .NET 10 SDK is required; detected $sdk" }
    $argsList = @('publish',$project,'-c','Release','-r','win-x64','--self-contained','false','-o',$out,'--nologo','-p:PublishSingleFile=true','-p:NuGetAudit=true','-p:NuGetAuditMode=all','-p:RestoreLockedMode=true','-warnaserror')
    & $Dotnet @argsList
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $LASTEXITCODE. No success manifest written." }
    $binary = Join-Path $out 'fast-desktop.exe'
    if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) { throw 'Publish did not produce its executable.' }
    $after = @($files | ForEach-Object { [ordered]@{ path = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } })
    if (($before | ConvertTo-Json -Depth 4 -Compress) -ne ($after | ConvertTo-Json -Depth 4 -Compress)) { throw 'Source changed during build.' }
    $manifest = [ordered]@{
        schema = 1
        status = 'BUILD_ONLY_NOT_RELEASE_VERIFIED'
        createdUtc = [DateTime]::UtcNow.ToString('o')
        sdk = [string]$sdk
        target = 'win-x64 framework-dependent'
        binary = 'fast-desktop.exe'
        binary_sha256 = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash
        binary_size = (Get-Item -LiteralPath $binary).Length
        sources = $before
    }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $out 'build-manifest.json') -Encoding utf8
    Write-Host "Build candidate ready: $out"
    Write-Host 'No GUI, security or release certification implied.'
}
finally { Pop-Location }

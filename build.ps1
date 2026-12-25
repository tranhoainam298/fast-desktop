# Build a fresh standalone Windows x64 Rust candidate. No desktop input or installation.
[CmdletBinding()]
param([string]$OutputDirectory = '', [switch]$Offline)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=$PSScriptRoot
if ($env:OS -ne 'Windows_NT') { throw 'Fast Desktop currently targets Windows x64.' }
if (-not $OutputDirectory) { $OutputDirectory=Join-Path $root ('artifacts/rust-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,6)) }
$out=[IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw 'Output directory must be new. Do not overwrite a previous executable.' }
$cargo=Get-Command cargo -ErrorAction Stop
$oldFlags=$env:CARGO_ENCODED_RUSTFLAGS
$oldPlain=$env:RUSTFLAGS
try {
    # Remap source, Windows user and registry paths before compiling public binaries.
    $homePath=[Environment]::GetFolderPath('UserProfile')
    $cargoHome=if ($env:CARGO_HOME) { [IO.Path]::GetFullPath($env:CARGO_HOME) } else { Join-Path $homePath '.cargo' }
    $flags=@("--remap-path-prefix=$root=/fast-desktop-src","--remap-path-prefix=$($root.Replace('\','/'))=/fast-desktop-src","--remap-path-prefix=$cargoHome=/cargo-home","--remap-path-prefix=$($cargoHome.Replace('\','/'))=/cargo-home","--remap-path-prefix=$homePath=/build-home","--remap-path-prefix=$($homePath.Replace('\','/'))=/build-home")
    $env:CARGO_ENCODED_RUSTFLAGS=$flags -join [char]31
    $env:RUSTFLAGS=$null
    $target=Join-Path $root 'target'
    Push-Location $root
    try {
        $args=@('+1.100.0','build','--release','--locked','--target','x86_64-pc-windows-msvc','--target-dir',$target)
        if($Offline){$args+='--offline'}
        & $cargo.Source @args
        if($LASTEXITCODE -ne 0){throw 'Cargo build failed.'}
        $exe=Join-Path $target 'x86_64-pc-windows-msvc/release/fast-desktop.exe'
        if(-not (Test-Path -LiteralPath $exe -PathType Leaf)){throw 'Rust build executable missing.'}
        New-Item -ItemType Directory -Path $out -ErrorAction Stop | Out-Null
        Copy-Item -LiteralPath $exe -Destination (Join-Path $out 'fast-desktop.exe')
        Get-FileHash -LiteralPath (Join-Path $out 'fast-desktop.exe') -Algorithm SHA256 | Format-List
        Write-Host "Fresh standalone executable: $out"
    } finally { Pop-Location }
} finally { $env:CARGO_ENCODED_RUSTFLAGS=$oldFlags; $env:RUSTFLAGS=$oldPlain }

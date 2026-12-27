#Requires -Version 5.1
<#
.SYNOPSIS
Build and verify a local release candidate. This never tags, pushes or publishes.
#>
[CmdletBinding()]
param(
    [switch]$Offline,
    [switch]$UiTest,
    [switch]$DisplayTest,
    [string]$Iscc,
    [string]$SigningThumbprint
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part project version.' }
$python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
& $python -c "import sys; sys.exit(0 if sys.version_info >= (3,10) else 1)"
if ($LASTEXITCODE) { throw 'Python 3.10 or newer is required.' }
if (!$Iscc) { $Iscc = & (Join-Path $PSScriptRoot 'Get-InnoSetup.ps1') -Offline:$Offline }

# Keep the matching native source beside downloads, outside the two playable packages.
$coreName = 'libmpv-source-20261204.tar.xz'
$coreHash = '9822f7d95a0932607ec54bd05166b1d8519742c3e1699c7ef713cfd826f27ebc'
$coreUrl = "https://github.com/getmydia/media_kit_hdr/releases/download/libmpv-source-20261204/$coreName"
$cache = Join-Path $root '.artifacts\download'
$core = Join-Path $cache $coreName
if (![IO.File]::Exists($core)) {
    if ($Offline) { throw "Offline cache miss. Supply $core from $coreUrl" }
    $null = [IO.Directory]::CreateDirectory($cache)
    $partial = "$core.part"
    Write-Host "Fetching $coreName (about 1 GiB) ..."
    & curl.exe --fail --location --proto '=https' --proto-redir '=https' --retry 3 --connect-timeout 30 --speed-limit 1024 --speed-time 90 --continue-at - --output $partial $coreUrl
    if ($LASTEXITCODE) { throw "Source download interrupted. Rerun to resume, or supply $core." }
    if ((Get-FileHash -LiteralPath $partial).Hash -ne $coreHash) { throw "Incorrect source archive: $partial" }
    [IO.File]::Move($partial, $core)
}
if ((Get-FileHash -LiteralPath $core).Hash -ne $coreHash) { throw "Unexpected native source: $core" }

# Only copy the named, verified files. Other builds and a user's files in dist stay separate.
$prefix = "LovisPlayer-$version"
$stage = Join-Path $root ".artifacts\release\$([guid]::NewGuid().ToString('N'))"
$folder = Join-Path $root "dist\$prefix-release"
if (Test-Path -LiteralPath $folder) {
    $folder += '-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
}
$null = [IO.Directory]::CreateDirectory($stage)
try {
    & (Join-Path $PSScriptRoot 'Build.ps1') -PinnedSdk -Test -Installer -OutputDirectory $stage -Iscc $Iscc `
        -UiTest:$UiTest -DisplayTest:$DisplayTest -Offline:$Offline -SigningThumbprint $SigningThumbprint
    & (Join-Path $PSScriptRoot 'Pack-Source.ps1') -OutputDirectory $stage
    $check = Join-Path $PSScriptRoot 'Verify-Release.py'
    & $python $check --folder $stage --installer
    if ($LASTEXITCODE) { throw 'Release verification failed.' }

    $ready = Join-Path $stage 'verified'
    $null = [IO.Directory]::CreateDirectory($ready)
    $sums = foreach ($file in @("$prefix-Setup-x64.exe", "$prefix-win-x64.zip", "$prefix-source.zip")) {
        [IO.File]::Move((Join-Path $stage $file), (Join-Path $ready $file))
        [IO.File]::ReadAllText((Join-Path $stage "$file.sha256")).Trim()
    }
    [IO.File]::Copy($core, (Join-Path $ready $coreName))
    $sums += "$coreHash  $coreName"
    [IO.File]::WriteAllLines((Join-Path $ready 'SHA256SUMS.txt'), [string[]]$sums, [Text.Encoding]::ASCII)
    & $python $check --folder $ready --installer --core-source
    if ($LASTEXITCODE) { throw 'Final checksum verification failed.' }
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $folder))
    [IO.Directory]::Move($ready, $folder)
    Write-Host "Local candidate: $folder"
    Write-Host 'Keep all five files together on the release page.'
} finally {
    $actual = (Resolve-Path -LiteralPath $stage).ProviderPath
    if ($actual -eq $stage -and [IO.Path]::GetFileName($actual) -match '^[0-9a-f]{32}$' -and
        [IO.Path]::GetDirectoryName($actual) -eq (Join-Path $root '.artifacts\release') -and
        !((Get-Item -LiteralPath $actual).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint))) {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}

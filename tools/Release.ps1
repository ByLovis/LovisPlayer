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

# Only the first release of a new libmpv build needs its source archive.
$planArgs = @('--plan')
if ($Offline) { $planArgs += '--offline' }
$json = & $python (Join-Path $PSScriptRoot 'libmpv_source.py') @planArgs
if ($LASTEXITCODE) { throw 'Could not verify the libmpv source release.' }
$source = $json | ConvertFrom-Json
if ($source.upload) {
    $cache = Join-Path $root '.artifacts\download'
    $core = Join-Path $cache $source.name
    if (![IO.File]::Exists($core)) {
        $null = [IO.Directory]::CreateDirectory($cache)
        $partial = "$core.part"
        Write-Host "Fetching $($source.name) (about 1 GiB) ..."
        & curl.exe --fail --location --proto '=https' --proto-redir '=https' --retry 3 --connect-timeout 30 --speed-limit 1024 --speed-time 90 --continue-at - --output $partial $source.upstream
        if ($LASTEXITCODE) { throw "Source download interrupted. Rerun to resume, or supply $core." }
        if ((Get-FileHash -LiteralPath $partial).Hash -ne $source.sha256) { throw "Incorrect source archive: $partial" }
        [IO.File]::Move($partial, $core)
    } elseif ((Get-FileHash -LiteralPath $core).Hash -ne $source.sha256) {
        throw "Unexpected native source: $core"
    }
} elseif ($Offline) {
    Write-Warning 'Offline reference only. Before publishing, run python tools/libmpv_source.py --check-remote.'
} else {
    Write-Host "Verified shared libmpv source: $($source.url)"
}
if (!$Iscc) { $Iscc = & (Join-Path $PSScriptRoot 'Get-InnoSetup.ps1') -Offline:$Offline }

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
    if ($source.upload) {
        [IO.File]::Copy($core, (Join-Path $ready $source.name))
        $sums += "$($source.sha256)  $($source.name)"
    } else {
        # Keep sha256sum -c usable with just this release's downloads.
        $sums += $source.reference
    }
    # GNU sha256sum on Git for Windows treats a trailing CR as part of the file name.
    $manifest = ($sums -join "`n") + "`n"
    [IO.File]::WriteAllText((Join-Path $ready 'SHA256SUMS.txt'), $manifest, [Text.Encoding]::ASCII)
    & $python $check --folder $ready --installer --core-source
    if ($LASTEXITCODE) { throw 'Final checksum verification failed.' }
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $folder))
    [IO.Directory]::Move($ready, $folder)
    Write-Host "Local candidate: $folder"
    Write-Host 'Attach the files in this directory and include the following in the release notes:'
    Write-Host $source.notes
} finally {
    $actual = (Resolve-Path -LiteralPath $stage).ProviderPath
    if ($actual -eq $stage -and [IO.Path]::GetFileName($actual) -match '^[0-9a-f]{32}$' -and
        [IO.Path]::GetDirectoryName($actual) -eq (Join-Path $root '.artifacts\release') -and
        !((Get-Item -LiteralPath $actual).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint))) {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}

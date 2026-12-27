#Requires -Version 5.1
<#
.SYNOPSIS
Prepares project-local Windows x64 dependencies. No installer, registry, or PATH changes.
.DESCRIPTION
Returns one object with Dotnet, DotnetRoot, SdkVersion, Mpv and Vulkan paths/version.
Offline forbids downloads. PinnedSdk requires the exact SDK instead of another stable 10.0 SDK.
CacheDirectory defaults to .artifacts\download. SevenZip selects a specific 7-Zip executable.
#>
[CmdletBinding()]
param(
    [switch]$Offline,
    [switch]$PinnedSdk,
    [string]$CacheDirectory,
    [string]$SevenZip
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$PSNativeCommandUseErrorActionPreference = $false
$architecture = $env:PROCESSOR_ARCHITECTURE
if ($env:PROCESSOR_ARCHITEW6432) { $architecture = $env:PROCESSOR_ARCHITEW6432 }
if ($env:OS -ne 'Windows_NT' -or $architecture -ne 'AMD64') {
    throw 'LovisPlayer requires Windows x64.'
}

$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root '.artifacts'
$localSdk = Join-Path $artifacts 'dotnet'
$native = Join-Path $root 'native\win-x64\libmpv-2.dll'
$vulkan = Join-Path $root 'native\win-x64\vulkan-1.dll'
if ($CacheDirectory) {
    $cache = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CacheDirectory)
} else {
    $cache = Join-Path $artifacts 'download'
}

$version = '10.0.405'
$sdkUrl = "https://builds.dotnet.microsoft.com/dotnet/Sdk/$version/dotnet-sdk-$version-win-x64.zip"
$sdkHash = '0F6F74B00A3A610520F722AE54EF00FDD5039DF797EAE23F42ED705A0D7D156759CA4AEDBF888F5039D60D75E9A547E330E03E3F73A567A06C519FB09237C282'
$mpvUrl = 'https://github.com/getmydia/media_kit_hdr/releases/download/libmpv-source-20261204/mpv-dev-x86_64-20261204-git-97f1d50712.7z'
$mpvHash = 'EAB23D8F7CCDC68E09C12372338A23FEE8E279E6F74DDCCC5B449CF2919AD201'
$dllHash = 'C9DF787DF3DA482524D5156819B5DBD348FC7DAA9B93F2D35F5DAD234B1EB1EA'
$vulkanUrl = 'https://sdk.lunarg.com/sdk/download/1.4.370.0/windows/VulkanRT-X64-1.4.370.0-Components.zip'
$vulkanHash = 'C6DA9E9A9CD77302E93FA4D1C5E1BBE7587ABAD80108D5DBEBEBE0D9EE9DD82F'
$loaderHash = '9498883131FF5CF0519700BDCDA52713C917B2355CC277AF8FADE5FD2FE45969'

function Assert-LovisHash {
    param([string]$File, [string]$Expected)
    $algorithm = if ($Expected.Length -eq 128) { 'SHA512' } else { 'SHA256' }
    $actual = (Get-FileHash -LiteralPath $File -Algorithm $algorithm).Hash
    if ($actual -ne $Expected) {
        throw "$algorithm mismatch for '$File'. Expected $Expected, got $actual. Check the file before retrying."
    }
}

function Get-LovisArchive {
    param([string]$Name, [string]$Uri, [string]$Hash)
    # Accept both the repository cache name and the upstream file name.
    foreach ($fileName in @($Name, [IO.Path]::GetFileName($Uri))) {
        $file = Join-Path $cache $fileName
        if ([IO.File]::Exists($file)) {
            Write-Host "Checking $fileName ..."
            Assert-LovisHash $file $Hash
            return $file
        }
    }
    $destination = Join-Path $cache $Name
    if ($Offline) { throw "Offline cache miss. Supply '$destination' from $Uri" }

    [void][IO.Directory]::CreateDirectory($cache)
    $part = "$destination.$([guid]::NewGuid().ToString('N')).part"
    try {
        Write-Host "Downloading $Name ..."
        Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $part -TimeoutSec 900 -UserAgent 'LovisPlayer-Bootstrap' | Out-Null
        Assert-LovisHash $part $Hash
        [IO.File]::Move($part, $destination)
        return $destination
    } finally {
        # This invocation's partial download only. Never remove an existing cache entry.
        if ([IO.File]::Exists($part)) { Remove-Item -LiteralPath $part -Force }
    }
}

function Test-LovisX64Host {
    param([string]$Path)
    # Read the PE machine type. An x86 host is not suitable even on 64-bit Windows.
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.BaseStream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5A4D) { return $false }
        $reader.BaseStream.Position = 60
        $offset = $reader.ReadUInt32()
        if ($offset -gt $reader.BaseStream.Length - 6) { return $false }
        $reader.BaseStream.Position = $offset
        return $reader.ReadUInt32() -eq 0x4550 -and $reader.ReadUInt16() -eq 0x8664
    } finally {
        $reader.Dispose()
    }
}

function Get-LovisSdk {
    param([string]$Folder, [switch]$DuringSetup)
    if (!$DuringSetup -and [IO.File]::Exists((Join-Path $Folder '.lovis-setup.pending'))) { return }
    $exe = Join-Path $Folder 'dotnet.exe'
    $sdkFolder = Join-Path $Folder 'sdk'
    if (![IO.File]::Exists($exe) -or ![IO.Directory]::Exists($sdkFolder)) { return }
    # Match global.json (10.0.100, latestFeature, stable SDKs only) without running an installer.
    $sdk = Get-ChildItem -LiteralPath $sdkFolder -Directory |
        Where-Object { $_.Name -match '^10\.0\.\d{3,}$' } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (!$sdk -or [version]$sdk.Name -lt [version]'10.0.100' -or ($PinnedSdk -and $sdk.Name -ne $version)) { return }
    if (!(Test-LovisX64Host $exe)) { return }
    foreach ($required in @('dotnet.dll', 'MSBuild.dll', 'Sdks\Microsoft.NET.Sdk.WindowsDesktop\Sdk\Sdk.targets')) {
        if (![IO.File]::Exists((Join-Path $sdk.FullName $required))) { return }
    }
    $packs = Join-Path $Folder 'packs\Microsoft.WindowsDesktop.App.Ref'
    if (![IO.Directory]::Exists($packs)) { return }
    $wpf = Get-ChildItem -LiteralPath $packs -Directory -Filter '10.0.*' |
        Where-Object { [IO.File]::Exists((Join-Path $_.FullName 'ref\net10.0\PresentationCore.dll')) } |
        Select-Object -First 1
    if (!$wpf) { return }
    return [pscustomobject]@{
        Dotnet = $exe
        DotnetRoot = $Folder
        SdkVersion = $sdk.Name
        Mpv = $native
        Vulkan = $vulkan
    }
}

function Find-LovisSdk {
    $selected = Get-LovisSdk $localSdk
    if ($selected) { return $selected }
    $folders = @($env:DOTNET_ROOT_X64, $env:DOTNET_ROOT)
    $folders += @(Get-Command dotnet.exe -CommandType Application -All -ErrorAction SilentlyContinue |
        ForEach-Object { Split-Path -Parent $_.Source })
    $folders += Join-Path $env:ProgramFiles 'dotnet'
    foreach ($folder in ($folders | Where-Object { $_ } | Select-Object -Unique)) {
        $selected = Get-LovisSdk ([IO.Path]::GetFullPath($folder))
        if ($selected) { return $selected }
    }
}

function Expand-LovisMpv {
    param([string]$Archive, [string]$Directory)
    # New Windows versions ship a bsdtar that understands 7z. Older builds need 7-Zip.
    if (!$SevenZip) {
        $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
        if ([IO.File]::Exists($tar)) {
            try {
                & $tar -xf $Archive -C $Directory 'libmpv-2.dll' 2>$null | Out-Null
                if ($LASTEXITCODE -eq 0) { return }
            } catch {
                Write-Verbose 'System tar could not extract this archive.'
            }
        }
        $tool = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
        if (![IO.File]::Exists($tool)) {
            $tool = Get-Command -Name '7z.exe','7za.exe','7zr.exe' -CommandType Application -ErrorAction SilentlyContinue |
                Select-Object -First 1 -ExpandProperty Source
        }
    } else {
        $tool = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SevenZip)
    }
    if (!$tool -or ![IO.File]::Exists($tool)) {
        throw 'A 7z-capable Windows tar or 7-Zip is required. Supply -SevenZip C:\Tools\7z.exe.'
    }
    & $tool e -y "-o$Directory" $Archive 'libmpv-2.dll' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7-Zip failed with exit code $LASTEXITCODE." }
}

if ([IO.File]::Exists($native)) { Assert-LovisHash $native $dllHash }
if ([IO.File]::Exists($vulkan)) { Assert-LovisHash $vulkan $loaderHash }
$result = Find-LovisSdk
if ($result -and [IO.File]::Exists($native) -and [IO.File]::Exists($vulkan)) { return $result }
if (!$result -and (Test-Path -LiteralPath $localSdk)) {
    throw "No suitable SDK found. '$localSdk' already exists. Inspect it and move it aside before retrying."
}

# Verify all archives before activating anything. File and directory moves do not overwrite targets.
$sdkZip = $null
$mpvArchive = $null
$vulkanZip = $null
if (!$result) { $sdkZip = Get-LovisArchive 'sdk.zip' $sdkUrl $sdkHash }
if (![IO.File]::Exists($native)) { $mpvArchive = Get-LovisArchive 'mpv-dev-20261204.7z' $mpvUrl $mpvHash }
if (![IO.File]::Exists($vulkan)) { $vulkanZip = Get-LovisArchive 'VulkanRT-1.4.370.0.zip' $vulkanUrl $vulkanHash }
[void][IO.Directory]::CreateDirectory($artifacts)
$stageName = 'setup-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$stage = Join-Path $artifacts $stageName
if (Test-Path -LiteralPath $stage) { throw 'Temporary directory name conflict. Run the script again.' }
[void][IO.Directory]::CreateDirectory($stage)
try {
    if ($mpvArchive) {
        $dll = Join-Path $stage 'libmpv-2.dll'
        Expand-LovisMpv $mpvArchive $stage
        Assert-LovisHash $dll $dllHash
    }
    if ($vulkanZip) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $loader = Join-Path $stage 'vulkan-1.dll'
        $archive = [IO.Compression.ZipFile]::OpenRead($vulkanZip)
        try {
            $entry = $archive.GetEntry('VulkanRT-X64-1.4.370.0-Components/x64/vulkan-1.dll')
            if (!$entry) { throw 'Missing x64 Vulkan loader.' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $loader)
        } finally { $archive.Dispose() }
        Assert-LovisHash $loader $loaderHash
    }
    if ($sdkZip) {
        Write-Host "Extracting .NET SDK $version ..."
        $sdkStage = Join-Path $stage 'sdk'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        # Atomically reserve an unused path before extraction. Windows can lock a newly
        # extracted SDK against directory renames. Never reuse an interrupted extraction.
        [void][IO.Directory]::CreateDirectory($sdkStage)
        [IO.File]::WriteAllText((Join-Path $sdkStage '.lovis-setup.pending'), $version)
        [IO.Directory]::Move($sdkStage, $localSdk)
        [IO.Compression.ZipFile]::ExtractToDirectory($sdkZip, $localSdk)
        $result = Get-LovisSdk $localSdk -DuringSetup
        if (!$result -or $result.SdkVersion -ne $version) { throw 'Extracted SDK failed validation.' }
        Remove-Item -LiteralPath (Join-Path $localSdk '.lovis-setup.pending')
    }
    if ($mpvArchive) {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($native))
        [IO.File]::Move($dll, $native)
    }
    if ($vulkanZip) {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($vulkan))
        [IO.File]::Move($loader, $vulkan)
    }
    return $result
} finally {
    # Clean only the temporary folder created above, never the whole artifacts directory.
    $created = Get-Item -LiteralPath $stage -Force -ErrorAction SilentlyContinue
    if ($created -and $created.Parent.FullName -eq $artifacts -and $created.Name -eq $stageName -and
        !($created.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $created.FullName -Recurse -Force
    }
}

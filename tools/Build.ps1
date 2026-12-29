#Requires -Version 5.1
<#
.SYNOPSIS
Build, test and package LovisPlayer on Windows x64.
.EXAMPLE
.\tools\Build.ps1 -Test -UiTest -DisplayTest -Publish -PinnedSdk
.EXAMPLE
.\tools\Build.ps1 -Offline -Test
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$Test,
    [switch]$UiTest,
    [switch]$DisplayTest,
    [switch]$Publish,
    [switch]$Offline,
    [switch]$PinnedSdk,
    [switch]$NoRestore,
    [switch]$Installer,
    [switch]$LocalBuild,
    [string]$OutputDirectory,
    [string]$Iscc,
    [string]$SigningThumbprint
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root '.artifacts'
$project = 'src\LovisPlayer.Desktop\LovisPlayer.Desktop.csproj'
$solution = 'LovisPlayer.slnx'
if ($Installer) { $Publish = $true }
$destination = if ($OutputDirectory) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
} else { Join-Path $root 'dist' }
if ($SigningThumbprint -and ($Offline -or !$Publish -or $SigningThumbprint -notmatch '^[0-9a-fA-F]{40}$')) {
    throw 'Code signing requires a certificate thumbprint and an online publish for timestamping.'
}

function Copy-LovisArtifact([string]$File) {
    $target = Join-Path $destination ([IO.Path]::GetFileName($File))
    Copy-Item -LiteralPath $File -Destination $target -Force
    $hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
    $line = "$hash  $([IO.Path]::GetFileName($target))" + [Environment]::NewLine
    [IO.File]::WriteAllText("$target.sha256", $line, [Text.Encoding]::ASCII)
    Write-Host "$target  $hash"
}

function Invoke-LovisDotnet {
    param([string[]]$Arguments)
    & $deps.Dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE."
    }
}

# Whisper.net 1.9.6 ships different builds of the same DLLs for CPU and Vulkan.
# Pin each backend independently, including the files used by the UI test worker.
$captionHashes = @{
    'runtimes/win-x64/ggml-base-whisper.dll' = 'b98e1f869d020146a5135265133e82cfcf12c651e414349a72b95496cb3a1e78'
    'runtimes/win-x64/ggml-cpu-whisper.dll' = 'ed7d9db2d2759baf364e7727d29b0900786665f7eb2f290dfb4bc85fa2944616'
    'runtimes/win-x64/ggml-whisper.dll' = '036c54a30f328ae56e8101d407e505616e4f4edeb27b908601bd04f8a28d6a99'
    'runtimes/win-x64/whisper.dll' = '0058bc8adaedfe007ab91bc9900ab62630b5c3b6ed278331ee80e02396a2b388'
    'runtimes/vulkan/win-x64/ggml-base-whisper.dll' = 'c93203d665cc1dff6d8a30887780f714dbad488dff35e77bb69d7580c6507bc3'
    'runtimes/vulkan/win-x64/ggml-cpu-whisper.dll' = '06fc010ea462f92024dc15e60d83566be7b9349033009d26e0b5764934df25b6'
    'runtimes/vulkan/win-x64/ggml-vulkan-whisper.dll' = 'c580e2310b6bd5b5e76b07830abf2347014cda6008f6d51ee74ca20119955239'
    'runtimes/vulkan/win-x64/ggml-whisper.dll' = '33ba7c112cc450dcc8a10678bc155f8acc8988938522c43986ef27f20fdad34e'
    'runtimes/vulkan/win-x64/whisper.dll' = '8292f1e4134e2983d341d3d4a5cc666807793bc8e1136eee0756ffd23ac54006'
}
$vadHash = '2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987'
if ((Get-FileHash -LiteralPath (Join-Path $root 'src/LovisPlayer.Desktop/Assets/ggml-silero-v6.2.0.bin')).Hash -ne $vadHash) {
    throw 'Unexpected embedded Silero VAD model.'
}

function Assert-LovisLibraries([string]$Directory, [hashtable]$Hashes) {
    foreach ($name in $Hashes.Keys) {
        $path = Join-Path $Directory $name
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $Hashes[$name]) {
            throw "Unexpected native library: $path"
        }
    }
}

function Publish-LovisPackage {
    $version = ([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part project version.' }
    $name = "LovisPlayer-$version-win-x64"
    $stageParent = [IO.Path]::GetFullPath((Join-Path $artifacts 'package'))
    $stage = Join-Path $stageParent ([guid]::NewGuid().ToString('N'))
    $product = Join-Path $stage 'LovisPlayer'
    $null = [IO.Directory]::CreateDirectory($product)
    $null = [IO.Directory]::CreateDirectory($destination)
    try {
        if (-not $NoRestore) {
            Invoke-LovisDotnet (@('restore', $project, '-r', 'win-x64', '-p:SelfContained=true', '-p:PublishSingleFile=true') + $restoreArgs)
        }
        # Keep native WPF files and libmpv next to the executable. No extraction to the user's TEMP on startup.
        Invoke-LovisDotnet @('publish', $project, '--no-restore', '-c', $Configuration,
            '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:DebugType=None',
            '-p:DebugSymbols=false', '-p:PublishTrimmed=false', '-o', $product)

        foreach ($required in @('LovisPlayer.exe', 'libmpv-2.dll', 'vulkan-1.dll', 'Assets\HDR10.mp4', 'Assets\VideoGlass.glsl', 'wpfgfx_cor3.dll')) {
            if (-not (Test-Path -LiteralPath (Join-Path $product $required) -PathType Leaf)) {
                throw "Package is missing $required"
            }
        }
        Assert-LovisLibraries $product $libraryHashes
        Assert-LovisLibraries $product $captionHashes

        if ($SigningThumbprint) {
            $application = Join-Path $product 'LovisPlayer.exe'
            & signtool.exe sign /sha1 $SigningThumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $application
            if ($LASTEXITCODE) { throw 'Application signing failed.' }
            $sig = Get-AuthenticodeSignature -LiteralPath $application
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -ne $SigningThumbprint) {
                throw 'Application signature mismatch.'
            }
        }

        if ($UiTest -or $DisplayTest -or $Installer) {
            # Validate the actual bundled entry point before replacing a known-good archive.
            # This mode bypasses normal profiles, single-instance forwarding and user input.
            $probe = Start-Process -FilePath (Join-Path $product 'LovisPlayer.exe') -ArgumentList '--check-install' -WindowStyle Hidden -PassThru
            try {
                if (!$probe.WaitForExit(35000)) { throw 'The bundled player did not complete the installation check.' }
                if ($probe.ExitCode -ne 0) { throw "Bundled installation check failed with exit code $($probe.ExitCode)." }
                Write-Host 'PASS  WPF resources, bundled libmpv and local Vulkan loader, silent HDR10 decoding.'
            }
            finally { $probe.Dispose() }
        }

        foreach ($file in @('LICENSE', 'PRIVACY.md', 'TERMS.md', 'THIRD-PARTY-NOTICES.md')) {
            Copy-Item -LiteralPath (Join-Path $root $file) -Destination $product
        }
        Copy-Item -LiteralPath (Join-Path $root 'licenses') -Destination $product -Recurse
        $docs = Join-Path $product 'docs'
        $null = [IO.Directory]::CreateDirectory($docs)
        foreach ($document in @('Playback.md', 'Sources.md', 'Timeline.md', 'HDR10.md', 'Dependencies.md', 'Artwork.md', 'Glass.md', 'BackgroundTesting.md', 'Verification.md', 'Samples.md', 'LiveCaptions.md')) {
            $body = [IO.File]::ReadAllText((Join-Path $root "docs\$document"))
            $body = $body.Replace('(../src/LovisPlayer.Desktop/Assets/HDR10.mp4)', '(../Assets/HDR10.mp4)')
            $body = $body.Replace('](Guide.md', '](../README.md')
            # The runnable package has no source tree. Preserve the reference names as plain text.
            $body = $body -replace '\[([^\]]+)\]\(\.\./((?:tools|tests)/[^)]+|global\.json)\)', '$1 ($2)'
            [IO.File]::WriteAllText((Join-Path $docs $document), $body, [Text.UTF8Encoding]::new($false))
        }
        $guide = [IO.File]::ReadAllText((Join-Path $root 'docs\Guide.md'))
        $guide = $guide -replace '\]\(([A-Za-z0-9-]+\.md(?:#[^)]+)?)\)', '](docs/$1)'
        [IO.File]::WriteAllText((Join-Path $product 'README.md'), $guide, [Text.UTF8Encoding]::new($false))

        # Zip only the freshly staged build, never files added to dist by a previous run or the user.
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = Join-Path $stage "$name.zip"
        [IO.Compression.ZipFile]::CreateFromDirectory($product, $archive, [IO.Compression.CompressionLevel]::Optimal, $true)
        if ($Installer) {
            & (Join-Path $PSScriptRoot 'Compile-Installer.ps1') -Stage $stage -Version $version -Iscc $Iscc -SigningThumbprint $SigningThumbprint
            Copy-LovisArtifact (Join-Path $stage "LovisPlayer-$version-Setup-x64.exe")
        }
        Copy-LovisArtifact $archive
        $unpacked = Join-Path $destination $name
        $null = [IO.Directory]::CreateDirectory($unpacked)
        foreach ($item in Get-ChildItem -LiteralPath $product) {
            Copy-Item -LiteralPath $item.FullName -Destination $unpacked -Recurse -Force
        }
        Write-Host "App: $(Join-Path $unpacked 'LovisPlayer.exe')"
    }
    finally {
        # Only clean the freshly allocated GUID directory inside our local staging area.
        $resolved = (Resolve-Path -LiteralPath $stage).ProviderPath
        if ([IO.Path]::GetDirectoryName($resolved) -ne $stageParent -or
            $resolved -ne $stage -or [IO.Path]::GetFileName($resolved) -notmatch '^[a-f0-9]{32}$' -or
            (Get-Item -LiteralPath $resolved).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Refusing to clean an unexpected staging path.'
        }
        Remove-Item -LiteralPath $resolved -Force -Recurse
    }
}

$envBackup = @{}
foreach ($name in @('DOTNET_ROOT', 'DOTNET_ROOT_X64', 'DOTNET_CLI_HOME', 'DOTNET_CLI_TELEMETRY_OPTOUT',
    'DOTNET_NOLOGO', 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE', 'NUGET_PACKAGES', 'LovisLocalBuild')) {
    $envBackup[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
Push-Location -LiteralPath $root
try {
    $env:LovisLocalBuild = $LocalBuild.IsPresent.ToString()
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:DOTNET_CLI_HOME = Join-Path $artifacts 'cli'
    $env:NUGET_PACKAGES = Join-Path $artifacts 'packages'
    $deps = & (Join-Path $PSScriptRoot 'Bootstrap.ps1') -Offline:$Offline -PinnedSdk:$PinnedSdk
    $env:DOTNET_ROOT = $deps.DotnetRoot
    $env:DOTNET_ROOT_X64 = $deps.DotnetRoot
    Write-Host "Using .NET SDK $($deps.SdkVersion) in $($deps.DotnetRoot)"
    $restoreArgs = @('--configfile', (Join-Path $root 'NuGet.Config'))
    if ($Offline) {
        # NuGet still resolves installed framework packs from the local SDK and global-packages directory.
        $emptySource = Join-Path $artifacts 'offline-source'
        $null = [IO.Directory]::CreateDirectory($emptySource)
        $restoreArgs += @('--source', $emptySource, '-p:NuGetAudit=false')
    }
    if (-not $NoRestore) { Invoke-LovisDotnet (@('restore', $solution) + $restoreArgs) }
    Invoke-LovisDotnet @('build', $solution, '--no-restore', '-c', $Configuration, '-v:minimal')
    # An older pinned DLL may have an earlier timestamp than a previous build.
    $libraryHashes = @{
        'libmpv-2.dll' = (Get-FileHash -LiteralPath $deps.Mpv -Algorithm SHA256).Hash
        'vulkan-1.dll' = (Get-FileHash -LiteralPath $deps.Vulkan -Algorithm SHA256).Hash
    }
    foreach ($app in 'src\LovisPlayer.Desktop', 'tests\LovisPlayer.Tests', 'tests\LovisPlayer.UiTests') {
        $output = "$app\bin\$Configuration\net10.0-windows"
        Assert-LovisLibraries $output $libraryHashes
        if ($app -ne 'tests\LovisPlayer.Tests') {
            Assert-LovisLibraries $output $captionHashes
            if (-not (Test-Path -LiteralPath (Join-Path $output 'LovisPlayer.exe') -PathType Leaf)) {
                throw "Missing caption worker entry point in $output."
            }
        }
    }
    Write-Host "Verified app and test dependencies. libmpv SHA-256: $($libraryHashes['libmpv-2.dll'])"
    if ($Test) { Invoke-LovisDotnet @("tests\LovisPlayer.Tests\bin\$Configuration\net10.0-windows\LovisPlayer.Tests.dll") }
    $uiAssembly = "tests\LovisPlayer.UiTests\bin\$Configuration\net10.0-windows\LovisPlayer.UiTests.dll"
    if ($UiTest) { Invoke-LovisDotnet @($uiAssembly) }
    # Explicit hardware checks for a local interactive desktop. Leave the
    # ordinary UI suite usable on hosts with limited graphics capabilities.
    if ($DisplayTest) {
        foreach ($scenario in '--window-modes', '--resize', '--hud-idle', '--pinned', '--video-glass') {
            Write-Host "Display test $scenario"
            Invoke-LovisDotnet @($uiAssembly, $scenario)
        }
    }
    if ($Publish) { Publish-LovisPackage }
}
finally {
    Pop-Location
    foreach ($entry in $envBackup.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, 'Process')
    }
}

#Requires -Version 5.1
<#
.SYNOPSIS
Update the current user's installed copy from a trusted local Build.ps1 output.
.EXAMPLE
.\tools\Install-Local.ps1 -OutputDirectory .artifacts\local-update
.EXAMPLE
.\tools\Install-Local.ps1 -OutputDirectory .artifacts\local-update -RestartRunning
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$OutputDirectory,
    [switch]$RestartRunning,
    [switch]$OpenAfterInstall
)

$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess -or $env:OS -ne 'Windows_NT') { throw 'Use 64-bit PowerShell on Windows.' }
$props = Join-Path (Split-Path -Parent $PSScriptRoot) 'Directory.Build.props'
$version = ([xml][IO.File]::ReadAllText($props)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part project version.' }
$expected = [version]"$version.0"
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId

function Assert-LovisLocalPath([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:\\' -or $Path.Contains('"') -or [IO.Path]::GetFullPath($Path) -ne $Path) {
        throw "Expected an absolute local path: $Path"
    }
    $entry = Get-Item -LiteralPath $Path -Force
    while ($entry) {
        if ($entry.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected link: $($entry.FullName)" }
        if ($entry -is [IO.DirectoryInfo]) { $entry = $entry.Parent } else { $entry = $entry.Directory }
    }
}

function Get-LovisFileVersion([string]$Path, [switch]$Setup) {
    Assert-LovisLocalPath $Path
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    $company = if ($Setup) { 'ByLovis' } else { 'LovisPlayer' }
    $label = if ($Setup) { 'LovisPlayer Setup' } else { 'LovisPlayer' }
    if ($info.CompanyName.Trim() -ne $company -or $info.ProductName.Trim() -ne 'LovisPlayer' -or
        $info.FileDescription.Trim() -ne $label) { throw "Unexpected file identity: $Path" }
    # ProductVersion can carry a -local suffix and source revision.
    return [version]$info.FileVersion.Trim()
}

function Get-LovisInstallation {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\ByLovis.LovisPlayer_is1'
    $record = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
    if (!$record.InstallLocation -or $record.DisplayName -ne 'LovisPlayer' -or $record.Publisher -ne 'ByLovis') {
        throw 'No existing LovisPlayer installation for this user. Install it normally first.'
    }
    $dir = $record.InstallLocation.TrimEnd('\')
    Assert-LovisLocalPath $dir
    $uninstaller = $record.UninstallString.Trim('"')
    if ([IO.Path]::GetDirectoryName($uninstaller) -ne $dir -or
        [IO.Path]::GetFileName($uninstaller) -notmatch '^unins\d{3}\.exe$') { throw 'Unexpected uninstaller location.' }
    Assert-LovisLocalPath $uninstaller
    $exe = Join-Path $dir 'LovisPlayer.exe'
    $installed = Get-LovisFileVersion $exe
    if ($record.DisplayVersion -ne $installed.ToString(3)) { throw 'Installed version and registry disagree.' }
    if ($installed -gt $expected) { throw "Refusing to downgrade $installed to $expected." }
    return [pscustomobject]@{ Directory = $dir; Exe = $exe; Version = $installed }
}

function Get-InstalledLovisProcess([string]$Exe) {
    foreach ($process in Get-Process -Name LovisPlayer -ErrorAction SilentlyContinue) {
        if ($process.HasExited) { continue }
        if (!$process.Path) { throw 'Cannot verify a running LovisPlayer process.' }
        if ($process.Path -ne $Exe) { continue }
        if ($process.SessionId -ne $session) { throw 'This installation is in use by another desktop session.' }
        $process
    }
}

function Close-LovisWindows([string]$Exe) {
    $running = @(Get-InstalledLovisProcess $Exe)
    if (!$running.Count) { return $false }
    if (!$RestartRunning) { throw 'LovisPlayer is running. Close it normally or specify -RestartRunning.' }
    $visible = @($running | Where-Object { $_.MainWindowHandle -ne 0 })
    if ($visible.Count -ne 1) { throw 'Cannot identify a single LovisPlayer window. No process was stopped.' }
    $app = $visible[0]
    $window = $app.MainWindowHandle
    $timer = [Diagnostics.Stopwatch]::StartNew()
    # During playback the library is hidden. Closing the video first brings the
    # library back while media cleanup and the last playback report finish.
    if ($app.MainWindowTitle.EndsWith(" $([char]0xB7) LovisPlayer")) {
        if (!$app.CloseMainWindow()) { throw 'Playback did not accept a close request.' }
        while (!$app.HasExited -and $timer.Elapsed.TotalSeconds -lt 15) {
            Start-Sleep -Milliseconds 200
            $app.Refresh()
            if ($app.MainWindowHandle -ne $window -and $app.MainWindowTitle -eq 'LovisPlayer') { break }
        }
    }
    if (!$app.HasExited -and ($app.MainWindowTitle -ne 'LovisPlayer' -or !$app.CloseMainWindow())) {
        throw 'The library window could not be closed normally. Installation cancelled.'
    }
    # Caption workers share the executable. Never signal them or force termination.
    while (@(Get-InstalledLovisProcess $Exe).Count) {
        if ($timer.Elapsed.TotalSeconds -ge 45) { throw 'Timed out waiting for LovisPlayer to exit. Installation cancelled.' }
        Start-Sleep -Milliseconds 250
    }
    return $true
}

function Invoke-LovisHidden([string]$File, [string[]]$Arguments, [int]$Timeout) {
    $process = Start-Process -FilePath $File -WorkingDirectory (Split-Path -Parent $File) -WindowStyle Hidden -ArgumentList $Arguments -PassThru
    try {
        # Retain the OS handle for ExitCode when using Windows PowerShell 5.1.
        $null = $process.Handle
        if (!$process.WaitForExit($Timeout)) { throw "Timed out waiting for $File. The process was left running." }
        if ($process.ExitCode -ne 0) { throw "$File failed with exit code $($process.ExitCode)." }
    } finally { $process.Dispose() }
}

$output = (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath
$name = "LovisPlayer-$version-Setup-x64.exe"
$setup = Join-Path $output $name
$packed = Join-Path $output "LovisPlayer-$version-win-x64\LovisPlayer.exe"
Assert-LovisLocalPath "$setup.sha256"
$manifest = [IO.File]::ReadAllText("$setup.sha256").TrimEnd([char[]]"`r`n")
if ($manifest -notmatch '^([a-fA-F0-9]{64})  (.+)$' -or $Matches[2] -cne $name) { throw 'Unexpected installer checksum file.' }
$digest = $Matches[1]
$current = Get-LovisInstallation
if ((Get-LovisFileVersion $setup -Setup) -ne $expected -or (Get-LovisFileVersion $packed) -ne $expected) {
    throw "Provide a complete Build.ps1 -Installer output for $version."
}
if ($current.Directory -eq [IO.Path]::GetDirectoryName($packed) -or $current.Directory -eq $output) {
    throw 'Build output and installation must be separate.'
}
$appHash = (Get-FileHash -LiteralPath $packed -Algorithm SHA256).Hash
# Deny writes and replacement of the verified installer through process launch.
$stream = [IO.File]::OpenRead($setup)
try {
    if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $digest) { throw 'Installer SHA-256 mismatch.' }
    $restart = Close-LovisWindows $current.Exe
    $target = Get-LovisInstallation
    if ($target.Exe -ne $current.Exe -or $target.Version -ne $current.Version -or @(Get-InstalledLovisProcess $target.Exe).Count) {
        throw 'Installation changed or reopened. Try again.'
    }
    $options = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOCLOSEAPPLICATIONS', '/RESTARTEXITCODE=3010',
        ('/DIR="' + $target.Directory + '"'))
    Invoke-LovisHidden $setup $options 180000
} finally { $stream.Dispose() }

$updated = Get-LovisInstallation
if ($updated.Exe -ne $current.Exe -or $updated.Version -ne $expected -or
    (Get-FileHash -LiteralPath $updated.Exe -Algorithm SHA256).Hash -ne $appHash) {
    throw 'Installed executable does not match the local build.'
}
Invoke-LovisHidden $updated.Exe @('--check-install') 35000
Write-Host "Verified LovisPlayer $version at $($updated.Exe) SHA-256 $appHash"
if ($restart -or $OpenAfterInstall) {
    $started = Start-Process -FilePath $updated.Exe -WorkingDirectory $updated.Directory -WindowStyle Normal -PassThru
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (!$started.HasExited -and $timer.Elapsed.TotalSeconds -lt 15) {
            $started.Refresh()
            if ($started.MainWindowHandle -ne 0 -and $started.MainWindowTitle -eq 'LovisPlayer') { return }
            Start-Sleep -Milliseconds 200
        }
        throw 'Updated, but the library window did not reopen.'
    } finally { $started.Dispose() }
}

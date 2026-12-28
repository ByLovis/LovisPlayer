#Requires -Version 5.1
<#
.SYNOPSIS
Export just the source, tests, docs, build helpers, original assets and third-party notices.
The source snapshot excludes the third-party native binary and the SDK. Use Bootstrap.ps1 to obtain them.
#>
[CmdletBinding()]
param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part project version.' }
$name = "LovisPlayer-$version-source"
$dest = if ($OutputDirectory) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
} else { Join-Path $root 'dist' }
$null = [IO.Directory]::CreateDirectory($dest)
$zip = Join-Path $dest "$name.zip"
$files = [Collections.Generic.List[string]]::new()
foreach ($entry in @('.editorconfig', '.gitattributes', '.gitignore', 'Directory.Build.props', 'global.json', 'LovisPlayer.slnx',
    'LICENSE', 'PRIVACY.md', 'TERMS.md', 'SECURITY.md', 'CONTRIBUTING.md', 'CHANGELOG.md', 'installer\LovisPlayer.iss',
    '.github\ISSUE_TEMPLATE\bug.yml', '.github\ISSUE_TEMPLATE\feature.yml',
    '.github\pull_request_template.md', '.github\workflows\check.yml',
    'NuGet.Config', 'README.md', 'THIRD-PARTY-NOTICES.md', 'docs\images\home.png', 'docs\images\show.png',
    'docs\images\library.png', 'docs\images\movie.png', 'docs\images\episode.png', 'docs\images\controls.png',
    'docs\images\episode-compact.png', 'docs\images\hover-logo.png', 'docs\images\episode-play.png',
    'docs\images\library-collapsed.png', 'docs\images\shelf-actions.png',
    'docs\images\movie-hover.png', 'docs\images\glass-background.png',
    'docs\images\sidebar-motion.mp4', 'docs\images\library-selection.mp4', 'docs\images\slide-bright.png',
    'docs\images\settings-tracks.png', 'docs\images\settings-filter.png', 'docs\images\settings-narrow.png',
    'docs\images\delayed-credits.png', 'docs\images\settings-sources.png', 'docs\images\settings-updates.png',
    'docs\images\video-glass.png', 'docs\images\video-drawer.png', 'docs\images\video-chart.png',
    'docs\images\track-picker.png', 'docs\images\track-picker-compact.png', 'docs\images\track-picker-episode.png',
    'docs\images\drawer-1290.png', 'docs\images\network-emby.png', 'docs\images\network-corners.png',
    'docs\images\pointer.png', 'docs\images\episode-active.png', 'docs\images\episode-scroll.png',
    'docs\images\playback-options.png', 'docs\images\low-bitrate.png', 'docs\images\subtitle-drawer.png',
    'docs\images\ai-subtitles.png', 'docs\images\ai-translation-settings.png', 'docs\images\ai-translation-player.png', 'docs\images\pikpak-folder.png',
    'tests\LovisPlayer.UiTests\Fixtures\Observatory.png',
    'src\LovisPlayer.Desktop\Assets\ggml-silero-v6.2.0.bin',
    'src\LovisPlayer.Desktop\Assets\Horizon.png', 'src\LovisPlayer.Desktop\Assets\HDR10.mp4',
    'src\LovisPlayer.Desktop\Assets\LovisPlayer.ico', 'src\LovisPlayer.Desktop\Optics\Lens.ps')) {
    $files.Add($entry)
}

function Add-LovisTree([string] $folder, [string[]] $extensions) {
    $base = Join-Path $root $folder
    if ((Get-Item -LiteralPath $base).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected directory link: $folder"
    }
    foreach ($child in Get-ChildItem -LiteralPath $base) {
        if ($child.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { continue }
        if ($child.Name.StartsWith('.') -or $child.Name -like '*_wpftmp.csproj' -or $child.Name -in @('obj', 'bin', 'TestResults', '__pycache__')) { continue }
        if ($child.PSIsContainer) {
            Add-LovisTree (Join-Path $folder $child.Name) $extensions
        } elseif ($child.Extension -in $extensions) {
            $files.Add((Join-Path $folder $child.Name))
        }
    }
}

Add-LovisTree 'src' @('.cs', '.csproj', '.manifest', '.xaml', '.hlsl', '.glsl')
Add-LovisTree 'tests' @('.cs', '.csproj')
Add-LovisTree 'docs' @('.md')
Add-LovisTree 'tools' @('.ps1', '.py')
Add-LovisTree 'licenses' @('.txt', '.md', '.ijg')
$files.Sort([StringComparer]::Ordinal)
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# Build in memory so a missing input never truncates a previous export.
$buffer = [IO.MemoryStream]::new()
try {
    $archive = [IO.Compression.ZipArchive]::new($buffer, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($relative in $files) {
            $inputFile = Get-Item -LiteralPath (Join-Path $root $relative) -Force
            if ($inputFile.PSIsContainer -or $inputFile.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
                throw "Expected a regular file: $relative"
            }
            $path = 'LovisPlayer/' + $relative.Replace('\', '/')
            $entry = $archive.CreateEntry($path, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $output = $entry.Open()
            try {
                $source = $inputFile.OpenRead()
                try { $source.CopyTo($output) }
                finally { $source.Dispose() }
            }
            finally { $output.Dispose() }
        }
    }
    finally { $archive.Dispose() }
    [IO.File]::WriteAllBytes($zip, $buffer.ToArray())
}
finally { $buffer.Dispose() }

$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$zip.sha256", "$hash  $name.zip" + [Environment]::NewLine, [Text.Encoding]::ASCII)
Write-Host "Source: $zip ($($files.Count) files)"
Write-Host "SHA-256: $hash"

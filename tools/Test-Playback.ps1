#Requires -Version 5.1
<#
.SYNOPSIS
Generates synthetic media and checks real libmpv output using an invisible native host.
.DESCRIPTION
Requires ffmpeg.exe with libx264/libx265 and ffprobe.exe. Optional tsMuxeR.exe adds an
unencrypted Blu-ray ISO and a two-title disc folder. Supply dvdauthor.exe and
mkisofs.exe to include a PAL DVD-Video ISO and folder. Does not download media, change
system volume or HDR settings, or require a server account.
.PARAMETER Endurance
Run the separate 90-second 4K60 probe. A silent six-second PQ source is repeated
without re-encoding. Without -FixtureDirectory, a new 4K60 source is generated.
.PARAMETER FixtureDirectory
Reuse an existing local 4K60 fixture directory for -Endurance. Existing clips
are verified and never overwritten. Combine with -FixturesOnly to prepare only.
#>
[CmdletBinding()]
param(
    [string]$Ffmpeg = 'ffmpeg.exe',
    [string]$Ffprobe = 'ffprobe.exe',
    [string]$TsMuxer,
    [string]$DvdAuthor,
    [string]$Mkisofs,
    [switch]$Uhd,
    [switch]$Endurance,
    [string]$FixtureDirectory,
    [switch]$FixturesOnly,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
function Find-TestExecutable {
    param([string]$Name, [string]$Fallback)
    if ($Name) {
        return (Get-Command $Name -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    }
    return (Get-Command $Fallback -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
}

$Ffmpeg = Find-TestExecutable $Ffmpeg 'ffmpeg.exe'
$Ffprobe = Find-TestExecutable $Ffprobe 'ffprobe.exe'
$TsMuxer = Find-TestExecutable $TsMuxer 'tsMuxeR.exe'
$DvdAuthor = Find-TestExecutable $DvdAuthor 'dvdauthor.exe'
$Mkisofs = Find-TestExecutable $Mkisofs 'mkisofs.exe'

if ($FixtureDirectory) {
    if (!$Endurance) { throw '-FixtureDirectory is only available for -Endurance.' }
    $directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($FixtureDirectory)
    if ($directory.StartsWith('\\') -or
        [IO.DriveInfo]::new([IO.Path]::GetPathRoot($directory)).DriveType -eq [IO.DriveType]::Network -or
        ![IO.Directory]::Exists($directory)) {
        throw 'Supply an existing local directory with synthetic-pq.mkv.'
    }
} else {
    # Isolate short runs so an old disc image cannot make a skipped test appear successful.
    $name = 'playback-{0}' -f ([guid]::NewGuid().ToString('N').Substring(0, 10))
    $directory = (New-Item -ItemType Directory -Path (Join-Path $root ".artifacts\$name")).FullName
}
$utf8 = [Text.UTF8Encoding]::new($false)
$lf = [Environment]::NewLine
Write-Host "Fixtures: $directory"

function Invoke-TestEncoder {
    & $Ffmpeg -nostdin -loglevel error -y @args
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg exited with $LASTEXITCODE" }
}

function New-TestDisc {
    param([string]$MetaFile, [string]$OutputFile)
    & $TsMuxer $MetaFile $OutputFile
    if ($LASTEXITCODE -ne 0) { throw "tsMuxeR exited with $LASTEXITCODE" }
}

function New-HdrFixtures {
    foreach ($spec in @(
        @{ Name = 'synthetic-pq.mkv'; Curve = 'smpte2084'; Transfer = 16 },
        @{ Name = 'synthetic-hlg.mkv'; Curve = 'arib-std-b67'; Transfer = 18 }
    )) {
        $pattern = 'testsrc2=size=1280x720:rate=30:duration=6'
        if ($Endurance -and $spec.Transfer -ne 16) { continue }
        if (($Uhd -or $Endurance) -and $spec.Transfer -eq 16) { $pattern = 'testsrc2=size=3840x2160:rate=60:duration=6' }
        $params = 'pools=4:frame-threads=2:log-level=error:repeat-headers=1:colorprim=9:colormatrix=9:transfer=' + $spec.Transfer
        if ($spec.Transfer -eq 16) {
            $params += ':hdr10=1:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,50):max-cll=1000,400'
        }
        Invoke-TestEncoder -f lavfi -i $pattern -an '-c:v' libx265 -pix_fmt yuv420p10le -preset ultrafast -crf 27 -x265-params $params -colorspace bt2020nc -color_trc $spec.Curve -color_primaries bt2020 $spec.Name
        $probe = & $Ffprobe -v error -select_streams v:0 -show_entries stream=codec_name,pix_fmt,color_space,color_transfer,color_primaries -of json $spec.Name | ConvertFrom-Json
        $stream = $probe.streams[0]
        if ($LASTEXITCODE -ne 0 -or $stream.codec_name -ne 'hevc' -or $stream.pix_fmt -ne 'yuv420p10le' -or
            $stream.color_transfer -ne $spec.Curve -or $stream.color_primaries -ne 'bt2020' -or $stream.color_space -ne 'bt2020nc') {
            throw "HDR fixture metadata check failed for $($spec.Name)"
        }
    }

}

function Assert-EnduranceClip {
    param([string]$File, [int]$Seconds)
    $fields = 'stream=codec_name,width,height,pix_fmt,color_transfer,color_primaries,avg_frame_rate,nb_read_packets:format=duration'
    $probe = & $Ffprobe -v error -protocol_whitelist file -f matroska -count_packets -show_entries $fields -of json $File | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or @($probe.streams).Count -ne 1) { throw "Expected one silent video stream in $File" }
    $stream = $probe.streams[0]
    if ($stream.codec_name -ne 'hevc' -or $stream.width -ne 3840 -or $stream.height -ne 2160 -or
        $stream.pix_fmt -ne 'yuv420p10le' -or $stream.color_transfer -ne 'smpte2084' -or
        $stream.color_primaries -ne 'bt2020' -or $stream.avg_frame_rate -ne '60/1' -or
        [int]$stream.nb_read_packets -ne 60 * $Seconds -or [Math]::Abs([double]$probe.format.duration - $Seconds) -gt 0.05) {
        throw "Expected $Seconds seconds of 4K60 Main 10 PQ in $File"
    }
}

function New-EnduranceClip {
    $source = Join-Path $directory 'synthetic-pq.mkv'
    $output = Join-Path $directory 'synthetic-pq-100s.mkv'
    if (Test-Path -LiteralPath $output) {
        Assert-EnduranceClip $output 100
        Write-Host 'Reusing verified 100 s clip.'
        return
    }
    Assert-EnduranceClip $source 6
    $base = Join-Path $directory ('endurance-' + [guid]::NewGuid().ToString('N'))
    $temp = "$base.mkv"
    $manifest = "$base.ffconcat"
    try {
        # Explicit segment durations avoid accumulating a 1 ms rounding error per loop.
        $part = "file synthetic-pq.mkv$($lf)duration 6.000000$lf"
        [IO.File]::WriteAllText($manifest, "ffconcat version 1.0$lf" + ($part * 17), $utf8)
        # The final B-frame may depend on a packet whose PTS is just past the cut.
        # Keep the encoded data unchanged and bound only its presentation timestamp.
        $timestamps = 'setts=pts=min(PTS\,round((100-1/60)/TB)):duration=round(1/60/TB)'
        & $Ffmpeg -nostdin -v error -n -protocol_whitelist file -f concat -safe 1 -i $manifest -map '0:v:0' -an -sn -dn '-c:v' copy '-frames:v' 6000 '-bsf:v' $timestamps $temp
        if ($LASTEXITCODE -ne 0) { throw "ffmpeg stream copy exited with $LASTEXITCODE" }
        Assert-EnduranceClip $temp 100
        [IO.File]::Move($temp, $output)
        Write-Host "Prepared $output (6000 packets, stream copy)"
    } finally {
        if ([IO.File]::Exists($temp)) { Remove-Item -LiteralPath $temp -Force }
        if ([IO.File]::Exists($manifest)) { Remove-Item -LiteralPath $manifest -Force }
    }
}

function New-PlaybackFixtures {
    [IO.File]::WriteAllText((Join-Path $directory 'captions.srt'), "1$($lf)00:00:00,010 --> 00:00:05,980$($lf)LovisPlayer$lf$lf", $utf8)
    $trackOptions = @(
        '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=24:duration=6',
        '-f', 'lavfi', '-i', 'anullsrc=channel_layout=stereo:sample_rate=48000:d=6', '-i', 'captions.srt',
        '-map', '0:v', '-map', '1:a', '-map', '1:a', '-map', '2:s', '-map', '2:s',
        '-c:v', 'libx264', '-preset', 'fast', '-crf', '25', '-c:a', 'aac', '-c:s', 'srt',
        '-metadata:s:a:0', 'language=eng', '-metadata:s:a:1', 'language=zho',
        '-metadata:s:s:0', 'language=eng', '-metadata:s:s:1', 'language=zho',
        'tracks.mkv'
    )
    Invoke-TestEncoder @trackOptions
    New-Item -ItemType Directory -Path Hls | Out-Null
    Invoke-TestEncoder -i tracks.mkv -map '0:v:0' -map '0:a:0' '-c:v' libx264 -preset ultrafast -g 24 -sc_threshold 0 '-c:a' copy -f hls -hls_time 1 -hls_playlist_type vod -hls_list_size 0 Hls/index.m3u8

    if ($TsMuxer) {
        Invoke-TestEncoder -f lavfi -i 'testsrc2=size=1280x720:rate=24:duration=8' -an '-c:v' libx264 -preset fast '-profile:v' high '-level:v' 4.1 -pix_fmt yuv420p -x264-params 'bluray-compat=1:vbv-maxrate=24000:vbv-bufsize=24000:keyint=24:bframes=3:aud=1:slices=4' -crf 25 pattern.264
        Invoke-TestEncoder -f lavfi -i 'anullsrc=sample_rate=48000:d=8:channel_layout=stereo' '-c:a' ac3 '-b:a' 192k silent.ac3
        $tracks = @"
V_MPEG4/ISO/AVC, "pattern.264", fps=24, insertSEI, contSPS
A_AC3, "silent.ac3", lang=eng
"@
        $base = 'MUXOPT --blu-ray --no-pcr-on-video-pid --new-audio-pes --vbr --vbv-len=500 --custom-chapters=00:00:00.000;'
        [IO.File]::WriteAllText((Join-Path $directory 'bluray.meta'), "$($base)00:00:04.000$lf$tracks$lf", $utf8)
        [IO.File]::WriteAllText((Join-Path $directory 'bonus.meta'), "$($base)00:00:02.000 --cut-end=4s --mplsOffset=1 --m2tsOffset=1$lf$tracks$lf", $utf8)
        New-TestDisc bluray.meta bluray.iso
        New-TestDisc bluray.meta Disc
        New-TestDisc bonus.meta Bonus
        foreach ($part in @('PLAYLIST', 'CLIPINF', 'STREAM')) {
            Copy-Item -Path "Bonus\BDMV\$part\00001.*" -Destination "Disc\BDMV\$part\"
        }
    } else {
        Write-Warning 'Skipping Blu-ray fixtures. Supply -TsMuxer with the path to tsMuxeR.exe to test ISO and multiple titles.'
    }

    if ($DvdAuthor -and $Mkisofs) {
        Invoke-TestEncoder -f lavfi -i 'testsrc2=size=720x576:rate=25:duration=8' -f lavfi -i 'anullsrc=sample_rate=48000:d=8:channel_layout=stereo' -target pal-dvd -aspect '4:3' -g 10 dvdsample.mpg
        $authorXml = @"
<dvdauthor dest="DVD" format="pal">
  <vmgm />
  <titleset>
    <titles>
      <video format="pal" aspect="4:3" />
      <audio format="ac3" lang="en" />
      <pgc><vob file="dvdsample.mpg" chapters="0,4" /></pgc>
    </titles>
  </titleset>
</dvdauthor>
"@
        [IO.File]::WriteAllText((Join-Path $directory 'dvd.xml'), $authorXml, $utf8)
        & $DvdAuthor -x dvd.xml
        if ($LASTEXITCODE -ne 0) { throw "dvdauthor exited with $LASTEXITCODE" }
        & $Mkisofs -dvd-video -udf -o dvd.iso DVD
        if ($LASTEXITCODE -ne 0) { throw "mkisofs exited with $LASTEXITCODE" }
    } else {
        Write-Warning 'Skipping DVD fixtures. Supply -DvdAuthor and -Mkisofs to test DVD-Video.'
    }
}

Push-Location -LiteralPath $directory
try {
    if (!$FixtureDirectory) { New-HdrFixtures }
    if ($Endurance) { New-EnduranceClip }
    else { New-PlaybackFixtures }
} finally {
    Pop-Location
}

if ($FixturesOnly) { return }

Push-Location -LiteralPath $root
try {
    $dotnet = Join-Path $root '.artifacts\dotnet\dotnet.exe'
    if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet.exe' }
    $run = @('run', '--project', 'tests\LovisPlayer.Tests\LovisPlayer.Tests.csproj', '-c', 'Release')
    if ($NoRestore -or $Endurance) { $run += '--no-restore' }
    $probeMode = if ($Endurance) { '--playback-endurance' } else { '--playback-probe' }
    & $dotnet @run -- $probeMode $directory
    if ($LASTEXITCODE -ne 0) { throw "Playback probe failed with exit code $LASTEXITCODE" }
} finally {
    Pop-Location
}

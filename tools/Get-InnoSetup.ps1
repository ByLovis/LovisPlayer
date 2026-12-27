#Requires -Version 5.1
<#
.SYNOPSIS
Prepare a private copy of Inno Setup 7 for this checkout. No shell integration.
#>
[CmdletBinding()]
param([switch]$Offline)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$directory = Join-Path $root '.artifacts\inno'
$compiler = Join-Path $directory 'ISCC.exe'
if (Test-Path -LiteralPath $compiler -PathType Leaf) {
    if ((& $compiler --version) -notmatch '^7\.') {
        throw 'Expected the Inno Setup 7 compiler.'
    }
    return $compiler
}
if (Test-Path -LiteralPath $directory) { throw "Check the incomplete installation in $directory." }

$file = 'innosetup-7.1.1-x64.exe'
$uri = "https://github.com/jrsoftware/issrc/releases/download/is-7_1_1/$file"
$digest = '8a5a6711c3766a6e5fb74f280ba0e3551e719ce94538d901fdbd1f8f9920b3f0'
$archive = Join-Path $root ".artifacts\download\$file"
if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) {
    if ($Offline) { throw "Missing $archive. Download $uri on a connected machine." }
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $archive))
    $temp = "$archive.$([guid]::NewGuid().ToString('N')).partial"
    try {
        Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $temp -TimeoutSec 180
        if ((Get-FileHash -LiteralPath $temp).Hash -ne $digest) { throw 'Inno Setup download hash mismatch.' }
        [IO.File]::Move($temp, $archive)
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}
if ((Get-FileHash -LiteralPath $archive).Hash -ne $digest) { throw 'Cached Inno Setup hash mismatch.' }
$signature = Get-AuthenticodeSignature -LiteralPath $archive
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike '*Pyrsys B.V.*') {
    throw 'Could not verify the Inno Setup publisher.'
}
$parameters = @('/PORTABLE=1', '/CURRENTUSER', '/VERYSILENT', '/NORESTART', '/NOICONS',
                '/SUPPRESSMSGBOXES', ('/DIR="' + $directory + '"'))
$process = Start-Process -FilePath $archive -ArgumentList $parameters -Wait -PassThru -WindowStyle Hidden
if ($process.ExitCode -ne 0 -or ![IO.File]::Exists($compiler)) {
    throw "Could not prepare Inno Setup. Exit code $($process.ExitCode)."
}
return $compiler

#Requires -Version 5.1
# Called by Build.ps1 while the clean publish directory still exists.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Stage,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$Iscc,
    [string]$SigningThumbprint
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$Iscc) {
    $Iscc = Join-Path $root '.artifacts\inno\ISCC.exe'
    if (![IO.File]::Exists($Iscc)) {
        $Iscc = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
    }
}
if (!$Iscc -or !(Test-Path -LiteralPath $Iscc -PathType Leaf)) {
    throw 'Install Inno Setup 7, run tools\Get-InnoSetup.ps1, or pass -Iscc with the compiler path.'
}
$compiler = Get-Item -LiteralPath $Iscc
if ((& $compiler.FullName --version) -notmatch '^7\.') { throw 'Use Inno Setup 7.' }
$payload = Join-Path $Stage 'LovisPlayer'
$exe = Get-Item -LiteralPath (Join-Path $payload 'LovisPlayer.exe')
if ($exe.VersionInfo.FileVersion -ne "$Version.0") { throw "Unexpected app version $($exe.VersionInfo.FileVersion)." }

# The existing icon includes a 256x256 PNG. Use its original bytes for the wizard.
$icon = [IO.File]::ReadAllBytes((Join-Path $root 'src\LovisPlayer.Desktop\Assets\LovisPlayer.ico'))
$mark = Join-Path $Stage 'LovisPlayer.png'
$count = [BitConverter]::ToUInt16($icon, 4)
for ($i = 0; $i -lt $count; $i++) {
    $entry = 6 + $i * 16
    if ($icon[$entry] -ne 0 -or $icon[$entry + 1] -ne 0) { continue }
    $length = [BitConverter]::ToUInt32($icon, $entry + 8)
    $start = [BitConverter]::ToUInt32($icon, $entry + 12)
    if ($start + $length -gt $icon.Length -or [BitConverter]::ToUInt32($icon, $start) -ne 0x474E5089) {
        throw 'Invalid PNG entry in LovisPlayer.ico.'
    }
    [IO.File]::WriteAllBytes($mark, [byte[]]$icon[$start..($start + $length - 1)])
    break
}
if (![IO.File]::Exists($mark)) { throw 'Missing 256px installer icon.' }

$paramsList = @('--quiet', '--no-ide-signtools', "--output-dir=$Stage", "--define=Payload=$payload",
                "--define=ProductVersion=$Version", "--define=Mark=$mark")
if ($SigningThumbprint) {
    if ($SigningThumbprint -notmatch '^[0-9a-fA-F]{40}$') { throw 'Invalid signing thumbprint.' }
    $sign = (Get-Command signtool.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $command = '$q' + $sign.Replace('$', '$$') + '$q sign /sha1 ' + $SigningThumbprint +
        ' /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $f'
    $paramsList += @('--define=SignBuild=1', "--signtool=lovis=$command")
}
& $compiler.FullName @paramsList (Join-Path $root 'installer\LovisPlayer.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE." }
$installer = Get-Item -LiteralPath (Join-Path $Stage "LovisPlayer-$Version-Setup-x64.exe")
if ($installer.VersionInfo.FileVersion.Trim() -ne "$Version.0") { throw 'Installer version mismatch.' }
if ($SigningThumbprint) {
    $sig = Get-AuthenticodeSignature -LiteralPath $installer.FullName
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -ne $SigningThumbprint) {
        throw 'Installer signature mismatch.'
    }
}

# Render the application's vector mark into a multi-resolution Windows icon.
# powershell.exe -NoProfile -STA -File .\tools\Generate-Icon.ps1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase, PresentationCore, PresentationFramework
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run using powershell.exe -STA.' }

$desktop = Join-Path $PSScriptRoot '..\src\LovisPlayer.Desktop'
$xaml = [IO.File]::ReadAllText((Join-Path $desktop 'Theme\Colors.xaml'))
$palette = [Windows.Markup.XamlReader]::Parse($xaml)
$samples = 4
$frames = foreach ($side in @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)) {
    # Use the printed ticket only when the lettering on the stub is legible.
    $mark = if ($side -ge 64) { $palette['BrandLarge'] } else { $palette['Brand'] }
    $padding = [Math]::Floor($side / 20.0)
    $scale = ($side - 2 * $padding) / [Math]::Max($mark.Width, $mark.Height)
    $width = $mark.Width * $scale
    $height = $mark.Height * $scale
    $picture = [Windows.Media.DrawingVisual]::new()
    $canvas = $picture.RenderOpen()
    $canvas.PushTransform([Windows.Media.ScaleTransform]::new($samples, $samples))
    $canvas.DrawImage($mark, [Windows.Rect]::new((($side - $width) / 2), (($side - $height) / 2), $width, $height))
    $canvas.Pop()
    $canvas.Close()
    # Supersample on transparent pixels so the curves work on both light and dark backgrounds.
    $size = $side * $samples
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size,$size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($picture)
    $resize = [Windows.Media.ScaleTransform]::new((1.0 / $samples), (1.0 / $samples))
    $frame = [Windows.Media.Imaging.TransformedBitmap]::new($bitmap, $resize)
    $png = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($frame))
    $buffer = [IO.MemoryStream]::new()
    $png.Save($buffer)
    [pscustomobject]@{ Size = $side; Data = $buffer.ToArray() }
    $buffer.Dispose()
}
$icon = Join-Path $desktop 'Assets\LovisPlayer.ico'
$output = [IO.BinaryWriter]::new([IO.File]::Create($icon))
try {
    $output.Write([uint16]0)
    $output.Write([uint16]1)
    $output.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $output.Write([byte]($frame.Size -band 255))
        $output.Write([byte]($frame.Size -band 255))
        $output.Write([uint16]0)
        $output.Write([uint16]1)
        $output.Write([uint16]32)
        $output.Write([uint32]$frame.Data.Length)
        $output.Write([uint32]$offset)
        $offset += $frame.Data.Length
    }
    foreach ($frame in $frames) { $output.Write([byte[]]$frame.Data) }
}
finally { $output.Dispose() }
Get-Item -LiteralPath $icon | Select-Object FullName, Length

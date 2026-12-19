# Renders the app icon (same drawing as IconCache.AppIcon in Ui.cs) into a multi-size .ico.
# Run from the repo root: pwsh tools/make-icon.ps1   (writes TaskScope.ico)
param([string]$Out = "TaskScope.ico")
Add-Type -AssemblyName PresentationCore, WindowsBase
$ErrorActionPreference = 'Stop'

function Render([int]$size) {
    $dv = [System.Windows.Media.DrawingVisual]::new()
    $dc = $dv.RenderOpen()
    $s = [double]$size
    $blue = [System.Windows.Media.SolidColorBrush]::new([System.Windows.Media.Color]::FromRgb(0x25, 0x6E, 0xD8))
    $dc.DrawRoundedRectangle($blue, $null, [System.Windows.Rect]::new(0, 0, $s, $s), $s * 0.2, $s * 0.2)
    $g = [System.Windows.Media.StreamGeometry]::new()
    $c = $g.Open()
    $c.BeginFigure([System.Windows.Point]::new($s * 0.12, $s * 0.58), $false, $false)
    $pts = [System.Collections.Generic.List[System.Windows.Point]]::new()
    foreach ($p in @(@(0.34, 0.58), @(0.44, 0.28), @(0.58, 0.78), @(0.68, 0.48), @(0.88, 0.48))) {
        $pts.Add([System.Windows.Point]::new($s * $p[0], $s * $p[1]))
    }
    $c.PolyLineTo($pts, $true, $true)
    $c.Close()
    $pen = [System.Windows.Media.Pen]::new([System.Windows.Media.Brushes]::White, [Math]::Max(1.5, $s * 0.09))
    $pen.LineJoin = 'Round'; $pen.StartLineCap = 'Round'; $pen.EndLineCap = 'Round'
    $dc.DrawGeometry($null, $pen, $g)
    $dc.Close()
    $bmp = [System.Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($dv)
    $enc = [System.Windows.Media.Imaging.PngBitmapEncoder]::new()
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = [System.IO.MemoryStream]::new()
    $enc.Save($ms)
    , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($sz in $sizes) { , (Render $sz) }
$fs = [System.IO.File]::Create((Join-Path $PWD $Out))
$w = [System.IO.BinaryWriter]::new($fs)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $images[$i].Length
    $w.Write([byte]($sz % 256)); $w.Write([byte]($sz % 256))   # 256 is stored as 0
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($img in $images) { $w.Write($img) }
$w.Close()
Write-Host "Wrote $Out ($($sizes -join ', ') px)"

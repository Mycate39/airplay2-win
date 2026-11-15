# Génère src/AirPlay2Win.App/Assets/app.ico (16, 24, 32, 48, 64, 256 px) : haut-parleur et ondes.
# Usage : powershell -ExecutionPolicy Bypass -File scripts\make-icon.ps1
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot '..\src\AirPlay2Win.App\Assets\app.ico'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

function New-Frame([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 64.0
    # fond arrondi
    $bg = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 14 * $s; $w = $size - 1
    $bg.AddArc(0, 0, $r, $r, 180, 90); $bg.AddArc($w - $r, 0, $r, $r, 270, 90)
    $bg.AddArc($w - $r, $w - $r, $r, $r, 0, 90); $bg.AddArc(0, $w - $r, $r, $r, 90, 90); $bg.CloseFigure()
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush ((New-Object System.Drawing.Point 0, 0), (New-Object System.Drawing.Point 0, $size),
        [System.Drawing.Color]::FromArgb(255, 37, 99, 235), [System.Drawing.Color]::FromArgb(255, 17, 51, 140))
    $g.FillPath($brush, $bg)
    # haut-parleur
    $white = [System.Drawing.Brushes]::White
    $pts = @(
        (New-Object System.Drawing.PointF (12 * $s), (25 * $s)), (New-Object System.Drawing.PointF (21 * $s), (25 * $s)),
        (New-Object System.Drawing.PointF (32 * $s), (15 * $s)), (New-Object System.Drawing.PointF (32 * $s), (49 * $s)),
        (New-Object System.Drawing.PointF (21 * $s), (39 * $s)), (New-Object System.Drawing.PointF (12 * $s), (39 * $s)))
    $g.FillPolygon($white, $pts)
    # ondes
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([Math]::Max(1.5, 4 * $s))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $g.DrawArc($pen, 26 * $s, 22 * $s, 20 * $s, 20 * $s, -45, 90)
    if ($size -ge 24) { $g.DrawArc($pen, 22 * $s, 14 * $s, 36 * $s, 36 * $s, -45, 90) }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 24, 32, 48, 64, 256
$frames = $sizes | ForEach-Object { ,(New-Frame $_) }
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $frames[$i].Length
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz }))); $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset); $offset += $len
}
foreach ($f in $frames) { $bw.Write($f) }
$bw.Close()
Write-Host "Icône écrite : $out"

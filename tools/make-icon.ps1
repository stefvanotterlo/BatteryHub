# Generates Assets\BatteryHub.ico: a green rounded tile with a battery that fills block by block.
# Small sizes (<= 24 px) use a simplified drawing so the icon stays crisp in the taskbar and tray.
# Run from the project folder:  powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
param([string]$Out = (Join-Path $PSScriptRoot '..\Assets\BatteryHub.ico'))

Add-Type -AssemblyName System.Drawing

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Min($r * 2, [Math]::Min($w, $h))
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-Icon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $k = $size / 64.0
    $small = $size -le 24

    $tile = [System.Drawing.Color]::FromArgb(15, 110, 86)    # teal 600
    $light = [System.Drawing.Color]::FromArgb(225, 245, 238) # teal 50
    $fill = [System.Drawing.Color]::FromArgb(93, 202, 165)   # teal 200
    $faded = [System.Drawing.Color]::FromArgb(110, 159, 225, 203)

    # Tile (a little less padding on small sizes so it reads at 16 px)
    $m = if ($small) { 1 * $k } else { 4 * $k }
    $tp = New-RoundedPath $m $m ($size - 2 * $m) ($size - 2 * $m) (14 * $k)
    $g.FillPath((New-Object System.Drawing.SolidBrush $tile), $tp)

    if ($small) {
        # Simplified: thick outline + one solid fill block
        $stroke = [Math]::Max(1.6, 4.5 * $k)
        $bx = 8 * $k; $by = 18 * $k; $bw = 42 * $k; $bh = 28 * $k
        $op = New-RoundedPath $bx $by $bw $bh (5 * $k)
        $g.DrawPath((New-Object System.Drawing.Pen $light, $stroke), $op)
        $g.FillRectangle((New-Object System.Drawing.SolidBrush $light), ($bx + $bw + 0.5 * $k), (27 * $k), (6 * $k), (10 * $k))
        $g.FillRectangle((New-Object System.Drawing.SolidBrush $fill), ($bx + $stroke * 1.2), ($by + $stroke * 1.2), ($bw * 0.6), ($bh - $stroke * 2.4))
    } else {
        $stroke = 3 * $k
        $op = New-RoundedPath (14 * $k) (22 * $k) (32 * $k) (20 * $k) (4 * $k)
        $g.DrawPath((New-Object System.Drawing.Pen $light, $stroke), $op)
        $np = New-RoundedPath (47 * $k) (28 * $k) (4 * $k) (8 * $k) (1.5 * $k)
        $g.FillPath((New-Object System.Drawing.SolidBrush $light), $np)
        foreach ($b in @(@(18, $fill), @(27, $fill), @(36, $faded))) {
            $w = if ($b[0] -eq 36) { 6 } else { 7 }
            $bp = New-RoundedPath ($b[0] * $k) (26 * $k) ($w * $k) (12 * $k) (1.5 * $k)
            $g.FillPath((New-Object System.Drawing.SolidBrush $b[1]), $bp)
        }
    }
    $g.Dispose()
    return $bmp
}

# 32-bit BMP (DIB) entry for <= 64 px, PNG for larger sizes: what Windows itself expects.
function Get-DibBytes([System.Drawing.Bitmap]$bmp) {
    $s = $bmp.Width
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $ms
    $w.Write([int]40); $w.Write([int]$s); $w.Write([int]($s * 2)); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($y = $s - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $s; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A)
        }
    }
    $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskRow * $s)))
    $w.Flush()
    return , $ms.ToArray() # the comma keeps PowerShell from unrolling the byte array
}

$Out = [IO.Path]::GetFullPath($Out)
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = New-Object System.Collections.Generic.List[byte[]]
foreach ($s in $sizes) {
    $bmp = Draw-Icon $s
    if ($s -le 64) { $images.Add((Get-DibBytes $bmp)) }
    else { $ms = New-Object System.IO.MemoryStream; $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $images.Add($ms.ToArray()) }
    if ($s -eq 256) { $bmp.Save([IO.Path]::ChangeExtension($Out, '.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}
$fs = [IO.File]::Create($Out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $images[$i].Length
    $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$len); $w.Write([int]$offset)
    $offset += $len
}
foreach ($img in $images) { $w.Write($img) }
$w.Close()
"Wrote $Out ($((Get-Item $Out).Length) bytes)"

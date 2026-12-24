<#
.SYNOPSIS
    Generates the companion app icons (app.ico plus the three tray-state icons).

.DESCRIPTION
    Draws a rounded-square tile with a gamepad glyph using System.Drawing and
    writes multi-size .ico files (16, 20, 24, 32, 40, 48, 64, 256 px). Small sizes
    are stored as 32-bit BMP frames (best compatibility with the tray/shell),
    256 px as PNG. Re-run after changing colours; the output is committed.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File companion/build/app-icon/generate-icons.ps1
#>
[CmdletBinding()]
param(
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutDir) { $OutDir = Join-Path $scriptDir '..\..\src\JoyConEsp.Companion.App\Assets' }
$OutDir = [System.IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-GamepadPath([float]$s) {
    # Gamepad silhouette inside a unit box scaled to $s, centred.
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $k = $s / 100.0
    # Body: top bar between the grips, then two rounded grips.
    $p.StartFigure()
    $p.AddBezier(22 * $k, 33 * $k, 34 * $k, 29 * $k, 66 * $k, 29 * $k, 78 * $k, 33 * $k)
    $p.AddBezier(78 * $k, 33 * $k, 90 * $k, 36 * $k, 95 * $k, 55 * $k, 94 * $k, 68 * $k)
    $p.AddBezier(94 * $k, 68 * $k, 93 * $k, 78 * $k, 84 * $k, 82 * $k, 77 * $k, 74 * $k)
    $p.AddBezier(77 * $k, 74 * $k, 72 * $k, 68 * $k, 68 * $k, 63 * $k, 60 * $k, 63 * $k)
    $p.AddLine(60 * $k, 63 * $k, 40 * $k, 63 * $k)
    $p.AddBezier(40 * $k, 63 * $k, 32 * $k, 63 * $k, 28 * $k, 68 * $k, 23 * $k, 74 * $k)
    $p.AddBezier(23 * $k, 74 * $k, 16 * $k, 82 * $k, 7 * $k, 78 * $k, 6 * $k, 68 * $k)
    $p.AddBezier(6 * $k, 68 * $k, 5 * $k, 55 * $k, 10 * $k, 36 * $k, 22 * $k, 33 * $k)
    $p.CloseFigure()
    return $p
}

function New-IconBitmap([int]$size, [string]$state) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [Math]::Max(0.5, $size * 0.04)
    $tile = $size - 2 * $pad
    $radius = $tile * 0.24

    $c1 = [System.Drawing.Color]::FromArgb(255, 0x4F, 0x8B, 0xFF)
    $c2 = [System.Drawing.Color]::FromArgb(255, 0x3A, 0x4F, 0xE0)
    if ($state -eq 'disconnected') {
        $c1 = [System.Drawing.Color]::FromArgb(255, 0x8A, 0x93, 0xA3)
        $c2 = [System.Drawing.Color]::FromArgb(255, 0x5F, 0x67, 0x75)
    }

    $tilePath = New-RoundedRectPath $pad $pad $tile $tile $radius
    $rect = New-Object System.Drawing.RectangleF($pad, $pad, $tile, $tile)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, $c1, $c2, 45.0)
    $g.FillPath($brush, $tilePath)

    # Gamepad glyph.
    $glyphSize = $tile * 0.86
    $state0 = $g.Save()
    $g.TranslateTransform($pad + ($tile - $glyphSize) / 2, $pad + ($tile - $glyphSize) / 2 + $tile * 0.02)
    $pad1 = New-GamepadPath $glyphSize
    $g.FillPath([System.Drawing.Brushes]::White, $pad1)

    $k = $glyphSize / 100.0
    $hole = New-Object System.Drawing.SolidBrush($c2)
    if ($size -ge 20) {
        # D-pad (plus sign)
        $arm = 4.2 * $k; $len = 15 * $k
        $g.FillRectangle($hole, (26 * $k) - $len / 2, (47 * $k) - $arm / 2, $len, $arm)
        $g.FillRectangle($hole, (26 * $k) - $arm / 2, (47 * $k) - $len / 2, $arm, $len)
        # Face buttons
        $r = 4.2 * $k
        foreach ($b in @(@(74, 40), @(81, 47), @(74, 54), @(67, 47))) {
            $g.FillEllipse($hole, ($b[0] * $k) - $r, ($b[1] * $k) - $r, 2 * $r, 2 * $r)
        }
    } else {
        $arm = 6 * $k; $len = 18 * $k
        $g.FillRectangle($hole, (26 * $k) - $len / 2, (47 * $k) - $arm / 2, $len, $arm)
        $g.FillRectangle($hole, (26 * $k) - $arm / 2, (47 * $k) - $len / 2, $arm, $len)
        $r = 6 * $k
        $g.FillEllipse($hole, (74 * $k) - $r, (47 * $k) - $r, 2 * $r, 2 * $r)
    }
    $g.Restore($state0)

    # Tray state dot.
    if ($state -in @('connected', 'capturing', 'disconnected')) {
        $dot = $size * 0.42
        $dx = $size - $dot
        $dy = $size - $dot
        $dotColor = switch ($state) {
            'connected' { [System.Drawing.Color]::FromArgb(255, 0x22, 0xC5, 0x5E) }
            'capturing' { [System.Drawing.Color]::FromArgb(255, 0xEF, 0x44, 0x44) }
            default { [System.Drawing.Color]::FromArgb(255, 0xD1, 0xD5, 0xDB) }
        }
        $ring = [Math]::Max(1.0, $size * 0.07)
        $g.FillEllipse([System.Drawing.Brushes]::White, $dx, $dy, $dot, $dot)
        $g.FillEllipse((New-Object System.Drawing.SolidBrush($dotColor)), $dx + $ring, $dy + $ring, $dot - 2 * $ring, $dot - 2 * $ring)
    }

    $g.Dispose()
    return $bmp
}

function Get-BmpFrameBytes([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width; $h = $bmp.Height
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)
    # BITMAPINFOHEADER (height doubled: XOR + AND masks)
    $bw.Write([int]40); $bw.Write([int]$w); $bw.Write([int]($h * 2)); $bw.Write([int16]1); $bw.Write([int16]32)
    $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0)
    for ($y = $h - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $w; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A)
        }
    }
    # AND mask: all zero (alpha channel is used), rows padded to 32 bits.
    $maskRow = [int]([Math]::Ceiling($w / 32.0) * 4)
    $bw.Write((New-Object byte[] ($maskRow * $h)))
    $bw.Flush()
    return $ms.ToArray()
}

function Write-Ico([string]$path, [int[]]$sizes, [string]$state) {
    $frames = @()
    foreach ($s in $sizes) {
        $bmp = New-IconBitmap $s $state
        if ($s -ge 256) {
            $ms = New-Object System.IO.MemoryStream
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            $bytes = $ms.ToArray()
        } else {
            $bytes = Get-BmpFrameBytes $bmp
        }
        $bmp.Dispose()
        $frames += , @($s, $bytes)
    }

    $fs = [System.IO.File]::Create($path)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([int16]0); $bw.Write([int16]1); $bw.Write([int16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($f in $frames) {
        $s = $f[0]; $len = $f[1].Length
        $dim = if ($s -ge 256) { 0 } else { $s }
        $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([int16]1); $bw.Write([int16]32); $bw.Write([int]$len); $bw.Write([int]$offset)
        $offset += $len
    }
    foreach ($f in $frames) { $bw.Write([byte[]]$f[1]) }
    $bw.Flush(); $fs.Dispose()
    Write-Host "Wrote $path"
}

Write-Ico (Join-Path $OutDir 'app.ico') @(16, 20, 24, 32, 40, 48, 64, 256) 'app'
Write-Ico (Join-Path $OutDir 'tray-connected.ico') @(16, 20, 24, 32, 48) 'connected'
Write-Ico (Join-Path $OutDir 'tray-disconnected.ico') @(16, 20, 24, 32, 48) 'disconnected'
Write-Ico (Join-Path $OutDir 'tray-capturing.ico') @(16, 20, 24, 32, 48) 'capturing'

# A PNG of the tile for docs and the About page.
$png = New-IconBitmap 128 'app'
$png.Save((Join-Path $OutDir 'app-128.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$png.Dispose()
Write-Host "Wrote $(Join-Path $OutDir 'app-128.png')"

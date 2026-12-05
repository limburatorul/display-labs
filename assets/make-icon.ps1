# Draws the Display Labs icon at every size (no scaling blur) and writes displaylabs.ico + a 512 px preview.
# House style (Event Labs, Backup Labs, File Labs): near-black rounded tile, thin neon line art in a gradient, soft glow.
# Display Labs' mark: a monitor with an arrow on it that turns back, windows put back where they were. Mint-to-teal,
# so it sits apart from Event Labs' amber, Cron Labs' blue and Backup Labs' purple.
# Drawing code taken from Event Labs' make-icon.ps1; only the colours and the mark differ.
param([string]$Out = "$PSScriptRoot\displaylabs.ico", [string]$Preview = "$PSScriptRoot\displaylabs-512.png")
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function RoundedRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); $p
}

function StrokeBrush([float]$top, [float]$bottom) {
    New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, $top), (New-Object System.Drawing.PointF 0, $bottom), ([System.Drawing.Color]::FromArgb(255, 0x7C, 0xFF, 0xC4)), ([System.Drawing.Color]::FromArgb(255, 0x1F, 0xB5, 0xD6))
}

# Soft halo: the mark shrunk to a few pixels and blown back up, layered — a cheap Gaussian.
function Glow($mark, [int]$s, [System.Drawing.Graphics]$g) {
    foreach ($pass in @(@(14, 105), @(7, 75), @(4, 48))) {
        $small = [int][Math]::Max(2, $s / $pass[0])
        $down = New-Object System.Drawing.Bitmap $small, $small, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $dg = [System.Drawing.Graphics]::FromImage($down)
        $dg.InterpolationMode = 'HighQualityBilinear'; $dg.PixelOffsetMode = 'HighQuality'
        $dg.DrawImage($mark, 0, 0, $small, $small)
        $dg.Dispose()
        $attr = New-Object System.Drawing.Imaging.ImageAttributes
        $cm = New-Object System.Drawing.Imaging.ColorMatrix
        $cm.Matrix33 = [float]($pass[1] / 255.0)
        $attr.SetColorMatrix($cm)
        $g.InterpolationMode = 'HighQualityBilinear'
        $g.DrawImage($down, (New-Object System.Drawing.Rectangle 0, 0, $s, $s), 0, 0, $small, $small, 'Pixel', $attr)
        $down.Dispose()
    }
}

function Draw([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.CompositingQuality = 'HighQuality'
    $m = [float]($s * 0.045)
    $w = $s - 2 * $m
    $c = [float]($s / 2)

    # --- tile: near-black, a touch lighter at the top like the siblings
    $tile = RoundedRect $m $m $w $w ([float]($w * 0.225))
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, ($m - 1)), (New-Object System.Drawing.PointF 0, ($m + $w + 1)), ([System.Drawing.Color]::FromArgb(255, 0x1D, 0x1D, 0x2A)), ([System.Drawing.Color]::FromArgb(255, 0x0B, 0x0B, 0x13))
    $g.FillPath($bg, $tile)

    # --- the mark, drawn on its own layer so it can be blurred into a halo first
    $R = [float]($w * 0.28)
    $stroke = [float][Math]::Max(1.6, $w * 0.062)
    $brush = StrokeBrush ($c - $R * 1.75) ($c + $R * 1.75)   # past the outermost pixels: GDI+ tiles a gradient beyond its ends
    $pen = New-Object System.Drawing.Pen $brush, $stroke
    $pen.LineJoin = 'Round'; $pen.StartCap = 'Round'; $pen.EndCap = 'Round'

    $mark = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $mg = [System.Drawing.Graphics]::FromImage($mark)
    $mg.SmoothingMode = 'AntiAlias'; $mg.PixelOffsetMode = 'HighQuality'

    function P([float]$x, [float]$y) { New-Object System.Drawing.PointF ([float]($c + $x * $R)), ([float]($c + $y * $R)) }
    # a monitor on its stand
    $mg.DrawPath($pen, (RoundedRect ($c - 1.0 * $R) ($c - 0.85 * $R) (2.0 * $R) (1.35 * $R) (0.18 * $R)))
    $mg.DrawLine($pen, (P 0 0.5), (P 0 0.82))
    $mg.DrawLine($pen, (P -0.42 0.82), (P 0.42 0.82))
    # on it, an arrow that goes down and turns back left: windows put back where they were
    $mg.DrawLines($pen, [System.Drawing.PointF[]]@((P 0.46 -0.5), (P 0.46 -0.06), (P -0.4 -0.06)))
    $mg.DrawLines($pen, [System.Drawing.PointF[]]@((P -0.17 -0.29), (P -0.4 -0.06), (P -0.17 0.17)))
    $mg.Dispose()

    Glow $mark $s $g
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.DrawImage($mark, 0, 0, $s, $s)
    $mark.Dispose()

    $g.Dispose()
    $bmp
}

# ICO: 256 px as PNG, smaller sizes as classic 32-bit DIBs, because System.Drawing.Icon (the tray) can't read PNG frames.
function Dib($bmp) {
    $s = $bmp.Width; $ms = New-Object System.IO.MemoryStream; $w = New-Object System.IO.BinaryWriter $ms
    $w.Write([UInt32]40); $w.Write([Int32]$s); $w.Write([Int32]($s * 2)); $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]0); $w.Write([UInt32]0); $w.Write([Int32]0); $w.Write([Int32]0); $w.Write([UInt32]0); $w.Write([UInt32]0)
    for ($y = $s - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $s; $x++) { $c = $bmp.GetPixel($x, $y); $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A) } }
    $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskRow * $s)))  # AND mask unused with 32-bit alpha
    $w.Flush(); , $ms.ToArray()
}
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) {
    $b = Draw $s
    if ($s -ge 256) { $ms = New-Object System.IO.MemoryStream; $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bytes = $ms.ToArray() } else { $bytes = [byte[]](Dib $b) }
    $b.Dispose(); , $bytes
}
$fs = [System.IO.File]::Create($Out); $bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $d = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $bw.Write([byte]$d); $bw.Write([byte]$d); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$images[$i].Length); $bw.Write([UInt32]$offset)
    $offset += $images[$i].Length
}
foreach ($p in $images) { $bw.Write($p) }
$bw.Dispose()
$big = Draw 512; $big.Save($Preview, [System.Drawing.Imaging.ImageFormat]::Png); $big.Dispose()
"wrote $Out ($((Get-Item $Out).Length) bytes) and $Preview"

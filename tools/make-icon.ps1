# Generates icon.ico — a three-blade fan mark — at every size Windows asks for.
# Run from the project root:  powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1

Add-Type -AssemblyName System.Drawing

$OutPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'icon.ico'
$Sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256

function New-FanBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    # Rounded dark plate.
    $edge = $size - 1
    $radius = [Math]::Max(2, [int]($size * 0.22))
    $d = $radius * 2
    $plate = New-Object System.Drawing.Drawing2D.GraphicsPath
    $plate.AddArc(0, 0, $d, $d, 180, 90)
    $plate.AddArc($edge - $d, 0, $d, $d, 270, 90)
    $plate.AddArc($edge - $d, $edge - $d, $d, $d, 0, 90)
    $plate.AddArc(0, $edge - $d, $d, $d, 90, 90)
    $plate.CloseFigure()

    $bg = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0x14, 0x16, 0x1D))
    $g.FillPath($bg, $plate)

    # Three tilted blades around the centre.
    $cx = $size / 2.0
    $cy = $size / 2.0
    $bladeLen = $size * 0.46
    $bladeWide = $size * 0.23
    $blade = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0xE5, 0x48, 0x4D))

    for ($i = 0; $i -lt 3; $i++) {
        $state = $g.Save()
        $g.TranslateTransform($cx, $cy)
        $g.RotateTransform($i * 120.0)
        $g.TranslateTransform(0, -$bladeLen * 0.42)
        $g.RotateTransform(34.0)
        $g.FillEllipse($blade, -$bladeWide / 2, -$bladeLen / 2, $bladeWide, $bladeLen)
        $g.Restore($state)
    }

    # Hub.
    $hubRadius = [Math]::Max(1.0, $size * 0.105)
    $hub = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0xF0, 0xF2, 0xF7))
    $g.FillEllipse($hub, $cx - $hubRadius, $cy - $hubRadius, $hubRadius * 2, $hubRadius * 2)

    $bg.Dispose(); $blade.Dispose(); $hub.Dispose(); $plate.Dispose(); $g.Dispose()
    return $bmp
}

# Small frames are stored as raw DIBs: System.Drawing cannot decode PNG-compressed
# frames, even though the Windows shell can. PNG is used only for the large sizes,
# where it saves real space and every consumer supports it.
function Write-Dib([System.Drawing.Bitmap]$bmp, [System.IO.Stream]$target) {
    $w = $bmp.Width
    $h = $bmp.Height
    # leaveOpen, so the caller keeps ownership of the stream.
    $bw = New-Object System.IO.BinaryWriter($target, [System.Text.Encoding]::UTF8, $true)

    # BITMAPINFOHEADER; height is doubled to cover the colour and mask planes.
    $bw.Write([UInt32]40)
    $bw.Write([Int32]$w)
    $bw.Write([Int32]($h * 2))
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]0)
    $bw.Write([UInt32]($w * $h * 4))
    $bw.Write([Int32]0)
    $bw.Write([Int32]0)
    $bw.Write([UInt32]0)
    $bw.Write([UInt32]0)

    # Colour plane, bottom-up, BGRA.
    for ($y = $h - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $w; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $bw.Write([byte]$c.B)
            $bw.Write([byte]$c.G)
            $bw.Write([byte]$c.R)
            $bw.Write([byte]$c.A)
        }
    }

    # AND mask: all zero, since the alpha channel already carries transparency.
    $rowBytes = [int][Math]::Floor(($w + 31) / 32) * 4
    $blank = New-Object 'byte[]' $rowBytes
    for ($y = 0; $y -lt $h; $y++) { $bw.Write($blank, 0, $rowBytes) }

    $bw.Flush()
    $bw.Dispose()
}

# Frames are kept as stream objects rather than byte arrays: returning an array from a
# PowerShell function unrolls it into the pipeline, which silently loses the data.
$frames = New-Object System.Collections.ArrayList
foreach ($size in $Sizes) {
    $bmp = New-FanBitmap $size
    $stream = New-Object System.IO.MemoryStream

    if ($size -le 64) {
        Write-Dib $bmp $stream
    } else {
        $bmp.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    }

    [void]$frames.Add([pscustomobject]@{ Size = $size; Stream = $stream })
    $bmp.Dispose()
}

if (Test-Path $OutPath) { Remove-Item $OutPath -Force }
$file = [System.IO.File]::Create($OutPath)
$writer = New-Object System.IO.BinaryWriter($file)

# ICONDIR
$writer.Write([UInt16]0)
$writer.Write([UInt16]1)
$writer.Write([UInt16]$frames.Count)

# ICONDIRENTRY per frame; 0 in the size byte means 256.
$offset = 6 + 16 * $frames.Count
foreach ($frame in $frames) {
    $dim = if ($frame.Size -ge 256) { 0 } else { $frame.Size }
    $writer.Write([byte]$dim)
    $writer.Write([byte]$dim)
    $writer.Write([byte]0)
    $writer.Write([byte]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]$frame.Stream.Length)
    $writer.Write([UInt32]$offset)
    $offset += $frame.Stream.Length
}

$writer.Flush()
foreach ($frame in $frames) {
    $frame.Stream.WriteTo($file)
    $frame.Stream.Dispose()
}

$writer.Flush()
$writer.Close()
$file.Close()

Write-Host "icon.ico written: $OutPath ($((Get-Item $OutPath).Length) bytes, $($frames.Count) sizes)"

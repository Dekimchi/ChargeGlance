Add-Type -AssemblyName System.Drawing

function Get-BitmapBytes([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width
    $h = $bmp.Height
    $xorStride = $w * 4
    $andStride = [int][Math]::Ceiling($w / 32.0) * 4
    $xor = New-Object byte[] ($xorStride * $h)
    $and = New-Object byte[] ($andStride * $h)

    for ($y = 0; $y -lt $h; $y++) {
        $srcY = $h - 1 - $y
        for ($x = 0; $x -lt $w; $x++) {
            $c = $bmp.GetPixel($x, $srcY)
            $i = ($y * $xorStride) + ($x * 4)
            $xor[$i] = $c.B
            $xor[$i + 1] = $c.G
            $xor[$i + 2] = $c.R
            $xor[$i + 3] = $c.A
            if ($c.A -lt 128) {
                $byteIndex = ($y * $andStride) + [int][Math]::Floor($x / 8)
                $and[$byteIndex] = $and[$byteIndex] -bor (0x80 -shr ($x % 8))
            }
        }
    }

    $header = New-Object byte[] 40
    [BitConverter]::GetBytes([int]40).CopyTo($header, 0)
    [BitConverter]::GetBytes([int]$w).CopyTo($header, 4)
    [BitConverter]::GetBytes([int]($h * 2)).CopyTo($header, 8)
    [BitConverter]::GetBytes([int16]1).CopyTo($header, 12)
    [BitConverter]::GetBytes([int16]32).CopyTo($header, 14)
    [BitConverter]::GetBytes([int]($xor.Length + $and.Length)).CopyTo($header, 20)

    $result = New-Object byte[] ($header.Length + $xor.Length + $and.Length)
    [Buffer]::BlockCopy($header, 0, $result, 0, $header.Length)
    [Buffer]::BlockCopy($xor, 0, $result, $header.Length, $xor.Length)
    [Buffer]::BlockCopy($and, 0, $result, $header.Length + $xor.Length, $and.Length)
    return $result
}

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return ,$path
}

# A battery on a teal tile. Every size is drawn on its own pixel grid, so small icons stay sharp.
function New-AppBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $tile = New-RoundRect 0 0 $size $size ($size * 0.22)
    $area = New-Object System.Drawing.RectangleF 0, 0, $size, $size
    $back = New-Object System.Drawing.Drawing2D.LinearGradientBrush $area, ([System.Drawing.Color]::FromArgb(34, 160, 172)), ([System.Drawing.Color]::FromArgb(11, 84, 100)), 90.0
    $g.FillPath($back, $tile)

    $line = [Math]::Max(1, [Math]::Round($size * 0.07))
    $w = [Math]::Round($size * 0.46); if (($size - $w) % 2) { $w++ }
    $x = ($size - $w) / 2
    $top = [Math]::Round($size * 0.22)
    $h = [Math]::Round($size * 0.62)
    $capW = [Math]::Round($w * 0.44); if (($size - $capW) % 2) { $capW++ }
    $capH = [Math]::Max(1, [Math]::Round($size * 0.07))
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $g.FillRectangle($white, ($size - $capW) / 2, $top - $capH, $capW, $capH)
    # Shell: outer shape minus inner shape.
    $shell = New-RoundRect $x $top $w $h ([Math]::Max(1, $size * 0.085))
    $inner = New-RoundRect ($x + $line) ($top + $line) ($w - 2 * $line) ($h - 2 * $line) ([Math]::Max(0.5, $size * 0.03))
    $shell.AddPath($inner, $false)
    $g.FillPath($white, $shell)
    # Level: about two thirds.
    $gap = [Math]::Round($size * 0.035)
    $inside = $h - 2 * $line - 2 * $gap
    $level = [Math]::Round($inside * 0.62)
    $mint = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(134, 239, 224))
    $g.FillRectangle($mint, $x + $line + $gap, $top + $line + $gap + $inside - $level, $w - 2 * $line - 2 * $gap, $level)
    $g.Dispose()
    return $bmp
}

$assets = Join-Path (Split-Path $PSScriptRoot) 'assets'
$outPath = Join-Path $assets 'app.ico'
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$images = @()

foreach ($size in $sizes) {
    $bmp = New-AppBitmap $size
    if ($size -ge 256) {
        $bmp.Save((Join-Path $assets 'app.png'), [System.Drawing.Imaging.ImageFormat]::Png)
        $ms = New-Object IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $images += ,@($size, $ms.ToArray())
        $ms.Dispose()
    } else {
        $images += ,@($size, (Get-BitmapBytes $bmp))
    }
    $bmp.Dispose()
}
$fs = [IO.File]::Create($outPath)
$bw = New-Object IO.BinaryWriter $fs
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$images.Count)
$offset = 6 + (16 * $images.Count)
foreach ($img in $images) {
    $size = [int]$img[0]
    $data = [byte[]]$img[1]
    $bw.Write([byte]($(if ($size -ge 256) { 0 } else { $size })))
    $bw.Write([byte]($(if ($size -ge 256) { 0 } else { $size })))
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$data.Length)
    $bw.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($img in $images) {
    $bw.Write([byte[]]$img[1])
}
$bw.Close()
$fs.Close()
Write-Output "Wrote $outPath"

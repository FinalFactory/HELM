<#
.SYNOPSIS
    Packages a square PNG as a multi-resolution Windows icon (16 through 256 pixels).
.EXAMPLE
    powershell -NoProfile -File tools/scripts/convert-icon.ps1 -Source src/Helm.App/Assets/helm.png -Output src/Helm.App/Assets/helm.ico
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$sourceImage = [Drawing.Image]::FromFile((Resolve-Path -LiteralPath $Source).Path)
try {
    if ($sourceImage.Width -ne $sourceImage.Height) { throw 'The source icon must be square.' }
    $sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
    $frames = [Collections.Generic.List[byte[]]]::new()
    foreach ($size in $sizes) {
        $bitmap = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $stream = [IO.MemoryStream]::new()
        try {
            $graphics.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
            $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $graphics.DrawImage($sourceImage, [Drawing.Rectangle]::new(0, 0, $size, $size))
            if ($size -eq 256) {
                $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
                $frames.Add($stream.ToArray())
            } else {
                # Classic DIB frames work in both Windows shell APIs and Avalonia's ICO decoder.
                # An ICO DIB stores the color image followed by a 1-bit transparency mask; its height includes both.
                $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Bmp)
                $bmp = $stream.ToArray()
                $pixelOffset = [BitConverter]::ToInt32($bmp, 10)
                $pixelBytes = $size * $size * 4
                $maskBytes = [int]([Math]::Ceiling($size / 32.0) * 4) * $size
                $dib = [byte[]]::new(40 + $pixelBytes + $maskBytes)
                [Array]::Copy($bmp, 14, $dib, 0, 40)
                [Array]::Copy([BitConverter]::GetBytes([int]($size * 2)), 0, $dib, 8, 4)
                [Array]::Copy($bmp, $pixelOffset, $dib, 40, $pixelBytes)
                $frames.Add($dib)
            }
        } finally {
            $stream.Dispose()
            $graphics.Dispose()
            $bitmap.Dispose()
        }
    }

    $file = [IO.File]::Create([IO.Path]::GetFullPath($Output))
    $writer = [IO.BinaryWriter]::new($file)
    try {
        $writer.Write([uint16]0) # Reserved
        $writer.Write([uint16]1) # ICO
        $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $dimension = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
            $writer.Write([byte]$dimension)
            $writer.Write([byte]$dimension)
            $writer.Write([byte]0) # True color
            $writer.Write([byte]0)
            $writer.Write([uint16]1) # Planes
            $writer.Write([uint16]32) # Bits per pixel
            $writer.Write([uint32]$frames[$i].Length)
            $writer.Write([uint32]$offset)
            $offset += $frames[$i].Length
        }
        foreach ($frame in $frames) { $writer.Write($frame) }
    } finally {
        $writer.Dispose()
    }
} finally {
    $sourceImage.Dispose()
}

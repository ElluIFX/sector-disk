$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$projectRoot = Split-Path $PSScriptRoot -Parent
$iconPath = Join-Path $projectRoot 'src/Sector.App/Assets/AppIcon.ico'
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = [Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $bitmap = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.ScaleTransform($size / 256.0, $size / 256.0)
    $background = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#14191c'))
    $outline = [Drawing.PointF[]]@([Drawing.PointF]::new(24,12),[Drawing.PointF]::new(232,12),[Drawing.PointF]::new(244,24),[Drawing.PointF]::new(244,232),[Drawing.PointF]::new(232,244),[Drawing.PointF]::new(24,244),[Drawing.PointF]::new(12,232),[Drawing.PointF]::new(12,24))
    $graphics.FillPolygon($background, $outline)
    $background.Dispose()
    foreach ($tile in @(
        @{ Color='#e9ef33'; X=36; Y=36; Width=110; Height=116 },
        @{ Color='#81c8c4'; X=158; Y=36; Width=62; Height=54 },
        @{ Color='#518e95'; X=158; Y=102; Width=62; Height=50 },
        @{ Color='#557185'; X=36; Y=164; Width=76; Height=56 }
    )) {
        $brush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($tile.Color))
        $graphics.FillRectangle($brush, [single]$tile.X, [single]$tile.Y, [single]$tile.Width, [single]$tile.Height)
        $brush.Dispose()
    }
    $last = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#bfc1c7'))
    $graphics.FillPolygon($last, [Drawing.PointF[]]@([Drawing.PointF]::new(124,164),[Drawing.PointF]::new(220,164),[Drawing.PointF]::new(220,208),[Drawing.PointF]::new(208,220),[Drawing.PointF]::new(124,220)))
    $last.Dispose()
    $stream = [IO.MemoryStream]::new()
    $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
    $images.Add($stream.ToArray())
    $stream.Dispose()
    $graphics.Dispose()
    $bitmap.Dispose()
}
$output = [IO.File]::Create($iconPath)
$writer = [IO.BinaryWriter]::new($output)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($index = 0; $index -lt $sizes.Count; $index++) {
        $dimension = if ($sizes[$index] -eq 256) { 0 } else { $sizes[$index] }
        $writer.Write([byte]$dimension)
        $writer.Write([byte]$dimension)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$images[$index].Length)
        $writer.Write([uint32]$offset)
        $offset += $images[$index].Length
    }
    foreach ($imageBytes in $images) { $writer.Write([byte[]]$imageBytes) }
} finally {
    $writer.Dispose()
    $output.Dispose()
}

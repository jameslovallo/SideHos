# Generates the SideHos application and extension icons.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\generate-icons.ps1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

$repoRoot = Split-Path -Parent $PSScriptRoot
$appAssets = Join-Path $repoRoot 'src\SideHos.App\Assets'
$extensionIcons = Join-Path $repoRoot 'extension\icons'
New-Item -ItemType Directory -Force -Path $appAssets, $extensionIcons | Out-Null

function New-RoundedPath {
    param([float]$X, [float]$Y, [float]$Width, [float]$Height, [float]$Radius)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $Radius * 2
    $path.AddArc($X, $Y, $d, $d, 180, 90)
    $path.AddArc($X + $Width - $d, $Y, $d, $d, 270, 90)
    $path.AddArc($X + $Width - $d, $Y + $Height - $d, $d, $d, 0, 90)
    $path.AddArc($X, $Y + $Height - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-SideHosPng {
    param([int]$Size, [string]$Path)
    $bitmap = New-Object System.Drawing.Bitmap $Size, $Size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.Clear([System.Drawing.Color]::Transparent)

    # Draw in a 256x256 design space and scale to the requested size.
    $scale = $Size / 256.0
    $graphics.ScaleTransform($scale, $scale)

    # Tile background
    $backgroundPath = New-RoundedPath -X 8 -Y 8 -Width 240 -Height 240 -Radius 54
    $backgroundBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, 0),
        (New-Object System.Drawing.PointF 256, 256),
        ([System.Drawing.Color]::FromArgb(255, 24, 30, 42)),
        ([System.Drawing.Color]::FromArgb(255, 11, 14, 20)))
    $graphics.FillPath($backgroundBrush, $backgroundPath)

    # Subtle highlight border
    $borderPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(45, 255, 255, 255)), 3
    $graphics.DrawPath($borderPen, $backgroundPath)

    # "Other windows" stacked on the left
    $barBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 214, 222, 235))
    $barBrushDim = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(150, 190, 201, 219))
    $bar1 = New-RoundedPath -X 40 -Y 62 -Width 92 -Height 36 -Radius 12
    $bar2 = New-RoundedPath -X 40 -Y 112 -Width 74 -Height 36 -Radius 12
    $bar3 = New-RoundedPath -X 40 -Y 162 -Width 56 -Height 36 -Radius 12
    $graphics.FillPath($barBrush, $bar1)
    $graphics.FillPath($barBrushDim, $bar2)
    $graphics.FillPath($barBrushDim, $bar3)

    # Reserved right-hand panel
    $panelPath = New-RoundedPath -X 150 -Y 38 -Width 78 -Height 180 -Radius 24
    $panelBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 150, 38),
        (New-Object System.Drawing.PointF 228, 218),
        ([System.Drawing.Color]::FromArgb(255, 255, 207, 126)),
        ([System.Drawing.Color]::FromArgb(255, 255, 151, 64)))
    $graphics.FillPath($panelBrush, $panelPath)

    # Soft amber glow behind the panel
    $glowBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(28, 255, 180, 84))
    $glow = New-RoundedPath -X 142 -Y 30 -Width 94 -Height 196 -Radius 32
    $graphics.FillPath($glowBrush, $glow)
    $graphics.FillPath($panelBrush, $panelPath)

    # Play triangle
    $playBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 22, 17, 10))
    $triangle = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF 176, 97),
        (New-Object System.Drawing.PointF 176, 159),
        (New-Object System.Drawing.PointF 211, 128))
    $graphics.FillPolygon($playBrush, $triangle)

    $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)

    $graphics.Dispose()
    $bitmap.Dispose()
    @($backgroundPath, $backgroundBrush, $borderPen, $barBrush, $barBrushDim, $panelPath, $panelBrush, $glowBrush, $glow, $playBrush,
      $bar1, $bar2, $bar3) | ForEach-Object { $_.Dispose() }
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('sidehos-icons-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null
$pngBySize = @{}
foreach ($size in $sizes) {
    $pngPath = Join-Path $tempDir "icon-$size.png"
    New-SideHosPng -Size $size -Path $pngPath
    $pngBySize[$size] = [System.IO.File]::ReadAllBytes($pngPath)
}

# Copy PNG icons used at runtime / by the extension.
[System.IO.File]::WriteAllBytes((Join-Path $appAssets 'icon-64.png'), $pngBySize[64])
[System.IO.File]::WriteAllBytes((Join-Path $appAssets 'icon-128.png'), $pngBySize[128])
[System.IO.File]::WriteAllBytes((Join-Path $appAssets 'icon-256.png'), $pngBySize[256])
foreach ($size in 16, 32, 48, 128) {
    [System.IO.File]::WriteAllBytes((Join-Path $extensionIcons "icon-$size.png"), $pngBySize[$size])
}

# Build a multi-resolution ICO with PNG-compressed entries (Windows Vista+).
$icoSizes = 16, 24, 32, 48, 64, 128, 256
$icoPath = Join-Path $appAssets 'SideHos.ico'
$stream = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $stream
$writer.Write([UInt16]0)              # reserved
$writer.Write([UInt16]1)              # type = icon
$writer.Write([UInt16]$icoSizes.Count)
$offset = 6 + (16 * $icoSizes.Count)
foreach ($size in $icoSizes) {
    $bytes = $pngBySize[$size]
    $dimension = if ($size -ge 256) { 0 } else { $size }
    $writer.Write([Byte]$dimension)
    $writer.Write([Byte]$dimension)
    $writer.Write([Byte]0)            # palette
    $writer.Write([Byte]0)            # reserved
    $writer.Write([UInt16]1)          # planes
    $writer.Write([UInt16]32)         # bits per pixel
    $writer.Write([UInt32]$bytes.Length)
    $writer.Write([UInt32]$offset)
    $offset += $bytes.Length
}
foreach ($size in $icoSizes) {
    $writer.Write($pngBySize[$size])
}
$writer.Flush()
[System.IO.File]::WriteAllBytes($icoPath, $stream.ToArray())
$writer.Dispose()
$stream.Dispose()
Remove-Item -Recurse -Force $tempDir

Write-Host "Generated icons in $appAssets and $extensionIcons"

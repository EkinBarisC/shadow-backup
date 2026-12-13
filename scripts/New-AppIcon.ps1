<#
.SYNOPSIS
    Regenerates the app icon (src\ShadowBackup.App\Assets\ShadowBackup.ico) from its SVG masters next to it.

.DESCRIPTION
    Rasteriser: resvg (https://github.com/linebender/resvg), through its Node.js binding @resvg/resvg-js, run by
    Node.js. Install it once, without admin rights, into a tools folder outside the repo:

        npm install --prefix "$env:LOCALAPPDATA\shadow-backup-tools" @resvg/resvg-js

    and pass that folder as -ToolsDirectory if you chose another one. resvg renders the same pixels on every run, so
    running this script on unchanged masters reproduces the checked-in .ico byte for byte.

    The .ico holds the sizes Windows asks for:
      - 16, 20 and 24 px: the flat two-circle glyph (ShadowBackup.small.svg), drawn without the tile, in the
        dark-taskbar colours;
      - 32, 40, 48, 64 and 256 px: the Eclipse tile art (ShadowBackup.svg).
    Every image is 32-bit with straight alpha: 256 px as a PNG, the rest as DIBs for older readers. The app's
    ApplicationIcon and the installer's product icon point at this one file.

.EXAMPLE
    ./scripts/New-AppIcon.ps1
#>
[CmdletBinding()]
param(
    [string] $ToolsDirectory = (Join-Path $env:LOCALAPPDATA 'shadow-backup-tools'),
    [string] $AssetsDirectory = (Join-Path $PSScriptRoot '..\src\ShadowBackup.App\Assets')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

Add-Type -AssemblyName System.Drawing

$resvg = Join-Path $ToolsDirectory 'node_modules\@resvg\resvg-js'
if (-not (Test-Path $resvg)) {
    throw "resvg-js is not installed in $ToolsDirectory. Run: npm install --prefix `"$ToolsDirectory`" @resvg/resvg-js"
}

$assets = (Resolve-Path $AssetsDirectory).Path
$images = @(
    @{ Size = 16; Master = 'ShadowBackup.small.svg' }
    @{ Size = 20; Master = 'ShadowBackup.small.svg' }
    @{ Size = 24; Master = 'ShadowBackup.small.svg' }
    @{ Size = 32; Master = 'ShadowBackup.svg' }
    @{ Size = 40; Master = 'ShadowBackup.svg' }
    @{ Size = 48; Master = 'ShadowBackup.svg' }
    @{ Size = 64; Master = 'ShadowBackup.svg' }
    @{ Size = 256; Master = 'ShadowBackup.svg' }
)

# Renders one master at one size to PNG bytes.
$render = @'
const [resvgPath, svgPath, size] = process.argv.slice(1);
const { Resvg } = require(resvgPath);
const svg = require('fs').readFileSync(svgPath);
const png = new Resvg(svg, { fitTo: { mode: 'width', value: Number(size) }, font: { loadSystemFonts: false } }).render().asPng();
process.stdout.write(png.toString('base64'));
'@

function ConvertTo-Dib([byte[]] $Png, [int] $Size) {
    # A 32-bit BITMAPINFOHEADER image: height doubled for the AND mask, rows bottom-up in BGRA, then an all-clear
    # 1-bit AND mask (the alpha channel already says what shows).
    $stream = [System.IO.MemoryStream]::new($Png)
    $bitmap = [System.Drawing.Bitmap]::new($stream)
    try {
        $rect = [System.Drawing.Rectangle]::new(0, 0, $Size, $Size)
        $data = $bitmap.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $pixels = [byte[]]::new($Size * $Size * 4)
        for ($row = 0; $row -lt $Size; $row++) {
            $source = [IntPtr]::Add($data.Scan0, $row * $data.Stride)
            [System.Runtime.InteropServices.Marshal]::Copy($source, $pixels, ($Size - 1 - $row) * $Size * 4, $Size * 4)
        }
        $bitmap.UnlockBits($data)
    }
    finally {
        $bitmap.Dispose()
        $stream.Dispose()
    }

    $maskRow = [Math]::Ceiling($Size / 32) * 4
    $out = [System.IO.MemoryStream]::new()
    $writer = [System.IO.BinaryWriter]::new($out)
    $writer.Write([uint32]40)
    $writer.Write([int32]$Size)
    $writer.Write([int32]($Size * 2))
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]0)
    $writer.Write([uint32]($pixels.Length + $maskRow * $Size))
    $writer.Write([int32]0)
    $writer.Write([int32]0)
    $writer.Write([uint32]0)
    $writer.Write([uint32]0)
    $writer.Write($pixels)
    $writer.Write([byte[]]::new($maskRow * $Size))
    $writer.Flush()
    return , $out.ToArray()
}

$encoded = foreach ($image in $images) {
    $base64 = & node -e $render (Join-Path $resvg 'index.js') (Join-Path $assets $image.Master) $image.Size
    if ($LASTEXITCODE -ne 0) { throw "resvg failed on $($image.Master) at $($image.Size) px" }
    $png = [Convert]::FromBase64String(($base64 -join ''))
    $bytes = if ($image.Size -eq 256) { $png } else { ConvertTo-Dib $png $image.Size }
    , @{ Size = $image.Size; Bytes = $bytes }
}

$ico = [System.IO.MemoryStream]::new()
$writer = [System.IO.BinaryWriter]::new($ico)
$writer.Write([uint16]0)
$writer.Write([uint16]1)
$writer.Write([uint16]$encoded.Count)
$offset = 6 + 16 * $encoded.Count
foreach ($image in $encoded) {
    $edge = if ($image.Size -ge 256) { 0 } else { $image.Size }
    $writer.Write([byte]$edge)
    $writer.Write([byte]$edge)
    $writer.Write([byte]0)
    $writer.Write([byte]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]$image.Bytes.Length)
    $writer.Write([uint32]$offset)
    $offset += $image.Bytes.Length
}
foreach ($image in $encoded) { $writer.Write([byte[]]$image.Bytes) }
$writer.Flush()

$target = Join-Path $assets 'ShadowBackup.ico'
[System.IO.File]::WriteAllBytes($target, $ico.ToArray())
Write-Host "Wrote $target ($($encoded.Count) images, $($ico.Length) bytes)"

param(
    [Parameter(Mandatory = $true)][string]$InputPng,
    [Parameter(Mandatory = $true)][string]$OutputIco
)

Add-Type -AssemblyName System.Drawing
$source = [System.Drawing.Bitmap]::FromFile($InputPng)
try {
    $bitmap = [System.Drawing.Bitmap]::new(256, 256, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.Clear([System.Drawing.Color]::Transparent)
            $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $graphics.DrawImage($source, 0, 0, 256, 256)
        } finally { $graphics.Dispose() }

        $pngStream = [System.IO.MemoryStream]::new()
        try {
            $bitmap.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
            $png = $pngStream.ToArray()
        } finally { $pngStream.Dispose() }

        $directory = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($OutputIco))
        [System.IO.Directory]::CreateDirectory($directory) | Out-Null
        $stream = [System.IO.File]::Create($OutputIco)
        try {
            $writer = [System.IO.BinaryWriter]::new($stream)
            $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]1)
            $writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([byte]0)
            $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([uint32]$png.Length)
            $writer.Write([uint32]22); $writer.Write($png); $writer.Flush()
        } finally { $stream.Dispose() }
    } finally { $bitmap.Dispose() }
} finally { $source.Dispose() }

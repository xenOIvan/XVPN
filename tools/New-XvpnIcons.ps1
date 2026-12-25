# Regenerate the embedded multi-resolution Windows icons with pwsh -STA on Windows.
using namespace System.Windows
using namespace System.Windows.Media
using namespace System.Windows.Media.Imaging
using namespace System.IO
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$folder = [Directory]::CreateDirectory((Join-Path $PSScriptRoot '../src/XVPN.App/Assets'))
$shield = [Geometry]::Parse('M12,0.5 C9,0.5 5.5,2 2,3.2 Q1,3.6 1,5 L1,10 C1,16 5,20.5 11,23.2 Q12,23.7 13,23.2 C19,20.5 23,16 23,10 L23,5 Q23,3.6 22,3.2 C18.5,2 15,0.5 12,0.5 Z')
$cross = 'M5,5.5 H9.6 L12,9 14.4,5.5 H19 L14.4,11.5 18.5,17 H14 L12,14 10,17 H5.5 L9.6,11.5 Z'
function Write-XvpnIcon([string]$Name, [string]$Top, [string]$Bottom, [string]$Mark) {
    $sizes = 16,20,24,32,40,48,64,96,128,256
    $file = [BinaryWriter]::new([File]::Create((Join-Path $folder.FullName "$Name.ico")))
    try {
        $file.Write([uint16]0)
        $file.Write([uint16]1)
        $file.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        $frames = foreach ($size in $sizes) {
            $visual = [DrawingVisual]::new()
            $dc = $visual.RenderOpen()
            $dc.PushTransform([ScaleTransform]::new($size/24, $size/24))
            $fill = [LinearGradientBrush]::new([Color]$Top, [Color]$Bottom, 65.0)
            $dc.DrawGeometry($fill, [Pen]::new([Brush]'#650D2637',0.7), $shield)
            $dc.DrawGeometry([Brush]'#0A1B2B', $null, [Geometry]::Parse($Mark))
            $dc.Pop()
            $dc.Close()
            $image = [RenderTargetBitmap]::new($size,$size,96,96,[PixelFormats]::Pbgra32)
            $image.Render($visual)
            $encoder = [PngBitmapEncoder]::new()
            $encoder.Frames.Add([BitmapFrame]::Create($image))
            $buffer = [MemoryStream]::new()
            $encoder.Save($buffer)
            $file.Write([byte]($size % 256))
            $file.Write([byte]($size % 256))
            $file.Write([uint16]0)
            $file.Write([uint16]1)
            $file.Write([uint16]32)
            $file.Write([uint32]$buffer.Length)
            $file.Write([uint32]$offset)
            $offset += $buffer.Length
            ,$buffer.ToArray()
            $buffer.Dispose()
        }
        foreach ($frame in $frames) { $file.Write([byte[]]$frame) }
    }
    finally { $file.Dispose() }
}
Write-XvpnIcon 'XVPN' '#80FFE1' '#18B1ED' $cross
Write-XvpnIcon 'Disconnected' '#E2E8F0' '#94A3B8' $cross
Write-XvpnIcon 'Connected' '#81FFD2' '#10CB8D' 'M4,11 L6.5,8.5 10,12 17.5,4.5 20,7 10,17 Z'
Write-XvpnIcon 'Connecting' '#FFE69D' '#F6A41A' 'M4,9 H8 V13 H4 Z M10,9 H14 V13 H10 Z M16,9 H20 V13 H16 Z'
Write-XvpnIcon 'Cleanup' '#FFB7A7' '#FF696C' 'M9.6,4 H14.4 L13.6,12 H10.4 Z M10,14 H14 V18 H10 Z'

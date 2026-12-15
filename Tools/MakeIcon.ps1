$ErrorActionPreference="Stop"
Add-Type -AssemblyName System.Drawing
$root=Split-Path -Parent $PSScriptRoot
$icons=@()
foreach($s in @(16,24,32,48,64,128,256)){
    $b=[Drawing.Bitmap]::new(4*$s,4*$s)
    $g=[Drawing.Graphics]::FromImage($b)
    $g.SmoothingMode="AntiAlias"
    $g.ScaleTransform($s/25.0,$s/25.0)
    $r=[Drawing.Drawing2D.GraphicsPath]::new()
    foreach($a in @(@(0,0,180),@(54,0,270),@(54,54,0),@(0,54,90))){$r.AddArc($a[0],$a[1],46,46,$a[2],90)}
    $r.CloseFigure()
    $brush=[Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Point]::new(14,0),[Drawing.Point]::new(86,100),[Drawing.Color]::FromArgb(20,180,151),[Drawing.Color]::FromArgb(2,105,102))
    $g.FillPath($brush,$r)
    function Add-ShapePolygon ($ink,[int[]]$coords) {
        [Drawing.PointF[]]$points=for($j=0;$j -lt $coords.Length;$j+=2){[Drawing.PointF]::new($coords[$j],$coords[$j+1])}
        $g.FillPolygon($ink,$points)
    }
    $white=[Drawing.Brushes]::White
    $aqua=[Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(162,249,212))
    Add-ShapePolygon $white @(48,14,48,57,15,57)
    Add-ShapePolygon $aqua @(55,25,81,57,55,57)
    Add-ShapePolygon $white @(12,64,88,64,71,80,29,80)
    $g.Dispose()
    $out=[Drawing.Bitmap]::new($s,$s)
    $g=[Drawing.Graphics]::FromImage($out)
    $g.InterpolationMode="HighQualityBicubic"
    $g.DrawImage($b,0,0,$s,$s)
    $g.Dispose()
    $m=[IO.MemoryStream]::new()
    $out.Save($m,[Drawing.Imaging.ImageFormat]::Png)
    $icons+=,@($s,$m.ToArray())
    if($s -in 16,32,48,128){[IO.File]::WriteAllBytes("$root\Chrome\icon$s.png",$m.ToArray())}
    if($s -eq 128){[IO.File]::WriteAllBytes("$root\Assets\logo.png",$m.ToArray())}
    $out.Dispose()
    $m.Dispose()
    $b.Dispose()
}
$writer=[IO.BinaryWriter]::new([IO.File]::Create("$root\Assets\FlowGet.ico"))
$writer.Write([uint16]0)
$writer.Write([uint16]1)
$writer.Write([uint16]$icons.Count)
$offset=6+16*$icons.Count
foreach($i in $icons){
    $writer.Write([byte]($i[0]%256))
    $writer.Write([byte]($i[0]%256))
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([int]$i[1].Length)
    $writer.Write([int]$offset)
    $offset+=$i[1].Length
}
foreach($i in $icons){$writer.Write([byte[]]$i[1])}
$writer.Dispose()

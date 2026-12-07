# 构建 URGacha.exe：只用 Windows 自带的 .NET Framework 4.x 编译器，不需要装任何东西
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$out = Join-Path (Split-Path $src -Parent) 'UR家宽优选.exe'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe' }

# ---- 图标（没有就画一个）
$png = Join-Path $src 'icon.png'
$ico = Join-Path $src 'app.ico'
if (-not (Test-Path $png) -or -not (Test-Path $ico)) {
    Add-Type -AssemblyName System.Drawing
    # Logo：靛蓝圆角方块 + 白色房子轮廓 + 对勾（和界面顶栏的 SVG 同一套几何，单位 = 1/32）
    function New-IconPng([int]$size) {
        $bmp = New-Object System.Drawing.Bitmap $size, $size
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
        $g.Clear([System.Drawing.Color]::Transparent)
        $u = [single]($size / 32.0)
        $r = [single](8.5 * $u); $s = [single]$size
        $path = New-Object System.Drawing.Drawing2D.GraphicsPath
        $path.AddArc(0, 0, $r * 2, $r * 2, 180, 90); $path.AddArc($s - $r * 2, 0, $r * 2, $r * 2, 270, 90)
        $path.AddArc($s - $r * 2, $s - $r * 2, $r * 2, $r * 2, 0, 90); $path.AddArc(0, $s - $r * 2, $r * 2, $r * 2, 90, 90)
        $path.CloseFigure()
        $rect = New-Object System.Drawing.RectangleF 0, 0, $size, $size
        $br = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(99, 102, 241)), ([System.Drawing.Color]::FromArgb(67, 56, 202)), 90
        $g.FillPath($br, $path)
        # 房子轮廓（家宽）+ 对勾（优选）
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([single](2.3 * $u))
        $pen.LineJoin = 'Round'; $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
        $house = [System.Drawing.PointF[]]@(
            (New-Object System.Drawing.PointF (8.3 * $u), (15.2 * $u)), (New-Object System.Drawing.PointF (16 * $u), (8.6 * $u)),
            (New-Object System.Drawing.PointF (23.7 * $u), (15.2 * $u)), (New-Object System.Drawing.PointF (23.7 * $u), (24.2 * $u)),
            (New-Object System.Drawing.PointF (8.3 * $u), (24.2 * $u)))
        $g.DrawPolygon($pen, $house)
        $check = [System.Drawing.PointF[]]@(
            (New-Object System.Drawing.PointF (12.4 * $u), (18.3 * $u)), (New-Object System.Drawing.PointF (15 * $u), (20.8 * $u)),
            (New-Object System.Drawing.PointF (19.7 * $u), (16 * $u)))
        $g.DrawLines($pen, $check)
        $g.Dispose()
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        return , $ms.ToArray()
    }    $big = New-IconPng 256
    [IO.File]::WriteAllBytes($png, $big)
    # ICO：内嵌 PNG（Vista 起支持）
    $sizes = 256, 64, 48, 32, 16
    $imgs = $sizes | ForEach-Object { , (New-IconPng $_) }
    $fs = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $fs
    $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $sz = $sizes[$i]; $data = $imgs[$i]
        $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz }))); $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
        $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32)
        $bw.Write([uint32]$data.Length); $bw.Write([uint32]$offset)
        $offset += $data.Length
    }
    foreach ($data in $imgs) { $bw.Write($data) }
    $bw.Flush()
    [IO.File]::WriteAllBytes($ico, $fs.ToArray())
}

# ---- 编译（先在本地临时目录编译，避免 UNC 路径的问题）
$tmp = Join-Path $env:TEMP 'urgacha_build'
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $tmp | Out-Null
Copy-Item (Join-Path $src '*.cs'), (Join-Path $src 'index.html'), $png, $ico -Destination $tmp
# 字体子集（由 make-fonts.ps1 生成；没有就只用系统字体）
$fontRes = @()
foreach ($f in 'font-n.woff2', 'font-m.woff2') { if (Test-Path (Join-Path $src $f)) { Copy-Item (Join-Path $src $f) $tmp; $fontRes += "/resource:$f,$f" } }
Push-Location $tmp
try {
    & $csc /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /out:URGacha.exe /win32icon:app.ico `
        /resource:index.html,index.html /resource:icon.png,icon.png @fontRes `
        /r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Security.dll `
        Util.cs Net.cs Engine.cs Program.cs
    if ($LASTEXITCODE -ne 0) { throw "编译失败" }
    Copy-Item URGacha.exe $out -Force
    "OK -> $out  ($([math]::Round((Get-Item $out).Length / 1KB)) KB)"
}
finally { Pop-Location }

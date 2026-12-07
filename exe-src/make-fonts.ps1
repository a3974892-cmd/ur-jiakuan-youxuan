# 生成界面字体子集：思源柔黑（Resource Han Rounded CN，SIL OFL 1.1）
# 只截取源码里实际出现的字 + ASCII，生成 font-n.woff2（Normal，正文）和 font-m.woff2（Medium，标题/强调）
# 需要：Python + fonttools + brotli；字体从 https://github.com/CyanoHao/Resource-Han-Rounded/releases 下载 RHR-CN-*.7z 解压
# 用法：.\make-fonts.ps1 -Python <python.exe> -FontDir <解压后的字体目录>
# 改了界面文字（新增汉字）后重新跑一次，再运行 build.ps1
param([Parameter(Mandatory)][string]$Python, [Parameter(Mandatory)][string]$FontDir)
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot

$set = New-Object 'System.Collections.Generic.HashSet[int]'
for ($c = 0x20; $c -le 0x7E; $c++) { [void]$set.Add($c) }
$extra = '极度纯净中性轻微稍高风险家庭宽带机房商业移动网络原生广播未知通过是否无全部共享人数一二三四五六七八九十百千万'
foreach ($f in (Get-ChildItem $src -Include *.cs, index.html -Recurse -File)) {
    $text = [IO.File]::ReadAllText($f.FullName, [Text.Encoding]::UTF8) + $extra
    foreach ($ch in $text.ToCharArray()) { if ([int]$ch -gt 0x7E -and -not [char]::IsSurrogate($ch)) { [void]$set.Add([int]$ch) } }
}
$chars = -join ($set | Sort-Object | ForEach-Object { [char]$_ })
$txt = Join-Path $env:TEMP 'ur_font_chars.txt'
[IO.File]::WriteAllText($txt, $chars, (New-Object Text.UTF8Encoding $false))
"字符数：$($set.Count)"

foreach ($pair in @(@('Normal', 'font-n.woff2'), @('Medium', 'font-m.woff2'))) {
    $in = Join-Path $FontDir ("ResourceHanRoundedCN-" + $pair[0] + ".ttf")
    $out = Join-Path $src $pair[1]
    & $Python -m fontTools.subset $in "--text-file=$txt" --flavor=woff2 "--layout-features=*" --no-hinting --desubroutinize "--output-file=$out"
    if ($LASTEXITCODE -ne 0) { throw "子集化失败：$in" }
    "$($pair[1])：$([math]::Round((Get-Item $out).Length / 1KB)) KB"
}

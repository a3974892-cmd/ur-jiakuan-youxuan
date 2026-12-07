# Generate UI font subsets: Resource Han Rounded CN (SIL OFL 1.1)
# Subsets only glyphs used in source files + printable ASCII into font-n.woff2 (Normal) and font-m.woff2 (Medium)
# Requirements: Python + fonttools + brotli; download RHR-CN-*.7z from https://github.com/CyanoHao/Resource-Han-Rounded/releases
# Usage: .\make-fonts.ps1 -Python <python.exe> -FontDir <extracted-font-dir>
# Re-run after adding non-ASCII characters to the UI, then run build.ps1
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
"Glyph count: $($set.Count)"

foreach ($pair in @(@('Normal', 'font-n.woff2'), @('Medium', 'font-m.woff2'))) {
    $in = Join-Path $FontDir ("ResourceHanRoundedCN-" + $pair[0] + ".ttf")
    $out = Join-Path $src $pair[1]
    & $Python -m fontTools.subset $in "--text-file=$txt" --flavor=woff2 "--layout-features=*" --no-hinting --desubroutinize "--output-file=$out"
    if ($LASTEXITCODE -ne 0) { throw "Subsetting failed: $in" }
    "$($pair[1]): $([math]::Round((Get-Item $out).Length / 1KB)) KB"
}

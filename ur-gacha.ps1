#requires -Version 5.1
<#
  URnetwork 免费住宅 IP 自动抽卡脚本
  ------------------------------------------------------------
  双击同目录的 ur-gacha.bat 进入菜单；或命令行带参数运行：

    首次设置（拿长期 API Key）:   .\ur-gacha.ps1 -Setup
    查看各国池子大小:              .\ur-gacha.ps1 -ListLocations
    平抽美国，要 1 个合格的:       .\ur-gacha.ps1 -Country US
    固定模式，只要 AT&T/Comcast:   .\ur-gacha.ps1 -Mode pin -Country US -IspFilter "AT&T|Comcast"
    固定模式，只试德州提供商:      .\ur-gacha.ps1 -Mode pin -Country US -ProviderFilter "Texas"
    走本地梯子(Clash 混合端口):    .\ur-gacha.ps1 -Country JP -LocalProxy 127.0.0.1:7890
    手动删代理:                    .\ur-gacha.ps1 -Remove <client_id>[,<client_id>...]

  流程：建代理 -> 测 3 次出口 -> ip-api 筛机房 -> Scamalytics 查欺诈分/黑名单
        -> 固定模式：初筛过关后原地隔 30 秒确认一次，IP 不变直接算合格
           平抽模式：初筛过关的占着槽位，10 分钟后复测（出口会轮换）
        -> 不合格的自动删除腾槽位，循环直到凑够数量或抽满上限
  中途 Ctrl+C：还没确认合格的代理会被自动删掉，已合格的保留。
#>
[CmdletBinding()]
param(
    [switch]$Setup,
    [switch]$ListLocations,
    [string[]]$Remove,
    [switch]$Check,
    [string]$Repin = '',
    [ValidateSet('random', 'pin')][string]$Mode = 'random',
    [string]$Country = 'US',
    [string]$LocationId = '',
    [int]$Want = 1,
    [int]$Slots = 5,
    [int]$MaxDraws = 100,
    [int]$MaxFraud = 10,
    [double]$RecheckMinutes = -1,   # 复测间隔（分钟）。不填：固定模式 30 秒原地确认，平抽模式 10 分钟
    [int]$RecheckSeconds = -1,      # 同上，按秒指定，优先级更高
    [string]$IspFilter = '',
    [string]$ProviderFilter = '',
    [string]$PreferRegion = '',
    [int]$ProbeTimeout = 8,
    [int]$MaxProviders = 600,
    [string]$LocalProxy = '',
    [string]$ApiKey = '',
    [string]$OutDir = '',
    [switch]$NoScamalytics
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$ApiBase = 'https://api.bringyour.com'
$KeyDir = Join-Path $env:USERPROFILE '.ur-gacha'
$KeyFile = Join-Path $KeyDir 'api_key.txt'
if (-not $OutDir) { $OutDir = $PSScriptRoot }
$LedgerFile = Join-Path $OutDir 'UR抽卡账本.csv'
$ProviderCacheFile = Join-Path $OutDir 'UR提供商缓存.csv'
$UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36'

# 机房特征（运营商/组织/AS 名里出现就淘汰）
$DcPattern = 'amazon|\baws\b|google llc|google cloud|microsoft|azure|oracle|digitalocean|vultr|choopa|linode|akamai|\bovh|hetzner|gocodeit|3xk|atlas|hostpapa|leaseweb|contabo|alibaba|tencent|m247|datacamp|cdn77|psychz|quadranet|colocrossing|hostinger|cloudflare|zenlayer|ucloud|hostwinds|interserver|hosting|data ?cent(er|re)|\bcolo\b|colocation|\bvps\b|dedicated|cloud'
$KnownDcIps = @('23.246.184.30', '23.246.184.33')
# Scamalytics 里这几项是黑名单，任何一项 Yes 直接淘汰
$BlacklistNames = 'Firehol|IP2ProxyLite|IPsum|Spamhaus|X4Bnet'

# ---------------------------------------------------------------- 工具函数

function Say([string]$Msg, [string]$Color = 'Gray') {
    Write-Host ('[{0}] {1}' -f (Get-Date -Format 'HH:mm:ss'), $Msg) -ForegroundColor $Color
}

function Invoke-Ur([string]$Method, [string]$Path, $Body = $null, [string]$Token = '') {
    $p = @{ Uri = "$ApiBase$Path"; Method = $Method; TimeoutSec = 90; UseBasicParsing = $true; Headers = @{} }
    if ($Token) { $p.Headers['Authorization'] = "Bearer $Token" }
    if ($null -ne $Body) {
        $p.ContentType = 'application/json'
        $p.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10 -Compress))
    }
    if ($LocalProxy) { $p.Proxy = "http://$LocalProxy" }
    $p.DisableKeepAlive = $true
    for ($try = 1; ; $try++) {
        try { return Invoke-RestMethod @p }
        catch {
            $detail = $_.ErrorDetails.Message
            if (-not $detail) { $detail = $_.Exception.Message }
            # 连接被服务器断开这类网络抖动：马上重试，最多 3 次
            if (-not $_.ErrorDetails.Message -and $try -lt 3) { Start-Sleep -Seconds 2; continue }
            throw "接口 $Path 调用失败：$detail"
        }
    }
}

# 免费版每分钟最多建 N 个代理：自己记账，满了提前等，不去撞墙
$script:CreateTimes = New-Object System.Collections.ArrayList
$script:CreatePerMin = 5
function Wait-CreateQuota {
    $now = Get-Date
    foreach ($t in @($script:CreateTimes)) { if (($now - $t).TotalSeconds -ge 61) { [void]$script:CreateTimes.Remove($t) } }
    if ($script:CreateTimes.Count -ge $script:CreatePerMin) {
        $oldest = ($script:CreateTimes | Sort-Object | Select-Object -First 1)
        $wait = [int][math]::Ceiling(61 - ($now - $oldest).TotalSeconds)
        if ($wait -gt 0) {
            Say "免费版每分钟最多建 $($script:CreatePerMin) 个代理，等 $wait 秒..." DarkGray
            Start-Sleep -Seconds $wait
        }
        [void]$script:CreateTimes.Clear()
    }
}

# 提供商 ID 前 7 位 ≈ 同一个约 17 分钟窗口内注册的设备；扎堆的多半是批量挂机
function Get-BatchKey($ClientId) { $s = "$ClientId"; if ($s.Length -ge 7) { return $s.Substring(0, 7) } return $s }

function Get-Locations {
    $r = Invoke-Ur GET '/network/provider-locations'
    return @($r.locations | Where-Object { $_.location_type -eq 'country' })
}

function New-UrProxy([hashtable]$ConnectId) {
    $body = @{ proxy_config = @{ initial_device_state = @{ location = @{ connect_location_id = $ConnectId } } } }
    $r = Invoke-Ur POST '/network/auth-client' $body $ApiKey
    if ($r.error) { return [pscustomobject]@{ Error = $r.error } }
    $pc = $r.proxy_config_result
    if (-not $pc) { throw "返回里没有 proxy_config_result：$($r | ConvertTo-Json -Depth 6 -Compress)" }

    $ph = $pc.proxy_host; $port = $pc.http_proxy_port; $token = $pc.auth_token
    if ($pc.http_proxy_url) {
        $u = [Uri]$pc.http_proxy_url
        $ph = $u.Host; $port = $u.Port
        if (-not $token -and $u.UserInfo) { $token = $u.UserInfo.Split(':')[0] }
    }
    $cid = $r.client_id
    if (-not $cid) { $cid = $pc.client_id }
    if (-not $ph -or -not $port -or -not $token -or -not $cid) {
        throw "返回字段不全：$($r | ConvertTo-Json -Depth 6 -Compress)"
    }
    return [pscustomobject]@{
        Error = $null; ClientId = "$cid"; Host = $ph; Port = [int]$port; Token = $token; HttpsPort = [int]$pc.https_proxy_port
        Tag = ''; Source = ''; ProviderId = ''; Ip = ''; Probe = ''; Isp = ''; Geo = ''; Fraud = ''; Flags = ''; PassTime = $null
    }
}

function Remove-UrProxy([string]$ClientId) {
    try {
        $r = Invoke-Ur POST '/network/remove-client' @{ client_id = $ClientId } $ApiKey
        if ($r.error) { Say "删除 $ClientId 失败：$($r.error.message)" Yellow; return $false }
        return $true
    }
    catch { Say "删除 $ClientId 失败：$_" Yellow; return $false }
}

function Get-UrProxies {
    $r = Invoke-Ur GET '/network/proxies' $null $ApiKey
    return @($r.clients | Where-Object { $_ -and $_.proxy_client })
}

function Show-UrProxies($List) {
    $i = 0
    foreach ($c in $List) {
        $i++
        $pc = $c.proxy_client
        Write-Host ("  {0}. {1}:{2}  建于 {3}  client_id={4}" -f $i, $pc.proxy_host, $pc.http_proxy_port, $c.create_time, $c.client_id)
    }
}

# 账号里已有的代理会占槽位：列出来，问要不要删
function Resolve-ExistingProxies {
    try { $exist = Get-UrProxies } catch { Say "读取已有代理失败（不影响继续）：$_" Yellow; return 0 }
    if ($exist.Count -eq 0) { return 0 }
    Say "账号里已有 $($exist.Count) 个代理占着槽位：" Yellow
    Show-UrProxies $exist
    $ans = (Read-Host '删掉这些旧代理腾出槽位？已合格、还在用的别删（y = 全删 / 回车 = 不删）').Trim()
    if ($ans -ne 'y') { return $exist.Count }
    $left = 0
    foreach ($c in $exist) {
        if (Remove-UrProxy "$($c.client_id)") { Say "已删除 $($c.client_id)" Green } else { $left++ }
    }
    return $left
}

function Get-ExitIp($P) {
    $ErrorActionPreference = 'Continue'
    $ct = [math]::Max(3, [int]($ProbeTimeout * 0.6))
    $a = @('-s', '-m', "$ProbeTimeout", '--connect-timeout', "$ct", '--proxy', "http://$($P.Host):$($P.Port)", '--proxy-user', "$($P.Token):")
    if ($LocalProxy) { $a += @('--preproxy', "socks5h://$LocalProxy") }
    $a += 'https://api.ipify.org'
    $out = (& curl.exe @a 2>$null | Out-String).Trim()
    if ($out -match '^\d{1,3}(\.\d{1,3}){3}$') { return $out }
    return ''
}

# 连测 n 次；有失败就补测 2 次；全部成功且 IP 唯一才算 stable
function Test-Stable($P, [int]$N = 3) {
    $ips = New-Object System.Collections.ArrayList
    for ($i = 0; $i -lt $N; $i++) {
        [void]$ips.Add((Get-ExitIp $P))
        if ($i -lt $N - 1) { Start-Sleep -Seconds 3 }
    }
    $ok = @($ips | Where-Object { $_ })
    if ($ok.Count -ge 1 -and $ok.Count -lt $N) {
        for ($i = 0; $i -lt 2; $i++) { Start-Sleep -Seconds 3; [void]$ips.Add((Get-ExitIp $P)) }
        $ok = @($ips | Where-Object { $_ })
    }
    $uniq = @($ok | Sort-Object -Unique)
    $all = ($ips | ForEach-Object { if ($_) { $_ } else { '失败' } }) -join ','
    $v = 'stable'
    if ($ok.Count -eq 0) { $v = 'dead' }
    elseif ($uniq.Count -gt 1) { $v = 'rotating' }
    elseif ($ok.Count -lt 3) { $v = 'flaky' }
    $ip = ''
    if ($uniq.Count -ge 1) { $ip = $uniq[0] }
    return [pscustomobject]@{ Verdict = $v; Ip = $ip; All = $all }
}

function Get-IpInfo([string]$Ip) {
    $p = @{ Uri = "http://ip-api.com/json/${Ip}?fields=status,message,country,countryCode,regionName,city,isp,org,as,hosting,proxy,mobile"; TimeoutSec = 20; UseBasicParsing = $true }
    if ($LocalProxy) { $p.Proxy = "http://$LocalProxy" }
    try { return Invoke-RestMethod @p } catch { return $null }
}

function Get-Scamalytics([string]$Ip) {
    $ErrorActionPreference = 'Continue'
    $a = @('-s', '-L', '-m', '25', '-A', $UA)
    if ($LocalProxy) { $a += @('-x', "http://$LocalProxy") }
    $html = (& curl.exe @a "https://scamalytics.com/ip/$Ip" 2>$null | Out-String)
    $score = $null
    if ($html -match 'Fraud Score:\s*(\d+)') { $score = [int]$Matches[1] }
    elseif ($html -match '"score"\s*:\s*"?(\d+)') { $score = [int]$Matches[1] }
    $yes = @([regex]::Matches($html, '<th>([^<]+)</th>\s*<td><div class="risk yes">') | ForEach-Object { $_.Groups[1].Value.Trim() })
    return [pscustomobject]@{ Score = $score; YesFlags = $yes }
}

# 一条代理的完整初筛，返回 Pass/Reason，并把结果写回 $P
function Test-Candidate($P) {
    # 1) 首测只给一次机会，$ProbeTimeout 秒内没出 IP 就判死，不浪费时间
    $first = Get-ExitIp $P
    if (-not $first) { $P.Probe = '失败'; return @{ Pass = $false; Reason = "死节点（${ProbeTimeout}s 无响应）" } }
    $P.Ip = $first; $P.Probe = $first
    $ip = $first
    if ($KnownDcIps -contains $ip) { return @{ Pass = $false; Reason = '脸熟机房 IP' } }

    # 2) 先查运营商（1 秒内出结果），机房/非目标运营商当场淘汰
    $info = Get-IpInfo $ip
    if (-not $info -or $info.status -ne 'success') { return @{ Pass = $false; Reason = 'ip-api 查询失败' } }
    $P.Isp = "$($info.isp) | $($info.org) | $($info.as)"
    $P.Geo = "$($info.countryCode) $($info.regionName) $($info.city)"
    if ($info.hosting) { return @{ Pass = $false; Reason = "机房 hosting=true（$($info.isp)）" } }
    if ($P.Isp -match $DcPattern) { return @{ Pass = $false; Reason = "机房运营商（$($info.isp)）" } }
    if ($script:TargetCC -and $info.countryCode -ne $script:TargetCC) {
        return @{ Pass = $false; Reason = "国家不符（$($info.countryCode)）" }
    }
    if ($IspFilter -and $P.Isp -notmatch $IspFilter) { return @{ Pass = $false; Reason = "不在指定运营商（$($info.isp)）" } }

    # 3) 运营商过关了才补测 2 次确认出口不轮换
    Say "  $ip | $($info.isp) | $($P.Geo)，运营商过关，补测稳定性..." DarkCyan
    $ips = New-Object System.Collections.ArrayList
    [void]$ips.Add($first)
    for ($i = 0; $i -lt 2; $i++) { Start-Sleep -Seconds 2; [void]$ips.Add((Get-ExitIp $P)) }
    if (@($ips | Where-Object { -not $_ }).Count -gt 0) {
        for ($i = 0; $i -lt 2; $i++) { Start-Sleep -Seconds 2; [void]$ips.Add((Get-ExitIp $P)) }
    }
    $ok = @($ips | Where-Object { $_ })
    $P.Probe = ($ips | ForEach-Object { if ($_) { $_ } else { '失败' } }) -join ','
    if (@($ok | Sort-Object -Unique).Count -gt 1) { return @{ Pass = $false; Reason = '出口在轮换' } }
    if ($ok.Count -lt 3) { return @{ Pass = $false; Reason = '出口不稳定（失败太多）' } }

    # 4) 最后查干净度
    if (-not $NoScamalytics) {
        $sc = Get-Scamalytics $ip
        $P.Flags = ($sc.YesFlags -join ',')
        if ($null -ne $sc.Score) {
            $P.Fraud = $sc.Score
            if ($sc.Score -gt $MaxFraud) { return @{ Pass = $false; Reason = "欺诈分 $($sc.Score) > $MaxFraud" } }
        }
        else { $P.Fraud = '查询失败(需手动查)' }
        $bl = @($sc.YesFlags | Where-Object { $_ -match $BlacklistNames })
        if ($bl.Count -gt 0) { return @{ Pass = $false; Reason = "上了黑名单（$($bl -join ',')）" } }
    }
    return @{ Pass = $true; Reason = '' }
}

function Write-Ledger($P, [string]$Verdict, [string]$Reason) {
    try {
        [pscustomobject][ordered]@{
            时间 = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'); 编号 = $P.Tag; 来源 = $P.Source
            client_id = $P.ClientId; 端点 = "$($P.Host):$($P.Port)"; 出口IP = $P.Ip; 测试结果 = $P.Probe
            运营商 = $P.Isp; 位置 = $P.Geo; 欺诈分 = $P.Fraud; Scamalytics标记Yes = $P.Flags
            结论 = $Verdict; 原因 = $Reason
        } | Export-Csv -Path $LedgerFile -Append -NoTypeInformation -Encoding UTF8
    }
    catch { Say "写账本失败：$_" Yellow }
}

function Save-Winners($List) {
    $yaml = New-Object System.Text.StringBuilder
    [void]$yaml.AppendLine('mixed-port: 7890')
    [void]$yaml.AppendLine('mode: rule')
    [void]$yaml.AppendLine('proxies:')
    foreach ($w in $List) {
        [void]$yaml.AppendLine("  - name: `"$($w.Tag)`"")
        [void]$yaml.AppendLine('    type: http')
        [void]$yaml.AppendLine("    server: $($w.Host)")
        [void]$yaml.AppendLine("    port: $($w.Port)")
        [void]$yaml.AppendLine("    username: `"$($w.Token)`"")
        [void]$yaml.AppendLine('    password: "x"')
        [void]$yaml.AppendLine('    tls: false')
    }
    [void]$yaml.AppendLine('proxy-groups:')
    [void]$yaml.AppendLine('  - name: "UR-家宽"')
    [void]$yaml.AppendLine('    type: select')
    [void]$yaml.AppendLine('    proxies:')
    foreach ($w in $List) { [void]$yaml.AppendLine("      - `"$($w.Tag)`"") }
    [void]$yaml.AppendLine('rules:')
    [void]$yaml.AppendLine('  - MATCH,UR-家宽')
    $enc = New-Object System.Text.UTF8Encoding $false
    [IO.File]::WriteAllText((Join-Path $OutDir "UR_FlClash_$($script:RunId).yaml"), $yaml.ToString(), $enc)

    $lines = $List | ForEach-Object { "http://$($_.Token)@$($_.Host):$($_.Port)#$($_.Tag)" }
    [IO.File]::WriteAllText((Join-Path $OutDir "UR_v2rayN_$($script:RunId).txt"), (($lines -join "`r`n") + "`r`n"), $enc)

    $yamlName = "UR_FlClash_$($script:RunId).yaml"
    $v2Name = "UR_v2rayN_$($script:RunId).txt"
    $detail = $List | ForEach-Object { Format-WinnerDoc $_ $yamlName $v2Name }
    [IO.File]::WriteAllText((Join-Path $OutDir "UR_合格_$($script:RunId).txt"), (($detail -join "`r`n`r`n") -replace "(?<!`r)`n", "`r`n"), $enc)
}

# 合格明细：成色 + 各种格式的地址 + 各客户端导入方法 + 维护说明
function Format-WinnerDoc($w, [string]$YamlName, [string]$V2Name) {
    $h = $w.Host; $pt = $w.Port; $tk = $w.Token; $nm = $w.Tag; $ip = $w.Ip
    $now = (Get-Date).ToString('yyyy-MM-dd HH:mm')
    $httpsLine = ''
    if ($w.HttpsPort) { $httpsLine = "`r`nhttps://用户名:密码@地址:HTTPS端口（TLS 加密连到代理，端口 $($w.HttpsPort)，软件支持 HTTPS 代理时可选）`r`nhttps://${tk}:x@${h}:$($w.HttpsPort)" }

    $doc = @"
================================================================
  $nm    $ip    生成于 $now
================================================================

【一、成色】
出口 IP     : $ip    $($w.Geo)
运营商      : $($w.Isp)
欺诈分      : $($w.Fraud)    Scamalytics 标记 Yes: $($w.Flags)
人工复核    : https://scamalytics.com/ip/$ip
              https://ping0.cc/ip/$ip

【二、基本参数】所有客户端都是这几样
类型        : HTTP（明文端口，不要开 TLS）
服务器      : $h
端口        : $pt
用户名      : $tk
密码        : x（代理不校验密码，留空也行；有的软件不许空就填 x）

【三、各种格式的地址】软件要求什么格式，就复制那个格式下面的一整行
（协议都选 HTTP；密码这里统一填 x）

地址:端口:用户名:密码
${h}:${pt}:${tk}:x

用户名:密码@地址:端口
${tk}:x@${h}:${pt}

地址:端口（用户名、密码分开填的软件用这个）
${h}:${pt}

http://用户名:密码@地址:端口
http://${tk}:x@${h}:${pt}

http://用户名@地址:端口#名称（v2rayN / v2rayNG 从剪贴板导入）
http://${tk}@${h}:${pt}#$nm
$httpsLine

---- 客户端配置行 ----

Surge（加到 [Proxy] 段）
$nm = http, $h, $pt, $tk, x

Loon（加到 [Proxy] 段）
$nm = http,$h,$pt,$tk,"x"

Quantumult X（加到 [server_local] 段）
http=${h}:${pt}, username=$tk, password=x, tag=$nm

Clash / Mihomo（加到 proxies: 下面）
  - {name: "$nm", type: http, server: $h, port: $pt, username: "$tk", password: "x", tls: false}

sing-box（加到 outbounds 里）
{"type": "http", "tag": "$nm", "server": "$h", "server_port": $pt, "username": "$tk", "password": "x"}

Xray（VPS 中继，加到 outbounds 里）
{"tag": "$nm", "protocol": "http", "settings": {"servers": [{"address": "$h", "port": $pt, "users": [{"user": "$tk", "pass": "x"}]}]}}

命令行测试（返回 $ip 就是通的）
curl.exe -s --proxy http://${h}:${pt} --proxy-user "${tk}:x" https://api.ipify.org

【四、各客户端怎么导入】
▸ FlClash / Clash Verge Rev / Mihomo Party（电脑、安卓）
  1. 配置 → 添加/导入 → 本地文件，选同目录的 $YamlName
  2. 选中这个配置，代理组 "UR-家宽" 里选 $nm
  3. 打开系统代理（或 TUN）
  已有自己的订阅：把上面"Clash/Mihomo"那一行加到你配置的 proxies: 下面，再在策略组里引用 $nm
  注意：tls 必须是 false，写成 true 会直接连不上

▸ v2rayN（Windows）
  复制"v2rayN 链接"那一行（或打开同目录 $V2Name）→ 服务器 → 从剪贴板导入批量URL → 选中 → 系统代理选"自动配置系统代理"
  不认这种链接：服务器 → 添加[HTTP]服务器，照【二】手动填

▸ v2rayNG（安卓）
  复制"v2rayN 链接"那一行 → 右上角 + → 从剪贴板导入 → 选中 → 点右下角连接
  不认就右上角 + → 手动输入[HTTP]，照【二】填

▸ Shadowrocket 小火箭（iPhone）
  右上角 + → 类型选 HTTP → 地址、端口、用户、密码照【二】填 → 完成 → 选中它，打开连接开关

▸ Surge / Loon / Quantumult X（iPhone、Mac）
  把【三】里对应那一行加到配置的 [Proxy]（Surge/Loon）或 [server_local]（Quantumult X）段，再在策略组里选它

▸ sing-box / NekoBox / Hiddify
  手动添加 HTTP 节点照【二】填；或者把"sing-box"那段 JSON 加进 outbounds

▸ 面板 / 机场后台
  协议选 HTTP，看它要求哪种格式（多数是 地址:端口:用户名:密码），从【三】复制对应那一行

▸ 指纹浏览器（AdsPower / 比特浏览器 / Hubstudio 等，适合注册账号）
  新建环境 → 代理类型选 HTTP → 有"粘贴识别"的直接粘 地址:端口:用户名:密码 那一行；
  分开填的就照【二】填 → 点"检查代理"，显示 $ip 即可

▸ 只让一个浏览器走它（推荐专门用来注册）
  Firefox → 设置 → 网络设置 → 手动配置代理 → HTTP 代理填服务器 $h、端口 $pt
  → 勾"也将此代理用于 HTTPS" → 打开网页弹登录框：用户名填 token（就是【二】的用户名），密码填 x

▸ VPS 中继（Xray）
  把"Xray"那段加进 outbounds，再加一条 routing 规则，把某个入站的流量指向 outboundTag "$nm"

【五、连上之后检查】
  https://api.ipify.org      显示 $ip 就对了
  https://browserleaks.com/ip  看 WebRTC 有没有漏出你的真实 IP（漏了就装防泄漏插件或改用 TUN）
  浏览器语言、时区最好和 IP 所在地对上

【六、维护】
来源        : $($w.Source)
提供商ID    : $($w.ProviderId)
client_id   : $($w.ClientId)
  - 别删这个代理。ur.io 代理页里它显示为 "resident proxy"，右边的 × 就是删除
  - 30 天不用会被服务端永久作废：每月至少跑一次菜单 6（检查出口）
  - 出口变了 / 代理没了：菜单 5 删掉坏的 → 菜单 7 填上面的提供商ID 重钉；重钉后 token 会变，各客户端要换新配置
  - IP 不是你独占的：同一户家宽别的 UR 用户也可能在用，重要操作前先看一眼欺诈分
  - 只用来注册、登录、过验证：约 3 Mbps，账号每天 30GB
  - token 就是钥匙：别发群、别截图外传
"@
    return $doc
}

# ---- 提供商缓存：固定模式下出口跟着提供商走，测过的结论下次直接用
function Get-ProviderCache {
    $map = @{}
    if (-not (Test-Path $ProviderCacheFile)) { return $map }
    try {
        foreach ($row in (Import-Csv $ProviderCacheFile -Encoding UTF8)) { $map[$row.provider_id] = $row }  # 后写的覆盖先写的
    }
    catch { Say "读提供商缓存失败（忽略）：$_" Yellow }
    return $map
}

function Test-SkipByCache($Row) {
    if (-not $Row) { return $false }
    $age = ((Get-Date) - [datetime]$Row.time).TotalHours
    switch ($Row.kind) {
        'bad' { return $age -lt 24 * 7 }                       # 机房/高欺诈/黑名单/国家不符：7 天内不再试
        'isp' { return ($age -lt 24 * 7) -and $IspFilter -and ($Row.isp -notmatch $IspFilter) }  # 运营商不符：按本次的运营商要求判断
        'dead' { return $age -lt 6 }                           # 死节点：6 小时内不再试
        'unstable' { return $age -lt 24 }                      # 轮换/不稳：24 小时内不再试
    }
    return $false
}

function Write-ProviderCache($P, [string]$Kind, [string]$Reason) {
    if (-not $P.ProviderId) { return }
    try {
        [pscustomobject][ordered]@{
            provider_id = $P.ProviderId; time = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'); kind = $Kind
            ip = $P.Ip; isp = $P.Isp; reason = $Reason
        } | Export-Csv -Path $ProviderCacheFile -Append -NoTypeInformation -Encoding UTF8
    }
    catch {}
}

function Get-FailKind([string]$Reason) {
    if ($Reason -match '死节点') { return 'dead' }
    if ($Reason -match '轮换|不稳定|复测') { return 'unstable' }
    if ($Reason -match '不在指定运营商') { return 'isp' }
    if ($Reason -match 'ip-api') { return 'unknown' }
    return 'bad'
}

function Get-Providers([string]$LocId) {
    $all = New-Object System.Collections.ArrayList
    $seen = @{}
    for ($round = 0; $round -lt 10 -and $all.Count -lt $MaxProviders; $round++) {
        $body = @{ specs = @(@{ location_id = $LocId }); count = 200; exclude_client_ids = @($seen.Keys) }
        $r = Invoke-Ur POST '/network/find-providers2' $body $ApiKey
        if ($r.error) { throw "find-providers2 被拒：$($r.error.message)" }
        $batch = @($r.providers | Where-Object { $_ -and -not $seen.ContainsKey("$($_.client_id)") })
        if ($batch.Count -eq 0) { break }
        foreach ($b in $batch) { $seen["$($b.client_id)"] = 1; [void]$all.Add($b) }
        Say "已枚举 $($all.Count) 个提供商"
    }
    $list = @($all)

    # 预判 1：服务端外部探测时被网站拒过的（reputation_failed_names 非空），说明出口 IP 已被拉黑，直接跳过
    $repBad = @($list | Where-Object { $_.reputation_failed_names })
    if ($repBad.Count -gt 0) {
        $list = @($list | Where-Object { -not $_.reputation_failed_names })
        Say "预判：$($repBad.Count) 个提供商被网站拒过（信誉差），跳过" DarkYellow
    }
    # 预判 2：以前测过的提供商，按缓存结论跳过
    $cache = Get-ProviderCache
    if ($cache.Count -gt 0) {
        $before = $list.Count
        $list = @($list | Where-Object { -not (Test-SkipByCache $cache["$($_.client_id)"]) })
        Say "预判：$($before - $list.Count) 个提供商以前测过不合格（机房/非目标运营商/刚死过），跳过" DarkYellow

        # 缓存里同一批次 24 小时内坏过 2 个以上、没成过的：整批跳过
        $cBad = @{}; $cOk = @{}
        foreach ($row in $cache.Values) {
            if (((Get-Date) - [datetime]$row.time).TotalHours -gt 24) { continue }
            $k = Get-BatchKey $row.provider_id
            if ($row.kind -in @('dead', 'bad')) { $cBad[$k] = 1 + [int]$cBad[$k] }
            elseif ($row.kind -eq 'ok') { $cOk[$k] = 1 }
        }
        $before = $list.Count
        $list = @($list | Where-Object { $k = Get-BatchKey $_.client_id; -not ([int]$cBad[$k] -ge 2 -and -not $cOk[$k]) })
        if ($before -ne $list.Count) { Say "预判：$($before - $list.Count) 个提供商所在批次以前成片死/机房，整批跳过" DarkYellow }
    }

    if ($ProviderFilter) {
        $list = @($list | Where-Object { "$($_.location.city) $($_.location.region)" -match $ProviderFilter })
        Say "按 -ProviderFilter '$ProviderFilter' 过滤后剩 $($list.Count) 个"
    }
    # 指定了运营商时，把它覆盖的州排前面（别的州基本抽不到这家）
    $pref = $PreferRegion
    if (-not $pref -and $IspFilter) {
        # 美国主要家宽的覆盖州（大致范围）；-IspFilter 里写了谁就取谁的并集
        $footprints = [ordered]@{
            'AT&?T'             = 'Alabama|Arkansas|California|Florida|Georgia|Illinois|Indiana|Kansas|Kentucky|Louisiana|Michigan|Mississippi|Missouri|Nevada|North Carolina|Ohio|Oklahoma|South Carolina|Tennessee|Texas|Wisconsin'
            'Comcast|Xfinity'   = 'Pennsylvania|New Jersey|Delaware|Maryland|Virginia|District of Columbia|Massachusetts|Connecticut|New Hampshire|Vermont|Illinois|Indiana|Michigan|Minnesota|Colorado|Utah|Washington|Oregon|California|Florida|Georgia|Tennessee|Texas|New Mexico|Arizona'
            'Spectrum|Charter'  = 'New York|Ohio|Kentucky|North Carolina|South Carolina|Wisconsin|Missouri|Texas|California|Florida|Hawaii|Maine|Nebraska|Alabama|Louisiana|Tennessee|Michigan|Minnesota|Massachusetts'
            'Verizon'           = 'New York|New Jersey|Pennsylvania|Massachusetts|Maryland|Virginia|District of Columbia|Rhode Island|Delaware'
            'Cox'               = 'Arizona|California|Nevada|Louisiana|Oklahoma|Kansas|Virginia|Georgia|Florida|Rhode Island|Ohio|Arkansas|Idaho|Connecticut|Nebraska|Iowa'
        }
        $parts = @()
        foreach ($k in $footprints.Keys) {
            if ($IspFilter -match $k) { $parts += $footprints[$k] }
        }
        if ($parts.Count -gt 0) { $pref = (($parts -join '|') -split '\|' | Sort-Object -Unique) -join '|' }
    }
    if ($pref) {
        $n = @($list | Where-Object { "$($_.location.region)" -match $pref }).Count
        Say "优先试覆盖区内的提供商：$n 个（其余排后面）" Cyan
    }
    # 预判 3：ID 连号扎堆（同一批批量上线）的排到最后
    $batchSize = @{}
    foreach ($x in $list) { $k = Get-BatchKey $x.client_id; $batchSize[$k] = 1 + [int]$batchSize[$k] }
    $farm = @($list | Where-Object { $batchSize[(Get-BatchKey $_.client_id)] -ge 6 })
    if ($farm.Count -gt 0) {
        $groups = @($farm | ForEach-Object { Get-BatchKey $_.client_id } | Sort-Object -Unique).Count
        Say "预判：$($farm.Count) 个提供商 ID 连号扎堆（$groups 批，疑似批量挂机），排到最后" DarkYellow
    }
    return @($list | Sort-Object @{ Expression = { if ($batchSize[(Get-BatchKey $_.client_id)] -ge 6) { 1 } else { 0 } }; Ascending = $true },
        @{ Expression = { if ($pref -and "$($_.location.region)" -match $pref) { 0 } else { 1 } }; Ascending = $true },
        @{ Expression = { [int]$_.tier }; Ascending = $true },
        @{ Expression = { [double]$_.estimated_bytes_per_second }; Descending = $true })
}

# ---------------------------------------------------------------- 各模式

function Invoke-Setup {
    Write-Host ''
    Write-Host '第 1 步：浏览器会打开设置页，请先登录，然后点「生成授权码」（auth code，5 分钟内有效）' -ForegroundColor Cyan
    try { Start-Process 'https://ur.io/app/account/settings' } catch {}
    $code = (Read-Host '第 2 步：把授权码粘贴到这里，回车').Trim()
    if (-not $code) { throw '没输入授权码' }
    $r = Invoke-Ur POST '/auth/code-login' @{ auth_code = $code }
    if (-not $r.by_jwt) { throw "授权码换 JWT 失败（多半是过期或抄错，重新生成再试）：$($r | ConvertTo-Json -Depth 5 -Compress)" }
    $k = Invoke-Ur POST '/account/api-key' @{ name = "ur-gacha-$(Get-Date -Format 'MMdd')" } $r.by_jwt
    if (-not $k.api_key) { throw "换 API Key 失败：$($k | ConvertTo-Json -Depth 5 -Compress)" }
    New-Item -ItemType Directory -Force -Path $KeyDir | Out-Null
    [IO.File]::WriteAllText($KeyFile, $k.api_key, (New-Object System.Text.UTF8Encoding $false))
    Say "API Key 已保存到 $KeyFile —— 等于账号操作权，别发给任何人" Green
}

# 测账号里每个代理当前的出口（顺便算一次使用，刷新 30 天闲置计时）
function Invoke-Check {
    $exist = Get-UrProxies
    if ($exist.Count -eq 0) { Say '账号里没有代理（可能被删了，或闲置 30 天作废了）。有提供商ID 就用菜单 7 重钉' Yellow; return }
    $i = 0
    foreach ($c in $exist) {
        $i++
        $pc = $c.proxy_client
        $ph = $pc.proxy_host; $port = $pc.http_proxy_port
        if ($pc.http_proxy_url) { $u = [Uri]$pc.http_proxy_url; $ph = $u.Host; $port = $u.Port }
        $P = [pscustomobject]@{ Host = $ph; Port = $port; Token = $pc.auth_token }
        Say "[$i] $($ph):$port  client_id=$($c.client_id)  测出口中..."
        $ip = Get-ExitIp $P
        if (-not $ip) { $ip = Get-ExitIp $P }
        if (-not $ip) { Say "[$i] 没响应：提供商可能掉线了，等一会再测；长期不通就删掉、用菜单 7 重钉" Red; continue }
        $info = Get-IpInfo $ip
        $color = if ($info -and -not $info.hosting) { 'Green' } else { 'Yellow' }
        Say "[$i] 出口 $ip | $($info.isp) | $($info.countryCode) $($info.regionName) $($info.city) | hosting=$($info.hosting)" $color
        Say "    对一下 UR_合格_*.txt 里记的 IP，不一样就说明提供商换 IP 或掉线了" DarkGray
    }
}

# 按提供商ID 重新钉一个代理（原来那个代理被删/作废，或出口变了时用）
function Invoke-Repin([string]$ProviderId) {
    $script:RunId = 'repin_' + (Get-Date -Format 'yyyyMMdd_HHmmss')
    $script:TargetCC = ''
    $p = New-UrProxy @{ client_id = $ProviderId.Trim() }
    if ($p.Error) {
        Say "建代理被拒：$($p.Error.message)" Red
        Say '槽位满了就先用菜单 5 删掉旧的（坏掉的那个）再重钉' Yellow
        return
    }
    $p.Tag = 'UR-repin'; $p.ProviderId = $ProviderId.Trim(); $p.Source = "重钉 provider=$($p.ProviderId)"
    Say "已建 $($p.Host):$($p.Port)，测出口中..."
    $r = Test-Candidate $p
    if ($r.Pass) {
        Write-Ledger $p '★重钉' ''
        Write-ProviderCache $p 'ok' '重钉合格'
        Save-Winners @($p)
        Say "重钉成功：$($p.Ip) | $($p.Isp) | 欺诈分 $($p.Fraud)" Green
        Say "新的配置文件：UR_FlClash_$($script:RunId).yaml / UR_v2rayN_$($script:RunId).txt（旧配置作废，换成这个）" Green
    }
    else {
        Remove-UrProxy $p.ClientId | Out-Null
        Write-Ledger $p '删' "重钉失败：$($r.Reason)"
        Say "重钉失败：$($r.Reason)  [$($p.Ip)]。这户人家可能掉线或换了 IP，过几个小时再试，或者重新抽" Red
    }
}

function Invoke-ListLocations {
    $locs = Get-Locations | Sort-Object { [int]$_.provider_count } -Descending
    $locs | Select-Object @{ n = '代码'; e = { $_.country_code.ToUpper() } }, @{ n = '国家'; e = { $_.name } },
    @{ n = '提供商数'; e = { $_.provider_count } }, @{ n = 'location_id'; e = { $_.location_id } } | Format-Table -AutoSize | Out-Host
}

function Invoke-Gacha {
    if ($RecheckSeconds -ge 0) { $script:RecheckSec = $RecheckSeconds }
    elseif ($RecheckMinutes -ge 0) { $script:RecheckSec = [int]($RecheckMinutes * 60) }
    elseif ($Mode -eq 'pin') { $script:RecheckSec = 30 }
    else { $script:RecheckSec = 600 }

    $occupied = Resolve-ExistingProxies
    if ($occupied -gt 0) {
        $script:Slots = $Slots - $occupied
        Say "保留 $occupied 个旧代理，本轮可用槽位按 $($script:Slots) 算" Yellow
        if ($script:Slots -le 0) { throw '没有空槽位了，先删掉旧代理（菜单 5）再抽' }
    }
    if ($Want -gt $Slots) { $script:Want = $Slots; Say "合格数量不能超过槽位数，已改为 $Slots" Yellow }

    # 解析国家
    $locs = Get-Locations
    if ($LocationId) {
        $loc = $locs | Where-Object { $_.location_id -eq $LocationId } | Select-Object -First 1
        $script:LocId = $LocationId
    }
    else {
        $loc = $locs | Where-Object { $_.country_code -eq $Country.ToLower() } | Select-Object -First 1
        if (-not $loc) { throw "找不到国家代码 $Country，先用 -ListLocations 看看有哪些" }
        $script:LocId = $loc.location_id
    }
    $script:TargetCC = ''
    if ($loc) {
        $script:TargetCC = $loc.country_code.ToUpper()
        Say "目标：$($loc.name)（$($script:TargetCC)），池子 $($loc.provider_count) 个提供商，模式：$(if ($Mode -eq 'pin') { '固定运营商' } else { '平抽' })$(if ($IspFilter) { "，运营商：$IspFilter" })" Cyan
    }

    $queue = $null
    if ($Mode -eq 'pin') {
        $provs = Get-Providers $script:LocId
        if ($provs.Count -eq 0) { throw '一个提供商都没枚举到' }
        $queue = New-Object System.Collections.Queue
        foreach ($p in $provs) { $queue.Enqueue($p) }
        Say "固定运营商候选 $($queue.Count) 个，按 覆盖州优先 > tier 小 > 带宽大 的顺序逐个试" Cyan
    }

    $script:RunId = Get-Date -Format 'yyyyMMdd_HHmmss'
    $winners = New-Object System.Collections.ArrayList
    $pending = New-Object System.Collections.ArrayList
    $current = $null
    $retry = $null
    $draws = 0; $rejects = 0
    $batchBad = @{}; $batchOk = @{}; $batchSkipped = @{}
    $cc = if ($script:TargetCC) { $script:TargetCC } else { 'UR' }

    try {
        while ($winners.Count -lt $Want) {
            # 1) 到点的候选做复测
            foreach ($c in @($pending)) {
                if (((Get-Date) - $c.PassTime).TotalSeconds -lt $script:RecheckSec) { continue }
                Say "[$($c.Tag)] 复测中（初筛时出口 $($c.Ip)）..."
                $s = Test-Stable $c 3
                [void]$pending.Remove($c)
                if ($s.Verdict -eq 'stable' -and $s.Ip -eq $c.Ip) {
                    [void]$winners.Add($c)
                    Write-Ledger $c '★合格' ''
                    Write-ProviderCache $c 'ok' '合格'
                    Save-Winners $winners
                    Say "[$($c.Tag)] ★合格  $($c.Ip)  $($c.Isp)  欺诈分 $($c.Fraud)" Green
                    if ($winners.Count -ge $Want) { break }
                }
                else {
                    $reason = "复测变了：$($s.All)"
                    Remove-UrProxy $c.ClientId | Out-Null
                    Write-Ledger $c '删' $reason
                    Write-ProviderCache $c 'unstable' $reason
                    Say "[$($c.Tag)] 复测失败，已删（$reason）" DarkYellow
                }
            }
            if ($winners.Count -ge $Want) { break }

            # 2) 还能不能继续抽
            $hasSource = ($Mode -eq 'random') -or ($null -ne $retry) -or ($queue.Count -gt 0)
            if ($draws -ge $MaxDraws -or -not $hasSource) {
                if ($pending.Count -eq 0) { break }
                Say "不再新抽，等待 $($pending.Count) 个候选复测..."
                Start-Sleep -Seconds 30; continue
            }
            if (($Slots - $winners.Count - $pending.Count) -le 0) {
                $next = ($pending | ForEach-Object { $_.PassTime.AddSeconds($script:RecheckSec) } | Sort-Object | Select-Object -First 1)
                if ($next) {
                    $left = [int][math]::Ceiling(($next - (Get-Date)).TotalSeconds)
                    if ($left -gt 0) {
                        Say ("槽位已满，还没到复测时间：{0} 分 {1} 秒后（{2}）复测，这期间不用管" -f [int][math]::Floor($left / 60), ($left % 60), $next.ToString('HH:mm:ss')) DarkGray
                        Start-Sleep -Seconds ([math]::Min(60, [math]::Max(1, $left))); continue
                    }
                    continue
                }
                Say "槽位已满（候选 $($pending.Count) / 合格 $($winners.Count)），等待..." DarkGray
                Start-Sleep -Seconds 30; continue
            }

            # 3) 抽一个
            $source = ''
            if ($Mode -eq 'random') { $connect = @{ location_id = $script:LocId }; $source = '平抽' }
            else {
                if ($retry) { $prov = $retry; $retry = $null }
                else {
                    # 同一批次已经坏了 2 个、一个没成的，剩下的整批跳过
                    $prov = $null
                    while ($queue.Count -gt 0) {
                        $cand = $queue.Dequeue()
                        $bk = Get-BatchKey $cand.client_id
                        if ([int]$batchBad[$bk] -ge 2 -and [int]$batchOk[$bk] -eq 0) {
                            if (-not $batchSkipped[$bk]) { Say "批次 $bk-… 已坏 $($batchBad[$bk]) 个，同批剩下的全部跳过" DarkYellow; $batchSkipped[$bk] = $true }
                            continue
                        }
                        $prov = $cand; break
                    }
                    if (-not $prov) { continue }
                }
                $connect = @{ client_id = "$($prov.client_id)" }
                $mbps = [math]::Round([double]$prov.estimated_bytes_per_second * 8 / 1e6, 1)
                $source = "固定 $($prov.location.region) $($prov.location.city) tier$($prov.tier) ~${mbps}Mbps provider=$($prov.client_id)"
            }

            Wait-CreateQuota
            try { $p = New-UrProxy $connect }
            catch { Say "建代理出错：$_" Red; if ($Mode -eq 'pin') { $retry = $prov }; Start-Sleep -Seconds 5; continue }

            if ($p.Error) {
                if ($Mode -eq 'pin') { $retry = $prov }
                # 形如 "Your plan allows 5 new proxies a minute"：频率限制，按真实数字控速，不算被拒
                if ("$($p.Error.message)" -match 'allows (\d+) new prox\w* a minute') {
                    $script:CreatePerMin = [int]$Matches[1]
                    Say "撞到频率限制（每分钟 $($script:CreatePerMin) 个），等这一分钟过去..." DarkGray
                    $script:CreateTimes.Clear()
                    for ($i = 0; $i -lt $script:CreatePerMin; $i++) { [void]$script:CreateTimes.Add((Get-Date)) }
                    continue
                }
                $rejects++
                Say "建代理被拒：$($p.Error.message)" Yellow
                # 形如 "Your plan's limit of 1 active proxy is reached"：按真实上限收紧槽位
                if ("$($p.Error.message)" -match 'limit of (\d+) active prox') {
                    $cap = [int]$Matches[1]
                    $ours = $winners.Count + $pending.Count
                    if ($cap -lt $script:Slots) {
                        $script:Slots = $cap
                        Say "套餐实际上限是 $cap 个代理，槽位已改为 $cap" Yellow
                        if ($Want -gt $cap) { $script:Want = [math]::Max(1, $cap) }
                    }
                    if ($ours -eq 0) {
                        Say '槽位被账号里别的代理占满了。重新运行脚本会列出它们并问你要不要删，或者用菜单 5 / https://ur.io/app/proxies 手动删。' Red
                        break
                    }
                    if ($ours -ge $cap) { $script:Slots = $ours; Start-Sleep -Seconds 30; continue }
                }
                if ($pending.Count -gt 0) { Start-Sleep -Seconds 30; continue }
                if ($rejects -ge 6) {
                    Say '连续被拒 6 次。可能是账号里已有别的代理占着槽位（去控制台删掉，或用 -Slots 调小），也可能是创建频率限制，过一会再跑。' Red
                    break
                }
                Say '可能触发了创建频率限制，等 60 秒再试...' Yellow
                Start-Sleep -Seconds 60; continue
            }
            [void]$script:CreateTimes.Add((Get-Date))
            $rejects = 0
            $draws++
            $p.Tag = "$cc-$draws"; $p.Source = $source
            $bk = ''
            if ($Mode -eq 'pin') { $p.ProviderId = "$($prov.client_id)"; $bk = Get-BatchKey $prov.client_id }
            $current = $p
            Say "[$($p.Tag)] 已建 $($p.Host):$($p.Port)，测出口中...  ($source)"

            $r = Test-Candidate $p
            if ($bk) {
                if ($r.Pass) { $batchOk[$bk] = 1 + [int]$batchOk[$bk] }
                elseif ((Get-FailKind $r.Reason) -in @('dead', 'bad')) { $batchBad[$bk] = 1 + [int]$batchBad[$bk] }
            }
            if ($r.Pass -and $Mode -eq 'pin') {
                # 固定的出口绑在提供商上，不会自己轮换：原地隔 N 秒确认一次就够，不排队空等
                Say "[$($p.Tag)] 初筛通过 $($p.Ip) | $($p.Isp) | 欺诈分 $($p.Fraud)，$($script:RecheckSec) 秒后原地确认..." Green
                Start-Sleep -Seconds $script:RecheckSec
                $s = Test-Stable $p 3
                if ($s.Verdict -eq 'stable' -and $s.Ip -eq $p.Ip) {
                    [void]$winners.Add($p)
                    Write-Ledger $p '★合格' ''
                    Write-ProviderCache $p 'ok' '合格'
                    Save-Winners $winners
                    Say "[$($p.Tag)] ★合格  $($p.Ip)  $($p.Isp)  欺诈分 $($p.Fraud)" Green
                }
                else {
                    $reason = "确认时变了：$($s.All)"
                    Remove-UrProxy $p.ClientId | Out-Null
                    Write-Ledger $p '删' $reason
                    Write-ProviderCache $p 'unstable' $reason
                    Say "[$($p.Tag)] 确认失败，已删（$reason）" DarkYellow
                }
            }
            elseif ($r.Pass) {
                $p.PassTime = Get-Date
                [void]$pending.Add($p)
                Write-Ledger $p '初筛过' "等 $($script:RecheckSec) 秒复测"
                Say "[$($p.Tag)] 初筛通过 $($p.Ip) | $($p.Isp) | 欺诈分 $($p.Fraud)，$([math]::Round($script:RecheckSec / 60, 1)) 分钟后复测（平抽出口会轮换，需要隔一段时间看）" Green
            }
            else {
                Remove-UrProxy $p.ClientId | Out-Null
                Write-Ledger $p '删' $r.Reason
                Write-ProviderCache $p (Get-FailKind $r.Reason) $r.Reason
                $ipTxt = if ($p.Ip) { $p.Ip } else { '-' }
                Say "[$($p.Tag)] 淘汰：$($r.Reason)  [$ipTxt]" DarkGray
            }
            $current = $null
            Start-Sleep -Seconds 2
        }
    }
    finally {
        if ($current) { Say "清理正在测试的 $($current.Tag)..." Yellow; Remove-UrProxy $current.ClientId | Out-Null }
        foreach ($c in @($pending)) {
            Say "清理未完成复测的 $($c.Tag)（$($c.Ip)）..." Yellow
            if (Remove-UrProxy $c.ClientId) { Write-Ledger $c '删' '中断/结束时未完成复测' }
        }
        Write-Host ''
        Say "本轮共抽 $draws 个，合格 $($winners.Count) 个。账本：$LedgerFile" Cyan
        if ($winners.Count -gt 0) {
            Say "成品已保存（$OutDir）：" Green
            Say "  UR_合格_$($script:RunId).txt     地址/用户名/client_id 明细" Green
            Say "  UR_FlClash_$($script:RunId).yaml  FlClash/Clash 直接导入" Green
            Say "  UR_v2rayN_$($script:RunId).txt   v2rayN/v2rayNG 剪贴板导入" Green
            Say '用之前记得再测一次出口，固定的也可能因为提供商下线而变。' Gray
        }
    }
}

# ---------------------------------------------------------------- 入口

# 不带参数双击运行时给个菜单
$manage = $false
if ($PSBoundParameters.Count -eq 0) {
    Write-Host ''
    Write-Host '  URnetwork 自动抽卡' -ForegroundColor Cyan
    Write-Host '  1. 首次设置：拿长期 API Key（只需做一次）'
    Write-Host '  2. 平抽（随机分配出口）'
    Write-Host '  3. 固定运营商抽（选 AT&T / Comcast 等，出口不轮换，推荐）'
    Write-Host '  4. 查看各国池子大小'
    Write-Host '  5. 查看 / 删除账号里已有的代理'
    Write-Host '  6. 检查代理现在的出口 IP（用前测一下；每月至少跑一次防闲置作废）'
    Write-Host '  7. 按提供商ID 重钉（出口变了或代理没了时用）'
    Write-Host ''
    $manage = $false
    switch ((Read-Host '选一个数字').Trim()) {
        '1' { $Setup = $true }
        '2' { $Mode = 'random' }
        '3' { $Mode = 'pin' }
        '4' { $ListLocations = $true }
        '5' { $manage = $true }
        '6' { $Check = $true }
        '7' { $Repin = (Read-Host '提供商ID（在 UR_合格_*.txt 的「提供商ID」那行）').Trim(); if (-not $Repin) { return } }
        default { return }
    }
    if (-not $Setup -and -not $ListLocations -and -not $manage -and -not $Check -and -not $Repin) {
        $v = (Read-Host '国家代码，如 US / JP / HK / TW（回车 = US）').Trim(); if ($v) { $Country = $v }
        if ($Mode -eq 'pin' -and $Country -eq 'US') {
            # 固定抽 = 固定运营商：从列表里选，只抽这几家
            $ispMenu = [ordered]@{
                '1' = @('AT&T', 'AT&T')
                '2' = @('Comcast (Xfinity)', 'Comcast')
                '3' = @('Spectrum (Charter)', 'Charter|Spectrum')
                '4' = @('Verizon (Fios)', 'Verizon')
                '5' = @('Cox', 'Cox Communications')
                '6' = @('Frontier', 'Frontier')
            }
            Write-Host '  固定运营商（只抽这几家，会自动优先试它们覆盖的州）：'
            foreach ($k in $ispMenu.Keys) { Write-Host "    $k. $($ispMenu[$k][0])" }
            $v = (Read-Host '选运营商，可多选如 1,2（回车 = 1 AT&T）').Trim()
            if (-not $v) { $v = '1' }
            $picked = @($v -split '[,，\s]+' | Where-Object { $ispMenu.Contains($_) } | Sort-Object -Unique)
            if ($picked.Count -eq 0) { $picked = @('1') }
            $IspFilter = ($picked | ForEach-Object { $ispMenu[$_][1] }) -join '|'
            Write-Host ("  已固定：{0}" -f (($picked | ForEach-Object { $ispMenu[$_][0] }) -join ' + ')) -ForegroundColor Cyan
        }
        else {
            $v = (Read-Host '只要哪些运营商？关键词，多个用 | 隔开，如 NTT|KDDI（回车 = 不限）').Trim(); if ($v) { $IspFilter = $v }
        }
        $v = (Read-Host '直连 api.bringyour.com 不通就填梯子混合端口，如 127.0.0.1:7890（回车 = 直连/TUN）').Trim(); if ($v) { $LocalProxy = $v }
    }
}

try {
    if ($Setup) { Invoke-Setup; return }
    if ($ListLocations) { Invoke-ListLocations; return }

    if (-not $ApiKey) { $ApiKey = $env:UR_API_KEY }
    if (-not $ApiKey -and (Test-Path $KeyFile)) { $ApiKey = (Get-Content $KeyFile -Raw).Trim() }
    if (-not $ApiKey) { throw '没有 API Key：先运行菜单 1（或 -Setup）' }

    if ($Check) { Invoke-Check; return }
    if ($Repin) { Invoke-Repin $Repin; return }
    if ($manage) {
        $exist = Get-UrProxies
        if ($exist.Count -eq 0) { Say '账号里没有代理' Green; return }
        Say "账号里有 $($exist.Count) 个代理：" Cyan
        Show-UrProxies $exist
        $ans = (Read-Host '要删哪几个？填序号，逗号隔开；all = 全删；回车 = 都不删').Trim()
        if (-not $ans) { return }
        $targets = if ($ans -eq 'all') { $exist } else {
            @($ans -split ',' | ForEach-Object { $n = 0; if ([int]::TryParse($_.Trim(), [ref]$n) -and $n -ge 1 -and $n -le $exist.Count) { $exist[$n - 1] } })
        }
        foreach ($c in $targets) { if (Remove-UrProxy "$($c.client_id)") { Say "已删除 $($c.client_id)" Green } }
        return
    }
    if ($Remove) {
        foreach ($id in ($Remove -split ',')) {
            $id = $id.Trim(); if (-not $id) { continue }
            if (Remove-UrProxy $id) { Say "已删除 $id" Green }
        }
        return
    }
    if (-not (Get-Command curl.exe -ErrorAction SilentlyContinue)) { throw '找不到 curl.exe（Win10 1803 以上自带）' }
    Invoke-Gacha
}
catch {
    Say "出错：$_" Red
}

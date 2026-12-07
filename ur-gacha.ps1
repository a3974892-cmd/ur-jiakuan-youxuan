#requires -Version 5.1
<#
  URnetwork Free Residential IP Screening Script
  ------------------------------------------------------------
  Double-click ur-gacha.bat for the interactive menu, or run with CLI flags:

    First-time setup (get long-term API Key):   .\ur-gacha.ps1 -Setup
    List country pool sizes:                    .\ur-gacha.ps1 -ListLocations
    Random mode (US, want 1 match):             .\ur-gacha.ps1 -Country US
    Pinned mode (AT&T / Comcast only):          .\ur-gacha.ps1 -Mode pin -Country US -IspFilter "AT&T|Comcast"
    Pinned mode (Texas providers only):         .\ur-gacha.ps1 -Mode pin -Country US -ProviderFilter "Texas"
    Use local proxy (e.g. Clash mixed port):    .\ur-gacha.ps1 -Country JP -LocalProxy 127.0.0.1:7890
    Remove proxy manually:                      .\ur-gacha.ps1 -Remove <client_id>[,<client_id>...]

  Flow: Create proxy -> Probe exit 3x -> ip-api datacenter filter -> Scamalytics fraud/blacklist check
        -> Pinned mode: re-verify in place after 30s; unchanged IP qualifies immediately
           Random mode: hold slot and recheck after 10 min (exit IPs may rotate)
        -> Rejected proxies are deleted automatically until target count or MaxDraws is reached.
  Pressing Ctrl+C cleans up unconfirmed proxies while keeping qualified ones.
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
    [double]$RecheckMinutes = -1,   # Recheck interval (minutes). Default: 30s in pin mode, 10m in random mode
    [int]$RecheckSeconds = -1,      # Same as above in seconds (takes priority)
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
$LedgerFile = Join-Path $OutDir 'UR_Screening_Ledger.csv'
$ProviderCacheFile = Join-Path $OutDir 'UR_Provider_Cache.csv'
$UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36'

# Datacenter keywords (rejected if found in ISP/Org/AS)
$DcPattern = 'amazon|\baws\b|google llc|google cloud|microsoft|azure|oracle|digitalocean|vultr|choopa|linode|akamai|\bovh|hetzner|gocodeit|3xk|atlas|hostpapa|leaseweb|contabo|alibaba|tencent|m247|datacamp|cdn77|psychz|quadranet|colocrossing|hostinger|cloudflare|zenlayer|ucloud|hostwinds|interserver|hosting|data ?cent(er|re)|\bcolo\b|colocation|\bvps\b|dedicated|cloud'
$KnownDcIps = @('23.246.184.30', '23.246.184.33')
# Scamalytics blacklists: any Yes hit rejects the IP
$BlacklistNames = 'Firehol|IP2ProxyLite|IPsum|Spamhaus|X4Bnet'

# ---------------------------------------------------------------- Helpers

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
            # Retry transient network drops up to 3 times
            if (-not $_.ErrorDetails.Message -and $try -lt 3) { Start-Sleep -Seconds 2; continue }
            throw "API $Path call failed: $detail"
        }
    }
}

# Free plan creation rate limit: track timestamps and wait proactively
$script:CreateTimes = New-Object System.Collections.ArrayList
$script:CreatePerMin = 5
function Wait-CreateQuota {
    $now = Get-Date
    foreach ($t in @($script:CreateTimes)) { if (($now - $t).TotalSeconds -ge 61) { [void]$script:CreateTimes.Remove($t) } }
    if ($script:CreateTimes.Count -ge $script:CreatePerMin) {
        $oldest = ($script:CreateTimes | Sort-Object | Select-Object -First 1)
        $wait = [int][math]::Ceiling(61 - ($now - $oldest).TotalSeconds)
        if ($wait -gt 0) {
            Say "Rate limit ($($script:CreatePerMin) proxies/min), waiting ${wait}s..." DarkGray
            Start-Sleep -Seconds $wait
        }
        [void]$script:CreateTimes.Clear()
    }
}

# First 7 chars of provider ID approximate a ~17-minute registration window; large clusters suggest bulk farms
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
    if (-not $pc) { throw "Missing proxy_config_result in response: $($r | ConvertTo-Json -Depth 6 -Compress)" }

    $ph = $pc.proxy_host; $port = $pc.http_proxy_port; $token = $pc.auth_token
    if ($pc.http_proxy_url) {
        $u = [Uri]$pc.http_proxy_url
        $ph = $u.Host; $port = $u.Port
        if (-not $token -and $u.UserInfo) { $token = $u.UserInfo.Split(':')[0] }
    }
    $cid = $r.client_id
    if (-not $cid) { $cid = $pc.client_id }
    if (-not $ph -or -not $port -or -not $token -or -not $cid) {
        throw "Incomplete fields in response: $($r | ConvertTo-Json -Depth 6 -Compress)"
    }
    return [pscustomobject]@{
        Error = $null; ClientId = "$cid"; Host = $ph; Port = [int]$port; Token = $token; HttpsPort = [int]$pc.https_proxy_port
        Tag = ''; Source = ''; ProviderId = ''; Ip = ''; Probe = ''; Isp = ''; Geo = ''; Fraud = ''; Flags = ''; PassTime = $null
    }
}

function Remove-UrProxy([string]$ClientId) {
    try {
        $r = Invoke-Ur POST '/network/remove-client' @{ client_id = $ClientId } $ApiKey
        if ($r.error) { Say "Failed to delete ${ClientId}: $($r.error.message)" Yellow; return $false }
        return $true
    }
    catch { Say "Failed to delete ${ClientId}: $_" Yellow; return $false }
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
        Write-Host ("  {0}. {1}:{2}  created {3}  client_id={4}" -f $i, $pc.proxy_host, $pc.http_proxy_port, $c.create_time, $c.client_id)
    }
}

# Existing account proxies occupy slots: list them and ask whether to remove
function Resolve-ExistingProxies {
    try { $exist = Get-UrProxies } catch { Say "Failed to fetch existing proxies (continuing): $_" Yellow; return 0 }
    if ($exist.Count -eq 0) { return 0 }
    Say "Account already has $($exist.Count) active proxy/proxies occupying slots:" Yellow
    Show-UrProxies $exist
    $ans = (Read-Host 'Delete these old proxies to free slots? Do not delete proxies still in use (y = delete all / Enter = keep)').Trim()
    if ($ans -ne 'y') { return $exist.Count }
    $left = 0
    foreach ($c in $exist) {
        if (Remove-UrProxy "$($c.client_id)") { Say "Deleted $($c.client_id)" Green } else { $left++ }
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

# Probe N times; retry 2 extra times on partial failure; requires 3+ identical hits for stable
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
    $all = ($ips | ForEach-Object { if ($_) { $_ } else { 'FAIL' } }) -join ','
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

# Full initial screening of a single proxy; returns Pass/Reason and populates $P
function Test-Candidate($P) {
    # 1) Single initial probe: treat timeout as dead node
    $first = Get-ExitIp $P
    if (-not $first) { $P.Probe = 'FAIL'; return @{ Pass = $false; Reason = "Dead node (${ProbeTimeout}s timeout)" } }
    $P.Ip = $first; $P.Probe = $first
    $ip = $first
    if ($KnownDcIps -contains $ip) { return @{ Pass = $false; Reason = 'Known datacenter IP' } }

    # 2) ISP / hosting / country check (fast)
    $info = Get-IpInfo $ip
    if (-not $info -or $info.status -ne 'success') { return @{ Pass = $false; Reason = 'ip-api lookup failed' } }
    $P.Isp = "$($info.isp) | $($info.org) | $($info.as)"
    $P.Geo = "$($info.countryCode) $($info.regionName) $($info.city)"
    if ($info.hosting) { return @{ Pass = $false; Reason = "Datacenter hosting=true ($($info.isp))" } }
    if ($P.Isp -match $DcPattern) { return @{ Pass = $false; Reason = "Datacenter ISP ($($info.isp))" } }
    if ($script:TargetCC -and $info.countryCode -ne $script:TargetCC) {
        return @{ Pass = $false; Reason = "Country mismatch ($($info.countryCode))" }
    }
    if ($IspFilter -and $P.Isp -notmatch $IspFilter) { return @{ Pass = $false; Reason = "ISP mismatch ($($info.isp))" } }

    # 3) Run 2 extra probes to confirm exit IP does not rotate
    Say "  $ip | $($info.isp) | $($P.Geo), ISP passed, checking stability..." DarkCyan
    $ips = New-Object System.Collections.ArrayList
    [void]$ips.Add($first)
    for ($i = 0; $i -lt 2; $i++) { Start-Sleep -Seconds 2; [void]$ips.Add((Get-ExitIp $P)) }
    if (@($ips | Where-Object { -not $_ }).Count -gt 0) {
        for ($i = 0; $i -lt 2; $i++) { Start-Sleep -Seconds 2; [void]$ips.Add((Get-ExitIp $P)) }
    }
    $ok = @($ips | Where-Object { $_ })
    $P.Probe = ($ips | ForEach-Object { if ($_) { $_ } else { 'FAIL' } }) -join ','
    if (@($ok | Sort-Object -Unique).Count -gt 1) { return @{ Pass = $false; Reason = 'Exit IP rotating' } }
    if ($ok.Count -lt 3) { return @{ Pass = $false; Reason = 'Exit IP unstable (too many failures)' } }

    # 4) Scamalytics reputation check
    if (-not $NoScamalytics) {
        $sc = Get-Scamalytics $ip
        $P.Flags = ($sc.YesFlags -join ',')
        if ($null -ne $sc.Score) {
            $P.Fraud = $sc.Score
            if ($sc.Score -gt $MaxFraud) { return @{ Pass = $false; Reason = "Fraud score $($sc.Score) > $MaxFraud" } }
        }
        else { $P.Fraud = 'Lookup failed (check manually)' }
        $bl = @($sc.YesFlags | Where-Object { $_ -match $BlacklistNames })
        if ($bl.Count -gt 0) { return @{ Pass = $false; Reason = "Blacklisted ($($bl -join ','))" } }
    }
    return @{ Pass = $true; Reason = '' }
}

function Write-Ledger($P, [string]$Verdict, [string]$Reason) {
    try {
        [pscustomobject][ordered]@{
            Time = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'); Tag = $P.Tag; Source = $P.Source
            client_id = $P.ClientId; Endpoint = "$($P.Host):$($P.Port)"; ExitIP = $P.Ip; ProbeResults = $P.Probe
            ISP = $P.Isp; Location = $P.Geo; FraudScore = $P.Fraud; ScamalyticsYesFlags = $P.Flags
            Verdict = $Verdict; Reason = $Reason
        } | Export-Csv -Path $LedgerFile -Append -NoTypeInformation -Encoding UTF8
    }
    catch { Say "Failed to write ledger: $_" Yellow }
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
    [void]$yaml.AppendLine('  - name: "UR-Residential"')
    [void]$yaml.AppendLine('    type: select')
    [void]$yaml.AppendLine('    proxies:')
    foreach ($w in $List) { [void]$yaml.AppendLine("      - `"$($w.Tag)`"") }
    [void]$yaml.AppendLine('rules:')
    [void]$yaml.AppendLine('  - MATCH,UR-Residential')
    $enc = New-Object System.Text.UTF8Encoding $false
    [IO.File]::WriteAllText((Join-Path $OutDir "UR_FlClash_$($script:RunId).yaml"), $yaml.ToString(), $enc)

    $lines = $List | ForEach-Object { "http://$($_.Token)@$($_.Host):$($_.Port)#$($_.Tag)" }
    [IO.File]::WriteAllText((Join-Path $OutDir "UR_v2rayN_$($script:RunId).txt"), (($lines -join "`r`n") + "`r`n"), $enc)

    $yamlName = "UR_FlClash_$($script:RunId).yaml"
    $v2Name = "UR_v2rayN_$($script:RunId).txt"
    $detail = $List | ForEach-Object { Format-WinnerDoc $_ $yamlName $v2Name }
    [IO.File]::WriteAllText((Join-Path $OutDir "UR_Qualified_$($script:RunId).txt"), (($detail -join "`r`n`r`n") -replace "(?<!`r)`n", "`r`n"), $enc)
}

# Detailed guide: IP quality + all formats + client import steps + maintenance notes
function Format-WinnerDoc($w, [string]$YamlName, [string]$V2Name) {
    $h = $w.Host; $pt = $w.Port; $tk = $w.Token; $nm = $w.Tag; $ip = $w.Ip
    $now = (Get-Date).ToString('yyyy-MM-dd HH:mm')
    $httpsLine = ''
    if ($w.HttpsPort) { $httpsLine = "`r`nhttps://user:pass@host:https_port (TLS-encrypted proxy connection on port $($w.HttpsPort), optional)`r`nhttps://${tk}:x@${h}:$($w.HttpsPort)" }

    $doc = @"
================================================================
  $nm    $ip    Generated $now
================================================================

[1. IP Quality]
Exit IP     : $ip    $($w.Geo)
ISP         : $($w.Isp)
Fraud Score : $($w.Fraud)    Scamalytics Yes Flags: $($w.Flags)
Manual Check: https://scamalytics.com/ip/$ip
              https://ping0.cc/ip/$ip

[2. Basic Parameters] Used by all proxy clients
Protocol    : HTTP (plaintext port, keep TLS disabled)
Server      : $h
Port        : $pt
Username    : $tk
Password    : x (not verified; blank works, use x if required)

[3. Connection Formats] Copy the line matching your client
(Protocol: HTTP; password shown as x)

host:port:user:pass
${h}:${pt}:${tk}:x

user:pass@host:port
${tk}:x@${h}:${pt}

host:port (for apps with separate username/password fields)
${h}:${pt}

http://user:pass@host:port
http://${tk}:x@${h}:${pt}

http://user@host:port#name (v2rayN / v2rayNG clipboard import)
http://${tk}@${h}:${pt}#$nm
$httpsLine

---- Client Config Snippets ----

Surge (add under [Proxy])
$nm = http, $h, $pt, $tk, x

Loon (add under [Proxy])
$nm = http,$h,$pt,$tk,"x"

Quantumult X (add under [server_local])
http=${h}:${pt}, username=$tk, password=x, tag=$nm

Clash / Mihomo (add under proxies:)
  - {name: "$nm", type: http, server: $h, port: $pt, username: "$tk", password: "x", tls: false}

sing-box (add to outbounds)
{"type": "http", "tag": "$nm", "server": "$h", "server_port": $pt, "username": "$tk", "password": "x"}

Xray (VPS relay, add to outbounds)
{"tag": "$nm", "protocol": "http", "settings": {"servers": [{"address": "$h", "port": $pt, "users": [{"user": "$tk", "pass": "x"}]}]}}

CLI Test (should return $ip)
curl.exe -s --proxy http://${h}:${pt} --proxy-user "${tk}:x" https://api.ipify.org

[4. Client Import Guide]
* FlClash / Clash Verge Rev / Mihomo Party (Desktop / Android)
  1. Profiles -> Import -> Local file -> pick $YamlName in this folder
  2. Activate it and select $nm in proxy group "UR-Residential"
  3. Enable System Proxy (or TUN)
  If using an existing subscription: add the Clash/Mihomo line under proxies: and reference $nm in a proxy group.
  Note: tls must be false (setting true will fail to connect).

* v2rayN (Windows)
  Copy the v2rayN link (or open $V2Name) -> Servers -> Import bulk URL from clipboard -> Select -> Enable system proxy.
  If not recognized: Servers -> Add [HTTP] server using [2].

* v2rayNG (Android)
  Copy the v2rayN link -> + -> Import config from clipboard -> Select -> Connect.
  Or + -> Type manually [HTTP] using [2].

* Shadowrocket (iOS)
  + -> Type HTTP -> Fill server, port, username, password from [2] -> Save -> Connect.

* Surge / Loon / Quantumult X (iOS / macOS)
  Add the matching line from [3] under [Proxy] (Surge/Loon) or [server_local] (Quantumult X) and select it in a policy group.

* sing-box / NekoBox / Hiddify
  Add an HTTP outbound manually using [2], or add the sing-box JSON block to outbounds.

* Panels / Proxy Dashboards
  Choose HTTP protocol and copy the matching format from [3] (usually host:port:user:pass).

* Antidetect Browsers (AdsPower / BitBrowser / Hubstudio, etc.)
  New profile -> HTTP proxy -> Paste host:port:user:pass (or fill fields from [2]) -> Check proxy -> should show $ip.

* Dedicated Browser Only
  Firefox -> Settings -> Network Settings -> Manual proxy -> HTTP Proxy $h, Port $pt
  -> Check "Also use this proxy for HTTPS" -> Enter username (token from [2]) and password x when prompted.

* VPS Relay (Xray)
  Add the Xray JSON block to outbounds and route desired inbound traffic to outboundTag "$nm".

[5. Post-Connection Verification]
  https://api.ipify.org        should display $ip
  https://browserleaks.com/ip  verify WebRTC does not leak your real IP
  Match browser language & timezone to the IP location if needed.

[6. Maintenance]
Source      : $($w.Source)
Provider ID : $($w.ProviderId)
client_id   : $($w.ClientId)
  - Do not delete this proxy (shown as "resident proxy" on ur.io; the x button deletes it).
  - Proxies idle for 30 days are permanently deactivated: run menu option 6 (Check Exit) at least once a month.
  - If exit IP changes or proxy disappears: delete it via option 5 -> re-pin via option 7 using the Provider ID above (token changes).
  - Exit IPs are shared with other URnetwork users; verify fraud score before sensitive operations.
  - Best suited for signups, logins, and verification (~3 Mbps, ~30 GB/day per account).
  - Keep your token private: do not share it publicly or in screenshots.
"@
    return $doc
}

# ---- Provider cache: reuse verdicts across pinned-mode runs
function Get-ProviderCache {
    $map = @{}
    if (-not (Test-Path $ProviderCacheFile)) { return $map }
    try {
        foreach ($row in (Import-Csv $ProviderCacheFile -Encoding UTF8)) { $map[$row.provider_id] = $row }  # newer rows override older ones
    }
    catch { Say "Failed to read provider cache (ignoring): $_" Yellow }
    return $map
}

function Test-SkipByCache($Row) {
    if (-not $Row) { return $false }
    $age = ((Get-Date) - [datetime]$Row.time).TotalHours
    switch ($Row.kind) {
        'bad' { return $age -lt 24 * 7 }                       # Datacenter / high fraud / blacklist / wrong country: skip 7 days
        'isp' { return ($age -lt 24 * 7) -and $IspFilter -and ($Row.isp -notmatch $IspFilter) }  # ISP mismatch: evaluate against current filter
        'dead' { return $age -lt 6 }                           # Dead node: skip 6 hours
        'unstable' { return $age -lt 24 }                      # Rotating / unstable: skip 24 hours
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
    if ($Reason -match 'Dead node') { return 'dead' }
    if ($Reason -match 'rotating|unstable|Recheck') { return 'unstable' }
    if ($Reason -match 'ISP mismatch') { return 'isp' }
    if ($Reason -match 'ip-api') { return 'unknown' }
    return 'bad'
}

function Get-Providers([string]$LocId) {
    $all = New-Object System.Collections.ArrayList
    $seen = @{}
    for ($round = 0; $round -lt 10 -and $all.Count -lt $MaxProviders; $round++) {
        $body = @{ specs = @(@{ location_id = $LocId }); count = 200; exclude_client_ids = @($seen.Keys) }
        $r = Invoke-Ur POST '/network/find-providers2' $body $ApiKey
        if ($r.error) { throw "find-providers2 rejected: $($r.error.message)" }
        $batch = @($r.providers | Where-Object { $_ -and -not $seen.ContainsKey("$($_.client_id)") })
        if ($batch.Count -eq 0) { break }
        foreach ($b in $batch) { $seen["$($b.client_id)"] = 1; [void]$all.Add($b) }
        Say "Enumerated $($all.Count) providers"
    }
    $list = @($all)

    # Pre-filter 1: skip providers flagged by server reputation checks
    $repBad = @($list | Where-Object { $_.reputation_failed_names })
    if ($repBad.Count -gt 0) {
        $list = @($list | Where-Object { -not $_.reputation_failed_names })
        Say "Pre-filter: skipped $($repBad.Count) provider(s) with failed reputation checks" DarkYellow
    }
    # Pre-filter 2: skip previously failed providers from cache
    $cache = Get-ProviderCache
    if ($cache.Count -gt 0) {
        $before = $list.Count
        $list = @($list | Where-Object { -not (Test-SkipByCache $cache["$($_.client_id)"]) })
        Say "Pre-filter: skipped $($before - $list.Count) previously failed provider(s) from cache" DarkYellow

        # Skip entire batches with 2+ bad/dead entries and 0 successes in the last 24h
        $cBad = @{}; $cOk = @{}
        foreach ($row in $cache.Values) {
            if (((Get-Date) - [datetime]$row.time).TotalHours -gt 24) { continue }
            $k = Get-BatchKey $row.provider_id
            if ($row.kind -in @('dead', 'bad')) { $cBad[$k] = 1 + [int]$cBad[$k] }
            elseif ($row.kind -eq 'ok') { $cOk[$k] = 1 }
        }
        $before = $list.Count
        $list = @($list | Where-Object { $k = Get-BatchKey $_.client_id; -not ([int]$cBad[$k] -ge 2 -and -not $cOk[$k]) })
        if ($before -ne $list.Count) { Say "Pre-filter: skipped $($before - $list.Count) provider(s) from previously dead/datacenter batches" DarkYellow }
    }

    if ($ProviderFilter) {
        $list = @($list | Where-Object { "$($_.location.city) $($_.location.region)" -match $ProviderFilter })
        Say "Filtered by -ProviderFilter '$ProviderFilter': $($list.Count) remaining"
    }
    # Prioritize ISP footprint states when IspFilter is set
    $pref = $PreferRegion
    if (-not $pref -and $IspFilter) {
        # Approximate US residential ISP coverage states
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
        Say "Prioritizing providers inside coverage regions: $n (others queued after)" Cyan
    }
    # Pre-filter 3: deprioritize clustered sequential IDs (likely bulk farms)
    $batchSize = @{}
    foreach ($x in $list) { $k = Get-BatchKey $x.client_id; $batchSize[$k] = 1 + [int]$batchSize[$k] }
    $farm = @($list | Where-Object { $batchSize[(Get-BatchKey $_.client_id)] -ge 6 })
    if ($farm.Count -gt 0) {
        $groups = @($farm | ForEach-Object { Get-BatchKey $_.client_id } | Sort-Object -Unique).Count
        Say "Pre-filter: deprioritized $($farm.Count) provider(s) in $groups clustered batch(es) (likely bulk farms)" DarkYellow
    }
    return @($list | Sort-Object @{ Expression = { if ($batchSize[(Get-BatchKey $_.client_id)] -ge 6) { 1 } else { 0 } }; Ascending = $true },
        @{ Expression = { if ($pref -and "$($_.location.region)" -match $pref) { 0 } else { 1 } }; Ascending = $true },
        @{ Expression = { [int]$_.tier }; Ascending = $true },
        @{ Expression = { [double]$_.estimated_bytes_per_second }; Descending = $true })
}

# ---------------------------------------------------------------- Modes

function Invoke-Setup {
    Write-Host ''
    Write-Host 'Step 1: Opening ur.io settings page in browser. Sign in and click "Generate Auth Code" (valid for 5 minutes).' -ForegroundColor Cyan
    try { Start-Process 'https://ur.io/app/account/settings' } catch {}
    $code = (Read-Host 'Step 2: Paste the auth code here and press Enter').Trim()
    if (-not $code) { throw 'No auth code entered' }
    $r = Invoke-Ur POST '/auth/code-login' @{ auth_code = $code }
    if (-not $r.by_jwt) { throw "Failed to exchange auth code for JWT (likely expired or typo): $($r | ConvertTo-Json -Depth 5 -Compress)" }
    $k = Invoke-Ur POST '/account/api-key' @{ name = "ur-gacha-$(Get-Date -Format 'MMdd')" } $r.by_jwt
    if (-not $k.api_key) { throw "Failed to create API Key: $($k | ConvertTo-Json -Depth 5 -Compress)" }
    New-Item -ItemType Directory -Force -Path $KeyDir | Out-Null
    [IO.File]::WriteAllText($KeyFile, $k.api_key, (New-Object System.Text.UTF8Encoding $false))
    Say "API Key saved to $KeyFile — keep it private (grants full account access)" Green
}

# Check current exit IP for each proxy in account (also resets 30-day inactivity timer)
function Invoke-Check {
    $exist = Get-UrProxies
    if ($exist.Count -eq 0) { Say 'No proxies in account (deleted or expired after 30 days idle). Use option 7 to re-pin if you have a Provider ID.' Yellow; return }
    $i = 0
    foreach ($c in $exist) {
        $i++
        $pc = $c.proxy_client
        $ph = $pc.proxy_host; $port = $pc.http_proxy_port
        if ($pc.http_proxy_url) { $u = [Uri]$pc.http_proxy_url; $ph = $u.Host; $port = $u.Port }
        $P = [pscustomobject]@{ Host = $ph; Port = $port; Token = $pc.auth_token }
        Say "[$i] $($ph):$port  client_id=$($c.client_id)  probing exit IP..."
        $ip = Get-ExitIp $P
        if (-not $ip) { $ip = Get-ExitIp $P }
        if (-not $ip) { Say "[$i] No response: provider may be offline; retry later or delete and re-pin with option 7" Red; continue }
        $info = Get-IpInfo $ip
        $color = if ($info -and -not $info.hosting) { 'Green' } else { 'Yellow' }
        Say "[$i] Exit $ip | $($info.isp) | $($info.countryCode) $($info.regionName) $($info.city) | hosting=$($info.hosting)" $color
        Say "    Compare against UR_Qualified_*.txt to see if the provider changed IP" DarkGray
    }
}

# Re-pin a proxy by Provider ID
function Invoke-Repin([string]$ProviderId) {
    $script:RunId = 'repin_' + (Get-Date -Format 'yyyyMMdd_HHmmss')
    $script:TargetCC = ''
    $p = New-UrProxy @{ client_id = $ProviderId.Trim() }
    if ($p.Error) {
        Say "CreateProxy rejected: $($p.Error.message)" Red
        Say 'If slots are full, delete the broken proxy via option 5 before re-pinning' Yellow
        return
    }
    $p.Tag = 'UR-repin'; $p.ProviderId = $ProviderId.Trim(); $p.Source = "Re-pin provider=$($p.ProviderId)"
    Say "Created $($p.Host):$($p.Port), probing exit IP..."
    $r = Test-Candidate $p
    if ($r.Pass) {
        Write-Ledger $p '★Re-pinned' ''
        Write-ProviderCache $p 'ok' 'Re-pin qualified'
        Save-Winners @($p)
        Say "Re-pin succeeded: $($p.Ip) | $($p.Isp) | Fraud $($p.Fraud)" Green
        Say "New configs: UR_FlClash_$($script:RunId).yaml / UR_v2rayN_$($script:RunId).txt (replace old config)" Green
    }
    else {
        Remove-UrProxy $p.ClientId | Out-Null
        Write-Ledger $p 'Dropped' "Re-pin failed: $($r.Reason)"
        Say "Re-pin failed: $($r.Reason)  [$($p.Ip)]. Provider may be offline or changed IP; retry later or run a new search." Red
    }
}

function Invoke-ListLocations {
    $locs = Get-Locations | Sort-Object { [int]$_.provider_count } -Descending
    $locs | Select-Object @{ n = 'Code'; e = { $_.country_code.ToUpper() } }, @{ n = 'Country'; e = { $_.name } },
    @{ n = 'Providers'; e = { $_.provider_count } }, @{ n = 'location_id'; e = { $_.location_id } } | Format-Table -AutoSize | Out-Host
}

function Invoke-Gacha {
    if ($RecheckSeconds -ge 0) { $script:RecheckSec = $RecheckSeconds }
    elseif ($RecheckMinutes -ge 0) { $script:RecheckSec = [int]($RecheckMinutes * 60) }
    elseif ($Mode -eq 'pin') { $script:RecheckSec = 30 }
    else { $script:RecheckSec = 600 }

    $occupied = Resolve-ExistingProxies
    if ($occupied -gt 0) {
        $script:Slots = $Slots - $occupied
        Say "Keeping $occupied existing proxy/proxies; available slots for this run: $($script:Slots)" Yellow
        if ($script:Slots -le 0) { throw 'No free slots available; delete old proxies (option 5) first' }
    }
    if ($Want -gt $Slots) { $script:Want = $Slots; Say "Target count cannot exceed free slots; adjusted to $Slots" Yellow }

    # Resolve target country
    $locs = Get-Locations
    if ($LocationId) {
        $loc = $locs | Where-Object { $_.location_id -eq $LocationId } | Select-Object -First 1
        $script:LocId = $LocationId
    }
    else {
        $loc = $locs | Where-Object { $_.country_code -eq $Country.ToLower() } | Select-Object -First 1
        if (-not $loc) { throw "Country code $Country not found; run -ListLocations to view available codes" }
        $script:LocId = $loc.location_id
    }
    $script:TargetCC = ''
    if ($loc) {
        $script:TargetCC = $loc.country_code.ToUpper()
        Say "Target: $($loc.name) ($($script:TargetCC)), pool $($loc.provider_count) providers, mode: $(if ($Mode -eq 'pin') { 'Pinned ISP' } else { 'Random' })$(if ($IspFilter) { ", ISP: $IspFilter" })" Cyan
    }

    $queue = $null
    if ($Mode -eq 'pin') {
        $provs = Get-Providers $script:LocId
        if ($provs.Count -eq 0) { throw 'No providers found' }
        $queue = New-Object System.Collections.Queue
        foreach ($p in $provs) { $queue.Enqueue($p) }
        Say "Pinned mode queued $($queue.Count) candidates (ordered by coverage region > lower tier > higher bandwidth)" Cyan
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
            # 1) Recheck candidates whose wait period elapsed
            foreach ($c in @($pending)) {
                if (((Get-Date) - $c.PassTime).TotalSeconds -lt $script:RecheckSec) { continue }
                Say "[$($c.Tag)] Rechecking (initial exit $($c.Ip))..."
                $s = Test-Stable $c 3
                [void]$pending.Remove($c)
                if ($s.Verdict -eq 'stable' -and $s.Ip -eq $c.Ip) {
                    [void]$winners.Add($c)
                    Write-Ledger $c '★Qualified' ''
                    Write-ProviderCache $c 'ok' 'Qualified'
                    Save-Winners $winners
                    Say "[$($c.Tag)] ★Qualified  $($c.Ip)  $($c.Isp)  Fraud $($c.Fraud)" Green
                    if ($winners.Count -ge $Want) { break }
                }
                else {
                    $reason = "Recheck changed: $($s.All)"
                    Remove-UrProxy $c.ClientId | Out-Null
                    Write-Ledger $c 'Dropped' $reason
                    Write-ProviderCache $c 'unstable' $reason
                    Say "[$($c.Tag)] Recheck failed, deleted ($reason)" DarkYellow
                }
            }
            if ($winners.Count -ge $Want) { break }

            # 2) Check whether more attempts are possible
            $hasSource = ($Mode -eq 'random') -or ($null -ne $retry) -or ($queue.Count -gt 0)
            if ($draws -ge $MaxDraws -or -not $hasSource) {
                if ($pending.Count -eq 0) { break }
                Say "No more draws; waiting for $($pending.Count) pending candidate(s) to recheck..."
                Start-Sleep -Seconds 30; continue
            }
            if (($Slots - $winners.Count - $pending.Count) -le 0) {
                $next = ($pending | ForEach-Object { $_.PassTime.AddSeconds($script:RecheckSec) } | Sort-Object | Select-Object -First 1)
                if ($next) {
                    $left = [int][math]::Ceiling(($next - (Get-Date)).TotalSeconds)
                    if ($left -gt 0) {
                        Say ("Slots full; next recheck in {0}m {1}s (at {2})" -f [int][math]::Floor($left / 60), ($left % 60), $next.ToString('HH:mm:ss')) DarkGray
                        Start-Sleep -Seconds ([math]::Min(60, [math]::Max(1, $left))); continue
                    }
                    continue
                }
                Say "Slots full (pending $($pending.Count) / qualified $($winners.Count)), waiting..." DarkGray
                Start-Sleep -Seconds 30; continue
            }

            # 3) Draw next candidate
            $source = ''
            if ($Mode -eq 'random') { $connect = @{ location_id = $script:LocId }; $source = 'Random' }
            else {
                if ($retry) { $prov = $retry; $retry = $null }
                else {
                    # Skip remaining providers in batches with 2+ failures and 0 successes
                    $prov = $null
                    while ($queue.Count -gt 0) {
                        $cand = $queue.Dequeue()
                        $bk = Get-BatchKey $cand.client_id
                        if ([int]$batchBad[$bk] -ge 2 -and [int]$batchOk[$bk] -eq 0) {
                            if (-not $batchSkipped[$bk]) { Say "Batch $bk-... has $($batchBad[$bk]) bad nodes; skipping remaining providers in this batch" DarkYellow; $batchSkipped[$bk] = $true }
                            continue
                        }
                        $prov = $cand; break
                    }
                    if (-not $prov) { continue }
                }
                $connect = @{ client_id = "$($prov.client_id)" }
                $mbps = [math]::Round([double]$prov.estimated_bytes_per_second * 8 / 1e6, 1)
                $source = "Pinned $($prov.location.region) $($prov.location.city) tier$($prov.tier) ~${mbps}Mbps provider=$($prov.client_id)"
            }

            Wait-CreateQuota
            try { $p = New-UrProxy $connect }
            catch { Say "CreateProxy error: $_" Red; if ($Mode -eq 'pin') { $retry = $prov }; Start-Sleep -Seconds 5; continue }

            if ($p.Error) {
                if ($Mode -eq 'pin') { $retry = $prov }
                # e.g. "Your plan allows 5 new proxies a minute": throttle to real limit
                if ("$($p.Error.message)" -match 'allows (\d+) new prox\w* a minute') {
                    $script:CreatePerMin = [int]$Matches[1]
                    Say "Hit creation rate limit ($($script:CreatePerMin)/min), waiting for window reset..." DarkGray
                    $script:CreateTimes.Clear()
                    for ($i = 0; $i -lt $script:CreatePerMin; $i++) { [void]$script:CreateTimes.Add((Get-Date)) }
                    continue
                }
                $rejects++
                Say "CreateProxy rejected: $($p.Error.message)" Yellow
                # e.g. "Your plan's limit of 1 active proxy is reached": tighten slot cap
                if ("$($p.Error.message)" -match 'limit of (\d+) active prox') {
                    $cap = [int]$Matches[1]
                    $ours = $winners.Count + $pending.Count
                    if ($cap -lt $script:Slots) {
                        $script:Slots = $cap
                        Say "Actual plan limit is $cap proxy/proxies; adjusted slot cap to $cap" Yellow
                        if ($Want -gt $cap) { $script:Want = [math]::Max(1, $cap) }
                    }
                    if ($ours -eq 0) {
                        Say 'All slots are occupied by other proxies in this account. Re-run to delete them, or remove manually via option 5 / https://ur.io/app/proxies.' Red
                        break
                    }
                    if ($ours -ge $cap) { $script:Slots = $ours; Start-Sleep -Seconds 30; continue }
                }
                if ($pending.Count -gt 0) { Start-Sleep -Seconds 30; continue }
                if ($rejects -ge 6) {
                    Say 'Rejected 6 times in a row. Slots may be full (check option 5 or lower -Slots), or creation rate limit was hit; retry later.' Red
                    break
                }
                Say 'Possible creation rate limit hit; waiting 60s before retry...' Yellow
                Start-Sleep -Seconds 60; continue
            }
            [void]$script:CreateTimes.Add((Get-Date))
            $rejects = 0
            $draws++
            $p.Tag = "$cc-$draws"; $p.Source = $source
            $bk = ''
            if ($Mode -eq 'pin') { $p.ProviderId = "$($prov.client_id)"; $bk = Get-BatchKey $prov.client_id }
            $current = $p
            Say "[$($p.Tag)] Created $($p.Host):$($p.Port), probing exit IP...  ($source)"

            $r = Test-Candidate $p
            if ($bk) {
                if ($r.Pass) { $batchOk[$bk] = 1 + [int]$batchOk[$bk] }
                elseif ((Get-FailKind $r.Reason) -in @('dead', 'bad')) { $batchBad[$bk] = 1 + [int]$batchBad[$bk] }
            }
            if ($r.Pass -and $Mode -eq 'pin') {
                # Pinned mode binds directly to provider: short in-place confirmation is sufficient
                Say "[$($p.Tag)] Initial pass $($p.Ip) | $($p.Isp) | Fraud $($p.Fraud); confirming in $($script:RecheckSec)s..." Green
                Start-Sleep -Seconds $script:RecheckSec
                $s = Test-Stable $p 3
                if ($s.Verdict -eq 'stable' -and $s.Ip -eq $p.Ip) {
                    [void]$winners.Add($p)
                    Write-Ledger $p '★Qualified' ''
                    Write-ProviderCache $p 'ok' 'Qualified'
                    Save-Winners $winners
                    Say "[$($p.Tag)] ★Qualified  $($p.Ip)  $($p.Isp)  Fraud $($p.Fraud)" Green
                }
                else {
                    $reason = "Recheck changed: $($s.All)"
                    Remove-UrProxy $p.ClientId | Out-Null
                    Write-Ledger $p 'Dropped' $reason
                    Write-ProviderCache $p 'unstable' $reason
                    Say "[$($p.Tag)] Confirmation failed, deleted ($reason)" DarkYellow
                }
            }
            elseif ($r.Pass) {
                $p.PassTime = Get-Date
                [void]$pending.Add($p)
                Write-Ledger $p 'InitialPass' "Recheck in $($script:RecheckSec)s"
                Say "[$($p.Tag)] Initial pass $($p.Ip) | $($p.Isp) | Fraud $($p.Fraud); rechecking in $([math]::Round($script:RecheckSec / 60, 1)) min (random exits can rotate)" Green
            }
            else {
                Remove-UrProxy $p.ClientId | Out-Null
                Write-Ledger $p 'Dropped' $r.Reason
                Write-ProviderCache $p (Get-FailKind $r.Reason) $r.Reason
                $ipTxt = if ($p.Ip) { $p.Ip } else { '-' }
                Say "[$($p.Tag)] Rejected: $($r.Reason)  [$ipTxt]" DarkGray
            }
            $current = $null
            Start-Sleep -Seconds 2
        }
    }
    finally {
        if ($current) { Say "Cleaning up in-progress $($current.Tag)..." Yellow; Remove-UrProxy $current.ClientId | Out-Null }
        foreach ($c in @($pending)) {
            Say "Cleaning up unconfirmed $($c.Tag) ($($c.Ip))..." Yellow
            if (Remove-UrProxy $c.ClientId) { Write-Ledger $c 'Dropped' 'Unconfirmed on stop/interrupt' }
        }
        Write-Host ''
        Say "Run complete: tried $draws, qualified $($winners.Count). Ledger: $LedgerFile" Cyan
        if ($winners.Count -gt 0) {
            Say "Exports saved in ($OutDir):" Green
            Say "  UR_Qualified_$($script:RunId).txt   Full parameters & client guide" Green
            Say "  UR_FlClash_$($script:RunId).yaml    FlClash / Clash direct import" Green
            Say "  UR_v2rayN_$($script:RunId).txt     v2rayN / v2rayNG clipboard import" Green
            Say 'Tip: re-check exit IP before use, as pinned providers can go offline.' Gray
        }
    }
}

# ---------------------------------------------------------------- Entry Point

# Show interactive menu when launched with no arguments
$manage = $false
if ($PSBoundParameters.Count -eq 0) {
    Write-Host ''
    Write-Host '  URnetwork Residential IP Selector (CLI)' -ForegroundColor Cyan
    Write-Host '  1. First-time setup: get long-term API Key (one-time)'
    Write-Host '  2. Random mode (randomly assigned exit IP)'
    Write-Host '  3. Pinned ISP mode (AT&T / Comcast, fixed exit, recommended)'
    Write-Host '  4. List country pool sizes'
    Write-Host '  5. View / delete existing account proxies'
    Write-Host '  6. Check current exit IPs (run monthly to avoid 30-day expiry)'
    Write-Host '  7. Re-pin by Provider ID (if exit IP changed or proxy died)'
    Write-Host ''
    $manage = $false
    switch ((Read-Host 'Select an option').Trim()) {
        '1' { $Setup = $true }
        '2' { $Mode = 'random' }
        '3' { $Mode = 'pin' }
        '4' { $ListLocations = $true }
        '5' { $manage = $true }
        '6' { $Check = $true }
        '7' { $Repin = (Read-Host 'Provider ID (see "Provider ID" line in UR_Qualified_*.txt)').Trim(); if (-not $Repin) { return } }
        default { return }
    }
    if (-not $Setup -and -not $ListLocations -and -not $manage -and -not $Check -and -not $Repin) {
        $v = (Read-Host 'Country code, e.g. US / JP / HK / TW (Enter = US)').Trim(); if ($v) { $Country = $v }
        if ($Mode -eq 'pin' -and $Country -eq 'US') {
            # Pinned US ISP presets
            $ispMenu = [ordered]@{
                '1' = @('AT&T', 'AT&T')
                '2' = @('Comcast (Xfinity)', 'Comcast')
                '3' = @('Spectrum (Charter)', 'Charter|Spectrum')
                '4' = @('Verizon (Fios)', 'Verizon')
                '5' = @('Cox', 'Cox Communications')
                '6' = @('Frontier', 'Frontier')
            }
            Write-Host '  Pinned ISPs (coverage states are prioritized automatically):'
            foreach ($k in $ispMenu.Keys) { Write-Host "    $k. $($ispMenu[$k][0])" }
            $v = (Read-Host 'Choose ISP(s), comma-separated e.g. 1,2 (Enter = 1 AT&T)').Trim()
            if (-not $v) { $v = '1' }
            $picked = @($v -split '[,，\s]+' | Where-Object { $ispMenu.Contains($_) } | Sort-Object -Unique)
            if ($picked.Count -eq 0) { $picked = @('1') }
            $IspFilter = ($picked | ForEach-Object { $ispMenu[$_][1] }) -join '|'
            Write-Host ("  Pinned: {0}" -f (($picked | ForEach-Object { $ispMenu[$_][0] }) -join ' + ')) -ForegroundColor Cyan
        }
        else {
            $v = (Read-Host 'ISP filter keywords separated by |, e.g. NTT|KDDI (Enter = any)').Trim(); if ($v) { $IspFilter = $v }
        }
        $v = (Read-Host 'Local proxy if api.bringyour.com is blocked, e.g. 127.0.0.1:7890 (Enter = direct/TUN)').Trim(); if ($v) { $LocalProxy = $v }
    }
}

try {
    if ($Setup) { Invoke-Setup; return }
    if ($ListLocations) { Invoke-ListLocations; return }

    if (-not $ApiKey) { $ApiKey = $env:UR_API_KEY }
    if (-not $ApiKey -and (Test-Path $KeyFile)) { $ApiKey = (Get-Content $KeyFile -Raw).Trim() }
    if (-not $ApiKey) { throw 'No API Key found: run option 1 (or -Setup) first' }

    if ($Check) { Invoke-Check; return }
    if ($Repin) { Invoke-Repin $Repin; return }
    if ($manage) {
        $exist = Get-UrProxies
        if ($exist.Count -eq 0) { Say 'No proxies in account' Green; return }
        Say "Account has $($exist.Count) proxy/proxies:" Cyan
        Show-UrProxies $exist
        $ans = (Read-Host 'Which to delete? Numbers separated by commas; all = delete all; Enter = cancel').Trim()
        if (-not $ans) { return }
        $targets = if ($ans -eq 'all') { $exist } else {
            @($ans -split ',' | ForEach-Object { $n = 0; if ([int]::TryParse($_.Trim(), [ref]$n) -and $n -ge 1 -and $n -le $exist.Count) { $exist[$n - 1] } })
        }
        foreach ($c in $targets) { if (Remove-UrProxy "$($c.client_id)") { Say "Deleted $($c.client_id)" Green } }
        return
    }
    if ($Remove) {
        foreach ($id in ($Remove -split ',')) {
            $id = $id.Trim(); if (-not $id) { continue }
            if (Remove-UrProxy $id) { Say "Deleted $id" Green }
        }
        return
    }
    if (-not (Get-Command curl.exe -ErrorAction SilentlyContinue)) { throw 'curl.exe not found (built into Windows 10 1803+)' }
    Invoke-Gacha
}
catch {
    Say "Error: $_" Red
}

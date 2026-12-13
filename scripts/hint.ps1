. (Join-Path $PSScriptRoot '..\lib\common.ps1')
. (Join-Path $PSScriptRoot '..\lib\net.ps1')

# 对应源码 lib/hint.sh：DoH 解析 GHRP_DOMAINS，缓存 30 分钟，供 ghrp -hint 使用
$Ttl = 1800
if ((Test-Path $HintFile) -and (((Get-Date) - (Get-Item $HintFile).LastWriteTime).TotalSeconds -lt $Ttl)) {
    exit 0
}

function Resolve-Doh([string]$d) {
    foreach ($srv in @('doh.pub', 'dns.alidns.com')) {
        $url = if ($srv -eq 'doh.pub') { "https://doh.pub/dns-query?name=$d&type=A" } else { "https://$srv/resolve?name=$d&type=A" }
        try {
            $r = Invoke-RestMethod $url -Headers @{ accept = 'application/dns-json' } -TimeoutSec 3
            $ips = @($r.Answer | Where-Object { $_.type -eq 1 } | ForEach-Object { $_.data } |
                Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' } | Select-Object -First 2)
            if ($ips.Count) { return $ips }
        } catch { }
    }
    return @()
}

$rows = @()
foreach ($d in (Get-List 'GHRP_DOMAINS')) {
    $ips = Resolve-Doh $d
    if (-not $ips.Count) { Write-Log "hint：$d 解析失败"; continue }
    foreach ($ip in $ips) { $rows += "$d $ip" }
}
if ($rows.Count) {
    $rows | Set-Content $HintFile -Encoding UTF8
    Write-Log ("hint 已更新：{0} 条 / {1} 个域" -f $rows.Count, (Get-Domains).Count)
} else {
    Write-Log 'hint：全部域解析失败，保留旧缓存'
}

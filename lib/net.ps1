$script:MetaFile = Join-Path $Root 'data\meta.json'
$script:HintFile = Join-Path $Root 'data\hint.txt'
$script:QuicRule = 'GitHubSNI-Bypass-QUIC'

function Get-HintArg {
    if (-not (Test-Path $HintFile)) { return '' }
    $rows = @(Get-Content $HintFile -Encoding UTF8 | Where-Object { $_ -match '\S+\s+\S+' })
    if (-not $rows.Count) { return '' }
    return (@($rows | ForEach-Object { ($_ -split '\s+')[0..1] -join ' ' }) -join ';')
}

function Get-MetaIps {
    $fresh = (Test-Path $MetaFile) -and (((Get-Date) - (Get-Item $MetaFile).LastWriteTime).TotalSeconds -lt 18000)
    if (-not $fresh) {
        & curl.exe -sS --ssl-revoke-best-effort --max-time 20 -H 'User-Agent: ghsni-win' -o $MetaFile 'https://api.github.com/meta' 2>$null
    }
    if (-not (Test-Path $MetaFile)) { return @() }
    try { return @((Get-Content $MetaFile -Raw | ConvertFrom-Json).git | Where-Object { $_ -match '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+/' }) } catch { return @() }
}

function Set-QuicBlock {
    if ((Get-Cfg 'ST_QUIC_REJECT' '1') -ne '1') { return }
    & netsh.exe advfirewall firewall delete rule name=$QuicRule 2>$null | Out-Null
    $ips = Get-MetaIps
    if (Test-Path $HintFile) {
        # hint 里是 DoH 实测的真实落地 IP（可能不在 meta 的 git 段里），QUIC 必须一并封掉，
        # 否则浏览器会先试 UDP/443，表现为打开慢或时通时不通。
        $ips = @($ips) + @(Get-Content $HintFile | ForEach-Object { ($_ -split '\s+')[1] } | Where-Object { $_ })
        $ips = @($ips | Select-Object -Unique)
    }
    if (-not $ips.Count) {
        # 拿不到 meta 时按已解析的真实 IP 兜底，绝不乱封无关网段
        if (Test-Path $HintFile) { $ips = @(Get-Content $HintFile | ForEach-Object { ($_ -split '\s+')[1] } | Where-Object { $_ } | Select-Object -Unique) }
    }
    if (-not $ips.Count) { Write-Log 'QUIC 阻断：无可用 IP 列表，跳过'; return }
    $remote = ($ips -join ',')
    $o = & netsh.exe advfirewall firewall add rule name=$QuicRule dir=out action=block protocol=UDP remoteport=443 remoteip=$remote 2>&1
    Write-Log ("QUIC 阻断：{0} 个网段" -f $ips.Count)
}

function Set-MssClamp {
    if ((Get-Cfg 'ST_MSS' '1') -eq '1') { Write-Log 'MSS clamp：Windows 无按路由接口，由 ciadpi 分片承担' }
}

function Invoke-Repin {
    $ok = [ordered]@{}
    foreach ($d in Get-Domains) {
        if ((Get-List 'DOM_BLOCKED') -contains $d -or (Get-List 'DOM_SERVICES_SKIP') -contains $d) { continue }
        $o = & $GhRpExe -ca $CaDir -socks '127.0.0.1:1081' -probe $d 2>&1
        if ($LASTEXITCODE -eq 0 -and "$o" -match 'ip=(\S+)') { $ok[$d] = $Matches[1] }
        Start-Sleep -Milliseconds 200
    }
    if ($ok.Count) { @($ok.Keys | ForEach-Object { "$_ $($ok[$_])" }) | Set-Content $HintFile -Encoding UTF8 }
    Write-Log ("repin 成功 {0} 个域" -f $ok.Count)
    return $ok
}

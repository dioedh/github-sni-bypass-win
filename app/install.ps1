# GitHub SNI Bypass for Windows —— 安装
# 做四件事：装到固定目录、写 hosts 解 DNS 污染、建开机自启计划任务、立即启动。
# 需要管理员权限，install.bat 会自动提权。

param([switch]$OnlyHosts)

$ErrorActionPreference = 'Stop'
$TaskName = 'GitHubSNI-Bypass'
$Target   = 'D:\实用软件\GitHubSNI-Bypass'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$src = Split-Path -Parent $MyInvocation.MyCommand.Path
$id  = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host '需要管理员权限，请运行 install.bat' -ForegroundColor Red
    exit 1
}

if (-not $OnlyHosts) {
Write-Host "[1/6] 安装到 $Target"
if ($src.TrimEnd('\') -ne $Target.TrimEnd('\')) {
    New-Item -ItemType Directory -Force -Path $Target | Out-Null
    Get-ChildItem -LiteralPath $src -File | Where-Object { $_.Name -notlike '*.log' } |
        Copy-Item -Destination $Target -Force
}
}

Write-Host '[2/6] 写入 hosts（GitHub 域名固定到直连 IP，绕开 DNS 污染）'
$HostsFile = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$Begin = '# >>> GitHubSNI-Bypass begin >>>'
$End   = '# <<< GitHubSNI-Bypass end <<<'
$old   = (Get-Content -LiteralPath $HostsFile -Encoding UTF8) -join "`n"
# 先记下上一轮钉过的地址，本轮取数失败时可复用，避免因一次超时丢掉有效解析
$prev  = @{}
foreach ($ln in ($old -split "`n")) {
    if ($ln -match '^\s*(\d+\.\d+\.\d+\.\d+)\s+([a-z0-9\.\-]+)\s*$') {
        $k = $Matches[2].ToLower()
        if (-not $prev.ContainsKey($k)) { $prev[$k] = @() }
        $prev[$k] += $Matches[1]
    }
}
$old   = [regex]::Replace($old, "(?s)\r?\n?" + [regex]::Escape($Begin) + ".*?" + [regex]::Escape($End), '')

# GitHub 官方网段表：用于校验 DoH 答案是否可信，安装时拉最新，失败则用随包副本
$cidrFile = Join-Path $Target 'github-cidr.txt'
$cidrs = @()
try {
    $meta  = Invoke-RestMethod -Uri 'https://api.github.com/meta' -TimeoutSec 10
    $cidrs = @(@($meta.web) + @($meta.api)) | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+/\d+$' } | Sort-Object -Unique
} catch { }
if ($cidrs.Count -eq 0 -and (Test-Path -LiteralPath $cidrFile)) {
    $cidrs = @(Get-Content -LiteralPath $cidrFile | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+/\d+$' })
}
if ($cidrs.Count -gt 0) { Set-Content -LiteralPath $cidrFile -Value ($cidrs -join "`n") -Encoding ascii }

function Test-GitHubIp([string]$Ip) {
    if ($cidrs.Count -eq 0) { return $true }   # 没有网段表时退回不校验
    $o = $Ip -split '\.'
    if ($o.Count -ne 4) { return $false }
    [uint64]$v = ([uint64]$o[0] -shl 24) + ([uint64]$o[1] -shl 16) + ([uint64]$o[2] -shl 8) + [uint64]$o[3]
    foreach ($c in $cidrs) {
        $p = $c -split '/'
        if ($p.Count -ne 2) { continue }
        $m = [int]$p[1]
        $b = $p[0] -split '\.'
        [uint64]$bv = ([uint64]$b[0] -shl 24) + ([uint64]$b[1] -shl 16) + ([uint64]$b[2] -shl 8) + [uint64]$b[3]
        [uint64]$mask = [uint64](4294967296 - [math]::Pow(2, 32 - $m))
        if (($v -band $mask) -eq ($bv -band $mask)) { return $true }
    }
    return $false
}

# 多家 DoH 轮询，且只接受落在 GitHub 官方网段内的答案：
# 国内 DoH 对个别 GitHub 子域会返回污染地址，不校验就会把错 IP 钉进 hosts
$providers = @('https://doh.pub/dns-query', 'https://223.5.5.5/resolve', 'https://1.1.1.1/dns-query', 'https://dns.google/resolve')
# 先探活：这网络下部分 DoH 会整段超时，留着它们每个域名都要白等 5 秒
$alive = @()
foreach ($srv in $providers) {
    try {
        $null = Invoke-RestMethod -Uri "$srv`?name=github.com&type=A" -Headers @{ Accept = 'application/dns-json' } -TimeoutSec 3
        $alive += $srv
    } catch { }
}
if ($alive.Count -gt 0) { $providers = $alive }
# 判定规则两级：
# 1) 落在 GitHub 官方网段内，直接采信；
# 2) 官方表没覆盖的（如 ghcr.io 实际用的 20.205.243.164，meta 只列了相邻 /32），
#    要求两家以上独立 DoH 返回一致才采信，既不误杀也不吃污染（污染通常只有本地一家返回）
function Resolve-GitHub([string]$Name) {
    $votes = @{}
    $trusted = New-Object System.Collections.Generic.List[string]
    foreach ($srv in $providers) {
        try {
            $r = Invoke-RestMethod -Uri "$srv`?name=$Name&type=A" -Headers @{ Accept = 'application/dns-json' } -TimeoutSec 5
            $ips = @($r.Answer | Where-Object { $_.type -eq 1 } | ForEach-Object { $_.data } | Select-Object -Unique)
            foreach ($ip in $ips) {
                if (Test-GitHubIp $ip) { if (-not $trusted.Contains($ip)) { $trusted.Add($ip) } }
                else {
                    if (-not $votes.ContainsKey($ip)) { $votes[$ip] = 0 }
                    $votes[$ip]++
                }
            }
        } catch { }
    }
    # 顺序：官方网段内的地址优先，其余按票数排序；最终由安装末尾的真实取数校验裁决，
    # 因此这里宁可多给候选，也不要因为“票数不够”把域名整个丢掉
    $extra = @($votes.Keys | Sort-Object { -$votes[$_] })
    return @($trusted) + $extra
}

$map = [ordered]@{}
# 已知 GitHub 边缘种子：只靠 DoH 往往只能拿到远端节点，加进来一起比延迟
$seed = @('20.27.177.113', '20.247.166.64', '57.155.223.240', '20.205.243.166')
# 种子只给 GitHub 主站系域名用；raw/codeload/avatars 等走各自的 CDN，混用会返回 404
$seedFor = @('github.com', 'api.github.com', 'gist.github.com')
$skipped = New-Object System.Collections.Generic.List[string]
foreach ($d in (Get-Content -LiteralPath (Join-Path $Target 'github-hosts.txt'))) {
    $d = $d.Trim()
    if (-not $d -or $d.StartsWith('#')) { continue }
    $ips = Resolve-GitHub $d
    if ($ips.Count -eq 0 -and $prev.ContainsKey($d.ToLower())) {
        $ips = @($prev[$d.ToLower()] | Where-Object { Test-GitHubIp $_ } | Select-Object -Unique)
        if ($ips.Count -gt 0) { Write-Host "      $d 本轮取数失败，沿用上次的地址" }
    }
    if ($ips.Count -eq 0) { $skipped.Add($d); continue }
    $cand = @($ips)
    if ($seedFor -contains $d) { $cand = @($cand + $seed) }
    # codeload 走独立 CDN，吞吐差异比延迟大，单独给已知快节点并放宽候选上限
    if ($d -eq 'codeload.github.com') { $cand = @($cand + @('57.155.223.241', '20.6.7.16', '20.247.166.65')) }
    $cap = if ($d -eq 'codeload.github.com') { 5 } else { 3 }
    $map[$d] = @($cand | Select-Object -Unique | Select-Object -First $cap)
}
function Write-HostsBlock($m) {
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add($Begin)
    $lines.Add('# 由 GitHubSNI-Bypass 维护，卸载时整段删除，请勿手工编辑')
    foreach ($d in $m.Keys) { foreach ($ip in $m[$d]) { $lines.Add("$ip`t$d") } }
    $lines.Add($End)
    Set-Content -LiteralPath $HostsFile -Value ($old.TrimEnd() + "`n" + ($lines -join "`n") + "`n") -Encoding UTF8
    try { ipconfig /flushdns | Out-Null } catch { }
}
Write-HostsBlock $map
Write-Host ("      hosts 已固定 {0} 个域名（共 {1} 条候选地址）" -f $map.Count, (@($map.Values | ForEach-Object { $_.Count }) | Measure-Object -Sum).Sum)
if ($skipped.Count -gt 0) { Write-Host ("      未取到可信 IP，已跳过：{0}" -f ($skipped -join ', ')) -ForegroundColor Yellow }

if (-not $OnlyHosts) {
Write-Host '[3/6] 建立开机自启计划任务'
$action    = New-ScheduledTaskAction -Execute (Join-Path $Target 'GitHubSNI-Tray.exe')
$trigger   = New-ScheduledTaskTrigger -AtLogOn
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -RunLevel Highest -LogonType Interactive
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval ([TimeSpan]::FromMinutes(1))
Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings `
    -Description 'GitHub SNI 分片：只作用于 GitHub 域名 443，随登录常驻' | Out-Null

Write-Host '[4/6] 立即启动'
Start-ScheduledTask -TaskName $TaskName
Start-Sleep -Seconds 5
}

Write-Host $(if ($OnlyHosts) { '[1/2] 重新选路并改写 hosts' } else { '[5/6] 逐域名真实取数校验（并行探测，选最快且路由正确的地址）' })
Start-Sleep -Seconds 2

function Get-ProbePath([string]$h) {
    switch ($h) {
        'api.github.com'                { return '/meta' }
        'raw.githubusercontent.com'     { return '/github/gitignore/main/README.md' }
        'codeload.github.com'           { return '/microsoft/TypeScript/zip/refs/heads/main' }
        'ghcr.io'                       { return '/v2/' }
        'media.githubusercontent.com'   { return '/media/git-lfs/git-lfs/main/README.md' }
    }
    if ($h -like 'avatars*.githubusercontent.com' -or $h -eq 'avatars.githubusercontent.com') { return '/u/1?v=4' }
    return '/'
}

# 并行把所有候选一次打出去，串行探测几十个域名会白等到分钟级
$tmp = Join-Path $env:TEMP ('gsnib-probe-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp -Force | Out-Null
$tasks = New-Object System.Collections.ArrayList
$idx = 0
foreach ($d in @($map.Keys)) {
    foreach ($ip in @($map[$d])) {
        $idx++
        $of = Join-Path $tmp "$idx.out"
        $p = Get-ProbePath $d
        $cargs = @('-s', '-o', 'NUL')
        if ($d -eq 'codeload.github.com') { $cargs += @('-r', '0-1048575') }   # 下 1MB 才算得出吞吐
        elseif ($d -ne 'github.com') { $cargs += @('-r', '0-1') }   # 主站要整页才看得出限速
        $cargs += @('--max-time', '6', '--resolve', ("{0}:443:{1}" -f $d, $ip),
                    '-w', '%{http_code}|%{time_total}|%{size_download}|%{redirect_url}',
                    ("https://{0}{1}" -f $d, $p))
        $pr = Start-Process -FilePath 'curl.exe' -ArgumentList $cargs -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput $of -RedirectStandardError (Join-Path $tmp "$idx.err")
        $null = $tasks.Add([pscustomobject]@{ d = $d; ip = $ip; proc = $pr; out = $of })
    }
}
$deadline = (Get-Date).AddSeconds(9)
while ((Get-Date) -lt $deadline -and @($tasks | Where-Object { -not $_.proc.HasExited }).Count -gt 0) {
    Start-Sleep -Milliseconds 150
}
foreach ($t in $tasks) { if (-not $t.proc.HasExited) { try { $t.proc.Kill() } catch { } } }

$probe = @{}
foreach ($t in $tasks) {
    $line = ''
    try { $line = (Get-Content -LiteralPath $t.out -Raw -ErrorAction SilentlyContinue) } catch { }
    if (-not $line) { continue }
    $a = ($line.Trim() -split '\|')
    if ($a.Count -lt 3) { continue }
    if ($a[0] -notmatch '^\d{3}$') { continue }
    $code = 0; $sec = 0.0; $size = [int64]0
    [void][int]::TryParse($a[0], [ref]$code)
    [void][double]::TryParse($a[1], [ref]$sec)
    [void][int64]::TryParse($a[2], [ref]$size)
    if ($code -lt 200 -or $code -ge 500) { continue }
    if ($t.d -eq 'github.com' -and $size -lt 100000) { continue }
    # api 必须由 API 边缘直接应答：被 301 到主站说明钉错节点，API 客户端会拿到 HTML
    if ($t.d -eq 'api.github.com' -and $a.Count -ge 4 -and $a[3]) { continue }
    if ($a.Count -ge 4 -and $a[3]) {
        try {
            $rh = ([Uri]$a[3]).Host
            if ($rh -and $rh -ne $t.d) {
                # 合法跳转（www→主站、github.io→pages、github.blog→blog、npm→features/packages）放行；
                # 跳到非 GitHub 域名说明这条解析是污染的，直接废弃
                $owned = @('github.com', 'githubusercontent.com', 'github.io', 'github.blog',
                           'githubassets.com', 'ghcr.io', 'githubapp.com', 'github.dev')
                $isGh = $false
                foreach ($sfx in $owned) { if ($rh -eq $sfx -or $rh.EndsWith('.' + $sfx)) { $isGh = $true; break } }
                if (-not $isGh) { continue }
            }
        } catch { }
    }
    if (-not $probe.ContainsKey($t.d)) { $probe[$t.d] = New-Object System.Collections.ArrayList }
    $kbs = if ($sec -gt 0) { [math]::Round($size / 1024 / $sec, 0) } else { 0 }
    $null = $probe[$t.d].Add([pscustomobject]@{ ip = $t.ip; ms = [math]::Round($sec * 1000, 0); kbs = $kbs })
}
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue

$fixed = @{}
$unverified = New-Object System.Collections.Generic.List[string]
foreach ($d in @($map.Keys)) {
    $cands = @($map[$d])
    if ($probe.ContainsKey($d) -and $probe[$d].Count -gt 0) {
        if ($d -eq 'codeload.github.com') {
            $best = $probe[$d] | Sort-Object kbs -Descending | Select-Object -First 1
            if ($best.ip -ne $cands[0]) { $fixed[$d] = "$($cands[0])→$($best.ip)($($best.kbs)KB/s)" }
        } else {
            $best = $probe[$d] | Sort-Object ms | Select-Object -First 1
            if ($best.ip -ne $cands[0]) { $fixed[$d] = "$($cands[0])→$($best.ip)($($best.ms)ms)" }
        }
        $map[$d] = @($best.ip)
    } else {
        $map[$d] = @($cands[0]); $unverified.Add($d)
    }
}
Write-HostsBlock $map
if ($fixed.Count -gt 0) {
    Write-Host ("      已选优 {0} 个域名：{1}" -f $fixed.Count, (($fixed.GetEnumerator() | ForEach-Object { "$($_.Key) $($_.Value)" }) -join '; ')) -ForegroundColor Green
}
Write-Host ("      取数验证通过 {0}/{1}" -f ($map.Count - $unverified.Count), $map.Count)
if ($unverified.Count -gt 0) { Write-Host ("      未验证（保留原解析）：{0}" -f ($unverified -join ', ')) -ForegroundColor Yellow }

if ($OnlyHosts) { exit 0 }

Write-Host '[6/6] 自检'
$ok = $true
$tray = Get-Process 'GitHubSNI-Tray' -ErrorAction SilentlyContinue
if ($tray) { Write-Host "      托盘已运行（PID $($tray.Id)），右下角应有绿色 G 图标" -ForegroundColor Green }
else { Write-Host '      托盘未启动，见 运行日志.txt' -ForegroundColor Yellow; $ok = $false }
$proc = Get-CimInstance Win32_Process -Filter "Name='goodbyedpi.exe'" -ErrorAction SilentlyContinue
if ($proc) { Write-Host "      主程序在运行（PID $($proc.ProcessId)）" -ForegroundColor Green }
else { Write-Host '      主程序未起来，见 运行日志.txt / 错误输出.log' -ForegroundColor Yellow; $ok = $false }
$drv = Get-CimInstance Win32_SystemDriver -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like 'WinDivert*' -and $_.State -eq 'Running' -and $_.PathName -like '*GitHubSNI-Bypass*' }
if ($drv) { Write-Host "      驱动已加载：$($drv.Name)（从安装目录加载）" -ForegroundColor Green }
else { Write-Host '      驱动未加载，可能被安全软件或内核隔离拦截' -ForegroundColor Yellow; $ok = $false }

if ($ok) { Write-Host "`n安装完成。打开 https://github.com 验证。" -ForegroundColor Green }
else { Write-Host "`n安装完成但自检有异常，见上方提示。" -ForegroundColor Yellow }

$result = if ($ok) { 'OK' } else { 'WARN: 主程序或驱动未就绪' }
Set-Content -LiteralPath (Join-Path $Target '安装结果.txt') -Value $result -Encoding UTF8
exit 0


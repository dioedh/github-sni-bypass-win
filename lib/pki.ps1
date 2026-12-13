$script:CaCert = Join-Path $CaDir 'ca.crt'
$script:CaKey = Join-Path $CaDir 'ca.key'

function Test-CAInstalled {
    if (-not (Test-Path $CaCert)) { return $false }
    $c = New-Object Security.Cryptography.X509Certificates.X509Certificate2 $CaCert
    # 不用 Cert: 驱动器：非交互/受限会话里该 provider 可能未加载，会抛“找不到驱动器 Cert”
    $store = New-Object Security.Cryptography.X509Certificates.X509Store 'Root', 'LocalMachine'
    $hit = $false
    try {
        $store.Open('ReadOnly')
        foreach ($x in $store.Certificates) {
            if ($x.Thumbprint -eq $c.Thumbprint) { $hit = $true; break }
        }
    } finally { $store.Close() }
    return $hit
}

function Protect-CaKey {
    if (-not (Test-Path $CaKey)) { return }
    # 用内置 SID，避免中文系统账户名匹配不上；只留 Administrators 与 SYSTEM
    & icacls.exe $CaKey /inheritance:r /grant:r '*S-1-5-32-544:F' '*S-1-5-18:F' 2>&1 | Out-Null
}

function Install-CA {
    if (-not (Test-Path $CaCert)) { return $false }
    $c = New-Object Security.Cryptography.X509Certificates.X509Certificate2 $CaCert
    $store = New-Object Security.Cryptography.X509Certificates.X509Store 'Root', 'LocalMachine'
    try {
        $store.Open('ReadWrite')
        $present = $false
        foreach ($old in @($store.Certificates)) {
            if ($old.Thumbprint -eq $c.Thumbprint) { $present = $true; continue }
            if ($old.Subject -match 'github-sni-bypass') {
                $store.Remove($old)
                Write-Log ("移除旧 CA " + $old.Thumbprint)
            }
        }
        if (-not $present) {
            $store.Add($c)
            Write-Log ("CA 已入根 " + $c.Thumbprint)
        }
    } finally { $store.Close() }
    Protect-CaKey
    return $true
}

function Set-FirefoxPolicy {
    $ff = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\firefox.exe' -ErrorAction SilentlyContinue).'(default)'
    if (-not $ff -or -not (Test-Path $ff)) { return }
    $dir = Join-Path (Split-Path -Parent $ff) 'distribution'
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
    $json = '{"policies":{"Certificates":{"ImportEnterpriseRoots":true}}}'
    [IO.File]::WriteAllText((Join-Path $dir 'policies.json'), $json, (New-Object Text.UTF8Encoding($false)))
    Write-Log 'Firefox 企业根策略已写入'
}

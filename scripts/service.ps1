param([Parameter(Mandatory)][ValidateSet('start', 'stop', 'status', 'restart', 'repin')][string]$Action)
. (Join-Path $PSScriptRoot '..\lib\common.ps1')
. (Join-Path $PSScriptRoot '..\lib\hosts.ps1')
. (Join-Path $PSScriptRoot '..\lib\pki.ps1')
. (Join-Path $PSScriptRoot '..\lib\net.ps1')

$GhRp = Join-Path $Root 'bin\ghrp.exe'
$Ciadpi = Join-Path $Root 'bin\ciadpi.exe'
$Sentinel = Join-Path $PSScriptRoot 'sentinel.ps1'

function Start-Ciadpi {
    if (Get-ProcByExe $Ciadpi) { return $true }
    Start-Process -FilePath $Ciadpi -WindowStyle Hidden -ArgumentList @(
        '-i', '127.0.0.1', '-p', (Get-Cfg 'CIPORT' '1081'), '-r', '1+s:4') | Out-Null
    $ok = Wait-Port ([int](Get-Cfg 'CIPORT' '1081')) 6
    Write-Log ("ciadpi 启动：{0}" -f $(if ($ok) { 'OK' } else { '失败' }))
    return $ok
}

function Start-GhRp {
    if (Get-ProcByExe $GhRp) { return $true }
    $a = @('-addr', ('127.0.0.1:' + (Get-Cfg 'GHRP_PORT' '443')), '-ca', $CaDir,
        '-log', (Join-Path $Root 'log\ghrp.log'), '-allow', (Get-Cfg 'GHRP_ALLOW'),
        ('-seed "' + (Get-Cfg 'GHRP_SEED') + '"'),
        '-direct', (Get-Cfg 'GHRP_DIRECT' ''),
        '-socks', ('127.0.0.1:' + (Get-Cfg 'CIPORT' '1081')), '-pass=true')
    $h = Get-HintArg
    if ($h) { $a += @('-hint', ('"' + $h + '"')) }
    Start-Process -FilePath $GhRp -WindowStyle Hidden -ArgumentList $a | Out-Null
    $ok = Wait-Port ([int](Get-Cfg 'GHRP_PORT' '443')) 6
    Write-Log ("ghrp 启动：{0}" -f $(if ($ok) { 'OK' } else { '失败' }))
    return $ok
}

function Start-Sentinel {
    if (Get-PsByScript 'sentinel.ps1') { return $true }
    Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -WindowStyle Hidden `
        -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $Sentinel) | Out-Null
    Start-Sleep -Milliseconds 600
    return [bool](Get-PsByScript 'sentinel.ps1')
}

function Invoke-Start {
    if (-not (Test-Admin)) { throw '需要管理员权限' }
    Remove-Item $StopFlag -Force -ErrorAction SilentlyContinue
    & (Join-Path $PSScriptRoot 'hint.ps1') | Out-Null
    Write-Hosts
    Start-Ciadpi | Out-Null
    $g = Start-GhRp
    if ($g) { Install-CA | Out-Null }   # ghrp 首启会生成 CA，入根必须放在它之后
    # QUIC 规则要拉 api.github.com/meta，必须等 ghrp 起来后再下，否则冷启动必失败
    Set-QuicBlock
    Set-MssClamp
    Set-FirefoxPolicy
    Start-Sentinel | Out-Null
    Set-State $(if ($g) { 'running' } else { 'error' })
    return (Get-StatusObject)
}

function Invoke-Stop {
    if (-not (Test-Admin)) { throw '需要管理员权限' }
    New-Item -ItemType File $StopFlag -Force | Out-Null
    Stop-PsScript 'sentinel.ps1'
    Stop-ByExe $GhRp
    Stop-ByExe $Ciadpi
    Remove-Hosts
    Set-State 'stopped'
    Write-Log '已手动停止（哨兵不再自愈）'
    return (Get-StatusObject)
}

function Get-StatusObject {
    $port = [int](Get-Cfg 'GHRP_PORT' '443')
    $ci = [int](Get-Cfg 'CIPORT' '1081')
    return [pscustomobject]@{
        status = $(if ((Test-Port $port) -and (Get-ProcByExe $GhRp)) { 'running' } else { (Get-State).status })
        port443 = Test-Port $port
        ghrp = [bool](Get-ProcByExe $GhRp)
        ciadpi = [bool](Get-ProcByExe $Ciadpi)
        sentinel = [bool](Get-PsByScript 'sentinel.ps1')
        hosts = (Test-Path $HostsFile) -and ((Get-Content $HostsFile -Raw) -match [regex]::Escape($MarkB))
        caInStore = Test-CAInstalled
        domains = (Get-Domains).Count
        managed = (Test-HostsStrict).ok
        updated = (Get-Date).ToString('s')
    }
}

switch ($Action) {
    'start' { Invoke-Start | ConvertTo-Json -Compress }
    'stop' { Invoke-Stop | ConvertTo-Json -Compress }
    'status' { Get-StatusObject | ConvertTo-Json -Compress }
    'restart' { Invoke-Stop | Out-Null; Invoke-Start | ConvertTo-Json -Compress }
    'repin' { Invoke-Repin | ConvertTo-Json -Compress }
}

. (Join-Path $PSScriptRoot '..\lib\common.ps1')
. (Join-Path $PSScriptRoot '..\lib\hosts.ps1')
. (Join-Path $PSScriptRoot '..\lib\pki.ps1')
. (Join-Path $PSScriptRoot '..\lib\net.ps1')

$GhRp = Join-Path $Root 'bin\ghrp.exe'
$Ciadpi = Join-Path $Root 'bin\ciadpi.exe'
$Port = [int](Get-Cfg 'GHRP_PORT' '443')
$CiPort = [int](Get-Cfg 'CIPORT' '1081')
Write-Log '哨兵启动'

while (-not (Test-Path $StopFlag)) {
    try {
        if (-not (Test-Port $CiPort)) {
            Start-Process $Ciadpi -WindowStyle Hidden -ArgumentList @('-i', '127.0.0.1', '-p', "$CiPort", '-r', '1+s:4') | Out-Null
            Write-Log '哨兵：ciadpi 已拉起'
        }
        if (-not (Test-Port $Port)) {
            $a = @('-addr', "127.0.0.1:$Port", '-ca', $CaDir, '-log', (Join-Path $Root 'log\ghrp.log'),
                '-allow', (Get-Cfg 'GHRP_ALLOW'), ('-seed "' + (Get-Cfg 'GHRP_SEED') + '"'),
                '-direct', (Get-Cfg 'GHRP_DIRECT' ''),
                '-socks', "127.0.0.1:$CiPort", '-pass=true')
            $h = Get-HintArg
            if ($h) { $a += @('-hint', ('"' + $h + '"')) }
            Start-Process $GhRp -WindowStyle Hidden -ArgumentList $a | Out-Null
            Write-Log '哨兵：ghrp 已拉起'
        }
        if (-not (Test-HostsStrict).ok) { Write-Hosts; Write-Log '哨兵：hosts 已重写' }
        if (-not (Test-CAInstalled)) { Install-CA | Out-Null; Write-Log '哨兵：CA 已补导' }
        if (-not (Test-Path (Join-Path $Root 'data\hint.txt')) -or
            ((Get-Date) - (Get-Item (Join-Path $Root 'data\hint.txt')).LastWriteTime).TotalSeconds -ge 1800) {
            & (Join-Path $PSScriptRoot 'hint.ps1') | Out-Null
        }
    } catch { Write-Log ("哨兵异常：{0}" -f $_.Exception.Message) }
    Start-Sleep -Seconds 30
}
Write-Log '哨兵退出'

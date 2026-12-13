. (Join-Path $PSScriptRoot '..\lib\common.ps1')

if (-not (Test-Admin)) { throw '请以管理员身份运行 install.ps1' }

$ws = New-Object -ComObject WScript.Shell
$trayExe = Join-Path $Root 'tray\GitHubSNI-Tray.exe'
$startVbs = Join-Path $Root '启动.vbs'
$bootPs = Join-Path $Root 'tray\boot.ps1'

foreach ($pair in @(@('GitHub SNI Bypass（托盘）.lnk', $trayExe), @('启动加速.lnk', $startVbs))) {
    $lnk = $ws.CreateShortcut((Join-Path $Root $pair[0]))
    $lnk.TargetPath = $pair[1]
    $lnk.WorkingDirectory = $Root
    $lnk.IconLocation = "$trayExe,0"
    $lnk.Save()
}

$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
Remove-ItemProperty $run -Name 'GitHub SNI Bypass' -ErrorAction SilentlyContinue

& schtasks.exe /Create /TN 'GitHubSNI-Bypass-Win-Start' /TR ('powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $bootPs + '"') /SC ONLOGON /RL HIGHEST /F 2>&1 | Out-Null

if (-not (Get-Process GitHubSNI-Tray -ErrorAction SilentlyContinue)) {
    Start-Process $trayExe -WindowStyle Hidden
}

& (Join-Path $PSScriptRoot 'service.ps1') start | ConvertTo-Json -Compress
Write-Log '安装完成：快捷方式、开机自启、托盘均已就绪'

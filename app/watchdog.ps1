# GitHubSNI-Bypass 看门狗：每分钟确认托盘在跑；不在就清掉孤儿分片再拉起主任务
$ErrorActionPreference = 'SilentlyContinue'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
if (Test-Path (Join-Path $dir 'stop.flag')) { exit 0 }
if (Get-Process GitHubSNI-Tray) { exit 0 }
Get-Process goodbyedpi | Where-Object { $_.Path -like "$dir*" } | Stop-Process -Force
Start-Sleep -Milliseconds 800
Start-ScheduledTask -TaskName 'GitHubSNI-Bypass'
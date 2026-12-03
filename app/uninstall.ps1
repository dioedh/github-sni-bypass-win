# GitHub SNI Bypass for Windows —— 卸载
# 停任务、停进程、删 hosts 段、卸驱动服务、删安装目录，全部还原。

$ErrorActionPreference = 'SilentlyContinue'
$TaskName = 'GitHubSNI-Bypass'
$Target   = 'D:\实用软件\GitHubSNI-Bypass'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

Write-Host '[1/5] 停止计划任务'
Stop-ScheduledTask -TaskName $TaskName
Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
Unregister-ScheduledTask -TaskName 'GitHubSNI-Bypass-Watchdog' -Confirm:$false -ErrorAction SilentlyContinue

Write-Host '[2/5] 结束进程'
Get-Process 'GitHubSNI-Tray' -ErrorAction SilentlyContinue | Stop-Process -Force
Get-CimInstance Win32_Process -Filter "Name='goodbyedpi.exe'" | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 1

Write-Host '[3/5] 清理 hosts'
$HostsFile = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$Begin = '# >>> GitHubSNI-Bypass begin >>>'
$End   = '# <<< GitHubSNI-Bypass end <<<'
$bak = "$HostsFile.gsnib-bak"
$txt = ''
try { $txt = [IO.File]::ReadAllText($HostsFile) } catch { }
if ([string]::IsNullOrWhiteSpace($txt) -and (Test-Path -LiteralPath $bak)) {
    # hosts 已损坏（曾被写成 0 字节）时，用安装时留下的备份还原
    $txt = [IO.File]::ReadAllText($bak)
    Write-Host '      hosts 已损坏，从备份还原'
}
$txt = [regex]::Replace($txt, '(?s)\r?\n?' + [regex]::Escape($Begin) + '.*?(?:' + [regex]::Escape($End) + '|$)', '')
$out = $txt.TrimEnd() + "`r`n"
$tmp = "$HostsFile.gsnib-new"
[IO.File]::WriteAllText($tmp, $out, (New-Object Text.UTF8Encoding($false)))
try { [IO.File]::Replace($tmp, $HostsFile, $null) } catch { [IO.File]::Copy($tmp, $HostsFile, $true); Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
Remove-Item -LiteralPath $bak -Force -ErrorAction SilentlyContinue
ipconfig /flushdns | Out-Null

Write-Host '[4/5] 卸载驱动服务'
# 只删从本安装目录加载的那一个，别动其它软件自带的 WinDivert 驱动
Get-CimInstance Win32_SystemDriver -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like 'WinDivert*' -and $_.PathName -like '*GitHubSNI-Bypass*' } |
    ForEach-Object {
        & sc.exe stop $_.Name | Out-Null
        Start-Sleep -Milliseconds 500
        & sc.exe delete $_.Name | Out-Null
        Write-Host "      已卸载驱动服务：$($_.Name)"
    }

Write-Host '[5/5] 删除安装目录'
if ((Split-Path -Parent $MyInvocation.MyCommand.Path).TrimEnd('\') -ne $Target.TrimEnd('\')) {
    Remove-Item -LiteralPath $Target -Recurse -Force
} else {
    # 脚本正跑在安装目录里，先自删内容，目录留给系统回收
    Get-ChildItem -LiteralPath $Target -File | Remove-Item -Force
    Start-Process -WindowStyle Hidden -FilePath 'cmd.exe' `
        -ArgumentList '/c', "ping 127.0.0.1 -n 9 >nul & rmdir /s /q `"$Target`""
}

Write-Host "`n已卸载：任务、进程、hosts 段、驱动服务全部清理。" -ForegroundColor Green
Set-Content -LiteralPath (Join-Path $env:TEMP 'ghsni-uninstall.txt') -Value 'OK' -Encoding UTF8
exit 0

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$log = Join-Path $root 'log\boot.log'

try {
    & (Join-Path $root 'scripts\service.ps1') start | Out-Null
} catch {
    ("[{0}] 启动失败：{1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $_.Exception.Message) |
        Add-Content -Path $log -Encoding UTF8
}

try {
    if (-not (Get-Process GitHubSNI-Tray -ErrorAction SilentlyContinue)) {
        Start-Process (Join-Path $root 'tray\GitHubSNI-Tray.exe') -WindowStyle Hidden
    }
} catch {
    ("[{0}] 托盘启动失败：{1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $_.Exception.Message) |
        Add-Content -Path $log -Encoding UTF8
}

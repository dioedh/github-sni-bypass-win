# 一键重建：托盘 -> payload -> 安装器
# 依赖系统自带的 .NET Framework 4 编译器，不需要额外装工具链

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot      # 仓库根
$src  = Join-Path $root 'src'
$app  = Join-Path $root 'app'
$dist = Join-Path $root 'dist'
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

New-Item -ItemType Directory -Force -Path $dist | Out-Null

Write-Host '[1/3] 编译托盘程序'
& $csc /nologo /target:winexe /optimize+ /platform:x64 "/out:$app\GitHubSNI-Tray.exe" "$src\Tray.cs" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll
if ($LASTEXITCODE -ne 0) { throw '托盘编译失败' }

Write-Host '[2/3] 生成 payload.zip'
& python "$src\make_payload.py" $app "$src\payload.zip"
if ($LASTEXITCODE -ne 0) { throw 'payload 生成失败' }

Write-Host '[3/3] 编译安装器'
& $csc /nologo /target:winexe /optimize+ /platform:x64 "/out:$dist\GitHubSNI-Bypass-Setup.exe" "$src\Setup.cs" `
    "/win32manifest:$src\app.manifest" "/resource:$src\payload.zip,payload.zip" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll
if ($LASTEXITCODE -ne 0) { throw '安装器编译失败' }

Remove-Item "$src\payload.zip" -Force -ErrorAction SilentlyContinue
Write-Host "完成：$dist\GitHubSNI-Bypass-Setup.exe"

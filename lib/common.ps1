$ErrorActionPreference = 'Stop'

$script:Root = Split-Path -Parent $PSScriptRoot
$script:ConfFile = Join-Path $Root 'conf\config.conf'
$script:LogFile = Join-Path $Root 'log\运行日志.txt'
$script:StateFile = Join-Path $Root 'data\state.json'
$script:StopFlag = Join-Path $Root 'data\run\stop.flag'
$script:CaDir = Join-Path $Root 'data\ca'
$script:GhRpExe = Join-Path $Root 'bin\ghrp.exe'

foreach ($d in @($Root, (Join-Path $Root 'log'), (Join-Path $Root 'data'), (Join-Path $Root 'data\run'))) {
    if (-not (Test-Path $d)) { New-Item -ItemType Directory -Force $d | Out-Null }
}

function Get-Cfg([string]$Key, [string]$Default = '') {
    if (-not (Test-Path $ConfFile)) { return $Default }
    $line = Get-Content $ConfFile -Encoding UTF8 | Where-Object { $_ -match ("^\s*" + [regex]::Escape($Key) + "=") } | Select-Object -First 1
    if (-not $line) { return $Default }
    $v = ($line -replace ("^\s*" + [regex]::Escape($Key) + "="), '').Trim()
    if ($v.Length -ge 2 -and $v.StartsWith('"') -and $v.EndsWith('"')) { $v = $v.Substring(1, $v.Length - 2) }
    return $v
}

function Get-List([string]$Key) {
    $v = Get-Cfg $Key
    if (-not $v) { return @() }
    return @($v -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

function Write-Log([string]$Msg) {
    $line = "{0}  {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Msg
    try { Add-Content -LiteralPath $LogFile -Value $line -Encoding UTF8 } catch {}
}

function Test-Port([int]$Port) {
    $c = New-Object Net.Sockets.TcpClient
    try {
        $ar = $c.BeginConnect('127.0.0.1', $Port, $null, $null)
        if (-not $ar.AsyncWaitHandle.WaitOne(700)) { return $false }
        $c.EndConnect($ar); return $true
    } catch { return $false } finally { $c.Close() }
}

function Wait-Port([int]$Port, [int]$Seconds = 6) {
    $n = [int]($Seconds * 10)
    for ($i = 0; $i -lt $n; $i++) { if (Test-Port $Port) { return $true }; Start-Sleep -Milliseconds 100 }
    return $false
}

function Get-ProcByExe([string]$Exe) {
    $full = [IO.Path]::GetFullPath($Exe)
    return @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $full })
}

function Get-PsByScript([string]$Name) {
    return @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -match [regex]::Escape($Name) })
}

function Stop-ByExe([string]$Exe) {
    foreach ($p in Get-ProcByExe $Exe) { try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {} }
}

function Stop-PsScript([string]$Name) {
    foreach ($p in Get-PsByScript $Name) { try { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue } catch {} }
}

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $pr = New-Object Security.Principal.WindowsPrincipal $id
    return $pr.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Set-State([string]$Status) {
    [pscustomobject]@{ status = $Status; updated = (Get-Date).ToString('s') } |
        ConvertTo-Json | Set-Content -LiteralPath $StateFile -Encoding UTF8
}

function Get-State {
    if (Test-Path $StateFile) {
        try { return (Get-Content $StateFile -Raw -Encoding UTF8 | ConvertFrom-Json) } catch {}
    }
    return [pscustomobject]@{ status = 'stopped'; updated = '' }
}

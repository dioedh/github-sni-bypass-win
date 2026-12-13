$script:HostsFile = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$script:MarkB = '# >>> GitHubSNI-Bypass begin >>>'
$script:MarkE = '# <<< GitHubSNI-Bypass end <<<'
$script:HostsOrig = Join-Path $Root 'data\hosts.orig'

function Get-Domains {
    $f = Join-Path $Root 'conf\github-hosts.txt'
    if (-not (Test-Path $f)) { return @(Get-List 'GHRP_DOMAINS') }
    return @(Get-Content $f -Encoding UTF8 | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -notmatch '^#' })
}

function Get-HostsClean([string]$Raw) {
    $pattern = '(?s)\r?\n?' + [regex]::Escape($MarkB) + '.*?' + [regex]::Escape($MarkE) + '\r?\n?'
    return [regex]::Replace($Raw, $pattern, '')
}

function Write-Hosts {
    if (-not (Test-Path $HostsOrig)) { Copy-Item $HostsFile $HostsOrig -Force }
    $raw = [IO.File]::ReadAllText($HostsFile)
    $clean = (Get-HostsClean $raw).TrimEnd()
    $lines = @($MarkB)
    foreach ($d in Get-Domains) { $lines += "127.0.0.1`t$d" }
    $lines += $MarkE
    [IO.File]::WriteAllText($HostsFile, ($clean + "`r`n`r`n" + ($lines -join "`r`n") + "`r`n"), (New-Object Text.UTF8Encoding($false)))
    Write-Log ("hosts 已写入 {0} 个受管域" -f (Get-Domains).Count)
}

function Remove-Hosts {
    $raw = [IO.File]::ReadAllText($HostsFile)
    [IO.File]::WriteAllText($HostsFile, ((Get-HostsClean $raw).TrimEnd() + "`r`n"), (New-Object Text.UTF8Encoding($false)))
    Write-Log 'hosts 段已移除'
}

function Test-HostsStrict {
    $raw = [IO.File]::ReadAllText($HostsFile)
    if ($raw -notmatch [regex]::Escape($MarkB)) { return [pscustomobject]@{ ok = $false; missing = @('段缺失') } }
    $missing = @()
    foreach ($d in Get-Domains) {
        if ($raw -notmatch ("(?m)^\s*127\.0\.0\.1\s+" + [regex]::Escape($d) + "\s*$")) { $missing += $d }
    }
    return [pscustomobject]@{ ok = ($missing.Count -eq 0); missing = $missing }
}

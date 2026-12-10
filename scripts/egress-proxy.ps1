#Requires -Version 7.4
<#
.SYNOPSIS
  The agents' egress proxy (compose service egress-proxy): bring it up, reload the owner allowlist, check it.

.DESCRIPTION
  Agent containers run on the internal network `aiboard-agents`; this allowlist proxy is their only way out (docs/DockerSandbox.md,
  "Network and limits"). scripts/start.ps1 runs `up` for you. Run it by hand after editing the owner allowlist (`reconfigure`).
    up           create the owner dir, check the owner file, refuse a foreign container of the same name, start the proxy
                 (compose profile `agents`), test the configuration, rotate a large access log, attach the proxy to llm-net
                 when that network exists (local Qwen)
    reconfigure  check the owner file, test the config, tell squid to reload
    rotate       rotate the access log now (squid keeps 5 old files)
    status       print the proxy state and networks; exit 1 when it is not usable
  The owner dir (default ~/.aiboard/egress) is mounted read-only as a directory; allowlist.txt in it is optional.
  Owner file rules: one host name per line, at least two labels (example.com, or .example.com for the domain and its subdomains),
  an alphabetic last label, no IP addresses, no bare public suffix (.com, co.uk). A line that overlaps a shipped entry
  (api.anthropic.com vs .anthropic.com) is harmless: squid starts and reloads fine with it.
  The proxy mounts its configuration (docker/egress-proxy) from the checkout that ran `up`.
  Never run `docker compose down` while the proxy is attached to llm-net: detach it first (`docker network disconnect llm-net aiboard-egress-proxy`).

.PARAMETER Action
  up | reconfigure | rotate | status
.PARAMETER Dir
  Owner egress directory. Default: ~/.aiboard/egress.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)][ValidateSet('up', 'reconfigure', 'rotate', 'status')][string]$Action = 'up',
    [string]$Dir
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$name = 'aiboard-egress-proxy'
$logRotateBytes = 50MB
if (-not $Dir) { $Dir = Join-Path (Join-Path $HOME '.aiboard') 'egress' }

function Stop-Script([string]$text) { Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

# Two-label names whose first label is one of these under a two-letter country code are public suffixes (co.uk, com.au, ...).
$script:SuffixSlds = @('co', 'com', 'org', 'net', 'gov', 'edu', 'ac', 'or', 'ne', 'go', 'ltd', 'plc', 'sch')

function Get-HostLineProblem([string]$line) {
    # Returns a reason the line is not an acceptable host entry, or $null.
    $t = $line.Trim()
    $bare = $t.TrimStart('.')
    if ($t.StartsWith('..')) { return 'starts with more than one dot' }
    $labels = $bare.Split('.')
    if ($labels.Count -lt 2) { return 'needs at least two labels (example.com); a bare top-level name would allow a whole TLD' }
    foreach ($l in $labels) {
        if ($l -notmatch '^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$') { return "label '$l' is not a valid host name label (IP literals, ports, paths and wildcards are not allowed)" }
    }
    if ($labels[-1] -notmatch '^[A-Za-z]{2,}$') { return 'the last label must be alphabetic (IP addresses are not allowed)' }
    if ($labels.Count -eq 2 -and $labels[-1].Length -eq 2 -and $script:SuffixSlds -contains $labels[0].ToLowerInvariant()) {
        return "'$bare' is a public suffix; name the site (example.$bare)"
    }
    return $null
}

function Test-OwnerFile([string]$path) {
    # A bad file would make squid refuse to start or reload, or allow far more than intended.
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes.Length -gt 262144) { Stop-Script "$path is larger than 256 KB." }
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        Stop-Script "$path starts with a byte order mark. Save it as UTF-8 without BOM (PowerShell 7: Set-Content -Encoding utf8NoBOM)."
    }
    if ($bytes -contains 0) { Stop-Script "$path contains NUL bytes (saved as UTF-16?). Save it as UTF-8 without BOM." }
    $n = 0
    foreach ($line in ([Text.Encoding]::UTF8.GetString($bytes) -split "`r?`n")) {
        $n++
        $t = $line.Trim()
        if ($t -eq '' -or $t.StartsWith('#')) { continue }
        $problem = Get-HostLineProblem $t
        if ($problem) { Stop-Script "$path line ${n}: '$t': $problem." }
    }
}

function Get-OwnerFile {
    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    $file = Join-Path $Dir 'allowlist.txt'
    if (-not (Test-Path -LiteralPath $file)) { [IO.File]::WriteAllText($file, '# Extra hosts agents may reach over HTTPS, one per line (.example.com = the domain and subdomains). Then: pwsh scripts/egress-proxy.ps1 reconfigure' + "`n") }
    Test-OwnerFile $file
    return $file
}

function Get-ProxyNetworks {
    $json = docker inspect $name --format '{{json .NetworkSettings.Networks}}' 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $json) { return $null }
    return @(($json | ConvertFrom-Json).PSObject.Properties.Name)
}

function Invoke-SquidParse {
    $out = docker exec -u proxy $name squid -k parse 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0 -or ($out -match '(?i)\b(FATAL|ERROR)\b')) {
        $out | Select-Object -Last 15 | ForEach-Object { Write-Host "    $_" }
        Stop-Script "squid rejects the configuration (docker exec -u proxy $name squid -k parse)."
    }
}

function Invoke-LogRotate([switch]$Force) {
    $size = docker exec -u proxy $name stat -c %s /var/log/squid/access.log 2>$null
    if ($LASTEXITCODE -ne 0) { if ($Force) { Stop-Script 'Could not read the access log.' } else { return } }
    if ($Force -or [int64]$size -gt $logRotateBytes) {
        docker exec -u proxy $name squid -k rotate 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { Stop-Script 'squid -k rotate failed.' }
        Write-Host '    Access log rotated.'
    }
}

switch ($Action) {
    'up' {
        if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Stop-Script 'docker not found.' }
        docker info *> $null
        if ($LASTEXITCODE -ne 0) { Stop-Script 'Docker is not running.' }
        $null = Get-OwnerFile
        $project = docker inspect $name --format '{{index .Config.Labels "com.docker.compose.project"}}' 2>$null
        if ($LASTEXITCODE -eq 0 -and $project -ne 'task-board') {
            $from = if ($project) { "compose project '$project'" } else { 'no compose project' }
            Stop-Script "A container named $name already exists ($from). Remove it first: docker rm -f $name (an old spike stack: docker compose -p aiboard-egress-spike down)."
        }
        $env:AIBOARD_EGRESS_DIR = $Dir
        Push-Location $root
        try {
            $out = docker compose --profile agents up -d --wait --wait-timeout 60 egress-proxy 2>&1 | ForEach-Object { "$_" }
            if ($LASTEXITCODE -ne 0) {
                $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
                docker logs --tail 20 $name 2>&1 | ForEach-Object { Write-Host "    $_" }
                Stop-Script 'The egress proxy did not start.'
            }
        }
        finally { Pop-Location }
        # The final gate: the running proxy must accept its own configuration (owner file included).
        Invoke-SquidParse
        Invoke-LogRotate
        # Compose recreates the container when the owner dir path changed, so the mount is always the one we checked.
        if ((docker network ls --filter name=^llm-net$ --format '{{.Name}}') -eq 'llm-net') {
            if ((Get-ProxyNetworks) -notcontains 'llm-net') {
                docker network connect llm-net $name 2>&1 | Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Warning 'Could not attach the proxy to llm-net; docker-claude-qwen will not reach the local model.' }
                else { Write-Host '    Attached the egress proxy to llm-net (local Qwen).' }
            }
        }
        Write-Host "    Egress proxy running. Owner allowlist: $(Join-Path $Dir 'allowlist.txt')"
        $global:LASTEXITCODE = 0   # a non-fatal warning above must not leak a non-zero code to callers (start.ps1)
        exit 0
    }
    'reconfigure' {
        $null = Get-OwnerFile
        Invoke-SquidParse
        docker exec -u proxy $name squid -k reconfigure 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { Stop-Script 'squid -k reconfigure failed. Is the proxy running? (pwsh scripts/egress-proxy.ps1 up)' }
        Write-Host '    Egress proxy reloaded.'
    }
    'rotate' { Invoke-LogRotate -Force }
    'status' {
        $nets = Get-ProxyNetworks
        if ($null -eq $nets) { Stop-Script "$name does not exist. Run: pwsh scripts/egress-proxy.ps1 up" }
        $running = docker inspect $name --format '{{.State.Running}}'
        Write-Host "    running: $running; networks: $($nets -join ', ')"
        if ($running -ne 'true' -or $nets -notcontains 'aiboard-agents') { exit 1 }
    }
}
exit 0

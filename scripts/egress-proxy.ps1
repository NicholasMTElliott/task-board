#Requires -Version 7.4
<#
.SYNOPSIS
  The agents' egress proxy (compose service egress-proxy): bring it up, reload the owner allowlist, check it.

.DESCRIPTION
  Agent containers run on the internal network `aiboard-agents`; this allowlist proxy is their only way out (docs/DockerSandbox.md,
  "Network and limits"). scripts/start.ps1 runs `up` for you. Run it by hand after editing the owner allowlist (`reconfigure`).
    up           create the owner dir, check the owner file, refuse a foreign container of the same name, start the proxy,
                 attach it to llm-net when that network exists (local Qwen)
    reconfigure  check the owner file, test the config, tell squid to reload
    status       print the proxy state and networks; exit 1 when it is not usable
  The owner dir (default ~/.aiboard/egress) is mounted read-only as a directory; allowlist.txt in it is optional.
  Never run `docker compose down` while the proxy is attached to llm-net: detach it first (`docker network disconnect llm-net aiboard-egress-proxy`).

.PARAMETER Action
  up | reconfigure | status
.PARAMETER Dir
  Owner egress directory. Default: ~/.aiboard/egress.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)][ValidateSet('up', 'reconfigure', 'status')][string]$Action = 'up',
    [string]$Dir
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$name = 'aiboard-egress-proxy'
if (-not $Dir) { $Dir = Join-Path (Join-Path $HOME '.aiboard') 'egress' }

function Stop-Script([string]$text) { Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

function Test-OwnerFile([string]$path) {
    # Returns after printing the problem and exiting; a bad file would make squid refuse to start or reload.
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
        if ($t -notmatch '^\.?[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$') {
            Stop-Script "$path line ${n}: '$t' is not a host name. One host per line (example.com, or .example.com for the domain and its subdomains)."
        }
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
            $out = docker compose up -d --wait --wait-timeout 60 egress-proxy 2>&1 | ForEach-Object { "$_" }
            if ($LASTEXITCODE -ne 0) {
                $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
                docker logs --tail 20 $name 2>&1 | ForEach-Object { Write-Host "    $_" }
                Stop-Script 'The egress proxy did not start.'
            }
        }
        finally { Pop-Location }
        # Compose recreates the container when the owner dir path changed, so the mount is always the one we checked.
        if ((docker network ls --filter name=^llm-net$ --format '{{.Name}}') -eq 'llm-net') {
            if ((Get-ProxyNetworks) -notcontains 'llm-net') {
                docker network connect llm-net $name 2>&1 | Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Warning 'Could not attach the proxy to llm-net; docker-claude-qwen will not reach the local model.' }
                else { Write-Host '    Attached the egress proxy to llm-net (local Qwen).' }
            }
        }
        Write-Host "    Egress proxy running. Owner allowlist: $(Join-Path $Dir 'allowlist.txt')"
    }
    'reconfigure' {
        $null = Get-OwnerFile
        docker exec -u proxy $name squid -k parse 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { Stop-Script 'squid rejects the configuration (docker exec -u proxy aiboard-egress-proxy squid -k parse). Not reloaded.' }
        docker exec -u proxy $name squid -k reconfigure 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { Stop-Script 'squid -k reconfigure failed. Is the proxy running? (pwsh scripts/egress-proxy.ps1 up)' }
        Write-Host '    Egress proxy reloaded.'
    }
    'status' {
        $nets = Get-ProxyNetworks
        if ($null -eq $nets) { Stop-Script "$name does not exist. Run: pwsh scripts/egress-proxy.ps1 up" }
        $running = docker inspect $name --format '{{.State.Running}}'
        Write-Host "    running: $running; networks: $($nets -join ', ')"
        if ($running -ne 'true' -or $nets -notcontains 'aiboard-agents') { exit 1 }
    }
}

#Requires -Version 7.4
<#
.SYNOPSIS
  The agents' way out: the egress proxy and the model gateway (compose services egress-proxy and model-gw), plus the web tool
  services (tool-gw, web-reader, searxng).

.DESCRIPTION
  Agent containers run on the internal network `aiboard-agents` (docs/DockerSandbox.md, "Network and limits"). Two services are
  their only ways out:
    - egress-proxy: an allowlist proxy for HTTPS to a few hosts (OpenAI, npm/NuGet/PyPI, your own additions).
    - model-gw: the model gateway (P3-b). Claude calls go only through it; agents never hold the real Claude token.
  scripts/start.ps1 runs `up` for you. Run `reconfigure` by hand after editing the owner allowlist or replacing claude.env.
    up           create the owner dir, check the owner file, refuse a foreign container of the same name, start the proxy
                 (compose profile `agents`), recreate it when it runs an old policy (docker/egress-proxy/policy-version), test the
                 configuration, reload squid, rotate a large access log, attach the proxy to llm-net when that network exists
                 (local Qwen). Then the gateway: creates ~/.aiboard/model-gw.key when missing, builds the gateway image when its
                 source changed, starts it. The gateway starts only when ~/.aiboard/claude.env exists (a missing secret source
                 makes Docker create a folder there); without it you get a warning and Claude runs wait.
                 Then the web tools (P3-3): creates ~/.aiboard/tools.key and ~/.aiboard/web-reader.key when missing, creates the
                 internal network aiboard-tools, builds the tool gateway and web reader images when their source changed, pulls the
                 pinned SearXNG image when missing, starts SearXNG, the web reader and the tool gateway (in that order). A failure
                 there is a warning: Claude runs without web tools keep working.
    reconfigure  check the owner file, test the config, tell squid to reload, restart the gateway (it reads claude.env and the
                 key only at start: run this after replacing claude.env), recreate the web tool services
    rotate       rotate the access log now (squid keeps 5 old files)
    rotate-key   replace the run-token key and restart the gateway. Running agents lose their tokens: refuses while agent
                 containers run unless -Force
    status       print the proxy, gateway and web tool states; exit 1 when the proxy is not usable, the gateway is not healthy while
                 claude.env exists, or a web tool service is not healthy
    check        validate the owner allowlist only (no Docker)
  The owner dir (default ~/.aiboard/egress) is mounted read-only as a directory; allowlist.txt in it is optional.
  Owner file rules: one host name per line, at least two labels (example.com, or .example.com for the domain and its subdomains),
  an alphabetic last label, no IP addresses, no bare public suffix (.com, co.uk), and no Anthropic host (anthropic.com, claude.ai,
  claude.com and their subdomains: Claude goes through the model gateway). A line that overlaps a shipped entry is harmless.
  Secret files (never printed): ~/.aiboard/claude.env (AIBOARD_CLAUDE_TOKEN_FILE), ~/.aiboard/model-gw.key (AIBOARD_MODEL_GW_KEY_FILE),
  ~/.aiboard/tools.key (AIBOARD_TOOLS_KEY_FILE, signs tool tokens), ~/.aiboard/web-reader.key (AIBOARD_WEB_READER_KEY_FILE, the header key
  between tool-gw and web-reader).
  The proxy mounts its configuration (docker/egress-proxy) from the checkout that ran `up`.
  Never run `docker compose down` while the proxy is attached to llm-net: detach it first (`docker network disconnect llm-net aiboard-egress-proxy`).

.PARAMETER Action
  up | reconfigure | rotate | rotate-key | status | check
.PARAMETER Dir
  Owner egress directory. Default: ~/.aiboard/egress.
.PARAMETER Force
  rotate-key: go ahead while agent containers run. up/reconfigure: go ahead with a recreate (missing slot networks, another policy)
  while agent containers run; they lose their proxy and gateways.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)][ValidateSet('up', 'reconfigure', 'rotate', 'rotate-key', 'status', 'check')][string]$Action = 'up',
    [string]$Dir,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$name = 'aiboard-egress-proxy'
$gatewayName = 'aiboard-model-gw'
$gatewayImage = 'aiboard-model-gw:local'
$logRotateBytes = 50MB
$aiboardHome = Join-Path $HOME '.aiboard'
if (-not $Dir) { $Dir = Join-Path $aiboardHome 'egress' }

function Stop-Script([string]$text) { Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

# Two-label names whose first label is one of these under a two-letter country code are public suffixes (co.uk, com.au, ...).
$script:SuffixSlds = @('co', 'com', 'org', 'net', 'gov', 'edu', 'ac', 'or', 'ne', 'go', 'ltd', 'plc', 'sch')

# Claude goes through the model gateway (P3-b): an owner entry for these hosts would reopen a direct route.
$script:ClaudeDomains = @('anthropic.com', 'claude.ai', 'claude.com')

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
    $lower = $bare.ToLowerInvariant()
    foreach ($d in $script:ClaudeDomains) {
        if ($lower -eq $d -or $lower.EndsWith(".$d")) { return "it names an Anthropic host; remove it. Claude goes through the model gateway (P3-b)" }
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

function Invoke-SquidReload {
    docker exec -u proxy $name squid -k reconfigure 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { Stop-Script 'squid -k reconfigure failed. Is the proxy running? (pwsh scripts/egress-proxy.ps1 up)' }
    # Squid accepted the config (parse ran first) and re-read it: record the version it now runs, off the bind mount.
    docker exec -u proxy $name sh -c 'cp /etc/aiboard/proxy/policy-version /run/aiboard-policy-applied' 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { Stop-Script 'Could not record the applied policy version in the proxy.' }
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

# --- policy version: the running proxy must carry the policy this checkout expects (A1) ---

function Get-PolicyVersion { return (Get-Content -Raw -LiteralPath (Join-Path $root 'docker/egress-proxy/policy-version')).Trim() }

function Get-RunningPolicyVersion {
    # The version squid applied (written by the container start and by Invoke-SquidReload), not the bind-mounted file.
    $v = docker exec $name cat /run/aiboard-policy-applied 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return ("$v").Trim()
}

# --- secret files (never printed) ---

function Get-ClaudeTokenPath {
    if ($env:AIBOARD_CLAUDE_TOKEN_FILE) { return $env:AIBOARD_CLAUDE_TOKEN_FILE }
    return Join-Path $aiboardHome 'claude.env'
}

function Get-KeyPath {
    if ($env:AIBOARD_MODEL_GW_KEY_FILE) { return $env:AIBOARD_MODEL_GW_KEY_FILE }
    return Join-Path $aiboardHome 'model-gw.key'
}

function New-KeyText {
    $b = [byte[]]::new(32)
    [Security.Cryptography.RandomNumberGenerator]::Fill($b)
    return [Convert]::ToBase64String($b).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Get-KeyFileProblem([string]$path) {
    if (Test-Path -LiteralPath $path -PathType Container) { return 'the path is a folder, not a file' }
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes.Length -ne 43) { return 'the file must hold exactly 43 characters (A-Z a-z 0-9 _ -), no BOM and no line end' }
    if ([Text.Encoding]::ASCII.GetString($bytes) -cnotmatch '\A[A-Za-z0-9_-]{43}\z') { return 'the file must hold exactly 43 characters (A-Z a-z 0-9 _ -), no BOM and no line end' }
    return $null
}

function Write-KeyFile([string]$path, [string]$text) {
    # Folder 0700 when this call creates it; the file is world-readable inside it because the gateway runs as a non-root
    # user and must read it (same trade as the database password file, D22). Written beside the target, then moved over it.
    $dir = Split-Path -Parent $path
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir | Out-Null
        if (-not $IsWindows) { [IO.File]::SetUnixFileMode($dir, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) }
    }
    $tmp = "$path.new"
    [IO.File]::WriteAllText($tmp, $text)
    if (-not $IsWindows) {
        [IO.File]::SetUnixFileMode($tmp, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::OtherRead)
    }
    Move-Item -LiteralPath $tmp -Destination $path -Force
}

function Test-KeyFolderMode([string]$path) {
    # The key file itself is 0644 (the non-root gateway must read it), so the folder is what keeps other users out.
    if ($IsWindows) { return }
    $dir = Split-Path -Parent $path
    try {
        $mode = [IO.File]::GetUnixFileMode($dir)
        $others = [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::GroupWrite -bor [IO.UnixFileMode]::GroupExecute -bor
            [IO.UnixFileMode]::OtherRead -bor [IO.UnixFileMode]::OtherWrite -bor [IO.UnixFileMode]::OtherExecute
        if (($mode -band $others) -ne 0) {
            Write-Warning "$dir is accessible to other users ($mode); the run-token key inside it is world-readable. Other users could mint agent tokens. Fix: chmod 700 '$dir'"
        }
    }
    catch { Write-Warning "Could not check the permissions of $dir ($($_.Exception.GetType().Name))." }
}

function Initialize-KeyFile {
    $path = Get-KeyPath
    if (-not (Test-Path -LiteralPath $path)) {
        Write-KeyFile $path (New-KeyText)
        Write-Host "    Created the run-token key: $path"
        Test-KeyFolderMode $path
        return $path
    }
    Test-KeyFolderMode $path
    $problem = Get-KeyFileProblem $path
    if ($problem) { Stop-Script "$path cannot be used: $problem. Delete it and run this script again to create a new one (running agents lose their tokens)." }
    return $path
}

# --- model gateway ---

function Get-GatewaySourceHash { return Get-SourceHash @('lambda/src/TaskBoard.ModelGateway', 'lambda/src/TaskBoard.RunTokens') 'docker/model-gw/Dockerfile' }

function Get-SourceHash([string[]]$dirs, [string]$dockerfile) {
    # Hash of everything an image is built from: its project, the run-token library and the Dockerfile.
    $files = @()
    foreach ($d in $dirs) {
        $files += Get-ChildItem -LiteralPath (Join-Path $root $d) -Recurse -File | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
    }
    $files += Get-Item -LiteralPath (Join-Path $root $dockerfile)
    $lines = $files | ForEach-Object {
        $rel = [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/')
        # Line ends differ between a Windows and a Linux checkout; hash the text without CR.
        $text = [IO.File]::ReadAllText($_.FullName).Replace("`r", '')
        $sha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text)))
        "$rel $sha"
    } | Sort-Object -CaseSensitive
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($lines -join "`n")))).Substring(0, 32).ToLowerInvariant()
}

function Get-GatewayState {
    # 'running healthy', 'running starting', 'exited none', or $null when the container does not exist.
    $s = docker inspect $gatewayName --format '{{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return "$s".Trim()
}

function Test-GatewayStale([string[]]$files) {
    # The gateway reads its secret files only at start: a file newer than the container's start means it runs old secrets.
    $started = docker inspect $gatewayName --format '{{.State.StartedAt}}' 2>$null
    if ($LASTEXITCODE -ne 0) { return $false }
    $at = [DateTimeOffset]::Parse("$started".Trim(), [Globalization.CultureInfo]::InvariantCulture)
    foreach ($f in $files) { if ((Get-Item -LiteralPath $f).LastWriteTimeUtc -gt $at.UtcDateTime) { return $true } }
    return $false
}

function Start-Gateway([switch]$Recreate) {
    $tokenPath = Get-ClaudeTokenPath
    if (-not (Test-Path -LiteralPath $tokenPath -PathType Leaf)) {
        Write-Warning "Claude runs need $tokenPath (docs/DockerSandbox.md, 'Model gateway'); the model gateway is not started."
        return
    }
    $keyPath = Initialize-KeyFile
    $project = docker inspect $gatewayName --format '{{index .Config.Labels "com.docker.compose.project"}}' 2>$null
    if ($LASTEXITCODE -eq 0 -and $project -ne 'task-board') {
        $from = if ($project) { "compose project '$project'" } else { 'no compose project' }
        Stop-Script "A container named $gatewayName already exists ($from). Remove it first: docker rm -f $gatewayName"
    }
    # The same paths compose mounts, so the files checked here are the files the gateway reads.
    $env:AIBOARD_CLAUDE_TOKEN_FILE = $tokenPath
    $env:AIBOARD_MODEL_GW_KEY_FILE = $keyPath
    $policy = Get-PolicyVersion
    $source = Get-GatewaySourceHash
    $env:AIBOARD_POLICY_VERSION = $policy
    $env:AIBOARD_MODEL_GW_SOURCE = $source
    Push-Location $root
    try {
        $haveSource = docker image inspect $gatewayImage --format '{{index .Config.Labels "aiboard.source"}}' 2>$null
        $havePolicy = docker image inspect $gatewayImage --format '{{index .Config.Labels "aiboard.policy-version"}}' 2>$null
        if ($LASTEXITCODE -ne 0 -or "$haveSource".Trim() -ne $source -or "$havePolicy".Trim() -ne $policy) {
            Write-Host '    Building the model gateway image...'
            $out = docker compose --profile agents build model-gw 2>&1 | ForEach-Object { "$_" }
            if ($LASTEXITCODE -ne 0) {
                $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
                Stop-Script 'The model gateway image did not build.'
            }
        }
        $flags = @('--profile', 'agents', 'up', '-d', '--no-deps', '--wait', '--wait-timeout', '90')
        if ($Recreate -or (Test-GatewayStale @($tokenPath, $keyPath))) { $flags += '--force-recreate' }
        $out = docker compose @flags model-gw 2>&1 | ForEach-Object { "$_" }
        if ($LASTEXITCODE -ne 0) {
            $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
            docker logs --tail 20 $gatewayName 2>&1 | ForEach-Object { Write-Host "    $_" }
            Stop-Script 'The model gateway did not become healthy. A healthy gateway needs a valid claude.env and model-gw.key (on Linux both readable by the gateway user).'
        }
    }
    finally { Pop-Location }
    $missing = @(Get-SlotsMissingFrom $gatewayName)
    if ($missing.Count -gt 0) { Stop-Script "The model gateway is not attached to $($missing.Count) slot network(s) ($($missing[0]) ...). Recreate it: pwsh scripts/egress-proxy.ps1 reconfigure" }
    Write-Host "    Model gateway running ($gatewayName)."
}

# --- tool services (P3-3): tool-gw, web-reader, searxng ---

$toolsNetwork = 'aiboard-tools'
$searxngImage = 'searxng/searxng@sha256:67af0a37a3c4e391971a4926940070a1716b28100922ca4275e759d650391c9e'
# Start order matters: the gateway's health needs the reader, the reader's needs SearXNG.
$toolServices = @(
    @{ Service = 'searxng'; Container = 'aiboard-searxng' },
    @{ Service = 'web-reader'; Container = 'aiboard-web-reader' },
    @{ Service = 'tool-gw'; Container = 'aiboard-tool-gw' }
)

function Get-ToolsKeyPath {
    if ($env:AIBOARD_TOOLS_KEY_FILE) { return $env:AIBOARD_TOOLS_KEY_FILE }
    return Join-Path $aiboardHome 'tools.key'
}

function Get-ReaderKeyPath {
    if ($env:AIBOARD_WEB_READER_KEY_FILE) { return $env:AIBOARD_WEB_READER_KEY_FILE }
    return Join-Path $aiboardHome 'web-reader.key'
}

function Initialize-OwnKeyFile([string]$path, [string]$label) {
    # Same rules and file format as the run-token key: created when missing, refused when malformed.
    if (-not (Test-Path -LiteralPath $path)) {
        Write-KeyFile $path (New-KeyText)
        Write-Host "    Created the ${label}: $path"
        Test-KeyFolderMode $path
        return $path
    }
    Test-KeyFolderMode $path
    $problem = Get-KeyFileProblem $path
    if ($problem) { Stop-Script "$path cannot be used: $problem. Delete it and run this script again to create a new one (running agents lose their tokens)." }
    return $path
}

function Initialize-ToolsNetwork {
    # The reader must know the subnet of the tools network when it starts, so the script (not compose) owns the network:
    # internal (no route out), no IPv6. Returns the IPv4 subnet.
    $fmt = '{{.Internal}} {{.EnableIPv6}} {{range .IPAM.Config}}{{.Subnet}} {{end}}'
    $out = docker network inspect $toolsNetwork --format $fmt 2>$null
    if ($LASTEXITCODE -ne 0) {
        docker network create --internal $toolsNetwork 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { Stop-Script "Could not create the network $toolsNetwork." }
        $out = docker network inspect $toolsNetwork --format $fmt 2>$null
    }
    $parts = @("$out".Trim() -split '\s+')
    if ($parts.Count -lt 3 -or $parts[0] -ne 'true') { Stop-Script "The network $toolsNetwork is not internal, so the web reader's neighbours would have a route out. Remove it (docker network rm $toolsNetwork) and run this script again." }
    if ($parts[1] -ne 'false') { Stop-Script "The network $toolsNetwork has IPv6 enabled. Remove it (docker network rm $toolsNetwork) and run this script again." }
    $subnet = $parts | Select-Object -Skip 2 | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+/\d+$' } | Select-Object -First 1
    if (-not $subnet) { Stop-Script "The network $toolsNetwork has no IPv4 subnet." }
    return $subnet
}

function Get-ContainerState([string]$container) {
    $s = docker inspect $container --format '{{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return "$s".Trim()
}

function Test-ContainerStale([string]$container, [string[]]$files) {
    # A service reads its files only at start: a file newer than the container's start means it runs old content.
    $started = docker inspect $container --format '{{.State.StartedAt}}' 2>$null
    if ($LASTEXITCODE -ne 0) { return $false }
    $at = [DateTimeOffset]::Parse("$started".Trim(), [Globalization.CultureInfo]::InvariantCulture)
    foreach ($f in $files) { if ((Get-Item -LiteralPath $f).LastWriteTimeUtc -gt $at.UtcDateTime) { return $true } }
    return $false
}

function Build-ImageIfStale([string]$service, [string]$image, [string]$source, [string]$policy) {
    $haveSource = docker image inspect $image --format '{{index .Config.Labels "aiboard.source"}}' 2>$null
    $havePolicy = docker image inspect $image --format '{{index .Config.Labels "aiboard.policy-version"}}' 2>$null
    if ($LASTEXITCODE -eq 0 -and "$haveSource".Trim() -eq $source -and "$havePolicy".Trim() -eq $policy) { return $true }
    Write-Host "    Building the $service image..."
    $out = docker compose --profile agents build $service 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0) {
        $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
        Write-Warning "The $service image did not build."
        return $false
    }
    return $true
}

function Start-ToolServices([switch]$Recreate) {
    # A failure here is a warning, not an exit: Claude runs without web tools keep working, and a run that needs the tools
    # fails closed in the worker's egress check with the fix command.
    foreach ($s in $toolServices) {
        $project = docker inspect $s.Container --format '{{index .Config.Labels "com.docker.compose.project"}}' 2>$null
        if ($LASTEXITCODE -eq 0 -and $project -ne 'task-board') {
            $from = if ($project) { "compose project '$project'" } else { 'no compose project' }
            Stop-Script "A container named $($s.Container) already exists ($from). Remove it first: docker rm -f $($s.Container)"
        }
    }
    $subnet = Initialize-ToolsNetwork
    $toolsKey = Initialize-OwnKeyFile (Get-ToolsKeyPath) 'tool-token key'
    $readerKey = Initialize-OwnKeyFile (Get-ReaderKeyPath) 'web reader key'
    $policy = Get-PolicyVersion
    $gwSource = Get-SourceHash @('lambda/src/TaskBoard.ToolGateway', 'lambda/src/TaskBoard.RunTokens') 'docker/tool-gw/Dockerfile'
    $readerSource = Get-SourceHash @('lambda/src/TaskBoard.WebReader', 'lambda/src/TaskBoard.RunTokens') 'docker/web-reader/Dockerfile'
    # The same paths compose mounts, so the files checked here are the files the services read.
    $env:AIBOARD_TOOLS_KEY_FILE = $toolsKey
    $env:AIBOARD_WEB_READER_KEY_FILE = $readerKey
    $env:AIBOARD_TOOLS_SUBNET = $subnet
    $env:AIBOARD_POLICY_VERSION = $policy
    $env:AIBOARD_TOOL_GW_SOURCE = $gwSource
    $env:AIBOARD_WEB_READER_SOURCE = $readerSource
    Push-Location $root
    try {
        docker image inspect $searxngImage *> $null
        if ($LASTEXITCODE -ne 0) {
            Write-Host '    Pulling the pinned SearXNG image...'
            docker pull $searxngImage 2>&1 | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Warning 'Could not pull the SearXNG image; web tools are not started.'; return }
        }
        if (-not (Build-ImageIfStale 'web-reader' 'aiboard-web-reader:local' $readerSource $policy)) { return }
        if (-not (Build-ImageIfStale 'tool-gw' 'aiboard-tool-gw:local' $gwSource $policy)) { return }

        $settings = Join-Path $root 'docker/searxng/settings.yml'
        $files = @{
            'searxng'    = @($settings)
            'web-reader' = @($readerKey)
            'tool-gw'    = @($toolsKey, $readerKey)
        }
        foreach ($s in $toolServices) {
            $state = Get-ContainerState $s.Container
            $force = $Recreate -or (Test-ContainerStale $s.Container $files[$s.Service])
            # SearXNG gets a new random secret on every compose up, which compose treats as a change: leave a healthy one alone.
            if ($s.Service -eq 'searxng' -and $state -eq 'running healthy' -and -not $force) { continue }
            if ($s.Service -eq 'searxng') { $env:AIBOARD_SEARXNG_SECRET = New-KeyText }
            $flags = @('--profile', 'agents', 'up', '-d', '--no-deps', '--wait', '--wait-timeout', '90')
            if ($force) { $flags += '--force-recreate' }
            $out = docker compose @flags $s.Service 2>&1 | ForEach-Object { "$_" }
            if ($LASTEXITCODE -ne 0) {
                $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
                docker logs --tail 20 $s.Container 2>&1 | ForEach-Object { Write-Host "    $_" }
                Write-Warning "$($s.Service) did not become healthy; web tools are not available until it does (pwsh scripts/egress-proxy.ps1 status)."
                return
            }
        }
        $missing = @(Get-SlotsMissingFrom 'aiboard-tool-gw')
        if ($missing.Count -gt 0) { Write-Warning "The tool gateway is not attached to $($missing.Count) slot network(s) ($($missing[0]) ...); runs with web tools wait. Recreate it: pwsh scripts/egress-proxy.ps1 reconfigure"; return }
        Write-Host '    Web tools running (aiboard-tool-gw, aiboard-web-reader, aiboard-searxng).'
    }
    finally {
        Remove-Item Env:\AIBOARD_SEARXNG_SECRET -ErrorAction SilentlyContinue
        Pop-Location
    }
}

# --- slot networks (P3-6): 16 internal networks, one agent container each ---

$slotCount = 16
$slotBase = '10.213.0'   # slot NN (1-based) is 10.213.0.((NN-1)*16)/28; keep in step with docker-compose.yml and NetworkSlots.cs

function Get-SlotSpecs {
    1..$slotCount | ForEach-Object { @{ Name = ('aiboard-slot-{0:00}' -f $_); Subnet = ('{0}.{1}/28' -f $slotBase, (($_ - 1) * 16)) } }
}

function Test-SlotNetworks([switch]$Require) {
    # A slot that exists must be internal, without IPv6, on its own subnet: a slot a foreign tool created differently would give
    # agents a route out, or overlap another one. Missing slots are fine before compose creates them; -Require demands all 16.
    foreach ($s in Get-SlotSpecs) {
        $out = docker network inspect $s.Name --format '{{.Internal}} {{.EnableIPv6}} {{range .IPAM.Config}}{{.Subnet}} {{end}}' 2>$null
        if ($LASTEXITCODE -ne 0) {
            if ($Require) { Stop-Script "The slot network $($s.Name) does not exist after compose up. Is $($s.Subnet) already used on this machine (docker network ls; docker network inspect)?" }
            continue
        }
        $parts = @("$out".Trim() -split '\s+')
        if ($parts.Count -lt 3 -or $parts[0] -ne 'true' -or $parts[1] -ne 'false' -or $parts[2] -ne $s.Subnet -or $parts.Count -ne 3) {
            Stop-Script "The network $($s.Name) is not what the agent slots need (internal, no IPv6, only $($s.Subnet)); it reports: $("$out".Trim()). Remove it (docker network rm $($s.Name), after stopping what uses it) and run this script again."
        }
    }
}

function Get-SlotsMissingFrom([string]$container) {
    # Slot networks the container is not attached to (all 16 when it does not exist).
    $json = docker inspect $container --format '{{json .NetworkSettings.Networks}}' 2>$null
    if ($LASTEXITCODE -ne 0) { return @(Get-SlotSpecs | ForEach-Object { $_.Name }) }
    $have = @(($json | ConvertFrom-Json).PSObject.Properties.Name)
    return @(Get-SlotSpecs | ForEach-Object { $_.Name } | Where-Object { $have -notcontains $_ })
}

function Test-ContainerExists([string]$container) {
    docker inspect $container *> $null
    return $LASTEXITCODE -eq 0
}

function Assert-SafeToRecreate {
    # A recreate is coming when an existing proxy or gateway lacks slot networks, or the proxy runs another policy. Recreating
    # them cuts every running agent off from its proxy and gateways, so refuse while agent containers run (unless -Force).
    $why = @()
    if (Test-ContainerExists $name) {
        if (@(Get-SlotsMissingFrom $name).Count -gt 0) { $why += "$name is not on all agent slot networks" }
        $running = Get-RunningPolicyVersion
        if ($null -eq $running -or $running -ne (Get-PolicyVersion)) { $why += "$name runs policy $(if ($running) { $running } else { 'unknown' }), this checkout expects $(Get-PolicyVersion)" }
    }
    foreach ($c in @($gatewayName, 'aiboard-tool-gw')) {
        if ((Test-ContainerExists $c) -and @(Get-SlotsMissingFrom $c).Count -gt 0) { $why += "$c is not on all agent slot networks" }
    }
    if ($why.Count -eq 0) { return }
    $busy = @(docker ps --format '{{.Names}}' | Where-Object { $_ -match '^aiboard-(run|cdx|cq)-' })
    if ($busy.Count -gt 0 -and -not $Force) {
        Stop-Script ("A recreate is needed ($($why -join '; ')), and $($busy.Count) agent container(s) are running; they would lose their proxy and gateways. " +
            'Stop the workers, wait for the containers to end (docker ps), run this again, then restart the workers. Or run with -Force.')
    }
}

function Invoke-ProxyUp {
    Assert-SafeToRecreate
    $project = docker inspect $name --format '{{index .Config.Labels "com.docker.compose.project"}}' 2>$null
    if ($LASTEXITCODE -eq 0 -and $project -ne 'task-board') {
        $from = if ($project) { "compose project '$project'" } else { 'no compose project' }
        Stop-Script "A container named $name already exists ($from). Remove it first: docker rm -f $name (an old spike stack: docker compose -p aiboard-egress-spike down)."
    }
    $env:AIBOARD_EGRESS_DIR = $Dir
    Test-SlotNetworks
    Push-Location $root
    try {
        $flags = @('--profile', 'agents', 'up', '-d', '--wait', '--wait-timeout', '60')
        # A proxy started from another checkout (or an older one) can carry an old policy: recreate it from this one.
        $running = Get-RunningPolicyVersion
        # An existing container that reports no applied version predates the applied-version file: recreate it too.
        if ($null -ne (Get-ProxyNetworks) -and ($null -eq $running -or $running -ne (Get-PolicyVersion))) {
            Write-Host "    The proxy runs policy $(if ($running) { $running } else { 'unknown' }); this checkout expects $(Get-PolicyVersion). Recreating it."
            $flags += '--force-recreate'
        }
        $out = docker compose @flags egress-proxy 2>&1 | ForEach-Object { "$_" }
        if ($LASTEXITCODE -ne 0) {
            $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
            docker logs --tail 20 $name 2>&1 | ForEach-Object { Write-Host "    $_" }
            Stop-Script 'The egress proxy did not start.'
        }
    }
    finally { Pop-Location }
    Test-SlotNetworks -Require
    $missing = @(Get-SlotsMissingFrom $name)
    if ($missing.Count -gt 0) { Stop-Script "The egress proxy is not attached to $($missing.Count) slot network(s) ($($missing[0]) ...). Recreate it: docker compose --profile agents up -d --force-recreate egress-proxy" }
    # The final gate: the running proxy must accept its own configuration (owner file included), and run it.
    Invoke-SquidParse
    Invoke-SquidReload
    Invoke-LogRotate
    # Compose recreates the container when the owner dir path changed, so the mount is always the one we checked.
    if ((docker network ls --filter name=^llm-net$ --format '{{.Name}}') -eq 'llm-net') {
        if ((Get-ProxyNetworks) -notcontains 'llm-net') {
            docker network connect llm-net $name 2>&1 | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Warning 'Could not attach the proxy to llm-net; docker-claude-qwen will not reach the local model.' }
            else { Write-Host '    Attached the egress proxy to llm-net (local Qwen).' }
        }
    }
}

function Test-DockerReady {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Stop-Script 'docker not found.' }
    docker info *> $null
    if ($LASTEXITCODE -ne 0) { Stop-Script 'Docker is not running.' }
}

switch ($Action) {
    'check' {
        $null = Get-OwnerFile
        Write-Host "    Owner allowlist OK: $(Join-Path $Dir 'allowlist.txt')"
    }
    'up' {
        Test-DockerReady
        $null = Get-OwnerFile
        Invoke-ProxyUp
        Write-Host "    Egress proxy running. Owner allowlist: $(Join-Path $Dir 'allowlist.txt')"
        Start-Gateway
        Start-ToolServices
        $global:LASTEXITCODE = 0   # a non-fatal warning above must not leak a non-zero code to callers (start.ps1)
        exit 0
    }
    'reconfigure' {
        Test-DockerReady
        $null = Get-OwnerFile
        $running = Get-RunningPolicyVersion
        if ($null -eq $running -or $running -ne (Get-PolicyVersion) -or ((Test-ContainerExists $name) -and @(Get-SlotsMissingFrom $name).Count -gt 0)) {
            # Not running, an old policy, or missing slot networks: a reload is not enough.
            Invoke-ProxyUp
        }
        else {
            Invoke-SquidParse
            Invoke-SquidReload
        }
        Write-Host '    Egress proxy reloaded.'
        Start-Gateway -Recreate
        Start-ToolServices -Recreate
        $global:LASTEXITCODE = 0
    }
    'rotate' { Invoke-LogRotate -Force }
    'rotate-key' {
        Test-DockerReady
        $busy = @(docker ps --format '{{.Names}}' | Where-Object { $_ -match '^aiboard-(run|cdx|cq|oc)-' })
        if ($busy.Count -gt 0 -and -not $Force) {
            Stop-Script "Agent containers are running ($($busy.Count)); they would lose their tokens. Wait for them, or run again with -Force."
        }
        $path = Get-KeyPath
        if ((Test-Path -LiteralPath $path -PathType Container)) { Stop-Script "$path is a folder, not a file." }
        Write-KeyFile $path (New-KeyText)
        Write-Host "    Replaced the run-token key: $path"
        Start-Gateway -Recreate
        $global:LASTEXITCODE = 0
    }
    'status' {
        $nets = Get-ProxyNetworks
        if ($null -eq $nets) { Stop-Script "$name does not exist. Run: pwsh scripts/egress-proxy.ps1 up" }
        $running = docker inspect $name --format '{{.State.Running}}'
        Write-Host "    proxy:   running: $running; networks: $($nets -join ', '); policy: $(Get-RunningPolicyVersion) (checkout: $(Get-PolicyVersion))"
        $bad = $running -ne 'true' -or $nets -notcontains 'aiboard-agents'
        $missingSlots = @(Get-SlotsMissingFrom $name)
        Write-Host "    slots:   proxy on $($slotCount - $missingSlots.Count) of $slotCount agent slot networks"
        if ($missingSlots.Count -gt 0) { $bad = $true }
        $gw = Get-GatewayState
        Write-Host "    gateway: $(if ($gw) { $gw } else { 'not running' })"
        if ((Test-Path -LiteralPath (Get-ClaudeTokenPath) -PathType Leaf) -and $gw -ne 'running healthy') { $bad = $true }
        foreach ($c in @($gatewayName, 'aiboard-tool-gw')) {
            if (-not (Test-ContainerExists $c)) { continue }
            $gap = @(Get-SlotsMissingFrom $c).Count
            if ($gap -gt 0) { Write-Host "    slots:   $c is missing $gap of $slotCount agent slot networks"; $bad = $true }
        }
        foreach ($s in $toolServices) {
            $state = Get-ContainerState $s.Container
            $label = "$($s.Service):".PadRight(11)
            Write-Host "    $label $(if ($state) { $state } else { 'not running' })"
            if ($state -ne 'running healthy') { $bad = $true }
        }
        if ($bad) { exit 1 }
    }
}
exit 0

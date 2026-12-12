#Requires -Version 7.4
<#
.SYNOPSIS
  Run the board server in Docker (Postgres, API + UI, Cloudflare tunnel): up, down, status.

.DESCRIPTION
  Nothing of the board server runs on the host. Settings and secrets live in the config folder
  (default ~/.aiboard), never in the repo:
    board.env                 four Cloudflare Access keys (see docker/board-api/board.env.example)
    cloudflare-tunnel.token   the tunnel token only (a compose secret file)
  Values are never printed, except PublicOrigin. Setup and the dashboard steps:
  docs/WebBoard.md, "Publish it (Cloudflare, board in Docker)".

  up      Validate the files, build the API image, then stop the API, start Postgres (if needed), make sure the database
          password and its file agree (scripts/db-password.ps1 ensure; creates ~/.aiboard/db-password on first run), migrate, start the
          API, recreate and start the tunnel container, and prove the tunnel connected (a "Registered tunnel
          connection" log line within 60 s). Exit 1 otherwise; the tunnel container keeps retrying until
          `board.ps1 down`.
  down    Stop the API and the tunnel. Postgres keeps running.
  status  State, health and restart count of the three containers; the artifacts folder; the last tunnel connection.

.PARAMETER Action
  up (default), down or status.
.PARAMETER Force
  up: continue even if a host `aiboard` worker process is running (migrations assume no worker).
.PARAMETER ConfigDir
  Folder holding board.env and cloudflare-tunnel.token. Default: ~/.aiboard.
.PARAMETER ValidateOnly
  Check board.env and the token file, then exit 0 (exit 1 with the reason if invalid). Needs no Docker.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('up', 'down', 'status')]
    [string]$Action = 'up',
    [switch]$Force,
    [string]$ConfigDir = (Join-Path $HOME '.aiboard'),
    [switch]$ValidateOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$project = 'task-board'
$docsHint = "See docs/WebBoard.md, 'Publish it (Cloudflare, board in Docker)'."
$allowedKeys = @(
    'CloudflareAccess__TeamDomain'
    'CloudflareAccess__Audience'
    'CloudflareAccess__AllowedEmails__0'
    'CloudflareAccess__PublicOrigin'
)

function Write-Step([string]$text) { Write-Host "==> $text" }
function Stop-Script([string]$text) { Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }
function ConvertTo-ComposePath([string]$p) { return ([IO.Path]::GetFullPath($p)) -replace '\\', '/' }

$ConfigDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ConfigDir)
$configDir = ConvertTo-ComposePath $ConfigDir
$envFile = Join-Path $ConfigDir 'board.env'
$tokenFile = Join-Path $ConfigDir 'cloudflare-tunnel.token'

function Read-Head([string]$path, [int]$max) {
    # At most $max bytes from the start of the file.
    $fs = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        $buf = [byte[]]::new($max)
        $n = $fs.Read($buf, 0, $max)
        return , $buf[0..($n - 1)]
    }
    finally { $fs.Dispose() }
}

function Test-TextBytes([byte[]]$bytes, [string]$name) {
    # Refuses a byte-order mark or NUL bytes (UTF-16 from Windows PowerShell 5.1 '>'). Never echoes content.
    $bom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) -or
           ($bytes.Length -ge 2 -and (($bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) -or ($bytes[0] -eq 0xFE -and $bytes[1] -eq 0xFF)))
    if ($bom) {
        Stop-Script "$name starts with a byte-order mark. Rewrite it as plain UTF-8, for example with [IO.File]::WriteAllText(path, text). $docsHint"
    }
    if ($bytes -contains 0) {
        Stop-Script "$name contains NUL bytes (UTF-16, for example from Windows PowerShell 5.1 '>'). Rewrite it as plain UTF-8, for example with [IO.File]::WriteAllText(path, text). $docsHint"
    }
}

function Test-BoardEnv {
    if (-not (Test-Path -LiteralPath $envFile -PathType Leaf)) {
        Stop-Script "board.env not found in $ConfigDir. Copy docker/board-api/board.env.example there and fill it in. $docsHint"
    }
    $size = (Get-Item -LiteralPath $envFile).Length
    if ($size -gt 16384) { Stop-Script "board.env is $size bytes; expected a few hundred. $docsHint" }
    if ($size -gt 0) { Test-TextBytes (Read-Head $envFile 4096) 'board.env' }
    $seen = @{}
    $n = 0
    foreach ($line in Get-Content -LiteralPath $envFile) {
        $n++
        if ($line -match '^\s*(#.*)?$') { continue }
        if ($line -notmatch '^\s*([^=\s]+)\s*=(.*)$') { Stop-Script "board.env line ${n}: expected KEY=value." }
        $key = $Matches[1]; $value = $Matches[2].Trim()
        $canon = $allowedKeys | Where-Object { $_ -ieq $key } | Select-Object -First 1
        if (-not $canon) {
            Stop-Script "board.env line ${n}: key '$key' is not allowed. Only these four keys are accepted: $($allowedKeys -join ', ')."
        }
        if ($seen.ContainsKey($canon)) { Stop-Script "board.env: key '$canon' appears twice." }
        if ($value -eq '') { Stop-Script "board.env: key '$canon' has no value." }
        $seen[$canon] = $value
    }
    foreach ($k in $allowedKeys) {
        if (-not $seen.ContainsKey($k)) { Stop-Script "board.env: key '$k' is missing." }
    }
    $origin = $seen['CloudflareAccess__PublicOrigin']
    $uri = $null
    if (-not [uri]::TryCreate($origin, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or
        ($uri.AbsolutePath -ne '/' -and $uri.AbsolutePath -ne '') -or $uri.Query -or $uri.Fragment -or $uri.UserInfo) {
        Stop-Script "board.env: CloudflareAccess__PublicOrigin must be an https:// URL with no path (got '$origin')."
    }
    return [pscustomobject]@{ Host = $uri.Host; Origin = $origin }
}

function Test-TokenFile {
    if (Test-Path -LiteralPath $tokenFile -PathType Container) {
        Stop-Script "cloudflare-tunnel.token in $ConfigDir is a folder, not a file (Docker creates a folder when the file is missing). Remove the folder and write the token file. $docsHint"
    }
    if (-not (Test-Path -LiteralPath $tokenFile -PathType Leaf)) {
        Stop-Script "cloudflare-tunnel.token not found in $ConfigDir. Write the tunnel token there. $docsHint"
    }
    $size = (Get-Item -LiteralPath $tokenFile).Length
    if ($size -lt 20 -or $size -gt 4096) {
        Stop-Script "cloudflare-tunnel.token must be 20 to 4096 bytes (it is $size). $docsHint"
    }
    $head = Read-Head $tokenFile 4096
    Test-TextBytes $head 'cloudflare-tunnel.token'
    $blank = $true
    foreach ($b in $head) { if ($b -notin 9, 10, 13, 32) { $blank = $false; break } }
    if ($blank) { Stop-Script "cloudflare-tunnel.token contains only whitespace. $docsHint" }
}

if ($ValidateOnly) {
    Test-BoardEnv | Out-Null
    Test-TokenFile
    Write-Host 'Configuration is valid.'
    exit 0
}

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Stop-Script 'docker not found. Install Docker Desktop: https://www.docker.com/products/docker-desktop/' }
docker info *> $null
if ($LASTEXITCODE -ne 0) { Stop-Script 'Docker is not running. Start Docker Desktop and wait until it says "running".' }

# Artifacts folder: same rule as the worker (FileArtifactStore.ResolveRoot).
$artifacts = $env:Artifacts__Root
if ([string]::IsNullOrWhiteSpace($artifacts)) {
    $artifacts = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'aiboard/artifacts'
}
elseif (-not [IO.Path]::IsPathFullyQualified($artifacts)) {
    Stop-Script 'Artifacts__Root must be an absolute path (the worker and the API must use the same folder).'
}
$artifacts = ConvertTo-ComposePath $artifacts

function Invoke-Compose {
    # Runs `docker compose` for this project with both files. Returns output lines; $LASTEXITCODE is the caller's to check.
    $args2 = @('compose', '-p', $project, '--project-directory', $root,
        '-f', (Join-Path $root 'docker-compose.yml'), '-f', (Join-Path $root 'docker-compose.board.yml')) + $args
    & docker @args2 2>&1 | ForEach-Object { "$_" }
}

function Invoke-ComposeChecked([string]$what, [string[]]$composeArgs) {
    $out = Invoke-Compose @composeArgs
    if ($LASTEXITCODE -ne 0) {
        $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
        Stop-Script "$what failed (exit $LASTEXITCODE)."
    }
}

# Compose interpolation variables. Set for every action; only `up` needs the files to be valid.
$env:AIBOARD_HOME = $configDir
$env:AIBOARD_ARTIFACTS = $artifacts
$env:AIBOARD_ALLOWED_HOSTS = 'localhost'
# The database password file (compose secret db_password); same rule as the worker and the API. See docs/WebBoard.md, "Database password".
if ([string]::IsNullOrWhiteSpace($env:AIBOARD_DB_PASSWORD_FILE)) { $env:AIBOARD_DB_PASSWORD_FILE = Join-Path $HOME '.aiboard/db-password' }
$env:AIBOARD_DB_PASSWORD_FILE = ConvertTo-ComposePath $env:AIBOARD_DB_PASSWORD_FILE

switch ($Action) {
    'up' {
        Write-Step 'Checking the configuration'
        $cfg = Test-BoardEnv
        Test-TokenFile
        $env:AIBOARD_ALLOWED_HOSTS = "localhost;$($cfg.Host)"
        $origin = $cfg.Origin
        New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
        Write-Host "    Artifacts (read-only mount): $artifacts"
        Write-Host '    Set Artifacts__Root to this same folder for the worker if you changed it.'

        $label = (& docker inspect aiboard-postgres --format '{{index .Config.Labels "com.docker.compose.project"}}' 2>$null)
        if ($LASTEXITCODE -eq 0 -and $label -and $label.Trim() -ne $project) {
            Stop-Script "A container named aiboard-postgres belongs to compose project '$($label.Trim())', not '$project'. Stop that stack (docker compose down in its checkout), then run this again."
        }
        $workers = @(Get-Process -Name 'aiboard' -ErrorAction SilentlyContinue)
        if ($workers.Count -gt 0 -and -not $Force) {
            Stop-Script "A host worker (aiboard, pid $($workers[0].Id)) is running. Migrations assume no worker: stop it (Ctrl+C in its window), or pass -Force."
        }

        # A bad password file must not leave the board down: check it before anything is stopped.
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'db-password.ps1') validate
        if ($LASTEXITCODE -ne 0) { Stop-Script 'The database password file is not usable. Nothing was stopped.' }

        # Build first, so a build failure leaves the running board untouched.
        Write-Step 'Building the API image (the running board stays up until it is built)'
        Invoke-ComposeChecked 'Building the API image' @('build', 'api')

        Write-Step 'Stopping the API, migrating, starting the API'
        Invoke-ComposeChecked 'Stopping the API' @('stop', 'api')
        Invoke-ComposeChecked 'Starting Postgres' @('up', '-d', '--wait', 'postgres')
        # First slot after the API stops: the API never runs against a changed password.
        Write-Step 'Checking the database password'
        # Grafana is tolerated: it keeps running, and needs `pwsh scripts/grafana-password.ps1 up` afterwards
        # to pick up the secret (see the hint below). This script never starts Grafana.
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'db-password.ps1') ensure -Tolerate aiboard-grafana
        if ($LASTEXITCODE -ne 0) { Stop-Script 'The database password is not in place. Fix the message above and run again.' }
        if ((& docker inspect aiboard-grafana --format '{{.State.Running}}' 2>$null) -eq 'true') {
            Write-Host '    Grafana is running. If its dashboards show a database error, recreate it: pwsh scripts/grafana-password.ps1 up' -ForegroundColor Yellow
        }
        $grafanaAdminFile = if ([string]::IsNullOrWhiteSpace($env:AIBOARD_GRAFANA_ADMIN_FILE)) { Join-Path $HOME '.aiboard/grafana-admin' } else { $env:AIBOARD_GRAFANA_ADMIN_FILE }
        if (-not (Test-Path -LiteralPath $grafanaAdminFile -PathType Leaf)) {
            Write-Host '    Grafana has no admin password file yet. Give it one (it signs in as admin/admin until then): pwsh scripts/grafana-password.ps1 ensure, then up' -ForegroundColor Yellow
        }
        Invoke-ComposeChecked 'Migrations' @('run', '--rm', 'migrate')
        Invoke-ComposeChecked 'Starting the API' @('up', '-d', '--wait', '--wait-timeout', '120', 'api')

        Write-Step 'Starting the tunnel'
        # --force-recreate gives a fresh container, so its log holds only this start.
        Invoke-ComposeChecked 'Starting the tunnel' @('up', '-d', '--no-deps', '--force-recreate', 'cloudflared')
        $connected = $false
        $deadline = (Get-Date).AddSeconds(60)
        $lines = @()
        while ((Get-Date) -lt $deadline) {
            $lines = @(& docker logs aiboard-cloudflared 2>&1 | ForEach-Object { "$_" })
            if ($lines -match 'Registered tunnel connection') { $connected = $true; break }
            Start-Sleep -Seconds 2
        }
        if (-not $connected) {
            Write-Host 'Tunnel not connected. Last log lines:' -ForegroundColor Red
            $lines | Select-Object -Last 5 | ForEach-Object { Write-Host "    $_" }
            Write-Host 'The tunnel container keeps retrying. Fix the cause, then run `board.ps1 up` again, or run `board.ps1 down` to stop it.'
            exit 1
        }
        Write-Host "    Tunnel connected."
        Write-Host ''
        Write-Host "Board: $origin" -ForegroundColor Green
    }
    'down' {
        Write-Step 'Stopping the API and the tunnel (Postgres keeps running)'
        $out = @(& docker stop aiboard-api aiboard-cloudflared 2>&1 | ForEach-Object { "$_" })
        if ($LASTEXITCODE -ne 0 -and -not ($out -match 'No such container')) {
            $out | Select-Object -Last 10 | ForEach-Object { Write-Host "    $_" }
            Stop-Script "docker stop failed (exit $LASTEXITCODE)."
        }
    }
    'status' {
        foreach ($name in 'aiboard-postgres', 'aiboard-api', 'aiboard-cloudflared') {
            $info = & docker inspect $name --format '{{.State.Status}} health={{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}} restarts={{.RestartCount}}' 2>$null
            if ($LASTEXITCODE -ne 0) { $info = 'not created' }
            Write-Host ('{0,-20} {1}' -f $name, $info)
        }
        Write-Host "Artifacts mounted: $artifacts"
        $reg = @(& docker logs aiboard-cloudflared 2>&1 | ForEach-Object { "$_" } | Where-Object { $_ -match 'Registered tunnel connection' })
        if ($reg.Count -gt 0) { Write-Host "Last tunnel connection: $($reg[-1])" } else { Write-Host 'Tunnel: not connected' }
    }
}

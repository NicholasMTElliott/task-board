#Requires -Version 7.4
<#
.SYNOPSIS
  Start the local board: Postgres + migrations, UI build, API, and (with -Workspace) a polling worker.

.DESCRIPTION
  For a source clone of this repo. Everything binds to 127.0.0.1.
  Ctrl+C once: the worker finishes its current card and exits; then the API stops (only if this script started it).
  Ctrl+C twice: the worker quits at once. Postgres keeps running (docker compose stop).
  Logs and the API process record live under ~/.aiboard/ (logs/, run/). The record holds the dev-login key and is owner-only.
  With -Workspace it also starts the agents' egress proxy (scripts/egress-proxy.ps1; owner allowlist in ~/.aiboard/egress/).

.PARAMETER Workspace
  Git repo the agents work on. Without it: database + API only, no worker.
.PARAMETER Project
  Board project slug. Default: DbBoard.Project from <Workspace>/.aiboard/appsettings.json, else the folder name as a slug.
.PARAMETER Executor
  Worker agent executor: stub (default) or docker-claude-cli. These are the providers workflow.steps.json routes to.
.PARAMETER DevUser
  Dev-login user for the board.
.PARAMETER Port
  API port on 127.0.0.1 (default 5080).
.PARAMETER NoBrowser
  Do not open the board. Implied when $env:CI is set.
.PARAMETER Smoke
  Scripted proof (port 5098, temp repo with a space in its path, stub agent): card Backlog -> Designed, then clean up.
  Refuses to run if the port is occupied. Exit 0 on PASS.
.PARAMETER WorkerOnly
  Start only the worker (plus Postgres, the worker build and project init). No UI build, no host API, no login link.
  Pair it with scripts/board.ps1 (the board server in Docker), so no board server runs on the host.
  Needs -Workspace; cannot be combined with -Smoke. If the aiboard-api container is running, migrations are skipped
  (board.ps1 up applies them).
#>
[CmdletBinding()]
param(
    [string]$Workspace,
    [string]$Project,
    [ValidateSet('stub', 'docker-claude-cli')]
    [string]$Executor = 'stub',
    [string]$DevUser = 'owner@local',
    [ValidateRange(1024, 65535)]
    [int]$Port = 5080,
    [switch]$NoBrowser,
    [switch]$Smoke,
    [switch]$WorkerOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$aiboardHome = Join-Path $HOME '.aiboard'
$logDir = Join-Path $aiboardHome 'logs'
$runDir = Join-Path $aiboardHome 'run'
$apiDir = Join-Path $root 'lambda/src/TaskBoard.Api'
$workerDir = Join-Path $root 'lambda/src/TaskBoard.Worker'
$exeSuffix = $IsWindows ? '.exe' : ''
$workflow = Join-Path $root 'workflow.steps.json'
# -WindowStyle exists only on Windows; Start-Process throws elsewhere.
$hide = $IsWindows ? @{ WindowStyle = 'Hidden' } : @{}

if ($WorkerOnly -and $Smoke) { Write-Host 'ERROR: -WorkerOnly cannot be combined with -Smoke (the smoke run needs the host API).' -ForegroundColor Red; exit 1 }
if ($WorkerOnly -and -not $Workspace) { Write-Host 'ERROR: -WorkerOnly needs -Workspace (the repo the worker runs agents on).' -ForegroundColor Red; exit 1 }

if ($Smoke) {
    $Port = 5098
    $NoBrowser = $true
    $Executor = 'stub'
}
if ($env:CI) { $NoBrowser = $true }
$baseUrl = "http://127.0.0.1:$Port"
$pidFile = Join-Path $runDir "api-$Port.json"
$lockFile = Join-Path $runDir "api-$Port.lock"
$script:portLock = $null

function Write-Step([string]$text) { Write-Host "==> $text" }
function Stop-Script([string]$text) { Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

function Invoke-Native([string]$what, [scriptblock]$cmd) {
    # Runs a native command, hides its output unless it fails, then prints the last 20 lines.
    $out = & $cmd 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0) {
        $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
        Stop-Script "$what failed (exit $LASTEXITCODE)."
    }
    return $out
}

function ConvertTo-Slug([string]$name) {
    $s = ($name.ToLowerInvariant() -replace '[^a-z0-9]', '-') -replace '-{2,}', '-'
    $s = $s.Trim('-')
    if ($s.Length -gt 63) { $s = $s.Substring(0, 63).TrimEnd('-') }
    return $s
}

function ConvertTo-NativeArg([string]$a) {
    # Start-Process joins -ArgumentList with spaces and does no quoting. Quote per the Windows/.NET rules.
    if ($a -ne '' -and $a -notmatch '[\s"]') { return $a }
    $s = $a -replace '(\\*)"', '$1$1\"'
    $s = $s -replace '(\\+)$', '$1$1'
    return '"' + $s + '"'
}

function Test-Healthy {
    try { return (Invoke-WebRequest -Uri "$baseUrl/healthz" -TimeoutSec 2 -SkipHttpErrorCheck).StatusCode -eq 200 }
    catch { return $false }
}

function Get-OurApi {
    # Returns the recorded API process if it is still the one we started (same PID and start time), else $null.
    if (-not (Test-Path $pidFile)) { return $null }
    try { $rec = Get-Content $pidFile -Raw | ConvertFrom-Json } catch { return $null }
    $p = Get-Process -Id $rec.pid -ErrorAction SilentlyContinue
    if (-not $p) { return $null }
    $recorded = [datetime]$rec.started   # ConvertFrom-Json already parsed the ISO string
    if ([math]::Abs(($p.StartTime.ToUniversalTime() - $recorded.ToUniversalTime()).TotalSeconds) -gt 2) { return $null }
    return [pscustomobject]@{ Process = $p; Key = $rec.key }
}

function Remove-OurRecord([int]$procId) {
    # Deletes the record only if it still names this process (another run may have replaced it).
    if (-not (Test-Path $pidFile)) { return }
    try { $rec = Get-Content $pidFile -Raw | ConvertFrom-Json } catch { return }
    if ($rec.pid -eq $procId) { Remove-Item $pidFile -Force -ErrorAction SilentlyContinue }
}

function Stop-Tree([System.Diagnostics.Process]$p) {
    if ($p -and -not $p.HasExited) {
        try { $p.Kill($true) } catch { }
        $p.WaitForExit(10000) | Out-Null
    }
}

function Enter-PortLock([int]$seconds) {
    # One holder per port: serialises start / reuse / stop of the API. Named mutex on Windows, lock file elsewhere.
    New-Item -ItemType Directory -Force -Path $runDir | Out-Null
    if ($IsWindows) {
        $m = [System.Threading.Mutex]::new($false, "Global\aiboard-api-$Port")
        $got = $false
        try { $got = $m.WaitOne($seconds * 1000) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if (-not $got) { $m.Dispose(); return $false }
        $script:portLock = $m
        return $true
    }
    $deadline = (Get-Date).AddSeconds($seconds)
    while ($true) {
        try {
            $script:portLock = [IO.FileStream]::new($lockFile, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            return $true
        }
        catch [System.IO.IOException] {
            if ((Get-Date) -gt $deadline) { return $false }
            Start-Sleep -Milliseconds 250
        }
    }
}

function Exit-PortLock {
    if (-not $script:portLock) { return }
    if ($IsWindows) { try { $script:portLock.ReleaseMutex() } catch { } }
    $script:portLock.Dispose()
    $script:portLock = $null
}

function Protect-OwnerOnly([string]$path) {
    if ($IsWindows) {
        $acl = Get-Acl -LiteralPath $path
        $acl.SetAccessRuleProtection($true, $false)   # no inheritance, drop inherited entries
        foreach ($r in @($acl.Access)) { $acl.RemoveAccessRule($r) | Out-Null }
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($me, 'FullControl', 'Allow'))
        Set-Acl -LiteralPath $path -AclObject $acl
    }
    else {
        [IO.File]::SetUnixFileMode($path, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite)
    }
}

function Test-ListensOnLoopbackOnly([int]$procId) {
    # $true = only 127.0.0.1:$Port; $false = anything else; $null = cannot check here.
    if (-not $IsWindows) { return $null }
    $l = @(Get-NetTCPConnection -OwningProcess $procId -State Listen -ErrorAction SilentlyContinue)
    if ($l.Count -eq 0) { return $false }
    foreach ($c in $l) {
        if ($c.LocalAddress -ne '127.0.0.1' -or $c.LocalPort -ne $Port) { return $false }
    }
    return $true
}

function Assert-ApiLoopback([System.Diagnostics.Process]$p) {
    $r = Test-ListensOnLoopbackOnly $p.Id
    if ($null -eq $r) { Write-Host '    Loopback-only check skipped (needs Windows).'; return }
    if (-not $r) {
        Stop-Tree $p
        Remove-OurRecord $p.Id
        Stop-Script "The API is not listening only on 127.0.0.1:$Port (inherited Kestrel/URL settings?). It was stopped."
    }
    Write-Host "    API listens only on 127.0.0.1:$Port."
}

# ---------------------------------------------------------------------------------------------
# 1. Prerequisites
# ---------------------------------------------------------------------------------------------
Write-Step 'Checking prerequisites'
if (-not (Get-Command git -ErrorAction SilentlyContinue)) { Stop-Script 'git not found. Install: https://git-scm.com/downloads' }
if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Stop-Script 'docker not found. Install Docker Desktop: https://www.docker.com/products/docker-desktop/' }
docker info *> $null
if ($LASTEXITCODE -ne 0) { Stop-Script 'Docker is not running. Start Docker Desktop and wait until it says "running".' }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue) -or -not ((dotnet --list-sdks) -match '^10\.')) {
    Stop-Script '.NET 10 SDK not found. Install: https://dotnet.microsoft.com/download/dotnet/10.0'
}
if (-not $WorkerOnly) {   # Node is only needed to build the UI
    $nodeVersion = (Get-Command node -ErrorAction SilentlyContinue) ? (node --version) : $null
    $nodeOk = $false
    if ($nodeVersion -match '^v?(\d+)\.(\d+)') {
        $nodeMajor = [int]$Matches[1]; $nodeMinor = [int]$Matches[2]
        $nodeOk = ($nodeMajor -gt 22) -or ($nodeMajor -eq 22 -and $nodeMinor -ge 12)
    }
    if (-not $nodeOk) { Stop-Script 'Node 22.12 or newer not found. Install: https://nodejs.org/' }
}

# ---------------------------------------------------------------------------------------------
# Everything from here runs under one try/finally so cleanup happens on Ctrl+C and failures,
# including the smoke repo and project, which are removed even when setup fails early.
# ---------------------------------------------------------------------------------------------
New-Item -ItemType Directory -Force -Path $logDir, $runDir | Out-Null
Get-ChildItem $logDir -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt (Get-Date).AddDays(-7) } |
    Remove-Item -Force -ErrorAction SilentlyContinue

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$apiProc = $null       # set only when this script started the API
$worker = $null
$exitCode = 0
$smokeFailed = $false
$tempRepo = $null
$smokeProjectTouched = $false

try {
  do {   # single-pass block so `break` leaves the main body (and the finally still runs)
    # Workspace and project
    if ($Smoke) {
        # A space in the path exercises argument quoting for the worker.
        $tempRepo = Join-Path ([IO.Path]::GetTempPath()) ("aiboard smoke " + [guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Path $tempRepo | Out-Null
        git -C $tempRepo init -q
        git -C $tempRepo -c user.name=aiboard -c user.email=aiboard@localhost commit -q --allow-empty -m start
        if ($LASTEXITCODE -ne 0) { Stop-Script 'Could not create the smoke repo.' }
        $Workspace = $tempRepo
        $Project = 'smoke-' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(3)).ToLowerInvariant()
    }
    if ($Workspace) {
        try { $Workspace = (Resolve-Path -LiteralPath $Workspace -ErrorAction Stop).ProviderPath }
        catch { Stop-Script "Workspace not found: $Workspace" }
        if (-not $Project) {
            $cfg = Join-Path $Workspace '.aiboard/appsettings.json'
            if (Test-Path $cfg) {
                try { $Project = (Get-Content $cfg -Raw | ConvertFrom-Json -ErrorAction Stop).DbBoard.Project } catch { }
            }
            if (-not $Project) { $Project = ConvertTo-Slug (Split-Path -Leaf $Workspace) }
        }
        if ($Project -notmatch '^[a-z0-9][a-z0-9-]{0,62}$') {
            Stop-Script "Project '$Project' is not a valid id (lowercase letters, digits, dashes; e.g. my-app). Pass -Project."
        }
        Write-Host "    project:   $Project"
        Write-Host "    workspace: $Workspace"
        Write-Host "    executor:  $Executor"
    }

    # -----------------------------------------------------------------------------------------
    # 2. Database
    # -----------------------------------------------------------------------------------------
    Write-Step 'Starting Postgres and applying migrations'
    $apiInDocker = (docker inspect aiboard-api --format '{{.State.Running}}' 2>$null) -eq 'true'
    if ($apiInDocker -and -not $WorkerOnly) {
        Write-Warning 'The board API is running in Docker (aiboard-api). Migrating now runs under a live API; prefer scripts/board.ps1 up, or stop it with scripts/board.ps1 down.'
        $apiInDocker = $false
    }
    Push-Location $root
    try {
        # The compose secret db_password reads this file; db-password.ps1 ensure creates it and sets the database password.
        if ([string]::IsNullOrWhiteSpace($env:AIBOARD_DB_PASSWORD_FILE)) { $env:AIBOARD_DB_PASSWORD_FILE = (Join-Path $HOME '.aiboard/db-password') -replace '\\', '/' }
        $out = docker compose up -d --wait postgres 2>&1 | ForEach-Object { "$_" }
        if ($LASTEXITCODE -ne 0) {
            if ($out -match 'already in use|is already in use by container') {
                Stop-Script 'Another aiboard stack is running. Stop it there with `docker compose down`.'
            }
            if ($out -match 'port is already allocated|address already in use') {
                Stop-Script 'Port 5432 is in use. Stop the other Postgres, then run this again.'
            }
            $out | Select-Object -Last 20 | ForEach-Object { Write-Host "    $_" }
            Stop-Script 'docker compose up failed.'
        }
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'db-password.ps1') ensure
        if ($LASTEXITCODE -ne 0) { Stop-Script 'The database password is not in place. Fix the message above and run again.' }
        if ($apiInDocker) { Write-Host '    The board runs in Docker (aiboard-api): migrations are applied by scripts/board.ps1 up. Skipping them.' }
        else { Invoke-Native 'Migrations (docker compose run --rm migrate)' { docker compose run --rm migrate } | Out-Null }
    }
    finally { Pop-Location }

    # Agents run on the internal network aiboard-agents; the allowlist proxy is their only way out (docs/DockerSandbox.md).
    if ($Workspace) {
        Write-Step 'Starting the egress proxy'
        & (Join-Path $PSScriptRoot 'egress-proxy.ps1') up
        if ($LASTEXITCODE -ne 0) { Stop-Script 'The egress proxy is not available. Fix the message above and run again.' }
    }

    # -----------------------------------------------------------------------------------------
    # 3. Port ownership: decide reuse / stale / refuse under the per-port lock
    # -----------------------------------------------------------------------------------------
    if (-not $WorkerOnly -and -not (Enter-PortLock 120)) { Stop-Script "Another start.ps1 holds port $Port. Wait for it or pass -Port." }
    $ours = $WorkerOnly ? $null : (Get-OurApi)
    if ($Smoke -and ($ours -or (Test-Healthy))) {
        Stop-Script "Port $Port is occupied (a board is running there). -Smoke never reuses or stops a running board; stop it or use another port."
    }
    $reuseApi = $false
    if ($ours) {
        # Alive but maybe still starting: give it the normal startup time before calling it stale.
        $wait = (Get-Date).AddSeconds(60)
        while (-not (Test-Healthy) -and -not $ours.Process.HasExited -and (Get-Date) -lt $wait) { Start-Sleep -Milliseconds 500 }
        if (Test-Healthy) { $reuseApi = $true }
        else {
            Write-Host '    Stopping a stale API from an earlier run.'
            Stop-Tree $ours.Process
            Remove-OurRecord $ours.Process.Id
            $ours = $null
        }
    }

    # 3b. UI  4. Build (a running API of ours is reused: rebuilding would fail on a locked executable on Windows)
    if ($WorkerOnly) { Write-Step 'Worker only: skipping the UI and API build' }
    elseif ($reuseApi) { Write-Step 'API already running: skipping the UI and API build' }
    else {
        Write-Step 'Building the UI'
        Push-Location (Join-Path $root 'web')
        try {
            $lock = Join-Path (Get-Location) 'package-lock.json'
            $installed = Join-Path (Get-Location) 'node_modules/.package-lock.json'
            if (-not (Test-Path $installed) -or (Get-Item $installed).LastWriteTimeUtc -lt (Get-Item $lock).LastWriteTimeUtc) {
                Invoke-Native 'npm ci' { npm ci --no-audit --no-fund } | Out-Null
            }
            Invoke-Native 'npm run build' { npm run build } | Out-Null
        }
        finally { Pop-Location }
    }

    Write-Step ($WorkerOnly ? 'Building the worker' : 'Building the API and the worker')
    if (-not $reuseApi -and -not $WorkerOnly) { Invoke-Native 'dotnet build (API)' { dotnet build $apiDir -c Debug --nologo -v q } | Out-Null }
    Invoke-Native 'dotnet build (worker)' { dotnet build $workerDir -c Debug --nologo -v q } | Out-Null
    $apiExe = Join-Path $apiDir "bin/Debug/net10.0/aiboard-api$exeSuffix"
    $workerExe = Join-Path $workerDir "bin/Debug/net10.0/aiboard$exeSuffix"
    foreach ($f in @($(if (-not $WorkerOnly) { $apiExe }), $workerExe)) { if ($f -and -not (Test-Path $f)) { Stop-Script "Build output missing: $f" } }

    # -----------------------------------------------------------------------------------------
    # 5. Init
    # -----------------------------------------------------------------------------------------
    if ($Workspace) {
        Write-Step "Preparing project '$Project'"
        $smokeProjectTouched = $true   # init may create the project row
        Push-Location $root
        try {
            $initOut = & $workerExe --mode init --project $Project --workspace $Workspace 2>&1 | ForEach-Object { "$_" }
            $initExit = $LASTEXITCODE
        }
        finally { Pop-Location }
        $initOut | ForEach-Object { Write-Host "    $_" }
        if ($initExit -ne 0) { Stop-Script "init failed (exit $initExit). Fix the message above and run again." }
    }

    # -----------------------------------------------------------------------------------------
    # 6. API
    # -----------------------------------------------------------------------------------------
    $devKey = $null
    if ($WorkerOnly) {
        Write-Step 'Worker only: no board server is started on this machine'
        Write-Host '    Run scripts/board.ps1 up for the board (Docker).'
    }
    else { Write-Step 'Starting the API' }
    if ($WorkerOnly) { }
    elseif ($reuseApi) {
        $devKey = $ours.Key
        Assert-ApiLoopback $ours.Process
        Write-Host "    Board already running at $baseUrl (left running on exit)."
    }
    else {
        Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
        if (Test-Healthy) { Stop-Script "Port $Port is in use by another program. Free it or pass -Port." }
        $tcp = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
        try { $tcp.Start(); $tcp.Stop() } catch { Stop-Script "Port $Port is in use. Free it or pass -Port." }

        $devKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16)).ToLowerInvariant()
        $apiLog = Join-Path $logDir "api-$stamp.log"
        $apiEnv = @{
            ASPNETCORE_ENVIRONMENT      = 'Development'
            Urls                        = $baseUrl
            CloudflareAccess__DevUser   = $DevUser
            CloudflareAccess__DevKey    = $devKey
            WorkflowConfigPath          = $workflow
        }
        # Inherited endpoint settings (Kestrel__..., *URLS, *_PORTS) outrank Urls and could bind beyond loopback.
        $endpointVars = @(Get-ChildItem Env: | Where-Object {
            $_.Name -match '^((ASPNETCORE_|DOTNET_)?Kestrel__|(ASPNETCORE_|DOTNET_)?URLS$|(ASPNETCORE_|DOTNET_)?HTTPS?_PORTS$)'
        } | ForEach-Object { [pscustomobject]@{ Name = $_.Name; Value = $_.Value } })
        foreach ($v in $endpointVars) { Remove-Item -LiteralPath "Env:$($v.Name)" -ErrorAction SilentlyContinue }
        try {
            $apiProc = Start-Process -FilePath $apiExe -WorkingDirectory $apiDir -Environment $apiEnv `
                -RedirectStandardOutput $apiLog -RedirectStandardError "$apiLog.err" -PassThru @hide
        }
        finally { foreach ($v in $endpointVars) { Set-Item -LiteralPath "Env:$($v.Name)" -Value $v.Value } }

        # The record holds the dev key: create it owner-only before writing the key.
        New-Item -ItemType File -Path $pidFile -Force | Out-Null
        Protect-OwnerOnly $pidFile
        @{ pid = $apiProc.Id; started = $apiProc.StartTime.ToUniversalTime().ToString('o'); key = $devKey } |
            ConvertTo-Json | Set-Content -Path $pidFile -Encoding utf8NoBOM

        $deadline = (Get-Date).AddSeconds(60)
        while (-not (Test-Healthy)) {
            if ($apiProc.HasExited -or (Get-Date) -gt $deadline) {
                Write-Host "    API log tail ($apiLog):"
                Get-Content $apiLog, "$apiLog.err" -Tail 20 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "    $_" }
                Stop-Script 'The API did not become healthy within 60 s.'
            }
            Start-Sleep -Milliseconds 500
        }
        Assert-ApiLoopback $apiProc
        Write-Host "    API log: $apiLog"
    }
    Exit-PortLock
    $loginUrl = "$baseUrl/dev-login?key=$devKey"
    if (-not $WorkerOnly) {
        Write-Host ''
        if ($Smoke -or $env:CI) { Write-Host "Board: $baseUrl (login link not printed in smoke/CI)" -ForegroundColor Green }
        else { Write-Host "Board: $loginUrl" -ForegroundColor Green }
        Write-Host ''
        if (-not $NoBrowser) { try { Start-Process $loginUrl } catch { } }
    }

    # -----------------------------------------------------------------------------------------
    # 7. Worker
    # -----------------------------------------------------------------------------------------
    if (-not $Workspace) {
        Write-Host 'No workspace given: the board runs without agents. Press Ctrl+C to stop.'
        if ($apiProc) { while (-not $apiProc.WaitForExit(500)) { } }
        else { while (Test-Healthy) { Start-Sleep -Seconds 2 } }
        break
    }

    if ($Executor -eq 'docker-claude-cli') {
        docker image inspect aiboard-agent-sandbox:latest *> $null
        if ($LASTEXITCODE -ne 0) {
            Write-Step 'Building the agent sandbox image (first time only)'
            & (Join-Path $PSScriptRoot 'build-sandbox.ps1')
            if ($LASTEXITCODE -ne 0) { Stop-Script 'build-sandbox.ps1 failed.' }
        }
        # Hints only. The worker decides at startup (it knows DockerAgents:Claude:TokenFile, which this script cannot
        # see) and refuses to start if its choice is unusable. Only paths are checked and printed, never content.
        $tokenFile = Join-Path (Join-Path $HOME '.aiboard') 'claude.env'
        if (Test-Path $tokenFile) {
            Write-Host "Claude sign-in hint: the default token file exists ($tokenFile). The worker decides at startup and logs which sign-in it uses."
        }
        elseif ((Test-Path (Join-Path $HOME '.claude.json')) -or (Test-Path (Join-Path $HOME '.claude'))) {
            Write-Host 'Claude sign-in hint: no default token file, host login found (~/.claude). The worker decides at startup. The host login expires after a few days; a setup token lasts about a year. See QUICKSTART.md, "Real agents".'
        }
        else {
            Write-Warning 'Hint: no token file at the default location (~/.aiboard/claude.env) and no host Claude login in the default locations. This script cannot see a custom DockerAgents:Claude:TokenFile or CredentialPath. The worker decides at startup and logs which sign-in it uses. See QUICKSTART.md, "Real agents".'
        }
    }

    $workerEnv = @{ WorkflowConfigPath = $workflow }
    $workerArgs = @('--mode', 'polling', '--workspace', $Workspace, '--project', $Project, '--agent-executor', $Executor) |
        ForEach-Object { ConvertTo-NativeArg $_ }

    if ($Smoke) {
        Write-Step 'Smoke: starting a polling worker (stub)'
        $workerLog = Join-Path $logDir "worker-$stamp.log"
        $worker = Start-Process -FilePath $workerExe -ArgumentList $workerArgs -WorkingDirectory $root -Environment $workerEnv `
            -RedirectStandardOutput $workerLog -RedirectStandardError "$workerLog.err" -PassThru @hide

        $session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
        Invoke-WebRequest -Uri $loginUrl -WebSession $session | Out-Null  # sets the dev cookie, follows the redirect to /
        $hdr = @{ Origin = $baseUrl }
        $p = [uri]::EscapeDataString($Project)
        Invoke-RestMethod -Uri "$baseUrl/api/me" -WebSession $session | Out-Null
        $created = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/projects/$p/cards" -WebSession $session -Headers $hdr `
            -ContentType 'application/json' -Body (@{ title = 'Smoke' } | ConvertTo-Json)
        $cardId = $created.id
        Write-Host "    card $cardId created in Backlog; sending to design"
        Invoke-RestMethod -Method Post -Uri "$baseUrl/api/projects/$p/cards/$cardId/move" -WebSession $session -Headers $hdr `
            -ContentType 'application/json' -Body (@{ column = 'Ready for Design' } | ConvertTo-Json) | Out-Null

        $seen = ''
        $deadline = (Get-Date).AddSeconds(120)
        while ((Get-Date) -lt $deadline) {
            $seen = (Invoke-RestMethod -Uri "$baseUrl/api/projects/$p/cards/$cardId" -WebSession $session).card.column
            if ($seen -eq 'Designed') { break }
            if ($worker.HasExited) { break }
            Start-Sleep -Seconds 1
        }
        if ($seen -eq 'Designed') { Write-Host "SMOKE PASS: card $cardId reached Designed." -ForegroundColor Green }
        else {
            $smokeFailed = $true
            Write-Host "SMOKE FAIL: card $cardId is in '$seen' (expected Designed)." -ForegroundColor Red
            Get-Content $workerLog, "$workerLog.err" -Tail 30 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "    $_" }
        }
        break
    }

    Write-Step 'Starting the worker (Ctrl+C once: finish the current card; twice: quit now)'
    $worker = Start-Process -FilePath $workerExe -ArgumentList $workerArgs -WorkingDirectory $root -Environment $workerEnv `
        -NoNewWindow -PassThru
    while (-not $worker.WaitForExit(500)) { }
    $exitCode = $worker.ExitCode
  } while ($false)
}
catch {
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "    at $($_.InvocationInfo.ScriptLineNumber): $($_.InvocationInfo.Line.Trim())"
    $exitCode = 1
    if ($Smoke) { $smokeFailed = $true }
}
finally {
    # Ctrl+C lands here too. The worker got the same signal and is finishing; wait for it, then stop the API.
    if ($worker) {
        if ($Smoke) { Stop-Tree $worker }
        else { while (-not $worker.HasExited) { Start-Sleep -Milliseconds 500 } }
    }
    if ($apiProc) {
        Write-Host 'Stopping the API.'
        Exit-PortLock
        if (-not (Enter-PortLock 15)) { Write-Host '    (could not get the port lock; stopping anyway)' }
        Stop-Tree $apiProc
        Remove-OurRecord $apiProc.Id
    }
    Exit-PortLock
    if ($Smoke) {
        $cleanupFailed = $false
        if ($smokeProjectTouched -and $Project) {
            Push-Location $root
            try {
                $sql = "DELETE FROM board_card WHERE project_id = '$Project'; DELETE FROM board_project WHERE project_id = '$Project';"
                docker compose exec -T postgres psql -U aiboard -d aiboard -v ON_ERROR_STOP=1 -q -c $sql *> $null
                if ($LASTEXITCODE -ne 0) { $cleanupFailed = $true; Write-Host "Smoke cleanup FAILED: could not delete project '$Project'." -ForegroundColor Red }
            }
            catch { $cleanupFailed = $true; Write-Host "Smoke cleanup FAILED: could not delete project '$Project': $($_.Exception.Message)" -ForegroundColor Red }
            finally { Pop-Location }
        }
        foreach ($d in @($tempRepo, $(if ($tempRepo) { "$tempRepo-worktrees" }))) {
            if (-not $d) { continue }
            try { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction Stop } }
            catch { $cleanupFailed = $true; Write-Host "Smoke cleanup FAILED: could not remove '$d': $($_.Exception.Message)" -ForegroundColor Red }
        }
        if ($smokeFailed -or $cleanupFailed) { $exitCode = 1 }
    }
}
exit $exitCode

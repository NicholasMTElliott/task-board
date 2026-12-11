#Requires -Version 7.4
<#
.SYNOPSIS
  Keep the Postgres password and its file in step: ensure, rotate, status.

.DESCRIPTION
  The password lives in one file, ~/.aiboard/db-password (override: AIBOARD_DB_PASSWORD_FILE or -SecretPath):
  43 characters of base64url (32 random bytes), no BOM, no newline. Nothing in git holds a usable password.
  The worker, the API, the tests, Flyway and Grafana all read that file. This script is the only thing that
  changes the database side. The value is never printed, logged, or passed as an argument: the SQL goes into psql
  on stdin, and a sign-in test passes it through the PGPASSWORD environment variable.

  Inside the container, pg_hba trusts the local socket and loopback. A sign-in test therefore connects to the
  container's own non-loopback address, which is the only route that asks for a password.

  ensure   (default) Make the file and the database agree.
             file signs in                      nothing to do
             default 'aiboard' signs in         set the password from the file (create the file first if missing)
             neither signs in                   exit 1 (a lost file: run ensure -Reset)
  rotate   New value: write a temp file, ALTER ROLE, then move the temp file into place. Same as ensure -Reset.
  status   Whether the file exists and whether it signs in. Never the value. Exit 0 only when it signs in.

  validate Checks the file only (no Docker): a folder or a malformed file exits 1; a missing file is fine.

  Every change of the password (rotate, ensure -Reset, and ensure's first set from the seed password) refuses while
  a consumer container (aiboard-api, aiboard-grafana), a host `aiboard` worker or a host `aiboard-api` process runs
  (a `dotnet run` API reads the password once at start: stop it first). With -Restart the script restarts the running
  containers after the change. -Tolerate names containers to leave alone (scripts/board.ps1 uses it for Grafana,
  which it recreates itself). It never restarts a host process. For aiboard-api, use scripts/board.ps1 up instead.

  Docs: docs/WebBoard.md, "Database password".

.PARAMETER Action
  ensure (default), rotate, status or validate.
.PARAMETER Reset
  ensure: replace the password even though nothing signs in (the file was lost). Same as rotate.
.PARAMETER Restart
  rotate / ensure -Reset: restart the running consumer containers after the change.
.PARAMETER Container
  The Postgres container. Default aiboard-postgres.
.PARAMETER ComposeProject
  The compose project that must own the container. Default task-board.
.PARAMETER SecretPath
  The password file. Default: AIBOARD_DB_PASSWORD_FILE, else ~/.aiboard/db-password.
.PARAMETER Consumers
  Containers that read the password. Default aiboard-api, aiboard-grafana.
.PARAMETER WorkerProcessName
  The host worker's process name. Default aiboard.
.PARAMETER ApiProcessName
  The host API's process name. Default aiboard-api.
.PARAMETER Tolerate
  Consumer containers that may keep running during a change (not restarted).
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('ensure', 'rotate', 'status', 'validate')]
    [string]$Action = 'ensure',
    [switch]$Reset,
    [switch]$Restart,
    [string]$Container = 'aiboard-postgres',
    [string]$ComposeProject = 'task-board',
    [string]$SecretPath,
    [string[]]$Consumers = @('aiboard-api', 'aiboard-grafana'),
    [string]$WorkerProcessName = 'aiboard',
    [string]$ApiProcessName = 'aiboard-api',
    [string[]]$Tolerate = @(),
    [string]$DbUser = 'aiboard',
    [string]$Database = 'aiboard'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$docsHint = "See docs/WebBoard.md, 'Database password'."
$seedPassword = 'aiboard'  # what POSTGRES_PASSWORD seeds a brand-new volume with

function Write-Step([string]$text) { Write-Host "==> $text" }
function Stop-Script([string]$text) { Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

if ([string]::IsNullOrWhiteSpace($SecretPath)) { $SecretPath = $env:AIBOARD_DB_PASSWORD_FILE }
if ([string]::IsNullOrWhiteSpace($SecretPath)) { $SecretPath = Join-Path $HOME '.aiboard/db-password' }
$SecretPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SecretPath)

function Get-PasswordProblem([string]$path) {
    # Why the file is unusable, or $null. Never echoes content.
    if (Test-Path -LiteralPath $path -PathType Container) {
        return "$path is a folder, not a file (Docker creates a folder at a missing bind source). Remove the folder, then run this again."
    }
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes.Length -eq 0) { return "$path is empty." }
    if ($bytes.Length -gt 256) { return "$path is longer than 256 bytes." }
    if (($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) -or
        ($bytes.Length -ge 2 -and (($bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) -or ($bytes[0] -eq 0xFE -and $bytes[1] -eq 0xFF)))) {
        return "$path starts with a byte-order mark."
    }
    if ($bytes -contains 13 -or $bytes -contains 10) { return "$path contains a line break." }
    $text = [Text.Encoding]::ASCII.GetString($bytes)
    if ($bytes.Length -ne 43 -or $text -notmatch '^[A-Za-z0-9_-]{43}$') {
        return "$path must be 43 characters of A-Z a-z 0-9 - _ (it has $($bytes.Length) bytes)."
    }
    return $null
}

function Read-Password([string]$path) { return [IO.File]::ReadAllText($path) }

function New-Password {
    $b = [byte[]]::new(32)
    [Security.Cryptography.RandomNumberGenerator]::Fill($b)
    return ([Convert]::ToBase64String($b)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Write-SecretFile([string]$path, [string]$value) {
    # Writes $value to $path with no BOM and no newline. Linux: the file is 0644 (compose file secrets are plain bind
    # mounts and the containers run as other uids); a folder this script creates is 0700. An existing folder keeps its mode.
    $dir = Split-Path -Parent $path
    if (-not (Test-Path -LiteralPath $dir -PathType Container)) {
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
        if (-not $IsWindows) { [IO.File]::SetUnixFileMode($dir, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) }
    }
    [IO.File]::WriteAllText($path, $value)
    if (-not $IsWindows) {
        [IO.File]::SetUnixFileMode($path, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::OtherRead)
    }
}

function Wait-Accepting {
    # On a fresh volume the healthcheck (socket) can pass while the init server is still up. Wait until the server
    # accepts connections on the container's own address, the route every sign-in test uses.
    $deadline = (Get-Date).AddSeconds(60)
    while ($true) {
        & docker exec $Container sh -c 'set -- $(hostname -i); exec pg_isready -q -h "$1"' *> $null
        if ($LASTEXITCODE -eq 0) { return }
        if ((Get-Date) -gt $deadline) { Stop-Script "$Container is not accepting connections (waited 60 s). Check: docker logs $Container" }
        Start-Sleep -Seconds 1
    }
}

function Test-SignIn([string]$value) {
    # True when the role signs in with $value over the container's own address (pg_hba trusts loopback and the socket).
    # False only when the server refused the password; any other failure stops the script (not a mismatch).
    $old = $env:PGPASSWORD
    try {
        $env:PGPASSWORD = $value
        $out = & docker exec -e PGPASSWORD $Container sh -c "set -- `$(hostname -i); exec psql -X -h `"`$1`" -U $DbUser -d $Database -c 'select 1'" 2>&1 | ForEach-Object { "$_" }
        if ($LASTEXITCODE -eq 0) { return $true }
        if (($out -join "`n") -match 'password authentication failed') { return $false }
        Stop-Script "Could not connect to $Container to test the password (not a password refusal). Last message: $((($out | Select-Object -Last 1) -replace '\s+', ' '))"
    }
    finally {
        if ($null -eq $old) { Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue } else { $env:PGPASSWORD = $old }
    }
}

function Set-DatabasePassword([string]$value) {
    # Over the socket (trusted), SQL on stdin, all output discarded. Stdin is not a TTY, so no psql history.
    # log_min_error_statement = panic keeps a failing statement (and the value) out of the server log.
    $sql = "SET log_min_error_statement = panic; SET log_statement = none; ALTER ROLE $DbUser PASSWORD '$value';"
    $sql | & docker exec -i $Container psql -X -q -v ON_ERROR_STOP=1 -U $DbUser -d $Database *> $null
    return ($LASTEXITCODE -eq 0)
}

function Get-RunningConsumers {
    $running = @(& docker ps --format '{{.Names}}' 2>$null | ForEach-Object { "$_" })
    if ($LASTEXITCODE -ne 0) { Stop-Script 'Could not list the running containers (docker ps failed), so this script cannot tell whether a consumer is running. Nothing was changed.' }
    return @($Consumers | Where-Object { $running -contains $_ -and $Tolerate -notcontains $_ })
}

function Assert-NoConsumers {
    # Called before any change of the password. Returns the containers to restart afterwards.
    $workers = @(Get-Process -Name $WorkerProcessName -ErrorAction SilentlyContinue)
    if ($workers.Count -gt 0) {
        Stop-Script "A host worker ($WorkerProcessName, pid $($workers[0].Id)) is running. Stop it (Ctrl+C in its window), then run this again. This script never restarts a host worker."
    }
    $apis = @(Get-Process -Name $ApiProcessName -ErrorAction SilentlyContinue)
    if ($apis.Count -gt 0) {
        Stop-Script "A host API ($ApiProcessName, pid $($apis[0].Id), for example from dotnet run) is running. It reads the password once at start: stop it, then run this again."
    }
    $running = Get-RunningConsumers
    if ($running -contains 'aiboard-api' -and -not $Restart) {
        Stop-Script "The board API container (aiboard-api) is running and would lose its database access. Run ``pwsh scripts/board.ps1 up`` instead: it stops the API, changes the password, migrates and starts the API again."
    }
    if ($running.Count -gt 0 -and -not $Restart) {
        Stop-Script "These containers use the password: $($running -join ', '). Stop them, or pass -Restart to have this script restart them after the change."
    }
    return $running
}

function Restart-Consumers([string[]]$names) {
    foreach ($name in $names) {
        Write-Step "Restarting $name"
        & docker restart $name *> $null
        if ($LASTEXITCODE -ne 0) { Stop-Script "Restarting $name failed (exit $LASTEXITCODE)." }
    }
}

if ($Action -eq 'validate') {
    # File only, no Docker: board.ps1 runs this before it stops the API.
    if (Test-Path -LiteralPath $SecretPath -PathType Container) { Stop-Script "$SecretPath is a folder, not a file. Remove the folder, then run this again. $docsHint" }
    if (Test-Path -LiteralPath $SecretPath -PathType Leaf) {
        $problem = Get-PasswordProblem $SecretPath
        if ($problem) { Stop-Script "$problem If you lost the right file, run: pwsh scripts/db-password.ps1 ensure -Reset" }
    }
    exit 0
}

# --- Prerequisites ------------------------------------------------------------------------------------------------

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Stop-Script 'docker not found. Install Docker: https://www.docker.com/products/docker-desktop/' }
docker info *> $null
if ($LASTEXITCODE -ne 0) { Stop-Script 'Docker is not running.' }

$label = (& docker inspect $Container --format '{{index .Config.Labels "com.docker.compose.project"}}' 2>$null)
if ($LASTEXITCODE -ne 0) { Stop-Script "Container $Container not found. Start Postgres first: docker compose up -d postgres." }
if ($label -and $label.Trim() -ne $ComposeProject) {
    Stop-Script "A container named $Container belongs to compose project '$($label.Trim())', not '$ComposeProject'. Stop that stack (docker compose down in its checkout), then run this again."
}
$state = (& docker inspect $Container --format '{{.State.Running}}' 2>$null)
if ("$state".Trim() -ne 'true') { Stop-Script "Container $Container is not running. Start it: docker compose up -d --wait postgres." }

if (Test-Path -LiteralPath $SecretPath -PathType Container) {
    Stop-Script "$SecretPath is a folder, not a file (Docker creates a folder at a missing bind source). Remove the folder, then run this again. $docsHint"
}
Wait-Accepting
$fileExists = Test-Path -LiteralPath $SecretPath -PathType Leaf

function Invoke-Rotate {
    $running = @(Assert-NoConsumers)
    Write-Step "Setting a new database password in $SecretPath"
    $new = New-Password
    $dir = Split-Path -Parent $SecretPath
    $tmp = Join-Path $dir ".db-password.$([guid]::NewGuid().ToString('N')).tmp"
    Write-SecretFile $tmp $new
    # The old value, when the file has one that works, to tell "nothing changed" from "changed, but the exec reported failure".
    $oldValue = if ($fileExists -and -not (Get-PasswordProblem $SecretPath)) { Read-Password $SecretPath } else { $seedPassword }
    if (-not (Set-DatabasePassword $new)) {
        if (Test-SignIn $new) {
            Write-Host 'The change command reported an error, but the new password signs in. Continuing.'
        }
        elseif (Test-SignIn $oldValue) {
            Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue
            Stop-Script "Changing the database password failed. Nothing was written to $SecretPath."
        }
        else {
            Stop-Script "Changing the database password failed and neither the old nor the new value signs in. The new value is kept in $tmp. Check $Container; recover with ensure -Reset."
        }
    }
    try { Move-Item -LiteralPath $tmp -Destination $SecretPath -Force }
    catch {
        Stop-Script "The database password changed but moving the new file into place failed. The new password is in $tmp. Move it to $SecretPath by hand."
    }
    if (-not (Test-SignIn $new)) { Stop-Script "The new password does not sign in. Check $Container, then run: pwsh scripts/db-password.ps1 status" }
    Restart-Consumers $running
    Write-Host "The database password was replaced. File: $SecretPath"
}

switch ($Action) {
    'status' {
        Write-Host "File: $SecretPath"
        if (-not $fileExists) {
            Write-Host 'Exists: no'
            Write-Host "Default 'aiboard' password signs in: $(if (Test-SignIn $seedPassword) { 'yes' } else { 'no' })"
            exit 1
        }
        Write-Host 'Exists: yes'
        $problem = Get-PasswordProblem $SecretPath
        if ($problem) { Write-Host "Valid: no ($problem)"; exit 1 }
        Write-Host 'Valid: yes'
        $ok = Test-SignIn (Read-Password $SecretPath)
        Write-Host "Signs in: $(if ($ok) { 'yes' } else { 'no' })"
        Write-Host "Default 'aiboard' password signs in: $(if (Test-SignIn $seedPassword) { 'yes' } else { 'no' })"
        if (-not $ok) { Write-Host "The file and the database disagree. If you lost the right file, run: pwsh scripts/db-password.ps1 ensure -Reset" }
        exit ($ok ? 0 : 1)
    }
    'rotate' { Invoke-Rotate }
    'ensure' {
        if ($Reset) { Invoke-Rotate; exit 0 }
        if ($fileExists) {
            $problem = Get-PasswordProblem $SecretPath
            if ($problem) { Stop-Script "$problem If you lost the right file, run: pwsh scripts/db-password.ps1 ensure -Reset" }
            $value = Read-Password $SecretPath
            if (Test-SignIn $value) { Write-Host 'The database password is in place.'; exit 0 }
            if (Test-SignIn $seedPassword) {
                $running = @(Assert-NoConsumers)
                Write-Step "Setting the database password from $SecretPath"
                if (-not (Set-DatabasePassword $value)) { Stop-Script 'Changing the database password failed.' }
                if (-not (Test-SignIn $value)) { Stop-Script 'The password was set but does not sign in. Run: pwsh scripts/db-password.ps1 status' }
                Restart-Consumers $running
                Write-Host 'The database password is in place.'
                exit 0
            }
            Stop-Script "The database password doesn't match $SecretPath. If you lost the file, run ensure -Reset."
        }
        if (Test-SignIn $seedPassword) {
            $running = @(Assert-NoConsumers)
            Write-Step "Creating $SecretPath and setting the database password"
            $new = New-Password
            Write-SecretFile $SecretPath $new
            if (-not (Set-DatabasePassword $new)) { Stop-Script "Changing the database password failed. The file $SecretPath is new; run this again." }
            if (-not (Test-SignIn $new)) { Stop-Script 'The password was set but does not sign in. Run: pwsh scripts/db-password.ps1 status' }
            Restart-Consumers $running
            Write-Host "The database password is in place. File: $SecretPath"
            exit 0
        }
        Stop-Script "The database password doesn't match $SecretPath (missing). If you lost the file, run ensure -Reset."
    }
}

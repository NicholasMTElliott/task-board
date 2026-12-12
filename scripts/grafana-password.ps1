#Requires -Version 7.4
<#
.SYNOPSIS
  Gives Grafana a real admin password from a file, and keeps the file and Grafana in step.

.DESCRIPTION
  Grafana stores its admin password in its own database on the first start of a volume; the compose setting only seeds a new
  volume. This script owns the file (~/.aiboard/grafana-admin, or AIBOARD_GRAFANA_ADMIN_FILE) and applies it to a Grafana that
  already exists, using Grafana's own command (`grafana cli admin reset-admin-password --password-from-stdin`).

    ensure   Create the file when it is missing, then make sure the file's password signs in. When it does not (an old volume
             that still has admin/admin, or a lost file), apply it. Ends with a sign-in test of the exact file value.
    rotate   Write a new value, apply it, check it signs in, then replace the file. The old value stops working.
    status   Names the file and says whether the password signs in and whether admin/admin still does.
    up       ensure the file, then RECREATE Grafana (`docker compose -p task-board --profile metrics up -d --no-deps --force-recreate
             grafana`; its data is in a volume), wait for it, apply as ensure. Recreating makes it re-read its secrets, so run it
             after the database password changes too. This is the one verb that starts Grafana. It stops unless the board's Postgres
             is running and the database password file exists as a file (Docker would otherwise create a folder there; run
             `pwsh scripts/db-password.ps1 ensure`). Grafana's entrypoint guard stops the container when its admin secret is
             missing, empty or a folder.

  The value is 43 characters of A-Z a-z 0-9 - _ with no BOM and no newline (Linux: the file is 0644, because Grafana runs as another
  user). It is never printed and never goes on a command line: it travels to Grafana on the standard input of one process, as exact
  bytes (a PowerShell pipe would append a line break and set a different password). Sign-in is tested over HTTP on 127.0.0.1.
  At most one sign-in with a wrong password is made per run, so Grafana's lockout is not triggered.

  A missing file never falls back to admin/admin: a Grafana that cannot read its secret does not start.
  Refuses a container that belongs to another compose project, and a folder at the file's path.

.PARAMETER Container
  The Grafana container. Default aiboard-grafana.
.PARAMETER ComposeProject
  The compose project that must own it. Default task-board.
.PARAMETER Port
  The published loopback port. Default 3000.
.PARAMETER SecretPath
  The password file. Default $env:AIBOARD_GRAFANA_ADMIN_FILE, else ~/.aiboard/grafana-admin.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('ensure', 'rotate', 'status', 'up')]
    [string]$Action = 'ensure',
    [string]$Container = 'aiboard-grafana',
    [string]$ComposeProject = 'task-board',
    [int]$Port = 3000,
    [string]$SecretPath,
    # Test seams, used by scripts/test-grafana-password.ps1 for a throwaway stack (own container name, port and volume):
    # extra compose files merged over docker-compose.yml, and skipping the checks for the board's own Postgres and database
    # password file (the throwaway stack does not use them).
    [string[]]$ComposeFile = @(),
    [switch]$NoDatabaseCheck,
    [string]$PostgresContainer = 'aiboard-postgres'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$docsHint = "See docs/WebBoard.md, 'Grafana sign-in'."
$adminUser = 'admin'
$root = Split-Path -Parent $PSScriptRoot
$script:WrongSignIns = 0  # sign-ins with a refused password this run; the lockout is five, so a run makes at most one

function Write-Probes { Write-Host "(wrong-password sign-ins this run: $($script:WrongSignIns))" }
function Write-Step([string]$text) { Write-Host "==> $text" }
function Stop-Script([string]$text) { Write-Host "ERROR: $text" -ForegroundColor Red; Write-Probes; exit 1 }

if ([string]::IsNullOrWhiteSpace($SecretPath)) { $SecretPath = $env:AIBOARD_GRAFANA_ADMIN_FILE }
if ([string]::IsNullOrWhiteSpace($SecretPath)) { $SecretPath = Join-Path $HOME '.aiboard/grafana-admin' }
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
    # No BOM, no newline. Linux: 0644 (the container runs as uid 472); a folder this script creates is 0700.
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

function Assert-DockerUp {
    & docker info *> $null
    if ($LASTEXITCODE -ne 0) { Stop-Script 'Docker is not running (docker info failed). Start Docker, then run this again.' }
}

function Assert-OwnContainer {
    # The container must exist and belong to $ComposeProject. Returns $true when it is running, $null when there is no such container.
    Assert-DockerUp
    $running = (& docker inspect -f '{{.State.Running}}' $Container 2>$null)
    if ($LASTEXITCODE -ne 0) { return $null }
    $owner = (& docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' $Container 2>$null)
    if ("$owner".Trim() -ne $ComposeProject) {
        Stop-Script "$Container belongs to compose project '$owner', not '$ComposeProject'. Refusing."
    }
    return ("$running".Trim() -eq 'true')
}

function Get-StatusCode([string]$value) {
    # HTTP basic sign-in against Grafana's own API. 200 = signed in, 401 = refused. Anything else (no connection, 5xx) stops the
    # script: it is not a verdict on the password. The value is only ever in this process's memory and the request header.
    $pair = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("${adminUser}:$value"))
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/api/user" -Headers @{ Authorization = "Basic $pair" } `
            -SkipHttpErrorCheck -TimeoutSec 10 -NoProxy -MaximumRedirection 0
        return [int]$r.StatusCode
    }
    catch {
        Stop-Script "Could not reach Grafana on 127.0.0.1:$Port to test the password ($($_.Exception.GetType().Name)). Is $Container running?"
    }
}

function Test-SignIn([string]$value) {
    $code = Get-StatusCode $value
    if ($code -eq 200) { return $true }
    if ($code -eq 401) { $script:WrongSignIns++; return $false }
    Stop-Script "Grafana answered HTTP $code to the sign-in test (not a password refusal)."
}

function Wait-Healthy {
    $deadline = (Get-Date).AddSeconds(120)
    while ($true) {
        try {
            $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/api/health" -SkipHttpErrorCheck -TimeoutSec 5 -NoProxy
            if ([int]$r.StatusCode -eq 200) { return }
        }
        catch { }
        $up = (& docker inspect -f '{{.State.Running}}' $Container 2>$null)
        if ("$up".Trim() -ne 'true') {
            $tail = (& docker logs --tail 3 $Container 2>&1 | ForEach-Object { "$_" }) -join ' | '
            Stop-Script "$Container stopped instead of starting: $tail"
        }
        if ((Get-Date) -gt $deadline) { Stop-Script "Grafana did not become healthy on 127.0.0.1:$Port within 120 s. Check: docker logs $Container" }
        Start-Sleep -Seconds 1
    }
}

function Set-GrafanaPassword([string]$value) {
    # `grafana cli admin reset-admin-password --password-from-stdin`, the value as exact bytes on stdin of one process.
    # Not a PowerShell pipe: that appends a line break, which would become part of the password.
    $psi = [Diagnostics.ProcessStartInfo]::new('docker')
    foreach ($a in @('exec', '-i', $Container, 'grafana', 'cli', 'admin', 'reset-admin-password', '--password-from-stdin')) { $psi.ArgumentList.Add($a) }
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $p = [Diagnostics.Process]::Start($psi)
    $bytes = [Text.Encoding]::UTF8.GetBytes($value)
    $p.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
    $p.StandardInput.BaseStream.Flush()
    $p.StandardInput.Close()
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit(120000)) { try { $p.Kill($true) } catch { }; Stop-Script 'Applying the password timed out.' }
    $text = ("$($outTask.Result)`n$($errTask.Result)").Replace($value, '[REDACTED]').Trim()
    if ($p.ExitCode -ne 0) {
        Stop-Script "grafana cli reset-admin-password failed (exit $($p.ExitCode)): $(($text -split "`n" | Select-Object -Last 2) -join ' ')"
    }
}

function Assert-FileUsable {
    # Creates the file when it is missing. A folder or a malformed file stops the script (it is never overwritten).
    if (Test-Path -LiteralPath $SecretPath -PathType Container) { Stop-Script "$SecretPath is a folder, not a file. Remove the folder, then run this again. $docsHint" }
    if (Test-Path -LiteralPath $SecretPath -PathType Leaf) {
        $problem = Get-PasswordProblem $SecretPath
        if ($problem) { Stop-Script "$problem Fix or delete it, then run this again. $docsHint" }
        return $false
    }
    Write-Step "Creating $SecretPath"
    Write-SecretFile $SecretPath (New-Password)
    return $true
}

function Invoke-Ensure([bool]$created) {
    $value = Read-Password $SecretPath
    # One probe that may fail (the file value). A password that signs in changes nothing.
    if (Test-SignIn $value) {
        Write-Host "Grafana already signs in with the password in $SecretPath. Nothing changed."
        return
    }
    Write-Step 'The file password does not sign in; applying it to Grafana'
    Set-GrafanaPassword $value
    if (-not (Test-SignIn $value)) {
        Stop-Script "Applied the password, but Grafana still refuses it. Either $Container is not the Grafana whose API is on port $Port, or its sign-in is locked after failed attempts (wait 5 minutes, then run this again). $docsHint"
    }
    Write-Host "Grafana now signs in with the password in $SecretPath. admin/admin no longer works."
}

switch ($Action) {
    'status' {
        $state = Assert-OwnContainer
        if ($null -eq $state) { Stop-Script "Container $Container not found. Is Docker running, and did you start Grafana (pwsh scripts/grafana-password.ps1 up)?" }
        if (-not $state) { Stop-Script "$Container is not running." }
        Write-Host "File: $SecretPath"
        if (Test-Path -LiteralPath $SecretPath -PathType Container) { Write-Host '  A folder is in its place. Remove it.'; Write-Probes; exit 1 }
        if (Test-Path -LiteralPath $SecretPath -PathType Leaf) {
            $problem = Get-PasswordProblem $SecretPath
            if ($problem) { Write-Host "  $problem"; Write-Probes; exit 1 }
            if (Test-SignIn (Read-Password $SecretPath)) {
                Write-Host '  The file password signs in. admin/admin is refused.'
            }
            else {
                Write-Host '  The file password does NOT sign in. Run: pwsh scripts/grafana-password.ps1 ensure'
                Write-Probes
                exit 1
            }
        }
        else {
            Write-Host '  The file is missing.'
            if (Test-SignIn 'admin') { Write-Host '  admin/admin still signs in. Run: pwsh scripts/grafana-password.ps1 ensure'; Write-Probes; exit 1 }
            Write-Host '  admin/admin is refused.'
        }
        Write-Probes
    }
    'ensure' {
        $state = Assert-OwnContainer
        if ($null -eq $state) { Stop-Script "Container $Container not found (is Docker running?). Start it with: pwsh scripts/grafana-password.ps1 up" }
        if (-not $state) { Stop-Script "$Container is not running. Start it with: pwsh scripts/grafana-password.ps1 up" }
        $created = Assert-FileUsable
        Invoke-Ensure $created
        Write-Probes
    }
    'rotate' {
        $state = Assert-OwnContainer
        if ($null -eq $state) { Stop-Script "Container $Container not found (is Docker running?)." }
        if (-not $state) { Stop-Script "$Container is not running." }
        if (Test-Path -LiteralPath $SecretPath -PathType Container) { Stop-Script "$SecretPath is a folder, not a file. Remove the folder, then run this again. $docsHint" }
        $new = New-Password
        $temp = "$SecretPath.new"
        Write-SecretFile $temp $new
        try {
            Write-Step 'Applying a new password to Grafana'
            Set-GrafanaPassword $new
            if (-not (Test-SignIn $new)) {
                Stop-Script "The new password was applied but does not sign in. Grafana may now hold the new value while $SecretPath still holds the old one. Run 'pwsh scripts/grafana-password.ps1 ensure' to put Grafana back in step with the file."
            }
            Move-Item -LiteralPath $temp -Destination $SecretPath -Force
            if (-not $IsWindows) {
                [IO.File]::SetUnixFileMode($SecretPath, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::OtherRead)
            }
        }
        finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue } }
        Write-Host "Rotated. The new password is in $SecretPath; the old one no longer signs in."
        Write-Probes
    }
    'up' {
        $state = Assert-OwnContainer   # refuses a container of another compose project
        $created = Assert-FileUsable
        if (-not $NoDatabaseCheck) {
            # Grafana's datasource reads the database password file, and Docker makes a FOLDER at a missing bind source. So the board's
            # Postgres must be up and its password file must exist before compose recreates Grafana.
            $dbFile = if ([string]::IsNullOrWhiteSpace($env:AIBOARD_DB_PASSWORD_FILE)) { Join-Path $HOME '.aiboard/db-password' } else { $env:AIBOARD_DB_PASSWORD_FILE }
            if (-not (Test-Path -LiteralPath $dbFile -PathType Leaf)) {
                Stop-Script "The database password file $dbFile does not exist as a file (Docker would create a folder there). Run: pwsh scripts/db-password.ps1 ensure"
            }
            $pg = (& docker inspect -f '{{.State.Running}}' $PostgresContainer 2>$null)
            if ($LASTEXITCODE -ne 0 -or "$pg".Trim() -ne 'true') {
                Stop-Script "$PostgresContainer is not running. Start the board's Postgres first (pwsh scripts/start.ps1, or docker compose -p $ComposeProject up -d --wait postgres), then run this again."
            }
        }
        Write-Step "Recreating Grafana (project $ComposeProject; the dashboards and data stay in the volume)"
        $composeArgs = @('compose', '-p', $ComposeProject, '-f', (Join-Path $root 'docker-compose.yml'))
        foreach ($f in $ComposeFile) { $composeArgs += @('-f', $f) }
        $composeArgs += @('--profile', 'metrics', 'up', '-d', '--no-deps', '--force-recreate', 'grafana')
        $previousSecret = $env:AIBOARD_GRAFANA_ADMIN_FILE
        Push-Location $root
        try {
            # The compose file reads this variable for the secret's path, so it must be the file this script just checked.
            $env:AIBOARD_GRAFANA_ADMIN_FILE = $SecretPath
            # --no-deps: never touch Postgres. --force-recreate: a Grafana that is already up to date is otherwise left running with
            # the secrets it read when it started (it would never see a changed database password).
            & docker @composeArgs
            if ($LASTEXITCODE -ne 0) { Stop-Script "docker compose up grafana failed (exit $LASTEXITCODE)." }
        }
        finally {
            Pop-Location
            if ($null -eq $previousSecret) { Remove-Item Env:AIBOARD_GRAFANA_ADMIN_FILE -ErrorAction SilentlyContinue } else { $env:AIBOARD_GRAFANA_ADMIN_FILE = $previousSecret }
        }
        if ($null -eq (Assert-OwnContainer)) { Stop-Script "$Container did not start. Check: docker compose -p $ComposeProject logs grafana" }
        Wait-Healthy
        Invoke-Ensure $created
        Write-Probes
    }
}

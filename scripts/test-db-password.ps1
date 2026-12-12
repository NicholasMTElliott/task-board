#Requires -Version 7.4
<#
.SYNOPSIS
  Proof for scripts/db-password.ps1: runs its matrix against a Postgres container that is still on the seed password.

.DESCRIPTION
  Needs a running Postgres container whose role still has the seed password 'aiboard' (a brand-new volume) and no
  password file at -SecretPath. Never run it against the owner's live database. CI runs it against the compose stack
  of the runner; locally use a throwaway compose project (own volume, container name and port).

  Cases: fresh volume -> ensure -> the default fails and the file works (container route and published port);
  ensure again changes nothing; a lost file -> ensure exits 1 and the database is unchanged; a bad file is refused;
  a folder at the path is refused; a foreign compose project is refused; rotate with a consumer running is refused;
  rotate -Restart -> old fails, new works, the consumer was restarted; ensure -Reset after a lost file works;
  no script output contains the value. Ends with the file and the database in step.

  Exit 0 = every case passed.

.PARAMETER Container
  The Postgres container. Required outside CI (the default is the owner's live container and is refused unless GITHUB_ACTIONS=true).
.PARAMETER ComposeProject
  The compose project that owns it.
.PARAMETER Port
  The published host port (127.0.0.1) of that container.
.PARAMETER SecretPath
  Where the password file goes. Must not exist.
#>
[CmdletBinding()]
param(
    [string]$Container = 'aiboard-postgres',
    [string]$ComposeProject = 'task-board',
    [int]$Port = 5432,
    [Parameter(Mandatory)][string]$SecretPath,
    [string]$ConsumerName = 'aiboard-dbpw-consumer'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

# The default container is the owner's live Postgres: this matrix sets, rotates and resets its role password. Outside CI the
# container must be named on purpose (a throwaway compose project's), so a bare local run can't change the live password.
if (-not $PSBoundParameters.ContainsKey('Container') -and $env:GITHUB_ACTIONS -ne 'true') {
    Write-Host "ERROR: refusing to run against the default container '$Container' (the owner's live Postgres). Pass -Container for a throwaway stack. CI sets GITHUB_ACTIONS and may use the default." -ForegroundColor Red
    exit 2
}
$script = Join-Path $PSScriptRoot 'db-password.ps1'
$SecretPath =$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SecretPath)
$seed = 'aiboard'
$results = [System.Collections.Generic.List[object]]::new()
$allOutput = [System.Text.StringBuilder]::new()

function Add-Result([string]$name, [bool]$ok, [string]$detail = '') {
    $results.Add([pscustomobject]@{ Name = $name; Ok = $ok })
    Write-Host ("{0,-4} {1}{2}" -f ($ok ? 'PASS' : 'FAIL'), $name, ($detail ? " ($detail)" : ''))
}

function Invoke-Script {
    # Runs db-password.ps1 in a child process; returns exit code and keeps the output for the leak check.
    $a = @('-NoProfile', '-File', $script) + $args + @('-Container', $Container, '-ComposeProject', $ComposeProject,
        '-SecretPath', $SecretPath, '-Consumers', $ConsumerName, '-WorkerProcessName', 'aiboard-no-such-process', '-ApiProcessName', 'aiboard-no-such-api')
    $out = & pwsh @a 2>&1 | ForEach-Object { "$_" }
    [void]$allOutput.AppendLine(($out -join "`n"))
    return [pscustomobject]@{ Code = $LASTEXITCODE; Text = ($out -join "`n") }
}

function Test-Container([string]$value) {
    $old = $env:PGPASSWORD
    try {
        $env:PGPASSWORD = $value
        & docker exec -e PGPASSWORD $Container sh -c 'set -- $(hostname -i); exec psql -X -h "$1" -U aiboard -d aiboard -c "select 1"' *> $null
        return ($LASTEXITCODE -eq 0)
    }
    finally { if ($null -eq $old) { Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue } else { $env:PGPASSWORD = $old } }
}

function Test-Published([string]$value) {
    # From outside the container, through the published port: arrives from the bridge gateway, so scram applies.
    $old = $env:PGPASSWORD
    try {
        $env:PGPASSWORD = $value
        if (Get-Command psql -ErrorAction SilentlyContinue) {
            & psql -X -h 127.0.0.1 -p $Port -U aiboard -d aiboard -c 'select 1' *> $null
        }
        elseif ($IsLinux) {
            & docker run --rm --network host -e PGPASSWORD postgres:17 psql -X -h 127.0.0.1 -p $Port -U aiboard -d aiboard -c 'select 1' *> $null
        }
        else {
            # Docker Desktop: the host's published port is reachable as host.docker.internal.
            & docker run --rm -e PGPASSWORD postgres:17 psql -X -h host.docker.internal -p $Port -U aiboard -d aiboard -c 'select 1' *> $null
        }
        return ($LASTEXITCODE -eq 0)
    }
    finally { if ($null -eq $old) { Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue } else { $env:PGPASSWORD = $old } }
}

if (Test-Path -LiteralPath $SecretPath) { Write-Host "ERROR: $SecretPath exists; the matrix needs a fresh path." -ForegroundColor Red; exit 2 }
if (-not (Test-Container $seed)) { Write-Host "ERROR: $Container does not sign in with the seed password; the matrix needs a fresh volume." -ForegroundColor Red; exit 2 }

function Start-Consumer {
    # A consumer: any container with the name the script watches.
    & docker rm -f $ConsumerName *> $null
    & docker run -d --name $ConsumerName --label aiboard-test=db-password postgres:17 sleep 3600 *> $null
    return (& docker inspect $ConsumerName --format '{{.State.StartedAt}}').Trim()
}

$consumerStart = Start-Consumer
try {
    # 0. A consumer is running on a fresh volume: ensure must not re-key the database.
    $r = Invoke-Script ensure
    Add-Result 'fresh volume with a consumer running: ensure refuses (exit 1)' ($r.Code -eq 1 -and $r.Text -match 'use the password')
    Add-Result 'refused ensure: no file written, the seed password still works' (-not (Test-Path -LiteralPath $SecretPath) -and (Test-Container $seed))
    & docker rm -f $ConsumerName *> $null

    # 1. Fresh volume.
    $r = Invoke-Script ensure
    Add-Result 'fresh volume: ensure exits 0 and creates the file' ($r.Code -eq 0 -and (Test-Path -LiteralPath $SecretPath -PathType Leaf))
    $value = [IO.File]::ReadAllText($SecretPath)
    Add-Result 'file is 43 base64url characters, no newline' ($value -match '^[A-Za-z0-9_-]{43}$')
    Add-Result 'the default password no longer signs in (container route)' (-not (Test-Container $seed))
    Add-Result 'the file password signs in (container route)' (Test-Container $value)
    Add-Result 'the default password is refused through the published port' (-not (Test-Published $seed))
    Add-Result 'the file password signs in through the published port' (Test-Published $value)

    # 2. Idempotent.
    $r = Invoke-Script ensure
    Add-Result 'ensure again: exit 0, nothing changes' ($r.Code -eq 0 -and (Test-Container $value))

    # 2b. Right after a restart the server may still be starting: the script waits instead of reporting a mismatch.
    & docker restart $Container *> $null
    $r = Invoke-Script status
    Add-Result 'status right after a container restart waits for the server (no false mismatch)' ($r.Code -eq 0 -and $r.Text -match 'Signs in: yes')

    # 3. status never prints the value.
    $r = Invoke-Script status
    Add-Result 'status: exit 0 and signs in' ($r.Code -eq 0 -and $r.Text -match 'Signs in: yes')

    # 4. Lost file.
    $backup = "$SecretPath.bak"
    Move-Item -LiteralPath $SecretPath -Destination $backup
    $r = Invoke-Script ensure
    Add-Result 'file deleted: ensure exits 1' ($r.Code -eq 1 -and $r.Text -match "doesn't match")
    Add-Result 'file deleted: the file was not recreated' (-not (Test-Path -LiteralPath $SecretPath))
    Add-Result 'file deleted: the database is unchanged (old value still signs in)' (Test-Container $value)

    # 5. Bad file, then a folder.
    [IO.File]::WriteAllBytes($SecretPath, [byte[]](0xEF, 0xBB, 0xBF) + [Text.Encoding]::ASCII.GetBytes($value))
    $r = Invoke-Script ensure
    Add-Result 'a file with a byte-order mark is refused' ($r.Code -eq 1 -and $r.Text -match 'byte-order mark')
    Remove-Item -LiteralPath $SecretPath
    New-Item -ItemType Directory -Path $SecretPath | Out-Null
    $r = Invoke-Script ensure
    Add-Result 'a folder at the path is refused' ($r.Code -eq 1 -and $r.Text -match 'is a folder')
    Remove-Item -LiteralPath $SecretPath
    Move-Item -LiteralPath $backup -Destination $SecretPath

    # 6. Foreign compose project.
    $foreign = & pwsh -NoProfile -File $script ensure -Container $Container -ComposeProject 'some-other-project' -SecretPath $SecretPath 2>&1 | ForEach-Object { "$_" }
    Add-Result 'a container of another compose project is refused' ($LASTEXITCODE -eq 1 -and ($foreign -join ' ') -match 'belongs to compose project')

    # 7. Rotate with a consumer running is refused.
    $consumerStart = Start-Consumer
    $r = Invoke-Script rotate
    Add-Result 'rotate with a consumer running is refused' ($r.Code -eq 1 -and $r.Text -match 'use the password' -and (Test-Container $value))

    # 7b. A tolerated consumer does not block the change (board.ps1 uses this for Grafana) and is not restarted.
    $r = Invoke-Script rotate -Tolerate $ConsumerName
    $tol = [IO.File]::ReadAllText($SecretPath)
    Add-Result '-Tolerate: rotate proceeds, new value works, consumer left alone' ($r.Code -eq 0 -and $tol -ne $value -and (Test-Container $tol) -and -not (Test-Container $value) -and (& docker inspect $ConsumerName --format '{{.State.StartedAt}}').Trim() -eq $consumerStart)
    $value = $tol
    # validate checks the file only.
    $r = Invoke-Script validate
    Add-Result 'validate: a good file passes without Docker' ($r.Code -eq 0)

    # 8. rotate -Restart.
    $r = Invoke-Script rotate -Restart
    $new = [IO.File]::ReadAllText($SecretPath)
    Add-Result 'rotate -Restart: exit 0, new value written' ($r.Code -eq 0 -and $new -ne $value -and $new -match '^[A-Za-z0-9_-]{43}$')
    Add-Result 'rotate -Restart: the old password fails, the new one works' (-not (Test-Container $value) -and (Test-Container $new))
    Add-Result 'rotate -Restart: the consumer was restarted' ((& docker inspect $ConsumerName --format '{{.State.StartedAt}}').Trim() -ne $consumerStart)
    Add-Result 'rotate -Restart: no temp file is left' (@(Get-ChildItem -LiteralPath (Split-Path -Parent $SecretPath) -Filter '.db-password.*.tmp' -Force -ErrorAction SilentlyContinue).Count -eq 0)
    $old2 = $value; $value = $new

    # 9. A lost file with a changed database: -Reset recovers.
    Remove-Item -LiteralPath $SecretPath
    & docker rm -f $ConsumerName *> $null
    $r = Invoke-Script ensure -Reset
    $value = [IO.File]::ReadAllText($SecretPath)
    Add-Result 'ensure -Reset after a lost file: exit 0, the new file signs in, the old one does not' ($r.Code -eq 0 -and (Test-Container $value) -and -not (Test-Container $old2))

    # 10. A present file and a database still on the seed password (never-migrated volume): set from the file.
    $sql = "SET log_min_error_statement = panic; ALTER ROLE aiboard PASSWORD '$seed';"
    $sql | & docker exec -i $Container psql -X -q -v ON_ERROR_STOP=1 -U aiboard -d aiboard *> $null
    Add-Result 'setup: the database is back on the seed password' (Test-Container $seed)
    $r = Invoke-Script ensure
    Add-Result 'file present, seed still works: ensure sets the password from the file' ($r.Code -eq 0 -and (Test-Container $value) -and -not (Test-Container $seed))

    # 11. No output held a value.
    $leaked = $allOutput.ToString().Contains($value) -or $allOutput.ToString().Contains($new) -or $allOutput.ToString().Contains($old2)
    Add-Result 'no script output contains a password value' (-not $leaked)
}
finally {
    & docker rm -f $ConsumerName *> $null
}

$failed = @($results | Where-Object { -not $_.Ok })
Write-Host ''
Write-Host "$($results.Count - $failed.Count) of $($results.Count) passed."
exit ($failed.Count -eq 0 ? 0 : 1)

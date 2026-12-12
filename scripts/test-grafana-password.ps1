#Requires -Version 7.4
<#
.SYNOPSIS
  Proof for scripts/grafana-password.ps1: runs its cases against throwaway Grafana containers. Never touches aiboard-grafana.

.DESCRIPTION
  Starts plain `docker run` containers with random names, a random loopback port and a temp secret file, labelled as a throwaway
  compose project, from the image docker-compose.yml pins. Brute-force protection is switched off in those containers only.

  Containers that read their secret use the entrypoint docker-compose.yml gives Grafana (read from `docker compose config`).

  Cases:
    a  fresh volume with GF_SECURITY_ADMIN_PASSWORD__FILE: the file value signs in, admin/admin is refused, ensure changes nothing,
       status exits 0
    b  a Grafana that was started on admin/admin and has no file: status exits 1 (admin/admin still works); ensure creates the file
       (43 characters, no newline, 0644 on Linux) and applies it; the exact value signs in, admin/admin is refused
    c  rotate: the old value is refused, the new one signs in, the file holds the new value
    d  refusals: a folder at the path, a malformed file (left unchanged), a container of another compose project, a missing container
    e  status: exit 1 when the file's password does not sign in, exit 0 when the file is missing and admin/admin is refused
    f  the entrypoint guard: without it a FOLDER at the secret path starts Grafana on admin/admin (the upstream run.sh does not stop);
       with it a folder, an empty file and no mount all make the container exit non-zero, and nothing answers on its port
    g  `up` in a throwaway compose project (override file: own container name, port and volume; secrets from temp files): it creates
       the file, starts Grafana, the exact value signs in; a second `up` recreates the container and keeps the password; with the
       file deleted, `up` makes a new file and applies it to the old volume
    h  no run made more than one wrong-password sign-in; no output contains a password value; the live aiboard-grafana (read-only
       inspect) was not changed

  Exit 0 = every case passed.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$script = Join-Path $PSScriptRoot 'grafana-password.ps1'
$project = 'p35c-test-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$tempDir = Join-Path ([IO.Path]::GetTempPath()) ($project)
$containers = [System.Collections.Generic.List[string]]::new()
$results = [System.Collections.Generic.List[object]]::new()
$allOutput = [System.Text.StringBuilder]::new()
$values = [System.Collections.Generic.List[string]]::new()

function Add-Result([string]$name, [bool]$ok, [string]$detail = '') {
    $results.Add([pscustomobject]@{ Name = $name; Ok = $ok })
    Write-Host ("{0,-4} {1}{2}" -f ($ok ? 'PASS' : 'FAIL'), $name, ($detail ? " ($detail)" : ''))
}

function New-Value {
    $b = [byte[]]::new(32)
    [Security.Cryptography.RandomNumberGenerator]::Fill($b)
    $v = ([Convert]::ToBase64String($b)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    $values.Add($v)
    return $v
}

# The image is the one the compose file pins.
$compose = Get-Content -Raw (Join-Path $root 'docker-compose.yml')
$image = [regex]::Match($compose, '(?ms)^\s{2}grafana:\s*\n.*?^\s{4}image:\s*(\S+)').Groups[1].Value
if (-not $image) { Write-Host 'ERROR: could not read the grafana image from docker-compose.yml' -ForegroundColor Red; exit 2 }
& docker image inspect $image *> $null
if ($LASTEXITCODE -ne 0) {
    & docker pull $image *> $null
    if ($LASTEXITCODE -ne 0) { Write-Host "ERROR: could not pull $image" -ForegroundColor Red; exit 2 }
}

# The entrypoint compose gives Grafana (the guard that stops it without its secret), exactly as compose resolves it.
$cfgJson = & docker compose -p $project -f (Join-Path $root 'docker-compose.yml') --profile metrics config --format json 2>$null
if ($LASTEXITCODE -ne 0) { Write-Host 'ERROR: docker compose config failed' -ForegroundColor Red; exit 2 }
$entrypoint = @(($cfgJson | ConvertFrom-Json).services.grafana.entrypoint)
if ($entrypoint.Count -lt 3) { Write-Host 'ERROR: the grafana service has no entrypoint guard in docker-compose.yml' -ForegroundColor Red; exit 2 }

# The live Grafana is only ever inspected (read-only), to prove this script did not touch it.
function Get-LiveGrafana { $s = (& docker inspect aiboard-grafana --format '{{.Id}} {{.State.StartedAt}} {{.State.Running}}' 2>$null); if ($LASTEXITCODE -eq 0) { "$s" } else { '' } }
$liveBefore = Get-LiveGrafana

function Get-Code([int]$port, [string]$value) {
    $pair = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("admin:$value"))
    $r = Invoke-WebRequest -Uri "http://127.0.0.1:$port/api/user" -Headers @{ Authorization = "Basic $pair" } -SkipHttpErrorCheck -TimeoutSec 10 -NoProxy -MaximumRedirection 0
    return [int]$r.StatusCode
}

function New-RunArgs([string]$name, [string]$mode, [string]$secretMount) {
    # docker run arguments up to (not including) the image. $mode: 'file' (password from the mounted file, compose's entrypoint guard),
    # 'default' (admin/admin), 'file-unguarded' (the same, but the image's own entrypoint: shows what the guard prevents).
    $a = @('run', '-d', '--name', $name, '--label', "com.docker.compose.project=$project", '-p', '127.0.0.1::3000',
        '-e', 'GF_SECURITY_DISABLE_BRUTE_FORCE_LOGIN_PROTECTION=true', '-e', 'GF_USERS_ALLOW_SIGN_UP=false',
        '-e', 'GF_AUTH_ANONYMOUS_ENABLED=false', '-e', 'GF_SECURITY_ADMIN_USER=admin')
    if ($mode -in 'file', 'file-unguarded') {
        $a += @('-e', 'GF_SECURITY_ADMIN_PASSWORD__FILE=/run/secrets/grafana_admin')
        if ($secretMount) { $a += @('-v', "$($secretMount.Replace('\', '/')):/run/secrets/grafana_admin:ro") }
    }
    else { $a += @('-e', 'GF_SECURITY_ADMIN_PASSWORD=admin') }
    if ($mode -eq 'file') { $a += @('--entrypoint', $entrypoint[0]) }
    return $a
}

function Wait-Health([string]$name, [int]$port) {
    $deadline = (Get-Date).AddSeconds(120)
    while ($true) {
        try {
            $r = Invoke-WebRequest -Uri "http://127.0.0.1:$port/api/health" -SkipHttpErrorCheck -TimeoutSec 5 -NoProxy
            if ([int]$r.StatusCode -eq 200) { return }
        }
        catch { }
        if ((Get-Date) -gt $deadline) { Write-Host "ERROR: $name did not become healthy" -ForegroundColor Red; exit 2 }
        Start-Sleep -Seconds 1
    }
}

function Start-Grafana([string]$mode, [string]$secretFile) {
    # Returns @{ Name; Port } once Grafana is healthy.
    $name = "p35c-grafana-" + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $containers.Add($name)
    $a = New-RunArgs $name $mode $secretFile
    $a += $image
    if ($mode -eq 'file') { $a += $entrypoint[1..($entrypoint.Count - 1)] }
    & docker @a *> $null
    if ($LASTEXITCODE -ne 0) { Write-Host "ERROR: could not start $name" -ForegroundColor Red; exit 2 }
    $mapped = (& docker port $name 3000/tcp | Select-Object -First 1)
    $port = [int](($mapped -split ':')[-1])
    Wait-Health $name $port
    return @{ Name = $name; Port = $port }
}

$wrongCounts = [System.Collections.Generic.List[int]]::new()
function Invoke-Script([hashtable]$g, [string]$action, [string]$secretPath, [string]$composeProject = $project, [string[]]$extra = @()) {
    $out = & pwsh -NoProfile -File $script $action -Container $g.Name -ComposeProject $composeProject -Port $g.Port -SecretPath $secretPath @extra 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $text = $out -join "`n"
    [void]$allOutput.AppendLine($text)
    $m = [regex]::Match($text, 'wrong-password sign-ins this run: (\d+)')
    $wrongCounts.Add($m.Success ? [int]$m.Groups[1].Value : 0)
    return [pscustomobject]@{ Code = $code; Text = $text }
}

function Start-Guarded([string]$mountHost, [switch]$NoMount, [switch]$Unguarded) {
    # A container that is meant to stop (or, unguarded, to start on admin/admin). Returns the container name.
    $name = "p35c-grafana-" + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $containers.Add($name)
    $mode = $Unguarded ? 'file-unguarded' : 'file'
    $a = New-RunArgs $name $mode ($NoMount ? '' : $mountHost)
    $a += $image
    if (-not $Unguarded) { $a += $entrypoint[1..($entrypoint.Count - 1)] }
    & docker @a *> $null
    if ($LASTEXITCODE -ne 0) { Write-Host "ERROR: could not start $name" -ForegroundColor Red; exit 2 }
    return $name
}

function Wait-Exit([string]$name, [int]$seconds = 60) {
    # The exit code once the container stops, or $null when it is still running after $seconds.
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        $s = (& docker inspect -f '{{.State.Running}} {{.State.ExitCode}}' $name 2>$null) -split ' '
        if ($s[0] -eq 'false') { return [int]$s[1] }
        Start-Sleep -Milliseconds 500
    }
    return $null
}

New-Item -ItemType Directory -Force -Path $tempDir | Out-Null
try {
    # ── a. fresh volume, password from the file ──
    $fileA = Join-Path $tempDir 'a-admin'
    $valueA = New-Value
    [IO.File]::WriteAllText($fileA, $valueA)
    $ga = Start-Grafana 'file' $fileA
    Add-Result 'a: the file value signs in on a fresh volume' ((Get-Code $ga.Port $valueA) -eq 200)
    Add-Result 'a: admin/admin is refused' ((Get-Code $ga.Port 'admin') -eq 401)
    $r = Invoke-Script $ga 'status' $fileA
    Add-Result 'a: status exits 0' ($r.Code -eq 0) "exit $($r.Code)"
    $before = [IO.File]::ReadAllBytes($fileA)
    $r = Invoke-Script $ga 'ensure' $fileA
    Add-Result 'a: ensure changes nothing' ($r.Code -eq 0 -and $r.Text -match 'Nothing changed' -and ((Get-Code $ga.Port $valueA) -eq 200) -and [Linq.Enumerable]::SequenceEqual($before, [IO.File]::ReadAllBytes($fileA)))

    # ── b. started on admin/admin, no file ──
    $fileB = Join-Path $tempDir 'b-admin'
    $gb = Start-Grafana 'default' $null
    Add-Result 'b: precondition, admin/admin signs in' ((Get-Code $gb.Port 'admin') -eq 200)
    $r = Invoke-Script $gb 'status' $fileB
    Add-Result 'b: status exits 1 while the file is missing and admin/admin still signs in' ($r.Code -eq 1 -and $r.Text -match 'admin/admin still signs in')
    $r = Invoke-Script $gb 'ensure' $fileB
    Add-Result 'b: ensure exits 0' ($r.Code -eq 0) "exit $($r.Code)"
    if (-not $IsWindows) {
        Add-Result 'b: the file is mode 0644 (Grafana runs as another user)' ([IO.File]::GetUnixFileMode($fileB) -eq [IO.UnixFileMode]'UserRead, UserWrite, GroupRead, OtherRead')
    }
    $bytes = if (Test-Path -LiteralPath $fileB -PathType Leaf) { [IO.File]::ReadAllBytes($fileB) } else { @() }
    $text = [Text.Encoding]::ASCII.GetString($bytes)
    $valueB = $text
    $values.Add($valueB)
    Add-Result 'b: the file is 43 characters of base64url, no newline' ($bytes.Length -eq 43 -and $text -match '^[A-Za-z0-9_-]{43}$')
    Add-Result 'b: the exact file value signs in' ((Get-Code $gb.Port $valueB) -eq 200)
    Add-Result 'b: admin/admin is refused' ((Get-Code $gb.Port 'admin') -eq 401)
    $r = Invoke-Script $gb 'status' $fileB
    Add-Result 'b: status exits 0' ($r.Code -eq 0) "exit $($r.Code)"

    # ── c. rotate ──
    $r = Invoke-Script $gb 'rotate' $fileB
    $valueC = if (Test-Path -LiteralPath $fileB -PathType Leaf) { [IO.File]::ReadAllText($fileB) } else { '' }
    $values.Add($valueC)
    Add-Result 'c: rotate exits 0 and the file changed' ($r.Code -eq 0 -and $valueC -ne $valueB -and $valueC -match '^[A-Za-z0-9_-]{43}$')
    Add-Result 'c: the new value signs in' ((Get-Code $gb.Port $valueC) -eq 200)
    Add-Result 'c: the old value is refused' ((Get-Code $gb.Port $valueB) -eq 401)
    Add-Result 'c: no temp file is left behind' (-not (Test-Path -LiteralPath "$fileB.new"))

    # ── d. refusals (container b, which now signs in with $valueC) ──
    $folder = Join-Path $tempDir 'folder-admin'
    New-Item -ItemType Directory -Path $folder | Out-Null
    $r = Invoke-Script $gb 'ensure' $folder
    Add-Result 'd: a folder at the path is refused' ($r.Code -eq 1 -and (Test-Path -LiteralPath $folder -PathType Container))

    $bad = Join-Path $tempDir 'bad-admin'
    [IO.File]::WriteAllText($bad, 'too-short')
    $r = Invoke-Script $gb 'ensure' $bad
    Add-Result 'd: a malformed file is refused and left unchanged' ($r.Code -eq 1 -and [IO.File]::ReadAllText($bad) -eq 'too-short')

    $r = Invoke-Script $gb 'ensure' $fileB 'some-other-project'
    Add-Result 'd: a container of another compose project is refused' ($r.Code -eq 1 -and $r.Text -match 'belongs to compose project')

    $r = Invoke-Script @{ Name = 'p35c-no-such-container'; Port = $gb.Port } 'ensure' $fileB
    Add-Result 'd: a missing container is refused' ($r.Code -eq 1)

    Add-Result 'd: the refusals changed nothing (the rotated value still signs in)' ((Get-Code $gb.Port $valueC) -eq 200)

    # ── e. status exit codes (container b signs in with $valueC; container a with $valueA) ──
    $wrongFile = Join-Path $tempDir 'e-wrong-admin'
    [IO.File]::WriteAllText($wrongFile, (New-Value))
    $r = Invoke-Script $gb 'status' $wrongFile
    Add-Result 'e: status exits 1 when the file password does not sign in' ($r.Code -eq 1 -and $r.Text -match 'does NOT sign in')
    $r = Invoke-Script $ga 'status' (Join-Path $tempDir 'e-missing-admin')
    Add-Result 'e: status exits 0 when the file is missing and admin/admin is refused' ($r.Code -eq 0 -and $r.Text -match 'admin/admin is refused')

    # ── f. the entrypoint guard ──
    # f0: without the guard, the upstream run.sh does not stop on a folder at the secret path: Grafana starts on admin/admin.
    $folderF = Join-Path $tempDir 'f-folder'
    New-Item -ItemType Directory -Path $folderF | Out-Null
    $u = Start-Guarded $folderF -Unguarded
    $uPort = [int]((& docker port $u 3000/tcp | Select-Object -First 1) -split ':')[-1]
    Wait-Health $u $uPort
    Add-Result 'f0: without the guard a folder at the secret path starts Grafana on admin/admin (what the guard prevents)' ((Get-Code $uPort 'admin') -eq 200)
    & docker rm -f -v $u *> $null

    # f1..f3: with compose's guard the container exits non-zero and nothing ever answers.
    $emptyF = Join-Path $tempDir 'f-empty'
    [IO.File]::WriteAllText($emptyF, '')
    foreach ($case in @(@('a folder', $folderF, $false), @('an empty file', $emptyF, $false), @('no mount at all', '', $true))) {
        $c = Start-Guarded $case[1] -NoMount:$case[2]
        $exit = Wait-Exit $c
        $logs = (& docker logs $c 2>&1 | ForEach-Object { "$_" }) -join ' '
        $answered = $false
        try {
            $mp = (& docker port $c 3000/tcp 2>$null | Select-Object -First 1)
            if ($mp) { $answered = (Get-Code ([int](($mp -split ':')[-1])) 'admin') -eq 200 }
        }
        catch { }
        Add-Result "f: the guard stops the container for $($case[0])" ($null -ne $exit -and $exit -ne 0 -and $logs -match 'grafana_admin is missing' -and -not $answered) "exit $exit"
    }

    # ── g. `up` in a throwaway compose project ──
    $upProject = 'p35c-uptest-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $upName = 'p35c-up-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start(); $upPort = ([Net.IPEndPoint]$listener.LocalEndpoint).Port; $listener.Stop()
    $override = Join-Path $tempDir 'override.yml'
    [IO.File]::WriteAllText($override, @"
services:
  grafana:
    container_name: $upName
    ports: !override
      - "127.0.0.1:${upPort}:3000"
    volumes: !override
      - up-data:/var/lib/grafana
    depends_on: !reset null
    secrets: !override
      - grafana_admin
    environment:
      GF_SECURITY_DISABLE_BRUTE_FORCE_LOGIN_PROTECTION: "true"
volumes:
  up-data: {}
"@)
    $fileG = Join-Path $tempDir 'g-admin'
    $ug = @{ Name = $upName; Port = $upPort }
    $upArgs = @('-ComposeFile', $override, '-NoDatabaseCheck')
    $containers.Add($upName)
    try {
        $r = Invoke-Script $ug 'up' $fileG $upProject $upArgs
        $valueG = if (Test-Path -LiteralPath $fileG -PathType Leaf) { [IO.File]::ReadAllText($fileG) } else { '' }
        $values.Add($valueG)
        Add-Result 'g: up creates the file and starts Grafana' ($r.Code -eq 0 -and $valueG -match '^[A-Za-z0-9_-]{43}$') "exit $($r.Code)"
        Add-Result 'g: the exact file value signs in and admin/admin is refused' ((Get-Code $upPort $valueG) -eq 200 -and (Get-Code $upPort 'admin') -eq 401)
        $id1 = (& docker inspect -f '{{.Id}}' $upName 2>$null)

        $r = Invoke-Script $ug 'up' $fileG $upProject $upArgs
        $id2 = (& docker inspect -f '{{.Id}}' $upName 2>$null)
        Add-Result 'g: a second up recreates the container and the password stays' ($r.Code -eq 0 -and $id1 -and $id2 -and $id1 -ne $id2 -and (Get-Code $upPort $valueG) -eq 200 -and $r.Text -match 'Nothing changed')

        Remove-Item -LiteralPath $fileG -Force
        $r = Invoke-Script $ug 'up' $fileG $upProject $upArgs
        $valueG2 = if (Test-Path -LiteralPath $fileG -PathType Leaf) { [IO.File]::ReadAllText($fileG) } else { '' }
        $values.Add($valueG2)
        Add-Result 'g: with the file deleted, up makes a new file and applies it to the old volume' ($r.Code -eq 0 -and $valueG2 -ne $valueG -and $valueG2 -match '^[A-Za-z0-9_-]{43}$' -and (Get-Code $upPort $valueG2) -eq 200 -and (Get-Code $upPort $valueG) -eq 401)

        $r = Invoke-Script $ug 'up' $folder $upProject $upArgs
        Add-Result 'g: up refuses a folder at the file path before touching Grafana' ($r.Code -eq 1 -and (Get-Code $upPort $valueG2) -eq 200)
    }
    finally {
        $env:AIBOARD_GRAFANA_ADMIN_FILE = $fileG
        & docker compose -p $upProject -f (Join-Path $root 'docker-compose.yml') -f $override --profile metrics down -v *> $null
        Remove-Item Env:AIBOARD_GRAFANA_ADMIN_FILE -ErrorAction SilentlyContinue
    }

    # ── h. probes, leaks, the live container ──
    Add-Result 'h: no run made more than one wrong-password sign-in' (@($wrongCounts | Where-Object { $_ -gt 1 }).Count -eq 0) "max $(($wrongCounts | Measure-Object -Maximum).Maximum)"
    $joined = $allOutput.ToString()
    $leaked = @($values | Where-Object { $_ -and $joined.Contains($_) })
    Add-Result 'h: no output of the script under test contains a password value' ($leaked.Count -eq 0)
    Add-Result 'h: the live aiboard-grafana was not changed (read-only inspect, same id and start time)' ((Get-LiveGrafana) -eq $liveBefore) ($liveBefore ? 'live container present' : 'no live container here')
}
finally {
    foreach ($c in $containers) { & docker rm -f -v $c *> $null }
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}

$failed = @($results | Where-Object { -not $_.Ok })
Write-Host ''
Write-Host "$($results.Count - $failed.Count) of $($results.Count) passed."
if ($failed.Count -gt 0) { exit 1 }
exit 0

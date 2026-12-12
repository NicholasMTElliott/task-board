#Requires -Version 7.4
<#
.SYNOPSIS
  Creates (and migrates) a scratch database in the board's Postgres for tests, so a new migration never lands on the live `aiboard` database before it is merged.

.DESCRIPTION
  Tests use `aiboard_test` by default (dotnet test, npm run test:e2e). For another name:  $env:TASKBOARD_TEST_PG_DATABASE = 'aiboard_other'
  The tests keep using the password from the owner file; only the database name changes.
    - The name must match ^aiboard_[a-z0-9_]{1,40}$ (never `aiboard` itself).
    - The database is created over the container socket (docker exec ... psql -U aiboard, trusted) when it is missing.
    - -Reset drops it first and creates it again.
    - Migrations run with `docker compose -p task-board run --rm --no-deps migrate` pointed at the scratch database, so the live Postgres
      container is never recreated. Run it again after adding a migration.
  Refuses when aiboard-postgres is not running or belongs to another compose project.

.PARAMETER Name
  Scratch database name. Default: aiboard_test.
.PARAMETER Reset
  Drop the database first.
#>
[CmdletBinding()]
param(
    [ValidatePattern('^aiboard_[a-z0-9_]{1,40}$')][string]$Name = 'aiboard_test',
    [switch]$Reset
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$container = 'aiboard-postgres'
$composeProject = 'task-board'

function Stop-Script([string]$text) { Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

if ($Name -cnotmatch '\A[a-z0-9_]+\z' -or $Name -ceq 'aiboard') { throw "Refusing database name '$Name': only lower-case letters, digits and '_' are allowed, and never the live name." }

$running = (& docker inspect -f '{{.State.Running}}' $container 2>$null)
if ($LASTEXITCODE -ne 0 -or "$running".Trim() -ne 'true') { Stop-Script "$container is not running. Start the board's Postgres first (pwsh scripts/start.ps1 or board.ps1 up); this script never starts it." }
$owner = (& docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' $container 2>$null)
if ("$owner".Trim() -ne $composeProject) { Stop-Script "$container belongs to compose project '$owner', not '$composeProject'. Refusing." }

function Invoke-Psql([string]$sql) {
    $out = & docker exec $container psql -X -At -U aiboard -d postgres -v ON_ERROR_STOP=1 -c $sql 2>&1
    if ($LASTEXITCODE -ne 0) { Stop-Script "psql failed: $out" }
    return "$out".Trim()
}

if ($Reset) {
    Invoke-Psql "DROP DATABASE IF EXISTS $Name WITH (FORCE)" | Out-Null
    Write-Host "Dropped $Name."
}
$exists = Invoke-Psql "SELECT 1 FROM pg_database WHERE datname = '$Name'"
if ($exists -ne '1') {
    Invoke-Psql "CREATE DATABASE $Name OWNER aiboard" | Out-Null
    Write-Host "Created $Name."
}

Push-Location $root
try {
    & docker compose -p $composeProject run --rm --no-deps migrate "-url=jdbc:postgresql://postgres:5432/$Name" -user=aiboard -locations=filesystem:/flyway/sql -connectRetries=5 migrate
    if ($LASTEXITCODE -ne 0) { Stop-Script "Migration of $Name failed (exit $LASTEXITCODE). If the password file is missing run: pwsh scripts/db-password.ps1 ensure" }
}
finally { Pop-Location }

if ($Name -ceq 'aiboard_test') { Write-Host "Ready. Tests use $Name by default." }
else { Write-Host "Ready. Run tests with: `$env:TASKBOARD_TEST_PG_DATABASE = '$Name'" }

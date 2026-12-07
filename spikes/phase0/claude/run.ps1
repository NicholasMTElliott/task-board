<#
Phase 0.1 + 0.7 spike: `claude -p` on the SUBSCRIPTION inside a hardened container, through the egress proxy.

Prereqs (owner, once):
  1. claude setup-token            # browser login; prints a long-lived OAuth token
  2. Save it OUTSIDE the repo:  %USERPROFILE%\.aiboard\claude.env   containing one line:
        CLAUDE_CODE_OAUTH_TOKEN=<token>
  3. Egress proxy up:  spikes/phase0/egress/run.ps1

0.1: one run. Proof = JSON result + no ANTHROPIC_API_KEY anywhere + owner sees plan usage move, API console $0.
0.7: two runs at once on the same login. Proof = both succeed, no auth/rate errors.
#>
param(
  [string]$Image = "aiboard-agent-sandbox:spike",
  [string]$EnvFile = (Join-Path $env:USERPROFILE ".aiboard\claude.env"),
  [string]$Model = "haiku"
)
$ErrorActionPreference = "Stop"
if (-not (Test-Path $EnvFile)) { throw "Missing $EnvFile (see prereqs in this script's header)" }
if ((Get-Content $EnvFile -Raw) -match 'ANTHROPIC_API_KEY') { throw "$EnvFile must not contain ANTHROPIC_API_KEY" }
if ((docker inspect -f '{{.State.Status}}' aiboard-egress-proxy 2>$null) -ne "running") { throw "Egress proxy not running; run spikes/phase0/egress/run.ps1" }

$hardened = @(
  "--rm", "--network", "aiboard-egress-spike_agents",
  "--user", "1000:1000", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
  "--read-only", "--tmpfs", "/tmp:rw,nosuid,nodev,size=256m", "--tmpfs", "/home/agent:rw,nosuid,nodev,size=256m,uid=1000,gid=1000",
  "--pids-limit", "512", "--memory", "2g", "--cpus", "2",
  "--env-file", $EnvFile,
  "-e", "HTTPS_PROXY=http://egress-proxy:3128", "-e", "HTTP_PROXY=http://egress-proxy:3128", "-e", "NODE_USE_ENV_PROXY=1",
  "-e", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1",
  $Image
)

function Invoke-ClaudeRun([string]$label) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $out = & docker run @hardened claude -p "Reply with exactly: OK $label" --model $Model --output-format json 2>&1 | Out-String
  $sw.Stop()
  $json = $null; try { $json = ($out.Trim() -split "`n" | Select-Object -Last 1) | ConvertFrom-Json } catch {}
  [pscustomobject]@{
    Run = $label; ExitCode = $LASTEXITCODE; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
    Result = if ($json) { $json.result } else { "" }; IsError = if ($json) { $json.is_error } else { $true }
    ApiKeySource = if ($json -and $json.PSObject.Properties['apiKeySource']) { $json.apiKeySource } else { "n/a" }
    Raw = if ($json) { "" } else { ($out -replace '\s+', ' ').Substring(0, [math]::Min(200, $out.Length)) }
  }
}

# Proof the container has no API key in its environment.
$envCheck = (& docker run @hardened sh -c 'env | grep -c "^ANTHROPIC_API_KEY=" || true' 2>&1 | Out-String).Trim()

"== 0.1 single run"; $single = Invoke-ClaudeRun "single"; $single | Format-List

"== 0.7 two concurrent runs"
$jobs = 1..2 | ForEach-Object {
  $n = $_
  Start-Job -ScriptBlock {
    param($hardened, $model, $n)
    $out = & docker run @hardened claude -p "Reply with exactly: OK concurrent-$n" --model $model --output-format json 2>&1 | Out-String
    [pscustomobject]@{ Run = "concurrent-$n"; ExitCode = $LASTEXITCODE; Out = $out }
  } -ArgumentList (,$hardened), $Model, $n
}
$conc = $jobs | Wait-Job | Receive-Job
$jobs | Remove-Job
$concRows = $conc | ForEach-Object {
  $j = $null; try { $j = ($_.Out.Trim() -split "`n" | Select-Object -Last 1) | ConvertFrom-Json } catch {}
  [pscustomobject]@{ Run = $_.Run; ExitCode = $_.ExitCode; Result = if ($j) { $j.result } else { "" }; IsError = if ($j) { $j.is_error } else { $true } }
}
$concRows | Format-Table -AutoSize

$pass01 = ($single.ExitCode -eq 0 -and -not $single.IsError -and $single.Result -match 'OK single' -and $envCheck -eq '0')
$pass07 = (@($concRows | Where-Object { $_.ExitCode -eq 0 -and -not $_.IsError }).Count -eq 2)

$concDetail = ($concRows | ForEach-Object { '{0}: exit {1} `{2}`' -f $_.Run, $_.ExitCode, $_.Result }) -join '; '
$md = @(
  "# 0.1 / 0.7 Claude subscription in hardened container — results", "",
  "Run: $(Get-Date -Format 'yyyy-MM-dd HH:mm') · image ``$Image`` · model ``$Model`` · via egress proxy", "",
  "| Check | Result | Detail |", "|---|---|---|",
  "| ANTHROPIC_API_KEY in container env | $(if ($envCheck -eq '0') {'**PASS** absent'} else {'**FAIL** present'}) | count=$envCheck |",
  "| 0.1 single ``claude -p`` | **$(if ($pass01) {'PASS'} else {'FAIL'})** | exit $($single.ExitCode), $($single.Seconds)s, result ``$($single.Result)``, apiKeySource ``$($single.ApiKeySource)`` $($single.Raw) |",
  "| 0.7 two concurrent runs | **$(if ($pass07) {'PASS'} else {'FAIL'})** | $concDetail |",
  "", "Owner check (manual): plan usage page moved; Anthropic API console shows no spend."
)
$md | Set-Content -Encoding utf8 (Join-Path $PSScriptRoot "results.md")
if (-not ($pass01 -and $pass07)) { exit 1 }

<#
Phase 0.3 spike: Codex on a ChatGPT login held in a per-worker WRITABLE volume.

Why a dedicated login (not a copy of the host's ~/.codex/auth.json): refresh tokens rotate, so two
copies refreshing independently can invalidate each other. One login per worker, used serially.

Step 1 (owner, once; interactive — run in your own terminal):
    pwsh spikes/phase0/codex/run.ps1 -Login
  Prints a device code + URL; approve it in the browser. (Device-code login must be enabled in
  ChatGPT settings → Security.) Token lands in docker volume $Volume, never on the host filesystem.

Step 2 (me): pwsh spikes/phase0/codex/run.ps1
  Proof: run 1 succeeds; a brand-new container on the same volume runs without re-login;
  auth.json hash + last_refresh recorded so a later re-run shows refresh write-back.
#>
param(
  [switch]$Login,
  [string]$Volume = "aiboard-codex-auth-w1",
  [string]$Image = "aiboard-codex-sandbox:spike",
  [string]$Model = ""
)
$ErrorActionPreference = "Stop"
if ((docker inspect -f '{{.State.Status}}' aiboard-egress-proxy 2>$null) -ne "running") { throw "Egress proxy not running; run spikes/phase0/egress/run.ps1" }
docker volume create $Volume | Out-Null

$base = @(
  "--rm", "--init", "--network", "aiboard-egress-spike_agents",
  "--user", "1000:1000", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
  "--read-only", "--tmpfs", "/tmp:rw,nosuid,nodev,size=256m",
  "-v", "${Volume}:/home/agent/.codex",
  "-e", "HTTPS_PROXY=http://egress-proxy:3128", "-e", "HTTP_PROXY=http://egress-proxy:3128", "-e", "NODE_USE_ENV_PROXY=1",
  "--pids-limit", "512", "--memory", "2g"
)

# Volume is created root-owned; make it writable by the agent user once.
docker run --rm -v "${Volume}:/v" --entrypoint sh $Image -c "chown 1000:1000 /v" 2>$null | Out-Null

if ($Login) {
  & docker run -it @base $Image codex login --device-auth
  exit $LASTEXITCODE
}

function Get-AuthState {
  $js = "const f=require('os').homedir()+'/.codex/auth.json';const fs=require('fs');if(!fs.existsSync(f)){console.log('missing');process.exit(0)}const b=fs.readFileSync(f);const j=JSON.parse(b);console.log(require('crypto').createHash('sha256').update(b).digest('hex').slice(0,12)+' '+(j.last_refresh||'n/a')+' '+(j.auth_mode||(j.tokens?'chatgpt':'?')))"
  (& docker run @base -e NODE_NO_WARNINGS=1 $Image node -e $js 2>&1 | Out-String).Trim()
}

$before = Get-AuthState
if ($before -eq "missing") { throw "No login in volume $Volume. Run: pwsh spikes/phase0/codex/run.ps1 -Login" }

$modelArgs = if ($Model) { @("-m", $Model) } else { @() }
function Invoke-CodexRun([string]$label) {
  # Judge only Codex's final message (-o), never stdout: stdout echoes the prompt, which contains "OK $label".
  $m = ($modelArgs -join ' ')
  $sh = "codex exec --skip-git-repo-check --dangerously-bypass-approvals-and-sandbox $m -o /tmp/last.txt 'Reply with exactly: OK $label' >/tmp/log.txt 2>&1; echo EXIT=`$?; echo LAST=`$(cat /tmp/last.txt 2>/dev/null); tail -n 3 /tmp/log.txt"
  $out = & docker run @base -e NODE_NO_WARNINGS=1 -w /tmp $Image sh -c $sh 2>&1 | Out-String
  $exit = if ($out -match 'EXIT=(\d+)') { [int]$Matches[1] } else { $LASTEXITCODE }
  $last = if ($out -match 'LAST=(.*)') { $Matches[1].Trim() } else { "" }
  [pscustomobject]@{ Run = $label; Exit = $exit; Ok = ($exit -eq 0 -and $last -eq "OK $label"); Tail = "final: '$last'" }
}

$r1 = Invoke-CodexRun "run1"
$mid = Get-AuthState
$r2 = Invoke-CodexRun "fresh-container"   # new container, same volume, no login step
$after = Get-AuthState

$r1, $r2 | Format-Table -AutoSize
"auth.json (hash last_refresh mode): before=$before | mid=$mid | after=$after"

$pass = $r1.Ok -and $r2.Ok
$md = @("# 0.3 Codex per-worker writable auth — results", "",
  "Run: $(Get-Date -Format 'yyyy-MM-dd HH:mm') · image ``$Image`` · volume ``$Volume`` · via egress proxy", "",
  "| Check | Result | Detail |", "|---|---|---|",
  "| Run 1 | **$(if ($r1.Ok) {'PASS'} else {'FAIL'})** | exit $($r1.Exit) · $($r1.Tail -replace '\|','/') |",
  "| Fresh container, same volume, no re-login | **$(if ($r2.Ok) {'PASS'} else {'FAIL'})** | exit $($r2.Exit) · $($r2.Tail -replace '\|','/') |",
  "| auth.json state (hash · last_refresh · mode) | info | before ``$before`` · after ``$after`` |", "",
  "Refresh write-back: re-run after ~8 days (or after a 401) and confirm the hash and last_refresh change while runs keep passing.")
$md | Set-Content -Encoding utf8 (Join-Path $PSScriptRoot "results.md")
if (-not $pass) { exit 1 }

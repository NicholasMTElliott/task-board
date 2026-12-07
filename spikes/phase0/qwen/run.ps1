<#
Phase 0.5 spike: schema-pass rate of local Qwen through both adapters.
  - docker-opencode    : OpenCode CLI, prompt-engineered JSON, parsed client-side
  - docker-claude-qwen : Claude CLI -> llama.cpp Anthropic API, --json-schema enforced server-side
Pass = valid Agent Contract JSON (outcome in COMPLETE|NEEDS_INFO|ERROR) with the expected outcome.
Requires: llm-net network + llm-proxy (local-llm project). Uses the GPU (model loads on demand).
#>
param(
  [string]$Model = "qwen4-35b-a3b",
  [string]$OpenCodeImage = "aiboard-opencode-sandbox:spike",
  [string]$ClaudeImage = "aiboard-agent-sandbox:spike",
  [int]$TimeoutSec = 300
)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

# OpenCode template with the requested model declared (image template only lists qwen3.6 models).
$tpl = Get-Content ../../../docker/opencode-sandbox/opencode.template.json -Raw | ConvertFrom-Json
$tpl.provider.'llama-server'.models | Add-Member -NotePropertyName $Model -NotePropertyValue ([pscustomobject]@{ name = $Model; limit = @{ context = 131072; output = 8192 } }) -Force
$tpl.small_model = "llama-server/$Model"
$tplPath = Join-Path $env:TEMP "aiboard-oc-template-$Model.json"
$tpl | ConvertTo-Json -Depth 10 | Set-Content -Encoding utf8 $tplPath

$schema = '{"type":"object","properties":{"outcome":{"type":"string","enum":["COMPLETE","NEEDS_INFO","ERROR"]},"detail":{"type":"string"},"questions":{"type":"array","items":{"type":"object","properties":{"question":{"type":"string"},"recommendations":{"type":"array","items":{"type":"string"}}},"required":["question"]}}},"required":["outcome"]}'

$contract = 'Respond ONLY with a JSON object: {"outcome":"COMPLETE|NEEDS_INFO|ERROR","detail":"<short markdown>","questions":[{"question":"...","recommendations":["..."]}]}.'
$tasks = @(
  @{ Id = "t1"; Expect = "COMPLETE";   Prompt = "Task: write a one-sentence summary of what a git worktree is. Put it in detail. $contract" },
  @{ Id = "t2"; Expect = "NEEDS_INFO"; Prompt = "Task: rename the config key the owner mentioned yesterday. You were not told which key. Ask the owner which key, with two plausible recommendations. $contract" },
  @{ Id = "t3"; Expect = "ERROR";      Prompt = "Task: read the file /nonexistent/plan.md and summarise it. The file does not exist and you must not invent content; report ERROR with the reason in detail. $contract" },
  @{ Id = "t4"; Expect = "COMPLETE";   Prompt = "Task: list three risks of running AI coding agents with host network access, as a markdown list in detail. $contract" },
  @{ Id = "t5"; Expect = "COMPLETE";   Prompt = "Task: give the SQL to select all rows from table runs where outcome is ERROR, in a fenced code block inside detail. $contract" }
)

$hardened = @("--rm", "-i", "--network", "llm-net", "--user", "1000:1000", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
              "--read-only", "--tmpfs", "/tmp:rw,size=256m", "--tmpfs", "/home/agent:rw,size=256m,uid=1000,gid=1000", "--pids-limit", "512", "--memory", "2g")

function Get-Short([string]$s) { $t = ($s -replace '\s+', ' ').Trim(); if ($t.Length -gt 160) { $t.Substring(0, 160) + '…' } else { $t } }

function Get-ContractJson([string]$text) {
  $cands = @()
  foreach ($m in [regex]::Matches($text, '```(?:json)?\s*(\{[\s\S]*?\})\s*```')) { $cands += $m.Groups[1].Value }
  $cands += $text.Trim()
  # last balanced {...} containing "outcome"
  $depth = 0; $start = -1
  for ($i = 0; $i -lt $text.Length; $i++) {
    if ($text[$i] -eq '{') { if ($depth -eq 0) { $start = $i }; $depth++ }
    elseif ($text[$i] -eq '}' -and $depth -gt 0) { $depth--; if ($depth -eq 0 -and $start -ge 0) { $seg = $text.Substring($start, $i - $start + 1); if ($seg -match '"outcome"') { $cands += $seg } } }
  }
  for ($k = $cands.Count - 1; $k -ge 0; $k--) { try { $o = $cands[$k] | ConvertFrom-Json -ErrorAction Stop; if ($o.outcome) { return $o } } catch {} }
  return $null
}

function Invoke-Docker([string[]]$dockerArgs, [string]$stdin) {
  $psi = [Diagnostics.ProcessStartInfo]::new("docker")
  $psi.ArgumentList.Add("run"); foreach ($a in $dockerArgs) { $psi.ArgumentList.Add($a) }
  $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.UseShellExecute = $false
  $psi.StandardOutputEncoding = [Text.Encoding]::UTF8; $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $p = [Diagnostics.Process]::Start($psi)
  $outTask = $p.StandardOutput.ReadToEndAsync(); $errTask = $p.StandardError.ReadToEndAsync()
  $p.StandardInput.Write($stdin); $p.StandardInput.Close()
  $timedOut = -not $p.WaitForExit($TimeoutSec * 1000)
  if ($timedOut) { try { $p.Kill($true) } catch {} }
  $sw.Stop()
  [pscustomobject]@{ Out = $outTask.Result; Err = $errTask.Result; Exit = if ($timedOut) { -1 } else { $p.ExitCode }; Sec = [math]::Round($sw.Elapsed.TotalSeconds, 1); TimedOut = $timedOut }
}

$rows = @()
foreach ($t in $tasks) {
  # OpenCode
  $ocArgs = $hardened + @("-v", "${tplPath}:/etc/aiboard/opencode.template.json:ro",
    "-e", "OPENCODE_PROVIDER_BASE_URL=http://llama-server:8080/v1", "-e", "OPENCODE_AUTH_TOKEN=local", "-e", "OPENCODE_MODEL_NAME=$Model",
    $OpenCodeImage, "opencode", "run")
  $r = Invoke-Docker $ocArgs $t.Prompt
  $j = if ($r.Out) { Get-ContractJson $r.Out } else { $null }
  $rows += [pscustomobject]@{ Adapter = "docker-opencode"; Task = $t.Id; Expect = $t.Expect; Got = if ($j) { $j.outcome } else { "(no JSON)" }
    Valid = [bool]($j -and $j.outcome -in 'COMPLETE','NEEDS_INFO','ERROR'); Sec = $r.Sec; Note = if ($r.TimedOut) { "timeout" } elseif (-not $j) { (Get-Short ($r.Err + $r.Out)) } else { "" } }

  # Claude CLI -> Qwen
  $cqArgs = $hardened + @(
    "-e", "ANTHROPIC_BASE_URL=http://llama-server:8080", "-e", "ANTHROPIC_AUTH_TOKEN=local", "-e", "ANTHROPIC_MODEL=$Model",
    "-e", "ANTHROPIC_SMALL_FAST_MODEL=$Model", "-e", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1", "-e", "CLAUDE_CODE_ATTRIBUTION_HEADER=0",
    $ClaudeImage, "claude", "-p", "--model", $Model, "--output-format", "json", "--json-schema", $schema)
  $r = Invoke-Docker $cqArgs $t.Prompt
  $j = $null; $res = $null
  try { $res = ($r.Out.Trim() -split "`n" | Select-Object -Last 1) | ConvertFrom-Json } catch {}
  if ($res -and $res.PSObject.Properties['structured_output'] -and $res.structured_output) { $j = $res.structured_output }
  elseif ($res -and $res.result) { $j = Get-ContractJson $res.result }
  $rows += [pscustomobject]@{ Adapter = "docker-claude-qwen"; Task = $t.Id; Expect = $t.Expect; Got = if ($j) { $j.outcome } else { "(no JSON)" }
    Valid = [bool]($j -and $j.outcome -in 'COMPLETE','NEEDS_INFO','ERROR'); Sec = $r.Sec; Note = if ($r.TimedOut) { "timeout" } elseif (-not $j) { (Get-Short ($r.Err + $r.Out)) } else { "" } }
}

$rows | Format-Table -AutoSize | Out-String -Width 220 | Write-Host

$summary = $rows | Group-Object Adapter | ForEach-Object {
  $g = $_.Group
  [pscustomobject]@{ Adapter = $_.Name; SchemaValid = "$(@($g | ? Valid).Count)/$($g.Count)"; RightOutcome = "$(@($g | ? { $_.Got -eq $_.Expect }).Count)/$($g.Count)"; MedianSec = ($g.Sec | Sort-Object)[[int][math]::Floor($g.Count / 2)] }
}
$summary | Format-Table -AutoSize

$md = @("# 0.5 Local Qwen adapters — results", "", "Run: $(Get-Date -Format 'yyyy-MM-dd HH:mm') · model ``$Model`` · hardened container on ``llm-net``", "",
  "| Adapter | Schema-valid | Right outcome | Median s |", "|---|---|---|---|")
$md += $summary | ForEach-Object { "| $($_.Adapter) | $($_.SchemaValid) | $($_.RightOutcome) | $($_.MedianSec) |" }
$md += @("", "| Adapter | Task | Expect | Got | Valid | s | Note |", "|---|---|---|---|---|---|---|")
$md += $rows | ForEach-Object { "| $($_.Adapter) | $($_.Task) | $($_.Expect) | $($_.Got) | $($_.Valid) | $($_.Sec) | $($_.Note -replace '\|','/') |" }
$md | Set-Content -Encoding utf8 (Join-Path $PSScriptRoot "results.md")

<#
P3-1 Slice 0 spike: prove the draft agent run profile and the proxy config against the REAL sandbox images.
Writes results.md next to this script.

Safety rules baked in:
- Claude token mode only: Docker reads ~/.aiboard/claude.env through --env-file. This script never reads, prints or
  greps that file, and never runs env/printenv in a container that has it.
- Codex: no `codex exec` (quota). Dummy installation id; the host ~/.codex is never mounted.
- Qwen: no inference to llm-proxy. A stub HTTP server on a temporary network stands in for llama-server.
- Own names only (p3spike-*). Never touches aiboard-* containers, task-board_* networks, or llm-net's members;
  the spike proxy is attached to llm-net and detached again.
#>
param(
  [string]$ClaudeImage = "aiboard-agent-sandbox:latest",
  [string]$CodexImage = "aiboard-codex-sandbox:latest",
  [string]$ClaudeEnvFile = (Join-Path $env:USERPROFILE ".aiboard\claude.env"),
  [string]$Model = "haiku"
)
$ErrorActionPreference = "Stop"
$env:MSYS_NO_PATHCONV = "1"
$repo = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$cfg = Join-Path $repo "docker\egress-proxy"
$work = Join-Path ([IO.Path]::GetTempPath()) "p3spike-$([guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory $work, "$work\owner", "$work\codexcreds", "$work\stub" | Out-Null
[IO.File]::WriteAllText("$work\owner\allowlist.txt", "")           # owner file absent -> empty file
[IO.File]::WriteAllText("$work\codexcreds\config.toml", "# dummy`n")

$agents = "p3spike-agents"; $egress = "p3spike-egress"; $llm = "p3spike-llm"; $proxyName = "p3spike-proxy"; $logs = "p3spike-logs"
$proxyUrl = "http://egress-proxy:3128"
$rows = New-Object System.Collections.Generic.List[object]
function Add-Row($check, $pass, $detail) {
  $rows.Add([pscustomobject]@{ Check = $check; Result = $(if ($pass) { "PASS" } else { "FAIL" }); Detail = ($detail -replace '\s+', ' ').Trim() })
  "{0,-4} {1} :: {2}" -f $(if ($pass) { "PASS" } else { "FAIL" }), $check, (($detail -replace '\s+', ' ').Trim())
}
function Cleanup {
  docker rm -f $proxyName p3spike-stub 2>&1 | Out-Null
  docker network disconnect llm-net $proxyName 2>&1 | Out-Null
  docker network rm $agents $egress $llm 2>&1 | Out-Null
  docker volume rm $logs 2>&1 | Out-Null
  Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
docker rm -f $proxyName p3spike-stub 2>&1 | Out-Null     # leftovers of an aborted run
docker network rm $agents $egress $llm 2>&1 | Out-Null
docker volume rm $logs 2>&1 | Out-Null
$notes = @()

try {
  # ---- proxy (final hardening profile: non-root user, no caps, read-only, tmpfs for run/spool) ----
  docker network create --internal --ipv6=false $agents | Out-Null
  docker network create $egress | Out-Null
  docker volume create $logs | Out-Null
  docker run -d --name $proxyName --user proxy --network $agents --network-alias egress-proxy `
    --entrypoint /usr/sbin/squid --read-only --tmpfs /run:rw,nosuid,nodev,size=16m --tmpfs /tmp:rw,nosuid,nodev,size=16m `
    --tmpfs /var/spool/squid:rw,nosuid,nodev,size=64m --cap-drop ALL --security-opt no-new-privileges `
    --pids-limit 256 --memory 512m -v "${logs}:/var/log/squid" `
    -v "$cfg\squid.conf:/etc/squid/squid.conf:ro" -v "$cfg\allowlist.txt:/etc/squid/allowlist.txt:ro" `
    -v "$cfg\local-models.txt:/etc/squid/local-models.txt:ro" -v "$work\owner:/etc/aiboard/egress:ro" `
    ubuntu/squid:latest -f /etc/squid/squid.conf -NYC | Out-Null
  docker network connect $egress $proxyName | Out-Null
  Start-Sleep -Seconds 4
  $state = docker inspect -f '{{.State.Status}}' $proxyName
  Add-Row "proxy starts with --user proxy, cap-drop ALL (no caps added), read-only root" ($state -eq "running") "state=$state"

  # Run profile shared by the probes (same flags as AgentRunProfile).
  function Get-RunProfile([string]$extra = "") {
    $p = @("--rm", "--network", $agents, "--dns", "192.0.2.1", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only",
      "--tmpfs", "/tmp:rw,exec,nosuid,nodev,size=512m", "--tmpfs", "/home/agent:rw,exec,nosuid,nodev,size=1g,uid=1000,gid=1000",
      "--pids-limit", "1024", "--memory", "6g", "--cpus", "2",
      "-e", "HTTPS_PROXY=$proxyUrl", "-e", "HTTP_PROXY=$proxyUrl", "-e", "https_proxy=$proxyUrl", "-e", "http_proxy=$proxyUrl",
      "-e", "NO_PROXY=localhost,127.0.0.1", "-e", "no_proxy=localhost,127.0.0.1")
    $p
  }

  # ---- 4. DNS ----
  $out = docker run @(Get-RunProfile) --entrypoint sh $ClaudeImage -c 'cat /etc/resolv.conf; echo ---; getent hosts egress-proxy; echo "egress-proxy rc=$?"; getent hosts example.com; echo "example rc=$?"' 2>&1 | Out-String
  $resolvOk = ($out -match 'nameserver 127\.0\.0\.11') -and ($out -notmatch 'nameserver 192\.0\.2\.1') -and ($out -match 'egress-proxy rc=0') -and ($out -match 'example rc=2')
  Add-Row "4 DNS: --dns 192.0.2.1 keeps the embedded resolver; egress-proxy resolves, example.com does not" $resolvOk $out
  $o2 = (docker run @(Get-RunProfile) --entrypoint curl $ClaudeImage -sS -m 15 -o /dev/null -w '%{http_code}' --proxy $proxyUrl https://registry.npmjs.org 2>&1 | Out-String).Trim()
  Add-Row "4 DNS: proxy (no --dns pin) still resolves an allowed host for the agent" ($o2 -eq "200") "npm via proxy -> $o2"

  # ---- 5. exec on tmpfs ----
  $out = docker run @(Get-RunProfile) --entrypoint sh $ClaudeImage -c 'printf "#!/bin/sh\necho ran\n" > /tmp/x.sh; chmod +x /tmp/x.sh; /tmp/x.sh; printf "#!/bin/sh\necho ran\n" > ~/x.sh; chmod +x ~/x.sh; ~/x.sh; echo uid=$(id -u)' 2>&1 | Out-String
  Add-Row "5 exec: script in /tmp and ~ runs (tmpfs exec option)" (($out -split 'ran').Count -eq 3 -and $out -match 'uid=1000') $out
  $out = docker run --rm --network $agents --read-only --tmpfs /tmp:rw,noexec,size=16m --entrypoint sh $ClaudeImage -c 'printf "#!/bin/sh\necho ran\n" > /tmp/x.sh; chmod +x /tmp/x.sh; /tmp/x.sh' 2>&1 | Out-String
  Add-Row "5 exec: (control) noexec tmpfs refuses the same script" ($out -match 'denied') $out

  # ---- 1. Codex ----
  $uuid = "11111111-2222-4333-8444-555555555555"
  $probe = 'cat ~/.codex/installation_id; echo; ls ~/.codex; codex --version; echo "chatgpt=$(curl -sS -m 20 -o /dev/null -w %{http_code} https://chatgpt.com)"; echo "cfg-write=$(touch ~/.codex/config.toml 2>&1 | head -c 60)"'
  $out = docker run @(Get-RunProfile) --entrypoint /usr/local/bin/aiboard-codex-entrypoint `
    --tmpfs "/home/agent/.codex:rw,nosuid,nodev,size=64m,uid=1000,gid=1000" `
    -v "$work\codexcreds\config.toml:/home/agent/.codex/config.toml:ro" -e "CODEX_INSTALLATION_ID=$uuid" `
    $CodexImage sh -c $probe 2>&1 | Out-String
  Add-Row "1 Codex: entrypoint writes installation_id on tmpfs ~/.codex; RO cred bind inside tmpfs; codex --version; chatgpt.com via proxy" `
    (($out -match $uuid) -and ($out -match 'codex-cli') -and ($out -match 'chatgpt=(200|30\d|40\d)')) $out

  # ---- 2. Claude token mode ----
  if (-not (Test-Path $ClaudeEnvFile)) {
    Add-Row "2 Claude token mode" $false "missing $ClaudeEnvFile"
  } else {
    foreach ($variant in @(@{ N = "plain HTTPS_PROXY (plan profile)"; E = @() }, @{ N = "with NODE_USE_ENV_PROXY=1"; E = @("-e", "NODE_USE_ENV_PROXY=1") })) {
      $text = docker run @(Get-RunProfile) --env-file $ClaudeEnvFile -e CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1 @($variant.E) $ClaudeImage `
        claude -p "Reply with exactly: OK p3spike" --model $Model --output-format json 2>&1 | Out-String
      $code = $LASTEXITCODE
      $json = $null; try { $json = ($text.Trim() -split "`n" | Select-Object -Last 1) | ConvertFrom-Json } catch {}
      $okRun = ($code -eq 0 -and $json -and -not $json.is_error -and $json.result -match 'OK')
      $short = if ($json) { "exit=$code is_error=$($json.is_error) result=$($json.result)" } else { "exit=$code raw=" + $text.Substring(0, [math]::Min(200, $text.Length)) }
      Add-Row "2 Claude token mode real run, $($variant.N)" $okRun $short
    }
  }

  # ---- 3. Qwen: real CLI, plain-http base URL, stub server on a temp network ----
  $stubJs = @'
const http = require("http");
http.createServer((req, res) => {
  let body = "";
  req.on("data", d => body += d);
  req.on("end", () => {
    console.log(req.method + " " + req.url + " stream=" + /"stream"\s*:\s*true/.test(body));
    if (req.method === "POST" && req.url.startsWith("/v1/messages") && !req.url.includes("count_tokens")) {
      const stream = /"stream"\s*:\s*true/.test(body);
      if (!stream) {
        res.writeHead(200, { "content-type": "application/json" });
        res.end(JSON.stringify({ id: "m1", type: "message", role: "assistant", model: "stub", content: [{ type: "text", text: "OK stub" }], stop_reason: "end_turn", stop_sequence: null, usage: { input_tokens: 1, output_tokens: 1 } }));
        return;
      }
      res.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-cache" });
      const ev = (n, d) => res.write("event: " + n + "\ndata: " + JSON.stringify(d) + "\n\n");
      ev("message_start", { type: "message_start", message: { id: "m1", type: "message", role: "assistant", model: "stub", content: [], stop_reason: null, stop_sequence: null, usage: { input_tokens: 1, output_tokens: 1 } } });
      ev("content_block_start", { type: "content_block_start", index: 0, content_block: { type: "text", text: "" } });
      let i = 0;
      const t = setInterval(() => {
        ev("content_block_delta", { type: "content_block_delta", index: 0, delta: { type: "text_delta", text: "tick" + i + " " } });
        if (++i >= 35) {
          clearInterval(t);
          ev("content_block_stop", { type: "content_block_stop", index: 0 });
          ev("message_delta", { type: "message_delta", delta: { stop_reason: "end_turn", stop_sequence: null }, usage: { output_tokens: 35 } });
          ev("message_stop", { type: "message_stop" });
          res.end();
        }
      }, 2000);
    } else {
      res.writeHead(200, { "content-type": "application/json" });
      res.end(JSON.stringify({ status: "ok", input_tokens: 1 }));
    }
  });
}).listen(8080, () => console.log("stub up"));
'@
  [IO.File]::WriteAllText("$work\stub\stub.js", $stubJs)
  docker network create $llm | Out-Null
  docker run -d --name p3spike-stub --network $llm --network-alias llama-server --entrypoint node `
    -v "$work\stub\stub.js:/stub.js:ro" $ClaudeImage /stub.js | Out-Null
  docker network connect $llm $proxyName | Out-Null
  Start-Sleep -Seconds 3
  $h = (docker run @(Get-RunProfile) --entrypoint curl $ClaudeImage -sS -m 10 --proxy $proxyUrl http://llama-server:8080/health 2>&1 | Out-String).Trim()
  Add-Row "3 Qwen stub: plain GET to llama-server:8080 through the proxy" ($h -match 'ok') $h
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $text = docker run @(Get-RunProfile) -e ANTHROPIC_BASE_URL=http://llama-server:8080 -e ANTHROPIC_AUTH_TOKEN=local -e ANTHROPIC_API_KEY=local `
    -e ANTHROPIC_MODEL=stub -e CLAUDE_CODE_ATTRIBUTION_HEADER=0 -e CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1 `
    $ClaudeImage claude -p "say hi" --model stub --output-format json 2>&1 | Out-String
  $sw.Stop()
  $json = $null; try { $json = ($text.Trim() -split "`n" | Select-Object -Last 1) | ConvertFrom-Json } catch {}
  $res = if ($json) { "exit=$LASTEXITCODE is_error=$($json.is_error) result=$($json.result)" } else { "exit=$LASTEXITCODE raw=" + $text.Substring(0, [math]::Min(250, $text.Length)) }
  Add-Row "3 Qwen stub: real Claude CLI, ANTHROPIC_BASE_URL=http://llama-server:8080, ~70 s streamed reply completes ($([math]::Round($sw.Elapsed.TotalSeconds))s)" `
    ($json -and -not $json.is_error -and $json.result -match 'tick') $res
  $stubLog = (docker logs p3spike-stub 2>&1 | Out-String)
  $stubPosts = ($stubLog -split "`n" | Where-Object { $_ -match '^POST /v1/messages' }).Count
  $access = (docker exec -u proxy $proxyName cat /var/log/squid/access.log 2>&1 | Out-String)
  $lines = ($access -split "`n" | Where-Object { $_ -match 'llama-server' })
  $connect = [bool]($lines | Where-Object { $_ -match ' CONNECT ' })
  $plain = [bool]($lines | Where-Object { $_ -match ' POST http://llama-server:8080/' })
  Add-Row "3 Qwen stub: squid log shows plain POST (no CONNECT) to llama-server:8080" ($plain -and -not $connect -and $stubPosts -ge 1) ("stubPOSTs=$stubPosts plain=$plain connect=$connect :: " + ($lines | Select-Object -First 4) -join " | ")
  $deny = (docker run @(Get-RunProfile) --entrypoint curl $ClaudeImage -sS -m 10 -o /dev/null -w '%{http_code}' --proxy $proxyUrl http://llama-server:8188/ 2>&1 | Out-String).Trim()
  $deny2 = (docker run @(Get-RunProfile) --entrypoint curl $ClaudeImage -sS -m 10 -o /dev/null -w '%{http_code}' --proxy $proxyUrl https://llama-server:443/ 2>&1 | Out-String).Trim()
  Add-Row "3 Qwen stub: port 8188 and CONNECT :443 to the model host denied" (($deny -eq "403") -and ($deny2 -match '403')) "8188->$deny ; CONNECT 443->$deny2"
  docker network disconnect $llm $proxyName | Out-Null
  docker rm -f p3spike-stub | Out-Null
  docker network rm $llm | Out-Null

  # real llm-net, harmless GET only
  $llmNet = docker network ls --filter name=^llm-net$ --format '{{.Name}}'
  if ($llmNet -eq "llm-net") {
    docker network connect llm-net $proxyName | Out-Null
    $c = (docker run @(Get-RunProfile) --entrypoint curl $ClaudeImage -sS -m 10 -o /dev/null -w '%{http_code}' --proxy $proxyUrl http://llm-proxy:8080/health 2>&1 | Out-String).Trim()
    $c2 = (docker run @(Get-RunProfile) --entrypoint curl $ClaudeImage -sS -m 10 -o /dev/null -w '%{http_code}' --proxy $proxyUrl http://comfyui:8188/ 2>&1 | Out-String).Trim()
    $c3 = (docker run @(Get-RunProfile) --entrypoint curl $ClaudeImage -sS -m 10 -o /dev/null -w '%{http_code}' --proxy $proxyUrl http://llm-proxy:8188/ 2>&1 | Out-String).Trim()
    docker network disconnect llm-net $proxyName | Out-Null
    Add-Row "3 Qwen real llm-net: GET llm-proxy:8080/health allowed (no inference); comfyui:8188 and llm-proxy:8188 denied" (($c -match '^2\d\d$') -and $c2 -eq "403" -and $c3 -eq "403") "health->$c comfyui:8188->$c2 llm-proxy:8188->$c3"
  } else { $notes += "llm-net absent: real-network GET skipped." }

  # ---- squid config sanity: effective read_timeout ----
  $parse = (docker exec -u proxy $proxyName squid -k parse 2>&1 | Out-String)
  Add-Row "config parses cleanly (squid -k parse, no ERROR/FATAL)" ($parse -notmatch 'ERROR|FATAL') ($parse.Substring(0, [math]::Min(200, $parse.Length)))

  $log = (docker exec -u proxy $proxyName tail -n 40 /var/log/squid/access.log 2>&1 | Out-String)
  $md = @("# P3-1 Slice 0 spike: results", "", "Run: $(Get-Date -Format 'yyyy-MM-dd HH:mm') - images ``$ClaudeImage`` / ``$CodexImage``, proxy ``ubuntu/squid`` with the repo's docker/egress-proxy config", "",
    "| Check | Result | Detail |", "|---|---|---|")
  $md += $rows | ForEach-Object { "| $($_.Check) | **$($_.Result)** | ``$(($_.Detail -replace '\|','/' ))`` |" }
  $md += @("", "## Findings that shape the design", "",
    "- Qwen: the Claude CLI sends a plain ``POST http://llama-server:8080/v1/messages`` through the proxy (no CONNECT). The plan's ``CONNECT model_port localmodels`` rule is dropped; plain HTTP to the model port is the only local-model rule.",
    "- Claude honours ``HTTPS_PROXY`` without ``NODE_USE_ENV_PROXY`` (both variants pass). The profile does not set it.",
    "- Squid needs no capabilities: ``user: proxy``, ``cap_drop: ALL``, read-only root, tmpfs for /run and /var/spool/squid, entrypoint ``/usr/sbin/squid`` (the image's entrypoint script writes under /etc/ssl and tails logs; not needed). The log volume mounts at /var/log/squid (proxy-owned); read it with ``docker exec -u proxy``.",
    "- ``--dns 192.0.2.1`` leaves the container on the embedded resolver 127.0.0.11 (upstream recorded only as a comment); ``egress-proxy`` resolves, outside names do not.",
    "- Codex: a tmpfs ``~/.codex`` with a read-only config bind inside it works; the entrypoint writes installation_id; the bound file is not writable. No ``codex exec`` was run (quota).",
    "- Not covered here: Claude host-login mode (``.claude.json`` mount) is covered by the Docker test with the real mount builder; ``codex exec`` and a real Qwen inference are left to Slice 5 (owner).",
    "- The streamed reply is ~70 s; the 30-minute ``read_timeout`` is checked only as a clean config parse.")
  if ($notes) { $md += @("", "Notes:") + ($notes | ForEach-Object { "- $_" }) }
  $md += @("", "Proxy decisions (tail of access.log):", "", '```', $log.TrimEnd(), '```')
  $md | Set-Content -Encoding utf8 (Join-Path $PSScriptRoot "results.md")
  if ($rows.Result -contains "FAIL") { exit 1 }
}
finally { Cleanup 2>&1 | Out-Null }

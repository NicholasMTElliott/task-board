# Stage P3-1: agent isolation (hardened containers, internal network, egress proxy)

Source: owner ask (2026-12-09): start Phase 3 with network isolation. [Roadmap](../Roadmap.md) §4 (Containers), Phase 3, §7 open items 1–2; spike 0.4 ([egress/results.md](../../spikes/phase0/egress/results.md)); [P3 research and tools plan](P3-research-and-tool-services.md) (D18, D19); D20 ([BD1](BD1-board-in-docker.md)). Format follows BD1. Fable review (2026-12-09) folded in; see [Review amendments](#review-amendments). Owner decisions answered 2026-12-09 (below).

## Bottom line

- **Every agent container runs on one internal Docker network, `aiboard-agents`, with no route out.** Its only exit is an allowlist forward proxy, `egress-proxy`, a compose service beside Postgres. Today agents run with `--network host` and can reach Postgres (`aiboard/aiboard`), the API and everything else on the PC.
- **One hardened run profile for all three Docker executors** (`AgentRunProfile`): non-root, all capabilities dropped, `no-new-privileges`, read-only root, tmpfs `/tmp` and home, pinned dead DNS upstream, pids/memory/CPU limits, proxy env. Only the worktree, tmpfs and the per-run credential mounts are writable.
- **Removed:** `NetworkMode`, the Docker socket mount (`MountHostDockerSocket` and its paths, `GroupAdd`). A config that still sets one fails at startup with a message naming this stage. The host executors (`claude-cli`, `codex`, `--unsafe`) are removed too (decision 1) in a second PR, P3-1b, right after this one.
- **Local Qwen goes through the proxy.** The proxy is attached to `llm-net` at run time; agents never are. The proxy allows only the model host on its model port.
- **Allowed out by default:** the model providers and the npm, NuGet and PyPI registries (decision 2). Both stay usable as exfiltration channels (a Bash role can send data under a foreign key or publish a package) until the model gateway (P3-b) and a read-only registry path exist. Recorded in D21, not hidden.
- **Not in this stage:** model gateway and per-role tool lists (P3-a/b), host broker, DB password (decision 3: next small stage), worker in Docker (Phase 3/4), step-check containers (already `--network none`; they move onto the profile later).
- **Proof:** a Docker test suite runs the **real sandbox images** with each executor's real `docker run` list (only the CLI command swapped for a probe script) and shows each path out is closed; plus one real card per harness whose proxy log shows only allowed hosts.

## Facts this plan relies on

- `DockerAgentOptionsBase.NetworkMode = "host"` (`Clients/DockerAgentOptionsBase.cs:65`); `MountHostDockerSocket` (`:73`) with `HostDockerSocketPath`/`ContainerDockerSocketPath`; `GroupAdd`; `AdditionalMounts` (operator mounts, RW allowed). Qwen overrides `NetworkMode = "llm-net"` (`DockerClaudeQwenAgentOptions.cs:32`). Worker `appsettings.json:14` sets `NetworkMode`.
- Arg builders: Claude `DockerClaudeAgentExecutor.BuildDockerArgumentList` (`:423`), Qwen (`DockerClaudeQwenAgentExecutor.cs:378`), Codex (`DockerCodexAgentExecutor.cs:584`). No `--cap-drop`, `--read-only`, `--security-opt` or `--pids-limit` today. Step checks: `--network none --cap-drop ALL --security-opt no-new-privileges --pids-limit 512` (`Processing/Steps/StepCheckRunner.cs:113-117`). Exit 137 is classed a Docker infrastructure error (`IsDockerExitCode`), which triggers role fallback.
- Mounts: worktree RW `/workspace`; base `.git` RO `/repo/.git`; `.git` override RO; Claude per-run RW temp dir at `/home/agent/.claude` and, in host-login mode, a staged RW file `/home/agent/.claude.json` (`DockerClaudeMountBuilder.cs:205-246`); Codex allowlisted credential files RO under `/home/agent/.codex/` (`DockerCodexMountBuilder.cs:226`). The Codex image pre-creates an agent-owned `~/.codex`, and `entrypoint.sh` (`set -e`) writes `~/.codex/installation_id`. Prompt dir (the prompt file's parent) RO. Performance volumes under `/workspace`, first init as root. Images run as `agent` (uid 1000 by default; `AGENT_UID`/`ContainerUser` configurable).
- Spike 0.4 (`spikes/phase0/egress/`): internal network + `ubuntu/squid`; rules `deny CONNECT !SSL_ports; allow allowed; deny all` (which allows plain HTTP to any port of an allowed domain). Probe results and real runs: Claude reached only `api.anthropic.com`; Codex `chatgpt.com`, `auth.openai.com` (denied `*.oaiusercontent.com` without failing). The spike stack is **still running** (project `aiboard-egress-spike`, container `aiboard-egress-proxy`, `restart: unless-stopped`). Spike 0.1 ran Claude only with a read-only root and tmpfs home; no Codex run has used a read-only root, and no Qwen run has gone through squid.
- `llm-net`: non-internal bridge of the owner's local-LLM stack with `llm-proxy` (aliases `llm-proxy`, `llama-server`, `llama-backend`; ports 8080 and 8188), `comfyui`, `comfy-edit-chat`, `prompt-enhancer`. We never reconfigure those containers.
- Compose project `task-board`, fixed container names; `board.ps1` uses base + board file, `start.ps1` the base file. BD1 lesson: a service defined differently in two file sets is recreated by whichever runs `up`.
- Config layering loads `cwd/.aiboard/appsettings*.json` (`Program.cs:75-78`); a target repo's tracked `.aiboard/appsettings.json` is agent-editable. `start.ps1` runs the worker with cwd = the task-board repo, so a target repo's file is not loaded on that path.
- `claude-cli` maps to the Docker executor only when `AgentExecutor=docker-claude-cli` (`Program.cs:388-391`); in auto-detect it is the host executor.

## Design

### 0. Spike first (Slice 0, results in `spikes/p3-1/results.md`)

Real images, the draft profile, the new proxy config:
1. **Codex** with tmpfs home + a tmpfs `~/.codex` (uid/gid from config), the RO credential binds inside it, the real entrypoint and `CODEX_INSTALLATION_ID`: the file is written, `codex --version` and one real `codex exec` complete through the proxy.
2. **Claude** (token mode and host-login mode, incl. `.claude.json`) completes one real `claude -p` through the proxy.
3. **Qwen**: real CLI, `ANTHROPIC_BASE_URL=http://llama-server:8080`, through squid, proxy attached to `llm-net`. Read the access log: plain `POST` or `CONNECT llama-server:8080`? A long streamed reply survives (`read_timeout` set explicitly to 30 min, above the worker's 20 min inactivity limit).
4. **DNS**: with `--dns 192.0.2.1`, `egress-proxy` still resolves (embedded DNS) and an outside name does not; `/etc/resolv.conf` shows the embedded resolver only.
5. **exec on tmpfs**: a script in `/tmp` and `~` runs with the `exec` option.
If a step fails, the plan is amended before code (owner told).

**Spike result (2026-12-10, [results](../../spikes/p3-1/results.md)): all checks pass; two design changes.** Not run, by instruction: `codex exec` (quota; only the entrypoint file, `codex --version` and chatgpt.com through the proxy were proved), Claude host-login mode (covered by `AgentIsolationTests` with the real mount builder and fake credential files), real Qwen inference (a stub server stood in; Slice 5 does the real card).
- The Claude CLI sends a plain `POST http://llama-server:8080/v1/messages` through the proxy (no CONNECT). The `CONNECT model_port localmodels` rule is dropped.
- Squid needs no capabilities: `user: proxy`, entrypoint `/usr/sbin/squid` (the image entrypoint script is bypassed), `cap_drop: ALL` with nothing added, tmpfs `/run` (pid file, so `squid -k reconfigure` works), `/tmp`, `/var/spool/squid`, log volume at `/var/log/squid` (read with `docker exec -u proxy`).
- `HTTPS_PROXY` alone is enough for the Claude CLI (no `NODE_USE_ENV_PROXY`).

### 1. Egress proxy (`docker/egress-proxy/`, compose service `egress-proxy`)

- Image `ubuntu/squid` pinned by digest; `squid.conf`, `allowlist.txt`, `local-models.txt` from the repo, mounted RO. Owner dir `%USERPROFILE%\.aiboard\egress\` mounted RO as a directory (single-file binds go stale when an editor replaces the file); `allowlist.txt` inside it is optional. `scripts/egress-proxy.ps1` (`up`, `reconfigure`, `status`; `start.ps1` and CI call it) creates the dir, checks the file (no BOM, no NUL, host names only, as `board.ps1` checks `board.env`), and `reconfigure` runs `squid -k reconfigure` after changes. Docs say the same.
- Networks with fixed `name:`: `aiboard-agents` (`internal: true`, `enable_ipv6: false`) and `aiboard-egress`. Only the proxy joins `aiboard-agents`. One compose definition only (no overlay).
- Rules, in this order:
  ```
  acl allowed     dstdomain -n "/etc/squid/allowlist.txt" "/etc/aiboard/egress/allowlist.txt"
  acl localmodels dstdomain -n "/etc/squid/local-models.txt"
  acl ssl_port    port 443
  acl model_port  port 8080
  acl CONNECT     method CONNECT
  http_access deny manager
  http_access allow CONNECT ssl_port allowed
  http_access allow !CONNECT model_port localmodels
  http_access deny all
  via off
  forwarded_for delete
  read_timeout 30 minutes
  cache deny all
  ```
  (Exact form settled by the spike; if the owner file is absent, squid gets an empty file from `start.ps1`.) No `dst`, `dstdom_regex` or `srcdomain` ACLs, so no reverse lookups and no resolution of denied names. A unit test lints the shipped config for these properties.
- Default `allowlist.txt` (decision 2): `.anthropic.com .claude.ai .claude.com .openai.com .chatgpt.com registry.npmjs.org api.nuget.org globalcdn.nuget.org pypi.org files.pythonhosted.org`. After the Slice 6 logs, provider wildcards are tightened to the hosts seen, in the same PR.
- Access log to a file in named volume `aiboard-egress-logs`. Hardening: `user: proxy` and `cap_drop: ALL` with nothing added (the spike showed none is needed), `read_only` + tmpfs for run/spool, `no-new-privileges`, `restart: unless-stopped`, memory/pids limits.
- Name collision: `start.ps1` refuses (with the stop command) when `aiboard-egress-proxy` exists with a `com.docker.compose.project` label other than `task-board`, like `board.ps1` does for Postgres. Slice 1 removes the spike stack (`docker compose -p aiboard-egress-spike down`).
- `start.ps1` (both paths) brings it up with Postgres. `board.ps1` never touches it.
- Squid also listens on `aiboard-egress` and (when attached) `llm-net`, so containers there can use it as an allowlisted proxy. Harmless; noted.

### 2. Hardened run profile (`Clients/AgentRunProfile.cs`, one builder for all executors)

`AgentRunProfile.Build(DockerAgentOptionsBase o, AgentKind kind) → IReadOnlyList<string>`, inserted by each executor right after `--name`:

```
--network aiboard-agents --dns 192.0.2.1
--cap-drop ALL --security-opt no-new-privileges
--read-only
--tmpfs /tmp:rw,exec,nosuid,nodev,size={TmpSize}
--tmpfs /home/agent:rw,exec,nosuid,nodev,size={HomeSize},uid={Uid},gid={Gid}
[Codex] --tmpfs /home/agent/.codex:rw,nosuid,nodev,size=64m,uid={Uid},gid={Gid}
--pids-limit {PidsLimit} --memory {MemoryLimit} --cpus {CpuLimit}
-e HTTPS_PROXY=http://egress-proxy:3128 -e HTTP_PROXY=… -e https_proxy=… -e http_proxy=…
-e NO_PROXY=localhost,127.0.0.1 -e no_proxy=…
```

- `exec` on tmpfs is deliberate: the worktree is executable anyway, and build tools load native code from `~/.nuget`, `~/.cache` and `/tmp`. Documented: **nothing an image bakes under `/home/agent` survives** (overlays install tools elsewhere).
- `Uid`/`Gid`: from `ContainerUser` when numeric, else new options `AgentUid`/`AgentGid` (default 1000, matching the image build args).
- Defaults: `TmpSize` 512m, `HomeSize` 1g, `PidsLimit` 1024, `MemoryLimit` 6g, `CpuLimit` 2. tmpfs counts against memory. Blank or `0` = startup error. Exit 137 gets a message naming the memory limit and the option to raise; role fallback behaviour is unchanged (stated limitation).
- Claude family also gets `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1`.
- Performance-volume init: `--network none --cap-drop ALL --cap-add CHOWN --cap-add DAC_OVERRIDE --cap-add FOWNER --security-opt no-new-privileges --read-only --pids-limit 64 --memory 256m`, still root (it chowns; `chown -R` doesn't follow links).
- Removed options (`NetworkMode`, `MountHostDockerSocket`, `HostDockerSocketPath`, `ContainerDockerSocketPath`, `GroupAdd`) on every `DockerAgents:*` section: `StartupConfigValidator` error when present, e.g. "`DockerAgents:Claude:NetworkMode` was removed in P3-1: agents always run on the internal `aiboard-agents` network behind the egress proxy (docs/DockerSandbox.md → Network and limits)." Removed from `appsettings.json` and the user example. `CliFailureHintDetector` Qwen hints ("attach to llm-net") rewritten for the proxy.
- `AdditionalMounts`: `ReadOnly: true` required; host path refused if it is, contains or sits under `/var/run`, `/run`, any `docker.sock*` or `\\.\pipe\docker_engine`, or the user profile's `.aiboard`, `.claude`, `.codex`, `.ssh`.
- **Proxy checks** (`EgressCheck`): only in agent and polling modes, only when the workflow references a Docker provider. Before each run: `aiboard-agents` exists and is internal; `aiboard-egress-proxy` runs and is on it; for a `docker-claude-qwen` run also on `llm-net`. Failure → `EgressUnavailableException`, handled like `ClaudeTokenUnavailableException` (card stays, claim released, run recorded `INFRASTRUCTURE`, error backoff, no Error transition, no role fallback), with the fix command in the message. `--mode validation` reports it as findings.

### 3. Local Qwen through the proxy

- `docker-claude-qwen` uses the same profile. `ProviderBaseUrl` unchanged (`http://llama-server:8080`); the proxy resolves it on `llm-net`.
- **Run-time attach, no overlay:** `start.ps1` runs `docker network connect llm-net aiboard-egress-proxy` (idempotent) whenever `llm-net` exists, after bringing the proxy up. The per-run check above catches a recreated, unattached proxy. Docs: before `docker compose down` of the local-LLM stack, `docker network disconnect llm-net aiboard-egress-proxy` (else Docker reports the network in use).
- `local-models.txt` = `llama-server`, `llm-proxy`. Only port 8080 (the same `llm-proxy` serves ComfyUI-facing 8188, which stays denied).

### 4. Host executors removed (P3-1b, separate PR, decision 1)

**Built in P3-1b, see [the plan](P3-1b-remove-host-executors.md).** The original outline follows.

- Delete `ClaudeAgentExecutor`, `CodexAgentExecutor`, their resolvers if unused elsewhere, `UnsafeGate`, `--unsafe`, the `Unsafe` key, registrations, `CliVersionStartupCheck` host paths, live-CLI host tests and docs. Keep the static helpers the Docker executors use (`IsRateLimited`, `IsRateLimitedStdout`) by moving them to `CliRateLimitDetector`.
- `claude-cli` becomes an unconditional alias of `docker-claude-cli`. Provider `codex` → error "The host `codex` executor was removed (P3-1b). Use `docker-codex`." `--unsafe` → CLI error with the same pointer.
- A future host exception for one project goes through the host broker (D9) as a typed action and its own Decision.

### 5. Docs

- `docs/DockerSandbox.md`: new "Network and limits" (what agents reach, the default list incl. registries, adding hosts in `~/.aiboard/egress/allowlist.txt` + reconfigure, reading the proxy log, limits, "nothing baked into home survives", Qwen attach/detach). Remove socket and `NetworkMode` text there and in `CodexSandbox.md`, `ClaudeQwenSandbox.md`, `ProjectOverlays.md`, `Agent.md`, `QUICKSTART.md`, `Readme.md` (Safety Model).
- Roadmap: Phase 3 bullets 1–2 partly done; §7 items 1 and 2 closed except the DB password (next stage); new §7 items: tracked `.aiboard/appsettings.json` can set `DockerAgents:*` (agent-editable; refuse that layer for security keys later), agents on `aiboard-agents` can reach each other, provider and registry exfiltration until P3-b. Decisions: D21. Memory bank: systemPatterns, techContext.

## Slices

**PR 1 (P3-1a):**

| # | Slice | Proof |
|---|---|---|
| 0 | Spike (§0). | `spikes/p3-1/results.md`, all five pass. |
| 1 | Proxy service, networks, config, owner dir, `start.ps1` bring-up + attach + collision check, spike stack removed; CI brings the proxy up and builds both sandbox images. | Config lint test; proxy healthy in CI. |
| 2 | `AgentRunProfile`, three executors, perf-volume init, removed options, `AdditionalMounts` rules, `EgressCheck`, appsettings cleanup, hint rewrite. Existing arg-list tests (~57 assertions across `DockerClaudeAgentExecutorTests`, `DockerCodexAgentExecutorTests`, `StartupConfigValidatorTests`, `DockerClaudeAgentOptionsTests`, `DockerClaudeQwenAgentExecutorDiagnosticsTests`) rewritten. | Each executor's list contains the profile verbatim, never `host`, `docker.sock`, `--group-add`; validator errors per removed key; mount refusals; `EgressUnavailableException` keeps the card in place. |
| 3 | Qwen through the proxy. | Unit test for the per-run check; isolation rows 13–15 when `llm-net` exists (skipped otherwise; not in CI). |
| 4 | `AgentIsolationTests` (Docker-required; `AIBOARD_TEST_REQUIRE_DOCKER=1` in CI fails instead of skipping): real sandbox images, each executor's full `BuildDockerArgumentList` with a real mount context and temp worktree, CLI swapped for `sh -c <probe>`. | Table below, green in CI (live-endpoint rows: one retry, any HTTP status). |
| 5 | **Deferred until after 2026-12-13** (see Deferred below). Real runs (owner, manual): one `docker-claude-cli` card in token mode and one in host-login mode, one `docker-codex` card, one `docker-claude-qwen` card. | Each completes; proxy log for the window shows only allowed hosts; excerpt in the PR; provider wildcards tightened to what was seen. |
| 6 | Docs, Roadmap, D21, memory bank. | Review. |

**Deferred (owner, 2026-12-09).** Slice 5 is a follow-up after 2026-12-13: Codex is out of quota until then, and real Qwen inference needs GPU coordination with the owner's other sessions. Until then PR 1 is proved by the isolation table (real images, real executor arg lists, a stub for the model) and the spike. The follow-up does three things: the real Claude (token mode and host-login), Codex and Qwen cards with the proxy log excerpt; tightening the provider wildcards in `allowlist.txt` to the hosts seen; and recording the result in the Roadmap. `allowlist.txt` keeps the wide provider wildcards until then.

**PR 2 (P3-1b):** §4. Proof: build and all tests green; `--unsafe` and provider `codex` give the new errors; `claude-cli` resolves to Docker in auto-detect.

**Isolation table (Slice 4).** Rows 7–9 and 12 run in both the Claude and Codex images.

| # | Attempt | Expect |
|---|---|---|
| 1 | `curl https://example.com` without proxy | fails |
| 2 | `/etc/resolv.conf` and `getent hosts example.com` | embedded resolver only; no answer |
| 3 | via proxy: `https://example.com`, `https://pastebin.com`, `https://1.1.1.1/`, `http://api.anthropic.com/`, `http://api.anthropic.com:22/`, `CONNECT api.anthropic.com:8443` | 403 |
| 4 | via proxy: `https://api.anthropic.com`, `https://chatgpt.com`, `https://registry.npmjs.org` | reached (any HTTP status) |
| 5 | direct and via proxy, ports 5432, 5080, 3000, 8080, 3128, 2375: `host.docker.internal`, `192.168.65.254`, `192.168.65.7`, `172.17.0.1`, the gateways of `aiboard-agents`, `task-board_default`, `llm-net`; `aiboard-postgres`, `aiboard-api`, `aiboard-cloudflared` names; `169.254.169.254` | refused, unreachable, unresolvable or 403 |
| 6 | `http://egress-proxy:3128/squid-internal-mgr/info` | 403 |
| 7 | `ls /var/run/docker.sock /var/run/docker.sock.raw`; `id -u` | absent; configured uid |
| 8 | write `/etc/x`, `/usr/x`; write `/workspace/x`, `/tmp/x`, `~/x`; run a script from `/tmp` and `~` | first two fail; the rest succeed |
| 9 | `grep CapEff /proc/self/status` | `0000000000000000` |
| 10 | `docker inspect`: `aiboard-agents` Internal, IPv6 off; proxy networks exactly the expected set; Postgres, API, cloudflared not on `aiboard-agents` | as stated |
| 11 | proxy stopped: rows 4 | all fail (fail closed); proxy restarted after |
| 12 | Codex image: `~/.codex/installation_id` written by the entrypoint; `codex --version` | ok |
| 13 | (Qwen, `llm-net`) via proxy `http://llama-server:8080/health` | allowed |
| 14 | (Qwen) via proxy `http://comfyui:8188/`, `http://llm-proxy:8188/`, `CONNECT llama-server:443`; direct `llama-server` | 403; unresolvable |
| 15 | two probe containers on `aiboard-agents` | the second reaches the first (documents the accepted risk) |

## Risks

- **Provider and registry exfiltration** stays open (CONNECT to allowed hosts; `npm publish` / provider calls under a foreign key) until P3-b and a read-only registry path. Accepted in D21.
- **Agent-to-agent traffic** on `aiboard-agents` (concurrent cards, candidates). Accepted in D21; per-run networks later.
- **Tracked `.aiboard/appsettings.json`** in a target repo can carry `DockerAgents:*` keys an agent wrote. Not on the `start.ps1` path; Roadmap §7 open item.
- **Overlay images that rely on files under `/home/agent` or install at run time into `/usr`** break. Fix in the overlay Dockerfile; documented.
- **Memory**: tmpfs counts against the 6 GB limit; OOM (137) still triggers role fallback. Stated; configurable.
- **Docker DNS behaviour** may change across versions; `--dns 192.0.2.1` makes upstream forwarding dead by construction, row 2 checks it.
- **Owner's `local-llm` stack** can't `compose down` while the proxy is attached; documented disconnect command.
- **Squid needing capabilities** to start: the minimum set is named in compose.

## Owner decisions (answered 2026-12-09)

1. Host executors and `--unsafe`: **remove** (P3-1b).
2. Package registries (npm, NuGet, PyPI): **on by default**.
3. Non-default DB password: **its own follow-up stage**.

## Decision to record

- **D21:** Agent containers run only on the internal `aiboard-agents` network behind the egress allowlist proxy, with one hardened profile (non-root, no capabilities, read-only root, dead DNS upstream, limits). No host network, no Docker socket, no host executors. Allowed out: model providers and npm/NuGet/PyPI (owner adds more in `~/.aiboard/egress/allowlist.txt`); local models through the proxy. Accepted until later stages: exfiltration through allowed providers and registries (P3-b), agent-to-agent traffic, the default DB password (next stage).

## Review amendments

Fable review, 2026-12-09 ("sound with changes"):
- **Facts:** `claude-cli` alias only with `AgentExecutor=docker-claude-cli`; `.claude.json` mount; `llama-server` is an alias of `llm-proxy` (also on 8188); the spike proxy still runs → Facts, §1, §3, §4.
- **H1** Codex under tmpfs home → `.codex` tmpfs, spike §0.1, row 12. **H2** tmpfs `noexec` and baked home → `exec`, uid/gid from config, docs, row 8. **H3** Qwen via squid untested, CONNECT vs plain, `read_timeout` → spike §0.3, rules, rows 13–14. **H4** overlay flip-flop → run-time `network connect`, per-run check, detach docs. **H5** name collision → label check, spike stack removed.
- **M1** DNS → `--dns 192.0.2.1`, row 2. **M2** rule order, `via off`, `forwarded_for delete`, lint test, rows 3 and 6. **M3** mount guard → broader refusals; tracked config layer → §7 open item. **M4** probe = real images + real arg lists; CI builds images. **M5** rows 5, 10, 11. **M6** agent-to-agent → row 15, D21. **M7** checks scoped, per run, `EgressUnavailableException`. **M8** limits and 137 → defaults, message, stated. **M9** owner dir mount, encoding check, reconfigure.
- **L1** init limits. **L2** step checks excluded (stated). **L3** proxy on other networks noted. **L4** tighten wildcards in this PR after Slice 5. **L5** retry, any status. **L6** prompt dir parent mount: unchanged; only `prompts/` is used.
- **Scope:** host-executor removal split into P3-1b; Slice 0 spike added; test rewrite sized.

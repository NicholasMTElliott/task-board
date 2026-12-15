# Docker Sandbox How-To

The Docker sandbox runs each agent invocation inside an isolated container (`aiboard-agent-sandbox` image) instead of invoking the host's Claude CLI directly. This gives you filesystem, network, and resource isolation for agent-generated code.

It is **off by default**. Follow this guide to enable and verify it.

---

## 1. Prerequisites

| Requirement | Check |
|---|---|
| Docker daemon running | `docker info` |
| Claude CLI credentials on host | `~/.claude` exists (auto-mounted into the container) |
| Built `.NET` worker | `dotnet build` succeeds |

---

## 2. Build the sandbox image

One-time (and whenever `docker/agent-sandbox/Dockerfile` changes):

```powershell
.\scripts\build-sandbox.ps1
```

Or via compose:

```powershell
docker compose --profile build up agent-sandbox
```

Verify:

```powershell
docker images aiboard-agent-sandbox
```

You should see `aiboard-agent-sandbox:latest`.

---

## 3. Enable the Docker executor

Set `AgentExecutor=docker-claude-cli` in your environment (or `.env.local`):

```powershell
$env:AgentExecutor = "docker-claude-cli"
```

Any of `docker-claude-cli`, `docker-codex` and `docker-claude-qwen` turns on Docker mode. In Docker mode the worker probes the Docker daemon (`PrerequisiteValidator.IsDockerAvailableAsync`) and registers all three Docker executors. `claude-cli` is an alias of `docker-claude-cli`, so roles that name `claude-cli` (the default for a role with no provider) run in Docker without any edit to the workflow. If the daemon is unreachable, startup fails fast with a message naming the mode. There is no mode that runs an agent CLI on the host: the host executors and `--unsafe` were removed (P3-1b).

### Optional tuning (`appsettings.json`, `DockerAgents:Claude` section)

The configuration section was renamed from `Docker` to `DockerAgents:Claude` to make room for future Docker-wrapped executors. The legacy `Docker` section is still honoured, but startup logs a deprecation warning whenever it is populated — migrate to the new section to silence it.

Example (in `appsettings.user.json`):

```json
{
  "AgentExecutor": "docker-claude-cli",
  "DockerAgents": {
    "Claude": {
      "ImageName": "aiboard-agent-sandbox:latest",
      "ReuseContainer": true,
      "MemoryLimit": "6g",
      "TimeoutSeconds": 7200,
      "InactivityTimeoutSeconds": 1200,
      "MaxBudgetUsd": 10.00,
      "PerformanceVolumes": []
    }
  }
}
```

| Key | Default | Purpose |
|---|---|---|
| `ImageName` | `aiboard-agent-sandbox:latest` | Image to run |
| `ReuseContainer` | `true` | Session reuse across steps (one container per run). Set `false` for per-step `docker run`. |
| `MemoryLimit` | `6g` | `docker run --memory`. The `/tmp` and home tmpfs count against it. Blank or `0` is a startup error. See [Network and limits](#network-and-limits). |
| `CpuLimit` | `2` | `docker run --cpus`. Blank or `0` is a startup error. |
| `PidsLimit` | `1024` | `docker run --pids-limit`. |
| `TmpSize` / `HomeSize` | `512m` / `1g` | Size of the writable tmpfs at `/tmp` and `/home/agent`. |
| `AgentUid` / `AgentGid` | `1000` / `1000` | Owner of the tmpfs home. Must match the image's `AGENT_UID`/`AGENT_GID` build args. A numeric `ContainerUser` (`1001:1001`) wins. |
| `ContainerUser` | *(unset)* | Forwarded to `docker run --user` when set. e.g. `1000:1000`. Never root. |
| `PromptMountPoint` | `/mnt/aiboard/prompts` | Read-only mount for system-prompt files. |
| `TimeoutSeconds` | `7200` | Hard wall-clock cap |
| `InactivityTimeoutSeconds` | `1200` | Stuck detector; kills the process when no stdout/stderr has appeared for N seconds. Set null to disable. |
| `MaxBudgetUsd` | `10.00` | Per-invocation Claude CLI budget |
| `AdditionalMounts` | `{}` | Extra mounts, each with `HostPath`, `ContainerPath` and `"ReadOnly": true` (required). The host path must be absolute (no named volumes) with no `..` segment. Refused: a path that is, contains or sits under `/var/run`, `/run`, `/var/lib/docker`, any `docker.sock*`, the Docker named pipe, or your profile's `.aiboard`, `.claude`, `.codex`, `.ssh`. The check folds `/c/`, `/mnt/c/`, `/host_mnt/c/`, `\\?\C:\` to `C:/`, ignores case, strips trailing dots and spaces per segment and follows symlinks and junctions that exist. |
| `PerformanceVolumes` | `[]` | Workspace-relative dependency/cache directories to shadow with Docker named volumes. Use for reproducible hot paths such as `node_modules`, `.pnpm-store`, `.gradle`, `target`, or `.godot/imported`. Do not use for source or generated artifacts that must be committed. |
| `PerformanceVolumeOwner` | `agent:agent` | Owner applied the first time a performance volume is initialized. Set to the image's non-root user/group, or empty to skip ownership initialization. |

Performance volumes are opt-in. Each configured path becomes a named Docker volume mounted at `/workspace/{path}` after the worktree bind mount, so it shadows the slower host-backed path. Volume names are deterministic per worktree and path; repeated Design/Implementation/Review/Test passes on the same worktree reuse the warm cache, while different worktrees get distinct volumes. The worker creates each volume with label `aiboard-perf=1` before launching the agent.

Example for Node/Vitest projects on Docker Desktop Windows:

```json
"PerformanceVolumes": ["node_modules", ".pnpm-store"]
```

The options `NetworkMode`, `MountHostDockerSocket`, `HostDockerSocketPath`, `ContainerDockerSocketPath` and `GroupAdd` no longer exist. A config that still sets one fails at startup with a message naming this change. So do `TokenFile`, `CredentialPath` and `CredentialMountPoint` on `DockerAgents:Claude`: Claude containers get a signed run token for the [model gateway](#model-gateway) and never a login (P3-b, D24). Agents never get the host network or the Docker socket. Do not run agent CLIs as `root`: Claude CLI rejects bypass-permissions mode under root/sudo, and Codex credential lookup can drift to `/root`.

---

## Network and limits

Every agent container (`docker-claude-cli`, `docker-codex`, `docker-claude-qwen`) runs with one hardened profile. Why: an agent runs code from a model. Before this change, containers shared the host network, so a prompt-injected agent could reach your Postgres, the board API and anything else listening on the PC. Now the only way out is an allowlist proxy.

Agents also never see the database password. The worker passes no environment to `docker run`. The password file (`~/.aiboard/db-password`, or wherever `AIBOARD_DB_PASSWORD_FILE` points) is never mounted: the `AdditionalMounts` guard refuses `~/.aiboard`, and it also refuses the folder of a password file kept elsewhere. The worker registers the password with its secret redactor, so the secret tripwire catches it if it ever shows up in agent output or a commit.

### What an agent can reach

```
agent container  ->  its own slot network (aiboard-slot-NN, internal, no route out)  ->  egress-proxy  ->  allowed hosts only
                                                                                     ->  model-gw  ->  api.anthropic.com   (Claude only, see "Model gateway")
                                                                                     ->  tool-gw   ->  web tools           (only for steps with tools)
```

- **Slot networks.** `docker-compose.yml` declares 16 internal networks, `aiboard-slot-01` to `aiboard-slot-16`, each its own /28 of `10.213.0.0/24` (no route out, no IPv6). Every agent container runs alone on one of them, so two agents never share a network and cannot reach each other: not by address, not by container name, not by short id. The proxy, the model gateway and the tool gateway are attached to all sixteen under their service names (`egress-proxy`, `model-gw`, `tool-gw`), so an agent still finds them whichever slot it gets. Why a fixed pool and not a network per run: the host's Docker address pool is nearly used up, and creating networks at run time needs rights the worker should not have over the live services. Docker's embedded DNS answers container names; any other name has nowhere to be forwarded (the container is started with `--dns 192.0.2.1`, an address nothing answers).
- **How a run gets its slot.** Before `docker run` the worker takes a lock file for a free slot (`%LOCALAPPDATA%\aiboard\net-slots\NN.lock`, held until the container is gone; the operating system frees it if the worker dies, and it works for several workers on one PC). Under the lock it checks the slot is internal, without IPv6, and holds nothing but the three services. A leftover agent container of this project (a crashed worker) is removed; a container that is not this project's makes the slot unusable. When all sixteen are busy the run waits (`DockerAgents:SlotWaitSeconds`, default 600 s) and then the card stays in its column and runs again later, like a rate limit. The worker never creates, connects or removes a network; `egress-proxy.ps1 up` creates the slots through compose.
- **`aiboard-agents`** stays as the services' home network and as the anchor of the checks; no agent container joins it any more.
- **`egress-proxy`** is a Squid proxy (compose service `egress-proxy`, container `aiboard-egress-proxy`) beside Postgres. Agents get `HTTPS_PROXY`/`HTTP_PROXY` pointing at it. Its rules are in `docker/egress-proxy/squid.conf`: HTTPS (port 443 only) to hosts on the allowlist; plain HTTP to the local model hosts (`llama-server`, `llm-proxy`) on port 8080 for `POST /v1/messages` only; everything else denied. The local-model rule is that narrow because the owner's `llm-proxy` also serves GPU claim and release (they stop and start containers), logs and a prompt API, and an agent must not reach those. A consequence: `POST /v1/messages/count_tokens` is refused for local Qwen too. The spike showed the CLI calls only `/v1/messages`; if a CLI version starts calling `count_tokens`, widen the rule in `squid.conf` on purpose. It does not cache and sends no forwarding headers.
- **Default allowlist** (`docker/egress-proxy/allowlist.txt`): `.openai.com`, `.chatgpt.com` (Codex) and the package registries (`registry.npmjs.org`, `api.nuget.org`, `globalcdn.nuget.org`, `pypi.org`, `files.pythonhosted.org`) so agents can install dependencies. **Anthropic is not on it**: since P3-b Claude reaches Anthropic only through the [model gateway](#model-gateway). The proxy has a policy version (`docker/egress-proxy/policy-version`). The proxy records the version squid actually loaded in a file inside its container (`/run/aiboard-policy-applied`, written at start and by the script after each reload; the bind-mounted file can change under a running squid, so it is not trusted). The worker refuses to start a container when that version differs from the one it expects, and `up` recreates a proxy that differs or reports none.
- **Not reachable:** the host (`host.docker.internal`, gateways), Postgres, the board API, the Cloudflare tunnel, other stacks, cloud metadata addresses, Anthropic (except through the gateway), and **other agent containers** (closed in P3-6: each agent has its own slot network). The proxy is on every slot, so its rules also refuse to relay to another agent's address: a `POST http://<other agent>/v1/messages` or `CONNECT <other agent>:443` through it gets a 403 (checked by `AgentIsolationSlotTests`).

Accepted for now, recorded as D21 and D24 in [Decisions](Decisions.md): **every** agent container, Claude included, can still CONNECT to `.openai.com`/`.chatgpt.com` and to the three package registries. That means an agent can send data to OpenAI under a foreign key, or publish a package to an allowed registry, until a Codex gateway (after 2026-12-13) and a read-only registry path close it. Reaching an allowed host through a CDN with a different `Host` header (domain fronting) is untested; the Phase 3 red-team card tries it.

### Start the proxy

`pwsh scripts/start.ps1 -Workspace <repo>` starts it for you. By hand:

```powershell
pwsh scripts/egress-proxy.ps1 up        # create the owner dir, start the proxy, test its config, attach llm-net if it exists; then the model gateway
pwsh scripts/egress-proxy.ps1 status    # proxy and gateway: running? on which networks? which policy?
```

The proxy is in the compose profile `agents`, so a bare `docker compose up -d` never creates or recreates it (the script passes `--profile agents`). The Docker board (`scripts/board.ps1`) never touches it. The proxy mounts its configuration (`docker/egress-proxy`) from the checkout that ran `up`: run `up` again from the checkout you want it to follow (for example after moving to a new worktree).

`up` creates the 16 slot networks and attaches the proxy and both gateways to all of them; it refuses to continue when a slot network already exists with a different subnet or without the internal flag (remove it and run `up` again), and it fails when the range `10.213.0.0/24` is already used on this PC (`docker network ls`; `docker network inspect <name>`). Recreating the proxy or a gateway (a policy, secret or image change) keeps the slot attachments, because compose restores them. It does recreate the service, which cuts running agents off, so `up` and `reconfigure` refuse to recreate (slots missing, or another policy version) while `aiboard-run-`, `aiboard-cdx-` or `aiboard-cq-` containers run, unless you pass `-Force`. `status` prints how many slots the proxy and both gateways are on and fails on a gap.

**After pulling P3-6 (a one-time owner step):** stop the workers, wait until `docker ps` shows no `aiboard-run-`/`-cdx-`/`-cq-` containers, run `pwsh scripts/egress-proxy.ps1 up` (it creates the slot networks and recreates the proxy and gateways; the egress policy version is now 3, so an old worker refuses to run against the new stack and a new worker against an old one), then start the workers again.

Two things to know about the slots:
- **The address range.** `10.213.0.0/24` must not be a LAN, VPN or other range this PC needs to reach. Docker routes it to the slot networks, so hosts there would become unreachable from containers (and the other way round). `up` fails when it overlaps a network Docker already knows; a route outside Docker is not detected.
- **One OS user per Docker daemon.** The slot locks are files in `%LOCALAPPDATA%\aiboard\net-slots`, one folder per OS user. Two workers run by different OS users against the same Docker daemon would not see each other's locks. (A worker that finds a slot taken by a container that is not its own skips that slot, so it does not break anything, but it also does not share the pool.) The Phase 4 worker pool replaces the file lock with a Postgres advisory lock. If the folder cannot be written, the run stops at once with the path in the message instead of waiting for a free slot.
- **A killed `docker run`.** If a worker is stopped at the instant `docker run` is being killed, the daemon may still create the container a moment later. The slot's lock is already free then; the next run that leases that slot removes the leftover (`docker rm -f`) before it uses the slot. Accepted: no extra cleanup runs on the timeout and cancel paths.

Before every agent run the worker checks that `aiboard-agents` exists and is internal, that the proxy runs on it and on all 16 slots with the policy this build expects and, for Claude runs, that the model gateway is running, healthy and on the network and the slots. If not, the card stays in its column, the claim is released and the worker waits and retries; the log names the command to run. Nothing is sent to Error.

### Add a host

Put one host per line in `%USERPROFILE%\.aiboard\egress\allowlist.txt` (create it if missing), then reload. Rules, enforced by the script: host names only; at least two labels; an alphabetic last label (no IP addresses, ports, paths or wildcards); not a bare public suffix (`.com`, `co.uk`). `example.com` is that host; `.example.com` is the domain and all its subdomains.

```powershell
pwsh scripts/egress-proxy.ps1 reconfigure
```

The script also refuses a file with a byte order mark or NUL bytes (UTF-16), and runs `squid -k parse` before it reloads (and at the end of `up`). It refuses an Anthropic host (`anthropic.com`, `claude.ai`, `claude.com` and their subdomains): remove the line, Claude goes through the model gateway. A line that overlaps a shipped entry (a duplicate, or `api.openai.com` next to `.openai.com`) is harmless: squid starts and reloads normally. The directory (not the file) is mounted into the proxy, read-only, so editors that replace the file are fine. Do not edit `docker/egress-proxy/allowlist.txt` for local needs.

### Read the proxy log

Every allow and deny is logged:

```powershell
docker exec -u proxy aiboard-egress-proxy tail -n 50 /var/log/squid/access.log
```

`TCP_TUNNEL/200 CONNECT registry.npmjs.org:443` = allowed; `TCP_DENIED/403` = refused. The log lives in the volume `aiboard-egress-logs`; the healthcheck is not logged. Squid keeps 5 rotated files; `up` rotates the log when it is over 50 MB, and `pwsh scripts/egress-proxy.ps1 rotate` does it on demand. If an agent fails with a network error, look here first, then add the host as above.

### Which tools an agent has

Network isolation limits where an agent can send data; the tool list limits what it can do in the first place (D18). The Claude-family executors (`docker-claude-cli`, `docker-claude-qwen`) never send `--allowedTools '*'` any more. They send an explicit list:

- `--tools <list>` fixes which built-in tools exist. `--allowedTools <same list>` keeps headless auto-approval. `--disallowedTools WebFetch WebSearch` is a second lock on the two web tools.
- `--strict-mcp-config` with no `--mcp-config` means no MCP server at all, whether it comes from a copied `~/.claude`, the repo's `.mcp.json` or a connector.
- The list comes from the role's `builtInTools` in the workflow file. A role without one gets the default: `Bash, Read, Write, Edit, Glob, Grep, Skill`. `[]` means no tools. Allowed names: those seven and `NotebookEdit`. The validator refuses anything else, and names the hosted tools (`WebFetch`, `WebSearch`, `Task`, `Agent`, `Monitor`, `Workflow`, the cron tools, and so on) explicitly.
- `Skill` lets the agent load the repo's skills (`.claude/skills/`) and the CLI's bundled ones when it needs them (D29). A skill is instructions only: it cannot add a tool the list leaves out or an MCP server, and your own skills from your profile never reach the container. Skills written for your desktop (a GPU, a game window, messages to you) will mislead an agent here; write sandbox versions next to them, or leave `Skill` out of the role's list.
- Gate checks keep the list too (they read files to judge work); they just don't get the permission mode or auto-approval flags.

To narrow a role, name only what it needs:

```json
"roles": { "code_reviewer": { "model": "claude-sonnet-4-6", "systemPromptFile": "prompts/code_reviewer.md", "builtInTools": ["Read", "Grep", "Glob"] } }
```

Codex has no built-in tool list like Claude's, so `builtInTools` is only validated for it. The Codex executor always passes `-c web_search="disabled"` (no hosted web search, which the Codex CLI would otherwise offer) and `-c mcp_servers={}`. Because a `-c` override may be merged with the config file instead of replacing it, the staged copy of `~/.codex/config.toml` that each run mounts is also written without any `[mcp_servers]` table or `mcp_servers` key (your own file is never changed). So there are two layers: the file the agent reads has no MCP servers, and the flag asks for none. The two `-c` flags are checked against the CLI binary's strings only; the first real Codex card checks the run log for any `web_search_call` event and for MCP tool calls.

A role can also be given MCP tools from the tool gateway (`tools` in the role, P3-3; [docs/ToolServices.md](ToolServices.md)). Then exactly one `--mcp-config` is added (our gateway, `http://tool-gw:8080/mcp`, token read from `AIBOARD_TOOL_TOKEN` in the per-run env file), the role's `mcp__aiboard__*` names are added to `--allowedTools`, and `tool-gw` joins `NO_PROXY` like `model-gw`. The step must be untrusted and runs in an empty folder: the container gets only that folder at `/workspace` (no `.git`, no git environment, no `AdditionalMounts`, no performance volumes) and only its role's system prompt file.

Proof: `AgentIsolationTests.ToolsProof_*` runs the real image with the real builder's flags on `--network none` with no credentials and reads the first `init` line the CLI prints: its `tools` list is exactly the allowed set (plus the CLI's own `StructuredOutput`) and `mcp_servers` is empty.

### Limits and the filesystem

| Setting | Default | Notes |
|---|---|---|
| `MemoryLimit` | `6g` | The tmpfs mounts count against it. An out-of-memory kill is exit 137 (the error message says so); raise `MemoryLimit` if a run legitimately needs more. Role fallback still treats 137 as an infrastructure error. |
| `CpuLimit` | `2` | |
| `PidsLimit` | `1024` | |
| `TmpSize` / `HomeSize` | `512m` / `1g` | |

Each container: non-root (`agent`), all capabilities dropped, `no-new-privileges`, read-only root filesystem. Writable: the worktree (`/workspace`), tmpfs at `/tmp` and `/home/agent` (executable, so build tools can run native code from there), and the per-run credential mounts. **Nothing an image bakes under `/home/agent` survives**, because the tmpfs covers it. If you build an overlay image ([ProjectOverlays.md](ProjectOverlays.md)), install tools outside the home directory (`/usr/local`, `/opt`) in the Dockerfile; installing into `/usr` at run time fails on the read-only root.

Operator mounts (`AdditionalMounts`) must be read-only, and the one-off container that prepares a performance volume has no network and only the three capabilities `chown` needs.

### Local Qwen (`docker-claude-qwen`)

The container is never attached to `llm-net`. The proxy is, and it forwards `http://llama-server:8080` (and `llm-proxy`, port 8080 only; the ComfyUI port 8188 stays denied). `start.ps1` and `egress-proxy.ps1 up` attach the proxy to `llm-net` when that network exists; before each Qwen run the worker checks it is attached.

Before you `docker compose down` the local-LLM stack, detach the proxy, or Docker reports the network in use:

```powershell
docker network disconnect llm-net aiboard-egress-proxy
```

### Prove it

`lambda/tests/TaskBoard.Worker.Tests/Clients/AgentIsolationTests.cs` runs the real sandbox images with each executor's real `docker run` list (only the CLI swapped for a probe script) and checks that direct internet, DNS, the host, the other stacks, the Docker socket, writes outside the allowed places and capabilities are all closed. It needs both images built and the proxy running (`AIBOARD_TEST_REQUIRE_DOCKER=1` makes a missing environment a failure, as in CI).

---

## 4. Run an agent on a card

```powershell
$env:AgentExecutor = "docker-claude-cli"
aiboard --mode agent --card-id 3 --workspace C:/path/to/repo
```

---

## 5. Verify it worked

### 5.1 Startup logs
Look for `docker` in the registered executor list. `PrerequisiteValidator` also warns on orphaned containers from prior crashes — clean them up with `docker rm -f $(docker ps -aq --filter name=aiboard-)`.

### 5.2 While the run is live
In another terminal:

```powershell
docker ps --filter name=aiboard-
```

Expected:
- **Session mode** (`ReuseContainer=true`): one container named `aiboard-{cardId}` spanning the full run.
- **Per-step mode** (`ReuseContainer=false`): short-lived containers `aiboard-run-{cardId}-{suffix}` appearing/disappearing per step.

Tail its output:

```powershell
docker logs -f aiboard-{cardId}
```

### 5.3 After the run
The container should be gone (`--rm` / session `docker stop` + `docker rm`):

```powershell
docker ps -a --filter name=aiboard-    # expect empty
```

### 5.4 Database metrics (authoritative)
Session-mode runs populate two columns that are `NULL` for ordinary one-container-per-call runs:

```powershell
aiboard --mode metrics --card-id 3
```

- `agent_run.session_startup_ms` — time to create + start the container
- `step_result.session_exec_ms` — `docker exec` duration per step

If both are `NULL` after a run with `AgentExecutor=docker-claude-cli`, the session did not activate. Most common causes:

| Symptom | Cause | Fix |
|---|---|---|
| All steps ran, metrics NULL | Image missing → `TryCreateSessionAsync` returned null, transparent fallback to one `docker run` per call | `.\scripts\build-sandbox.ps1` |
| Worker logs "docker daemon not available" | Docker not running | Start Docker Desktop / `systemctl start docker` |
| Container exits 125/126/127 | Docker invocation error (bad mount, bad image) | Check `docker logs` and the mounts |
| Container exits 137 | OOM kill | Raise `MemoryLimit` |

### 5.5 Sanity toggle
Confirm both code paths work by flipping `DockerAgents:Claude:ReuseContainer` (legacy: `Docker:ReuseContainer`) between `true` and `false` and re-running. Session mode fills the `session_*` columns; per-step mode still runs inside Docker but leaves them `NULL`.

---

## Model gateway

Claude agents never talk to Anthropic directly, and they never hold your Claude token. Between the agent container and `api.anthropic.com` sits a small service, the **model gateway** (compose service `model-gw`, container `aiboard-model-gw`, code in `lambda/src/TaskBoard.ModelGateway`). Why it exists: an agent runs code from a model. If the agent could reach Anthropic through the proxy with your token in its environment, a prompt-injected agent could spend your subscription on anything, use Anthropic's hosted tools (web search, code execution, MCP connectors) that bypass the tool list, or send your data out under your own account. Now the agent holds only a short-lived signed token that works at the gateway, and the gateway holds the real token.

```
claude CLI (in the agent container)
   Authorization: Bearer <signed run token>      ANTHROPIC_BASE_URL=http://model-gw:8080
        |
        v   the run's slot network (aiboard-slot-NN, internal)
   model-gw: checks the token, checks the request, swaps in your real token
        |
        v   aiboard-egress
   https://api.anthropic.com
```

### What the gateway lets through

- Only `POST /v1/messages` (the CLI adds `?beta=true`). Every other path or method is a 404.
- A signed run token: `aiboard1.<payload>.<signature>`. The worker issues one per container, signed with a key only the worker and the gateway have. It names the run, the card, the project and the audience (`model`), and expires when the run's hard timeout plus ten minutes is over. A token for another audience (the tool gateway of a later stage), another provider, a wrong key or an expired time is a 401. An `x-api-key` header is a 401.
- Only what the Claude CLI really sends. The gateway checks the request against allowlists at every level: the top-level fields, the fields of `output_config`, `metadata`, `context_management` and `tools[]`, the content block types, and the `anthropic-beta` values. Only custom tools pass: Anthropic's hosted tools (web search, web fetch, code execution), `mcp_servers`, URL or file image and document sources, and betas such as `mcp-client` or `code-execution` are refused with a 403 that names the field. A duplicate JSON key, trailing bytes, text that is not valid (a lone surrogate escape), more than 64 levels of nesting, a body over 16 MB, a body that takes longer than 60 seconds to arrive (408) or a `Content-Encoding` are refused too. The checks run before any call to Anthropic.
- Limits that keep one agent from starving the rest: at most 3 requests at the same time per run, 8 forwarded at once, and 2 bodies parsed at once (parsing is the memory peak). Past a limit the gateway answers 429 with `retry-after: 5` and `x-should-retry: true`; the worker treats it as "retry later", and gives up (the card goes to Error) after 3 such gateway failures in a row for one card. The gateway container is limited to 768 MB.
- Only the Claude CLI's own error output counts as a gateway error on the worker side (stderr, the stream's `result` event with `is_error`, and events the CLI marks as API errors). An agent that prints the gateway's error text in a file or a command result does not turn its own run into a "gateway down" retry.
- A fixed set of headers goes upstream (`anthropic-version`, `anthropic-beta`, `content-type`, `accept`, `user-agent`, `x-app`, `x-claude-code-session-id`, `x-stainless-*`) plus your real token. Responses stream back unbuffered; a 429 and its `retry-after` pass through, so the worker's rate-limit handling is unchanged.

The allowlists are strict on purpose. When a new Claude CLI sends a field or beta the gateway does not know, the run ends with an error that names it (the 403 comes back as an ordinary ERROR on the card). To extend the lists, re-run the spike (`spikes/p3-b/`), add the item to `RequestPolicy` and bump the image. The gateway writes one log line per request (time, run, card, project, model, status, verdict, byte counts, never a body or a token): `docker logs aiboard-model-gw`.

### Set it up

1. Run `claude setup-token` on the host and copy the token it prints.
2. Create the file `%USERPROFILE%\.aiboard\claude.env` (on Linux and macOS, `~/.aiboard/claude.env`) with one line:

```
CLAUDE_CODE_OAUTH_TOKEN=<your token>
```

3. Run `pwsh scripts/start.ps1 -Workspace <repo> -Executor docker-claude-cli`, or by hand `pwsh scripts/egress-proxy.ps1 up`.

`up` also creates the signing key `%USERPROFILE%\.aiboard\model-gw.key` (43 characters; never printed), builds the gateway image when its source changed, and starts the gateway. It starts the gateway only when `claude.env` exists: if the file is missing, Docker would create a folder where the file should be, which breaks it. Without the file you get a warning and Claude runs wait. `AIBOARD_CLAUDE_TOKEN_FILE` and `AIBOARD_MODEL_GW_KEY_FILE` move the two files; the worker and the gateway read the same paths. On Linux the gateway runs as a non-root user, so both files must be readable by it (`up` writes the key mode 0644 inside a 0700 folder when it creates the folder; give `claude.env` mode 0644 too).

**The default workflow also needs the tool key.** `workflow.steps.json` has a research role with web tools, so a worker that runs real Claude with it needs `%USERPROFILE%\.aiboard\tools.key` (`AIBOARD_TOOLS_KEY_FILE` moves it) and the tool services. `up` creates the key and starts `tool-gw`, `web-reader` and SearXNG; see [ToolServices.md](ToolServices.md). A missing or broken `tools.key` stops the worker at startup (exit 1, with the fix command in the message) whenever the workflow references a role with tools, in agent and polling mode with a Docker executor. If the key is fine but the services are stopped, the worker starts and a card in Ready for Research waits in its column (retried) with the fix command in its message; other cards are unaffected.

**There is no host login any more.** Earlier versions copied your `~/.claude` login into the container when no token file existed. That copy held a real credential the agent could read, so it is gone (D24). A workflow that names a Claude provider needs `claude.env` and the key at startup (`Claude auth: model gateway ...` in the log); a workflow that uses only `docker-codex` or local Qwen starts without them. The options `DockerAgents:Claude:TokenFile`, `CredentialPath` and `CredentialMountPoint` are startup errors that point here.

### What the file may hold

The format is strict, on purpose, and the worker and the gateway use the same parser:

- UTF-8, up to 4 KB. A leading byte order mark is fine.
- Blank lines and lines that start with `#` are ignored.
- Exactly one other line: `CLAUDE_CODE_OAUTH_TOKEN=<value>`.
- The value is 20 to 512 characters from `A-Z a-z 0-9 . _ -`. No quotes, no spaces.
- Any other key is refused, including `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN` and `ANTHROPIC_BASE_URL`. They could point the agent at another service or bill another account.

A file that breaks a rule is refused. The error names the file and the rule. It never repeats any content of the file. The key file must hold exactly 43 characters from `A-Z a-z 0-9 _ -`, no byte order mark and no line end.

### Rotate the token or the key

The gateway reads both files only when it starts. After replacing `claude.env`, run `pwsh scripts/egress-proxy.ps1 reconfigure`: it restarts the gateway. To replace the signing key run `pwsh scripts/egress-proxy.ps1 rotate-key`. Agents that are running lose their tokens, so the script refuses while agent containers run unless you pass `-Force`. The worker reads the key at the start of every run, so it needs no restart.

If the gateway is down, unhealthy (it is healthy only with a valid `claude.env` and key), on an old image or off the network, the card stays where it is, the worker logs the command to run and tries again after a short wait. The same happens when the gateway answers a run with its own error (401, 429, 502, 503). Fix the cause and the card runs on its own. A 403 means the gateway refused what the agent sent; that is an ordinary ERROR on the card, naming the field.

### How the token reaches the container

The worker writes a small file in a private per-run folder under `%LOCALAPPDATA%\aiboard\run-secrets` with two lines: `CLAUDE_CODE_OAUTH_TOKEN=<run token>` and `ANTHROPIC_BASE_URL=http://model-gw:8080`. Docker reads that file with `--env-file`. Neither is ever on a command line. The worker deletes the folder when the run ends, and removes leftovers older than the hard timeout plus an hour at the next start. The CLI accepts any string as its token and sends it as the bearer, which is why this works (the spike, `spikes/p3-b/results.md`).

The container gets no copy of `~/.claude` and no `.claude.json`: `~/.claude` is a small in-memory folder (a tmpfs) that belongs to the agent user, so the Claude CLI and its Bash tool can write their session files there on any host, Linux included (a folder mounted from the host would belong to the worker's user and be refused). Onboarding is switched off by an inline `--settings` argument. Your host-level Claude settings, `CLAUDE.md` and skills do not reach the container. Project files in the repo still do. The proxy bypass (`NO_PROXY`) lists `model-gw`, so the CLI reaches the gateway directly on the internal network.

### What the worker does to keep secrets out of your data

- It replaces the run token, the signing key and the real token with `[REDACTED]` in everything the agent process prints, in logs, in error messages, and in the parsed result (this also catches a value hidden by a JSON escape). The worker reads `claude.env` at startup only to register the real token for this.
- After every agent run, successful or not, it scans the worktree and the card's `.aiboard/` folder for those values. A failed run (rate limit, timeout) is scanned too, and a hit wins over the failure. The run stops with an error naming the file (a relative path, never the content). Nothing is committed, saved to the card or pushed. The worktree stays on disk so you can look at it.
- It checks the decoded text of files the agent wrote and the worker reads (update files, step results, the commit message), so a UTF-16 file cannot hide the token.
- Before every commit the worker makes, it reads what Git is about to commit (the staged objects, including symlink targets) and the commit message. A hit blocks the commit. If Git cannot supply an object, the commit is refused. Merges are prepared with `--no-commit` and committed through the same check.
- If the worker cannot set up the mounts in this mode, the run fails. It never runs the agent without them.

### What this does not protect against

- The real Claude token is in the gateway container, which is yours and which agents reach only through the narrow API above. It is not in any agent container, argument or file the agent can read. The run token an agent holds is useful only at the gateway and only until its run ends.
- An agent can still spend your subscription on any prompt: that is its job. Limits stay the per-run budget (`MaxBudgetUsd`) and your plan's own limits.
- Codex keeps a tunnel to `.openai.com`/`.chatgpt.com` until its gateway exists (the spike waits for quota, after 2026-12-13), and every agent container can still reach the package registries (D24).
- The worker protects against accidents: a value pasted into a file or a message. It does not catch one hidden in an encoding such as base64. See decisions D13 and D24 in [Decisions.md](Decisions.md).

---

## 6. Disable

Unset `AgentExecutor` or set it to `stub`. The stub agent maps every provider, and nothing runs in Docker. There is no host-CLI mode to fall back to. No image cleanup needed.

---

## 7. Project-specific tooling

If your project's agent work needs additional tooling baked into the sandbox (a game engine, a JVM, a specific compiler, etc.), don't fork this image — overlay it. See [ProjectOverlays.md](ProjectOverlays.md) for the `FROM aiboard-agent-sandbox:latest` pattern, build-script template, and `appsettings.json` wiring.

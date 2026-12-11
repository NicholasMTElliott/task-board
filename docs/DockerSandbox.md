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
| `CredentialPath` | *(auto `~/.claude`)* | Source for the per-run staged RW copy mounted into the container (so the Claude CLI can create `session-env/` at runtime). Host `~/.claude/` is never written to by the agent. Large subdirs (`projects`, `shell-snapshots`, `todos`, `history`) are skipped during the copy. |
| `CredentialMountPoint` | `/home/agent/.claude` | Container-side target for the staged credentials. Matches the `agent` user's home directory in the default sandbox image. |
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

The options `NetworkMode`, `MountHostDockerSocket`, `HostDockerSocketPath`, `ContainerDockerSocketPath` and `GroupAdd` no longer exist. A config that still sets one fails at startup with a message naming this change. Agents never get the host network or the Docker socket. Do not run agent CLIs as `root`: Claude CLI rejects bypass-permissions mode under root/sudo, and Codex credential lookup can drift to `/root`.

---

## Network and limits

Every agent container (`docker-claude-cli`, `docker-codex`, `docker-claude-qwen`) runs with one hardened profile. Why: an agent runs code from a model. Before this change, containers shared the host network, so a prompt-injected agent could reach your Postgres, the board API and anything else listening on the PC. Now the only way out is an allowlist proxy.

Agents also never see the database password. The worker passes no environment to `docker run`. The password file (`~/.aiboard/db-password`, or wherever `AIBOARD_DB_PASSWORD_FILE` points) is never mounted: the `AdditionalMounts` guard refuses `~/.aiboard`, and it also refuses the folder of a password file kept elsewhere. The worker registers the password with its secret redactor, so the secret tripwire catches it if it ever shows up in agent output or a commit.

### What an agent can reach

```
agent container  ->  aiboard-agents (internal network, no route out)  ->  egress-proxy  ->  allowed hosts only
```

- **`aiboard-agents`** is an internal Docker network (Docker still assigns it a gateway address, but containers get no route out through it; no IPv6). Only the agent containers and the proxy are on it. Docker's embedded DNS answers container names; any other name has nowhere to be forwarded (the container is started with `--dns 192.0.2.1`, an address nothing answers).
- **`egress-proxy`** is a Squid proxy (compose service `egress-proxy`, container `aiboard-egress-proxy`) beside Postgres. Agents get `HTTPS_PROXY`/`HTTP_PROXY` pointing at it. Its rules are in `docker/egress-proxy/squid.conf`: HTTPS (port 443 only) to hosts on the allowlist, plain HTTP to the local model hosts on port 8080 only, everything else denied. It does not cache and sends no forwarding headers.
- **Default allowlist** (`docker/egress-proxy/allowlist.txt`): the model providers (`.anthropic.com`, `.claude.ai`, `.claude.com`, `.openai.com`, `.chatgpt.com`) and the package registries (`registry.npmjs.org`, `api.nuget.org`, `globalcdn.nuget.org`, `pypi.org`, `files.pythonhosted.org`) so agents can install dependencies.
- **Not reachable:** the host (`host.docker.internal`, gateways), Postgres, the board API, the Cloudflare tunnel, other stacks, cloud metadata addresses. One known gap: agents on `aiboard-agents` can reach each other (concurrent cards, candidates).

Accepted for now, recorded as D21 in [Decisions](Decisions.md): an agent can still send data to an allowed provider under a foreign API key, or publish a package to an allowed registry. A model gateway and a read-only registry path (Phase 3) close that.

### Start the proxy

`pwsh scripts/start.ps1 -Workspace <repo>` starts it for you. By hand:

```powershell
pwsh scripts/egress-proxy.ps1 up        # create the owner dir, start the proxy, test its config, attach llm-net if it exists
pwsh scripts/egress-proxy.ps1 status    # running? on which networks?
```

The proxy is in the compose profile `agents`, so a bare `docker compose up -d` never creates or recreates it (the script passes `--profile agents`). The Docker board (`scripts/board.ps1`) never touches it. The proxy mounts its configuration (`docker/egress-proxy`) from the checkout that ran `up`: run `up` again from the checkout you want it to follow (for example after moving to a new worktree).

Before every agent run the worker checks that `aiboard-agents` exists and is internal and that the proxy runs on it. If not, the card stays in its column, the claim is released and the worker waits and retries; the log names the command to run. Nothing is sent to Error.

### Add a host

Put one host per line in `%USERPROFILE%\.aiboard\egress\allowlist.txt` (create it if missing), then reload. Rules, enforced by the script: host names only; at least two labels; an alphabetic last label (no IP addresses, ports, paths or wildcards); not a bare public suffix (`.com`, `co.uk`). `example.com` is that host; `.example.com` is the domain and all its subdomains.

```powershell
pwsh scripts/egress-proxy.ps1 reconfigure
```

The script also refuses a file with a byte order mark or NUL bytes (UTF-16), and runs `squid -k parse` before it reloads (and at the end of `up`). A line that overlaps a shipped entry (`api.anthropic.com` next to `.anthropic.com`, or a duplicate) is harmless: squid starts and reloads normally. The directory (not the file) is mounted into the proxy, read-only, so editors that replace the file are fine. Do not edit `docker/egress-proxy/allowlist.txt` for local needs.

### Read the proxy log

Every allow and deny is logged:

```powershell
docker exec -u proxy aiboard-egress-proxy tail -n 50 /var/log/squid/access.log
```

`TCP_TUNNEL/200 CONNECT api.anthropic.com:443` = allowed; `TCP_DENIED/403` = refused. The log lives in the volume `aiboard-egress-logs`; the healthcheck is not logged. Squid keeps 5 rotated files; `up` rotates the log when it is over 50 MB, and `pwsh scripts/egress-proxy.ps1 rotate` does it on demand. If an agent fails with a network error, look here first, then add the host as above.

### Which tools an agent has

Network isolation limits where an agent can send data; the tool list limits what it can do in the first place (D18). The Claude-family executors (`docker-claude-cli`, `docker-claude-qwen`) never send `--allowedTools '*'` any more. They send an explicit list:

- `--tools <list>` fixes which built-in tools exist. `--allowedTools <same list>` keeps headless auto-approval. `--disallowedTools WebFetch WebSearch` is a second lock on the two web tools.
- `--strict-mcp-config` with no `--mcp-config` means no MCP server at all, whether it comes from a copied `~/.claude`, the repo's `.mcp.json` or a connector.
- The list comes from the role's `builtInTools` in the workflow file. A role without one gets the default: `Bash, Read, Write, Edit, Glob, Grep`. `[]` means no tools. Allowed names: those six and `NotebookEdit`. The validator refuses anything else, and names the hosted tools (`WebFetch`, `WebSearch`, `Task`, `Agent`, `Monitor`, `Workflow`, the cron tools, and so on) explicitly.
- Gate checks keep the list too (they read files to judge work); they just don't get the permission mode or auto-approval flags.

To narrow a role, name only what it needs:

```json
"roles": { "code_reviewer": { "model": "claude-sonnet-4-6", "systemPromptFile": "prompts/code_reviewer.md", "builtInTools": ["Read", "Grep", "Glob"] } }
```

Codex has no built-in tool list like Claude's, so `builtInTools` is only validated for it. The Codex executor always passes `-c web_search="disabled"` (no hosted web search, which the Codex CLI would otherwise offer) and `-c mcp_servers={}`. Because a `-c` override may be merged with the config file instead of replacing it, the staged copy of `~/.codex/config.toml` that each run mounts is also written without any `[mcp_servers]` table or `mcp_servers` key (your own file is never changed). So there are two layers: the file the agent reads has no MCP servers, and the flag asks for none. The two `-c` flags are checked against the CLI binary's strings only; the first real Codex card checks the run log for any `web_search_call` event and for MCP tool calls.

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
| Container exits 125/126/127 | Docker invocation error (bad mount, bad image) | Check `docker logs`, verify `CredentialPath` |
| Container exits 137 | OOM kill | Raise `MemoryLimit` |

### 5.5 Sanity toggle
Confirm both code paths work by flipping `DockerAgents:Claude:ReuseContainer` (legacy: `Docker:ReuseContainer`) between `true` and `false` and re-running. Session mode fills the `session_*` columns; per-step mode still runs inside Docker but leaves them `NULL`.

---

## Sign in with a setup token

By default the container gets a copy of your Claude login from `~/.claude`. That login expires after a few days and needs you to sign in again on the host. A setup token lasts about a year and does not touch your host login. This is the recommended way to run agents.

### Create the token file

1. Run `claude setup-token` on the host and copy the token it prints.
2. Create the file `%USERPROFILE%\.aiboard\claude.env` (on Linux and macOS, `~/.aiboard/claude.env`) with one line:

```
CLAUDE_CODE_OAUTH_TOKEN=<your token>
```

That is all. If the file exists, the worker uses it. If it does not exist at all, the worker falls back to the copy of your host login. A path that is a directory, or a file the worker cannot read, is an error, not a fallback. The startup log says which one it chose and prints the path, never the token (`Claude auth: token file ...` or `Claude auth: host login copy`).

### What the file may hold

The format is strict, on purpose:

- UTF-8, up to 4 KB. A leading byte order mark is fine.
- Blank lines and lines that start with `#` are ignored.
- Exactly one other line: `CLAUDE_CODE_OAUTH_TOKEN=<value>`.
- The value is 20 to 512 characters from `A-Z a-z 0-9 . _ -`. No quotes, no spaces.
- Any other key is refused, including `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN` and `ANTHROPIC_BASE_URL`. They could point the agent at another service or bill another account.

A file that breaks a rule is refused. The error names the file and the rule. It never repeats any content of the file.

### Rotate the token

Replace the line in the file. The worker reads the file at the start of every agent run, so the next run uses the new token. You do not need to restart anything.

If the file is broken when a run starts, the card stays where it is, the worker logs an error with the path and the rule, and it tries again after a short wait. Fix the file and the card runs on its own.

### Switch back to the host login

Set `TokenFile` to an empty string, for example in `appsettings.user.json`:

```json
{ "DockerAgents": { "Claude": { "TokenFile": "" } } }
```

Set it to a path to keep the token file somewhere else. Leave it out to use the default path.

### How the token reaches the container

The token goes into a small file in a private per-run folder under `%LOCALAPPDATA%\aiboard\run-secrets`. Docker reads that file with `--env-file` and sets `CLAUDE_CODE_OAUTH_TOKEN` inside the container. The token is never on a command line. The worker deletes the folder when the run ends, and removes leftovers older than the hard timeout plus an hour at the next start.

In this mode the container gets no copy of `~/.claude` and no `.claude.json`. It gets a blank config folder instead. Your host-level Claude settings, `CLAUDE.md` and skills do not reach the container. Project files in the repo still do.

### What the worker does to keep the token out of your data

- It replaces the token with `[REDACTED]` in everything the agent process prints, in logs, in error messages, and in the parsed result (this also catches a token hidden by a JSON escape).
- After every agent run, successful or not, it scans the worktree and the card's `.aiboard/` folder for the token. A failed run (rate limit, timeout) is scanned too, and a hit wins over the failure. The run stops with an error naming the file (a relative path, never the content). Nothing is committed, saved to the card or pushed. The worktree stays on disk so you can look at it.
- It checks the decoded text of files the agent wrote and the worker reads (update files, step results, the commit message), so a UTF-16 file cannot hide the token.
- Before every commit the worker makes, it reads what Git is about to commit (the staged objects, including symlink targets) and the commit message. A hit blocks the commit. If Git cannot supply an object, the commit is refused. Merges are prepared with `--no-commit` and committed through the same check.
- If the worker cannot set up the mounts in this mode, the run fails. It never runs the agent without them.

### What this does not protect against

The agent runs with the token in its environment, so it can read it. This is the same exposure as the copied sign-in today. The worker protects against accidents: a token pasted into a file or a message. It does not stop an agent that sends the token over the network on purpose, or hides it in an encoding such as base64. The planned egress proxy (Phase 3) is what limits where an agent can send data. See decision D13 in [Decisions.md](Decisions.md).

---

## 6. Disable

Unset `AgentExecutor` or set it to `stub`. The stub agent maps every provider, and nothing runs in Docker. There is no host-CLI mode to fall back to. No image cleanup needed.

---

## 7. Project-specific tooling

If your project's agent work needs additional tooling baked into the sandbox (a game engine, a JVM, a specific compiler, etc.), don't fork this image — overlay it. See [ProjectOverlays.md](ProjectOverlays.md) for the `FROM aiboard-agent-sandbox:latest` pattern, build-script template, and `appsettings.json` wiring.

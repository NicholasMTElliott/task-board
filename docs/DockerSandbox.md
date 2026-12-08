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

At startup the worker probes the Docker daemon (`PrerequisiteValidator.IsDockerAvailableAsync`). If Docker is reachable, the `docker-claude-cli` provider is registered and `claude-cli` roles are transparently routed through it. If the daemon is unreachable, startup fails fast with a diagnostic message.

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
      "NetworkMode": "host",
      "MountHostDockerSocket": false,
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
| `NetworkMode` | `host` | Forwarded to `docker run --network`. `host` lets the agent reach host-published ports from your local `docker-compose` support stack (Postgres `localhost:5432`, Grafana `localhost:3000`, etc.). Use a compose network name (e.g. `task-board_default` — see `docker network ls`) to reach services by service name instead. `none` for full isolation. Empty value omits the flag (Docker default bridge). **Note:** host networking on Docker Desktop for Windows/Mac requires 4.34+ with *Enable host networking* turned on in Settings → Resources → Network; on older versions it silently falls back to bridge. |
| `MountHostDockerSocket` | `false` | When true, adds `-v {HostDockerSocketPath}:{ContainerDockerSocketPath}` so commands inside the agent can talk to the host Docker daemon. Use only for projects whose verification workflow runs Docker or Docker Compose. This grants the agent host-Docker control. |
| `HostDockerSocketPath` | `/var/run/docker.sock` | Host socket path used when `MountHostDockerSocket=true`. |
| `ContainerDockerSocketPath` | `/var/run/docker.sock` | Container socket path used when `MountHostDockerSocket=true`. |
| `MemoryLimit` | *(unset)* | Forwarded to `docker run --memory` when set. e.g. `4g` |
| `CpuLimit` | *(unset)* | Forwarded to `docker run --cpus` when set. e.g. `2.0` |
| `ContainerUser` | *(unset)* | Forwarded to `docker run --user` when set. e.g. `1000:1000` |
| `GroupAdd` | `[]` | Forwarded to `docker run --group-add` once per entry. Use this to grant the default non-root `agent` user access to a mounted Docker socket group. |
| `CredentialPath` | *(auto `~/.claude`)* | Source for the per-run staged RW copy mounted into the container (so the Claude CLI can create `session-env/` at runtime). Host `~/.claude/` is never written to by the agent. Large subdirs (`projects`, `shell-snapshots`, `todos`, `history`) are skipped during the copy. |
| `CredentialMountPoint` | `/home/agent/.claude` | Container-side target for the staged credentials. Matches the `agent` user's home directory in the default sandbox image. |
| `PromptMountPoint` | `/mnt/aiboard/prompts` | Read-only mount for system-prompt files. |
| `TimeoutSeconds` | `7200` | Hard wall-clock cap |
| `InactivityTimeoutSeconds` | `1200` | Stuck detector; kills the process when no stdout/stderr has appeared for N seconds. Set null to disable. |
| `MaxBudgetUsd` | `10.00` | Per-invocation Claude CLI budget |
| `AdditionalMounts` | `{}` | Extra `-v host:container[:ro]` mounts |
| `PerformanceVolumes` | `[]` | Workspace-relative dependency/cache directories to shadow with Docker named volumes. Use for reproducible hot paths such as `node_modules`, `.pnpm-store`, `.gradle`, `target`, or `.godot/imported`. Do not use for source or generated artifacts that must be committed. |
| `PerformanceVolumeOwner` | `agent:agent` | Owner applied the first time a performance volume is initialized. Set to the image's non-root user/group, or empty to skip ownership initialization. |

Performance volumes are opt-in. Each configured path becomes a named Docker volume mounted at `/workspace/{path}` after the worktree bind mount, so it shadows the slower host-backed path. Volume names are deterministic per worktree and path; repeated Design/Implementation/Review/Test passes on the same worktree reuse the warm cache, while different worktrees get distinct volumes. The worker creates each volume with label `aiboard-perf=1` before launching the agent.

Example for Node/Vitest projects on Docker Desktop Windows:

```json
"PerformanceVolumes": ["node_modules", ".pnpm-store"]
```

`MountHostDockerSocket` only provides daemon access. The sandbox image still needs Docker client tooling installed. For project-specific needs, add Docker CLI / Compose in a project overlay image, then enable the socket mount in that project's `.aiboard/appsettings.json`.

Socket permissions are host-dependent. If Docker commands inside the sandbox fail with "permission denied" on `/var/run/docker.sock`, keep `ContainerUser` unset and add the socket group id with `GroupAdd`. Do not run agent CLIs as `root`: Claude CLI rejects bypass-permissions mode under root/sudo, and Codex/OpenCode credential lookup can drift to `/root`.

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
Session-mode runs populate two columns that are `NULL` for host `claude-cli` runs:

```powershell
aiboard --mode metrics --card-id 3
```

- `agent_run.session_startup_ms` — time to create + start the container
- `step_result.session_exec_ms` — `docker exec` duration per step

If both are `NULL` after a run with `AgentExecutor=docker-claude-cli`, the session did not activate. Most common causes:

| Symptom | Cause | Fix |
|---|---|---|
| All steps ran, metrics NULL | Image missing → `TryCreateSessionAsync` returned null, transparent fallback to host CLI | `.\scripts\build-sandbox.ps1` |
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

Either unset `AgentExecutor` (defaults back to stub / whatever `appsettings.json` selects) or set it explicitly to `claude-cli`. No image cleanup needed.

---

## 7. Project-specific tooling

If your project's agent work needs additional tooling baked into the sandbox (a game engine, a JVM, a specific compiler, etc.), don't fork this image — overlay it. See [ProjectOverlays.md](ProjectOverlays.md) for the `FROM aiboard-agent-sandbox:latest` pattern, build-script template, and `appsettings.json` wiring.

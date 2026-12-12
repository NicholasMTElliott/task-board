# Quickstart

From a clone to a board where an agent moves a card, in one command.

You get a local board (React UI + API), Postgres, and a worker that picks up cards and runs an agent on a git repo of your choice. The first run uses a practice agent (no logins, no cost) so you can see the whole loop. Everything listens on `127.0.0.1` only.

This guide and `scripts/start.ps1` are for a **source clone** of this repo, not a packaged release.

## Prerequisites

| Need | Get it |
|---|---|
| PowerShell 7.4 or newer (`pwsh`) | https://learn.microsoft.com/powershell/scripting/install/installing-powershell |
| Docker, running | https://www.docker.com/products/docker-desktop/ |
| .NET 10 SDK | https://dotnet.microsoft.com/download/dotnet/10.0 |
| Node 22.12 or newer | https://nodejs.org/ |
| Git, with a name and email set (`git config user.name`, `git config user.email`) | https://git-scm.com/downloads |

Windows 11, Linux and macOS work. The script checks all of this and tells you what is missing.

## 1. Clone

```powershell
git clone <this repo's URL> task-board
cd task-board
```

## 2. A repo for the agents to work on

Use a practice repo first. Any git repo with at least one commit works.

```powershell
git init C:\code\practice
git -C C:\code\practice commit --allow-empty -m start
```

## 3. Start

```powershell
pwsh scripts/start.ps1 -Workspace C:\code\practice
```

The first run takes a few minutes (npm install, .NET build, Docker images). It prints one line per step:

1. checks the tools above
2. starts Postgres and applies the database migrations
3. builds the UI and the API and worker
4. creates the board project (named from the folder, here `practice`) and records it in `C:\code\practice\.aiboard\appsettings.json`
5. starts the API on `http://127.0.0.1:5080` and prints `Board: http://127.0.0.1:5080/dev-login?key=...`, then opens it
6. starts the worker for that project and repo, with the practice agent

Leave this window open. The worker's output appears here.

## 4. Your first card

On the board: **New card**, give it a title, **Add to backlog**, then **Send to design**. The practice agent moves it to **Designed** within seconds. That is the whole loop: you decide, an agent does a step, you look and decide again.

Agent work happens in a separate git worktree, in a folder next to the repo named `<repo>-worktrees` (here `C:\code\practice-worktrees`). Your repo's working tree is not touched.

## Real agents (Claude)

The practice agent writes placeholder output. To use Claude:

1. Give the agents a Claude setup token. Run `claude setup-token`, then put the token in `%USERPROFILE%\.aiboard\claude.env` as one line, `CLAUDE_CODE_OAUTH_TOKEN=<token>`. It lasts about a year. There is no host-login fallback: Claude agents never see your login or the token itself. They get a signed, short-lived run token for a small **model gateway** that holds the real one. See [docs/DockerSandbox.md](docs/DockerSandbox.md), "Model gateway".
2. Restart with `-Executor docker-claude-cli`. The script refuses to go on without the token file. The worker logs `Claude auth: model gateway ...` at startup and refuses to start if the token file or the signing key (`%USERPROFILE%\.aiboard\model-gw.key`, created for you by the script) is broken:

```powershell
pwsh scripts/start.ps1 -Workspace C:\code\practice -Executor docker-claude-cli
```

The first time, the script builds the sandbox image `aiboard-agent-sandbox:latest` and the model gateway image `aiboard-model-gw:local` (a few minutes). Claude runs inside the sandbox container and can only change files in the worktree. The container has no route to your PC or the internet except through the gateway (Anthropic only) and an allowlist proxy that `start.ps1` starts for you (OpenAI and the npm, NuGet and PyPI registries; add more hosts in `%USERPROFILE%\.aiboard\egress\allowlist.txt`, then `pwsh scripts/egress-proxy.ps1 reconfigure`). After you replace `claude.env`, run `pwsh scripts/egress-proxy.ps1 reconfigure` too: the gateway reads it only when it starts. See [docs/DockerSandbox.md](docs/DockerSandbox.md), "Network and limits" and "Model gateway".

The board's workflow now has a research step with web tools, so a real-Claude worker also needs the tool services and their key (`%USERPROFILE%\.aiboard\tools.key`; without it the worker exits at startup). `pwsh scripts/egress-proxy.ps1 up` creates the key and starts them; `start.ps1` runs it for you. The stub executor needs none of this. See [docs/ToolServices.md](docs/ToolServices.md), "Research cards".

The launcher offers only `stub` and `docker-claude-cli`: the board's workflow (`workflow.steps.json`) routes every role to Claude. Other executors need a workflow that routes to them; see [docs/DockerSandbox.md](docs/DockerSandbox.md) and the sibling docs.

## Your own project

```powershell
pwsh scripts/start.ps1 -Workspace C:\code\my-app
```

The project id comes from the folder name (`my-app`). Pick another with `-Project my-id` (lowercase letters, digits, dashes). The first run writes `.aiboard/appsettings.json` into the repo; commit it or not, but keep the rest of `.aiboard/` out of git:

```gitignore
.aiboard/*
!.aiboard/workflow.json
!.aiboard/appsettings.json
```

The database is shared: many projects can live on one board. Run `start.ps1` once per project you want agents on. A second run for a different project reuses the running API.

## Run the board in Docker (always on, reachable from your phone)

`start.ps1` runs the API on your machine for development. For a board that stays up and that you can open from your phone, run it in Docker behind a Cloudflare Tunnel instead:

```powershell
pwsh scripts/board.ps1 up
pwsh scripts/start.ps1 -Workspace C:\code\practice -WorkerOnly
```

The first command starts Postgres, the API with the UI and the tunnel, and checks the tunnel connected. The second starts only the worker, so no board server runs on your machine. One-time setup (tunnel, Access policy, two small files in `%USERPROFILE%\.aiboard\`) is in [docs/WebBoard.md](docs/WebBoard.md), "Publish it (Cloudflare, board in Docker)". `pwsh scripts/board.ps1 status` and `down` check and stop it.

## Stopping

- **Ctrl+C once:** the worker finishes its current card, then the API stops (if this script started it).
- **Ctrl+C twice:** the worker quits immediately. The card it was on becomes available again once its short lease runs out.
- Postgres keeps running. `docker compose stop` stops it; `docker compose down -v` also deletes the board's data.

## Options

| Option | Meaning |
|---|---|
| `-Workspace <path>` | Repo the agents work on. Without it you get the board and database, no agents. |
| `-Project <id>` | Board project. Default: the repo's `.aiboard/appsettings.json`, else the folder name. |
| `-Executor <key>` | `stub` (default) or `docker-claude-cli`. |
| `-Port <n>` | API port (default 5080). |
| `-DevUser <email>` | Name shown for you on the board (default `owner@local`). |
| `-NoBrowser` | Do not open the browser. |
| `-Smoke` | Scripted check on port 5098 with a temporary repo; exits 0 if a card reaches Designed. CI runs this. |
| `-WorkerOnly` | Only the worker (needs `-Workspace`, not with `-Smoke`): no UI build, no host API. Pair with `scripts/board.ps1 up`. |

The dev-login link is for local use only. Postgres is reachable only from this machine. The first run creates its password for you: a random value in `~/.aiboard/db-password`, set in the database by `scripts/db-password.ps1 ensure`. Nothing in the repo holds it. To change it or recover a lost file, see "Database password" in [docs/WebBoard.md](docs/WebBoard.md).

## Troubleshooting

| You see | Do |
|---|---|
| "Docker is not running" | Start Docker Desktop and wait until it says it is running. |
| "Another aiboard stack is running" / container name already in use | Another checkout's stack owns the fixed container names. In that checkout: `docker compose down`. |
| "Port 5080 is in use" | Something else holds the port. Free it or pass `-Port 5081`. |
| Grafana (`localhost:3000`) no longer accepts `admin`/`admin` | Its admin password is the file `~/.aiboard/grafana-admin` (user `admin`). Create and apply it with `pwsh scripts/grafana-password.ps1 ensure` (on a running Grafana), then `up` to recreate it from the pinned image; `status` says whether it signs in. See docs/WebBoard.md, "Grafana sign-in". |
| Port 5432 in use | Another Postgres is running. Stop it, or stop the old stack with `docker compose down`. |
| "The database password doesn't match ..." | The file `~/.aiboard/db-password` and the database disagree (for example you deleted the file). Run `pwsh scripts/db-password.ps1 ensure -Reset` (stop the board API and the worker first). |
| `dotnet test` or `npm run test:e2e` fails with "Test database 'aiboard_test' does not exist" (or "is at schema version …") | Tests use the scratch database `aiboard_test`, never your live board. Run `pwsh scripts/test-db.ps1 -Name aiboard_test` (add `-Reset` when the message says so). Run it again after adding a migration. All worktrees share `aiboard_test`; when branches carry different migrations give each its own name with `TASKBOARD_TEST_PG_DATABASE=aiboard_other` (and `test-db.ps1 -Name aiboard_other`). `-Reset` force-drops the database, so not while another test run uses it. A missing database fails every API test too, not only the database ones. The live one needs `TASKBOARD_TEST_ALLOW_LIVE_DB=1`. `start.ps1 -Smoke` is not a test suite and still uses the live database. |
| Migrations fail | Read the last lines the script prints. `docker compose logs postgres` shows the database side. |
| "Project '...' is not on the board" | The worker was started for a project that does not exist. Run `start.ps1 -Workspace <repo>`; it creates the project. |
| "Author identity unknown" / agent commit fails | Set your git identity: `git config --global user.name "Your Name"` and `git config --global user.email you@example.com`. |
| "The egress proxy is not available" / the first `-Workspace` run pulls an image | `-Workspace` now starts the agents' egress proxy (`ubuntu/squid`, pulled the first time) and agents run only behind it. Docker must be running; `pwsh scripts/egress-proxy.ps1 status` shows its state, [docs/DockerSandbox.md](docs/DockerSandbox.md) "Network and limits" explains it. |
| Claude says "not logged in" | Run `claude` on this machine and log in, then start again. |
| Browser shows 401/403 | Use the `Board:` link the script printed; it sets the dev-login cookie. |
| Something else | API log: `~/.aiboard/logs/api-<time>.log` (on Windows `%USERPROFILE%\.aiboard\logs`). Logs older than 7 days are deleted on start. |

## Next

[docs/WebBoard.md](docs/WebBoard.md) explains the board, the step flow and how to publish it. [Readme.md](Readme.md) has the full documentation index.

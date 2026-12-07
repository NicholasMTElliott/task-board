# Web board

The web board replaces GitHub Projects as the place where you see and approve work. It has three parts:

| Part | Where | What it does |
|---|---|---|
| Board tables | Postgres, migration `V26__db_board.sql` | Projects, cards, comments, dependencies, parent/child links |
| API | `lambda/src/TaskBoard.Api` (`aiboard-api`) | Reads and changes cards for the UI. Every request must be signed in through Cloudflare Access |
| UI | `web/` (React + TypeScript, Vite) | Home and ticket screens. Builds into the API's `wwwroot` |

The worker (`aiboard`) talks to the same tables when you set `BoardProvider=db`. The UI and the agents share one source of truth, and `gh` is not needed.

## What you see

**Home** answers two questions: what is waiting on me, and what is moving.

- *Waiting on you* lists cards in approval columns (`Designed`, `Tested`), question columns (`… Questions`), and `Error`. Each card shows the decision in plain words, such as "Approve and merge?".
- *In progress* lists cards an agent is working on, cards queued for an agent, and stories waiting on their tasks.
- *Backlog* is where new cards start. Nothing leaves the backlog without your approval ("Send to design").

**Ticket** puts the decision first:

1. The agent's latest entry, so you never decide blind.
2. The question, a box for your answer or note, and the suggested moves.
3. *What happened*: one short entry per agent step or comment. Long entries collapse.
4. *Details*: the full card text.

Agent text is always shown as plain text, never as HTML. An agent that read a malicious file could try to inject markup; plain text makes that harmless.

## Why Cloudflare Access, checked twice

Cloudflare Tunnel publishes the API without opening a port, and Cloudflare Access makes you sign in first. The API does not trust that alone. It validates the signed token Access adds to every request (`Cf-Access-Jwt-Assertion`): the signature (RS256, keys from your team's certs URL), the issuer, your application's audience tag, and the expiry. If the tunnel or Access policy is ever misconfigured, the API still refuses anonymous requests with 401.

## Run it locally

You need Postgres (`docker compose up -d postgres migrate`), the .NET 10 SDK, and Node 22+.

```powershell
# 1. Build the UI into the API's wwwroot
cd web; npm install; npm run build; cd ..

# 2. Start the API as a local dev user (Development + loopback only)
cd lambda/src/TaskBoard.Api
$env:ASPNETCORE_ENVIRONMENT = "Development"
$env:CloudflareAccess__DevUser = "you@local"
dotnet run --no-launch-profile
# → http://127.0.0.1:5080
```

`DevUser` exists only for local work. The API ignores it unless all three hold: the environment is Development, the request comes from this machine, and the request carries no Cloudflare edge headers. A request that came through the tunnel can never use it. Never run Development mode behind the tunnel.

For UI work with hot reload, keep the API running and use `npm run dev` in `web/` (http://127.0.0.1:5173, proxies `/api`).

## Run agents against it

```powershell
$env:BoardProvider = "db"
$env:DbBoard__Project = "my-project"
$env:Database__ConnectionString = "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard"
$env:WorkflowConfigPath = "C:/path/to/workflow.github.json"
aiboard --mode polling --board-id my-project --workspace C:/path/to/repo
```

`--board-id` is the project's short name.

## Publish it (Cloudflare)

1. Create an Access application for the hostname, and copy its **Audience (AUD) tag**.
2. Set `CloudflareAccess:TeamDomain` (for example `myteam.cloudflareaccess.com`) and `CloudflareAccess:Audience` on the API.
3. Point a tunnel route at `http://127.0.0.1:5080`.

The API refuses to start in Production without both settings.

## What's not here yet

- Steps, attempts, and evidence (clips, screenshots, diffs) arrive in Phase 2. See [Roadmap.md](Roadmap.md).
- Decompose buttons, the worker pool, and phone push come in later phases.

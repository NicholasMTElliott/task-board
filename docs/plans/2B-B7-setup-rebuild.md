# Phase 2B · B7: Rebuild setup for our board

Roadmap row B7. Planned against the post-B6 tree: the Postgres board is the only board (B2), run log in `card_event` (B3), claim as working flag (B4), typed card data (B5), run data keyed by `ProjectKey` / `project_id` (B6, V37). No migration in B7. Line numbers are from the current tree; find the code by symbol.

## Goal and proof

- **One command** starts the local stack: Postgres + migrations, UI build, API, and a worker for one project. `pwsh scripts/start.ps1 -Workspace <repo>`.
- **`init`** makes a project ready on our board: the `board_project` row plus the repo's `.aiboard/appsettings.json`. `start.ps1` calls it, so a new user never runs it by hand.
- **`QUICKSTART.md`** (root, short) takes a fresh clone to a board where an agent moves a card.
- Claude runs on the owner's subscription token from `%USERPROFILE%\.aiboard\claude.env`, outside the repo, never printed.
- **CI** runs Postgres + Flyway, so DB tests run instead of silently returning; plus the Playwright suite and a scripted QUICKSTART smoke.
- **Proof (owner, manual, Windows):** a fresh clone reaches a working board by following QUICKSTART literally. Procedure:
  1. Commit B7. In the main repo stop the API and workers, then `docker compose down` (data stays in the `task-board_pgdata` volume). The compose file pins container names, so two stacks can't run at once.
  2. `git clone C:\Users\Nicho\Documents\task-board $env:TEMP\aiboard-qs; cd $env:TEMP\aiboard-qs`. The clone gets its own empty volume (`aiboard-qs_pgdata`).
  3. Follow QUICKSTART word for word. Screenshots: the board with the new card in **Backlog**; the card in **Designed** after **Send to design** (stub agent), with the time it took.
  4. Optional: QUICKSTART's "Real agents" section with the Claude token; a second card reaches **Designed** through Claude.
  5. Ctrl+C. `docker compose down -v` in the clone. Back in the main repo: `docker compose up -d postgres`.
- **Proof (automated):** CI job `quickstart-smoke` runs `pwsh scripts/start.ps1 -Smoke` on a fresh Ubuntu runner: empty DB → migrate → API → `init` → a card created and sent to design through the API → worker (stub) → card in **Designed**.
- `dotnet test` (worker and API, with `AIBOARD_TEST_REQUIRE_DB=1`), `npm run build`, `npm run test:e2e` pass locally and in CI.

## What exists today (evidence)

| Piece | State | Evidence |
|---|---|---|
| Local start | Manual: compose, `npm run build`, API with env vars, worker with env vars | `docs/WebBoard.md` "Run it locally", "Run agents against it" |
| Start scripts | Deleted by B2 (`run_once.ps1`, `run_polling.ps1`, `local-secrets.ps1`, `migrate.ps1`). Left: sandbox build scripts, `check-cli-versions.ps1`, `smoke-opencode.ps1`, `test-sandbox.ps1` | `scripts/` |
| `init` | Deleted by B2 (GitHub templates). Placeholder text in `Readme.md` 302, `Agent.md` 99 and 863, `CONTRIBUTING.md` 5 | |
| Project creation | API `POST /api/projects` (slug check). UI: only `FirstProject` when there are **zero** projects; no way to add a second | `BoardApi.cs` 51-62; `web/src/App.tsx` 92, 107-135 |
| Worker config | Layers: exe-dir `appsettings*.json` (`AgentExecutor: stub`, compose DB connection) < `cwd/.aiboard/appsettings*.json` < `cwd/appsettings*.json` < `--config` < env < CLI | `Program.cs` 34-102; `TaskBoard.Worker/appsettings.json` |
| Worker requires | `DbBoard:Project` and `Database:ConnectionString` for every mode except help (B2 decision 4); `--board-id` defaults to the project | `Program.cs`, `StartupConfigValidator` |
| Missing project | Not checked. A typo polls an empty project forever | — |
| API config | `appsettings.json`: `Urls` `127.0.0.1:5080`, DB, `WorkflowConfigPath: ../../../workflow.steps.json`. Dev login: Development + `CloudflareAccess:DevUser`; `DevKey` random per run unless set; URL logged as a warning | `TaskBoard.Api/appsettings.json`; `TaskBoard.Api/Program.cs` 40, 89 |
| Workflow | One file per process. The API's columns come from its `WorkflowConfigPath`; the worker reads its own. They must match | `WorkflowColumns` |
| Claude auth (worker) | Per-run copy of host `~/.claude/` + `~/.claude.json` | `DockerClaudeMountBuilder` 55, 73-160 |
| Claude auth (spike 0.1) | `claude setup-token` → `%USERPROFILE%\.aiboard\claude.env` = `CLAUDE_CODE_OAUTH_TOKEN=…`; `docker run --env-file`; no `~/.claude` mount; refuse a file with `ANTHROPIC_API_KEY` | `spikes/phase0/claude/run.ps1`, `spikes/phase0/README.md` |
| Docker command log | `DockerClaudeAgentExecutor` logs the full `docker` argument list at Debug (96) | So the token must never be an `-e` argument |
| Sandbox image | `scripts/build-sandbox.ps1` → `aiboard-agent-sandbox:latest` | |
| CI | One job: restore, build, test. No Postgres, so every DB test returns early and passes | `.github/workflows/ci.yml` |
| DB test skip | 8 files catch any connection error and `return` (`TASKBOARD_TEST_PG_CONNECTION` or the compose default) | `DbBoardClientTests`, `PgCardEventsTests`, `CardClaimGuardTests`, `OwnerDecisionTests`, `PgBoardChangesTests`, `StepLoopRunnerTests`, `PgRunStoreCandidateUniqueIndexTests`, `ApiTests.DbUpAsync` (220) ; B6 adds `Helpers/TestDb.cs` |
| Compose | Fixed `container_name`s (`aiboard-postgres`, `-migrate`, `-grafana`); Flyway image `redgate/flyway:latest` | `docker-compose.yml` |

## Design

### Owner flow (what QUICKSTART teaches)

```
git clone … ; cd task-board
git init C:\code\practice ; git -C C:\code\practice commit --allow-empty -m start
pwsh scripts/start.ps1 -Workspace C:\code\practice
  → prereqs ok → Postgres up → migrations → UI built → API up → init "practice" → worker polling (stub)
  → prints  Board: http://127.0.0.1:5080/dev-login?key=…   (opens the browser)
New card → Add to backlog → Send to design → card lands in Designed within seconds
```

### `scripts/start.ps1` (new, PowerShell 7, `#Requires -Version 7`)

PowerShell 7 runs on Windows, Linux and macOS, so one script serves the owner and CI. No bash twin.

Parameters:

| Param | Default | Meaning |
|---|---|---|
| `-Workspace <path>` | none | Repo the agents work on. Without it: database + API only, no worker |
| `-Project <slug>` | `DbBoard.Project` from `<Workspace>/.aiboard/appsettings.json`, else the folder name made into a slug | Board project |
| `-Executor <key>` | `stub` | `AgentExecutor` for the worker: `stub`, `docker-claude-cli`, `docker-codex`, `docker-opencode`, `docker-claude-qwen` |
| `-Workflow <file>` | `workflow.steps.json` (repo root) | Passed as an absolute `WorkflowConfigPath` to **both** API and worker |
| `-DevUser <email>` | `owner@local` | Dev-login user |
| `-Grafana` | off | Also `docker compose up -d grafana` |
| `-NoBrowser` | off (on when `$env:CI`) | Don't open the board |
| `-Smoke` | off | Scripted proof; see below |

Steps, in order. Each prints one line; a failure prints what to do and exits 1.
1. **Prereqs:** `git`; `docker info` (Docker running); `dotnet --list-sdks` has 10.x; `node --version` ≥ 22. Messages name the download page.
2. **Database:** `docker compose up -d postgres`, then `docker compose run --rm migrate`. On failure print the last 20 lines. If compose reports the container name is taken, say: "Another aiboard stack is running. Stop it there with `docker compose down`."
3. **UI:** `npm ci` in `web/` when `node_modules/.package-lock.json` is missing or older than `package-lock.json`. `npm run build` when `lambda/src/TaskBoard.Api/wwwroot/index.html` is missing or older than the newest file under `web/src`, `web/index.html`, `web/package-lock.json`.
4. **Build:** `dotnet build lambda/src/TaskBoard.Api` and `lambda/src/TaskBoard.Worker` (`-c Debug --nologo -v q`). Not the whole solution: tests are slow to build and not needed to run.
5. **Init** (only with `-Workspace`): `dotnet run --no-build --project lambda/src/TaskBoard.Worker -- --mode init --project <slug> --workspace <path>`. Idempotent.
6. **API:**
   - Stale API: `$HOME/.aiboard/run/api.pid`. If that process is alive and is `dotnet`, stop it. If port 5080 is still taken, exit with "Port 5080 is in use."
   - Generate a dev key (32 hex, `RandomNumberGenerator`).
   - `Start-Process dotnet run --no-build --no-launch-profile --project lambda/src/TaskBoard.Api` with env `ASPNETCORE_ENVIRONMENT=Development`, `CloudflareAccess__DevUser`, `CloudflareAccess__DevKey`, `WorkflowConfigPath`. Output to `$HOME/.aiboard/logs/api-{yyyyMMdd-HHmmss}.log`. Write the PID file.
   - Wait for `GET /healthz` (60 s; on timeout print the log tail).
   - Print `Board: http://127.0.0.1:5080/dev-login?key=…` and the log path. Open it unless `-NoBrowser`.
7. **Worker** (only with `-Workspace`):
   - `-Executor docker-claude-cli`: if `docker image inspect aiboard-agent-sandbox:latest` fails, run `scripts/build-sandbox.ps1`. If neither `$HOME/.aiboard/claude.env` nor a host Claude login (`$HOME/.claude.json`) exists, exit with the token steps from QUICKSTART. Never read or print the token.
   - Foreground: `dotnet run --no-build --project lambda/src/TaskBoard.Worker -- --mode polling --workspace <path> --config <path>/.aiboard/appsettings.json` with env `AgentExecutor`, `WorkflowConfigPath`. The working directory stays the task-board root, so a target repo's own `appsettings.json` is never merged into the worker's config.
   - Without `-Workspace`: print "No workspace given: the board runs without agents. Press Ctrl+C to stop." and wait on the API process.
8. **Stop:** Ctrl+C reaches the worker (first press: finish the current card; second: force). `finally` stops the API process and deletes the PID file. Postgres keeps running (`docker compose stop` to stop it; QUICKSTART says so).

`-Smoke` (CI and local check):
- Workspace = a new temp git repo with one empty commit; project `smoke-{6 hex}`; executor `stub`; no browser.
- Runs steps 1–6 (init included), then through the API with the dev cookie (`aiboard_dev` = the key) and `Origin: http://127.0.0.1:5080`: `POST /api/projects/{p}/cards` (title "Smoke"), `POST …/{id}/move` to `Ready for Design`.
- Worker: `--mode agent --card-id {id}` (one run, exits).
- `GET …/{id}` until `column == "Designed"` (90 s). Prints PASS/FAIL with the column seen.
- Cleanup: delete the project's cards and the project (`docker compose exec -T postgres psql …`; runs cascade by B6), the temp repo and its worktrees folder; stop the API. Exit 0 on PASS.

### `--mode init` (worker, new `Processing/InitRunner.cs`)

```
aiboard --mode init --project <slug> --workspace <repo> [--name "<display name>"] [--force]
```

- **Runs before the host is built** (no DI, no Docker probe): in `Program.cs` right after `ValidateKnownFlags`. Returns the exit code. Signature with test seams: `InitRunner.RunAsync(IConfiguration config, TextWriter output, CancellationToken ct) → Task<int>`.
- Steps:
  1. `--project` → `ProjectSlug.IsValid` (B6). Invalid → "Project id must be lowercase letters, digits and dashes (e.g. my-app)." exit 1.
  2. `--workspace` → `git -C <path> rev-parse --show-toplevel`, then `git rev-parse HEAD`. Not a repo → exit 1. No commit → exit 1 with `git commit --allow-empty -m start`. Use the top-level path from here on.
  3. Open `Database:ConnectionString`. Unreachable → exit 1: "Postgres is not reachable at {Host}:{Port}/{Database}. Start it: `docker compose up -d postgres` then `docker compose run --rm migrate`." Print host, port and database only, never the password.
  4. `board_project` missing → "Run the migrations: `docker compose run --rm migrate`." exit 1.
  5. `INSERT INTO board_project (project_id, name) VALUES ($1,$2) ON CONFLICT DO NOTHING`. Print "Created project {id}" or "Project {id} already exists". `--name` defaults to the id.
  6. `<repo>/.aiboard/appsettings.json`: read it if present (`JsonNode`), set `DbBoard.Project`, keep every other key. If it names a different project and there is no `--force` → exit 1 naming both. Write UTF-8 without BOM, LF, indented.
  7. Print next steps:
     - "Keep `.aiboard/` out of git except this file:" plus the three `.gitignore` lines from `memory-bank/techContext.md` (printed, not written).
     - "Start agents: `pwsh scripts/start.ps1 -Workspace {repo}`".
- The project's workflow is the installation's (`-Workflow` in `start.ps1`); `init` copies none. One workflow for all projects until a later phase stores it per project.
- `CliDefinitions`:
  - `--project` → `DbBoard:Project` (useful in every mode; `--board-id` still defaults to it).
  - `--name` → `InitProjectName`.
  - `--force` → `Force`, bare boolean flag.
  - Help: an `init` usage line; mode list "agent, polling, metrics, validation, diagnose, init". Update the unknown-mode message (`Program.cs` 972).

### Project must exist (`Processing/ProjectGuard.cs`, new)

- `ProjectGuard.CheckAsync(NpgsqlDataSource, ProjectKey, ct) → string?` (null = ok, else the message).
- Called in `Program.cs` after the Postgres prerequisite check, for agent, polling, diagnose, metrics, validation.
- Missing → log error, exit 1: "Project '{id}' is not on the board. Create it: `aiboard --mode init --project {id} --workspace <repo>`, or **New project** on the board."

### Claude subscription token (worker)

- **`DockerClaudeAgentOptions.TokenFile`** (string?, default `{UserProfile}/.aiboard/claude.env`). Token mode = the file exists. Set `""` to force the host-login copy.
- **Startup check** where `DockerClaudeAgentExecutor` is registered (`Program.cs`): in token mode, the file must contain a non-empty `CLAUDE_CODE_OAUTH_TOKEN=` line and no `ANTHROPIC_API_KEY`. Otherwise refuse to start. The message names the path and the rule, never the content. Info log once: `Claude auth: token file {path}` or `Claude auth: host login copy (~/.claude)`.
- **`DockerMountContext.EnvFiles`** (new `List<string>`). `DockerClaudeMountBuilder.BuildAsync` in token mode: add the file to `EnvFiles`, skip `AddCredentialMount` and the `.claude.json` staging. HOME stays `/home/agent`. Spike 0.1 ran with no Claude config in the container; if a real run shows onboarding prompts, stage a synthetic config the way `DockerClaudeQwenMountBuilder.StageClaudeConfigDirAsync` does.
- **`DockerClaudeAgentExecutor.BuildDockerArgumentList`:** `--env-file {path}` per entry. The token never appears in arguments or logs.
- Codex, OpenCode and Claude→Qwen are unchanged.

### Web (`web/src/`)

- **New project from the board.** Topbar: a "New project" link (`#/new`) after the project picker, not a `<select>` option (changing a select with arrow keys would navigate).
  - `FirstProject` becomes `NewProject({ first })`. Heading "Start with a project" (first) or "New project"; a Cancel link back when not first.
  - The error line gets `role="alert"`.
  - On success, select the new project.
- **Empty-board hint** (`Home.tsx`, when the project has no cards at all), ≤ 60 words:
  > No cards yet. Add one with **New card**. Agents start on this project once a worker runs for it:
  > `pwsh scripts/start.ps1 -Workspace <path to the repo> -Project {id}`
- No API change (`POST /api/projects` exists; B6 moved its slug rule to `ProjectSlug`).

### Compose (`docker-compose.yml`)

- Pin Flyway: `redgate/flyway:latest` → the major tag in use (check with `docker run --rm redgate/flyway:latest version`), so CI and a fresh clone migrate the same way.
- Keep the fixed container names (decision 8).

### CI (`.github/workflows/ci.yml`)

Actions pinned by commit SHA with a version comment, as today. Postgres via the same compose file QUICKSTART uses, not a `services:` block: one path to keep working.

- **`build-and-test`** (existing):
  - env `AIBOARD_TEST_REQUIRE_DB: "1"`.
  - Before restore: `docker compose up -d postgres` and `docker compose run --rm migrate`.
  - Then restore, build, test as now.
- **`web-e2e`** (new): checkout, setup-dotnet 10, setup-node 22, compose up + migrate. In `web/`: `npm ci`, `npx playwright install --with-deps chromium`, `npm run test:e2e`. On failure, upload `web/playwright-report` and `web/test-results`.
- **`quickstart-smoke`** (new): checkout, setup-dotnet 10, setup-node 22, `pwsh scripts/start.ps1 -Smoke`.

## Tests

### Worker (`lambda/tests/TaskBoard.Worker.Tests/`)

- **`Helpers/TestDb.cs`** (from B6): `TryOpenAsync` throws (with the connection error) instead of returning null when `AIBOARD_TEST_REQUIRE_DB=1`. Convert the other seven DB-test files to call it. Their `if (x is null) return;` lines stay.
- **New `Processing/InitRunnerTests.cs`** (real DB + temp git repos):
  - New project → row created, `.aiboard/appsettings.json` = `{"DbBoard":{"Project":"…"}}`, exit 0.
  - Second run → "already exists", exit 0, file unchanged.
  - Existing file with other keys → keys kept, project set.
  - Existing file naming another project → exit 1, file unchanged; with `--force` → replaced.
  - Invalid slug, not a repo, repo without a commit → exit 1, no row, no file.
  - Unreachable DB (bad port) → exit 1, message has host and port, not the password.
  - Workspace given as a subfolder → file written at the repo top level.
- **New `Processing/ProjectGuardTests.cs`** (real DB): existing → null; missing → message with the init command.
- **`CliDefinitionsTests`:** `--project`, `--name`, `--force` accepted; `--force` bare form normalised; help lists init.
- **`DockerClaudeMountBuilderTests` / `DockerClaudeAgentExecutorTests`:**
  - Token mode: `--env-file {path}` in the args; no `/home/agent/.claude` or `.claude.json` mount.
  - `TokenFile = ""` or file missing: today's mounts.
  - A file containing `ANTHROPIC_API_KEY`, or no `CLAUDE_CODE_OAUTH_TOKEN`, or an empty value → startup validation error naming the path.
  - A captured logger and the argument list never contain the token value (fixture `CLAUDE_CODE_OAUTH_TOKEN=sk-test-SECRET`).

### API (`lambda/tests/TaskBoard.Api.Tests/ApiTests.cs`)

- `DbUpAsync` honours `AIBOARD_TEST_REQUIRE_DB=1` (throws instead of returning false).
- Creating a second project when one exists → 201 (the UI change relies on it; covered if a test exists, else add).

### Playwright (`web/e2e/projects.spec.ts`, new)

- With one seeded project: Tab to **New project**, Enter; type a name; the short name shows; Enter creates it. The URL is `#/p/{slug}`, the picker shows it, and the empty-board hint contains `-Project {slug}`. The test deletes the project it made (pg).
- A duplicate name → the error is in `role="alert"`; Cancel returns to the previous project.
- axe WCAG 2.1 AA on the form and the empty board, light and dark (`emulateMedia({ colorScheme: "dark" })`).
- `@phone`: the topbar doesn't scroll sideways (`scrollWidth <= innerWidth`); the form is usable.
- Existing specs keep passing (`home.spec.ts` "an empty queue says so…": the hint shows only when the project has no cards at all).

### Scripts

- `start.ps1 -Smoke` is the test; CI runs it on Ubuntu. Finish runs it on Windows too.

## Docs

- **`QUICKSTART.md`** (new, root, about 100 lines):
  1. What you get (3 lines).
  2. Prerequisites: Windows 11 (or Linux/macOS), PowerShell 7, Docker Desktop running, .NET 10 SDK, Node 22+, Git. Links.
  3. Clone and `cd`.
  4. A practice repo: `git init C:\code\practice`; `git -C C:\code\practice commit --allow-empty -m start`. Or use a real repo.
  5. `pwsh scripts/start.ps1 -Workspace C:\code\practice`: what each line means; the first run takes a few minutes (npm, build, images). The browser opens the board.
  6. First card: **New card** → **Add to backlog** → **Send to design**. A practice agent (stub) moves it to **Designed** in seconds. That is the whole loop.
  7. Real agents (Claude):
     - `pwsh scripts/build-sandbox.ps1` (or let `start.ps1` do it).
     - `claude setup-token` (browser login), then save the token **outside the repo**: `%USERPROFILE%\.aiboard\claude.env` with one line `CLAUDE_CODE_OAUTH_TOKEN=<token>`. Never commit, paste or share it. No `ANTHROPIC_API_KEY` (that bills the API, not your plan).
     - Restart with `-Executor docker-claude-cli`.
  8. Your own project: `pwsh scripts/start.ps1 -Workspace C:\code\my-app` (init runs itself; add the printed `.gitignore` lines). A second project can also be made with **New project** on the board.
  9. Stop: Ctrl+C once (finish the card), twice (now). `docker compose stop` stops Postgres.
  10. Troubleshooting table: Docker not running; "container name already in use" (another stack); port 5080 or 5432 in use; migrations fail; "Project … is not on the board"; Claude "not logged in" (token file); where the API log is.
  11. Next: `docs/WebBoard.md`.
- **`Readme.md`:** Quick Start (302) becomes the one command plus a link to QUICKSTART; add QUICKSTART to the Documentation Index (first row); remove "being rebuilt".
- **`CONTRIBUTING.md`** (5): start with QUICKSTART; tests need `docker compose up -d postgres` + migrate; CI requires the DB.
- **`Agent.md`:** §4 (99) and §11 (863): replace the placeholders with `init`, `start.ps1`, config layering for a project (`<repo>/.aiboard/appsettings.json` via `--config`), and the token file.
- **`docs/WebBoard.md`:** "Run it locally": "Fastest: `pwsh scripts/start.ps1` (see QUICKSTART). By hand:" then today's steps. "Run agents against it": `init` and `--project`.
- **`docs/DockerSandbox.md`:** auth section: token file (preferred) vs host login copy.
- **`.env.example`:** point to `start.ps1` and `init`; keep the keys.
- **`memory-bank/techContext.md`:** Local Execution: `start.ps1` steps and params, `init`, token file, logs/PID under `$HOME/.aiboard/`; CI jobs and `AIBOARD_TEST_REQUIRE_DB`; Flyway pin.
- **`memory-bank/systemPatterns.md`:** component rows `InitRunner`, `ProjectGuard`; Docker Claude section: `TokenFile`, `EnvFiles`, `--env-file`; credential table gains the token-mode row; Web UI: New project + empty-board hint.
- **`memory-bank/productContext.md`:** operator flow step 3 uses `start.ps1`.
- **`docs/Roadmap.md`:** mark B7 done after the owner proof.
- QUICKSTART is a root file, not `docs/`; it still gets a README index row. No Decisions entry unless the owner overrides a default (D10 already covers the token file).

## Order of work

No Step −1 (no migration). Two executors in parallel, disjoint files:

- **Executor A (worker):**
  - `lambda/src/TaskBoard.Worker/` (`InitRunner`, `ProjectGuard`, `CliDefinitions`, `Program.cs`, Claude token file)
  - `lambda/tests/` (all, including `TestDb` and the API test helper)
  - `.env.example`
- **Executor B (scripts, CI, web, docs):**
  - `scripts/start.ps1`, `docker-compose.yml`, `.github/workflows/ci.yml`
  - `web/` (UI + `projects.spec.ts`)
  - `QUICKSTART.md`, `Readme.md`, `CONTRIBUTING.md`, `Agent.md`, `docs/` (except `docs/plans/`), `memory-bank/`
  - B writes `start.ps1` against the `init` contract above.

**Finish (B, after A):** full `dotnet build` + `dotnet test` with `AIBOARD_TEST_REQUIRE_DB=1`, `npm run test:e2e`, `pwsh scripts/start.ps1 -Smoke` on Windows (uses the dev DB; the smoke project is deleted), push a branch and see the three CI jobs pass. Then the owner proof.

**Model:** Sonnet for both. A: config layering, early-exit `init`, and the token-file safety rules. B: a cross-platform script with process lifecycle and CI wiring; QUICKSTART must match the script exactly, so the same executor writes both. Haiku would save little: the only mechanical part is the seven-file `TestDb` conversion.

## Risks

- **Fixed container names.** The proof needs the main stack down first; QUICKSTART's troubleshooting covers the error. Removing `container_name` would allow parallel stacks but renames the owner's running containers; not worth it now.
- **Windows-only issues untested in CI.** Ubuntu runners can't run Linux containers on Windows, so the smoke is Linux only. The owner proof and Finish's Windows smoke cover Windows.
- **Token exposure.** `docker inspect` on a running agent container shows its env, so anyone with Docker access on this machine can read the token. Same exposure as today's `~/.claude` copy. Phase 3 (hardened containers, credential handling).
- **Agent containers can reach Postgres** (Roadmap open item; `NetworkMode=host`, dev password). Unchanged. QUICKSTART says the password is for local use only.
- **Orphaned API after a hard kill.** The PID file stops it on the next start.
- **Practice repo without `origin`.** Fetch failures are warnings (`AgentRunner` 2902); design is `discard`. The smoke and the proof exercise it.
- **Dev-login key in the console.** Local only, same as the API's own log line today.
- **CI time.** Playwright install plus e2e adds a few minutes; jobs run in parallel.
- **B6 churn.** `ProjectSlug`, `ProjectKey` and `TestDb` come from B6. Start B7 after B6's build is green.

## Deferred

- API and worker in containers (compose profile). They drive Docker and git worktrees on host paths; Phase 4 (worker pool) revisits.
- Per-project workflow stored in the DB; per-project worker settings in the UI.
- Running several projects from one `start.ps1` call.
- A bash twin of `start.ps1`.

## Owner decisions (defaults chosen; say if you want otherwise)

1. **One script, PowerShell 7 (`pwsh scripts/start.ps1`).** It runs on Windows, Linux and macOS, so CI uses the same script. No bash version.
2. **API and worker run on the host with `dotnet`; only Postgres (and optional Grafana) run in Docker.** The worker drives Docker and git worktrees on host paths.
3. **`init` is a worker mode** (`--mode init --project … --workspace …`). It creates the board project and writes only `DbBoard.Project` into the repo's `.aiboard/appsettings.json`. `start.ps1` calls it, so you never run it by hand.
4. **One workflow for all projects** (`workflow.steps.json` by default), passed by `start.ps1` to both API and worker so their columns always match.
5. **`start.ps1` uses the stub agent unless you pass `-Executor`.** The first run shows the loop with no logins; `-Executor docker-claude-cli` for real work (builds the image if missing).
6. **Claude uses `%USERPROFILE%\.aiboard\claude.env` automatically when it exists,** else today's copy of your `~/.claude` login. A token file with `ANTHROPIC_API_KEY` is refused. The token is never printed or passed on a command line.
7. **The board gets a "New project" link** and an empty-board hint with the start command. Today only the very first project can be made in the UI.
8. **Fixed compose container names stay.** Two stacks can't run at once; the proof stops the main one first.
9. **CI runs DB tests for real** (failing, not skipping, when Postgres is missing), the Playwright suite, and the scripted QUICKSTART smoke.
10. **A worker for a project that isn't on the board refuses to start,** with the `init` command in the message.

## Decisions from the plan review (binding; they override anything above)

1. **`TokenFile` moves out of B7 into a follow-up (B7b), for an owner decision.** The reason is the security trade-offs:
   - An env var is inherited by every agent subprocess and shows in `/proc/*/environ`.
   - The setup token is long-lived.
   - Network egress is still open.

   B7 keeps today's staged `~/.claude` copy. B7b must use an allowlist (only `CLAUDE_CODE_OAUTH_TOKEN`), validate the file on each run, strict-format it, redact it from logs/events/evidence, and pass a required real token-mode run. B7 writes those requirements into `docs/Roadmap.md` as B7b, plus a line in the final report.
2. **Also deferred (not needed for the proof):**
   - the New project link and `projects.spec.ts`
   - the empty-board hint
   - `-Grafana`, `-Workflow`, `--name`
   - `.env.example` changes
   - the `Agent.md` rewrite beyond removing stale setup text

   B7 has no web UI change, so no Playwright spec is added. The existing e2e suite must stay green.
3. **Loopback only:**
   - `docker-compose.yml` publishes `127.0.0.1:5432:5432` and `127.0.0.1:3000:3000`.
   - `start.ps1` starts the API with child env `Urls=http://127.0.0.1:<port>` and clears `ASPNETCORE_URLS`, `DOTNET_URLS` and `URLS` for that child.
4. **No `--config <workspace>/.aiboard/appsettings.json`.** `start.ps1` reads only `DbBoard.Project` from that file (`ConvertFrom-Json`) and passes `--project <slug>`. Add a `--project` CLI flag mapped to `DbBoard:Project` if none exists. A target repo's tracked config must never set worker security options through `start.ps1`.
5. **Process lifecycle:**
   - Build first. Start the API from its built binary (`lambda/src/TaskBoard.Api/bin/Debug/net10.0/aiboard-api[.exe]`) with `-WorkingDirectory lambda/src/TaskBoard.Api`. Record the PID and its start time; the stale check compares both.
   - Run the worker from its built binary too, so no launch profile applies.
   - Ctrl+C:
     - The worker runs in the foreground of `start.ps1`'s console (or via `Start-Process -PassThru -NoNewWindow`, then waited on).
     - The `finally` block waits for the worker to exit, then stops the API, but only if this script started it.
     - Document the behaviour and add a manual Windows check to Finish.
6. **Second start:** if `/healthz` answers and the PID file is live, reuse the API, print "Board already running at …", and do not stop it on exit.
7. **`-Port`** (default 5080). `-Smoke` uses 5098 and never touches a running dev API.
8. **Dev key:**
   - The API does not log the key when `CloudflareAccess:DevKey` comes from config. Executor A owns `TaskBoard.Api/Program.cs` for this.
   - `start.ps1` passes the key by `Start-Process -Environment` (pwsh 7.4+; `#Requires -Version 7.4` and a prereq check), never as a script-level `$env:` var.
   - Prune API logs older than 7 days.
9. **Git identity:** the smoke uses `git -c user.name=aiboard -c user.email=aiboard@localhost`. QUICKSTART gets a troubleshooting row for missing git identity.
10. **Init:** check the file conflict first, then insert the project row. Skip the write when the value is already equal. Parse JSON with comments and trailing commas allowed; refuse with a clear message if it still fails.
11. **Paths:** `start.ps1` runs `Resolve-Path` on `-Workspace` (and any path) before passing it.
12. **The smoke follows the QUICKSTART path:**
    - Start a background polling worker.
    - Create a card and send it to design.
    - Wait for Designed (timeout 120 s).
    - Stop the worker.
    - Cleanup in `finally` runs on failure too.
13. **CI:**
    - `timeout-minutes` on each job.
    - `web-e2e` runs `dotnet build lambda/src/TaskBoard.Api` before e2e.
    - `quickstart-smoke` uploads the API log on failure.
    - Finish budgets for Linux path and case fixes in the DB tests now that they run. Nothing is pushed, so CI is checked by reading the YAML plus `act`, if available; otherwise state that it is unverified.
14. **Slug from the folder name:** lower-case it, turn other characters into `-`, collapse repeated dashes, trim dashes, cap at 63 characters, and error if empty. It must match `^[a-z0-9][a-z0-9-]{0,62}$`. Print the project and workspace at start.
15. **Always run `npm run build`** (no staleness check).
16. **QUICKSTART:**
    - Name the worktree folder (`<repo>-worktrees` beside the repo).
    - Say `start.ps1` and QUICKSTART are for a source clone.
    - The owner proof is a fresh clone, not a fresh machine (caches and prereqs exist).
17. **B6 dependencies** (`ProjectSlug`, `ProjectKey`, cascade): re-check them against B6's "Decisions from the plan review" before Step 0.

# Tech Context

## Technology Stack

### Core
| Layer | Technology | Notes |
|-------|------------|-------|
| Language | C# / .NET 10 | Orchestrator, worker, API |
| Web API | ASP.NET Core minimal API (`TaskBoard.Api`) | Access JWT via `Microsoft.IdentityModel.JsonWebTokens` 8.0.1 |
| Web UI | React 19 + TS + Vite (`web/`) | Node 22+; builds into API `wwwroot` |
| UX tests | Playwright 1.65 + `@axe-core/playwright` + `pg` (`web/e2e/`) | `npm run test:e2e`; needs local Postgres |
| Agent executors | Claude CLI / Codex CLI in Docker only | `docker-claude-cli` (alias `claude-cli`), `docker-codex`, `docker-claude-qwen` (local Qwen, D16); see systemPatterns → Agent Executor Pattern |
| Board | Postgres board (`BoardProvider=db`, only board) | `DbTaskBoardClient`; GitHub is only a git remote |
| Git isolation | Git worktrees | `GitWorkspaceManager` |
| Sandbox images | `aiboard-agent-sandbox:latest` (Claude + Qwen), `aiboard-codex-sandbox:latest` | Dockerfiles `docker/agent-sandbox/`, `docker/codex-sandbox/`; Claude: `node:24-bookworm-slim` + CLI, git, ripgrep, curl, CA certs; user `agent` |
| Workflow config | `workflow.steps.json` (API default), `workflow.classic.json` | `WorkflowConfigPath` (env or `--workflow-config`) |
| Example workflows | `workflow.simple.example.json`, `workflow.story-decomposition.example.json` | Reference only |

- Sandbox build args: `BASE_IMAGE`, `AGENT_UID`, `AGENT_GID`, `CLAUDE_CLI_VERSION`. Build: `scripts/build-sandbox.ps1`, `scripts/build-codex-sandbox.ps1` or compose profiles.
- Project tooling = overlay images (docs/ProjectOverlays.md). Overlay images must not set `GIT_CONFIG_COUNT`: the worker sets it for `safe.directory`.

### Board and executor selection
- `BoardProvider` unset|`db` → `DbTaskBoardClient`; `DbBoard:Project` + `Database:ConnectionString` required in every mode; any other value → startup error.
- `AgentExecutor` modes (stub | Docker), removed values/flags/config: see systemPatterns → Agent Executor Pattern.

## Development Environment
Windows 11, PowerShell 7, VS Code; tools: dotnet, node, docker, git.

### Local Execution
- Config: `appsettings*.json`, `.aiboard/`, env (`DbBoard__Project`, `Database__ConnectionString`, `WorkflowConfigPath`, `AgentExecutor`); template `/.env.example`.
- Worker config precedence (low → high): exe-dir `appsettings.json` < `appsettings.{Env}.json` < `appsettings.user.json` < cwd `.aiboard/appsettings.json` < cwd `.aiboard/appsettings.user.json`
  < `--config` < env vars < CLI args. The cwd's own `appsettings*.json` is NOT loaded.
- `ConfigLayerGuard` runs before those `.aiboard/` files load and before `Mode=init`: tracked `.aiboard/appsettings.json` may set only `DbBoard:Project|ProjectName`, `PollIntervalSeconds`, `GitTimeoutSeconds`;
  `.aiboard/appsettings.user.json` gets the same allowlist when git tracks it or does not ignore it; git unable to say → fail closed. Refusal: stderr names file + key (never values), exit 1.
  Residual: tracked `.aiboard/workflow.json` still picks roles/tools/prompts/checks.
- Canonical target-repo `.gitignore`: `.aiboard/*`, `!.aiboard/workflow.json`, `!.aiboard/appsettings.json` (a renamed workflow file needs its own `!.aiboard/<name>.json`).
- Help prints only on explicit help flags. Unknown flags rejected by `CliDefinitions.ValidateKnownFlags`; typo hints map `--validate|--validation|--metrics|--polling|--agent|--diagnose|--diagnostic|--help-me`.

#### `scripts/start.ps1` (source clone; doc QUICKSTART.md)
- `pwsh scripts/start.ps1 [-Workspace <repo>] [-Project <slug>] [-Executor stub|docker-claude-cli] [-DevUser <email, default owner@local>] [-Port 5080] [-NoBrowser] [-Smoke] [-WorkerOnly]`; `#Requires -Version 7.4`.
- Steps: prereqs (git, docker, dotnet 10, node 22) → `docker compose up -d postgres` + `db-password.ps1 ensure` + `run --rm migrate` → `npm ci` (if lock newer) + `npm run build` → `dotnet build` API+worker
  → `aiboard --mode init --project --workspace` → API → worker. With `-Workspace` it also runs `egress-proxy.ps1 up`.
- `-WorkerOnly` (needs `-Workspace`, not with `-Smoke`): no UI/API build, no host API; skips migrate when the `aiboard-api` container runs (normal path only warns). Pair with `board.ps1 up`.
- Project slug: `-Project`, else `DbBoard.Project` from `<ws>/.aiboard/appsettings.json`, else folder name slugged (`^[a-z0-9][a-z0-9-]{0,62}$`). Worker gets `--project`, never `--config` of the target repo.
- Processes: built binaries (`bin/Debug/net10.0/aiboard-api`, `aiboard`), cwd = API dir / repo root; child env only (`Start-Process -Environment`): `Urls=http://127.0.0.1:<port>`,
  `ASPNETCORE_URLS`/`DOTNET_URLS` cleared, `CloudflareAccess__DevUser/DevKey`, absolute `WorkflowConfigPath`.
- API record `~/.aiboard/run/api-<port>.json` (pid, start time, dev key); live + healthy → reused (skips UI/API build), not stopped on exit. Logs `~/.aiboard/logs/` (pruned > 7 d).
- Ctrl+C: worker finishes its card, then the script stops the API only if it started it.
- `-Smoke`: port 5098, temp git repo, stub, background polling worker; card Backlog → Ready for Design → Designed via API (dev cookie), 120 s; cleanup (project rows, temp repo, API) in `finally`; exit 0 = PASS.
- Manual worker: `dotnet run --project lambda/src/TaskBoard.Worker -- --mode agent --card-id N --project <slug> --workspace .` (docs/WebBoard.md).
- Always-on board: `pwsh scripts/board.ps1 up|down|status` (systemPatterns → Board in Docker; docs/WebBoard.md → Publish it).

#### CI
- `.github/workflows/ci.yml`, every job `timeout-minutes: 30`:
  - `build-and-test`: compose Postgres + migrate, creates `aiboard_test`, `AIBOARD_TEST_REQUIRE_DB=1` (DB tests fail, not skip); brings the egress proxy up, builds both sandbox images, `AIBOARD_TEST_REQUIRE_DOCKER=1`;
    writes a fake `claude.env` (`AIBOARD_CLAUDE_TOKEN_FILE`, 0644) so `up` starts the gateway; checks tool-service hardening and networks after `up`.
  - `web-e2e`: API pre-built, creates `aiboard_test`, Playwright, uploads report on failure.
  - `board-image`: builds `aiboard-api:local`, runs base + overlay `api` with dummy `board.env` (health, 401s, no dev cookie, non-root, read-only, no published port); `board.ps1 -ValidateOnly` refusal matrix.
  - `quickstart-smoke`: `start.ps1 -Smoke`.
- `.github/workflows/codeql.yml`: CodeQL (`actions`, `csharp`, `javascript-typescript`, build-mode none) on PRs/pushes to `mainline` + weekly; ruleset "Mainline" requires it (blocks on error / high+ security alerts).
- Merges: squash only.

#### DB password (D22)
- Owner file `~/.aiboard/db-password` (`AIBOARD_DB_PASSWORD_FILE` overrides): 43 base64url chars, no BOM/newline; Linux file 0644; a folder the script creates is 0700, an existing one keeps its mode.
- `scripts/db-password.ps1 ensure|rotate|status|validate`; `start.ps1` and `board.ps1 up` call `ensure`.
- A hand-run `docker compose run --rm migrate` needs `ensure` first (missing file → Docker makes a folder; the Flyway entrypoint stops naming `/run/secrets/db_password`).
- Postgres `POSTGRES_PASSWORD: aiboard` only seeds a new volume. .NET tests and Playwright (`web/e2e/fixtures.ts`) read the owner file unless `TASKBOARD_TEST_PG_CONNECTION` is set.
- Resolution order, validation, compose secret, script internals: systemPatterns → DB password.

#### Compose
- Project `name: task-board`; container names fixed (one stack per machine); run the Docker board from one checkout (its image is built from it). Postgres `restart: unless-stopped`; Flyway `redgate/flyway:13`.
- Postgres (5432) and Grafana (3000) publish on loopback only, both `127.0.0.1` AND `[::1]`. Gotcha: `localhost` resolves to `::1` first on Windows; without the IPv6 bind each new connection waits ~2 s.
- Grafana datasource: fixed uid `aiboard-postgres` + `jsonData.database` (Grafana 13 needs it); `deleteDatasources` in `grafana/provisioning/datasources/aiboard.yaml` replaces one provisioned under another uid.
- PowerShell gotcha: `Set-Content -Encoding utf8NoBOM` is 7-only and 5.1 `>` writes UTF-16; owner-file instructions use `[IO.File]::WriteAllText`.

#### Grafana admin password
- Compose `grafana` pinned by digest (13.4.0), `GF_SECURITY_ADMIN_PASSWORD__FILE=/run/secrets/grafana_admin`; secret `grafana_admin` = `${AIBOARD_GRAFANA_ADMIN_FILE:-~/.aiboard/grafana-admin}`
  (43 base64url chars, no BOM/newline, Linux 0644); sign-up and anonymous off.
- Missing file never falls back to admin/admin: the image's `/run.sh` does `export VAR="$(cat FILE)"`, which swallows a missing file (Docker makes a folder), so compose gives `grafana`
  an entrypoint guard `sh -c '[ -f F ] && [ -s F ] || exit 1; exec /run.sh'` (recheck the entrypoint when the digest changes) and `profiles: ["metrics"]` (bare `docker compose up` skips it).
- Grafana reads the setting only when it creates its DB, so `scripts/grafana-password.ps1 ensure|rotate|status|up [-Container -ComposeProject -Port -SecretPath]` applies the file to an existing one:
  `docker exec -i aiboard-grafana grafana cli admin reset-admin-password --password-from-stdin` with the exact bytes on stdin of one `System.Diagnostics.Process` (never a PowerShell pipe: CRLF),
  then an exact-value HTTP basic sign-in on `127.0.0.1:{Port}/api/user`.
- At most one wrong-password probe per run (lockout); every run prints `(wrong-password sign-ins this run: N)`, N ≤ 1. `ensure` probes the file value first, resets only when it fails.
  `rotate` writes `{file}.new`, applies, checks, then replaces. Refuses a foreign compose project, a folder at the path, a malformed file (never overwritten).
- `up` is the only verb that starts Grafana: `docker compose -p task-board -f docker-compose.yml [-f extra] --profile metrics up -d --no-deps --force-recreate grafana`
  (force-recreate re-reads secrets after a DB-password change; sets `AIBOARD_GRAFANA_ADMIN_FILE` to the checked `-SecretPath`; stops unless `aiboard-postgres` runs and the DB password file is a leaf file;
  `-ComposeFile`/`-NoDatabaseCheck` are test seams). `board.ps1` only prints hints.
- Proof: `scripts/test-grafana-password.ps1` (CI; throwaway containers/ports/secret/project; `GF_SECURITY_DISABLE_BRUTE_FORCE_LOGIN_PROTECTION=true` there only; guard cases + unguarded control, `status` exit codes,
  mode 0644, `up` in a throwaway compose project via an override file).
- Owner steps: `pwsh scripts/grafana-password.ps1 ensure`, `status`, then `up`.

#### Egress proxy and agent services (D21)
- Compose `egress-proxy` (container `aiboard-egress-proxy`, digest-pinned `ubuntu/squid`, `profiles: [agents]` so bare `up` never touches it; `board.ps1` never names it).
- Networks: `aiboard-agents` (internal, no IPv6; services' home, no agent joins it), 16 slot networks `aiboard-slot-01..16` (internal, /28s of 10.213.0.0/24, compose-created; one agent each, leased by the worker;
  CI asserts them and service aliases), `aiboard-egress`; log volume `aiboard-egress-logs`. Slot behaviour: systemPatterns → Agent isolation.
- `pwsh scripts/egress-proxy.ps1 up|reconfigure|rotate|rotate-key|status|check` (called by `start.ps1 -Workspace` and CI):
  - refuses a foreign-project container of that name; validates owner dir `%USERPROFILE%\.aiboard\egress\` (`AIBOARD_EGRESS_DIR`).
  - owner `allowlist.txt`: host names only, ≥2 labels, alphabetic TLD, no IPs/ports/wildcards/bare public suffixes, no Anthropic host (`anthropic.com`/`claude.ai`/`claude.com`), no BOM/NUL.
  - mounts `docker/egress-proxy/` (config from the checkout that ran `up`; `policy-version` = 3); applied version in `/run/aiboard-policy-applied` (entrypoint + after each reload);
    recreate when it differs or is missing; checked per run by `EgressCheck`.
  - `squid -k parse` + `squid -k reconfigure`; rotates the log > 50 MB; attaches `llm-net` when it exists (warning only); then starts `model-gw` (systemPatterns → Model gateway).
- Squid rules (`docker/egress-proxy/squid.conf`): deny manager → CONNECT 443 to `allowlist.txt` + owner list (`dstdomain -n`) → plain HTTP (no CONNECT) port 8080 to `local-models.txt`
  (`llama-server`, `llm-proxy`) for `POST` + `urlpath_regex ^/v1/messages(\?|$)` only → deny all. No `dst` ACLs; healthcheck not logged.
- Shipped allowlist: `.openai.com`, `.chatgpt.com`, `registry.npmjs.org`, `api.nuget.org`, `globalcdn.nuget.org`, `pypi.org`, `files.pythonhosted.org`; no Anthropic (asserted by `EgressProxyConfigTests`).
- Before `docker compose down` of the owner's local-LLM stack: `docker network disconnect llm-net aiboard-egress-proxy`.
- Same script manages the web tool services `tool-gw`, `web-reader`, `searxng` (compose, `profiles: [agents]`); a failure there is a warning. Owner files `~/.aiboard/tools.key` (`AIBOARD_TOOLS_KEY_FILE`),
  `~/.aiboard/web-reader.key` (`AIBOARD_WEB_READER_KEY_FILE`; created when missing, 43-char format). Network `aiboard-tools` created by the script, `aiboard-reader-egress` by compose.
  Test image overrides: `AIBOARD_TEST_TOOL_GW_IMAGE`, `AIBOARD_TEST_READER_IMAGE`, `AIBOARD_TEST_CLAUDE_IMAGE`. Behaviour: systemPatterns → Tool gateway.
- Model gateway owner files: `~/.aiboard/claude.env` (`AIBOARD_CLAUDE_TOKEN_FILE`; read only by `model-gw`), `~/.aiboard/model-gw.key` (`AIBOARD_MODEL_GW_KEY_FILE`). Setup: docs/DockerSandbox.md → Model gateway.
- GPU owner file `~/.aiboard/gpu-hold` (`AIBOARD_GPU_HOLD_FILE`): present = GPU held outside the board (systemPatterns → Resource leases).

#### Scratch test DB
- `pwsh scripts/test-db.ps1 [-Name aiboard_test] [-Reset]` creates + migrates a second database in the live Postgres container (`docker compose -p task-board run --rm --no-deps migrate` against it;
  name `^aiboard_[a-z0-9_]{1,40}$`, never `aiboard`).
- Tests use `aiboard_test` BY DEFAULT: shared helper `lambda/tests/TaskBoard.Worker.Tests/Helpers/TestDatabase.cs` (linked into Api.Tests) and `web/playwright.config.ts` `testDbTarget()`
  (fixtures + the e2e API's `Database__ConnectionString`, always set).
- Env: `TASKBOARD_TEST_PG_DATABASE` (another scratch name); `TASKBOARD_TEST_ALLOW_LIVE_DB=1` (live `aiboard`; throws with PG_DATABASE);
  `TASKBOARD_TEST_PG_CONNECTION` (wins; naming `aiboard` or no database is refused without ALLOW_LIVE_DB, URL form included).
- `ConnectionString` checks once per process: Postgres reachable + database missing, no `flyway_schema_history`, or max successful version ≠ newest `db/migrations/V*.sql` → `TestDatabaseNotReadyException`
  (a `TestDatabaseException`; `FailIfRequired` always rethrows it, so probes FAIL, never skip, whatever `AIBOARD_TEST_REQUIRE_DB` says). Postgres unreachable = quiet skip (fail under REQUIRE_DB).
- Readiness: only socket/timeout/non-Postgres Npgsql errors mean "unreachable" (quiet skip, re-checked after 30 s); any `PostgresException` (28P01, permissions, ...) = not ready;
  `FailIfRequired` also treats 3D000/42P01 as not ready. A failed configuration (bad connection string, missing password file) is kept as `TestDatabaseConfigException` and rethrown on every access.
- Playwright `ensureReady()` does the same on the first seed; Playwright always fails on an unusable DB (reads no REQUIRE_DB).
- Pure helpers `VersionProblem`/`FixCommand` (C# and `playwright.config.ts`): the live or a non-`aiboard_*` name gets the migrate command, never `-Reset`.
- Playwright refuses host/database/user outside `^[A-Za-z0-9_.-]+$` and quotes the password in the API connection string.
- `scripts/test-db-password.ps1` refuses its default container (the live Postgres) outside CI unless `-Container` is passed. `start.ps1 -Smoke` and `board-image` stay on the live name.
  Password always from the owner file.

#### Test switches
- `AIBOARD_TEST_REQUIRE_DB=1`, `AIBOARD_TEST_REQUIRE_DOCKER=1`: fail instead of skip. `AIBOARD_TEST_LIVE_CLI=1`: enables the skip-by-default `DockerCodexAgentExecutorLiveTests`.
- CLI version policy: `CliVersionPolicy.KnownGood`, checked only by parser corpus tests (fixtures `lambda/tests/TaskBoard.Worker.Tests/Fixtures/Cli/{cli}/{version}/`); no startup version check.
- `lambda/tests/TaskBoard.ResourceHolder` (in `task-board.sln`): separate process that holds resource leases, run from its own bin folder by `ResourceKillProofTests`.

### Migration Tooling
- Flyway in Docker; SQL in `db/migrations`, applied via `docker compose run --rm migrate`.
- Chain: V1-V8 queue tables (dropped by V33) → V9 `agent_run` → V10 `step_result` → V11 drop run_log → V12 metrics estimate/indexes/views → V13 session timing → V14 `failure_reason`
  → V15 run tables rebuilt per key → V16 metrics views → V17-V22 candidate/slot/usage/reliability/resource metrics → V23 `card_dependency_wait` → V24 rerun-cache columns → V25 `v_cache_hit_rate`
  → V26 DB board tables (`board_project`, `board_card`, `board_comment`, `board_card_dependency`) → V27 `board_comment.author_kind`
  → V28 `task_step`/`step_attempt`/`step_evidence` + `board_card.approval_mode`/`contract_status` → V29 `task_step.rework_round` → V30 `card_question`
  → V31 `board_card.claim_token`/`claim_expires_utc` → V32 `board_card_changed` notify trigger → V33 queue tables dropped → V34 `card_event` run log (drops `author_kind`)
  → V35 `claimed_by`/`claimed_at_utc`/`claimed_column` → V36 typed card data (`card_type`/`priority`/`estimate` columns, `card_section` + hash trigger; labels/fields and marked body text converted)
  → V37 run tables keyed by `project_id` (FK cascade; views recreated) → V38 `board_card.column_entered_utc` (backfilled from `updated_at_utc`; trigger sets it on moves only; `NOW()` = tx start)
  → V39 UI notify triggers (`aiboard_ui`) → V40 parent notify + `OLD.* IS DISTINCT FROM NEW.*` guards → V41 `untrusted` flags (`card_section` sticky, `card_event`, `step_result`)
  → V42 web tools (`card_event.kind` `tool`, `tool_call`, `board_card.created_kind`) → V43 worker registry (`worker`, `board_card.claimed_worker_id`, `claim_token` guard trigger, `{project} 0 W` notify)
  → V44 quota (`harness_quota`, `card_quota_decision`, `{project} 0 Q` notify) → V45 worker capabilities (`worker.capabilities` jsonb default `{}`, `capabilities_at_utc`; `worker_ui_update` widened)
  → V46 resource leases (`resource`, `resource_lease` without card/project/worker FKs, `resource_external`; notify `Q` + worker wake on relevant insert/delete, never on renewals).
- Config introduced alongside: `Workers:{LostAfterSeconds=45,SweepSeconds=30,KeepHours=24}` (API only); `Worker:Capabilities` (systemPatterns → Capabilities and selection gates);
  `Resources:*`, `Worker:Host`, deprecated `ResourcePool` alias (systemPatterns → Resource leases).
- Upgrade: data-converting migrations (V34, V38) assume no worker/API runs during `migrate`. Stop both first.

## Decided Architecture Items
Behaviour lives in systemPatterns (Agent Contract, Failure Classification, Rate Limiting, Agent isolation, Docker Workspace and Credential Mounting, Orchestrator-Owns-Git-Writes,
Container Session Reuse, Model gateway, Secret handling, Step merge guard, Two-Phase Graceful Shutdown, State Machine, Project key, Codex diagnostics, CandidateExecutor, RerunCacheGate, AgentIdentity, card data).
Items not stated there:
- ✅ Startup refusals (`StartupConfigValidator`): `BoardProvider` ≠ `db`/empty, missing `DbBoard:Project`/`Database:ConnectionString`, unknown or removed executor, populated legacy `Docker` section (error:
  migrate to `DockerAgents:Claude`), any `ClaudeCli`/`CodexCli` key, truthy `Unsafe`. Defaults allowed for `WorktreeBasePath`, `PollIntervalSeconds`.
- ✅ `--mode validation`: findings grouped Error/Warning/Info (`IDockerImageProbe` for images); errors exit 1. `--mode diagnose` returns 0 on a successful diagnosis.
- ✅ `WorkflowConfigValidator.Audit` emits non-fatal warnings (cross-provider candidates without pinned models, final slot candidates with no retries).
- ✅ Evaluator schemas `AgentSchemas.EvaluatorOutcomeSchema` / `EvaluatorOutcomeSchemaOpenAI` require `winner_index` typed `["integer","null"]`; parser rejects `outcome=COMPLETE` without a usable `winner_index`.
  Legitimate `NEEDS_INFO` candidates are eligible winners; evaluator `NEEDS_INFO` = evaluator cannot judge yet, `winner_index=null`.
- ✅ Candidate model inherits the role model only when candidate provider = role provider; cross-provider candidates stay null unless pinned; `step_result.model` = `"(provider default)"` then.
- ✅ Exhausted per-candidate rate limits become ERROR with a rate-limit flag; slot chains continue to fallback slots; only an all-failed/all-rate-limited chain throws `RateLimitException` to the card path.
- ✅ `board_analyst` role (defined in `workflow.story-decomposition.example.json`): `claude-haiku-4-5-20251001`, `prompts/board_analyst.md`, step `review_related_tickets`; no source reads, subprocesses,
  tests/builds/linters or edits outside `.aiboard/`. Codex candidates for it should use read-only sandbox provider params.
- ✅ Evaluator rubrics: `prompts/evaluator/design_candidates.md`, `code_review_candidates.md`, `gate_check_candidates.md`.
- ✅ `MetricsRunner` conditionally prints Provider × Role Metrics (`Cost$ / InTok / OutTok / Struct%`; `Struct%` historical: 0.0% for new groups), Evaluator Reliability, Cache Hit Rate.

## Open Technical Decisions
- [ ] IaC toolchain (Terraform vs. SAM vs. CDK)

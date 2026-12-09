# Tech Context

## Technology Stack

### Core
| Layer | Technology | Notes |
|-------|------------|-------|
| Language | C# / .NET 10 | Orchestrator and worker |
| Web API | ASP.NET Core minimal API (`TaskBoard.Api`) | Cloudflare Access JWT validation via `Microsoft.IdentityModel.JsonWebTokens` 8.0.1 |
| Web UI | React 19 + TypeScript + Vite (`web/`) | Node 22+; build output into API `wwwroot` |
| UX tests | Playwright 1.65 + `@axe-core/playwright` + `pg` (`web/e2e/`) | `npm run test:e2e`; needs local Postgres |
| Agent executor (sandboxed Claude) | Claude CLI inside Docker | `DockerClaudeAgentExecutor`; provider key `docker-claude-cli`; image `aiboard-agent-sandbox:latest`; default Claude path |
| Agent executor (sandboxed Codex) | OpenAI Codex CLI inside Docker | `DockerCodexAgentExecutor`; provider key `docker-codex`; image `aiboard-codex-sandbox:latest`; container is the security boundary so `Yolo=true` by default. Auth uses per-run staged `~/.codex` credential-file RO mounts plus `CODEX_INSTALLATION_ID`. See [docs/CodexSandbox.md](docs/CodexSandbox.md). |
| Agent executor (local LLM, Claude CLI; **the local Qwen path, D16**) | Claude CLI inside Docker | `DockerClaudeQwenAgentExecutor`; provider key `docker-claude-qwen`; reuses `aiboard-agent-sandbox:latest`; targets llama.cpp through Anthropic Messages; schema enforced through `--json-schema` tool-call path |
| Agent executor (host Claude, **--unsafe required**) | Claude CLI subprocess | `ClaudeAgentExecutor`; provider key `claude-cli`; `--output-format stream-json` + `--json-schema`; bypasses Docker filesystem isolation |
| Agent executor (host Codex, **--unsafe required**) | OpenAI Codex CLI subprocess | `CodexAgentExecutor`; provider key `codex`; bypasses Docker filesystem isolation |
| Board | Postgres board (`BoardProvider=db`, only board) | `DbTaskBoardClient`; tables V26+; GitHub is only a git remote |
| Git isolation | Git worktrees | `GitWorkspaceManager` |
| Agent sandbox image | `docker/agent-sandbox/Dockerfile` | node:22-slim + Claude CLI + git + ripgrep + curl + ca-certificates; non-root `agent`; base image / UID/GID configurable via build args |
| Image download | `ImageDownloader` + named HttpClient | No auth header |
| Workflow config | `workflow.steps.json` (step loop, API default), `workflow.classic.json` (design → implement → test) | File-based, selected via `WorkflowConfigPath` (env or `--workflow-config`) |
| Example workflow configs | `workflow.simple.example.json`, `workflow.story-decomposition.example.json` | Reference only |

### External APIs
| API | Purpose |
|-----|---------|
| Claude CLI | Agent inference via subprocess or Docker |
| OpenAI Codex CLI | Agent inference via subprocess or Docker |

### Board Provider Selection
`BoardProvider` unset or `db` → `DbTaskBoardClient` (`DbBoard:Project` + `Database:ConnectionString` required in every mode). Any other value → startup error. Tests use NSubstitute or the real DB board.

Agent executor selection: `AgentExecutor` supports `stub`, `docker-claude-cli`, `docker-codex`, `docker-claude-qwen`, or unset auto-detect (`docker-opencode` was removed, D16: startup error). Docker-specific selections fail fast when Docker is unavailable. `docker-claude-cli` also registers the `claude-cli` alias for transparent substitution. Host executors (`claude-cli`, `codex`) register only with `--unsafe` / `Unsafe=true`. Multi-executor resolution uses `AgentExecutorResolver`.

## Development Environment
- IDE: Visual Studio Code
- OS: Windows 11
- Shell: PowerShell 7
- Runtime tools: dotnet, node, docker, git

### Local Execution
- Config via `appsettings*.json`, `.aiboard/`, env vars (`DbBoard__Project`, `Database__ConnectionString`, `WorkflowConfigPath`, `AgentExecutor`); template `/.env.example`.
- One command (source clone): `pwsh scripts/start.ps1 [-Workspace <repo>] [-Project <slug>] [-Executor stub|docker-*] [-Port 5080] [-DevUser] [-NoBrowser] [-Smoke] [-WorkerOnly]`; `#Requires -Version 7.4`. `-WorkerOnly` (needs `-Workspace`, not with `-Smoke`): no UI/API build or host API; skips migrate when the `aiboard-api` container runs (the normal path only warns). Always-on board: `pwsh scripts/board.ps1 up` (systemPatterns → Board in Docker; doc docs/WebBoard.md → Publish it). Steps: prereqs (git, docker, dotnet 10, node 22) → `docker compose up -d postgres` + `run --rm migrate` → `npm ci` (if lock newer) + `npm run build` → `dotnet build` API+worker → `aiboard --mode init --project --workspace` → API → worker. Doc: QUICKSTART.md.
- Project slug: `-Project`, else `DbBoard.Project` read from `<ws>/.aiboard/appsettings.json`, else folder name slugged (`^[a-z0-9][a-z0-9-]{0,62}$`). Worker gets `--project`, never `--config` of the target repo.
- Processes: built binaries (`bin/Debug/net10.0/aiboard-api`, `aiboard`), cwd = API dir / repo root; child env only (`Start-Process -Environment`): `Urls=http://127.0.0.1:<port>`, `ASPNETCORE_URLS`/`DOTNET_URLS` cleared, `CloudflareAccess__DevUser/DevKey`, absolute `WorkflowConfigPath`. API record `~/.aiboard/run/api-<port>.json` (pid, start time, dev key); live+healthy → reused (skips UI/API build), not stopped on exit. Logs `~/.aiboard/logs/` (pruned >7 d). Ctrl+C: worker finishes card, then script stops API only if it started it.
- `-Smoke`: port 5098, temp git repo, stub, background polling worker; card Backlog → Ready for Design → Designed via API (dev cookie), 120 s; cleanup (project rows, temp repo, API) in `finally`; exit 0 = PASS. CI job `quickstart-smoke`.
- CI (`.github/workflows/ci.yml`): jobs `build-and-test` (compose Postgres + migrate, `AIBOARD_TEST_REQUIRE_DB=1` → DB tests fail instead of skip), `web-e2e` (API pre-built, Playwright, uploads report on failure), `board-image` (builds `aiboard-api:local`, runs base + overlay `api` with dummy `board.env`: health, 401s, no dev cookie, non-root, read-only, no published port; `board.ps1 -ValidateOnly` refusal matrix), `quickstart-smoke`; `timeout-minutes: 30`. `.github/workflows/codeql.yml`: CodeQL (`actions`, `csharp`, `javascript-typescript`, build-mode none) on PRs/pushes to `mainline` + weekly; ruleset "Mainline" requires its results (blocks on error alerts / high+ security alerts). Merges: squash only.
- Compose: Postgres and Grafana publish on loopback only, both `127.0.0.1` AND `[::1]` (5432, 3000). Gotcha: `localhost` resolves to `::1` first on Windows; without the IPv6 bind every new connection waits ~2 s (DB tests time out, suite doubles). Grafana datasource has fixed uid `aiboard-postgres` + `jsonData.database` (Grafana 13 needs it; `deleteDatasources` in the provisioning file replaces a datasource provisioned under another uid); Flyway pinned `redgate/flyway:13`; container names fixed (one stack per machine); project `name: task-board`; Postgres `restart: unless-stopped`. Run the Docker board from one checkout (its image is built from that checkout). PowerShell gotcha: `Set-Content -Encoding utf8NoBOM` is 7-only and 5.1 `>` writes UTF-16; owner-file instructions use `[IO.File]::WriteAllText`.
- Manual: `dotnet run --project lambda/src/TaskBoard.Worker -- --mode agent --card-id N --project <slug> --workspace .`. Details: docs/WebBoard.md.

### Migration Tooling
- Flyway via Docker (`redgate/flyway`) for SQL-first schema migrations
- Scripts in `db/migrations`, applied via `docker compose run --rm migrate`
- Migration chain: V1-V8 (queue tables, removed by V33) → V9 agent_run → V10 step_result → V11 drop_run_log → V12 metrics estimate/indexes/views → V13 session timing → V14 failure_reason → V15 run tables rebuilt per key → V16 metrics views → V17-V22 candidate/slot/usage/reliability/resource metrics → V23 `card_dependency_wait` → V24 rerun-cache columns → V25 `v_cache_hit_rate` → V26 DB board tables (`board_project`, `board_card`, `board_comment`, `board_card_dependency`) → V27 `board_comment.author_kind` → V28 `task_step`/`step_attempt`/`step_evidence` + `board_card.approval_mode`/`contract_status` → V29 `task_step.rework_round` → V30 `card_question` → V31 `board_card.claim_token`/`claim_expires_utc` → V32 `board_card_changed` notify trigger → V33 queue tables dropped → V34 `card_event` run log (drops `board_comment.author_kind`) → V35 claim, not column (`claimed_by`/`claimed_at_utc`/`claimed_column`) → V36 typed card data (`board_card.card_type`/`priority`/`estimate` columns, `card_section` table + hash trigger; type labels and priority/estimate fields converted; marked agent text in bodies moved to rows) → V37 run tables keyed by `project_id` (FK → `board_project`, cascade; views recreated) → V38 `board_card.column_entered_utc` (backfilled from `updated_at_utc` before the BEFORE UPDATE OF column_name trigger exists; set by the trigger on moves only; `NOW()` = transaction start) → V39 UI notifications (channel `aiboard_ui`, triggers only; see systemPatterns Live stream; config `LiveUpdates:*`) → V40 notification follow-ups (parent card notified on child insert/delete/re-parent; `OLD.* IS DISTINCT FROM NEW.*` guards on child-table UPDATE triggers)
- Upgrade: migrations that convert or backfill data (V34, V38) assume no worker/API is running during `docker compose run --rm migrate`. Stop both first.

## Decided Architecture Items
- ✅ Board abstraction: `ITaskBoardClient` with the DB implementation only.
- ✅ `ProcessRunner.ConfigureUtf8Io` sets UTF-8 stdio plus `PYTHONIOENCODING=utf-8` and `DOTNET_SYSTEM_CONSOLE_UTF8IO=1` for child tools.
- ✅ Agent contract: structured outcomes `COMPLETE | NEEDS_INFO | ERROR`; Claude-family executors enforce with `--json-schema`; the Codex parser wraps compatible structured output. See [memory-bank/systemPatterns.md](systemPatterns.md) → Agent Contract.
- ✅ Multi-step states, gate checks, optional specialist reviewers, estimation, story-to-task decomposition, priority propagation, estimate rollup, event-driven parent completion, cross-reference resolution, dependency gating, image download, metrics, direct mode, and polling mode are current architecture. See [memory-bank/systemPatterns.md](systemPatterns.md).
- ✅ Failure classification persists `FailureReason` values `RATE_LIMIT`, `AGENT_ERROR`, `INFRASTRUCTURE`, `TIMEOUT` to `agent_run.failure_reason`. `AgentRunner.ClassifyFailure(Exception)` maps `TimeoutException` → `TIMEOUT`, `CliInfrastructureException` → `INFRASTRUCTURE`, everything else → `AGENT_ERROR`; `RateLimitException` has a dedicated release-and-backoff path (the card stays in its stage, the claim is released, retry happens in place).
- ✅ CLI rate-limit detection covers Claude stderr patterns, Claude stdout `rate_limit_event` NDJSON, Codex stderr patterns plus operator `CodexCliLlmOptions.RateLimitPatterns`.
- ✅ Docker sandbox images: Claude (`docker/agent-sandbox/Dockerfile`), Codex (`docker/codex-sandbox/Dockerfile`). Build via provider-specific scripts or Docker Compose profiles. Project-specific tooling uses overlay images documented in [docs/ProjectOverlays.md](../docs/ProjectOverlays.md).
- ✅ Docker runtime config is shared through `DockerAgentOptionsBase` / `DockerMountBuilderBase`: image, user, memory/CPU, network mode, reuse, host Docker socket, group-add, additional mounts, performance volumes. `ContainerUser=root` is startup-invalid. `PerformanceVolumes` are workspace-relative Docker named-volume overlays for cache/dependency dirs (`node_modules`, `.pnpm-store`, `.gradle`, `target`, `.godot/imported`), not source or commit-required outputs.
- ✅ Docker workspace mounting uses RW worktree at `/workspace`, RO base `.git` at `/repo/.git`, RO `.git` file override pointing to container-internal gitdir, `GIT_OPTIONAL_LOCKS=0`, `safe.directory=/workspace` via `GIT_CONFIG_COUNT`/`KEY_0`/`VALUE_0` env, and Windows path normalization. Agents do no git writes. Overlay images must not set `GIT_CONFIG_COUNT`; the worker sets it for `safe.directory`.
- ✅ Orchestrator owns git writes through `AgentRunner.HandleGitBehaviorAsync`; `gitBehavior` supports `commit_and_push`, `commit_only`, and `discard`. System prompts prohibit git write commands; Docker enforces with RO `.git`; read-only git commands are allowed.
- ✅ `.aiboard/git-mode-changes.txt` lets agents declare executable-bit changes as `+x path` / `-x path`; `GitWorkspaceManager.CommitAsync` applies them with `git update-index --chmod` after `git add .` and before `git commit`.
- ✅ Container session reuse is scaffolding only: no executor implements `ISessionableAgentExecutor`, so every call is a fresh `docker run`; `ReuseContainer` has no effect. Timeout/cancellation cleanup uses `docker stop -t 30` then `docker rm -f` best-effort. See [memory-bank/systemPatterns.md](systemPatterns.md) → Container Session Reuse.
- ✅ Claude token mode + secret tripwire (D13): `%USERPROFILE%\.aiboard\claude.env` (`DockerClaudeAgentOptions.TokenFile`; `""` = off; absent file = host login) feeds a per-run `--env-file`; token redacted from process output/results and scanned for before every commit. Setup: docs/DockerSandbox.md. Details: [memory-bank/systemPatterns.md](systemPatterns.md) → Claude setup-token mode, Secret handling.
- ✅ Step merge guard (D14): attempt commit saved before push; only the last accepted step commit merges. See [memory-bank/systemPatterns.md](systemPatterns.md) → Step merge guard.
- ✅ Two-phase graceful shutdown applies to polling mode: first Ctrl+C stops new claims and cancels idle delays; second Ctrl+C hard-cancels. `AgentRunner` inter-step shutdown commits/pushes partial work when configured and leaves the card in its column to run again.
- ✅ Shared-column workflows use `WorkflowState.Column`, filters, and `WorkflowConfig.ResolveState`; `--mode agent --state <stateId>` overrides filter-based resolution for direct invocation. `workflow.simple.example.json` demonstrates the pattern.
- ✅ Run data is keyed by the project id: `ProjectKey` (`Id` = `DbBoard:Project`, 8-char `ShortHash` for container names). `agent_run`, `step_result`, `card_dependency_wait` carry `project_id` with FK → `board_project` `ON DELETE CASCADE` (V37); run-data stores filter by it; Grafana has a Project variable.
- ✅ Config-only invocation resolves required values from merged configuration (lowest to highest: exe-dir `appsettings.json` < `.{Env}.json` < `appsettings.user.json`; then `.aiboard/appsettings.json` < `.aiboard/appsettings.user.json` under the process working directory; then cwd `appsettings*.json` (skipped if cwd == exe dir); then `--config`; env vars; CLI args). Help appears only on explicit help flags.
- ✅ Startup config validation is strict: `BoardProvider` other than `db`/empty, missing `DbBoard:Project` or `Database:ConnectionString`, unknown executor, legacy `Docker` section, and unsupported `CodexCli:MaxBudgetUsd` abort startup. Sensible defaults are allowed for `WorktreeBasePath`, `PollIntervalSeconds`, and `ClaudeCli:ExecutablePath`.
- ✅ `--mode validation` checks workflow static rules, prompt files, and Docker image availability (`IDockerImageProbe`). Findings are grouped by Error/Warning/Info; errors exit 1.
- ✅ `--mode diagnose --card-id N` is read-only card pickup triage. It reports card metadata, resolved state or filter failures, assignee-isEmpty lock commands, dependency blockers via `DependencyGuard(recordSideEffects:false)`, and returns 0 on successful diagnosis.
- ✅ Codex defensive diagnostics include startup version logging, prompt/schema/policy command logs, >200 KB prompt warning, stderr hint categories, loud no-structured-output errors, unknown-event/malformed-line warnings, and 4000-char exception stderr cap.
- ✅ `ProcessRunnerDelegate` is injected into CLI executors for subprocess-output replay in tests; production defaults to `ProcessRunner.RunProcessAsync`.
- ✅ `WorkflowConfigValidator.Audit(config)` emits non-fatal warnings such as Codex provider usage without explicit `sandbox` / `yolo` / `fullAuto`, cross-provider candidates without pinned models, and final slot candidates with no retries.
- ✅ Multi-agent candidate evaluation uses `WorkflowStep.Slots` (or legacy `Candidates`+`Evaluator` adapted to one slot), parallel candidate worktrees, per-candidate retries, evaluator verdicts (`winner_index`, `scores`), commit/discard promotion modes, canonical cache rows, and metrics views. See [docs/CandidateEvaluation.md](../docs/CandidateEvaluation.md) and [memory-bank/systemPatterns.md](systemPatterns.md) → CandidateExecutor.
- ✅ Role fallback semantics apply to single-agent invocations and evaluator invocations before a valid result exists. In-band `outcome=ERROR` is a valid judgment and does not fallback. Candidates use per-candidate retries and slot chains instead.
- ✅ `AgentSchemas.EvaluatorOutcomeSchema` and `EvaluatorOutcomeSchemaOpenAI` require `winner_index` with type `["integer","null"]`; parser-side defense rejects `outcome=COMPLETE` without usable `winner_index`.
- ✅ Provider-scoped model inheritance: candidate model defaults to the role model only when candidate provider equals role provider. Cross-provider candidates leave model null unless explicitly pinned; `step_result.model` uses `"(provider default)"` when executor default is used.
- ✅ Evaluator prompts treat legitimate `NEEDS_INFO` candidates as eligible winners. Evaluator `outcome=NEEDS_INFO` means the evaluator itself cannot judge yet and has `winner_index=null`.
- ✅ Candidate rate-limit handling converts exhausted per-candidate rate limits to ERROR-with-rate-limit flag. Slot chains continue when fallback slots are available; only all-failed/all-rate-limited chains bubble a `RateLimitException` to the card restore/backoff path.
- ✅ Deterministic re-run cache uses `RerunCacheGate`, `execution_kind`, `input_hash`, `section_output_hash`, `output_summary`, `source_run_id`, and `source_step_result_id`; `fast_path_hit` remains a compatibility column and is not written.
- ✅ `DockerClaudeQwenAgentExecutor` uses synthetic `~/.claude`, `ANTHROPIC_BASE_URL` without `/v1`, `ANTHROPIC_*` env vars, `DisableAttributionHeader=true`, and `DisableNonessentialTraffic=true`; never mounts real Anthropic credentials.
- ✅ `DockerCodexAgentExecutor` uses `NetworkMode=host`, `ContainerNamePrefix=aiboard-cdx`, `--init`, `Yolo=true`, credential allowlist (`auth.json`, `config.toml`, `cap_sid`, `version.json`, `.personality_migration`), runtime-state exclusion, and `CODEX_INSTALLATION_ID`.
- ✅ CLI version policy uses `CliVersionPolicy.KnownGood`, `CliVersionStartupCheck`, parser corpus fixtures under `lambda/tests/TaskBoard.Worker.Tests/Fixtures/Cli/{cli}/{version}/`, and skip-by-default live tests enabled by `AIBOARD_TEST_LIVE_CLI=1`. Codex minimum is 0.125.0; Claude is logged but unenforced.
- ✅ `board_analyst` role uses `claude-haiku-4-5-20251001` and `prompts/board_analyst.md` for `review_related_tickets`; it forbids source-code reads, subprocess execution, tests/builds/linters, and edits outside `.aiboard/`. Codex candidates for this step should use read-only sandbox provider params.
- ✅ `prompts/evaluator/design_candidates.md`, `code_review_candidates.md`, and `gate_check_candidates.md` provide step-type-specific evaluator rubrics.
- ✅ Unknown CLI flags are rejected by `CliDefinitions.ValidateKnownFlags`; common typo hints map `--validate`, `--metrics`, `--polling`, `--agent`, and `--help-me` to valid usage.
- ✅ Canonical project `.gitignore` pattern for `.aiboard/`:
  ```gitignore
  .aiboard/*
  !.aiboard/workflow.json
  !.aiboard/appsettings.json
  ```
  Renamed workflow files require an additional `!.aiboard/<name>.json` line.
- ✅ Metrics expansion persists usage/cost tokens, structurer fallback flag, rate-limit event counter, evaluator regression flag, and evaluator prompt char count. `MetricsRunner` conditionally prints Provider × Role Metrics (`Cost$ / InTok / OutTok / Struct%`; `Struct%` is historical: V37 view yields 0.0% for new groups, old OpenCode groups may be nonzero), Evaluator Reliability, and Cache Hit Rate.
- ✅ `AgentIdentity` is `(FamilyName, MachineName)` plus deterministic provider/model given name. `Generate()` assigns one family per process; `ResolveGivenName(provider, model)` hashes `provider:model` into a 200-entry pool; `FormatAgentName(provider, model)` returns `"GivenName FamilyName on MachineName"` or `DisplayName` when provider/model is null. `agent_run.agent_identity` stores `DisplayName`.

- ✅ Card data (V36): type/priority/estimate are `board_card` columns (no type labels; the old type-field, label-prefix, priority-field-name and estimation-field-name settings are gone); agent output is `card_section` rows (`ICardSections`), the body is the owner's brief; workflow steps declare `section`/`reads`/`writesDescriptionSection`; rerun cache v2 hashes the brief, title, type, human comments and only the sections a step reads, and an owner edit re-runs readers, not the writer. See [memory-bank/systemPatterns.md](systemPatterns.md) → Multi-Step Execution, ITaskBoardClient Abstraction.

## Open Technical Decisions
- [ ] IaC toolchain (Terraform vs. SAM vs. CDK)

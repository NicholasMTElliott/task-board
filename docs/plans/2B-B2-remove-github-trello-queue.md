# Phase 2B · B2: Remove GitHub, Trello, the queue path and the GitHub-era setup tools

Decision: D12 (docs/Decisions.md). Our Postgres board (`BoardProvider=db`) becomes the only board. GitHub stays only as a git remote (worktrees, fetch, push, merge): that code is untouched.

## Goal and proof

- `dotnet build` and all test suites pass: worker, API, Playwright.
- `git grep -nIiE "trello|GitHubProjects|gh (api|issue|project|auth)|pgmq|QueueDriven|scaffold-board|InitRunner|InstallRunner"` over `lambda/ web/ scripts/ db/migrations/V3[3-9]*` returns nothing except deliberate historical notes. Applied migrations V1–V32 are never edited.
- The worker starts with `BoardProvider` unset, using db by default, and refuses anything else with a clear message.

## Scope

### 1. Delete (production code, `lambda/src/TaskBoard.Worker/`)

- **GitHub board:**
  - `Clients/GitHubProjectsClient.cs`, `GitHubProjectsOptions.cs`, `GitHubCrossReferenceResolver.cs`, `GitHubIssueDependencyClient.cs`.
  - `Validation/GitHubProjectShapeProbe.cs`, `GitHubProjectShapeApplier.cs`.
- **Trello board:** `Clients/TrelloClient.cs`, `TrelloClientOptions.cs`, `TrelloApiException.cs`, `TrelloCrossReferenceResolver.cs`.
- **Stub board:** `Clients/StubTaskBoardClient.cs`.
  - `StubCrossReferenceResolver` moves to the test project as a test helper. 21 test files use it; keep its name and behaviour.
- **Queue path:** `Clients/IPingQueueClient.cs`, `PgmqPingQueueClient.cs`, `PgmqOptions.cs`, `Processing/QueueDrivenRunner.cs`, `CardClaimService.cs`, `ICardClaimService.cs`.
- **Setup tools:**
  - `Processing/InitRunner.cs`, `InstallRunner.cs`, `ScaffoldBoardRunner.cs`.
  - `Validation/BoardScaffoldPlan.cs`, `BoardShape.cs`, `BoardShapeChecks.cs`, `NullBoardShapeProbe.cs`, `IBoardShapeApplier.cs`.

### 2. Edit (production code)

- **`Program.cs`:**
  - Remove the `--install` block and the `--mode init` bail-out.
  - Remove the trello, github and stub provider cases. Only `db` is left: unset means db, and anything else is a startup error.
  - Remove the PGMQ/queue DI and `--mode queue`, `--mode scaffold-board`, and the board-shape probe in `--mode validation`.
  - Remove the `gh auth token` wiring for `ImageDownloader`, but keep the named `HttpClient`.
  - Replace every `GitHubProjects:ProjectNumber` fallback and message with: `--board-id` defaults to `DbBoard:Project`. If both are given and differ, refuse (the B1 fix already adds this; keep it).
  - Update the unknown-mode message.
- **`CliDefinitions.cs`:**
  - Remove the init, apply, install, `--github-*`, `--trello-*`, `--neon-connection` and PGMQ switches, and the `--force`/`--non-interactive`/`--apply`/`--install` bare flags.
  - Remove the typo hints for queue, init and scaffold.
  - Rewrite the help text for the db board only.
- **`Configuration/StartupConfigValidator.cs`:**
  - `KnownBoardProviders = {"db"}`; empty means db.
  - Delete the GitHub/Trello errors 2, 3 and 5–7. Keep the db checks (error 4).
- **`Models/PrerequisiteValidator.cs`:** drop the GitHub/Trello parameters, the `gh` checks and their helpers. Keep git, Docker, orphan-container and Postgres checks.
- **`Clients/TenantIdentifier.cs`:**
  - `TenantIdentifierFactory.Create` keeps only the db case.
  - Docs show `db:{project}`; remove the PGMQ mentions.
- **`Clients/RateLimitException.cs`:**
  - Remove `RateLimitSource.BoardApi`; the default becomes `AgentCli`. If the enum ends up with one value, keep it for metrics and log clarity.
  - `PollingRunner`: remove the board-API rate-limit branch and `RateLimitDelaySeconds`.
- **`Processing/DependencyGuard.cs`** and `TaskBoard.Board/Clients/ICardDependencyClient.cs`:
  - Delete `DependencyApiContractException` and the catch filter that referenced it. Update the GitHub-flavoured docs.
  - Keep `CardDependency` as is; B5 reshapes card data.
- **`Validation/ValidationRunner.cs`:** remove the board-shape pass (pass 3) and the probe, `boardProvider` and `boardId` parameters. Keep the other passes.
- **`Processing/DiagnoseRunner.cs`:** replace the printed `gh …` commands with board-native guidance, e.g. "Unassign @user on the card in the web board" or "Remove the dependency on the card". No shell commands for the board.
- **Comments and docs only:** `PromptBuilder` 83/110 ("rendered on a GitHub issue", "issue number" become "card"), `UpdateFileProcessor` 611, `DescriptionWriter` 72, `CardSelector` 35/123, `ITaskBoardClient.cs` 19/73, `DbTaskBoardClient.cs` 121, `DbCrossReferenceResolver.cs` 11, `WorkflowConfig.cs` 144.
  - "GitHub-flavored markdown" names a markdown dialect, not the board: leave it.
- **`appsettings.json`:** the worker gets `"BoardProvider": "db"` and drops the `Pgmq` section. The API defaults `WorkflowConfigPath` to `workflow.steps.json`.
- **`TaskBoard.Worker.csproj`:**
  - Remove the `<Content Include>` items for workflow examples that get deleted, plus `templates/**`, `skills/**`, `QUICKSTART.md`, `Agent.md`, `docs/**`, `appsettings.user.example.json`, `docker-compose.yml`, `db/migrations/*.sql`, the build scripts and `docker/*-sandbox/**`.
  - Keep `appsettings*.json` and `prompts/**`, which are runtime. Also keep any workflow files the tests copy, if they rely on that copy.
- **`task-board.sln`:** add `TaskBoard.Board`, `TaskBoard.Api` and `TaskBoard.Api.Tests` so CI builds and tests them.

### 3. Root files and workflows

- **Delete:**
  - `worker/` (Cloudflare Worker), `templates/`, `skills/`, `QUICKSTART.md`, `dist/README.txt`.
  - `workflow.v1.json`, `workflow.github.example.json`, `appsettings.user.example.json`, `tests/fixtures/trello/`.
  - `.github/workflows/release.yml`, and the `/worker` npm entry in `.github/dependabot.yml`.
  - Scripts: `reset-queue-state.ps1`, `verify-queue-state.ps1`, `run-local-webhook-smoke.ps1`, `run-worker-contract-tests.ps1`, `simulate-trello-webhook.ps1`, `local-secrets.ps1`, `run_once.ps1`, `run_polling.ps1`, `migrate.ps1`. The docker-compose `migrate` service stays the way to migrate; B7 brings back a start script.
- **Rename** `workflow.github.json` → `workflow.classic.json`: the design → implement → test pipeline, which still runs on our board. Update every reference (tests, docs, memory-bank).
  - `workflow.simple.example.json` and `workflow.story-decomposition.example.json` stay. They document features that still exist, and tests use the first. B4/B5 revisit them.
- **Rewrite** `.env.example` for the db board: database connection, `DbBoard__Project`, `WorkflowConfigPath`, `AgentExecutor`.
- **New migration `V33__drop_queue_tables.sql`:** `DROP SCHEMA IF EXISTS pgmq CASCADE; DROP TABLE IF EXISTS card_state, processed_events;`
  - Check first that no view or remaining code uses them (`git grep card_state processed_events pgmq` in `lambda/`, and the view definitions in V12/V16/V17+). If a view does, recreate it without the dependency in the same migration.
  - This takes the `card_state` part of B6 forward; B6 keeps the "one project key" part.
- **Leave untouched:** `.claude/settings.local.json` (tracked by mistake; reported to the owner instead).

### 4. Tests

- **Delete:**
  - `GitHubIssueDependencyClientTests`, `TrelloClientTests`, `InitRunnerTests`, `InstallRunnerTests`, `ScaffoldBoardRunnerTests`.
  - `Validation/BoardScaffoldDiffTests`, `BoardShapeChecksTests`, `GitHubProjectShapeApplierTests`.
  - Keep `Helpers/MockHttpMessageHandler.cs`, which `ImageDownloaderTests` uses.
- **Edit:**
  - `TenantIdentifierTests`, `StartupConfigValidatorTests`, `PrerequisiteValidatorTests`, `PrerequisiteValidatorIntegrationTests`, `CliDefinitionsTests`, `ValidationRunnerTests`, `RateLimitExceptionTests`, `PollingRunnerTests`, `DiagnoseRunnerTests`, `PromptContentTests`, `DependencyGuardTests`, `WorkflowConfigValidatorTests`, `Helpers/TestTenant.cs` (`db:test` / `db`).
  - Rename the `DbBoardClientTests` test `…MatchGitHubReferenceTypes`.
  - Delete the GitHub- and Trello-only cases; keep the db and generic ones.
- **API tests:** point `WorkflowConfigPath` at `workflow.steps.json`. Fix any column-name assumptions; the flow test uses "Ready for Design" and "Ready for Implementation", so adjust it to columns that exist in `workflow.steps.json`.

### 5. Docs (human, `docs/`, plus root)

- **Delete:** `docs/Deployment.md`, `local-webhook-smoke.md`, `pgmq-neon-spike-results.md`, `prototype-config.md`, `PublishTrimmedSpike.md`, `Onboarding.md`. Remove them from the README index.
- **Edit:**
  - `docs/CardTypesAndGeneration.md`: drop the GitHub/Trello wording and describe labels and fields on our board.
  - `docs/WebBoard.md`: the `workflow.github.json` mention becomes `workflow.classic.json` or `workflow.steps.json`.
  - `docs/CandidateEvaluation.md`, `docs/OpenCodeSandbox.md`: workflow file name.
  - `CONTRIBUTING.md`: point to `docs/WebBoard.md` instead of QUICKSTART.
- **`README.md`:** rewrite the intro, architecture/modes, board structure (columns of `workflow.steps.json`), tech stack, quick start (docker compose → API → worker, as in `docs/WebBoard.md`) and multi-tenant sections for the db board. Remove the release/install, GitHub env-var and queue sections, and point setup to `docs/WebBoard.md` until B7. Add `docs/plans/` to the index.
- **`Agent.md`:**
  - Remove the GitHub/Trello/queue/init/install/release content: §1 queue, §2 diagram rows, §4, §5 schema parts, §6.5 scaffold/`gh`, §11 setup, §12/§14 release bits.
  - Replace §11 with a short "Setup is being rebuilt (Roadmap B7); see docs/WebBoard.md". Keep the executor/model/role reference material.
- **memory-bank** (all four core files): delete GitHub/Trello/queue/init/scaffold/install/release content. Rename "Active State Pipeline (GitHub Projects)" to the db board's pipeline. Keep facts current-state only and terse.

## Order of work

Two executors in parallel with disjoint files:
- **Executor A (code):** `lambda/`, `web/` (none expected), `scripts/`, `worker/`, `templates/`, `skills/`, root workflow and config files, `.github/`, `db/migrations/`, `task-board.sln`, `tests/fixtures/`, `dist/`.
- **Executor B (docs):** `docs/` (except `docs/plans/`), `README.md`, `Agent.md`, `QUICKSTART.md` (delete), `CONTRIBUTING.md`, `memory-bank/`.

A finishes with full test runs. B uses this plan for the resulting CLI and config shape.

## Risks

- **Large deletion with hidden users.** Grep for each deleted type before deleting; the build tells the rest.
- **`workflow.github.json` rename.** `git grep` every reference, including tests that resolve it relative to `AppContext.BaseDirectory`.
- **Dropping pgmq and tables.** It's irreversible on the dev DB, but the data is unused. Verify no view depends on them before writing V33.
- **CI with the API tests added to the sln.** API tests need Postgres; they already skip when it's unreachable (verify).

## Decisions from the plan review (binding; they override anything above)

### Code (Executor A)
1. **First step: edit `TaskBoard.Worker.csproj`** to drop the `<Content Include>` items for files being deleted. A also owns deleting `QUICKSTART.md`, `workflow.v1.json`, `workflow.github.example.json` and `appsettings.user.example.json`. B does not delete them.
2. **Proof grep exceptions.** These may stay: `github.com` URLs in `ImageDownloaderTests`, "GitHub Actions", "GitHub-flavored markdown", and git-remote code. Rename `_trelloClient` to `_board` in `AgentRunnerTests.cs`, `AgentRunnerDesignTests.cs` and `AgentRunnerIntegrationTests.cs`. Rename `ResolveState_BackwardCompatible_GithubWorkflowStyle` to `…ClassicWorkflowStyle`.
3. **`workflow.github.json` → `workflow.classic.json` references:**
   - `PromptContentTests.cs` (110, 124, 167)
   - `PrerequisiteValidatorIntegrationTests.cs` (29–63)
   - `PrerequisiteValidatorTests.cs` (69)
   - `WorkflowConfigValidatorTests.cs` (1200–1210)
   - `WorkflowStateResolutionTests.cs` (336)
   - the `_comment` in `workflow.story-decomposition.example.json`

   The API's `appsettings.json` and `ApiTests.cs` (45) use `workflow.steps.json`.
4. **`Program.cs`:**
   - Remove the `workflow.v1.json` fallback probe and the `NullBoardShapeProbe`/`NullBoardShapeApplier`/`StubCrossReferenceResolver` registrations.
   - Register `DbCardDependencyClient` and `DbCrossReferenceResolver` unconditionally. Remove the `NullCardDependencyClient` fallback unless a test needs the class; if so, move it to the test project.
   - DB services are always registered: remove the "no connection string → Null stores" `else`. Keep `NullRunStore`/`NullMetricsStore` only if tests use them.
   - Remove `Stub:TenantName` and the stub tenant, including its default in `StartupConfigValidator`.
   - The `--board-id` vs `DbBoard:Project` rule applies to every mode that takes `--board-id`: it defaults to the project, and a mismatch is refused. Apply it in one place.
   - Every mode except help requires `DbBoard:Project` and `Database:ConnectionString`. No default for the project. The startup error says which key to set. This is intended; B7 adds `init`.
   - Running without Postgres is no longer possible: the stub board is gone. This is intended; tests use NSubstitute or the real DB.
5. **`DependencyGuard` catch:** the filter becomes `when (ex is not OperationCanceledException)`. Never a bare catch that swallows cancellation. Delete the contract-exception test (`DependencyGuardTests.cs` around 158–172). A DB error during blocker lookup now means "not blocked", logged as a warning.
6. **`CliDefinitions`:**
   - Remove `--board-provider` (the `BoardProvider` config key still accepts only `db` or empty) and `--template`.
   - Remove the `--init`/`--scaffold`/`--scaffold-board`/`--queue` typo hints. Update `CliDefinitionsTests` to match.
7. **Rate limits:** `PollingRunner` always uses `ComputeAgentRateLimitDelay`. Delete the board-API case in `PollingRunnerTests` (around 547) and fix the default-source assertion in `RateLimitExceptionTests` (around 11).
8. **More deletions and edits (A):**
   - Delete `db/sql/`.
   - Fix `prompts/states/ready_for_implementation.md` line 20 (`StubTaskBoardClient`) and the matching OR-clause in `PromptContentTests` (around 40).
   - A owns `.env.example`.
   - `.github/dependabot.yml`: remove the `/worker` npm block and add an npm block for `/web`.
9. **V33:**
   ```sql
   DROP EXTENSION IF EXISTS pgmq CASCADE;
   DROP SCHEMA IF EXISTS pgmq CASCADE;
   DROP TABLE IF EXISTS card_state, processed_events;
   ```
   Apply it with `docker compose run --rm migrate` before the test runs.
10. **API test flow:** `ApiTests.cs` (around 260) moves to `Ready for Contract`, not `Ready for Implementation`.
11. **CI:** adding Board/Api/Api.Tests to the `.sln` is enough for B2. DB tests still return early in CI (no Postgres). Adding a Postgres service to CI is deferred to B7 (setup rebuild).

### Docs (Executor B)
12. The root readme is tracked as `Readme.md`; edit that file.
13. **Extra files B edits:**
    - `docker/overlays/README.md` (38)
    - `docs/CodexSandbox.md` (95, 176) and `docs/DockerSandbox.md` (117), which mention run scripts
    - `docs/WebBoard.md` (intro, 72)
    - `docs/RerunRedesign.md`, `docs/ProjectOverlays.md`, `docs/ClaudeQwenSandbox.md`, `docs/CliVersionTesting.md` (GitHub board, queue or release mentions)
    - `SECURITY.md`: supported version = latest `mainline`; no release artifacts
    - `CONTRIBUTING.md` (5)
14. **`docs/Roadmap.md`:** mark B2 done. Its row should say tests use NSubstitute or the real DB board; there is no in-memory board.
15. **`memory-bank/techContext.md`:** add V33 to the migration chain. Remove the `local-secrets`, `run_once`, `run_polling` and `migrate.ps1` lines. Migrations run via `docker compose run --rm migrate`.
16. B does not delete `QUICKSTART.md`; A does. B removes every link to it.

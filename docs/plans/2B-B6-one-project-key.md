# Phase 2B · B6: One project key

Roadmap row B6. Planned against the post-B5 tree: the Postgres board is the only board (B2, V33), the run log is `card_event` (B3, V34), "working" is the claim (B4, V35), card data is typed (B5, V36). Next free migration: **V37**. Line numbers are from the current tree; B3–B5 edit some of these files, so find the code by symbol.

The "old queue-mode claim table" (`card_state`) and `processed_events` were already dropped by B2 (V33). B6 checks for residue only.

## Goal and proof

- Run data is keyed by the board's project id (`board_project.project_id`, e.g. `whitehole`), not by a `db:whitehole` tenant string. One key everywhere: board tables, run tables, metrics views, Grafana, container names.
- `ITenantIdentifier`, `TenantIdentifierFactory` and the word "tenant" are gone from code, tests and current docs.
- Run rows belong to a real project: `agent_run.project_id` references `board_project` (`ON DELETE CASCADE`).
- **Proof (automated, real DB):** `MetricsProjectSeparationTests.TwoProjects_MetricsStaySeparate`. Two projects write runs, including the same `run_id` and `card_id` text in both. Every `PgMetricsStore` query, the rerun-cache lookup and the attempt count for project A see only A's rows, and B's only B's. Deleting project B removes B's runs and leaves A's. The test prints a per-project table (runs, steps, cache rows).
- **Proof (manual, owner):** Grafana (`docker compose up -d grafana`, http://localhost:3000). Pick `proof` in the new **Project** box, screenshot; pick `phase1-demo`, screenshot. Run counts differ and match `aiboard --mode metrics` for each project.
- Proof grep, expected empty:
  ```
  git grep -nIi "tenant" -- lambda/src lambda/tests web/src web/e2e grafana scripts Agent.md Readme.md memory-bank docs ':!docs/plans' ':!docs/Roadmap.md'
  ```
  Applied migrations V15–V25 keep the word; `db/migrations` is outside the grep. V37 mentions `tenant_id` because it renames it. Roadmap line 202 is Phase 1 history.
- `dotnet test` (worker and API) passes. No UI change, so no Playwright change; `npm run test:e2e` still passes (its project cleanup now cascades to runs).

## What exists today (evidence)

### Tables, views, indexes (dev DB at V34, 2026-12-08)

| Object | Key today | Source |
|---|---|---|
| `agent_run` | PK `(tenant_id, run_id)`; idx `_tenant_card`, `_tenant_card_state`, `_tenant_started` | V15 |
| `step_result` | `uq_step_result_tenant_run_step (tenant_id, run_id, step_name)`; FK `fk_step_result_agent_run (tenant_id, run_id)` no cascade; idx `_tenant_run`, `_tenant_card`, `_tenant_card_state`, `_tenant_started`, `_candidate_group`, `uq_step_result_candidate_slot`, `_cache_lookup` | V15, V17, V19, V24 |
| `card_dependency_wait` | PK `(tenant_id, card_id, blocker_card_id, source)`; idx `_open_card`, `_open_blocker` | V23 |
| Views projecting `tenant_id` | `v_run_metrics`, `v_card_metrics`, `v_card_rework` (latest V16); `v_step_duration`, `v_candidate_outcomes`, `v_provider_role_metrics`, `v_evaluator_reliability` (V22); `v_slot_outcomes` (V21); `v_cache_hit_rate` (V25) | live `pg_views` |

Renaming a table column keeps the view working but the view still outputs `tenant_id`. The views must be dropped and recreated.

Dev rows (2026-12-08; recount in Step −1):

| tenant_id | agent_run | step_result | `board_project` row? |
|---|---|---|---|
| `db:proof` | 5 | 5 | yes |
| `db:phase1-demo` | 3 | 9 | yes |
| `db:e2e-demo` | 1 | 5 | yes |
| `db:test` | 6 | 9 | no (test leftovers) |
| `db:b1proof` | 1 | 1 | no (B1 proof, project gone) |
| `stub:test` | 26 | 39 | no (GitHub-era stub board; card ids are not board cards) |

`card_dependency_wait` is empty.

### Code that uses the tenant

| Place | Use |
|---|---|
| `Clients/TenantIdentifier.cs` | `ITenantIdentifier { Value, Provider, ShortHash }`, `TenantIdentifier`, `TenantIdentifierFactory.Create(DbBoardOptions?)` → `db:{project}`; `ShortHash` = first 4 bytes hex of SHA-256(`db:{project}`) |
| `Processing/PgRunStore.cs` | Every SQL statement (`tenant_id = $1`), about 20 sites; doc line 11 mentions `CardClaimService` |
| `Processing/PgMetricsStore.cs` | Every query, about 16 sites, incl. joins `w.tenant_id = e.tenant_id` (301), `a.tenant_id = b.tenant_id` (398) |
| `Processing/PgDependencyWaitStore.cs` | Upsert + resolve |
| `Processing/IRunStore.cs` | Doc comments "(tenant, card, state)" (70, 85, 112) |
| `Processing/AgentRunner.cs` | Ctor `ITenantIdentifier tenant` (21); session container `aiboard-{tenant.ShortHash}-{cardId}` (2606); comments 197, 361 |
| Docker executors | `BuildContainerName` → `{prefix}-{tenant.ShortHash}-{cardId}-{suffix}`: `DockerClaudeAgentExecutor` 346, `DockerClaudeQwenAgentExecutor` 359, `DockerCodexAgentExecutor` 421, `DockerOpenCodeAgentExecutor` 476 and `-struct-` 857 |
| `Processing/Steps/StepCheckRunner.cs` | `aiboard-chk-{tenant.ShortHash}-…` (105) |
| `Processing/ContainerReaper.cs` (B4) | Name regex built from the tenant hash |
| `Program.cs` | `TenantIdentifierFactory.Create` (446-453); log "Tenant: …" (537-538) |
| `TaskBoard.Board/Clients/Db/DbBoardOptions.cs` | Doc "Also the tenant identifier" (11) |
| `RerunCacheGate` | Goes through `IRunStore`; no direct tenant use. Its private `ShortHash(string)` formats hashes for logs and is unrelated |
| Tests | 38 files: `Helpers/TestTenant.cs` (`db:test`, hash `deadbeef`), `FakeTenant` in `StepLoopRunnerTests` (529), `TenantIdentifierTests`, `DbBoardClientTests.TenantFactory_Db_UsesProjectSlug` (197), `PgRunStoreCandidateUniqueIndexTests` (deletes by `tenant_id`), `deadbeef` container-name assertions (`DockerCodexAgentExecutorTests` 171-174, `DockerOpenCodeAgentExecutorDiagnosticsTests` 563). B5's proof test may filter `step_result` by `tenant_id`; the grep finds it |
| `MetricsRunner` | Prints no project; output is per-process project already |
| Grafana `grafana/dashboards/aiboard-metrics.json` | 10 panels, **no tenant filter at all**: they mix every project today |
| Docs | `Readme.md` "Multi-Tenant Database" (429-435); `Agent.md` 144, 695, 887; `docs/ClaudeQwenSandbox.md` 110, `CodexSandbox.md` 148, `OpenCodeSandbox.md` 109, 239; `docs/RerunRedesign.md` 161, 208, 233, 283; `memory-bank/systemPatterns.md` (≈26 lines incl. "Multi-Tenant DB Partitioning" 372-390, DB tables 647-711, component rows 484-486, container naming 202); `techContext.md` 50, 68; `projectBrief.md` 36 |

## Design

### Words

- **Project id**: `board_project.project_id`, the slug (`^[a-z0-9][a-z0-9-]{0,62}$`, `BoardApi.ProjectSlug`). The only key.
- **Project hash**: 8 hex chars of SHA-256(project id). Only for Docker container names, where a slug with dashes would make the B4 reaper regex ambiguous (`demo` vs `e2e-demo`).

### V37: `db/migrations/V37__project_key.sql`

Workers and the API stopped while it runs. One transaction (Flyway default for Postgres).

```sql
-- V37: one project key. Run tables use board_project.project_id instead of 'db:{project}'.
DROP VIEW IF EXISTS v_cache_hit_rate, v_evaluator_reliability, v_slot_outcomes,
    v_provider_role_metrics, v_candidate_outcomes, v_card_rework, v_card_metrics,
    v_step_duration, v_run_metrics;

-- Keep only rows of projects that exist on the board. Drops GitHub-era stub rows and test leftovers.
DELETE FROM step_result WHERE tenant_id NOT IN (SELECT 'db:' || project_id FROM board_project);
DELETE FROM agent_run  WHERE tenant_id NOT IN (SELECT 'db:' || project_id FROM board_project);
DELETE FROM card_dependency_wait WHERE tenant_id NOT IN (SELECT 'db:' || project_id FROM board_project);

ALTER TABLE step_result DROP CONSTRAINT fk_step_result_agent_run;
UPDATE agent_run            SET tenant_id = substr(tenant_id, 4);
UPDATE step_result          SET tenant_id = substr(tenant_id, 4);
UPDATE card_dependency_wait SET tenant_id = substr(tenant_id, 4);
ALTER TABLE agent_run            RENAME COLUMN tenant_id TO project_id;
ALTER TABLE step_result          RENAME COLUMN tenant_id TO project_id;
ALTER TABLE card_dependency_wait RENAME COLUMN tenant_id TO project_id;

ALTER TABLE agent_run ADD CONSTRAINT fk_agent_run_project
    FOREIGN KEY (project_id) REFERENCES board_project(project_id) ON DELETE CASCADE;
ALTER TABLE step_result ADD CONSTRAINT fk_step_result_agent_run
    FOREIGN KEY (project_id, run_id) REFERENCES agent_run(project_id, run_id) ON DELETE CASCADE;
ALTER TABLE card_dependency_wait ADD CONSTRAINT fk_card_dependency_wait_project
    FOREIGN KEY (project_id) REFERENCES board_project(project_id) ON DELETE CASCADE;

-- Names that still say "tenant".
ALTER INDEX idx_agent_run_tenant_card          RENAME TO idx_agent_run_project_card;
ALTER INDEX idx_agent_run_tenant_card_state    RENAME TO idx_agent_run_project_card_state;
ALTER INDEX idx_agent_run_tenant_started       RENAME TO idx_agent_run_project_started;
ALTER INDEX idx_step_result_tenant_run         RENAME TO idx_step_result_project_run;
ALTER INDEX idx_step_result_tenant_card        RENAME TO idx_step_result_project_card;
ALTER INDEX idx_step_result_tenant_card_state  RENAME TO idx_step_result_project_card_state;
ALTER INDEX idx_step_result_tenant_started     RENAME TO idx_step_result_project_started;
ALTER TABLE step_result RENAME CONSTRAINT uq_step_result_tenant_run_step TO uq_step_result_project_run_step;

-- Recreate the nine views: latest definitions with tenant_id → project_id.
CREATE VIEW v_run_metrics AS …          -- from V16
CREATE VIEW v_card_metrics AS …         -- from V16
CREATE VIEW v_card_rework AS …          -- from V16
CREATE VIEW v_step_duration AS …        -- from V22
CREATE VIEW v_candidate_outcomes AS …   -- from V22
CREATE VIEW v_provider_role_metrics AS … -- from V22
CREATE VIEW v_evaluator_reliability AS … -- from V22
CREATE VIEW v_slot_outcomes AS …        -- from V21
CREATE VIEW v_cache_hit_rate AS …       -- from V25
```

- Copy each view body from the migration named; change only `tenant_id` → `project_id`. Step −1 checks the result against the live definitions.
- `card_id` stays `TEXT` in the run tables. Turning it into a `BIGINT` FK to `board_card` is deferred.
- `step_result` keeps its own `project_id` (cache-lookup index leads with it).

### Worker (`lambda/src/TaskBoard.Worker/`)

- **`Clients/ProjectKey.cs`** replaces `Clients/TenantIdentifier.cs` (delete it):
  ```csharp
  public sealed class ProjectKey
  {
      public ProjectKey(string id)   // throws ArgumentException unless ProjectSlug.IsValid(id)
      public string Id { get; }
      public string ShortHash { get; } // 8 hex, SHA-256(id), first 4 bytes
      public static ProjectKey FromOptions(DbBoardOptions? options) // InvalidOperationException naming DbBoard:Project when missing or invalid
      public override string ToString() => Id;
  }
  ```
  A class, not an interface: tests build `new ProjectKey("test")`.
- **`TaskBoard.Board/ProjectSlug.cs`** (new): `public static partial class ProjectSlug { public static bool IsValid(string? id); }` with the regex now private in `BoardApi`. `BoardApi` uses it (4 sites: `BoardApi.cs` 53, 198; `BoardApi.Steps.cs` 97, 112). B7 reuses it for `init`.
- **Stores:** `PgRunStore`, `PgMetricsStore`, `PgDependencyWaitStore` take `ProjectKey project`; every `tenant_id` → `project_id`, every `tenant.Value` → `project.Id`. Fix the `CardClaimService` doc line in `PgRunStore`.
- **`IRunStore`** doc comments: "(project, card, state)".
- **Container names:** `ITenantIdentifier tenant` → `ProjectKey project` in the four Docker executors, `StepCheckRunner`, `AgentRunner` (session name) and B4's `ContainerReaper`. Shape unchanged: `{prefix}-{project.ShortHash}-{cardId}-{suffix}`. `DockerAgentOptionsBase.ContainerNamePrefix` doc: `{prefix}-{projectHash}-{cardId}-{suffix}`.
  - The hash input changes from `db:{project}` to `{project}`, so names change once. Workers are stopped for V37 (Step −1 checks no `aiboard-` agent containers exist).
- **`Program.cs`:** register `ProjectKey.FromOptions(dbBoardOpts)` as a singleton instead of the tenant. Log line: `Project: {Id} (container tag {ShortHash})`.
- **`MetricsRunner`:** takes `ProjectKey`; header becomes `=== aiboard metrics — project {Id} — {since}{card} ===`.
- **`DbBoardOptions`** doc (11): "Project id (`board_project.project_id`). Also the run-data key and the polling board id."
- **Residue check (queue claim table):** `git grep -n "card_state\|processed_events\|CardClaimService" -- lambda` returns nothing after the `PgRunStore` doc fix.

### Grafana (`grafana/dashboards/aiboard-metrics.json`)

- Add a dashboard variable:
  ```json
  "templating": { "list": [ {
    "name": "project", "label": "Project", "type": "query",
    "datasource": "aiboard-postgres",
    "query": "SELECT project_id FROM board_project ORDER BY project_id",
    "refresh": 1, "multi": false, "includeAll": false } ] }
  ```
- Every panel filters `project_id = '$project'`: the 3 `agent_run` panels, the 2 `v_provider_role_metrics` panels, `v_run_metrics`, `v_card_metrics`, `v_step_duration`, `v_card_rework`, and both CTE legs of "Cycle Time per Story Point" (`latest_estimate` and `card_cycle`). The rate-limit panel uses `v_run_metrics` (no `failure_reason` change).
- Bump `version`. Slugs are `[a-z0-9-]`, so raw interpolation is safe.

### API, web

No change beyond `ProjectSlug`. The e2e cleanup (`DELETE … board_project`) now also removes that project's runs through the cascade.

## Tests

### Worker (`lambda/tests/TaskBoard.Worker.Tests/`)

- **New `Helpers/TestProject.cs`** (replaces `Helpers/TestTenant.cs`): `public static readonly ProjectKey Key = new("test");`.
- **New `Helpers/TestDb.cs`:** shared `ConnectionString` (`TASKBOARD_TEST_PG_CONNECTION` or the compose default), `TryOpenAsync()` (null when unreachable, as today), `EnsureProjectAsync(ds, id, name)` (`INSERT … ON CONFLICT DO NOTHING`), `DeleteProjectAsync(ds, id)` (cards, then project; runs cascade). B7 adds the "required in CI" switch here.
- **Sweep (mechanical):**
  - `TaskBoard.Worker.Tests.Helpers.TestTenant.Instance`, `Helpers.TestTenant.Instance`, `new TestTenant()` → `TestProject.Key`.
  - Delete `FakeTenant` in `StepLoopRunnerTests` (529); use `TestProject.Key`.
  - `deadbeef` container assertions → `$"-{TestProject.Key.ShortHash}-"` (`DockerCodexAgentExecutorTests` 171-174, `DockerOpenCodeAgentExecutorDiagnosticsTests` 563). Leave the unrelated `deadbeef` strings in `GitWorkspaceManagerTests`, `RerunCacheGateTests`, `TaskFileManagerTests`.
  - `AgentRunnerSessionTests` 606 comment.
  - `PgRunStoreCandidateUniqueIndexTests`: use `TestDb`; seed project `test-{guid8}` with `EnsureProjectAsync`; clean up with `DeleteProjectAsync`.
  - B5's proof test: any `tenant_id` filter → `project_id`; its `PgRunStore` gets `new ProjectKey(project)`.
- **Rename `Clients/TenantIdentifierTests.cs` → `Clients/ProjectKeyTests.cs`:**
  - `FromOptions` with null, empty, `"My Project"`, `"-x"` → `InvalidOperationException` naming `DbBoard:Project`.
  - `new ProjectKey("whitehole").ShortHash` = first 4 bytes of SHA-256(`"whitehole"`) as lower hex; 8 chars; stable; differs from `"e2e-demo"`.
  - Delete `DbBoardClientTests.TenantFactory_Db_UsesProjectSlug` (197); `ProjectKeyTests` covers it.
- **New `Stores/MetricsProjectSeparationTests.cs`** (real DB, skips like the other DB tests when Postgres is down):
  - Seed `t-a-{guid8}` and `t-b-{guid8}`.
  - A: 2 runs (COMPLETE, ERROR with `RATE_LIMIT`), steps incl. one `cache_hit` row and one candidate group + evaluator. B: 1 run that reuses one of A's `run_id`s and the same `card_id` text, plus one step.
  - Assert per project: `GetRunSummaryAsync` totals, `GetCardMetricsAsync`, `GetTopStepDurationsAsync`, `GetReworkCardsAsync`, `GetProviderRoleMetricsAsync`, `GetCacheHitRateAsync`, `GetEvaluatorReliabilityAsync`, `GetCandidateHeadToHeadAsync` see only their own rows.
  - `PgRunStore(A).GetMostRecentCompleteForStepAsync` and `GetStepAttemptCountAsync` ignore B's same-key rows.
  - `PgDependencyWaitStore`: A records a wait; B resolves the same card ids; A's row stays open.
  - `DeleteProjectAsync(B)` → B's `agent_run`/`step_result` rows gone; A's unchanged.
  - Insert of an `agent_run` for an unknown project → FK violation (23503).
  - Prints a table: project, runs, steps, cache rows.
- **`MetricsRunnerTests`:** header names the project.
- **`ContainerReaperTests`** (B4): build with `TestProject.Key`; still rejects a different project's hash.

### API (`lambda/tests/TaskBoard.Api.Tests/ApiTests.cs`)

- Existing create-project slug tests keep passing through `ProjectSlug`. No new test.

### Playwright

None (no UI change). Run the suite once to confirm the cascade doesn't break cleanup.

## Docs

- **`memory-bank/systemPatterns.md`:**
  - Replace "Multi-Tenant DB Partitioning" (372-390) with "Project key":
    > Run data is keyed by `board_project.project_id`. `ProjectKey` (`Clients/ProjectKey.cs`): `Id` (slug, validated by `TaskBoard.Board.ProjectSlug`), `ShortHash` (8 hex of SHA-256(id), container names only). Singleton from `DbBoard:Project`, fail-fast. Tables `agent_run`, `step_result`, `card_dependency_wait` carry `project_id` (V37); `agent_run.project_id` FK → `board_project` `ON DELETE CASCADE`; `step_result` FK `(project_id, run_id)` cascades. Views project `project_id`; `PgRunStore`/`PgMetricsStore`/`PgDependencyWaitStore` filter on it. Container names `{prefix}-{ShortHash}-{cardId}-{rand}`. Grafana filters by its Project variable.
  - DB tables section (647-711): `tenant_id` → `project_id`, FK and cascade; views table "projects `project_id`"; the `PgMetricsStore` sentence.
  - Component table (484-486): `ProjectKey` row replaces `ITenantIdentifier / TenantIdentifierFactory`; stores "scoped to `project_id`".
  - Container naming (202) and DB board paragraph (108) "Tenant `db:{Project}`" → "Project key = `DbBoard:Project`".
- **`memory-bank/techContext.md`:** V37 in the migration chain; decided item (68) rewritten for `ProjectKey`.
- **`memory-bank/projectBrief.md`** (36): "multiple projects share one Postgres; run data keyed by project id".
- **`Readme.md`:** replace "Multi-Tenant Database" (429-435) with "Several projects, one database": project id is the key, metrics stay separate, container names carry an 8-char project hash.
- **`Agent.md`:** 144 (config comment), 695 (`(project_id, candidate_group_id, candidate_index)`), 887 (operational note).
- **`docs/ClaudeQwenSandbox.md`, `CodexSandbox.md`, `OpenCodeSandbox.md`:** container name shape `{projectHash}`.
- **`docs/RerunRedesign.md`:** "(tenant, card, state, step)" → "(project, card, state, step)" (4 places).
- **`docs/Roadmap.md`:** mark B6 done after the proof.
- No new `docs/` file, so no README index change. No Decisions entry unless the owner overrides a default.

## Order of work

**Step −1 (A, before V37):**
- `SELECT max(version::int) FROM flyway_schema_history` = 36 (B5 applied). Workers and the API stopped. `docker ps -a --filter name=aiboard- --format "{{.Names}}"` shows no agent containers (only compose services).
- Recount the rows per `tenant_id` in the three tables and per `board_project`; report what V37 will delete.
- `pg_dump -U aiboard -t agent_run -t step_result -t card_dependency_wait aiboard` to the scratchpad (not the repo).
- Save `pg_get_viewdef` of the nine views to the scratchpad.
- Dry-run V37 inside `BEGIN … ROLLBACK` (`docker compose exec -T postgres psql …`). Inside the transaction, compare each new `pg_get_viewdef` with the saved one after replacing `tenant_id` with `project_id`: they must match. Report row counts kept.

**Step 0 (A):**
- V37 (`docker compose run --rm migrate`).
- `ProjectSlug`, `ProjectKey`, all `lambda/src` edits, `Helpers/TestProject.cs`, `Helpers/TestDb.cs`.
- Delete `TestTenant.cs` and `TenantIdentifier.cs` last. Until B finishes the sweep, the test project does not build; A verifies with `dotnet build lambda/src/TaskBoard.Worker lambda/src/TaskBoard.Api`.

Then, in parallel, with disjoint files:
- **Executor A (Sonnet):** `ProjectKeyTests`, `MetricsProjectSeparationTests`, `MetricsRunnerTests`, `PgRunStoreCandidateUniqueIndexTests`, `ContainerReaperTests`, B5's proof test; `grafana/`.
- **Executor B (Haiku):** the mechanical test sweep (every other test file), then the docs list above (`Readme.md`, `Agent.md`, `docs/` except `docs/plans/` and `Roadmap.md`, `memory-bank/`), using the replacement text in "Docs". No code outside `lambda/tests/`.

**Finish (A, after B):** review B's diff; full `dotnet build` + `dotnet test` (worker and API), `npm run test:e2e`, the proof grep, the proof test with its table, then the owner's Grafana screenshots. Mark B6 done in the Roadmap.

**Model:** Sonnet for A: the migration (FK swap, view recreation, delete rules) and the store queries with self-joins need care. Haiku for B: a find-and-replace over about 35 test files and docs with exact target text. If B's build breaks in a non-mechanical spot, hand that file to A.

## Risks

- **A view recreated from an outdated migration.** Step −1 compares against the live definitions inside the dry run.
- **FK breaks a writer.** A worker writing runs for a project with no `board_project` row now fails. Real cards always have a project row (cards reference it). Tests that wrote runs under a made-up tenant must seed the project; the build and the DB tests find them.
- **Deleting rows is irreversible.** Only rows of projects that don't exist (GitHub-era stub board, test leftovers). The dump in the scratchpad is the backup.
- **Container names change once.** A container left from before V37 would not match the B4 reaper's new hash. Step −1 checks none exist; the startup orphan check (prefix-based) still lists any.
- **Invalid slug in an existing config.** `ProjectKey` now refuses `DbBoard:Project` values that the API would refuse anyway. Dev projects all pass.
- **B5 churn.** B5's proof test and `AgentRunner` are being edited. Start B6 after B5's build is green.

## Deferred

- `card_id` as `BIGINT` with an FK to `board_card` in run tables.
- A metrics screen in the web board (Roadmap Phase 5).
- Per-project metrics from one `--mode metrics` call (today: one project per process, set by `DbBoard:Project`).

## Owner decisions (defaults chosen; say if you want otherwise)

1. **`ITenantIdentifier` becomes `ProjectKey`** (id + 8-char hash). The word "tenant" leaves the code and current docs.
2. **V37 deletes run rows of projects that don't exist:** `stub:test` (GitHub-era stub board, 26 runs), `db:test` (6) and `db:b1proof` (1). The three real projects keep their rows, re-keyed. The alternative, keeping them under a `legacy` project, would add a fake project to the board's project picker and mix GitHub issue numbers with board card numbers.
3. **Run data belongs to its project:** FK with `ON DELETE CASCADE`. Deleting a project deletes its run history and metrics.
4. **Container names hash the bare project id.** Names change once at V37; stop workers first.
5. **Grafana gets a Project picker,** and every panel filters on it. Today the panels add up all projects.

## Decisions from the plan review (binding; they override anything above)

1. **Test sweep in Step 0:** one substring replace, `TestTenant.Instance` → `TestProject.Key`, keeping any namespace qualifier. `TestProject` lives in namespace `TaskBoard.Worker.Tests.Helpers`. A hand-edits the rest:
   - `FakeTenant` in `StepLoopRunnerTests`
   - `DbBoardClientTests` (around 197–201)
   - the `deadbeef` asserts

   The test project must build before the A/B split. There is no Haiku sweep of tests. Do the replace with `sed -i` on exact literals or the Edit tool, never with Python escapes.
2. **The proof grep must come back empty.** Also fix these sites:
   - `DockerClaudeQwenAgentExecutorDiagnosticsTests.cs:318` ("for tenant" → "for account")
   - test names `BuildContainerName_IncludesTenantHashAndOcPrefix` and `BuildContainerName_HasPrefixTenantCardSuffix`
   - comments in `DockerOpenCodeAgentExecutorDiagnosticsTests.cs:562`, `DockerClaudeAgentExecutorTests.cs:560`, `DockerCodexAgentExecutorTests.cs:171` and `PgRunStoreCandidateUniqueIndexTests.cs:13,90`
   - `Program.cs:428` comment
   - all 5 hits in `docs/RerunRedesign.md`
   - `memory-bank/systemPatterns.md` (OpenCode row `{tenantHash}`)
   - the `memory-bank/techContext.md` migration chain wording for V15/V16 (reword to "V15 run tables rebuilt per key, V16 metrics views"; V37 renames to `project_id`)
3. **Memory-bank edits belong to Executor A** (Sonnet), not Haiku. Find the text by its content, not by line number. Haiku does only the single-token swaps in the sandbox docs, `Readme.md`, `Agent.md` and `RerunRedesign.md`.
4. **The proof test also covers:**
   - `PgMetricsStore.GetCycleTimePerPointAsync`, with estimates seeded in both projects
   - `PgRunStore.GetLatestRunStepResultsAsync`, `GetStepResultsForCardAsync` and `GetEarliestStateEntryShaAsync`
   - writes under a shared `run_id`: `CompleteRunAsync`, `UpdateRunEstimateAsync`, `UpdateCandidateEvaluationAsync`, `FlagWinnersRegressedForRunAsync` and `UpdateStateEntryShaForCardStateAsync` on project A leave project B's row untouched
   - a schema assert: no `tenant_id` column in `public`
   - each of the nine views returns per-project counts for `WHERE project_id = $1`
5. **Step −1:** inside the `BEGIN … ROLLBACK` dry run, assert that no column, index or constraint name still contains `tenant`.
6. **Grafana:**
   - Use `project_id = ${project:sqlstring}`.
   - The "Card Cycle Time" and "Rework Events" panels get a `WHERE`, not an `AND`.
   - Add a `templating` block.
7. The `PgRunStore` join `ar.tenant_id = sr.tenant_id` (around 524) becomes a `project_id` join. Fix the stale header comment in `PgMetricsStore` (line 8).
8. **Doc wording:** `card_id` is globally unique, so the container-name hash exists only to scope the B4 reaper to one project.
9. The file name is `memory-bank/projectbrief.md` (lower-case b).

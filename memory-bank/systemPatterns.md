# System Patterns

## Architecture Overview

### Direct Agent Mode (current primary flow)
```
CLI invocation: dotnet run -- --mode agent --card-id N --workspace .   (--board-id defaults to DbBoard:Project; a different value is refused)
    ↓
AgentRunner (C#)
    ↓ fetch cards
ITaskBoardClient (DbTaskBoardClient, Postgres)
    ↓ claim the card in place (it stays in its column)
    ↓ create git worktree, write task files + comments file
    ↓ execute steps sequentially (each step = Claude CLI subprocess)
Post-process: update card body, write step events, move to outcome column
```

### Polling Mode
```
dotnet run -- --mode polling --workspace .
    ↓ scans all cards on the board
    ↓ finds cards in "Ready for" trigger columns
    ↓ picks highest-priority card (via the `priority` column)
    ↓ runs AgentRunner.ExecuteAsync() same as agent mode
```
DB board: `PgBoardChanges` (V32 trigger `board_card_changed` on INSERT / UPDATE OF column_name, claim_token → `pg_notify('aiboard_board', project_id)`; one LISTEN connection on its own non-pooled `NpgsqlDataSource` (Program.cs DI), reconnect every 5s on failure, one pending signal so changes during a run aren't lost). `PollingRunner` uses `DbBoard:Project` as the project for the listener; polling mode on the DB board defaults `--board-id` to it and fails at startup if they differ. Idles on `WaitAsync(min(SafetyPollInterval=60s, IdleWait))` instead of exponential backoff; `IdleWait` = remaining lease (computed in SQL, `BoardCard.ClaimRemaining`) of the earliest live claim + 2s, so a dead worker's card is retried right after its lease ends. Selection skips cards with a live claim (`BoardCard.ClaimedUntil`). A card whose run throws is deferred for `SafetyPollInterval` (selection skips it; expired entries dropped); so is one still in the state that was picked after the run (incl. `ClaimedElsewhere`) unless the result has `RunAgain` (`ShouldDefer`; a null re-read or a card that moved to another state = do not defer). Auto-accepted steps return `RunAgain`, so the next step starts at once. Without a listener (tests only) the runner falls back to adaptive backoff.

### Metrics Mode
```
dotnet run -- --mode metrics [--card-id N | --since 7d]
    ↓
MetricsRunner (C#)
    ↓ queries PostgreSQL via IMetricsStore / PgMetricsStore
    ↓ aggregates agent_run + step_result data (SQL views)
Formats and prints metrics table to stdout
```

Every mode requires `DbBoard:Project` + `Database:ConnectionString`. `BoardProvider` unset = `db`; any other value → startup error. GitHub is only a git remote.

## Core Design Patterns

### State Machine
Board columns are the authoritative state of a card. By default, each state key in the workflow config equals the column name. With `WorkflowState.Column`, multiple states can share a single column, disambiguated by card filters (field values, assignee, labels). The centralized `WorkflowConfig.ResolveState(BoardCard)` method replaces all direct dictionary lookups — it matches card column name to effective column, evaluates filters, and throws `InvalidOperationException` on ambiguity. The AgentRunner determines transitions deterministically based on workflow config.

### Multi-Step Execution
States can define multiple sequential steps, each with its own role (and therefore model) and task prompt. Steps execute in order within the same worktree. Communication between steps happens via:
- **Task file on disk** (`/.aiboard/tasks/{id}.md`) — READ-ONLY view: front matter (incl. `type`) + brief + visible sections (`CardDocument.Render`, `## {Title}` each; owner-edited sections add "Edited by the owner; this text overrides earlier agent output."). Rewritten before every step that runs, before the gate and before each optional step, with that step's visible sections (`SectionReads.Resolve`). Agent edits are dropped; a `run` event (outcome `warning`) is logged. Agents write only via `section_update` → `card_section` row (key = step `section`, default step name; optional steps `optional:{name}`; `leave` = no write; whitespace-only `replace` skipped).
- **Comments file on disk** — refreshed after each step's event is written, so subsequent steps see prior step output as a conversation chain.
- **Step events** — each step appends a `card_event` (`kind=step`, `step_name`) on the card. `board_comment` holds only what people write; the worker has no comment-writing API.
- **Run event** — `kind=run` when run lifecycle feedback is needed: merge kickback, git post-processing note, or unexpected run error.

If any step returns non-COMPLETE, the chain halts and the card transitions based on that outcome.

**Step-only state shape.** Valid `agent_run` states declare a non-empty `Steps` array. `WorkflowConfigValidator.Validate` rejects `state.Role`, `state.TaskPrompt`, `state.TaskPromptFile`, and any `agent_run` state without `Steps`. Legacy fields remain on `WorkflowState` only for JSON deserialisation. `WorkflowConfig.Normalised()` is a no-op pass-through kept for compatibility with existing callers.

**Deterministic re-run cache (v2).** `RerunCacheGate.EvaluateAsync` runs before each step (single-agent and candidate-group). Input hash (`v2\n` prefix, `RerunHashBuilder`) = title + type + brief, human comments (`board_comment`, id order; `card_event` never hashed), the step's **read** sections sorted `key=hash|absent`, step config JSON (provider/model/candidates/slots/`section`/`reads`/`writesDescriptionSection`/prompts), system prompt, task prompt. Priority and estimate are not hashed. Read set (`SectionReads.Resolve`): explicit `reads` = those ∪ own key; no `reads` = every section on the card except those written by later main steps of the state and the state's optional steps; hashed = visible minus own key. Hit iff most recent `COMPLETE` canonical `step_result` for `(card, state, step)` (`candidate_group_id IS NULL`) has equal `input_hash` AND (`section_output_hash` null OR own section still exists). Owner edit of own section = hit (owner text stays); readers miss; deleted own section = miss. On hit `AgentRunner` skips the LLM call, returns synthetic `COMPLETE` from `output_summary`, persists a cache-hit row, appends `cache_hit` event. Gate hashes the state's step sections. Not cached: producesContract/producesFixes, optional steps, step loop. Proof: `TypedCardDataProofTests.DesignEdit_RerunsExactlyTheStepsThatReadIt`. Human doc: `docs/RerunRedesign.md`.

### Current Multi-Step Configurations
**Ready for Design** (4 steps: opus 4.6 via `senior_engineer` + haiku via `estimator`):
1. `review_related_tickets` — scan related tickets, assess impact
2. `create_design` — produce technical design
3. `review_design_conflicts` — verify no cross-ticket conflicts
4. `estimate_ticket` — calibration-based size estimation (haiku via `estimator`)

**Ready for Tasking** (1 step: opus 4.6 via `senior_engineer`):
1. `generate_tasks` — decompose user story into child tasks with best-guess estimates; `generationConfig` creates `task`-typed cards in "Ready for Design" linked to parent, copies priority

**Ready for Implementation** (2 steps):
1. `implement` — write code (sonnet 4.6 via `implementer`)
2. `code_review` — review changes (sonnet 4.6 via `code_reviewer`)

**Ready for Test** (2 steps):
1. `qa_validation` — test validation (opus 4.6 via `qa`)
2. `update_documentation` — memory bank documentation update (sonnet 4.6 via `implementer`)

### Gate Checks
After all steps complete for a state, a `gateCheck` runs a lightweight agent (`gate_checker` on Haiku) to validate the output before transitioning. Gate checks are configured for all three agent states: **design, implementation, and test**. On failure, card moves to `GATE_FAIL` target (typically back to the trigger column for retry).

Gate checks can also request **optional specialist-reviewer steps** from a per-state catalog (see below).

### Optional Specialist-Reviewer Steps
Each agent state defines an `optionalSteps` catalog of specialist reviews. The gate check agent sees the catalog and can request any subset via `requestedSteps` in its output. If requested, `AgentRunner.ExecuteOptionalStepsAsync` executes them sequentially before transitioning.

**Catalogs by state:**
- **Ready for Design** — 12 optional reviews (UX, UI, infrastructure, data modeling, API, security threat model, performance, accessibility, legal/regulatory, migration, cost, observability)
- **Ready for Implementation** — 12 optional reviews (security audit, SOC2 compliance, infrastructure, performance, accessibility, API contract, database, dependency, UI/visual, error handling, i18n, privacy)
- **Ready for Test** — 10 optional reviews (security, performance, accessibility, integration, edge cases, regression risk, data integrity, compliance, disaster recovery, monitoring/alerting)

**Roles used:**
- `specialist_reviewer` (sonnet 4.6) — most optional steps
- `senior_specialist_reviewer` (opus 4.6, `effort: max`) — high-stakes reviews (legal/regulatory, SOC2 compliance, privacy)

**Prompt files:** `prompts/optional-steps/{design,impl,test}/<step_name>.md`

### Working flag (no working columns)
A card stays in its stage column while a worker runs it. The live claim is the only working signal. `board_card` V35: `claimed_by` (worker display name), `claimed_at_utc`, `claimed_column` next to V31 `claim_token`/`claim_expires_utc`. Working rule (`CardWorkingRule`, one SQL constant, DB time): `claim_token IS NOT NULL AND claim_expires_utc > NOW() AND column_name = claimed_column`, evaluated `IS TRUE`; `ClaimedUntil` = any live lease. `CardClaimGuard` claims every gate type in place (`PgCardClaims.TryClaimAsync(card, column, token, claimedBy, lease)` → `ClaimResult(Won, TookOverFrom, ClaimedAtUtc)`), lease 2 min renewed every 40s. A card the owner moves (API / `CardEffect`) gets `claimed_column = NULL`: the lock stays, the flag goes. Takeover of an expired claim logs a warning and `ContainerReaper` removes (by container id) that card's agent containers on this host created BEFORE the new claim (`docker ps -a` ID/Names/CreatedAt, no name prefilter) before the run. No recovery pass: a dead worker's card is picked up again when the lease ends. Workflow files may not contain `IN_PROGRESS` transitions or `in_progress` gate types; `WorkflowConfigValidator` and `WorkflowColumns.Load` reject them.

**Fencing (stale worker).** `PgCardClaims.RenewAsync` never revives an expired lease (`claim_expires_utc > NOW()`). `ClaimLease` cancels the run (`onLost`) when no renewal is confirmed before the last confirmed lease end minus `SafetyMargin` (15 s, max lease/4), by a local monotonic clock, even if a renewal call is stuck. `CardClaimGuard` sets `ClaimFence(cardId, token)` (AsyncLocal) for the run; for THAT card `DbTaskBoardClient` writes (move, body, labels, fields) and `PgCardEvents.AddAsync` add `claim_token = token` in the same statement; 0 rows → `ClaimLostException` (an `OperationCanceledException`: runners stop, no transitions/events; guard returns `ClaimedElsewhere`). Other cards (parent progress, created children) are not fenced; release is token-matched. `ProcessRunner`/`GitWorkspaceManager.RunGitAsync` rethrow caller cancellation (never `TimeoutException`/`GitOperationException`), so a lost claim never sends a card to Error; `StepLoopRunner` skips requeue/fail on `ClaimLostException`. Owner-side moves (`CardEffect`, `MoveUnlessWorkingAsync`) `SELECT … FOR UPDATE` the row, judge "working" on the locked row, then update; refusal → `CardWorkingException` (tx rolls back).

**Merge receipt.** `MergeRunner` writes a `run` event `{merged_sha, merge_receipt:"true", branch[, expected_sha]}` after the merge push and before deleting the work branch (no receipt → branch kept). A retry with no work branch and a receipt whose SHA is on `origin/{default}` (`merge-base --is-ancestor`) finishes the COMPLETE transition instead of Error. Step cards: the receipt must carry `expected_sha` equal to the current accepted tip and the merged commit must contain it; no open step.

**Step merge guard (D14).** `MergeRunner.CheckStepGuardAsync` runs for cards with `task_step` rows (`StepChain.Evaluate` via `PgStepStore.GetMergeExpectationAsync` → `MergeExpectation`); classic cards (no step rows) keep the old path (merge `origin/{branch}`). Refusals = `AgentResult(ERROR)` + comment + Error transition, nothing merged: no live steps (stale-only → fail closed); a live step not accepted; chain broken (each live step's first-attempt base == previous step's tip (accepted commit, else base); accepted attempt's base == step base); first step base not an ancestor of `origin/{default}`; an accepted commit's git first parent ≠ its recorded base; branch missing on origin (unless a receipt covers `expected_sha`); remote tip ≠ `ExpectedSha` and not a worker-owned SHA (`OwnedShas` = all attempt commits + chain bases). Remote tip = `git ls-remote origin refs/heads/{b}` (not tracking refs); lookup failure → Error refusal. Worker-owned stale tip → self-heal push `--force-with-lease=refs/heads/{b}:{actual} origin {expected}:refs/heads/{b}`. Merges the expected SHA (`MergeNoFfAsync`), not the branch tip. Guard re-runs (with fetch) before every merge retry and after the final rejected push (also reconciles "someone already merged" → COMPLETE). Branch delete: `push --force-with-lease=refs/heads/{b}:{expected} :refs/heads/{b}` (moved branch is kept + warning); receipt written first. Merge is `merge --no-ff --no-commit` (MERGE_HEAD check) then `GitWorkspaceManager.CommitPreparedMergeAsync` (single guarded commit path, see Secret handling).

### ITaskBoardClient Abstraction
Provider-agnostic interface for all board operations:
- `GetCardAsync(cardId)` / `GetBoardCardsAsync(boardId)` — read cards
- `GetCardCommentsAsync(cardId)` — read comments
- No card-body writer: `board_card.body` is the owner's brief (people only). Agent output is `ICardSections` (`TaskBoard.Board.Sections`): `ListAsync`, `ListForCardsAsync`, `WriteAgentAsync(cardId,key,content,author,sourceStep,runId)` (upsert; keeps position; null = blank skipped; `\0` stripped; >100000 chars cut with `…(truncated)`; fenced by `ClaimFence`). Impl `PgCardSections` (project-scoped via `board_card` join). `CardSection(Key, Title, Content, ContentHash, Position, UpdatedBy, UpdatedKind, SourceStep, UpdatedAt)`. API-only `WriteOwnerAsync(card,key,content,baseHash,user)` → `OwnerEdit {Saved, Unchanged, NotFound, Stale, Working}` (one conditional UPDATE; `CardWorkingRule.NotWorking`, `IS NOT TRUE`).
- `MoveCardToColumnAsync(cardId, columnId)` — state transitions
- `GetCardCommentsAsync(cardId)` — people's comments only. Worker run log goes through `ICardEvents` (`TaskBoard.Board.Events`): `AddAsync(CardEvent)` appends, or replaces by `ReplaceKey` (entry moves to the bottom); `ListAsync(cardId)`. Impl `PgCardEvents` (project-scoped, author = `AgentUser`).

Implementation: `DbTaskBoardClient` (Postgres). Tests use NSubstitute or the real DB board; no in-memory board.

**DB board (`BoardProvider=db`, the only board).** Tables V26: `board_project` (slug PK), `board_card` (`card_id` BIGSERIAL = `#N`, `column_name`, `parent_card_id`, `labels[]`, `assignees[]`, `fields` jsonb, `is_closed`, V36 typed columns `card_type` TEXT NULL (`^[a-z][a-z0-9_-]{0,31}$`, NULL = untyped), `priority` TEXT NULL (`P0`–`P9`), `estimate` NUMERIC(8,2) NULL (≥0)), `card_section` (V36: `(card_id, section_key)` PK, `content`, `content_hash` sha256 set by trigger `card_section_hash`, `position`, `updated_by`, `updated_kind` agent|owner, `source_step`, `source_run_id`; cascades with the card), `board_comment` (people only), `card_event` (V34: worker run log), `board_card_dependency`. Clients in `Clients/Db/`: `DbTaskBoardClient`, `DbCardDependencyClient`, `DbCrossReferenceResolver` (`#N` mentions; `parent_card_id` → `sub_item`/`parent_item`). Config `DbBoard:{Project, ProjectName, DefaultColumn=Backlog, AgentUser=aiboard-agent}` + `Database:ConnectionString` (both required, no default project, `StartupConfigValidator`).
**DB password (P3-1c, D22).** No password in git. `TaskBoard.Board.DatabaseConnection.Resolve(IConfiguration, defaultPathOverride?, onSecret?, environment?) → ResolvedDatabase(ConnectionString, Source, PasswordFile)`; every connection site uses it (API `Program.cs` + `LiveHub` via the `ResolvedDatabase` singleton, Worker `Program.cs`, `InitRunner`; tests via `TestDatabase.ConnectionString`). Source order: `Password=` in `Database:ConnectionString` (`ConnectionString`) → `Database:PasswordFile` (`PasswordFile`) → `AIBOARD_DB_PASSWORD_FILE` in config, else process env (`EnvironmentFile`) → `~/.aiboard/db-password` if it exists (`OwnerFile`) → `None` (Npgsql PGPASSWORD/passfile). Named file missing, folder, BOM, CR/LF, ≠43 chars `[A-Za-z0-9_-]` → `DatabasePasswordException` (path + rule, never value). `onSecret` called only when a file is read; only Worker passes `SecretRedactor.Register` (tripwire then always on). `ResolvedDatabase.Describe(Exception)`: `28P01`/`28000` by source, "No password has been provided" → fix messages; used at startup probes only (`PrerequisiteValidator.ValidatePostgresAsync(..., database:)`, `InitRunner`, API startup probe: sign-in errors fatal, unreachable DB = warning). `AgentRunProfile.MountProblem` also refuses the folder of `AIBOARD_DB_PASSWORD_FILE`. Tests: `TASKBOARD_TEST_PG_CONNECTION` wins whole, else `Resolve` (reads the owner file; the one owner file tests may read). `scripts/db-password.ps1 ensure|rotate|status` (params `-Container -ComposeProject -SecretPath -Consumers -WorkerProcessName`; sign-in test = `docker exec -e PGPASSWORD … psql -h <hostname -i>` because pg_hba trusts socket + loopback; change = `psql` over the socket, SQL on stdin with `log_min_error_statement=panic`, `log_statement=none`; refuses foreign compose project, a folder at the path; rotate/-Reset refuse while api/grafana/host worker run, `-Restart` restarts containers). Callers: `start.ps1` (`up -d --wait postgres` → ensure → migrate), `board.ps1 up` (… stop api → postgres → ensure → migrate → api), CI. Compose secret `db_password` (`${AIBOARD_DB_PASSWORD_FILE:-./.local-db/password}`) feeds `migrate` (entrypoint exports `FLYWAY_PASSWORD`), `grafana` (`$__file{}`), `api` (`Database__PasswordFile=/run/secrets/db_password`). A missing source for a service that uses it makes Docker create a folder. Proof: `DatabaseConnectionTests`, `scripts/test-db-password.ps1` (CI), `spikes/p3-1c/results.md`. Project key = `DbBoard:Project`; `--board-id` (any mode) defaults to the project slug, mismatch refused. Every query filters `project_id`; foreign-project card ids → `KeyNotFoundException`. `Metadata` = `fields` (case-insensitive) + `issueNumber` + `parentCardId` + typed keys `type`/`priority`/`estimate` (set after `fields`; estimate formatted `3`, `2.5`), so filters, `copyFields`, `updateParentSum` work unchanged; typed members `BoardCard.CardType/Priority/Estimate` are the API. `CardFields` (`Clients/CardFields.cs`) parses (`ParseType` lower-cases, `ParsePriority` upper-cases, `ParseEstimate` invariant, ≤999999.99; `ArgumentException` with plain message). `SetFieldAsync`/`ClearFieldAsync`/`CreateCardAsync.FieldValues`: typed names (any case) → columns, others → `fields`; clearing `type` → NULL. `CreateCardRequest.CardType` = type key (wins over a `type` key). Labels starting `type:` (create, `AddLabelAsync`) → `ArgumentException("Card type is a field now: set 'type'.")`. V36 migrated `type:*` labels and `priority`/`estimate` fields to columns. Project row auto-created on first `CreateCardAsync`.

**Setup flow.** `scripts/start.ps1` (see techContext) drives: compose Postgres/migrate → UI build → `aiboard --mode init --project <slug> --workspace <repo> [--force]` (`InitRunner`, runs before host build: creates `board_project` row, merges `DbBoard.Project` into `<repo>/.aiboard/appsettings.json`, refuses a different existing project without `--force`, idempotent) → API → `--mode polling --project <slug>`. `--project` maps to `DbBoard:Project` in every mode. `ProjectGuard` (worker): agent/polling exit 1 if the project row is missing. Everything binds loopback.

**Project layout.** `lambda/src/TaskBoard.Board` (class lib): `ITaskBoardClient`, `ICardDependencyClient`, `ICrossReferenceResolver`, `CardReference`, `Clients/Db/*`; namespaces kept as `TaskBoard.Worker.*`. Referenced by Worker and Api. Api must not reference Worker (Worker content/appsettings would flow into Api output).

**Web API (`lambda/src/TaskBoard.Api`, assembly `aiboard-api`).** ASP.NET Core minimal API, default `http://127.0.0.1:5080`. Auth: `AccessAuthenticationHandler` validates `Cf-Access-Jwt-Assertion` (RS256 via `IAccessSigningKeys` → `CloudflareAccessSigningKeys`, JWKS `https://{TeamDomain}/cdn-cgi/access/certs`, 1h cache, forced refresh ≤1/min on unknown kid; issuer `https://{TeamDomain}`; audience = AUD tag; lifetime, 1 min skew). Name = `email` ?? `common_name`; key-fetch failure → 401 (stale keys kept, 30s backoff, 10s HTTP timeout). Fallback policy = `AccessOptions.IsAllowed(principal)`: name in `CloudflareAccess:AllowedEmails`, or name == `DevUser` AND claim `aiboard:auth=dev-cookie` (a JWT naming DevUser is not enough) (else 403); anonymous only `/healthz`, `/dev-login` (dev), static UI; unknown `/api/*` → authenticated 404. Middleware: CSP/nosniff/no-referrer headers; non-GET/HEAD/OPTIONS require `Sec-Fetch-Site` same-origin|none or, when absent, `Origin` equal (scheme+host+port) to the request origin or `CloudflareAccess:PublicOrigin` (else 403). `AllowedHosts` default `localhost;127.0.0.1` (the Docker board derives `localhost;<PublicOrigin host>`). DevUser honoured only if Development AND loopback AND no `Cf-Ray`/`Cf-Connecting-Ip` AND cookie `aiboard_dev` == `DevLoginKey` (random per run or `CloudflareAccess:DevKey`; set via `/dev-login?key=`; the URL is logged at startup only for the random key, a configured `DevKey` is never logged). Startup throws outside dev-login mode without `TeamDomain`+`Audience`+`AllowedEmails`, and always if `WorkflowConfigPath` (relative to content root) is missing/empty. Endpoints (`Board/BoardApi.cs`): `GET /api/me`, `GET /api/workflow` (columns from `WorkflowConfigPath`, decl. order, first state's gateType), `GET|POST /api/projects`, `GET|POST /api/projects/{p}/cards`, `GET /api/projects/{p}/cards/{id}` (card+body (the brief)+`sections[{key,title,content,contentHash,updatedBy,updatedKind,updatedAt}]`+history+parent+children+`blockedBy`+`dependencyGate`+`decisionProof`+`merge`; `history` = `board_comment` + `card_event` merged by time (ties: events, comments, id) as `{kind, step, author, body, createdAt, isAgent, eventId, state, outcome}`, kind `comment` for people (`eventId` null), `isAgent` = row came from `card_event`). `WorkflowColumns` also parses `States[{Key, Name, Column, GateType, Steps[{Name, Section, ProducesContract}], Transitions}]` (outcome → first `moveToColumn`; case-insensitive), `TerminalColumns`, `ManualEntryColumns`, `DependencyPolicy`, `SatisfiedColumns` (policy list, else terminal), `DependenciesEnforced` (enabled AND `enforcedStates` non-empty), `DependencyHoldsAt` (columns of states named by `enforcedStates` by `name` or column, case-insensitive). `decisionProof {status: events|structured|missing|none, eventIds[], sectionKey}` (`DecisionProof.Resolve`, pure). none: column not manual_gate/holding. structured: open questions, or the `producesContract` state's COMPLETE target, or the `step_loop` state's NEEDS_INFO target. Producers = states with an outcome moving to the column (event `state_name` matches workflow state `name`, fallback key, case-insensitive). Error columns (target of ERROR/MERGE_CONFLICT): latest of `step|optional` outcome ERROR, `run` outcome error|result, `step_loop` step halt (never cache_hit, notices, run warning/git_note/merge_kickback/merge_receipt). Others: latest `step` event of the producer's primary step (first step with explicit `section`, else first) with an outcome into the column, else latest `step` of any producer with a matching outcome; then `gate` events with the same `run_id`. A NEEDS_INFO column with no structured questions also accepts the latest `gate` event with outcome `escalated` or `NEEDS_INFO` from a producer state, when newer than the step headline. `MergeRunner` writes an unresolved merge conflict as `run`/`result` like its other refusals. missing = no match. Never comments, `cache_hit` or notices. `merge` (terminal columns only, else null; `MergeReceiptView.Resolve`): latest `run` event with `data.merge_receipt=true` + `merged_sha`; step cards (`PgStepStore.GetMergeExpectationAsync.HasStepRows`) need `expected_sha` = current `ExpectedSha` (null expectation when no live steps, an unaccepted step or a chain problem, as `MergeRunner.ReceiptExpectationAsync`); classic cards need none. `{status: recorded|unavailable, reason: no_receipt|older_tip|not_merged, branch, mergedSha, acceptedSha, recordedAt}`; `not_merged` = no receipt and no event from a `system_merge` state. The API never runs git. `blockedBy[{id, title, column, satisfied, type, working}]` (`DependencySatisfaction.IsSatisfied` in `TaskBoard.Board/Clients`, shared with worker `DependencyGuard`) and `dependencyGate {enforced, holdsAt[]}`. Card list summaries add `waitingSince` (`board_card.column_entered_utc`, V38 BEFORE UPDATE OF column_name trigger, moves only; `BoardCard.ColumnEnteredAt`), `unblocks` (`DbCardDependencyClient.GetOpenDependentCountsAsync`: distinct dependents not closed and not in terminal/satisfied/manual_entry columns, counted regardless of enforcement) and `steps.currentAttempt` (max `n` of the current step). `GET …/steps` evidence `{source: server (diff only)|agent, duplicatesCheckOutput}` (a log equal to non-empty `check_output` by UTF-8 SHA-256 is hidden as a duplicate, never labelled server); attempts carry `checkOutput`. `POST …/{id}/decide {fromColumn, to, note, fromColumnEnteredAt?}` → `CardEffect(MoveTo, Comment, CommentAuthor, ExpectColumn, ExpectColumnEnteredAt)`, one transaction: project-scoped `FOR UPDATE`, then `CardMovedException` (column differs, or `fromColumnEnteredAt` — the page's `waitingSince` echoed back — differs from `column_entered_utc`, so move-away-and-back refuses; omitted = column-only check), `OpenQuestionsException`, working check, comment, move; 409 messages in that order (`MovedMessage`, `OpenQuestionsMessage`, `WorkingMessage`); 400 unknown `to` or note >4000; 404 foreign card. Standalone step `accept`/`reject` set `RefuseOpenQuestions` (a stale page can't skip a batch the worker recorded; the UI re-reads everything on 409). Lock order is card row first on every path: `DecideAttemptAsync`, `DecideContractAsync`, `ProposeContractAsync`, `AnswerAllAsync`, `PgQuestionStore.AskAsync`. `AskAsync`, `AppendFixRoundAsync` and `ProposeContractAsync` lock via `CardLock.LockAsync`: under a `ClaimFence` for the card the locked row must have `claim_token` = fence token, `claim_expires_utc > clock_timestamp()` and `claimed_column = column_name` (an owner move clears it) else `ClaimLostException`, nothing written. Attempt and evidence reads in `GetStepsAsync` also carry the project predicate. API-facing reads take an optional `project` and scope in SQL: `PgQuestionStore.GetOpenAsync/GetAnsweredAsync`, `PgStepStore.GetStepsAsync/GetApprovalModeAsync/GetContractStatusAsync/GetMergeExpectationAsync`, `DecideContractAsync(…, project)`. `POST …/contract/approve` optional `{stepIds}` must equal the non-stale step ids (checked after the conditional `contract_status` update, same transaction) else 409 `PlanChangedMessage`; body presence = `IHttpRequestBodyDetectionFeature.CanHaveBody` (header fallback) AND a 1-byte peek (an empty terminating HTTP/2 DATA frame is bodyless), a body with a non-JSON content type → 415, bad JSON → 400. `…/move` stays manual only. `POST …/{id}/move` (column must exist in workflow; `DbTaskBoardClient.MoveUnlessWorkingAsync` → 409 `An agent is working on this card. Wait for it to finish.` while working, clears `claimed_column`; an API-group endpoint filter maps `CardWorkingException` from `CardEffect` moves — answers with MoveTo, contract approve/reject, step accept/reject — to the same 409 with the decision rolled back); card summaries carry `working {by, since, until}` (null unless the working rule holds); `GET /api/workflow` rejects `in_progress` gate types at load, `POST …/{id}/comments`; `PUT …/{id}/sections/{key}` body `{content, baseHash}`: blank/whitespace or >100000 chars → 400, `Saved|Unchanged` → 200 `SectionDto`, unknown key/card/other project → 404, stale hash → 409 `This section changed since you opened it. Reload to see the latest text.`, working card → 409 (`WorkingMessage`); no `aiboard-log` rule on section text. Card summaries carry `type`, `priority`, `estimate` (typed keys hidden from `fields`). Create (`CreateCardBody.Type`; `PgCardSections` built per request like `PgCardEvents`): validated before the client call, distinct 400s: `type:` label, `type`/`estimate` key in `fields`, bad `fields.priority` (valid one is routed to the column), `type` not in workflow `cardTypes` (`WorkflowColumns.CardTypes`; none declared = any valid key), invalid type key, parent missing/non-numeric; no type = untyped. Per-request `DbTaskBoardClient` with `AgentUser` = signed-in user, `DbTaskBoardClient.AddCommentAsync` (not on the interface; API only). `isAgent` comes from the table, never from text; any text is allowed in a human comment. Owner decisions are single transactions via `CardEffect(MoveTo, Comment, CommentAuthor)` (comment goes to `board_comment`): `PgStepStore.AcceptAsync/RejectAsync(…, then)`, `DecideContractAsync(card, approve, then)` (conditional on `contract_status='proposed'`), `PgQuestionStore.AnswerAllAsync(…, then, rejectAttemptId, rejectNote)` (rolls back if the attempt was already decided) → 409 on loss. Answer comments (`FormatAnswers`) quote agent text (`> ` lines, quoted option labels); owner words follow `Owner's choice|note|answer:`. Step reject also posts human comment `Change request for step {label} ({title}): {note}`. **Live stream (UX3 slices 1-2).** V39 triggers `pg_notify('aiboard_ui', '{project} {card} {L|D}')` (no content; ≤~90 bytes; same-tx duplicates collapse): `L` = card row (WHEN any shown column IS DISTINCT; lease renewal and no-op updates silent), `card_question`, `task_step`, `step_attempt` (via step), `board_card_dependency` (both cards); `D` = `card_section`, `board_comment`, `card_event`, `step_evidence` INSERT. V40: UPDATE triggers on every child table carry `WHEN (OLD.* IS DISTINCT FROM NEW.*)` (no-op updates silent; INSERT/DELETE separate triggers); a child card insert/delete also notifies its parent `L`, a re-parent notifies old and new parent. V32 `aiboard_board` (bare project id, workers) unchanged. `LiveHub` (`Api/Live`, BackgroundService singleton): own non-pooled LISTEN connection (`Keepalive=10`, `Application Name` = `LiveUpdates:ListenerName` or `aiboard-api-live-{pid}-{8hex}`, exposed `ApplicationName`), 15 s `SELECT 1` ping, reconnect after `ReconnectSeconds`; loss → `down` to all streams, every successful LISTEN (first included) → `reset` to all streams (`LiveSubscriber.Reset` also cancels a pending `down`; `Down` keeps a pending `reset`); a drain writes `reset` before `down`, so a stream queued before the loss ends `down`; handler O(1) (per-project subscriber sets, never awaits a client). `GET /api/projects/{p}/live` (SSE, `/api` group so the fallback policy applies): 404 bad/unknown project or `Enabled=false`; 204 when the token's `aiboard:exp` claim (unix s, set by `AccessAuthenticationHandler` from the validated token; absent for the dev cookie) has < `MinStreamSeconds` left; 503 `{error}` past `MaxStreams`. Headers `Content-Type: text/event-stream`, `Cache-Control: no-cache, no-transform`, `X-Accel-Buffering: no`. Frames: `retry: {RetryMs}` then `hello {serverTime, live, heartbeat}` (heartbeat = `HeartbeatSeconds`, for the client watchdog); `change {list:[ids], detail:[ids]}` (ids = strings; list wins over detail; sent `CoalesceMs` after the first change); `reset {}` (>200 pending ids or listener gap); `down {}`; `ping {}` every `HeartbeatSeconds`; `bye {reason: auth|age|shutdown}` then the response ends (auth at token exp, age at `MaxStreamMinutes` ±10%, shutdown on `ApplicationStopping`). Per-write 10 s timeout drops slow clients. Stream timers use `TimeProvider` (tests: `ManualTimeProvider`). Config `LiveUpdates:{Enabled,HeartbeatSeconds=25,MaxStreamMinutes=30,MinStreamSeconds=60,CoalesceMs=250,MaxStreams=100,RetryMs=3000,ReconnectSeconds=5,ListenerName}`. Tests: `BoardUiNotifyTests`, `LiveStreamTests`. Tests: `lambda/tests/TaskBoard.Api.Tests` (WebApplicationFactory, test RSA keys; DB tests self-clean).

**Board in Docker (BD1, D20).** The owner's always-on board = compose project `task-board` (`name:` in `docker-compose.yml`; one `task-board_pgdata` for every checkout) + overlay `docker-compose.board.yml`, driven only by `scripts/board.ps1 up|down|status [-Force] [-ConfigDir] [-ValidateOnly]` (`-p task-board -f docker-compose.yml -f docker-compose.board.yml`; never `config` without `--quiet`, it prints `board.env`). `api` = image `aiboard-api:local` (`docker/board-api/Dockerfile`: node build → sdk publish → aspnet:10.0, `USER $APP_UID`, workflows baked at `/config/`, bash `/dev/tcp` `/healthz` healthcheck), Production + `DOTNET_ENVIRONMENT` forced in compose `environment`, `Urls=http://0.0.0.0:8080`, no published port, read-only rootfs, cap_drop ALL, artifacts mounted read-only at `/data/artifacts` (API only reads them), networks `default`+`edge`. `cloudflared` (digest-pinned) only on `edge`, token via compose secret `TUNNEL_TOKEN_FILE`; tunnel route `http://api:8080`. Owner files in `%USERPROFILE%\.aiboard\`: `board.env` (exactly `CloudflareAccess__TeamDomain|Audience|AllowedEmails__0|PublicOrigin`, case-insensitive allowlist, https origin without path; BOM/NUL refused) and `cloudflare-tunnel.token` (20–4096 bytes, no BOM/NUL/whitespace-only; only the first 4096 bytes are checked, never printed). `up` order: validate (before `docker info`) → refuse foreign `com.docker.compose.project` on `aiboard-postgres` or a running host `aiboard` worker (unless `-Force`) → `build api` → `stop api` → `run --rm migrate` → `up -d --wait api` → `up -d --force-recreate cloudflared` → wait for `Registered tunnel connection` in `docker logs` (fresh container) else exit 1. `down` = `docker stop aiboard-api aiboard-cloudflared`. Postgres `restart: unless-stopped` lives in the base file (an overlay-only policy made base/overlay `up` recreate the container). The worker still runs on the host (`start.ps1 -WorkerOnly`); worker-in-Docker is a Phase 3/4 item (Roadmap §7).

**Step loop (Phase 2, DB board only).** Tables V28: `task_step` (label `1..n` | `F-n`, `done_criteria` jsonb, `check_command`, `needs_owner`, status queued|running|verifying|presented|accepted|failed, `stale`), `step_attempt` (n, base_sha, commit_sha, attempt_ref, verdict, callouts jsonb, check_status pass|fail|error|none, reject_note, auto_accepted), `step_evidence` (kind image|video|markdown|diff|log, criterion_index, artifact_sha256); `board_card.approval_mode` (checkpoints|every_step), `contract_status`. Store `TaskBoard.Board/Steps/PgStepStore`; files `FileArtifactStore` (`{sha[..2]}/{sha}`; root `FileArtifactStore.ResolveRoot`: `Artifacts:Root` must be absolute, default `%LOCALAPPDATA%/aiboard/artifacts`, shared by worker and API). Workflow `workflow.steps.json`: … → Ready for Contract (step `producesContract:true`) → Contract Review (manual) → Steps (`step_loop`) ⇄ Step Review (manual) → Ready for Code Review → Tested → Approved → Done. Contract: `AgentRunner` reads `.aiboard/contract.json` (`StepFiles.ReadContract`, ≤30 steps, each needs title + ≥1 criterion) → `ProposeContractAsync`; invalid → step ERROR. API approve → card to step-loop column. `StepLoopRunner` (one attempt per pickup; the card stays in **Steps**): every gate type including `step_loop` is claimed by `CardClaimGuard.RunAsync` (DB board only; `PgCardClaims.TryClaimAsync` in place, `Hold` lease, release after; lost claim cancels the run, which skips its transitions; claimed elsewhere → `AgentRunResult(COMPLETE, "Claimed by another worker.")`). Used by `PollingRunner.DispatchAsync` and direct `--mode agent`; the step loop never runs unclaimed. Under the claim: no unaccepted step → COMPLETE transition; current presented|failed → NEEDS_INFO target; leftover running|verifying attempt → `RequeueAsync`; else: `git fetch`; worktree `aiboard/{id}-{slug}`; new card branch starts at fetched `origin/{default}` (`CreateWorktreeFromStartPointAsync`, never workspace HEAD); reused branch, step 1: HEAD must be an ancestor of `origin/{default}` else ERROR (no attempt started); step k>1: reset+clean to `PreviousStepTipAsync` (`StepChain.TipAfter` of previous live step = accepted commit, else its base; commit absent locally → fetch live card branch + `refs/aiboard/attempts/{card}/*` before failing); unexpected local HEAD (not the expected tip) saved to `refs/aiboard/recovery/{card}/{yyyyMMddHHmmss}` + run event before the rewind; dirty worktree → `git stash push -u` (never reset away); CYCLE resets to the step's first-attempt `base_sha`; write `.aiboard/step.json` + `.aiboard/.gitignore` (`*`), run role of `state.Steps[0]` with prompt placeholders `{StepLabel} {StepTitle} {DoneCriteria} {CheckCommand} {Proof} {Attempt} {OwnerNote}`; agent writes `.aiboard/evidence/manifest.json` + `.aiboard/step-result.json`. Orchestrator commits `Step {label}: {title}`, `update-ref refs/aiboard/attempts/{card}/{label}/{n}`, saves the commit SHA + ref to `step_attempt` (`PgStepStore.RecordAttemptCommitAsync`, running|verifying only) BEFORE any push, then every attempt pushes the branch (if `origin`): `ls-remote` tip must be empty or ∈ `OwnedShas`, push `--force-with-lease=refs/heads/{b}:{tip}`; foreign tip or branch push failure → BLOCKER callout (blocks auto-accept; merge would refuse); then attempt-ref push (only after branch push worked), failure → CAUTION; attempt kept locally; stores diff + manifest files (validated: relative, inside evidence dir, ≤50 MB, ≤20 items, png/jpg/webp/gif/mp4/webm/md/txt/log). `StepCheckRunner` runs the check at the commit in a detached temp worktree: `docker run --rm --network none --cap-drop ALL --security-opt no-new-privileges --pids-limit 512 --entrypoint sh {StepLoop:CheckImage} -lc <check>` (container prefix `aiboard-chk-`; exit 125–127 + docker stderr → `error`). Auto-accept iff mode checkpoints AND !needs_owner AND check pass AND no BLOCKER → card stays in the step-loop column and the result carries `RunAgain`; else NEEDS_INFO target. Agent NEEDS_INFO/ERROR → attempt failed; owner answers by rejecting the failed attempt with a note. API reject also appends a human comment `Change request for step {label} ({title}): {note}` (downstream agents read comments, not `reject_note`); `review_steps.md`: owner comments override the design, never fix away an owner request. Whole attempt (git → agent → commit → check → present) is one try: rate limit/cancel → `RequeueAsync`, card stays; any other exception → `FailAttemptAsync` + ERROR transition. `FailAttemptAsync`/`RequeueAsync` only touch running|verifying attempts. Callouts sorted BLOCKER→CAUTION→NOTE before the 20 cap (`StepFiles.MaxCallouts`). Check output via `StepCheckRunner.RunBoundedAsync` (`TailBuffer`, last 8000 chars per stream while draining). Agent-file safety: `WorktreeLinks.ScrubAiboard` deletes every symlink/junction under `.aiboard/` (never follows) at run start and after every agent invocation (`AgentRunner.ExecuteWithSessionAsync` finally, candidate runs, step loop prepare + post-agent); `StepFiles.ReadAgentFile` (≤1 MB, no link in path via `WorktreeLinks.HasLinkBelow`) for contract/fixes/step-result/manifest; evidence also rejected through links. Events `kind=step_loop`, `step_name` = `{label|done|halt|rework}`. REWORK: step flag `producesFixes` (agent_run only; requires `REWORK` transition; exclusive with `producesContract`); reviewer writes `.aiboard/fixes.json` `{"fixes":[StepSpec…]}` (≤10; `[]` = pass; missing → step ERROR) → `PgStepStore.AppendFixRoundAsync` (labels `F-n`, `task_step.rework_round` V29) → state takes `REWORK` (→ step loop) instead of `COMPLETE`. After `AgentRunner.MaxReworkRounds`=3 rounds → NEEDS_INFO (Review Questions: owner sends back or accepts as is). `producesContract`/`producesFixes` steps bypass `RerunCacheGate`. Stub agent honours prompt markers `<!-- aiboard:contract -->` / `<!-- aiboard:step-loop -->`. Tests: `StepLoopRunnerTests` (real DB + temp git, fake docker), `StepFilesTests`.

**Web UI (`web/`).** React 19 + TS + Vite; `npm run build` → `lambda/src/TaskBoard.Api/wwwroot` (gitignored). Hash routes `#/p/{project}[/c/{id}[/full]]` and `#/p/{project}/new` (`route.ts`, view segment); polls every 10s while visible. Lanes (`laneOf(card, columns)` in `board.ts`): `card.working` → "In progress" first, tag `workingTag` = "Agent working · {stageName(column)}"; else by gateType: manual_gate + holding (except `Waiting*`) → "Waiting on you"; agent_run/step_loop/system_merge → queued ("Queued for an agent"); `Waiting*` → "Waiting"; manual_entry → Backlog; terminal → Done. Ticket page: working note (who, since, retry time), no manual moves while working; `StepTimeline` shows a running/verifying step on an unheld card as "Stopped; will retry" (agent colour + "Will retry automatically."; red = blocked, D11) and, on a Done card, the approval mode as text instead of radios; move errors (409) render in `role="alert"`. `Sections.tsx`: "Card sections" panel above the decision box (no heading with zero sections); one `<details>` per section in `position` order, `design` open while column is `Designed`; meta `Written by {name}` / `Edited by you|{name}` (`updatedKind=owner`); content plain text (`pre-wrap`); Edit → labelled textarea (`Edit {Title}`, autofocus) + Save/Cancel, `baseHash` taken when the editor opens, 409/400 messages in `role="alert"` with the typed text kept, focus returns to Edit; Edit disabled while `card.working`. Drafts: sessionStorage `aiboard:s:{project}:{card}:{key}` = `{text, baseHash, baseContent}` (written only while draft ≠ base, cleared on save/discard; restored → "Your unsaved edit is restored."; a restored draft whose `baseHash` ≠ the section's opens the compare). A save 409 re-reads the card; hash changed → `SectionConflict` (Latest saved with `lineDiff.ts` Added/Removed marks, then Your draft; Save my draft sends the reviewed hash); hash unchanged (working) → server message. `useDirtySections(sections)` (draft ≠ base) → `blockReason` for generic/plan/step decisions ("Save or discard your edit to {Title} first…") + `DirtyEditNotice` (Go to your edit opens the `<details>`); questions never blocked. `isStory`/`isEpic`/`kindOf` read `card.type`; New card sends `type` (legend "Card type", Task default). Ticket state (`Ticket.tsx`, `resource.ts`): card, questions and steps are each `Res` = loading | ok | failed (+last data) with per-fetch sequence numbers and a decision epoch (stale responses dropped). The decision form comes only from resolved data: questions ok and non-empty → `QuestionsDecision`; loading or first-load failure → "Loading this decision…" / retry; failed with last data → keep the form + "Couldn't refresh" banner; the generic note+move form only when questions are ok and empty (Backlog is gated like "you" cards), never in Contract Review / Step Review (a `/steps` failure there → retry). Last answer "none" but latest read failed (`unconfirmed`): form/plan/step stays with an "unconfirmed" banner + Try again and sending aria-disabled with a stated reason (`blockReason?: string` on every decision; `"unconfirmed"` reads "Can't send until this refreshes."). After a successful decision `decided()` bumps the epoch and sets `settling`: no decision form until all three resources re-read OK (`reload` resolves true only for an applied success); a failed re-read shows "Couldn't refresh this card after your decision." + Try again. `decide` sends `card.waitingSince` as `fromColumnEnteredAt`. Drafts (`drafts.ts`, sessionStorage, cleared on send; `clear(ids)` removes only the answered question ids, fields are frozen via `<fieldset disabled>` while sending): `aiboard:q:{project}:{card}:{question}` = `{selected,text}`; `aiboard:n:{project}:{card}:{step-{id}|plan|generic}` notes; drafts of withdrawn questions show in a "questions changed" notice. Generic decisions call `api.decide` (`/decide` with `fromColumn`); manual "Move to…" calls `/move` only. A receipt (outside the conditional decision tree) stays after any decision with **Review next: #N title** (first of `rankForOwner(you lane)` that isn't this card; one DOM node updated live so focus survives polls; App drops a card-list response older than the newest applied; focus moves once per recorded decision via a counter, not receipt text) or **Back to inbox**; no auto-advance; the `h1` takes focus after in-app navigation once the card has loaded. Generic-decision proof = `detail.decisionProof` → the headline chunk (by `eventId`) as `.verdict`, `From: {title} · {time}`, same-run gate chunks (`.gate-warning`), `missing` → fixed sentence; there is no "latest agent entry" logic. One `DependencyNote` shows unsatisfied `blockedBy` only (BLOCKER when `dependencyGate.enforced`, else "Depends on" heading, the list, then "Agents don't wait for these prerequisites on this board."), above the decision or under the header when none, each line = blocker `laneOf`/`askFor` text. The Done line is `outcomeLine(lane, detail.merge)` (server receipt only; `not_merged` → "Done."). Home: `rankForOwner` = urgency (Error, Questions, Step Review, approvals) → priority → `unblocks` desc → `waitingSince` asc → id; `rankReason` = one line on the first tile naming the factor that separates it from the second (single card: "Waiting since {time} ({ago})."); tiles show a priority tag and `waiting {ago}` (`waited()`); more than 5 backlog cards fold into `<details>` "Backlog cards (N)"; the Step Review ask reads "Step {label}, attempt {n} is ready for you to check." from `steps.currentLabel/currentAttempt`. Agent/comment text rendered as plain text only (prompt-injection safety); titles come from the entry `kind` + `step` (comment → "Comment"; also Progress, Created tickets, Run note, …); body shown verbatim (incl. HTML comments). Font Atkinson Hyperlegible (bundled via @fontsource). Theme tokens in `styles.css`; dark mode via `prefers-color-scheme` (D11). Steps UI (`Steps.tsx`): Contract Review → `ContractDecision` (`approveContract(…, stepIds)`; `planStops(steps, mode)` mirrors `StepLoopRunner` auto-accept: a step stops for the owner if every_step, `needsOwner`, or a blank/whitespace check, a marked step with no check counts once; `ApprovalModeControl` radios "Only planned stops" / "Every step", optimistic with revert + alert on refusal; stop-count summary and per-step "Stops for you: …" tags); Step Review → `StepDecision` (header "Step N of M · Attempt n" / "Fix F-n (code review round r)", "You asked:" owner note, verdict, `ServerCheck` disclosure from `attempt.checkOutput`, callouts BLOCKER-first, criteria → evidence buttons (not `#` anchors, routing is hash-based) with evidence ids `ev-s-{id}` / questions `ev-q-{id}` and Back to criterion, evidence labelled From the server (diff only) / Attached by the agent with `duplicatesCheckOutput` hidden, lazy "Compare with previous attempt (n−1)", only Accept + Request changes visible until Request changes reveals the focused note box, kept across toggles; a failed attempt shows its answer box); `StepTimeline` (position, approval-mode radios, current step open, decided step not repeated). UX tests: Playwright in `web/e2e/` (`npm run test:e2e`; API on :5099, dev-login cookie, seeds/deletes a project via `pg`, axe WCAG 2.1 AA, desktop + phone projects, screenshots in `web/test-results/screens/`). Human doc: `docs/WebBoard.md`.

**Phone Focus (UX2).** `useFocusLayout()` (`viewport.ts`) = `matchMedia("(max-width:40rem), (pointer:coarse) and (max-height:30rem)")`. `Ticket` latches `focus` once, when card detail AND `columns` have loaded: phone && lane `you`|`backlog` && !working; the media result is latched too; `view==="full"` forces today's layout. Focus (`Focus.tsx` `FocusHeader` ‹ Inbox · h1 (2-line clamp) · Card ›; `NeedsAgain` when the decided card needs the owner again; `NoLongerNeeds` only when no decision remains) renders the same decision components with `compact`: ask, `ProofSummary` (3-line `ClampedText`, check badge, BLOCKER callouts never folded), `EvidenceStrip` (opens `EvidenceViewerContext` with the item and `provenance`), folded extras, `Composer` (note field with the proof quoted), `DecisionBar` (`role=group` "Decide", secondary first; `BarButton` = `aria-disabled` + click guard, reason line via `aria-describedby`; `useBarGate`: sticky `bottom:0` unless viewport < 30rem tall or bar > 35%; if the summary's end sentinel isn't above the bar only **Review proof** shows, one-way reveal; hidden while composing). One `Receipt` for both layouts (`key="primary"` node keeps focus; compact: Details, Back to inbox, Review next). `EvidenceViewerProvider` wraps `App` (`main.tsx`): `<dialog>` `showModal`, pushes `{viewer:true}` history, Close/Escape/popstate close idempotently, focus + scroll return to the trigger; default opener (`EvidenceOpener`, scroll to inline item) on wide screens. `TopBar.tsx` (phone: select · count · + Card · Account); New card page = `Home` at `#/p/{p}/new`; `useInboxScroll` restores Home scroll on Back. Questions: progress heading, jump row, `fieldset` focus on incomplete Send. Error: `foldRepeats`/`foldError` (`board.ts`; repeats → "… (repeated N times)", stack lines after two behind **Show stack trace (N lines)**), `retryStages(columns)` = agent_run | step_loop | system_merge columns, `failedStage(headline, stages)` preselects the failed run's `state` only when it is a listed column; `GenericDecision` `retry` prop adds the "Choose retry stage" select and **Retry from {stage}** (`receiptFor(to, posted, "Error")` → "Retrying from {stage}."). `Res.code` 404 → "Card #N isn't on this board." (Back to inbox focused, no Try again; wins over stale data); other failures → Try again primary. Full card on a phone: History and CommentBox ("Add a comment") folded; child rows tag lane + column from App's card list (`cards` prop, none when absent). Send lock: `Ticket` takes one synchronous lock (`submitted()` returns false when held; forms get `locked`); `refused`/`decided` release it, `refused` only after the card re-read; `api.call` aborts POST/PUT after 30 s with `UnconfirmedError` ("Couldn't confirm your decision. Check the card below before trying again."). Receipt gate (A7): `again = receipt && !settling && againAsk` hides decision + bar on the Full card and Focus at every width ("needs you again" + Continue); `NoLongerNeeds` only when `decisionCount === 0`. Draft scoping: generic note key `generic-{column}-{waitingSince}`, step note `step-{id}-a{attemptId}`, plan note `plan-{stepIds}`, retry stage by column entry; `earlierNote()` + `EarlierNote` offer the previous note for explicit reuse; question fields stay mounted by question id. Section drafts: `useDirtySections` unions live editors, in-memory `memory` map (outlives editors and a full storage) and sessionStorage; Save disabled while a conflict re-read has failed. Viewer history: marker `{viewer, vid}` with `vid` unique across reloads, stale markers cleared at startup and stepped over in the direction of travel (Navigation API; neutralised otherwise), close only goes Back through its own entry. Inbox scroll: restore waits for the matching project's list (`homeReady`), `App` drops card lists for a project no longer on screen, lane disclosures kept per history entry (`Home.openLanes`). Tests: `focus`, `viewer`, `question-progress`, `recovery`, `sections`, `ux2-review-fixes`, `touch-targets`, `home-phone` specs; harness `e2e/ux.ts` (`inFirstViewport`, `tapTargets`, `zoomText`, `axeBoth`); projects `desktop`, `phone` (412), `phone-390`; `@phone-only` skips desktop.

**Live stream client, elapsed time and desktop split (UX3 built; plan docs/plans/UX3-live-push-desktop-split.md; human doc docs/WebBoard.md → Live updates, Wide screens).**
- Stream (`live.ts`): `App` calls `useLiveStream(project)` and provides it with `<LiveScope value>`; `useLive(): {status: off|connecting|live|down, subscribe(fn)}`. One `EventSource` per visible tab (`/api/projects/{p}/live`); closed 30 s after the tab hides, reopened on visible. `hello` → `live` (`down` if `live:false`), `noteServerTime`, heartbeat = `hello.heartbeat` s (default 25), then a `reset` event; `change` → `{type:"change", list[], detail[]}`; `reset` → `down`→`live` + reset event; `down` → `down`; any frame re-arms the watchdog (2.5 × heartbeat silent → close, recreate, `connecting`; 5 silent restarts in a row, cleared only by ping/change/reset/down and not by `hello`, → `giveUp`); `bye` → `connecting`; any `error` → `connecting`, failures++. CLOSED or 5 failures → `giveUp`: `down`, one status probe `fetch` owned by the effect (10 s deadline, aborted on cleanup, `open()` waits for it; 404 → terminal `off`, `stopped`, not reopened by visibility), then retry after 30 s doubling to 5 min (reset by a `hello`). Hidden tab: frames mark dirty, nothing is emitted; visible → one `reset`. `liveKilled()` (`localStorage["aiboard:live"]==="off"`) → `off`, no stream. `pollMs(status)` = 60 s `live`, else 10 s. `TopBar` carries `data-live={status}`; after 30 s not `live` it shows `data-testid="live-offline"` ("Live updates off · checking every 10 s"; phone: in the Account panel).
- `App`: stream `list`/`reset` → `refreshSoon` (the first change sets the deadline: 300 ms, ≤1 read/s; later changes fold into that read, so a steady trickle can't starve it); every scheduled read (soon timer, poll, lease timer) goes through `refreshVisible`: hidden → only `missed=true`, one `refreshSoon` on `visibilitychange` to visible; list reads and failures both obey the sequence guard (an older 401/500 never overrides a newer success); initial read per project; poll at `pollMs`; lease timer = earliest `working.until` + 2 s, floor 5 s, once per distinct value. A failed list read → `data-testid="list-retry"` (`aria-live=polite`, "Can't reach the board. Retrying…"), cleared on the next success; a 401 still sets the permanent banner. Announcer `data-testid="live-announcer"` (`aria-live=polite`, no `role`): diff of "you"-lane ids between list reads (baseline per project, set only once columns + list loaded); new ids not decided on this tab merge for 2 s; own decisions are held from the moment the send lock is taken (`Ticket.onSend("start")` → `sendingHere`, kept out of the baseline), recorded (`onChanged` → `decidedHere`: id → first read started after it) = never announced, refused/failed (`onSend("failed")`) = released + list read, so a card that really arrived is announced then → "1 more card needs you: #N Title." / "N more cards need you."; text cleared after 8 s.
- `Ticket`: subscribes; `loadSoon` (first-deadline 250 ms, ≤1/s, through `backgroundVisible` → `background()`) on `list`/`detail` for its card id, `list` for ids in `blockedBy`/`children`/`parent`, and `reset`; lease timer for its own card (same 5 s floor); a read missed while hidden is made up once on visible. Focus: `focusLostWithTicket()` (`Focus.tsx`: focus was inside `.ticket` and the update left it on `<body>`) gates the only two live-update focus moves: `NoLongerNeeds` on mount, and "Back to inbox" for a card that disappears after it had loaded (a never-loaded 404 still focuses it). A missing card reports layout `page`.
- Desktop split (default; no flag): `viewport.ts` `SPLIT_QUERY="(min-width: 64rem)"`, `matchesSplitLayout`, `TicketLayout = split|page`, `useSplitLayout()` (read once per opening). `Ticket` latch (once, card + workflow loaded) = `(phone || wide) && lane you|backlog && !working`; `latchedSplit` = latch && !phone; `onLayout(split|page)` on load and on `view` change (`split` only when `latchedSplit` and `view!=="full"`; a missing card never latches). `/full` forces the full page ("Back to decision" shown); `FocusHeader` split variant = kicker "Review {i} of {n}" (omitted when not in `queue`), h1, **Exit focus** → `/full` (no "‹ Inbox"). `App` wraps the ticket in an always-present div (`.split` = grid `20rem 1fr` when layout=split), renders `InboxPane` only for split, keeps it until the next ticket reports (no flicker on Review next / pane click, pane scroll survives), resets layout to `page` when the route has no card. Under 64rem `split.css` hides the pane and goes one column (DOM, latch, focus unchanged). Right side = the phone Focus tree (`compact`) with two wide-screen differences keyed on `FOCUS_QUERY` (not a prop): `DecisionBar` stays visible while typing (`useTyping` only when `matchesFocusLayout()` at mount); evidence keeps the desktop policy (inline video/text; "Show evidence N" scrolls). `InboxPane` (`<nav aria-label="Inbox" data-testid="inbox-pane">`, props `{project, columns, cards?, queue, openId}`): **Skip to decision** button (focuses `.ticket-focus h1`), **Open** (only when the open card isn't in `queue`: pinned, "now in {column}" once it was queued, "in {column}" otherwise; cleared on navigating to another card), **Needs you (n)** `<ol>` in `rankForOwner` order (title 2-line clamp, ask/`questionLine`, priority, waiting; first row carries `rankReason`; empty text "Nothing to review. Agents will put work here when it needs a decision."), **Agents** `<ul>` (working: "{stage} · {elapsed}" via `useMinuteClock`; queued: "{stage} queued"; link to the card, which opens the full page; the pinned Open card is excluded, so exactly one `aria-current` link). `aria-current="page"` on the open row (heavy left bar + wash + bold, not colour alone); rows keyed by id; `scrollIntoView({block:"nearest"})` only when `openId` changes. Review next = link; the new h1 takes focus (`focusHeading`), nothing auto-advances (D15). A card leaving the owner's queue while open = existing `NoLongerNeeds` + pinned Open row, no layout flip.
- Deferral: `Ticket.background()` (poll, live and lease-timer loads) sets `deferred` instead of loading while the send lock is held or the settle read is in flight (`settleFlight`/`settleBusy`, NOT while `settling`); one trailing `load()` runs when both end. A failed settle read releases the in-flight guard, keeps the form hidden (`settling`+`settleFailed`) and retries via `backgroundVisible` every 3 s; the first successful `load()` clears it. `useResource` resolves a read superseded by a newer same-epoch successful read as `true` (`droppedVerdict`, pure); epoch change or unmount = `false`.
- Elapsed time: `serverTime.ts` (`noteServerDate` from every API response's `Date` header +500 ms; `serverNow()`), `board.elapsed(sinceMs, nowMs)` ("under a minute", "12 min", "2 h 5 min", "3 d"), `workingTag(card, nowMs)` = "Agent working · {stage} · {elapsed}" (stage only without `working.since`), `useMinuteClock()` (one shared minute-aligned timer, `useSyncExternalStore`). Used on Home rows, ticket head, child rows; never in a live region.
- Tests: `e2e/live.spec.ts` (refetch, deferral, reconnect via `page.route` finite body, fake `EventSource` watchdog, hidden tab, kill switch, CSP/axe, announcements, failure note), `e2e/seams.spec.ts`, `e2e/split.spec.ts` (split by card type, 1024/1023 edge, `/full` + Exit focus, rank order, `aria-current`, keyboard path with scroll kept, bar while typing, inline video, live pin + arrivals, empty inbox, narrowing to 640, axe light+dark, screenshots into `test-results/screens/ux3-after/`), `unit-elapsed`, `unit-resource`; harness `ux.ts` (`killLive`, `liveState`, `waitLive`, `requestsTo`, `msUntil`, `settled`), `fixtures.ts` (`Seed.renew/ui/claim{minutesAgo}`, `killLiveListener`, `fullUrl(seed, id)`: a decision card opens as the split at ≥64rem, so tests asserting full-card content (sections, history, timeline, evidence list, the open note box, crumbs, ticket head) open `/full`), `playwright.config.ts` (`AIBOARD_E2E_LISTENER`, `LiveUpdates__*` env); `ux3-shots.spec.ts` writes reference screenshots (`UX3_SHOTS` dir). Specs that drive the poll with a fake clock call `killLive(owner)` first. No `networkidle` waits.

**Child-process encoding:** `ProcessRunner.ConfigureUtf8Io` sets redirected stdin/stdout/stderr to UTF-8 and injects `PYTHONIOENCODING=utf-8`, `DOTNET_SYSTEM_CONSOLE_UTF8IO=1` (Windows OEM code pages mojibake non-ASCII otherwise).

### Agent Contract
The Claude-family executors (`DockerClaudeAgentExecutor`, `DockerClaudeQwenAgentExecutor`) use `--json-schema` to enforce structured output:
```json
{
  "outcome": "COMPLETE | NEEDS_INFO | ERROR",
  "detail": "optional summary string",
  "questions": [{ "question": "...", "recommendations": ["..."] }]
}
```
- `outcome` is required; `detail` and `questions` are optional
- Agents do NOT move cards. The orchestrator owns all transitions.
- Backward compat: parser also accepts `SUCCESS` → `COMPLETE`, `QUESTIONS` → `NEEDS_INFO`
- Question items (all optional except `question`): `header`, `context`, `multiSelect`, `evidence[{file,caption}]` (files under `.aiboard/evidence/`), `options[{label,description,pros[],cons[],ramifications,recommended}]`, legacy `recommendations[]` (→ label-only options via `AgentQuestion.EffectiveOptions`). Agents are told the format by `PromptBuilder.AppendAskingTheOwner`. `QuestionOption.MoveTo` is never parsed from agent output; only orchestrator-authored questions set it (e.g. `AgentRunner.ReviewCapQuestion`).
- DB board: NEEDS_INFO questions → `QuestionRecorder` → V30 `card_question` (batch per run; new batch withdraws open ones; ≤4 questions, ≤6 options, ≤6 evidence each; evidence validated by `StepFiles.ResolveEvidence` → artifact store; recommended option moved first, at most one). Recorded from the `AgentRunner` step-halt path (`return_column` = asking state's column) and `StepLoopRunner` (`attempt_id` = failed attempt). API `GET|POST /projects/{p}/cards/{id}/questions[/answers]`: all open questions answered at once (option indexes and/or text ≤4000; single-select ≤1) → owner comment ("Answers to the agent's questions: …") → attempt question: `RejectAsync(note)` + step-loop column; else chosen option `MoveTo` ?? `return_column`. Card list carries `question` (first open + count); artifact endpoint also serves question evidence. Gate-check NEEDS_INFO questions are not yet recorded (comment only).

### Git Worktree Isolation
Agent execution uses git worktrees for isolated working directories:
- `GitWorkspaceManager.CreateWorktreeAsync(repoPath, branchName)` → returns worktree path
- Convention: `{repoPath}-worktrees/aiboard/{cardId}`
- Edge cases handled: worktree already exists (reuse), branch already exists locally or on remote (fetch + track), stale directory (prune + recreate)
- Branch lookup: `FindBranchByPrefixAsync` checks local then remote refs; if found only on remote, fetches and creates a local tracking branch
- `.aiboard/` task files are gitignored and ephemeral — not committed to git
- Main repo working tree is never modified during agent execution

### Orchestrator-Owns-Git-Writes
All git write operations (commit, push) are performed by the orchestrator on the host AFTER the agent (and any Docker container) has exited. Agents must not run git write commands.

- `AgentRunner.HandleGitBehaviorAsync` is the primary git write path; runs after every agent container has exited
- `gitBehavior: "commit_and_push"` — orchestrator commits then pushes on COMPLETE; commits locally only on non-COMPLETE
- `gitBehavior: "commit_only"` — orchestrator commits without pushing
- `gitBehavior: "discard"` — no git writes; unexpected agent changes are discarded with a warning; the worktree is removed and the branch deleted only if this run created it (an existing card branch keeps its work)
- Agent commit message is read from `.aiboard/commit.md` in the worktree; falls back to auto-generated message
- **Docker enforcement:** base `.git` directory mounted read-only — git writes physically impossible inside container
- **Non-Docker enforcement:** "Git Policy" section in all system prompts prohibits write commands
- All system prompts include "Git Policy" prohibiting: `git commit`, `git push`, `git checkout`, `git reset`, `git merge`, `git rebase`, `git branch -d`, `git rm`, `git clean`
- Read-only commands (`git log`, `git status`, `git diff`, `git show`, `git blame`) are allowed inside the container
- **Mode-bit changes via `.aiboard/git-mode-changes.txt` manifest:** executable-bit changes are declared as `+x path/from/repo/root` or `-x path/from/repo/root` entries. Blank lines and `#` comments are allowed. `GitWorkspaceManager.CommitAsync` reads the manifest after `git add .` and before `git commit`, applies `git update-index --chmod=+x|-x <path>`, logs per-entry failures, and continues. Validation rejects rooted paths and `..` segments. The manifest is under gitignored `.aiboard/`, applies to single-agent commits and per-candidate commits, and is a no-op for discard-mode states. This avoids relying on host filesystem mode bits on Windows/NTFS or Docker bind mounts.

### Cross-Reference Resolution
Task files can reference other cards (e.g., `#5`, `#12`). The `CrossReferenceResolver` parses these, fetches referenced cards, and includes them in the agent's workspace. This creates tracked relationships so dependent context flows through the pipeline.

### Blocking Dependencies
Provider-agnostic dependency surface:
- `ICardDependencyClient`: `GetBlockersAsync`, `GetBlockedCardsAsync`, `AddBlockedByAsync`, `RemoveBlockedByAsync`.
- `DependencyPolicy` config: `enabled` (default false), `enforcedStates` (no implicit default — empty/null is a no-op so operators must explicitly list the states/columns to gate), `satisfiedColumns` (default terminal columns), `commentOnBlocked`. `enforcedStates` matches against `state.Name` first and the card's column name as a fallback (column matches are coarser in shared-column workflows). Validator (`WorkflowConfigValidator`) accepts state names OR effective columns for both `enforcedStates` and `satisfiedColumns`.
- `DependencyGuard`: runs before any agent work, under the claim. Polling skips blocked cards and selects the next eligible card. Direct agent and merge runs return `NEEDS_INFO` without moving the card. Per-cycle hydration cache (`Dictionary<string, BoardCard>?` parameter on `CheckAsync`) — `PollingRunner` allocates one per cycle so two enforced cards sharing a blocker only fetch the blocker's card body once. Closed-and-completed blockers short-circuit hydration entirely (column lookup unnecessary). Blocked notice: `dependency_blocked` event with replace key (one per card). Read-only callers (`DiagnoseRunner`) pass `recordSideEffects: false` to the full-control `CheckAsync` overload — the result is returned without writing to `card_dependency_wait`, posting the blocked-comment, or logging the blocking decision.
- Satisfaction: blocker column in `satisfiedColumns` OR provider reports closed-and-completed (closed-as-not_planned still blocks).
- Failure modes: lookup errors (DB) are caught (`when ex is not OperationCanceledException`), logged as warnings, and treated as "not blocked" so the pipeline keeps moving.
- `IDependencyWaitStore`: observational DB writes only; provider remains source of truth. `PgDependencyWaitStore` binds the resolution UPDATE's `text[]` parameter explicitly via `NpgsqlDbType.Array | NpgsqlDbType.Text` (Npgsql's inference from `string[]` is brittle).

Ticket creation dependency contract:
```yaml
blockedBy:
  - same-batch-slug
  - "#123"
  - current
blocks:
  - follow-up-slug
```
- `blockedBy`: created ticket waits for referenced cards.
- `blocks`: referenced cards wait for created ticket.
- Refs: same-batch `new-{slug}.md`, existing issue number, or `current` source card.
- `UpdateFileProcessor` parses all `new-*.md` files first (sorted alphabetically by filename for deterministic outcome across filesystems — NTFS happens to return name-ordered, ext4 with dir_index does not), creates cards, resolves slugs, rejects self-dependencies and **direct A↔B cycles only** (deeper cycles like A→B→C→A are not detected), then applies links via `ICardDependencyClient`.

### Image Downloading
`ImageDownloader` downloads images referenced in card bodies (markdown `![](url)` and HTML `<img src>`) to `.aiboard/images/{cardId}/` in the worktree. Images are passed to the agent as local files via `TaskFileManager`.
- Named HttpClient `"ImageDownloader"` configured at startup with `User-Agent: TaskBoard-Worker/1.0`
- Max 20 images per card, 10 MB per image
- Filenames: SHA256(url)[0:12] + extension (deterministic, deduplicating)
- Failures are logged and silently skipped — never block agent execution

### Agent Executor Pattern
No agent CLI runs on the host (P3-1b). `AgentExecutorMap.Build(mode, dockerAvailable) → provider → executor Type` (`Clients/AgentExecutorMap.cs`), built in `Program.cs` after config validation; `AgentExecutorResolver` resolves by provider key. `AgentExecutor` config key (env `AgentExecutor`, flag `--agent-executor`) has two modes (`AgentExecutorMap.NormalizeMode`: lower-case, blank = `stub`, `claude-cli` = `docker-claude-cli`):
- unset / `stub` — every `StartupConfigValidator.KnownProviders` key (`stub`, `claude-cli`, `docker-claude-cli`, `docker-codex`, `docker-claude-qwen`) → `StubAgentExecutor` (testing/dev; board is still the DB board). Docker not probed.
- Docker mode = `docker-claude-cli` | `docker-codex` | `docker-claude-qwen` — Docker required (one fail-fast `InvalidOperationException` from `Build`, names the mode). All three Docker executors registered whichever value; `claude-cli` and `docker-claude-cli` → `DockerClaudeAgentExecutor`, `docker-codex` → `DockerCodexAgentExecutor`, `docker-claude-qwen` → `DockerClaudeQwenAgentExecutor`. A role with no provider defaults to `claude-cli`, so under `docker-codex` it runs Docker Claude. `IContainerReaper`, `EgressCheck` and the Claude token check are keyed on Docker mode.
- No auto-detect mode. `AgentExecutor=claude-cli` = warning + Docker Claude. Unknown value or `codex` = startup error (`StartupConfigValidator.AgentExecutorModes`).
- After `Build`, `AgentExecutorMap.MissingProviders(config.GetAllReferencedProviders(), map)` non-empty = startup error listing them (Program.cs section 7).
- Removed providers: `StartupConfigValidator.RemovedProviders` table `{provider, replacement, message}` = `docker-opencode` (D16 → `docker-claude-qwen`) and `codex` (P3-1b → `docker-codex`: "The host `codex` executor was removed (P3-1b). Use `docker-codex`."). Used for `AgentExecutor`, `WorkflowConfigValidator.Validate` (roles, candidates, slots, fallbacks, evaluator roles; one error per removed provider) and `ResourcePool:ProviderResources:{key}` (one finding per key, its own replacement). `KnownProviders` also validates fallback providers.
- Removed host surface (startup errors): `--unsafe` (bare or `=value`) and `--claude-path|max-turns|max-budget|timeout` rejected by `CliDefinitions.ValidateKnownFlags` (`RemovedFlagHints`, printed with the unknown-flag error); config `Unsafe` truthy (`true|1|yes`) = error, other non-blank = warning (an ambient `UNSAFE` env var reaches it); any key under `ClaudeCli` / `CodexCli` = error naming `DockerAgents:Claude` / `DockerAgents:Codex`.
- `CliVersionPolicy.KnownGood` stays (parser corpus tests); no startup version probe.

**DockerClaudeAgentExecutor** (`IAgentExecutor`, provider key `docker-claude-cli`, alias `claude-cli`) wraps Claude CLI invocation inside `docker run -i --rm`. Key design:
- Standalone class; shared helpers live in `CliRateLimitDetector` (`IsClaudeRateLimited`, `IsClaudeRateLimitedStdout`) and `PromptBuilder.BuildUserPrompt`
- Options bound to `DockerClaudeAgentOptions` (derives from `DockerAgentOptionsBase`); shared Docker-runtime settings (limits, user, additional mounts, performance volumes) live on the base so Docker executors share them
- System prompt file translated: host directory mounted read-only at `DockerClaudeAgentOptions.PromptMountPoint` (`/mnt/aiboard/prompts`); container path computed from `Path.GetFileName`
- Container named `{prefix}-{projectHash}-{cardId}-{random8}` (prefix: `aiboard-run`); random suffix prevents collisions, `--rm` cleans up on normal exit
- On timeout (`TimeoutException`) or cancellation (`OperationCanceledException`), `ExecuteAsync` issues explicit `docker stop -t 30` (30s SIGTERM grace, then SIGKILL) followed by `docker rm -f` fallback; cleanup is best-effort (never throws, never masks original exception); uses `CancellationToken.None` since caller token may already be cancelled
- Exit codes classified: Docker daemon errors (125/126/127/137) vs. Claude CLI errors (0–124) via `IsDockerExitCode`
- `CLAUDECODE` env var stripped from subprocess environment
- Rate-limit detection via `CliRateLimitDetector.IsClaudeRateLimited(stderr)`
- NDJSON parsing via shared `AgentOutputParser.ParseStreamOutput`
- Workspace/credential mounts built by `DockerClaudeMountBuilder` (inherits from `DockerMountBuilderBase` for the shared worktree/`.git` mount construction; injected optionally); workspace mounts and env vars passed to `docker run` args and `SessionRequest`
- uid 0 in any `ContainerUser` spelling (`root`, `0`, `00`, `0:x`, `x:0`, …) is startup-invalid: Claude CLI rejects bypass-permissions under root; other CLIs drift HOME to `/root`.
- `AdditionalMounts` (dictionary, on the base): operator extras; must be `ReadOnly`; `AgentRunProfile.MountProblem` refuses relative paths, `..`, named volumes, `/var/run`, `/run`, `/var/lib/docker`, `docker.sock*`, `\\.\pipe\docker_engine`, and the profile's `.aiboard`/`.claude`/`.codex`/`.ssh` (after folding `/c/`, `//c/`, `/mnt/c/`, `/host_mnt/c/`, `\\?\` to `C:/`, case-insensitive, trailing dots stripped, existing links resolved)
- Performance volume overlays (`DockerAgentOptionsBase.PerformanceVolumes`) — opt-in workspace-relative paths mounted as Docker named volumes after the `/workspace` bind mount. Intended for reproducible dependency/cache dirs (`node_modules`, `.pnpm-store`, `.gradle`, `target`, `.godot/imported`) so Docker Desktop Windows avoids slow host-bind small-file reads. Invalid paths (absolute, `..`, `.git`, root) are startup-invalid. Volume name = deterministic per `(worktreePath, relPath)` via SHA-256 prefix; label `aiboard-perf=1`; first init runs as root in the configured image and applies `PerformanceVolumeOwner` (default `agent:agent`) once via sentinel.
- Registered in every Docker mode (`AgentExecutor=docker-*`); Docker mode fails fast when `PrerequisiteValidator.IsDockerAvailableAsync` (`docker info`) fails. `AgentExecutor` unset = stub.

**Agent isolation (P3-1, D21).** `AgentRunProfile.Build` (`Clients/AgentRunProfile.cs`) is inserted right after `--name` by all three Docker executors (only `docker run` sites for agents, candidates, evaluators, optional steps, merge resolver; step checks keep their own `--network none` flags): `--network aiboard-agents --dns 192.0.2.1` (dead upstream; embedded DNS still resolves `egress-proxy`), `--cap-drop ALL --security-opt no-new-privileges --read-only`, tmpfs `/tmp` (`TmpSize` 512m) and `/home/agent` (`HomeSize` 1g, `exec`, uid/gid from numeric `ContainerUser` else `AgentUid`/`AgentGid` 1000), Codex extra tmpfs `/home/agent/.codex` (64m; credential binds land inside), `--pids-limit` (`PidsLimit` 1024), `--memory` (`MemoryLimit` 6g; tmpfs counts against it), `--cpus` (`CpuLimit` 2), `HTTPS_PROXY`/`HTTP_PROXY` (+ lower-case) `http://egress-proxy:3128`, `NO_PROXY=localhost,127.0.0.1`; Claude family also `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1`. Blank/0 limits are startup errors. Nothing an image bakes under `/home/agent` survives. Exit 137 message names the memory limit (still an infrastructure exit → role fallback). Perf-volume init (`VolumeInitFlags`): root, `--network none`, caps CHOWN/DAC_OVERRIDE/FOWNER only, read-only, small limits. Removed keys (`NetworkMode`, `MountHostDockerSocket`, `HostDockerSocketPath`, `ContainerDockerSocketPath`, `GroupAdd`) on any `DockerAgents:*` section → `StartupConfigValidator` error naming P3-1. `EgressCheck` (`IEgressCheck`; agent/polling modes, non-stub executor) runs before every container: `aiboard-agents` exists and is internal, `aiboard-egress-proxy` runs on it, and for `docker-claude-qwen` is also on `llm-net`; any non-cancellation failure → `EgressUnavailableException`. `--mode validation` reports missing isolation as a Warning (Docker providers, and `claude-cli`/role-less roles when `AgentExecutor=docker-claude-cli`). Proxy: see techContext → Egress proxy. Proof: `AgentIsolationTests` (real sandbox images, each executor's real arg list and mount builder, CLI swapped for a probe; `AIBOARD_TEST_REQUIRE_DOCKER=1` fails instead of returning early; real proxy stop only with `GITHUB_ACTIONS` or `AIBOARD_TEST_STOP_PROXY=1`; Qwen rows 13–14 only where `llm-net` exists). Accepted until later stages: exfiltration via allowed providers/registries (model gateway P3-b), agent-to-agent traffic on `aiboard-agents`, a target repo's tracked `.aiboard/appsettings.json` can set `DockerAgents:*` keys (not loaded on the `start.ps1` path).

### Container Session Reuse (unused)
No executor implements `ISessionableAgentExecutor`, so no session is ever created: every invocation is a fresh `docker run` via `executor.ExecuteAsync`. The scaffolding is dead code: `IAgentExecutorSession`, `ISessionableAgentExecutor.TryCreateSessionAsync(SessionRequest, ct)`, `SessionRequest` (`Clients/IAgentExecutorSession.cs`); `AgentRunner.PrimaryExecutorIsSessionable` (gates mount-context construction), `TryCreateSessionAsync`, `ExecuteWithSessionAsync` (session branch never taken); `DockerAgentOptionsBase.ReuseContainer` (default true, no effect); `agent_run.session_startup_ms` / `step_result.session_exec_ms` stay NULL. A future implementer wires an executor to the interface; the runner side exists.

### DockerClaudeAgentOptions
Key `DockerAgents:Claude` (legacy `Docker` still honoured with a deprecation warning) in `appsettings.json`: (key `DockerAgents:Claude`; legacy `Docker` still honoured with a deprecation warning) in `appsettings.json`:
- `ReuseContainer` (bool, default: `true`) — no effect (session reuse unused)
- `ImageName` (string, default: `"aiboard-agent-sandbox:latest"`) — Docker image
- `ContainerNamePrefix` (string, default: `"aiboard-run"`) — prefix for `{prefix}-{cardId}-{random8}` container names
- `PromptMountPoint` (string, default: `"/mnt/aiboard/prompts"`) — read-only mount for system prompt files
- `MaxBudgetUsd` (decimal, default: `10.00`) — max Claude CLI budget per invocation
- `TimeoutSeconds` (int, default: `7200`) — hard wall-clock cap; `InactivityTimeoutSeconds` is the normal stuck detector
- `InactivityTimeoutSeconds` (int?, default: `1200`) — kill when no stdout/stderr has been observed for this many seconds; null disables inactivity checking
- `ContainerUser` (string, default: `""`) — `--user` inside the container (empty = image default)
- `MemoryLimit`, `CpuLimit`, `PidsLimit`, `TmpSize`, `HomeSize`, `AgentUid`, `AgentGid` — see Agent isolation
- `CredentialPath` (string, default: `""`) — host path to Claude CLI credentials; auto-detected from `~/.claude` if empty; used by `DockerClaudeMountBuilder`
- `CredentialMountPoint` (string?, default: `null`) — container path for credentials; defaults to `/home/agent/.claude` (matches `agent` user home in sandbox image)
- `AdditionalMounts` (Dictionary, default: `{}`) — read-only operator mounts; rules under DockerClaudeAgentExecutor
- `PerformanceVolumes` (List, default: `[]`) — Docker named-volume overlays for dependency/cache paths under `/workspace`; all Docker executors honour it.
- `PerformanceVolumeOwner` (String, default: `agent:agent`) — owner used during first volume init; empty skips chown.
- `TokenFile` (string?, default: `null`) — setup-token file. null = `%USERPROFILE%\.aiboard\claude.env`; `""` = token mode off (host login copy). File absent (no such file/dir) = host login; present = token mode. See Claude setup-token mode.
- `RunSecretsRoot` (string?, default: `null`) — per-run env-file parent dir; null = `%LOCALAPPDATA%\aiboard\run-secrets`. Tests set a temp dir.

**Orphaned container detection:** `PrerequisiteValidator.DetectOrphanedContainersAsync` runs `docker ps --filter name=aiboard-` at startup, then `FilterOrphanContainerNames` narrows to agent-run prefixes: `aiboard-run-`, `aiboard-cdx-`, `aiboard-cq-`, `aiboard-oc-`, `aiboard-chk-` (step checks). Operator-managed support containers such as `aiboard-grafana` and `aiboard-postgres` are excluded. Maintainer rule: add each new Docker-backed executor `ContainerNamePrefix` to `OrphanRunPrefixes` in `PrerequisiteValidator.cs`. Cleanup is manual.

### Docker Workspace and Credential Mounting

`DockerClaudeMountBuilder` produces up to four bind mounts per run (the first three come from `DockerMountBuilderBase`):

| Mount | Host path | Container path | Access |
|-------|-----------|----------------|--------|
| Worktree | `{worktreePath}` | `/workspace` | RW (agent's working dir; `-w /workspace`) |
| Base `.git` | `{baseRepoPath}/.git` | `/repo/.git` | RO (shared object store + refs) |
| `.git` file override | temp file | `/workspace/.git` | RO (shadows host-path gitdir reference) |
| Credentials (host-login mode) | per-run temp copy of `~/.claude/` (or `CredentialPath`) | `/home/agent/.claude` (or `CredentialMountPoint`) | RW staged copy — CLI needs to create `session-env/` at runtime. Copy excludes `projects`, `shell-snapshots`, `todos`, `history`. Temp dir deleted on `DockerMountContext` disposal; host `~/.claude/` is never mutated by the agent. |
| Credentials (token mode) | `SyntheticClaudeConfig` temp dir: `settings.json` `{hasCompletedOnboarding:true}`, no credentials file | same container path | RW throwaway. No host `~/.claude` content (user settings, `CLAUDE.md`, skills) is mounted. |

**Claude setup-token mode (D13).** `ClaudeTokenFile.Resolve(DockerClaudeAgentOptions)` per run → `ClaudeAuth(Path, Token)`: `TokenFile==""` → host login; else file at `TokenFile ?? %USERPROFILE%\.aiboard\claude.env`: no such file/dir → host login (fallback); dir at path, unreadable, or bad format → `ClaudeTokenUnavailableException` (path + broken rule, never content). Strict parser: ≤4096 bytes, valid UTF-8 (BOM stripped), blank/`#` lines skipped, exactly one `CLAUDE_CODE_OAUTH_TOKEN=<value>` line, value `^[A-Za-z0-9._-]{20,512}$` (no quotes/spaces). Load registers the token with `SecretRedactor`. `DockerClaudeMountBuilder.AddTokenModeAsync` writes `{RunSecretsRoot}/{guid}/claude.env` (CreateNew; unix 0600/0700) passed as `docker run --env-file`; the token is never a `docker` arg or `DockerMountContext.EnvironmentVariables` entry (env files tracked in `DockerMountContext` and cleaned at disposal). Crash leftovers: `DockerClaudeAgentExecutor.SweepOnce` (once per process, before first token-mode run) deletes run-secret dirs older than `TimeoutSeconds + 1h`. The agent can read the token inside the container and reach Anthropic through the proxy (until the model gateway, P3-b; D13). `AgentRunner` builds the mount context only when the primary executor is `ISessionableAgentExecutor` (none today) — the executor builds its own mounts per call. Doc: docs/DockerSandbox.md → Sign in with a setup token.

**Secret handling (canonical).** All inactive until a secret is registered.
- `SecretRedactor` (static, add-only, `Register` ignores <8 chars; `Redact(string)` → `[REDACTED]`; `Redact(AgentResult)` redacts every decoded string field and drops `SectionUpdateJson` holding a secret). `ProcessRunner` redacts each stdout/stderr line as captured; the Docker executor strips secrets from exception messages (copy without inner exception).
- `SecretTripwire` (`Processing/`): `AfterAgentAsync` streamed byte scan of `.aiboard/` + every modified/untracked non-ignored file (names too; links never followed) right after each agent call (`GuardAgentCallAsync`; on a failing call a hit replaces the failure via `ThrowIfLeakOnFailureAsync`, original kept as inner); `GuardCommitAsync` before every worker `git commit` (staged blobs via `diff --cached --raw -z` + `cat-file`, plus message; fail-closed; also on `CommitPreparedMergeAsync`); `PreGitWriteScanAsync` (working files + staged blobs, fail-closed) before step-loop stash/reset on a reused worktree; `ThrowIfDecodedLeak`/`ThrowIfJsonDecodedLeak` on decoded text of agent-written files (JSON escapes, UTF-16). Deliberate encoding (base64, split) is not caught (Phase 3).
- `SecretLeakException`: card → Error, no partial commit, no worktree cleanup, no retry/fallback/requeue; message = relative path only; `ToString()` prints inner type name only. Step loop: attempt fails, nothing stored. `UpdateFileProcessor`, `CandidateExecutor` rethrow it.
- `AgentEnvironmentUnavailableException` (abstract base of `ClaudeTokenUnavailableException` and `EgressUnavailableException`; every catch site handles the base): like a rate limit — card stays in its column, claim released, run recorded `ERROR`/`INFRASTRUCTURE`, `PollingRunner` error backoff (`ComputeErrorDelay`), never Error transition, never role fallback (`RoleInvoker`); step loop requeues the attempt; `MergeRunner` rethrows after cleaning its merge worktree.

System prompt files use the pre-existing `DockerClaudeAgentOptions.PromptMountPoint` mount (unchanged).

**`.git` file override:** Git worktrees contain a `.git` file with an absolute host path (`gitdir: /host/path/.git/worktrees/{name}`). Inside the container this path doesn't exist. The override is a temp file containing the container-internal path (`gitdir: /repo/.git/worktrees/{name}`), bind-mounted over `/workspace/.git`. The `commondir` relative path (`../..`) resolves correctly without modification.

**Always-RO `.git`:** Agents do **no git writes** — commits, pushes, and index modifications are orchestrator responsibilities (see #67). The base `.git` is always mounted read-only. `GIT_OPTIONAL_LOCKS=0` env var plus `GIT_CONFIG_COUNT=1`/`GIT_CONFIG_KEY_0=safe.directory`/`GIT_CONFIG_VALUE_0=/workspace` (all injected via `DockerMountContext` by `DockerMountBuilderBase.AddGitEnvironment`, every Docker executor; no image rebuild; without it git refuses the bind-mounted workspace as "dubious ownership") allows git read commands to skip index lock acquisition.

**Path translation:** `DockerMountContext.TranslatePath(hostPath)` maps host absolute paths to container equivalents (e.g., `{worktreePath}/.aiboard/tasks/42.md` → `/workspace/.aiboard/tasks/42.md`). Used for `--append-system-prompt-file` and task file path arguments passed to the Claude CLI.

**Windows paths:** `DockerMountBuilderBase.NormalizeHostPath` converts Windows backslashes to forward slashes for Docker Desktop compatibility.

`DockerMountContext` is `IAsyncDisposable`; disposal deletes the temp `.git` override file after the container session ends.

### Claude CLI Subprocess Pattern
The worker runs `claude` only inside the sandbox container: `docker run -i --rm … claude <flags>` from `DockerClaudeAgentExecutor` / `DockerClaudeQwenAgentExecutor` (no host `claude` executable, resolver or `ClaudeCli` config, P3-1b). The `docker` subprocess is started by `ProcessRunner`.
- Remove `CLAUDECODE` env var from the `docker` subprocess environment or the CLI refuses to run as a subprocess
- Prompts travel by stdin; no host command-line quoting concerns apply to the prompt

**CLI flags (required for structured output):**
- `--print` — non-interactive mode (prompt read from stdin)
- `--verbose --output-format stream-json` — NDJSON output; `--verbose` required with `stream-json`
- `--no-session-persistence` — prevents session reuse between runs
- `--json-schema <minified-json>` — must be single-line (minified)
- `--max-budget-usd` — cost control per invocation (preferred over `--max-turns`)
- `--permission-mode bypassPermissions --allowedTools *` — headless execution
- Do NOT use `--max-turns` — causes premature termination before structured output

**Prompt delivery:**
- System prompt via `--append-system-prompt-file` (file path)
- Task prompt piped via stdin (`RedirectStandardInput` + `StandardInput.WriteAsync`) — avoids Windows command-line length limits (~8,191 chars for cmd.exe)
- `providerParams` per state (e.g., `{"effort": "max"}` → `--effort` flag)

**Output parsing (NDJSON `ParseStreamOutput` → `ParseResult`):**
- Stream may contain multiple `type: "result"` messages; parser finds the one with `structured_output`
- Conversation log assembled from `type: "assistant"` messages (text content blocks)
- Timeout: event-based capture (`OutputDataReceived`/`ErrorDataReceived`) for partial output on timeout

### Merge Resolution
When a merge conflict is detected (via `MERGE_CONFLICT` transition), a `merge_resolver` agent (Sonnet 4.6) is invoked to resolve conflicts before retrying. Configured in `workflow.classic.json` under `mergeResolution`.

### System Merge (Approved → Done)
The `Approved` state has `gateType: "system_merge"`. The system automatically merges the PR and moves the card to `Done`. On merge conflict, falls back to `Ready for Implementation`.

### Estimation
The design pipeline includes a calibration-based estimation step (step 4). Configuration in `workflow.classic.json`:
```json
"estimation": { "calibrationTicketId": "34", "calibrationSize": 1, "scale": [1, 2, 4, 8] }
```
- `estimator` role (haiku) sizes the ticket relative to a calibration ticket
- On COMPLETE, the design state's transition uses array format with `setField` to write the estimate to the card's `estimate` column:
  ```json
  "COMPLETE": [{ "type": "moveToColumn", "value": "Designed" }, { "type": "setField", "field": "estimate", "value": "{{estimation}}" }]
  ```
- `AgentRunner` logs a warning when estimation is configured but no step returned a structured `estimate` field (the estimator agent may have described the estimate in `detail` text only)
- `TransitionExecutor` validates that template variables are resolved before dispatching actions: if `{{...}}` patterns remain after substitution, the action is **skipped with a warning** instead of failing silently. Guard is active only when a `templateContext` is provided.

### Child Task Generation (Story → Task Decomposition)
User stories can generate child task tickets via the `cardTypes` config:
```json
"cardTypes": { "story": { "name": "User Story", "allowedChildren": ["task"] }, "task": { "name": "Task", "allowedChildren": [] } }
```

**Card type = `board_card.card_type` column** (key from `cardTypes`; NULL = untyped, no `allowedChildren` restriction; explicit `task` parent refuses children, logged + `run` event outcome `warning`). No type labels or type-field/label-prefix settings. Route with a `field` filter on `type`. Validator: `label` filter/`addLabel`/`removeLabel` with `type:` value is an error; typed literals (`setField`/`setFields`/`clearField`/field filters on type/priority/estimate), `polling.priorityOrder` (`P[0-9]`) and type values (must be `cardTypes` keys after lower-casing) checked at load; `cardTypes` keys match the type regex. `UpdateFileProcessor` validates typed values before `CreateCardAsync`: invalid estimate/priority dropped with a warning; type lower-cased, unknown → default with a warning; front matter `estimate` → `FieldValues["estimate"]`. Human doc: `docs/CardTypesAndGeneration.md`.

**Setting arbitrary project fields on generated children.** `GenerationConfig.SetFields` is a literal field→value map merged into `CreateCardRequest.FieldValues` after `CopyFields` (copied from parent) and the estimate. On key collision, `SetFields` wins. Typical use: drop the child directly into its initial pipeline stage — e.g. `"setFields": { "Activity": "Design" }`.

**Pipeline flow for stories:**
Backlog → Ready for Design → Designed → **Ready for Tasking** → Tasking → **Waiting for Tasks** → Done

**Pipeline flow for tasks:**
Ready for Design → Designed → Ready for Implementation → ... → Approved → Done

**Tasking step** ("Ready for Tasking" state):
- `generate_tasks` step uses `senior_engineer` role with `generate_children.md` prompt
- `generationConfig` on the step: `targetType: "task"`, `targetColumn: "Ready for Design"`, `linkToParent: true`, `copyFields: ["priority"]`
- Agent writes `new-{slug}.md` files to `.aiboard/updates/` with `estimate` in front matter (best-guess from scale [1, 2, 4, 8])
- `UpdateFileProcessor` creates child tickets with type, parent link, target column, copied priority field, and estimate
- Notification comments are skipped during structured generation (redundant with parent task list)
- Story estimate set to sum of child estimates via `setField` transition action

**Priority propagation:**
`GenerationConfig.CopyFields` specifies fields to copy from parent to child. `UpdateFileProcessor` fetches the parent card's metadata and passes matching values via `CreateCardRequest.FieldValues`. Currently used to copy `priority` (read from the parent's column via `Metadata`).

**Estimate rollup:**
- `updateParentSum` transition action: finds the card's parent via `trackedInIssues` cross-refs, sums the specified field across all `sub_item` children, and sets the result on the parent card
- Configured on "Ready for Design" COMPLETE transition (updates story estimate after each child's design refines its estimate) and on "Waiting for Tasks" COMPLETE transition (final sum when story completes)
- No-op if card has no parent or cross-ref resolver is unavailable

**Completion tracking (event-driven, not polled):**
- "Waiting for Tasks" is a `holding` state — the poller ignores it entirely, avoiding deadlock
- When a child task completes merge (Approved → Done), the `completeParentIfReady` transition action fires
- It finds the parent via `trackedInIssues` cross-refs, fetches all siblings via `trackedIssues`, and checks terminal states
- If all siblings are Done → transitions parent to Done via its COMPLETE transition target
- If siblings are pending → writes a replace-keyed `completion_progress` event on the parent (one per card, moved to bottom). The all-complete event carries `data.final="true"`; `PgCardEvents` never replaces a final event with a non-final one (single conditional upsert, no lock), so a slow worker's stale "k/N" cannot undo the completion. `CompletionRunner` marks its all-done event final too.
- `CompletionRunner` still exists for other `children_complete` use cases but is not used in the story-to-task flow

### Project key
Run data is keyed by `board_project.project_id`. `ProjectKey` (`Clients/ProjectKey.cs`): `Id` (slug, validated by `TaskBoard.Board.ProjectSlug`), `ShortHash` (8 hex of SHA-256(Id); container names only), `LegacyHash` (8 hex of SHA-256(`db:{Id}`); `ContainerReaper` also matches it so pre-V37 workers' containers are reaped). Singleton from `DbBoard:Project` (`ProjectKey.FromOptions`, fail-fast naming the key). Tables `agent_run`, `step_result`, `card_dependency_wait` carry `project_id` (V37, leading PK/index column); `agent_run.project_id` FK → `board_project` `ON DELETE CASCADE`; `step_result` FK `(project_id, run_id)` cascades; deleting a project deletes its run history. Views project `project_id`; `PgRunStore`/`PgMetricsStore`/`PgDependencyWaitStore` filter on it (including run-id-keyed writes). Container names `{prefix}-{ShortHash}-{cardId}-{rand}`; `card_id` is globally unique, so the hash only scopes the B4 `ContainerReaper` to one project. Grafana filters every panel by its Project variable. Proof: `MetricsProjectSeparationTests`.



### Failure Classification
`AgentRunner.ClassifyFailure(Exception)` maps executor-thrown exceptions to the `FailureReason` enum persisted to `agent_run.failure_reason`:
- `TimeoutException` → `TIMEOUT`
- `CliInfrastructureException` → `INFRASTRUCTURE` (subclass of `InvalidOperationException`; thrown by the three Docker executors when `IsDockerExitCode` holds: exit 125/126/127/137, a superset of the shell-level 126/127)
- Everything else → `AGENT_ERROR`

`RateLimitException` is handled in its own catch block (before `ClassifyFailure` is reached) and maps to `RATE_LIMIT`, because a rate-limited card stays in its column and runs again later. `ClaudeTokenUnavailableException` also has its own catch, recorded `INFRASTRUCTURE`, (see Secret handling).

### Rate Limiting
- `CliRateLimitDetector` holds the per-CLI stderr pattern lists and a single `Matches(stderr, patterns)` helper (case-insensitive substring match). `ClaudePatterns` = "rate limit", "overloaded". `CodexDefaultPatterns` = "rate limit" / "rate-limit" / "rate_limit" / "ratelimit" / "too many requests" / "insufficient_quota" / "quota exceeded". Bare "429" is deliberately omitted (false-positive risk on numeric substrings).
- `CliRateLimitDetector.IsClaudeRateLimited` (stderr) and `IsClaudeRateLimitedStdout` are used by the Docker Claude executors. `DockerCodexAgentExecutor.IsRateLimited` merges `CodexDefaultPatterns` with operator-supplied `DockerAgents:Codex:RateLimitPatterns`.
- **Stdout NDJSON detection.** Claude CLI `--output-format stream-json` can emit rate limits as stdout events shaped like `{"type":"rate_limit_event","rate_limit_info":{"status":"rejected",...}}`. `AgentOutputParser.HasRejectedRateLimitEvent(stdout)` walks NDJSON and returns true for any `rate_limit_event` whose `rate_limit_info.status` is not `"allowed"`. Matching is type-discriminated; malformed lines are skipped. `CliRateLimitDetector.IsClaudeRateLimitedStdout(stdout)` wraps the helper, and both Claude-family executors (`DockerClaudeAgentExecutor`, `DockerClaudeQwenAgentExecutor`) check it on non-zero exits after Docker infra exit-code classification (125/126/127/137). Codex has no equivalent event shape.
- All three executors throw `RateLimitException(RateLimitSource.AgentCli)` on: non-zero exit + matching stderr, OR non-zero exit + matching stdout `rate_limit_event`, OR exit 0 + empty stdout + matching stderr.
- `AgentRunner` catches `RateLimitException`; the card stays in its column and runs again when the limit resets or on another worker.
- `PollingRunner` backs off on agent CLI rate limits: 30min base (cap 2hr).

### Codex Executor Defensive Diagnostics
`DockerCodexAgentExecutor` is instrumented for loud failure and rich diagnostics. Silent text fallbacks are avoided. Tests: `DockerCodexAgentExecutorDiagnosticsTests`, `CodexOutputParserTests`.

- **Startup**: no host `codex --version` probe (host executor removed, P3-1b). The CLI version is the one baked into the sandbox image; `CliVersionPolicy.KnownGood` is used by the parser corpus tests.
- **Per-invocation Info logs**: combined prompt size (chars + KB), output schema size + SHA256 prefix (stable correlator), effective policy (`yolo`, `fullAuto`, `sandbox` values **plus source**: `providerParams`, `config`, `fullAuto/<src>` or `(none)`), full CLI command line.
- **Sandbox flags** (`DockerCodexAgentExecutor.BuildCodexArgumentList`): `yolo` → `--yolo` only. Else explicit `sandbox` → `--sandbox <v>`; else `fullAuto=true` → `--sandbox workspace-write`. Never emits `--full-auto` (deprecated in codex-cli 0.128, rejected by 0.156; in `codex exec` it only meant workspace-write). `FullAuto` option/`fullAuto` param kept for config compatibility.
- **Per-invocation warnings**: oversize prompt (>200 KB), `yolo` set with `fullAuto`/`sandbox` (redundant — yolo suppresses both).
- **Stderr hint detection** (`DetectStderrFailureHint`) — substring matcher with an ordered signature table; categories: Auth (`OPENAI_API_KEY`, `not authenticated`, `invalid_api_key`, 401/403), Model (`model_not_found`, `unknown model`), VersionDrift (`unrecognized subcommand`, `unknown command`, `unexpected argument`), Schema (`schema validation`), Sandbox (`sandbox policy`), Quota (`insufficient_quota`), Network (`Failed to connect`, `timed out`). First match wins. Hint is logged at Error and also prepended to the thrown exception's `Message` as `[Hint] Category: …`.
- **Loud-failure policy — no structured_output**: when the NDJSON stream contains no `structured_output` event, the executor does NOT fall back to text-keyword scanning of raw stdout. It only accepts a backward-compat single-document JSON with `structured_output` at the top. Anything else throws `InvalidOperationException` with a diagnostic block (first 3 + last 3 stdout lines, line counts, stderr head, detected hint). This prevents the classic silent failure where "COMPLETE" appears in prompt-echo and the card is wrongly moved to Done.
- **Stream health warnings**: `ParseStreamOutput` tracks unknown top-level event types (anything outside `thread.started`, `turn.started|completed`, `item.started|completed|updated`, `response.started|completed`, `assistant`, `user`, `system`) and logs a single end-of-parse warning with counts — signals CLI-version drift. Also warns when ≥10% of non-empty NDJSON lines are malformed (min 2) and when any event with `"error"` in its type is seen.
- **Exception-message stderr cap:** thrown exception messages include up to 4000 stderr chars; Error logs include up to 10000 stderr chars.

### ProcessRunnerDelegate (test seam)
All three Docker executors (`DockerClaudeAgentExecutor`, `DockerCodexAgentExecutor`, `DockerClaudeQwenAgentExecutor`) accept an optional `ProcessRunnerDelegate` constructor parameter that defaults to the static `ProcessRunner.RunProcessAsync`. Tests pass a custom delegate to replay prerecorded `(exitCode, stdout, stderr)` without launching a real subprocess. `AgentExecutorContractTests` (abstract base in `lambda/tests/…/Clients/AgentExecutorContractTests.cs`) defines the shared scenario set every executor must satisfy; per-executor subclasses supply provider-specific stdout shapes (Claude/Docker-Claude use `{"type":"result","structured_output":{…}}`; Codex uses `{"type":"turn.completed","structured_output":{…}}`).

### Inactivity Timer
Per-process stuck detection is layered on top of the hard wall-clock cap. `ProcessRunner.RunProcessAsync` accepts optional `int? inactivityTimeoutSeconds`. When set, a background monitor tracks the most recent stdout/stderr line via `Interlocked.Exchange` and polls every `max(1, min(30, threshold/4))` seconds. If the gap exceeds the threshold while the process is running, it cancels a scoped linked token and converts the resulting `OperationCanceledException` into `InactivityTimeoutException : TimeoutException`. Existing Docker cleanup paths, `AgentRunner.ClassifyFailure`, and candidate retry-on-timeout handling consume it as `TimeoutException`. `InactivityTimeoutSeconds = null` disables the check. Defaults: `TimeoutSeconds=7200`, `InactivityTimeoutSeconds=1200` on `DockerAgentOptionsBase`, `ClaudeCliLlmOptions`, and `CodexCliLlmOptions`.

### Two-Phase Graceful Shutdown
Applies to `--mode polling` (not agent mode — single card, exits naturally).

**`ShutdownCoordinator`** — thread-safe singleton injected into `Program.cs`, `PollingRunner`, and `AgentRunner`:
- `RequestShutdown()` — sets flag via `Interlocked.CompareExchange`; returns `true` only on first call; also cancels `IdleToken`
- `IsShutdownRequested` — read by runner loops before claiming new work
- `IdleToken` — `CancellationToken` cancelled on first Ctrl+C; used only for idle/backoff delays (not agent work)
- `Dispose()` — disposes internal `CancellationTokenSource`

**Two-phase Ctrl+C (in `Program.cs`):**
1. First Ctrl+C → `coordinator.RequestShutdown()` + log "Shutdown requested — finishing current work, press Ctrl+C again to force quit"
2. Second Ctrl+C → `cts.Cancel()` (hard cancel, existing behavior) + log "Force shutdown initiated."

**Runner loop behaviour:**
- `PollingRunner`: loop condition checks `!shutdownCoordinator.IsShutdownRequested`; idle/backoff delays use a linked token (main token + `IdleToken`) so they abort immediately on first Ctrl+C

**`AgentRunner` inter-step check (`stepIndex > 0` guard):**
- Before each step after the first, checks `IsShutdownRequested`
- If set: for `commit_and_push` stages — commits and pushes partial work (best-effort, failure is logged as warning); for all stages — the card stays in its column so it can be re-processed; returns `AgentOutcome.COMPLETE` (controlled interruption, not a failure)
- Nested try/catch isolates push failure (inner) → commit failure (outer); either failure still returns COMPLETE

## Component Relationships

| Component | Responsibility |
|-----------|----------------|
| Web board (Postgres + API + UI) | Human UI, planning content, state via column position |
| ITaskBoardClient | Board abstraction; `DbTaskBoardClient` is the implementation |
| ICardDependencyClient | Blocking dependency abstraction (`DbCardDependencyClient`) |
| AgentRunner | Direct agent execution: fetch cards → worktree → steps → post-process. Per step, `step.GetEffectiveSlots()` selects the single-agent path or ordered slot execution through `CandidateExecutor.ExecuteSlotAsync`. Slot loop: `Failed` advances to the next slot; `Won` and `NeedsInfo` short-circuit; if all slots fail, the last slot result is surfaced. Prior-step context includes only canonical rows, excluding `candidate_group_id`/`candidate_index`, `:cand-` step names, and `:evaluator` rows from `.aiboard/context/step-history.md` and gate `{StepHistory}`. |
| CandidateExecutor | Optional slot/candidate service. `ExecuteSlotAsync(SlotConfig, slotIndex, totalSlots, request, ct) → SlotResult` creates candidate branches/worktrees from canonical HEAD via `GitWorkspaceManager.CreateWorktreeFromStartPointAsync`, runs all candidates concurrently via one `Task.WhenAll`, preserves declaration-order `candidate_index`, persists per-candidate `step_result` rows (`candidate_group_id`, `candidate_index`, `provider`, `slot_index`), runs an evaluator row (`:evaluator`, with `:slot-N` infix for multi-slot, no `candidate_group_id`), parses `winner_index`/`scores`, updates evaluation rows, and promotes the winner. Per-candidate retries catch `RateLimitException`/`TimeoutException` according to `CandidateOverride.Retries` and `RetryOn` (default `[RATE_LIMIT, TIMEOUT]`) with 30s base, 2x exponential, 5min cap, and ±20% jitter; failed retries are not separate rows. Single-candidate slots may omit `Evaluator`; COMPLETE promotes, NEEDS_INFO returns NeedsInfo, ERROR returns Failed. Commit modes promote with `git reset --hard {winner-branch}`; discard mode uses `PromoteDiscardWinnerArtifacts` to mirror winner `.aiboard/{tasks,updates}/` into canonical without changing git state. Candidate worktrees and branches are best-effort cleaned after promotion. Commit-mode evaluator prompts use `git diff` against `slotStartCanonicalSha`; discard-mode prompts use `.aiboard/tasks/{cardId}.md` plus `.aiboard/updates/*.md`. Gate checks diff against `agent_run.state_entry_canonical_sha` or `runStartCanonicalSha`; the state-entry SHA advances when pre-step merge pulls `origin/<default-branch>` into the card branch so merged mainline progress is excluded. Candidate branch shape: `aiboard-cand/{cardId}-{groupShort}-{index}-{provider}`. |
| RerunCacheGate | Deterministic skip cache (v2; see Multi-Step Execution). `EvaluateAsync(cardId, inputs, ownKey, ownSection, state, step)` returns `IsHit` per the hit rule. AgentRunner skips the LLM call and emits `kind:cache_hit` on hit. Forced re-run = change brief/title/type/comment/read section/config/prompt. Never reusable: a step whose section write failed (no input_hash persisted); a gate that requested optional steps. Read-section hash token = content hash + `+owner` when owner-edited. `reads` hashed as sorted set (null ≠ []). `step_result.detail` = worker-rendered task file, never the agent-edited file. |
| SectionReads | Pure `Resolve(WorkflowConfig, WorkflowState, stepIndex) → SectionView(OwnKey, Declared, Excluded)`; decides which sections a step sees and hashes. |
| CardDocument / SectionContent | `CardDocument.Render(card, sections)` = brief + `## {Title}` per section (task file, `{TaskBody}`); `SectionContent.Build(SectionUpdate)` = content + `### Open Questions` / `### Resolved Decisions` lists. No markers. |
| ICardSections / PgCardSections | `card_section` store (V36); see ITaskBoardClient Abstraction. Registered in worker `Program.cs`; API builds it per request. |
| AgentInitFileResolver | Static helper invoked at agent invocation sites. Provider→filename map: Claude → `CLAUDE.md`; Codex → `AGENTS.md`. If the expected init file is missing and a sibling provider file exists, mirrors via relative symlink and falls back to copy on `UnauthorizedAccessException`/`IOException`. Injection sites: `AgentRunner.ExecuteWithSessionAsync`, `CandidateExecutor.ExecuteSingleCandidateAsync`, `CandidateExecutor.RunEvaluatorAsync`. `EnsureInitFile` returns an `InitFileMirror?` token; call sites cleanup in `finally`. Cleanup removes symlinks and byte-identical copies only; edited copies are preserved with a warning. Pre-existing expected files opt out. |
| MergeRunner | Git merge + push for `system_merge` gate type |
| CompletionRunner | Polls child cards for `children_complete` gate type |
| PollingRunner | Automatic card pickup via priority-sorted polling |
| DependencyGuard | Enforces `dependencyPolicy` before agent/merge execution and during polling selection |
| DockerClaudeAgentExecutor | Claude CLI inside `docker run -i --rm`; provider key `docker-claude-cli` (alias `claude-cli`); registered in every Docker mode |
| DockerCodexAgentExecutor | OpenAI Codex CLI inside `docker run -i --rm --init`; provider key `docker-codex`; registered in every Docker mode. Image `aiboard-codex-sandbox:latest` from `docker/codex-sandbox/Dockerfile`. Container isolation makes `Yolo=true` the default; outbound HTTPS goes through the egress proxy (Agent isolation). Auth uses a per-run staged copy of host `~/.codex/`: allowlisted top-level credential files (`auth.json`, `config.toml`, `cap_sid`, `version.json`, `.personality_migration`) mount read-only under the agent-owned `/home/agent/.codex`; runtime state files (`models_cache.json`, `state_*.sqlite*`, `logs_*.sqlite*`, `sandbox.log`, `history.jsonl`) are neither copied nor mounted. Heavy subdirs (`sessions`, `log`, `screenshots`) are excluded; surviving subdirs are not mounted. `installation_id` is supplied via `CODEX_INSTALLATION_ID`, generated at `<UserProfile>/.aiboard/codex_installation_id` unless `DockerCodexAgentOptions.InstallationId` overrides it; the sandbox entrypoint writes it into agent-owned `~/.codex/installation_id`. Parser behavior is shared with host Codex via `CodexOutputParser` (agent_message fallback, stdout-over-exit recovery except infra exit codes 125/126/127/137, version-drift warnings). |
| DockerClaudeQwenAgentExecutor | The local Qwen executor (D16): Claude CLI inside `docker run -i --rm` redirected to the local llama.cpp proxy (default `http://llama-server:8080` — bare host:port, no `/v1` suffix; the Anthropic Messages adapter inside the CLI appends `/v1/messages` itself); provider key `docker-claude-qwen`; registered in every Docker mode. Reuses `aiboard-agent-sandbox:latest` (the existing Claude image) — the Qwen redirect is purely runtime env-var work. Same Claude CLI invocation as `DockerClaudeAgentExecutor` (`--json-schema`, NDJSON parsing via `AgentOutputParser.ParseStreamOutput`, exit-code classification, rate-limit detection) with the **headline benefit** that `--json-schema` is enforced server-side: the proxy translates the schema to a tool-call constraint that llama.cpp's `qwen3_coder` jinja template constrains during generation. Per-call model selection via `AgentExecutionContext.Model` → `ANTHROPIC_MODEL` env var. Stderr hint detection via `CliFailureHintDetector.ClaudeQwenSignatures` (Network / Model / Auth / Config / Schema categories with Anthropic-style hint texts). No session reuse implemented (each step spawns a fresh container — fine for the candidate-evaluation use case where worktree mounts differ per candidate anyway). |
| DockerMountBuilderBase / DockerClaudeMountBuilder / DockerCodexMountBuilder / DockerClaudeQwenMountBuilder | Builds shared workspace/`.git` bind mounts plus provider-specific extras. Claude copies host `~/.claude` to a per-run RW staging mount at `/home/agent/.claude`. Codex copies only `auth.json`, `config.toml`, `cap_sid`, `version.json`, and `.personality_migration` from `~/.codex`, mounts each file read-only under `/home/agent/.codex/{filename}`, excludes `sessions`/`log`/`screenshots`, never mutates the host directory, never mounts subdirs, and provides `installation_id` via `CODEX_INSTALLATION_ID` plus sandbox entrypoint write. Claude→Qwen writes a synthetic `~/.claude` (onboarding settings + dummy credentials) and never mounts the operator's real Anthropic credentials. All builders inject provider env through `DockerMountContext.EnvironmentVariables`. |
| DockerMountContext | Disposable context: mount list, env vars (`GIT_OPTIONAL_LOCKS=0` plus provider-specific vars), path translation map, temp file cleanup |
| DockerAgentOptionsBase / DockerClaudeAgentOptions / DockerCodexAgentOptions / DockerClaudeQwenAgentOptions / DockerMount | Shared Docker-runtime config on the base (image, user, limits, reuse, additional mounts, performance volumes); Claude-specific config on its derived class (prompt mount, budget, credential path/mount); Codex-specific config on its derived class (`Yolo` defaulting to `true` since the container is the sandbox, `FullAuto`, `Sandbox`, `CredentialPath`/`CredentialMountPoint` for `~/.codex` staging, `RateLimitPatterns`, `EnvVarsToRemove`); Claude→Qwen specific config on its derived class (`ProviderBaseUrl` defaulting to `http://llama-server:8080` — bare host:port, NO `/v1` suffix because Claude CLI's Anthropic Messages adapter appends `/v1/messages` itself, `AuthToken`, `ModelName`, `MaxBudgetUsd`, `DisableAttributionHeader`, `DisableNonessentialTraffic` — both default true to keep llama.cpp's prefix cache warm and prevent the CLI pinging api.anthropic.com for telemetry) |
| CliRateLimitDetector | Shared stderr pattern matching for CLI executors; exposes `ClaudePatterns`, `CodexDefaultPatterns`, and a `Matches(stderr, patterns)` case-insensitive helper |
| CliFailureHintDetector | Shared stderr signature detection across CLI executors. Exposes `CodexSignatures` (Auth / Model / VersionDrift / Schema / Sandbox / Quota / Network) and `ClaudeQwenSignatures` (Network / Model / Auth / Config / Schema — local llama.cpp server failures, Anthropic-style hints). Returns a `FailureHint(Category, Hint)` that executors include in thrown exception messages. |
| ProcessRunnerDelegate | Optional delegate seam injected into each CLI executor constructor; defaults to `ProcessRunner.RunProcessAsync`; lets tests replay prerecorded process output via `AgentExecutorContractTests` |
| AgentExecutorMap / AgentExecutorResolver | `AgentExecutorMap.Build(mode, dockerAvailable)` picks the executor type per provider key (see Agent Executor Pattern); `AgentExecutorResolver` is the registry built from it (`ForSingleExecutor` test helper maps every `KnownProviders` key). Keys: `claude-cli` (alias), `docker-claude-cli`, `docker-codex`, `docker-claude-qwen`, `stub`. No `codex` key. |
| CodexOutputParser | Static class used by `DockerCodexAgentExecutor` for NDJSON parsing of `codex exec --json` stream output. Methods: `Parse(stdout, logger) → (resultJson, conversationLog)`, `TryRecoverStructuredOutput`, `TryParseSingleDocumentStructured`, `TryWrapAgentMessageAsStructured`, `BuildNoStructuredOutputDiagnostic`. Supports Codex CLI 0.125.0+ `agent_message` fallback (outcome JSON in final `item.completed` text), version-drift warnings, malformed-line ratio warnings, and error-event sample collection. |
| GitWorkspaceManager | Git worktree lifecycle for isolated agent execution. Every `git worktree add|remove|prune|list` and `git branch -D` goes through `RunWorktreeGitAsync`: per-repo `SemaphoreSlim` keyed on `git rev-parse --git-common-dir` (main checkout + linked worktrees share it; case-insensitive on Windows only), held until git exits; no-token calls get a 60 s budget; the cross-process `failed to read .git/worktrees/N/commondir` error is retried 3x (`IsWorktreeRaceError`, `PrepareRetryAsync` reuses a branch left by a failed `add -b`). Concurrent calls race on `.git/worktrees/*`, hit by candidate fan-out. Branch probes use `show-ref`/`for-each-ref` (`RefExistsAsync`). Never call `RunGitAsync` directly for `worktree` subcommands. Candidate setup lets `OperationCanceledException` escape. Guard test: `GitWorkspaceManagerWorktreeRaceTests` (`AIBOARD_TEST_WORKTREE_ROUNDS` raises rounds). |
| ImageDownloader | Downloads card-referenced images to `.aiboard/images/{cardId}/` |
| TaskFileManager | Write board cards as `.aiboard/tasks/{id}.md` files + comments files. `WriteCommentsFileAsync(…, comments, events, …)`: Reviewer Directives = people's comments (verbatim); Agent History = `card_event`s except `candidate` (HTML comments and conversation-log blocks stripped). Downstream agents never see loser/candidate audit output. |
| UpdateFileProcessor | Processes `.aiboard/updates/` files for child ticket creation, dependency linking, and cross-card comments |
| CrossReferenceResolver | Parse card references, fetch dependent cards |
| ProjectKey | Process-lifetime project key (`Id` = `DbBoard:Project`, `ShortHash` for container names); fail-fast `ProjectKey.FromOptions`; injected into run-data stores, executors, `ContainerReaper`, `StepCheckRunner`, `MetricsRunner` |
| IRunStore / PgRunStore | Agent run and step result persistence (PostgreSQL); writes/reads scoped to `project_id` |
| IMetricsStore / PgMetricsStore | Read-only analytical queries over agent_run + step_result; scoped to `project_id` |
| MetricsRunner | CLI metrics mode: queries IMetricsStore and formats output for `--mode metrics` |
| SinceParser | Parses `--since` time strings (e.g., `7d`, `24h`, `1w`) into UTC DateTime offsets |
| PrerequisiteValidator | Startup validation of providers (git, Docker, orphan containers, Postgres) and prompt files |
| StartupConfigValidator | Pre-flight IConfiguration validation: `BoardProvider` must be `db` or empty; requires `DbBoard:Project` + `Database:ConnectionString`; unknown `AgentExecutor` (modes: `AgentExecutorModes`), removed providers/flags/config (`codex`, `docker-opencode`, `Unsafe`, `ClaudeCli`, `CodexCli`; see Agent Executor Pattern), unsafe Docker settings; errors abort, warnings continue |
| ValidationRunner | Read-only `--mode validation`: static workflow rules + prompt files + Docker image availability; produces `ValidationFinding` records |
| CardClaimGuard / PgCardClaims | Claims every card the worker runs, in place, 2-minute lease renewed every 40s; `ClaimedElsewhere` when a live claim exists; takeover of an expired claim calls `ContainerReaper.StopCardContainersAsync` (`docker rm -f` of that card's `aiboard-*` containers on this host). Lost claim cancels the run. See Working flag. |
| DiagnoseRunner (working) | A card with a live claim in its column diagnoses as `WORKING` (who, since, lease end); an expired claim diagnoses as ELIGIBLE. |
| DiagnoseRunner | `--mode diagnose --card-id N`: read-only "why isn't this card being picked up?" triage. Fetches the card, classifies the column, then either describes the resolved state's gateType (ELIGIBLE / BLOCKED BY DEPENDENCIES / HOLDING / DONE / ENTRY / IN PROGRESS / manual gate / ambiguous) or walks each candidate state's filter chain. Per-state listing shows the first failing filter (ordered assignee→field→label by operator-pitfall frequency); a single "Most likely cause" headline picks the highest-priority failure across all states. **Routing uses structured `FilterFailure(CardFilter, string)` records** matched on `Filter.Type`/`Filter.Operator` — never substring-match against description text. Headline branch (assignee-isEmpty filter fails AND card is assigned) prints board-native guidance (unassign the user on the card in the web board) — assignment-as-WIP-lock is the highest-frequency operator pitfall on shared-column example workflows. **Dependency-blocked branch** (when a `DependencyGuard` is constructor-injected and the resolved state's gateType is actionable): consults the guard with `recordSideEffects: false` so the diagnose call is fully read-only (no `card_dependency_wait` writes, no blocked event, no Info log), and on a blocked verdict surfaces `BLOCKED BY DEPENDENCIES` with the unresolved-blocker list and board-native guidance for removing the dependency. Closes the gap where a card with unresolved blockers but no other filter failures would diagnose as ELIGIBLE while polling silently skipped it. Returns 0 on successful diagnosis, 1 only on board-fetch failure. |
| CardSelector / CardFilterEvaluator | Polling card selection and filtering logic |
| WorkflowConfig.ResolveState | Centralized state resolution: matches card column + evaluates filters; replaces all direct `States.TryGetValue` lookups; throws on ambiguity |
| WorkflowConfig.GetEffectiveColumn | Returns state's effective column name (explicit `Column` property or state key fallback) |
| WorkflowConfig.FindStatesByColumn | Returns all states whose effective column matches a given name |
| WorkflowConfig.GetTerminalColumnNames | Returns distinct effective column names for all terminal states (use instead of `GetTerminalStateNames` for column comparisons) |
| AgentIdentity | Singleton process-lifetime record `(FamilyName, MachineName)`. **Family name** is random per process session — all agents in one polling run share the same family name. **Given name** is deterministically derived from `provider:model` via SHA-256 (big-endian 4-byte modulo 200-entry pool) so the same provider+model always resolves to the same given name across any session or machine. `ResolveGivenName(provider, model)` is a static lookup. `FormatAgentName(provider, model)` returns `"GivenName FamilyName on MachineName"`; falls back to `DisplayName` (`"FamilyName on MachineName"`) when provider is null. Registered as DI singleton in `Program.cs`; `agent_run.agent_identity` stores `DisplayName`. Step-level comments use the full `FormatAgentName` output; session-level contexts (rate-limit, error, merge, completion) use `DisplayName`. `CandidateExecutor` accepts optional `AgentIdentity?` for per-candidate comment naming. |
| ShutdownCoordinator | Thread-safe two-phase Ctrl+C shutdown: `IsShutdownRequested` flag + `IdleToken`; singleton shared by `Program.cs`, runners, and `AgentRunner` |
| IResourcePool / ResourcePool | Named-resource concurrency caps. Operators declare resources (e.g. `local-llm`) with `MaxConcurrent` slots and tag providers that need them. `AcquireAsync(providerKey, ct)` returns an `IAsyncDisposable` lease holding a `SemaphoreSlim` slot per declared resource, sorted alphabetically to prevent deadlock and released in reverse order. Providers without declared resources get a no-op lease. Wrapped at `AgentRunner.ExecuteWithSessionAsync`, `CandidateExecutor.ExecuteCandidateWithRetriesAsync`, and `CandidateExecutor.RunEvaluatorAsync`. Projects running `docker-claude-qwen` candidates against the local llama.cpp server should map it to a `local-llm` pool with `MaxConcurrent=1`. Empty config registers no pools and every acquire is a no-op. |
| SystemSleepInhibitor | Prevents OS sleep during polling (Windows/Mac/Linux) |
| PromptBuilder | Assembles system + task prompts for agent execution |
| workflow.classic.json | Design → implement → test workflow on the DB board |
| workflow.steps.json | Step-loop workflow; API default `WorkflowConfigPath` |
| workflow.simple.example.json | Example config demonstrating shared-column multi-phase workflow (5 phases sharing "Ready" column, disambiguated by Activity field + assignee filters). |
| workflow.story-decomposition.example.json | Example config demonstrating end-to-end parent-story → child-task decomposition: `Ready for Tasking` (story-only, `type` field filter) with `generate_tasks` step + `generationConfig`, `Waiting for Tasks` holding state, `updateParentSum` on design COMPLETE for estimate roll-up, `completeParentIfReady` on terminal Done for event-driven parent advance. Reference for remote-Claude workflow design — diff against existing `workflow.json` and merge the decomposition machinery. Ships at install root. |

## Workflow Configuration
**File-based** — `workflow.steps.json` or `workflow.classic.json`, selected via config key `WorkflowConfigPath` (env var or `--workflow-config`).

Schema:
```json
{
  "states": {
    "<state_key>": {
      "name": "<display_name>",
      "column": "<board_column_name>",
      "gateType": "agent_run | manual_gate | manual_entry | holding | terminal | system_merge | children_complete",
      "gitBehavior": "discard | commit_only | commit_and_push",
      "providerParams": { "<key>": "<value>" },
      "includeInAgentContext": true,
      "pipelineOrder": 1,
      "steps": [
        { "name": "<step_name>", "role": "<role_key>", "taskPromptFile": "<path>",
          "generationConfig": { "targetType": "<cardType>", "targetColumn": "<state>", "linkToParent": true, "copyFields": ["<field>"] } }
      ],
      "gateCheck": {
        "role": "<role_key>",
        "taskPromptFile": "<path>"
      },
      "optionalSteps": [
        { "name": "<step_name>", "role": "<role_key>", "description": "...", "triggerCriteria": "...", "taskPromptFile": "<path>", "providerParams": {} }
      ],
      "transitions": {
        "COMPLETE": "<column> | [{ \"type\": \"moveToColumn\", \"value\": \"...\" }, { \"type\": \"setField\", \"field\": \"...\", \"value\": \"...\" }, { \"type\": \"updateParentSum\", \"field\": \"...\" }]",
        "NEEDS_INFO": "<column>",
        "ERROR": "<column>",
        "GATE_FAIL": "<column>",
        "MERGE_CONFLICT": "<column>"
      }
    }
  },
  "roles": {
    "<role_key>": {
      "model": "<model_id>",
      "systemPromptFile": "<path>",
    }
  },
  "mergeResolution": { "role": "<role_key>", "providerParams": {} },
  "polling": { "priorityOrder": ["P0", "P1"] },
  "estimation": { "calibrationTicketId": "<id>", "calibrationSize": 1, "fieldName": "<field>", "scale": [1, 2, 4, 8] },
  "dependencyPolicy": { "enabled": false, "enforcedStates": ["Ready for Implementation"], "satisfiedColumns": ["Done"], "commentOnBlocked": true },
  "cardTypes": { "<type_key>": { "name": "<display>", "allowedChildren": ["<type_key>"] } }
}
```

- `column`: optional board column name for the state; if omitted, falls back to the state key (backward compatible). Use when multiple states share a single board column — each state must then have `filters` to disambiguate. `WorkflowConfig.ResolveState(BoardCard)` uses `GetEffectiveColumn` + filter evaluation to resolve. Throws on ambiguity (multiple states pass filters for the same card).
- `steps` array is required for `agent_run` states; legacy top-level `role`/`taskPrompt` fields are startup-invalid.
- `taskPromptFile` takes precedence over `taskPrompt` (inline fallback preserved)
- `systemPromptFile` takes precedence over `systemPrompt`
- `providerParams` are state-level (shared across all steps)
- Step `section` (default step name; key `^[a-z][a-z0-9_-]{0,62}$`, unique across main steps), `reads` (sections the step sees and is cached on; each a main step's section or `optional:{name}`; not own key, not a later same-state step's; default = every visible section), `writesDescriptionSection` (false = no section; gates/evaluators never write). Role `sections` is ignored.
- `generationConfig` on a step configures child ticket creation: `targetType`, `targetColumn`, `linkToParent`, `copyFields`
- `copyFields` copies specified field values from parent card metadata to created children (e.g., `["priority"]`)
- `updateParentSum` transition action sums a field across all `sub_item` children and sets the result on the parent
- `completeParentIfReady` transition action checks if the card's parent has all children in terminal states and transitions the parent if so; writes the replace-keyed `completion_progress` event otherwise (final when all done)
- New ticket front matter supports `estimate:` field — value is set on the created card and summed for parent rollup
- New ticket front matter supports `blockedBy:` and `blocks:` lists — dependencies are linked after same-batch slugs resolve
- `dependencyPolicy` controls pickup/merge gating for dependency links; default disabled
- State keys are column names (unless `column` property is set)
- Validator enforces: if multiple states share a column and any has an actionable gate type (`agent_run`, `system_merge`, `children_complete`), all states on that column must have `filters`
- `--mode agent --state <stateId>` CLI parameter overrides filter-based resolution for direct card invocation

## Roles

| Role | Model | Purpose |
|------|-------|---------|
| `senior_engineer` | claude-opus-4-6 | Design and design review steps |
| `implementer` | claude-sonnet-4-6 | Code implementation (same system prompt as senior_engineer) |
| `code_reviewer` | claude-sonnet-4-6 | Post-implementation code review |
| `qa` | claude-opus-4-6 | Test validation |
| `gate_checker` | claude-haiku-4-5-20251001 | Lightweight gate checks after design, implementation, and test |
| `estimator` | claude-haiku-4-5-20251001 | Ticket estimation (design step 4, calibration-based) |
| `specialist_reviewer` | claude-sonnet-4-6 | On-demand specialist reviews requested by gate checks |
| `senior_specialist_reviewer` | claude-opus-4-6 | High-stakes specialist reviews (legal, compliance, privacy) |
| `merge_resolver` | claude-sonnet-4-6 | Merge conflict resolution |

### Role-Level Fallback

A `WorkflowRole` may declare an ordered `Fallbacks` chain — list of `RoleFallback(Provider, Model?, ProviderParams?)` — that the runtime walks when the role's primary provider throws an exception classified to a `FailureReason` in the role's `FallbackOn` set. Default `FallbackOn` = `[RATE_LIMIT, AGENT_ERROR, INFRASTRUCTURE, TIMEOUT]`: every non-cancellation executor failure category before a valid `AgentResult` exists. An in-band `AgentResult{Outcome=ERROR}` is not an exception and never triggers role fallback; it follows workflow transitions. Cancellation (`OperationCanceledException`) is never a fallback trigger. Operators may set `FallbackOn` to a narrower exception-category subset.

Wired into the **single-agent invocation sites only**: gate check, optional reviewer, simple-step main path (no slots/candidates), and the evaluator role inside `CandidateExecutor`. **NOT wired** into `CandidateExecutor.ExecuteSingleCandidateAsync` — candidates already have per-candidate `Retries` / `RetryOn` and slot-level chain mechanisms, and adding role-level fallback there would overlap.

`AgentRunner.ExecuteWithSessionAndRoleFallbackAsync` walks the chain: attempt 0 uses the configured session (always null today, see Container Session Reuse), attempts 1+ pass `session=null` so `ExecuteWithSessionAsync` executes directly. The init-mirror, resource-pool lease, and provider-mismatch logic inside `ExecuteWithSessionAsync` all run unchanged per attempt. The wrapper returns `(AgentResult, SessionExecMs, ActualProvider, ActualModel)` so callers persist the fallback's identity to `step_result.provider/model` rather than the role's primary — this is what makes a future `v_role_fallback_rate` view possible from data already on disk.

`CandidateExecutor.RunEvaluatorAsync` uses an analogous loop without sessions (the evaluator never had session reuse). The evaluator schema (`AgentSchemas.EvaluatorOutcomeSchema` vs the OpenAI variant) is recomputed per attempt via the new `SchemaForProvider(providerKey)` helper so a Claude → Codex fallback chain swaps the schema correctly. If the loop ends without setting a result (e.g. the final attempt threw a `RateLimitException` not in the catch's allow-list), the wrapper rethrows so the outer rate-limit handler releases the claim (the card stays in its stage and retries in place).

A fallback's `Model` defaults to the role's primary `Model` when omitted, and its `ProviderParams` overlay (rather than replace) the caller's primary params on key collision. Cross-provider fallbacks should pin a model that the fallback's executor accepts (Codex doesn't accept `claude-opus-4-6`); the existing `AuditCrossProviderCandidateModels` warning surfaces this case for candidates, and operators are expected to follow the same guidance for fallbacks.

Validator (`WorkflowConfigValidator.ValidateRoleFallback`) errors on: empty fallback provider; unknown fallback provider (cross-checked against `StartupConfigValidator.KnownProviders`); `FallbackOn` set without any `Fallbacks` declared. `AGENT_ERROR` is allowed in `FallbackOn` because it means an executor-thrown exception category, not an in-band agent verdict. `WorkflowConfig.GetRequiredProviders` and `GetAllReferencedProviders` both include fallback providers, so `--mode validation`'s Docker-image probe pass tests fallback images even when no role uses the fallback as its primary.

Schema (additions to `WorkflowRole` JSON):
```json
"roles": {
  "gate_checker": {
    "provider": "docker-claude-cli",
    "model": "claude-haiku-4-5-20251001",
    "systemPromptFile": "prompts/gate_checker.md",
    "fallbacks": [
      { "provider": "docker-codex", "model": "gpt-5.4-mini" }
    ],
    "fallbackOn": ["RATE_LIMIT", "AGENT_ERROR", "INFRASTRUCTURE", "TIMEOUT"]
  }
}
```

## Prompt File Structure

| File | Used By |
|------|---------|
| `prompts/senior_engineer.md` | senior_engineer, implementer (system prompt) |
| `prompts/code_reviewer.md` | code_reviewer (system prompt) |
| `prompts/qa.md` | qa (system prompt) |
| `prompts/gate_checker.md` | gate_checker (system prompt) |
| `prompts/estimator.md` | estimator (system prompt) |
| `prompts/merge_resolver.md` | merge_resolver (system prompt) |
| `prompts/states/ready_for_design.md` | Design step 2 (create_design) |
| `prompts/states/steps/review_related_tickets.md` | Design step 1 |
| `prompts/states/steps/review_design_conflicts.md` | Design step 3 |
| `prompts/states/steps/estimate_ticket.md` | Design step 4 (estimation) |
| `prompts/states/steps/generate_children.md` | Child task generation |
| `prompts/states/ready_for_implementation.md` | Implementation step 1 (implement) |
| `prompts/states/steps/code_review.md` | Implementation step 2 |
| `prompts/states/ready_for_test.md` | Test step 1 (QA validation) |
| `prompts/states/steps/update_documentation.md` | Test step 2 (documentation update) |
| `prompts/gates/post_design.md` | Gate check after design |
| `prompts/gates/post_implementation.md` | Gate check after implementation |
| `prompts/gates/post_test.md` | Gate check after test |
| `prompts/optional-steps/design/*.md` | Optional design specialist reviews (12 files) |
| `prompts/optional-steps/impl/*.md` | Optional implementation specialist reviews (12 files) |
| `prompts/optional-steps/test/*.md` | Optional test specialist reviews (10 files) |

## Database Tables

Run tables carry `project_id TEXT NOT NULL`. `agent_run` (PK `(project_id, run_id)`) and `card_dependency_wait` FK → `board_project` `ON DELETE CASCADE`; `step_result` (PK `id`) reaches `board_project` only through its composite FK `(project_id, run_id)` → `agent_run` (cascade). Value: the project slug.

### agent_run (run tracking)
| Column | Description |
|--------|-------------|
| project_id | Project id (PK with run_id; FK → `board_project`) |
| run_id | TEXT (PK with project_id) |
| card_id | Card ID |
| agent_identity | Session display name (`"FamilyName on MachineName"`) at the time the run started; TEXT, display-only |
| state_name | Workflow state that triggered the run |
| started_at_utc | Run start time |
| completed_at_utc | Run end time (nullable) |
| outcome | COMPLETE / NEEDS_INFO / ERROR (nullable) |
| failure_reason | Structured failure category for ERROR outcomes: `RATE_LIMIT`, `AGENT_ERROR`, `INFRASTRUCTURE`, `TIMEOUT` (nullable; NULL for non-error outcomes) |
| estimate | Story point estimate captured from the estimation step (nullable) |
| session_startup_ms | Time (ms) to create and start the Docker container for a session-based run (nullable; NULL = no session) |
| rate_limit_events | INT NOT NULL DEFAULT 0; incremented by `IRunStore.IncrementRateLimitEventsAsync` whenever `AgentRunner` catches a `RateLimitException` (V22) |

Indexes: `(project_id, card_id)`, `(project_id, card_id, state_name)`, `(project_id, started_at_utc)`.

### step_result (step tracking)
| Column | Description |
|--------|-------------|
| project_id | Project id (part of composite FK `(project_id, run_id)` → `agent_run`; PK is `id`) |
| id | UUID (PK) |
| run_id | FK component to agent_run (composite `(project_id, run_id)`) |
| step_name | Step name within the run; unique within `(project_id, run_id)` |
| role | Agent role executed |
| outcome | Step outcome |
| detail | Step output detail (nullable) |
| started_at_utc | Step start time |
| completed_at_utc | Step end time (nullable) |
| session_exec_ms | Time (ms) for this step's execution via `docker exec` (nullable; NULL = no session or non-Docker executor) |
| cost_usd | NUMERIC(10,6) NULL — total USD cost for this step's LLM call (Claude only; Codex / local-LLM stay null) |
| input_tokens / output_tokens | BIGINT NULL — populated from `usage.input_tokens` / `usage.output_tokens`; local-LLM rows include Qwen token data |
| cache_read_tokens / cache_creation_tokens | BIGINT NULL — Claude-specific cache token counts; null for other providers |
| fast_path_hit | BOOLEAN NULL — deprecated compatibility column; no longer written. Cache decisions use `execution_kind` (`cache_hit` / `full_run`) |
| execution_kind | TEXT NOT NULL DEFAULT 'full_run' — `cache_hit` when deterministic cache reused a prior step_result; `full_run` otherwise. Read by `v_cache_hit_rate` |
| output_summary | TEXT NULL — short narrative captured at step completion; reused as synthetic detail on cache hit |
| input_hash | TEXT NULL — SHA-256 of operator-side input bundle (v2: title+type+brief, human comments, read-section hashes, step config, prompts) |
| section_output_hash | TEXT NULL — the step's own section `content_hash` after the run (null = wrote none) |
| section_update_json | JSONB NULL — raw `section_update` directive returned by the agent for replay/debugging |
| source_run_id / source_step_result_id | TEXT NULL / UUID NULL — back-pointers from cache-hit rows to the source row whose result was reused |
| structurer_fallback_used | BOOLEAN NULL — historical (OpenCode structurer); no executor sets it; old rows may be true |
| evaluator_prompt_chars | INT NULL — char length of evaluator prompt body on `:evaluator` rows |
| winner_regressed | BOOLEAN NULL — true on selected candidate winners when the same run's gate check returned ERROR/GATE_FAIL; updated by `IRunStore.FlagWinnersRegressedForRunAsync` |

### SQL Views (metrics)
| View | Description |
|------|-------------|
| `v_run_metrics` | One row per completed run; projects `project_id`; derived `duration_seconds`, `is_complete`, `is_error`, `is_rate_limited`; `is_rate_limited` uses `failure_reason = 'RATE_LIMIT'` |
| `v_step_duration` | One row per completed step; projects `project_id`; `duration_seconds` derived |
| `v_card_metrics` | Per-`(project_id, card_id)` aggregates: cycle time, working time, waiting time |
| `v_card_rework` | `(project_id, card_id, state_name)` re-entered more than once; `WHERE outcome IS NOT NULL` to exclude in-progress runs |
| `v_provider_role_metrics` | Aggregates per-`(role, provider)` candidate runs: wins, win rate, avg quality score, avg duration, cost/token/cache aggregates, and structurer fallback rate |
| `v_evaluator_reliability` | Per-`(evaluator-role, evaluator-provider)` regression rate. LEFT JOIN of evaluator rows to selected candidate siblings on `(run_id, state_name)`; `regression_rate_percent` = share where the winner has `winner_regressed = true` |
| `v_cache_hit_rate` | Per-`(state, step, role, provider)` deterministic-cache hit rate from `execution_kind in ('full_run','cache_hit')`; low rate on frequently re-run steps indicates input-bundle drift |
| `v_slot_outcomes` | Per-`(state, step, slot)` aggregate of slot wins/failures for slot-order tuning |

`PgMetricsStore` queries always include `WHERE project_id = $1` so a single process only sees its own project's data.

### card_dependency_wait (observational)
| Column | Description |
|--------|-------------|
| project_id | Project id (FK → `board_project`) |
| card_id | Blocked card |
| blocker_card_id | Blocking card |
| source | guard source (`polling`, `agent`, `merge`) |
| first_seen_at_utc / last_seen_at_utc | Wait observation timestamps |
| resolved_at_utc | Set when blocker no longer unresolved |
| last_blocker_title / last_blocker_column | Latest blocker display data |


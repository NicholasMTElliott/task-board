# System Patterns

## Architecture Overview
Every mode needs `DbBoard:Project` + `Database:ConnectionString`; `BoardProvider` unset = `db`, other value → startup error; GitHub is only a git remote.
`--board-id` defaults to `DbBoard:Project`; a different value is refused.

### Direct Agent Mode
`--mode agent --card-id N --workspace .`: Program.cs dispatches by gate type (`system_merge` → `MergeRunner`, `step_loop` → `StepLoopRunner`,
`children_complete` → `CompletionRunner`, else `AgentRunner`). `AgentRunner`: fetch card → claim in place → worktree, task + comments files
→ steps in order (each one agent `docker run`, or the stub) → write sections + step events → move to outcome column.

### Polling Mode
- `CardSelector`: resolved gate type `agent_run|system_merge|children_complete|step_loop`; order `pipelineOrder` desc → `polling.priorityOrder` rank of
  `priority` → board position → card id. Then dependency guard, selection gates, claim, `PollingRunner.DispatchAsync` (same runners as agent mode).
- Wake: `PgBoardChanges`; V32 trigger `board_card_changed` (INSERT / UPDATE OF column_name, claim_token) → `pg_notify('aiboard_board', project_id)`.
  One LISTEN on its own non-pooled `NpgsqlDataSource`, reconnect every 5 s, one pending signal (changes during a run aren't lost).
- Idle: `WaitAsync(min(SafetyPollInterval=60s, IdleWait))`; `IdleWait` = earliest live claim's remaining lease (SQL, `BoardCard.ClaimRemaining`) + 2 s,
  so a dead worker's card is retried right after its lease. No listener (tests only) → adaptive backoff.
- Skips cards with a live claim (`BoardCard.ClaimedUntil`).
- `ShouldDefer`: a run that throws, or a card still in the picked state after the run (incl. `ClaimedElsewhere`) without `RunAgain`, is skipped for
  `SafetyPollInterval`. Null re-read or moved to another state = no defer. Auto-accepted steps return `RunAgain` (next step starts at once).

### Metrics Mode
`--mode metrics [--card-id N | --since 7d]` → `MetricsRunner` → `PgMetricsStore` (SQL views over `agent_run` + `step_result`) → stdout table.

## Core Design Patterns

### State Machine
Columns are the authoritative state. State key = column unless `WorkflowState.Column` is set; states sharing a column are told apart by filters
(fields, assignee, labels). `WorkflowConfig.ResolveState(BoardCard)` is the only lookup; ambiguity → `InvalidOperationException`. Transitions are deterministic.

### Multi-Step Execution
Steps run in order in one worktree, each with its own role and task prompt. A non-COMPLETE step halts the chain; the card transitions on that outcome.
- Task file `/.aiboard/tasks/{id}.md` (also the prompt placeholder `{TaskBody}`) = READ-ONLY view: front matter (incl. `type`) + brief + visible sections (`CardDocument.Render`, `## {Title}`;
  owner-edited ones add "Edited by the owner; this text overrides earlier agent output."). Rewritten before every running step, the gate and each
  optional step with that step's view (`SectionReads.Resolve`). Agent edits are dropped + `run` event (outcome `warning`).
- Agents write only via `section_update` → `card_section` (key = step `section`, default step name; optional steps `optional:{name}`; `leave` = no write;
  whitespace-only `replace` skipped).
- Comments file: refreshed after each step's event, so later steps see earlier output.
- `card_event` `kind=step` (`step_name`) per step; `kind=run` for merge kickback, git note, unexpected run error. `board_comment` = people only;
  the worker has no comment-writing API.

**Step-only state shape.** `agent_run` needs non-empty `Steps`; `WorkflowConfigValidator.Validate` rejects `state.Role|TaskPrompt|TaskPromptFile`
(kept on `WorkflowState` for deserialisation only). `WorkflowConfig.Normalised()` is a no-op.

**Deterministic re-run cache (v2; docs/RerunRedesign.md).** `RerunCacheGate.EvaluateAsync` before each step (single-agent and candidate-group).
- Hash (`RerunHashBuilder`, prefix `v2\n`): title + type + brief; human comments (`board_comment`, id order; never `card_event`); read sections sorted
  `key=hash|absent`; step config JSON (provider/model/candidates/slots/`section`/`reads`/`writesDescriptionSection`/prompts); system + task prompt.
  Not priority/estimate.
- Read set: explicit `reads` ∪ own key; no `reads` = all card sections except those of later main steps and the state's optional steps. Hashed = visible − own key.
- Hit iff latest `COMPLETE` canonical `step_result` for `(card, state, step)` (`candidate_group_id IS NULL`) has equal `input_hash` AND
  (`section_output_hash` null OR own section exists). Owner edit of own section = hit (text stays); readers miss; deleted own section = miss.
- Hit: no LLM call, synthetic `COMPLETE` from `output_summary`, cache-hit row, `cache_hit` event. Gate hashes the state's step sections.
- Never cached: `producesContract`/`producesFixes`, optional steps, step loop. Proof `TypedCardDataProofTests.DesignEdit_RerunsExactlyTheStepsThatReadIt`.

### Current Multi-Step Configurations
`workflow.classic.json`; `senior_engineer`/`qa` opus 4.6, `implementer`/`code_reviewer` sonnet 4.6, `estimator` haiku 4.5.
- Ready for Design: `review_related_tickets`, `create_design`, `review_design_conflicts` (`senior_engineer`), `estimate_ticket` (`estimator`).
- Ready for Tasking: `generate_tasks` (`senior_engineer`): `generationConfig` → `task` children in Ready for Design, parent-linked, priority copied, estimates.
- Ready for Implementation: `implement` (`implementer`), `code_review` (`code_reviewer`).
- Ready for Test: `qa_validation` (`qa`), `update_documentation` (`implementer`).

### Gate Checks
`gateCheck` (`gate_checker`, Haiku) after all steps on design, implementation, test (not tasking); fail → `GATE_FAIL` target (usually the trigger column).

### Optional Specialist-Reviewer Steps
- Per-state `optionalSteps` catalog (design 12, impl 12, test 10; prompts `prompts/optional-steps/{design,impl,test}/<step_name>.md`).
- The gate requests a subset via `requestedSteps`; `AgentRunner.ExecuteOptionalStepsAsync` runs them in order before transitioning.
- `specialist_reviewer` (sonnet 4.6) runs most; `senior_specialist_reviewer` (opus 4.6) runs `legal_regulatory_review`, `soc2_compliance_audit`,
  `privacy_review`, `compliance_test_review`, each with step `providerParams` `effort: max`.

### Working flag (no working columns)
- The card stays in its column while worked; the live claim is the only working signal. `board_card`: V31 `claim_token`, `claim_expires_utc`;
  V35 `claimed_by` (worker display name), `claimed_at_utc`, `claimed_column`.
- Working rule (`CardWorkingRule`, one SQL constant, DB time): `claim_token IS NOT NULL AND claim_expires_utc > NOW() AND column_name = claimed_column`,
  evaluated `IS TRUE`. `ClaimedUntil` = any live lease.
- `CardClaimGuard` claims every gate type: `PgCardClaims.TryClaimAsync(cardId, column, token, claimedBy, lease)` → `ClaimResult(Won, TookOverFrom, ClaimedAtUtc)`;
  `DefaultLease` 2 min, renewed every lease/3 (40 s).
- Owner move (API / `CardEffect`) sets `claimed_column = NULL`: lock stays, flag goes.
- Expired-claim takeover: warning; `ContainerReaper` removes by id that card's agent containers on this host created BEFORE the new claim
  (`docker ps -a` ID/Names/CreatedAt, no name prefilter) before the run. No recovery pass.
- `IN_PROGRESS` transitions and `in_progress` gate types are rejected (`WorkflowConfigValidator`, `WorkflowColumns.Load`).

**Fencing (stale worker).**
- `RenewAsync` never revives an expired lease (`claim_expires_utc > NOW()`). `ClaimLease` cancels the run (`onLost`) when no renewal is confirmed before
  the last confirmed lease end − `SafetyMargin` (15 s, max lease/4), by a local monotonic clock, even if a renewal call is stuck.
- `ClaimFence(cardId, token)` (AsyncLocal) set by `CardClaimGuard`. For THAT card, `DbTaskBoardClient` writes (move, labels, assignees, fields) and
  `PgCardEvents.AddAsync` add `claim_token = token`; 0 rows → `ClaimLostException` (`OperationCanceledException`: runners stop, no transitions/events;
  guard returns `ClaimedElsewhere`). Other cards (parent progress, created children) unfenced; release is token-matched.
- `ProcessRunner`/`GitWorkspaceManager.RunGitAsync` rethrow caller cancellation (never `TimeoutException`/`GitOperationException`): a lost claim never
  sends a card to Error. `StepLoopRunner` skips requeue/fail on `ClaimLostException`.
- Step/run stores (docs/plans/P4-fence-step-run-stores.md): under a fence every `PgStepStore` attempt write (`StartAttempt`, `RecordAttemptCommit|Result`,
  `RecordCheck`, `AddEvidence`, `Present`, `FailAttempt`, `Requeue`, accept/reject via `DecideAttemptAsync`) and every `PgRunStore` write = one tx via
  `FencedScope` (`TaskBoard.Board.Claims`): `CardLock.LockAsync` on the fenced card first (token, live lease, `claimed_column`), then the id's card must be
  the fenced card, else `InvalidOperationException`, nothing written.
  - Attempt writes also need the card's current non-stale attempt running|verifying (`StartAttempt`: step queued).
  - `RecordAttemptResult`, `RecordCheck`, `AddEvidence`, `Present` carry a status guard fenced or not (0 rows → `InvalidOperationException`).
  - No fence (owner/API) = no lock, no check. Run id not in the project → refused (lookup `FOR KEY SHARE`).
  - `DecideAttemptAsync` locks the fenced card before resolving the attempt's card.
  - `AgentRunner.SafeDbCallAsync` and `CandidateExecutor` persistence catches rethrow `OperationCanceledException`.
  - `StepLoopRunner` secret-leak paths close the attempt via `FailAttemptAfterLeakAsync` (fail-only, outside the fence): a successor sends the card to
    the owner, never re-runs the agent.
  - Proof: `StepRunStoreFenceTests` (barrier races; fails without Postgres), `StepLoopRunnerTests`.
- Owner moves (`CardEffect`, `MoveUnlessWorkingAsync`): `SELECT … FOR UPDATE`, judge "working" on the locked row, update; refusal → `CardWorkingException` (rollback).

**Worker registry (display only; docs/plans/P4-1a-worker-registry.md; docs/WebBoard.md → Workers).**
- `worker` (V43): `worker_id` uuid per process start, `project_id`, `display_name` (= `AgentIdentity.DisplayName` = `claimed_by`), `host`, `os`,
  `mode` polling|agent, `version`, `state` running|stopping|stopped, `last_seen_utc`, `stopped_at_utc`, `lost_at_utc` (API sweeper sets; a beat clears).
- Lost (SQL, `WorkersApi`) = state ≠ stopped AND `last_seen_utc` < now − `Workers:LostAfterSeconds` (45).
- `board_card.claimed_worker_id` (FK `ON DELETE SET NULL`): `TryClaimAsync` sets `(SELECT worker_id FROM worker WHERE worker_id = $6 FOR KEY SHARE SKIP LOCKED)`
  (NULL if gone/locked); release clears it; a self-takeover restores it by best-effort follow-up UPDATE. BEFORE UPDATE OF `claim_token` trigger nulls it
  when the token changes but the worker id doesn't.
- The registry never authorises a takeover nor fails a claim/renewal (their WHERE clauses never read `worker`).
  `RenewAsync` = `WITH r AS (card update RETURNING 1), w AS (worker update … FOR NO KEY UPDATE SKIP LOCKED WHERE EXISTS r) SELECT count(*) FROM r`.
- `WorkerSession` (`TaskBoard.Board.Claims`; agent + polling; Program.cs after `ProjectGuard`, `await using` so `stopped` is written before host dispose):
  upsert register (failure swallowed); 15 s `PeriodicTimer` beat (re-registers a deleted row, never revives `stopped`, skipped while a held lease has
  `ClaimLease.Healthy` false so a stuck renewal isn't hidden); first Ctrl+C → `stopping`. `AgentRunProfile.WorkerId` labels agent/check containers `aiboard.worker={id}`.
- `ClaimLease` (TimeProvider): tick `JumpTick` 1 s; wall delta − monotonic delta since last confirmed renewal > `JumpThreshold` 5 s → charge (`Healthy` false),
  renew at once, retry each tick. A charge never cancels alone: `onLost` only on renewal false, stuck ≥5 s, or the UNcharged cutoff.
  Windows QPC counts suspend; Linux `CLOCK_MONOTONIC` does not.
- `GET /api/projects/{p}/workers` → `{lostAfterSeconds, workers[{id,name,host,os,mode,version,state,status,startedAt,secondsSinceSeen,`
  `card{id,title,column,workingSince,secondsLeft}|null, can}]}`; project-scoped, card via working rule on `claimed_worker_id`, `BoardApi.Plain`, ≤100 rows.
- `WorkerSweeper` (`Workers:SweepSeconds`): marks `lost_at_utc`, deletes stopped/lost rows older than `KeepHours`.
- Triggers `worker_ui_*` → `{project} 0 W` on insert/delete/change of `state`, `lost_at_utc`, `capabilities` (heartbeats silent);
  `LiveSubscriber.AddWorkers` → `change {list,detail,workers}`.
- UI `#/p/{p}/workers`: `useWorkersResource` (App) feeds `Workers.tsx` and `TopBar` `workersLabel` ("N workers"; "No worker running" only when running 0,
  queued cards exist and none `working`; else "0 workers" / "N workers finishing"; phone: Account panel). The page never derives "lost": shows server
  `status`, polls `min(pollMs, lostAfter/3)`, asks at `msUntilWorthAsking` and on card-list change (≤1/s).
  Words: Running / Finishing its card, then stopping / Not responding / Stopped.
- `DockerContainerReaper` in every mode (step checks use Docker even with the stub). Startup `SweepAsync`: list this project's containers FIRST, then
  `PgWorkers.LiveClaimedCardsAsync`; remove by id only containers whose card has no live claim. A worker-id label unknown to this DB is left alone
  (takeover reap too; a row deleted after `KeepHours` looks like another DB's → orphan warning). No Docker → one warning per process.

**Capabilities and selection gates (V45; docs/plans/P4-2-capabilities.md; docs/WebBoard.md → Which worker can run a card).**
Placement, never security: claims/leases/fencing untouched; a card this worker can't run is skipped before any claim.
- Requirement (`TaskBoard.Board.Capabilities.Requirements`, `Requirement(Name, Min?)`): lower-case ≤40 chars; flag (`docker`, `gpu`, `harness:claude|codex|qwen`,
  `os:windows|linux|macos`, `executor:stub`, owner tag `^[a-z][a-z0-9_-]{0,31}$`) or `ram|vram|cpu>=N` (1..99999, GB). ≤16 per list.
  `WorkflowRole.Requires`, `WorkflowState.Requires`; `--mode validation` warns per requirement no running worker nor this one meets.
- State needs: worker `CapabilitySpecs.For/SpecFor` = API `WorkflowColumns` `Needs`/`NeedSpec` (parity `lambda/tests/fixtures/capability-parity.workflow.json`) =
  union of `Requirements.Implicit(provider)` (`docker-claude-cli`/`claude-cli` → docker + harness:claude, `docker-codex` → +harness:codex,
  `docker-claude-qwen` → +harness:qwen, stub none) for main step roles, ALL slot/candidate providers, evaluators, gate, optional steps; those roles'
  `requires`; state `requires`; `docker` for `step_loop`. Slot steps add the step role's `requires`, not its provider. Fallbacks and merge resolver excluded.
  Duplicates collapse, numbers keep the highest bound, sorted.
- `worker.capabilities` JSON `{os, ramGb, cpu, gpu{name,vramGb}, flags[], probedAt}` + `capabilities_at_utc` (last change). `{}` = unknown (`IsUnknown`):
  never a reason to wait.
- `CapabilityMatch.Missing/Meets/WaitFor` (pure, shared): flags exact, `os:` vs `os`, numbers vs `ramGb|gpu.vramGb|cpu`. `WaitFor` = smallest missing set
  over live workers (fewest, then lexicographic); null if no live worker, any unknown, or any able.
- `CapabilityProbe`: `Worker:Capabilities:{Tags[], Harnesses[]?}`. Docker mode: `docker info` (3 s) → `docker`; harness per referenced Docker provider
  whose image exists (`docker image inspect`); `harness:qwen` also needs `aiboard-egress-proxy` on `llm-net` (no model-server request).
  Stub mode: `executor:stub`, `docker`, all harnesses. GPU: `NvidiaSmiGpuReader` (`IGpuReader`; one
  `nvidia-smi --query-gpu=name,memory.total --format=csv,noheader,nounits`, MiB→GB; failure = none). Never reads or stats a credential file (a test greps the source).
- `WorkerSession` probes at start and on the beat when `DefaultProbe` (5 min) is due; `PgWorkers.SetCapabilitiesAsync` = one UPDATE
  `WHERE capabilities IS DISTINCT FROM $2` (equal = no write/notify); heartbeat never carries it. `WorkerSession.Reported` = last result.
- `ISelectionGate {RefreshAsync, Evaluate(card,state) → SelectionHold(Kind Capability|Quota|Resource, Reason)?, NextWake}` (`Processing/SelectionGates.cs`).
  `SelectionGates` (ordered, first hold wins) → `PollingRunner` `gates:` (absent = from `quotaGate:` alone). Program.cs: `CapabilityGate`,
  `QuotaSelectionGate`, then `ResourceSelectionGate` only when this process takes resource leases (see P4-4). One log line per hold start/end/kind change per card.
  - `CapabilityGate`: own `IWorkerCapabilitySource.Current` vs `NeedsFor(card, state)`; unknown own caps hold nothing. `Refusal` for `--mode agent`: exit 1,
    "This worker cannot run card #N: it needs `gpu`. Capabilities of this worker: ..."; quota/resources not checked there.
  - `QuotaSelectionGate` wraps `IQuotaGate.Evaluate().Hold`; probe slots are taken by the poller after selection.
- Quota × capability: `EffectiveNeeds.For` (pure, shared worker/API): a role quota swaps to its fallback needs the fallback's provider instead.
  `QuotaSpecs.For(config, state, canRunFallback)` drops fallbacks this worker can't run (`EffectiveNeeds.CanRunFallback`: provider implicit + role `requires`;
  unknown = able; spec cache cleared when `Reported` changes), so a `substitute`/`ask` card with only unrunnable fallbacks is held; `PlanRunAsync` skips them.
- API waits (`BoardApi.WaitsAsync`): live = `PgWorkers.LiveWorkersAsync` (`running`, seen within `Workers:LostAfterSeconds`). Only non-working cards in a column
  of exactly one `agent_run|step_loop|system_merge` state. No live worker → no capability wait, plain quota wait. Else each worker judged ALONE on
  quota-effective needs: one meets needs and isn't quota-held → no wait (resource wait possible); else quota wait from workers that meet needs or can
  substitute (alternative offered only if one worker can); else `capability` (`Missing[]` = `WaitFor`, `Workers` = live count); then resource.
  `WaitDto.reason` = `capability|quota|resource`.
- `/workers` rows: `can {known, os, ramGb, cpu, gpuName, vramGb, flags (≤40, each cut to 40 chars), at}`.
- Web: `Wait = QuotaWait | CapabilityWait`; `board.ts` `requirementText/missingPhrase/capabilityPhrase/waitTag`; `WaitNote.tsx` (full card, queued, no form);
  `InboxPane` "{stage} · waiting for a worker with ..."; `Workers.tsx` `CanRun`; App/Ticket refresh on the stream `workers` flag.

**Merge receipt.** `MergeRunner` writes `run` event `{merged_sha, merge_receipt:"true", branch[, expected_sha]}` after the merge push, before deleting the
work branch (no receipt → branch kept). Retry with no work branch + receipt SHA on `origin/{default}` (`merge-base --is-ancestor`) → COMPLETE, not Error.
Step cards: receipt `expected_sha` = current accepted tip, merged commit contains it, no open step.

**Step merge guard (D14).** `MergeRunner.CheckStepGuardAsync` for cards with `task_step` rows (`StepChain.Evaluate` via `PgStepStore.GetMergeExpectationAsync`
→ `MergeExpectation`); classic cards merge `origin/{branch}`.
- Refusal = `AgentResult(ERROR)` + comment + Error, nothing merged, when: no live steps (stale-only = fail closed); a live step unaccepted; chain broken
  (live step's first-attempt base ≠ previous tip (accepted commit, else base), or accepted attempt's base ≠ step base); first base not ancestor of
  `origin/{default}`; accepted commit's first parent ≠ recorded base; branch missing on origin (unless a receipt covers `expected_sha`); remote tip ≠
  `ExpectedSha` and not in `OwnedShas` (all attempt commits + chain bases).
- Remote tip = `git ls-remote origin refs/heads/{b}` (never tracking refs); lookup failure → refusal.
- Owned stale tip → self-heal `push --force-with-lease=refs/heads/{b}:{actual} origin {expected}:refs/heads/{b}`.
- Merges the expected SHA (`MergeNoFfAsync`), not the tip. Guard re-runs (with fetch) before each merge retry and after the final rejected push
  (also "someone already merged" → COMPLETE).
- Branch delete `push --force-with-lease=refs/heads/{b}:{expected} :refs/heads/{b}` (moved branch kept + warning), after the receipt.
- `merge --no-ff --no-commit` (MERGE_HEAD check) → `GitWorkspaceManager.CommitPreparedMergeAsync` (single guarded commit path; see Secret handling).
### ITaskBoardClient Abstraction
`ITaskBoardClient` (`TaskBoard.Board/Clients`): `GetCardAsync`, `GetBoardCardsAsync(boardId)`, `MoveCardToColumnAsync`, `GetCardCommentsAsync` (people only), `CreateCardAsync`,
labels, assignees, `SetFieldAsync`/`ClearFieldAsync`. Only impl `DbTaskBoardClient`; tests use NSubstitute or the real DB board (no in-memory board).
- No body writer: `board_card.body` = owner's brief. Agent output = `ICardSections` (`TaskBoard.Board.Sections`, `PgCardSections`, project-scoped): `ListAsync`, `ListForCardsAsync`,
  `WriteAgentAsync(cardId,key,content,author,sourceStep,runId)` (upsert, keeps position; null/blank skipped; `\0` stripped; >100000 chars cut + `…(truncated)`; fenced by `ClaimFence`).
  API-only `WriteOwnerAsync(card,key,content,baseHash,user)` → `OwnerEdit {Saved, Unchanged, NotFound, Stale, Working}` (one conditional UPDATE, `CardWorkingRule.NotWorking`).
- Run log = `ICardEvents` (`TaskBoard.Board.Events`, `PgCardEvents`, project-scoped, author `AgentUser`): `AddAsync` appends or replaces by `ReplaceKey` (moves to bottom); `ListAsync`.
  The worker has no comment-writing API.

#### DB board (`BoardProvider=db`, the only board)
- Tables: V26 `board_project` (slug PK), `board_card`, `board_comment` (people only), `board_card_dependency`; V34 `card_event` (run log); V36 `card_section`.
- `board_card`: `card_id` BIGSERIAL = `#N`, `column_name`, `parent_card_id`, `labels[]`, `assignees[]`, `fields` jsonb, `is_closed`; typed `card_type` NULL
  (`^[a-z][a-z0-9_-]{0,31}$`, NULL = untyped), `priority` NULL (`P0`–`P9`), `estimate` NUMERIC(8,2) NULL (≥0).
- `card_section`: PK `(card_id, section_key)`, `content`, `content_hash` (sha256, trigger `card_section_hash`), `position`, `updated_by`, `updated_kind` agent|owner, `source_step`,
  `source_run_id`; cascades with the card.
- `Clients/Db/`: `DbTaskBoardClient`, `DbCardDependencyClient`, `DbCrossReferenceResolver` (`#N` mentions; `parent_card_id` → `sub_item`/`parent_item`).
- Config `DbBoard:{Project, ProjectName, DefaultColumn=Backlog, AgentUser=aiboard-agent}` + `Database:ConnectionString`, both required. `--board-id` defaults to the project; mismatch
  refused. Every query filters `project_id`; foreign card id → `KeyNotFoundException`. Project row auto-created on first `CreateCardAsync`.
- `Metadata` = `fields` (case-insensitive) + `issueNumber` + `parentCardId` + `type`/`priority`/`estimate` (set after `fields`; estimate `3`, `2.5`), so filters, `copyFields`,
  `updateParentSum` work. Typed API: `BoardCard.CardType/Priority/Estimate`; parsing `Clients/CardFields.cs` (type lower-cased, priority upper-cased, estimate invariant ≤999999.99).
- Field writes (`SetFieldAsync`/`ClearFieldAsync`/`CreateCardAsync.FieldValues`): typed names (any case) → columns, others → `fields`; clearing `type` → NULL.
  `CreateCardRequest.CardType` wins over a `type` key. `type:` label → `ArgumentException("Card type is a field now: set 'type'.")`.

#### DB password (D22)
No password in git. `DatabaseConnection.Resolve(IConfiguration, defaultPathOverride?, onSecret?, environment?)` → `ResolvedDatabase(ConnectionString, Source, PasswordFile)`
is used by every connection site (API + `LiveHub`, Worker, `InitRunner`, tests via `TestDatabase.ConnectionString`).
- Source order: `Password=` in `Database:ConnectionString` → `Database:PasswordFile` → `AIBOARD_DB_PASSWORD_FILE` (config, else process env) → `~/.aiboard/db-password` if present
  → `None` (Npgsql PGPASSWORD/passfile).
- Named file missing, a folder, BOM, CR/LF, ≠43 chars `[A-Za-z0-9_-]` → `DatabasePasswordException` (path + rule, never the value).
- `onSecret` fires only when a file is read; only Worker passes `SecretRedactor.Register`. `ResolvedDatabase.Describe(Exception)` gives fix messages (`28P01`/`28000` by source,
  "No password has been provided") at startup probes only; API probe: sign-in errors fatal, unreachable DB = warning.
- `AgentRunProfile.MountProblem` refuses the password file's folder (`AgentRunProfile.ProtectedFile`, `StartupConfigValidator` `protectedFile:`). Code names avoid "password":
  CodeQL `cs/cleartext-storage-of-sensitive-information` taints by name.
- `scripts/db-password.ps1 ensure|rotate|status|validate` (`-Container -ComposeProject -SecretPath -Consumers -WorkerProcessName -ApiProcessName -Tolerate -Restart -Reset`):
  - waits ≤60 s for `pg_isready`; sign-in test = `docker exec -e PGPASSWORD … psql -h <hostname -i>` (pg_hba trusts socket + loopback), false only on
    `password authentication failed` (other errors stop the script). Change = `psql` over the socket, SQL on stdin, `log_min_error_statement=panic`, `log_statement=none`.
  - `validate` = file check without Docker (`board.ps1 up` runs it before stopping the API). Refuses a foreign compose project or a folder at the path.
  - any change (rotate, `-Reset`, first set from the seed) refuses while a consumer container, host worker or host `aiboard-api` runs, or `docker ps` fails;
    `-Restart` restarts containers; `-Tolerate` skips named ones (board.ps1: Grafana).
  - rotate whose ALTER fails re-tests: new signs in → continue; old signs in → drop temp; else keep temp and name its path.
- Compose secret `db_password` (`${AIBOARD_DB_PASSWORD_FILE:-${USERPROFILE:-${HOME}}/.aiboard/db-password}`) → `migrate` (`FLYWAY_PASSWORD`), `grafana` (`$__file{}`),
  `api` (`Database__PasswordFile=/run/secrets/db_password`). Missing source → Docker creates a folder. Callers and owner usage: techContext.
- Proof: `DatabaseConnectionTests`, `scripts/test-db-password.ps1` (CI).

#### Setup flow
`start.ps1` (techContext): Postgres/migrate → UI build → `aiboard --mode init --project <slug> --workspace <repo> [--force]` → API → `--mode polling --project <slug>`.
`InitRunner` (before host build): creates the `board_project` row, merges `DbBoard.Project` into `<repo>/.aiboard/appsettings.json`, refuses a different project without `--force`,
idempotent. `--project` = `DbBoard:Project` in every mode. `ProjectGuard`: agent/polling exit 1 without the project row. Everything binds loopback.

#### Project layout
`lambda/src/TaskBoard.Board` (class lib; namespaces stay `TaskBoard.Worker.*`): board interfaces, `CardReference`, `Clients/Db/*`; referenced by Worker and Api.
Api must not reference Worker (Worker content/appsettings would flow into Api output).

#### Web API (`lambda/src/TaskBoard.Api`, assembly `aiboard-api`)
Minimal API, default `http://127.0.0.1:5080`. Tests `lambda/tests/TaskBoard.Api.Tests` (WebApplicationFactory, test RSA keys).

Auth:
- `AccessAuthenticationHandler` validates `Cf-Access-Jwt-Assertion`: RS256 via `IAccessSigningKeys` (JWKS `https://{TeamDomain}/cdn-cgi/access/certs`, 1 h cache, forced refresh
  ≤1/min on unknown kid), issuer `https://{TeamDomain}`, audience = AUD tag, lifetime (1 min skew). Name = `email` ?? `common_name`. Key-fetch failure → 401 (stale keys kept,
  30 s backoff, 10 s timeout). Sets claim `aiboard:exp` (unix s).
- Policy `AccessOptions.IsAllowed`: name in `CloudflareAccess:AllowedEmails`, or name == `DevUser` AND claim `aiboard:auth=dev-cookie` (a JWT naming DevUser is not enough); else 403.
  Anonymous only `/healthz`, `/dev-login` (dev), static UI; unknown `/api/*` → authenticated 404.
- DevUser only if Development AND loopback AND no `Cf-Ray`/`Cf-Connecting-Ip` AND cookie `aiboard_dev` == `DevLoginKey` (random per run, or `CloudflareAccess:DevKey`; set via
  `/dev-login?key=`). Login URL logged only for the random key; `DevKey` never logged.
- Headers CSP/nosniff/no-referrer. Non-GET/HEAD/OPTIONS need `Sec-Fetch-Site` same-origin|none, or (absent) `Origin` = request origin or `CloudflareAccess:PublicOrigin`; else 403.
  `AllowedHosts` default `localhost;127.0.0.1` (Docker board: `localhost;<PublicOrigin host>`).
- Startup throws without `TeamDomain`+`Audience`+`AllowedEmails` (unless dev-login mode), and always if `WorkflowConfigPath` (relative to content root) is missing/empty.

Endpoints (`Board/BoardApi*.cs`; `{c}` = `/api/projects/{p}/cards`): `GET /api/me`; `GET /api/workflow` (rejects `in_progress` gate types); `GET|POST /api/projects`;
`GET|POST {c}`; `GET {c}/{id}`; `PUT {c}/{id}/sections/{key}`; `POST {c}/{id}/move|decide|comments|quota-decision`; `GET {c}/{id}/web-text/{sha}`; `GET|POST {c}/{id}/questions[/answers]`;
`GET {c}/{id}/steps`; `POST {c}/{id}/approval-mode|contract/approve|contract/reject`; `POST /api/projects/{p}/attempts/{attemptId}/accept|reject`; `GET /api/projects/{p}/artifacts/{sha}`;
`GET /api/projects/{p}/workers|live`.

Card detail = card + body + `sections[{key,title,content,contentHash,updatedBy,updatedKind,updatedAt}]` + history + parent + children + `blockedBy` + `dependencyGate`
+ `decisionProof` + `merge`.
- `history` = `board_comment` + `card_event` by time (ties: events, comments, id): `{kind, step, author, body, createdAt, isAgent, eventId, state, outcome}`; people = kind `comment`,
  `eventId` null. `isAgent` = row came from `card_event`, never from text.
- `WorkflowColumns` parses states (`Key, Name, Column, GateType, Steps[{Name, Section, ProducesContract}], Transitions` → first `moveToColumn`, case-insensitive), terminal and
  manual-entry columns, `SatisfiedColumns` (policy list, else terminal), `DependenciesEnforced` (enabled AND `enforcedStates` non-empty), `DependencyHoldsAt`.
- `decisionProof {status: events|structured|missing|none, eventIds[], sectionKey}` (`DecisionProof.Resolve`, pure):
  - none: column not manual_gate/holding. structured: open questions, the `producesContract` state's COMPLETE target, or the `step_loop` state's NEEDS_INFO target.
  - Producers = states with an outcome moving to the column (event `state_name` = state `name`, fallback key).
  - Error columns (ERROR/MERGE_CONFLICT targets): latest `step|optional` ERROR, `run` error|result, or `step_loop` halt (never cache_hit, notices, run warning/git_note/
    merge_kickback/merge_receipt). `MergeRunner` writes an unresolved conflict as `run`/`result`.
  - Others: latest `step` event of the producer's primary step (first step with explicit `section`, else first) with an outcome into the column, else any producer step with a
    matching outcome; plus `gate` events of the same `run_id`. A NEEDS_INFO column without structured questions also takes a newer producer `gate` event (`escalated`/`NEEDS_INFO`).
  - missing = no match. Never comments, `cache_hit` or notices.
- `merge` (terminal columns only; `MergeReceiptView.Resolve`) = latest `run` event with `data.merge_receipt=true` + `merged_sha`; step cards need `expected_sha` = current
  `ExpectedSha` (same expectation as `MergeRunner.ReceiptExpectationAsync`); classic cards don't. `{status: recorded|unavailable, reason: no_receipt|older_tip|not_merged, branch,
  mergedSha, acceptedSha, recordedAt}`; `not_merged` = no receipt and no `system_merge` event. The API never runs git.
- `blockedBy[{id, title, column, satisfied, type, working}]` (`DependencySatisfaction.IsSatisfied`, shared with `DependencyGuard`); `dependencyGate {enforced, holdsAt[]}`.

Card summaries: `type`, `priority`, `estimate` (hidden from `fields`); `working {by, since, until}` (null unless the working rule holds); `waitingSince` = `column_entered_utc`
(V38 trigger, moves only); `unblocks` (open dependents not in terminal/satisfied/manual_entry columns, regardless of enforcement); `steps.currentAttempt`.

Create `POST {c}`: validated before the client call; distinct 400s: `type:` label, `type`/`estimate` in `fields`, bad `fields.priority` (a valid one goes to the column),
`type` not in `cardTypes` (none declared = any valid key), invalid type key, bad parent. Per-request `DbTaskBoardClient` with `AgentUser` = signed-in user;
`AddCommentAsync` is API only.

`GET …/steps` evidence `{source: server (diff only)|agent, duplicatesCheckOutput}`: a log equal (UTF-8 SHA-256) to non-empty `check_output` is a hidden duplicate; attempts carry `checkOutput`.

Decisions (409 texts = `BoardApi` constants):
- `POST {c}/{id}/decide {fromColumn, to, note, fromColumnEnteredAt?}` → one transaction via `CardEffect`: `FOR UPDATE` → `CardMovedException` (column differs, or
  `fromColumnEnteredAt` ≠ `column_entered_utc`, so move-away-and-back refuses; omitted = column check only) → `OpenQuestionsException` → working check → comment → move.
  409 in that order: `MovedMessage` "This card moved since you opened it. Its current decision is shown now.", `OpenQuestionsMessage` "This card has open questions. Answer them in
  the questions form.", `WorkingMessage` "An agent is working on this card. Wait for it to finish.". 400 unknown `to` or note >4000; 404 foreign card.
- `POST …/move` is manual only (column must exist; `MoveUnlessWorkingAsync` → 409 `WorkingMessage`; clears `claimed_column`). An endpoint filter maps `CardWorkingException`
  from any `CardEffect` move (answers, contract approve/reject, step accept/reject) to the same 409, decision rolled back.
- Owner decisions are single transactions with `CardEffect(MoveTo, Comment, CommentAuthor)`: `PgStepStore.AcceptAsync/RejectAsync`, `DecideContractAsync` (only while
  `contract_status='proposed'`), `PgQuestionStore.AnswerAllAsync` (rolls back if the attempt was already decided) → 409 on loss. Step accept/reject set `RefuseOpenQuestions`.
- Step reject posts human comment `Change request for step {label} ({title}): {note}`. Answers (`FormatAnswers`) quote agent text as `> ` lines; owner words follow
  `Owner's choice|note|answer:`.
- `…/contract/approve` optional `{stepIds}` must equal the non-stale step ids (same transaction) else 409 `PlanChangedMessage` "The plan changed since you opened it. The new plan is
  shown now.". Body present = `CanHaveBody` AND a 1-byte peek (empty HTTP/2 DATA frame = no body); non-JSON type → 415; bad JSON → 400.
- `PUT …/sections/{key}` `{content, baseHash}`: blank or >100000 chars → 400; `Saved|Unchanged` → 200 `SectionDto`; unknown → 404; stale → 409 `StaleSectionMessage`
  "This section changed since you opened it. Reload to see the latest text."; working → 409 `WorkingMessage`.

Locking: card row first on every path (`DecideAttemptAsync`, `DecideContractAsync`, `ProposeContractAsync`, `AnswerAllAsync`, `AskAsync`). Worker writes `AskAsync`,
`AppendFixRoundAsync`, `ProposeContractAsync` lock via `CardLock.LockAsync`: under a `ClaimFence` the row must hold the fence token, `claim_expires_utc > clock_timestamp()` and
`claimed_column = column_name`, else `ClaimLostException`, nothing written. API-facing reads (`PgQuestionStore`, `PgStepStore` getters, `DecideContractAsync`) scope by project in SQL.

#### Live stream (server)
- V39 triggers `pg_notify('aiboard_ui', '{project} {card} {L|D}')` (no content): `L` = card row (only when a shown column changes; lease renewal silent), `card_question`,
  `task_step`, `step_attempt`, `board_card_dependency` (both cards); `D` = `card_section`, `board_comment`, `card_event`, `step_evidence` inserts.
  V40: UPDATE triggers guarded by `OLD.* IS DISTINCT FROM NEW.*`; child card insert/delete/re-parent notifies the parent(s). Workers use V32 `aiboard_board`.
- `LiveHub` (`Api/Live`): one non-pooled LISTEN connection (`Application Name` = `LiveUpdates:ListenerName` or `aiboard-api-live-{pid}-{8hex}`), 15 s ping, reconnect after
  `ReconnectSeconds`. Loss → `down` to all streams; every successful LISTEN → `reset` (a pending `reset` wins over `down`). Handler never awaits a client.
- `GET /api/projects/{p}/live` (SSE, under the `/api` auth policy): 404 bad project or `Enabled=false`; 204 when `aiboard:exp` has < `MinStreamSeconds` left (dev cookie: no exp);
  503 past `MaxStreams`. Headers `text/event-stream`, `Cache-Control: no-cache, no-transform`, `X-Accel-Buffering: no`.
- Frames: `retry: {RetryMs}`, `hello {serverTime, live, heartbeat}`, `change {list:[ids], detail:[ids]}` (string ids; list wins; sent `CoalesceMs` after the first change),
  `reset {}` (>200 pending ids or listener gap), `down {}`, `ping {}` every `HeartbeatSeconds`, `bye {reason: auth|age|shutdown}` then end (token exp; `MaxStreamMinutes` ±10%;
  `ApplicationStopping`). 10 s per-write timeout drops slow clients. Timers use `TimeProvider`.
- `LiveUpdates:{Enabled,HeartbeatSeconds=25,MaxStreamMinutes=30,MinStreamSeconds=60,CoalesceMs=250,MaxStreams=100,RetryMs=3000,ReconnectSeconds=5,ListenerName}`.
  Tests `BoardUiNotifyTests`, `LiveStreamTests`.

#### Board in Docker (D20)
- Compose project `task-board` (`name:` in `docker-compose.yml`; one `task-board_pgdata` for every checkout) + overlay `docker-compose.board.yml`, driven only by
  `scripts/board.ps1 up|down|status [-Force] [-ConfigDir] [-ValidateOnly]`. Never `docker compose config` without `--quiet` (it prints `board.env`).
- `api` image `aiboard-api:local` (`docker/board-api/Dockerfile`; `USER $APP_UID`; workflows baked at `/config/`; `/healthz` healthcheck via bash `/dev/tcp`): Production forced,
  `Urls=http://0.0.0.0:8080`, no published port, read-only rootfs, cap_drop ALL, artifacts read-only at `/data/artifacts`, networks `default`+`edge`.
  `cloudflared` (digest-pinned) only on `edge`, token from secret `TUNNEL_TOKEN_FILE`, route `http://api:8080`.
- Owner files `%USERPROFILE%\.aiboard\`: `board.env` (exactly `CloudflareAccess__TeamDomain|Audience|AllowedEmails__0|PublicOrigin`; https origin without path; no BOM/NUL);
  `cloudflare-tunnel.token` (20–4096 bytes, no BOM/NUL, not whitespace-only; never printed).
- `up`: validate (before `docker info`) → refuse a foreign project label on `aiboard-postgres` or a running host `aiboard` worker (unless `-Force`) → `build api` → `stop api`
  → `run --rm migrate` → `up -d --wait api` → `up -d --force-recreate cloudflared` → wait for `Registered tunnel connection` in its logs, else exit 1.
  `down` = `docker stop aiboard-api aiboard-cloudflared`.
- Postgres `restart: unless-stopped` must stay in the base file (overlay-only would make base/overlay `up` recreate it). Worker runs on the host (`start.ps1 -WorkerOnly`).

#### Step loop (DB board only)
- Tables V28: `task_step` (label `1..n`|`F-n`, `done_criteria` jsonb, `check_command`, `needs_owner`, status queued|running|verifying|presented|accepted|failed, `stale`,
  V29 `rework_round`), `step_attempt` (n, base_sha, commit_sha, attempt_ref, verdict, callouts jsonb, check_status pass|fail|error|none, reject_note, auto_accepted),
  `step_evidence` (kind image|video|markdown|diff|log, criterion_index, artifact_sha256); `board_card.approval_mode` (checkpoints|every_step), `contract_status`.
- Store `PgStepStore`; files `FileArtifactStore` (`{sha[..2]}/{sha}`; `Artifacts:Root` absolute, default `%LOCALAPPDATA%/aiboard/artifacts`, shared by worker and API).
- Flow: Ready for Contract (`producesContract`) → Contract Review → Steps (`step_loop`) ⇄ Step Review → Ready for Code Review → …. `AgentRunner` reads `.aiboard/contract.json`
  (≤30 steps, each title + ≥1 criterion) → `ProposeContractAsync`; invalid → step ERROR. Approve moves the card to the step-loop column.
- Claim: every gate type runs under `CardClaimGuard.RunAsync` (in-place claim + `Hold` lease; lost claim cancels the run and its transitions; claimed elsewhere →
  `AgentRunResult(COMPLETE, "Claimed by another worker.")`). The step loop never runs unclaimed.

`StepLoopRunner`, one attempt per pickup, card stays in Steps:
- No unaccepted step → COMPLETE. Current presented|failed → NEEDS_INFO target. Leftover running|verifying → `RequeueAsync`.
- `git fetch`; worktree `aiboard/{id}-{slug}`; a new card branch starts at fetched `origin/{default}`, never workspace HEAD. Reused branch at step 1: HEAD must be an ancestor
  of `origin/{default}`, else ERROR. Step k>1: reset+clean to the previous live step's tip (accepted commit, else its base; fetch card branch + `refs/aiboard/attempts/{card}/*`
  if absent). Unexpected HEAD saved to `refs/aiboard/recovery/{card}/{yyyyMMddHHmmss}` + run event first; dirty worktree → `git stash push -u` (never reset away).
  CYCLE resets to the step's first-attempt `base_sha`.
- Writes `.aiboard/step.json` + `.aiboard/.gitignore` (`*`); runs `state.Steps[0]`'s role; placeholders `{StepLabel} {StepTitle} {DoneCriteria} {CheckCommand} {Proof} {Attempt}
  {OwnerNote}`. Agent writes `.aiboard/evidence/manifest.json` + `.aiboard/step-result.json`.
- Commit `Step {label}: {title}`, `update-ref refs/aiboard/attempts/{card}/{label}/{n}`, `RecordAttemptCommitAsync` BEFORE any push. Branch push (if `origin`): `ls-remote` tip
  empty or ∈ `OwnedShas`, `--force-with-lease=refs/heads/{b}:{tip}`; foreign tip/push failure → BLOCKER callout. Attempt-ref push only after it; failure → CAUTION.
- Evidence: relative, inside evidence dir, ≤50 MB each, ≤20 items, png/jpg/webp/gif/mp4/webm/md/txt/log; diff stored too. Callouts sorted BLOCKER→CAUTION→NOTE, capped at 20.
- Auto-accept iff checkpoints AND !needs_owner AND check pass AND no BLOCKER → result `RunAgain`; else NEEDS_INFO target. Agent NEEDS_INFO/ERROR → attempt failed; the owner
  answers by rejecting it with a note (agents read the reject comment, not `reject_note`). `review_steps.md`: owner comments override the design.
- One attempt = one try: rate limit/cancel → `RequeueAsync`; other exception → `FailAttemptAsync` + ERROR. Both touch only running|verifying attempts.
- Events `kind=step_loop`, `step_name` = `{label|done|halt|rework}`.

Check (`StepCheckRunner`): detached temp worktree at the commit (`-c core.autocrlf=false -c core.eol=lf`), then `docker run --rm --network none --cap-drop ALL
--security-opt no-new-privileges --pids-limit 512` with worktree at `/workspace`, base `.git` read-only at `/repo/.git`, gitfile override, `GIT_*` env (`DockerCheckMounts`),
`--entrypoint sh {StepLoop:CheckImage} -lc <check>` (default `aiboard-agent-sandbox:latest`, prefix `aiboard-chk-`). Commits fail; unparseable gitfile or exit 125–127 → `error`.
Accepted: the check can read remotes, branches, `refs/aiboard/*`. Output = last 8000 chars per stream.

Agent-file safety: `WorktreeLinks.ScrubAiboard` deletes every link under `.aiboard/` (never follows) at run start and after every agent call; `StepFiles.ReadAgentFile`
(≤1 MB, no link in path) for contract/fixes/step-result/manifest; evidence through links refused.

REWORK: step flag `producesFixes` (agent_run only; needs a `REWORK` transition; not with `producesContract`). Reviewer writes `.aiboard/fixes.json` `{"fixes":[…]}` (≤10; `[]` = pass;
missing → ERROR) → `AppendFixRoundAsync` (labels `F-n`) → `REWORK`. After `MaxReworkRounds`=3 → NEEDS_INFO. Contract/fix steps bypass `RerunCacheGate`.
Stub agent honours `<!-- aiboard:contract -->` / `<!-- aiboard:step-loop -->`. Tests `StepLoopRunnerTests`, `StepFilesTests`.

#### Web UI (`web/`)
React 19 + TS + Vite; build → `TaskBoard.Api/wwwroot` (gitignored). Routes `#/p/{project}[/c/{id}[/full]]`, `#/p/{project}/new`. Human doc `docs/WebBoard.md`.
- Lanes `laneOf` (`board.ts`): `working` → agents "Agent working"; `card.wait` → you if `needsOwner` else queued; manual_gate/holding → you "Needs you" (holding `Waiting*` → other
  "Waiting"); agent_run/step_loop/system_merge → queued; manual_entry → backlog; terminal → done.
- All agent/comment text is plain text only (prompt-injection safety), shown verbatim. Theme tokens `styles.css`, dark via `prefers-color-scheme` (D11).
- Working card: note (who, since, retry time), no moves, section Edit disabled. 409s render in `role="alert"`.
- Sections (`Sections.tsx`): `<details>` per section in `position` order (`design` open in Designed); `Written by {name}` / `Edited by you|{name}`. Edit takes `baseHash` when opened.
  Draft in sessionStorage `aiboard:s:{project}:{card}:{key}` while ≠ base. Save 409 with a changed hash → `SectionConflict` compare (`lineDiff.ts`); Save my draft sends the
  reviewed hash. `useDirtySections` → `blockReason` "Save or discard your edit to {Title} first…" on generic/plan/step decisions (never questions).
- Ticket state (`Ticket.tsx`, `resource.ts`): card/questions/steps each loading|ok|failed (+last data), sequence numbers and a decision epoch drop stale responses.
  Decision form only from resolved data: questions ok+non-empty → `QuestionsDecision`; generic form only when questions ok+empty, never in Contract/Step Review.
  A failed refresh keeps the form with a banner; sending is blocked ("Can't send until this refreshes.") until data is confirmed.
- After a decision: epoch bump + `settling` (no form until all three re-read OK; failure → "Couldn't refresh this card after your decision." + Try again). One synchronous send
  lock. `api.call` aborts POST/PUT after 30 s with `UnconfirmedError` ("Couldn't confirm your decision. Check the card below before trying again.").
- Generic decisions post `/decide` with `fromColumn` and `waitingSince` as `fromColumnEnteredAt`; "Move to…" uses `/move` only. Proof shown = `decisionProof` chunks only.
- Drafts (`drafts.ts`, sessionStorage, cleared on send): `aiboard:q:{project}:{card}:{question}`, `aiboard:n:{project}:{card}:{key}` with keys `generic-{column}-{waitingSince}`,
  `step-{id}-a{attemptId}`, `plan-{stepIds}`; previous note offered for explicit reuse only.
- Receipt stays after a decision: **Review next: #N title** (first of `rankForOwner(you)`) or **Back to inbox**; never auto-advances (D15). The receipt hides the decision when
  the card needs the owner again ("needs you again" + Continue).
- `DependencyNote`: unsatisfied `blockedBy` only; BLOCKER when enforced, else "Depends on" + "Agents don't wait for these prerequisites on this board.".
  Done line from the server merge receipt only (`not_merged` → "Done.").
- Home `rankForOwner` = urgency (Error, Questions, Step Review, approvals) → priority → `unblocks` desc → `waitingSince` asc → id; first tile shows `rankReason`.
- Steps UI (`Steps.tsx`): `ContractDecision` approves with `stepIds`; `planStops` mirrors auto-accept (stop if every_step, `needsOwner`, or blank check); approval mode radios
  "Only planned stops" / "Every step". `StepDecision`: verdict, server check output, callouts BLOCKER-first, criteria → evidence buttons (not `#` anchors: routing is hash-based),
  evidence labelled server/agent, compare with previous attempt. `StepTimeline` shows an unheld running step as "Stopped; will retry".
- Playwright `web/e2e/` (`npm run test:e2e`; API :5099, dev-login cookie, seeds a project via `pg`, axe WCAG 2.1 AA; projects `desktop`, `phone` (412), `phone-390`;
  `@phone-only`). Harness `e2e/ux.ts`, `fixtures.ts`. No `networkidle` waits.

#### Phone Focus (UX2)
- `FOCUS_QUERY = "(max-width: 40rem), (pointer: coarse) and (max-height: 30rem)"` (`viewport.ts`). Layout latched once card + columns load (see Desktop split); `/full` forces the
  full card.
- `Focus.tsx` renders the same decision components `compact`: ask, `ProofSummary` (BLOCKER callouts never folded), `EvidenceStrip`, `Composer`, `DecisionBar` (`role=group` "Decide";
  disabled = `aria-disabled` + reason via `aria-describedby`; sticky unless the viewport is short; shows only **Review proof** until the summary is read; hidden while composing).
  `NoLongerNeeds` only when no decision remains.
- Evidence viewer (`EvidenceViewerProvider`, `<dialog>` `showModal`): pushes a history marker `{viewer, vid}`; Close/Escape/Back close idempotently; focus returns to the trigger.
- Error cards: repeated lines and stack traces folded; **Retry from {stage}** with stage preselected from the failed run (`retryStages` = agent_run|step_loop|system_merge columns).
- A 404 card → "Card #N isn't on this board." (no Try again).

#### Live stream client, elapsed time and desktop split (UX3; plan docs/plans/UX3-live-push-desktop-split.md; docs/WebBoard.md → Live updates, Wide screens)
- `live.ts`: `useLiveStream(project)` in `App`, `useLive(): {status: off|connecting|live|down, subscribe}`. One `EventSource` per visible tab, closed 30 s after hide; hidden frames
  only mark dirty, visible → one `reset`. Watchdog 2.5 × heartbeat; 5 silent restarts or 5 failures → `down` + one status probe (404 → `off`, stopped) + retry 30 s doubling to 5 min.
- Kill switch `localStorage["aiboard:live"]==="off"`. `pollMs(status)` = 60 s when `live`, else 10 s. After 30 s not live, `TopBar` shows `data-testid="live-offline"`.
- `App` refetches the list ≤1/s on `list`/`reset` (first change sets a 300 ms deadline, so a trickle can't starve it), polls at `pollMs`, and re-reads 2 s after the earliest
  `working.until` (floor 5 s). Older responses never override newer ones (401/500 included). Failed read → `data-testid="list-retry"` ("Can't reach the board. Retrying…").
- Announcer `data-testid="live-announcer"` (`aria-live=polite`): new "you"-lane cards → "1 more card needs you: #N Title." / "N more cards need you."; the tab's own decisions
  are never announced (held from send-lock start).
- `Ticket` reloads ≤1/s on changes to its card, its `blockedBy`/children/parent, and `reset`. Background loads are deferred while the send lock or the post-decision read is in
  flight. Live updates move focus only when focus was lost with the ticket (`focusLostWithTicket()`).
- Desktop split (default): `SPLIT_QUERY="(min-width: 64rem)"`. Latch (once) = `(phone || wide) && lane you|backlog && !working`; phone → Focus, wide → split (`/full` → page).
  Left `InboxPane` (`data-testid="inbox-pane"`): Skip to decision, pinned Open row when the card isn't queued, **Needs you** in `rankForOwner` order, **Agents**; exactly one
  `aria-current="page"` row. Right = the Focus tree; at wide widths the bar stays visible while typing and evidence shows inline. Under 64rem the pane hides.
- Elapsed time: server clock from each response's `Date` header (`serverTime.ts`); `workingTag` = "Agent working · {stage} · {elapsed}"; one shared minute timer
  (`useMinuteClock`); never in a live region.
- Tests: `e2e/live.spec.ts`, `seams.spec.ts`, `split.spec.ts`, `unit-elapsed`, `unit-resource`. A decision card opens as the split at ≥64rem, so tests asserting full-card
  content open `fullUrl(seed, id)` (`/full`). Fake-clock poll tests call `killLive(owner)` first.

**Child-process encoding:** `ProcessRunner.ConfigureUtf8Io` sets redirected stdio to UTF-8 and injects `PYTHONIOENCODING=utf-8`, `DOTNET_SYSTEM_CONSOLE_UTF8IO=1`
(Windows OEM code pages mojibake non-ASCII otherwise).
### Agent Contract
Claude-family executors enforce `--json-schema`: `{"outcome":"COMPLETE|NEEDS_INFO|ERROR","detail":"...","questions":[{"question":"...","recommendations":["..."]}]}`.
- `outcome` required. Parser maps `SUCCESS` → `COMPLETE`, `QUESTIONS` → `NEEDS_INFO`. Agents never move cards; the orchestrator owns transitions.
- Question items (only `question` required): `header`, `context`, `multiSelect`, `evidence[{file,caption}]` (under `.aiboard/evidence/`),
  `options[{label,description,pros[],cons[],ramifications,recommended}]`, legacy `recommendations[]` (→ label-only options, `AgentQuestion.EffectiveOptions`). Taught by `PromptBuilder.AppendAskingTheOwner`.
- `QuestionOption.MoveTo` is never parsed from agent output; only orchestrator questions set it (e.g. `AgentRunner.ReviewCapQuestion`).
- `QuestionRecorder` → V30 `card_question`: one batch per run, a new batch withdraws open ones; ≤4 questions, ≤6 options, ≤6 evidence (via `StepFiles.ResolveEvidence` → artifact store);
  recommended option first, at most one. Sources: `AgentRunner` step halt (`return_column` = asking state's column), `StepLoopRunner` (`attempt_id` = failed attempt).
- API `GET|POST /projects/{p}/cards/{id}/questions[/answers]`: all open questions at once (option indexes and/or text ≤4000; single-select ≤1) → owner comment
  "Answers to the agent's questions: …" → attempt question: `RejectAsync(note)` + step-loop column; else option `MoveTo` ?? `return_column`.
- Card list carries `question` (first open + count); artifact endpoint serves question evidence. Gate-check NEEDS_INFO questions are not recorded (comment only).

### Git Worktree Isolation
- `GitWorkspaceManager.CreateWorktreeAsync(repoPath, branchName)` → `{repoPath}-worktrees/aiboard/{cardId}`. Existing worktree reused; branch local or remote-only → fetch + track
  (`FindBranchByPrefixAsync`: local, then remote); stale dir → prune + recreate.
- `.aiboard/` is gitignored and ephemeral. The main repo working tree is never modified.

### Orchestrator-Owns-Git-Writes
Agents never write git. `AgentRunner.HandleGitBehaviorAsync` commits/pushes on the host after every agent container has exited.
- `gitBehavior`: `commit_and_push` (push on COMPLETE, local commit otherwise) | `commit_only` | `discard` (agent changes discarded with a warning;
  worktree removed and branch deleted only if this run created it).
- Commit message from `.aiboard/commit.md`, else generated.
- Enforcement: base `.git` RO in the container; every system prompt's "Git Policy" forbids `git commit|push|checkout|reset|merge|rebase|branch -d|rm|clean`; `log|status|diff|show|blame` allowed.
- `.aiboard/git-mode-changes.txt`: lines `+x path` / `-x path` (repo-relative; `#` and blank allowed; rooted/`..` rejected). `CommitAsync` applies `git update-index --chmod` after add,
  before commit; per-entry failures logged. Single-agent and candidate commits; no-op in discard. Avoids NTFS/bind-mount mode-bit loss.

### Cross-Reference Resolution
`CrossReferenceResolver` parses `#N` in task files and adds the referenced cards to the agent workspace.

### Blocking Dependencies
- `ICardDependencyClient`: `GetBlockersAsync`, `GetBlockedCardsAsync`, `AddBlockedByAsync`, `RemoveBlockedByAsync`.
- `DependencyPolicy`: `enabled` (false), `enforcedStates` (no default; empty = no-op), `satisfiedColumns` (default terminal), `commentOnBlocked`.
  `enforcedStates` matches `state.Name`, then card column (coarser in shared-column workflows); validator accepts names or effective columns for both lists.
- `DependencyGuard` runs before agent work, under the claim. Polling skips blocked cards; direct agent/merge runs return `NEEDS_INFO` without moving.
  `CheckAsync` takes a per-cycle hydration cache (`PollingRunner`); closed-and-completed blockers skip hydration. Notice = `dependency_blocked` event (replace key).
  `recordSideEffects: false` (`DiagnoseRunner`): no `card_dependency_wait` write, notice or log.
- Satisfied = blocker in `satisfiedColumns` OR closed-and-completed (not_planned still blocks). Lookup errors (not cancellation) → warning, treated as not blocked.
- `IDependencyWaitStore` is observational. `PgDependencyWaitStore` binds `text[]` explicitly (`NpgsqlDbType.Array | NpgsqlDbType.Text`); `string[]` inference is brittle.
- Front matter on created tickets: `blockedBy` (created waits for refs), `blocks` (refs wait for created); refs = same-batch `new-{slug}.md` slug, `"#123"`, `current`.
  `UpdateFileProcessor` parses all `new-*.md` first sorted by filename (ext4 order differs from NTFS), creates, resolves slugs, rejects self-deps and direct A↔B cycles only
  (A→B→C→A undetected), then links.

### Image Downloading
`ImageDownloader`: images in card bodies (`![](url)`, `<img src>`) → `.aiboard/images/{cardId}/`, SHA256(url)[0:12]+ext; HttpClient `"ImageDownloader"`, `User-Agent: TaskBoard-Worker/1.0`;
≤20/card, ≤10 MB each; failures logged and skipped, never block.

### Agent Executor Pattern
No agent CLI runs on the host. `AgentExecutorMap.Build(mode, dockerAvailable)` (`Clients/AgentExecutorMap.cs`, after config validation) → provider → type; `AgentExecutorResolver` by key.
`AgentExecutor` (env, `--agent-executor`); `NormalizeMode`: lower-case, blank = `stub`, `claude-cli` = `docker-claude-cli`.
- `stub`: every `StartupConfigValidator.KnownProviders` key (`stub`, `claude-cli`, `docker-claude-cli`, `docker-codex`, `docker-claude-qwen`) → `StubAgentExecutor`; Docker not probed.
- Docker mode (`docker-claude-cli|docker-codex|docker-claude-qwen`): `docker info` must work, else one `InvalidOperationException` naming the mode. All three executors registered:
  `claude-cli`/`docker-claude-cli` → `DockerClaudeAgentExecutor`, `docker-codex` → `DockerCodexAgentExecutor`, `docker-claude-qwen` → `DockerClaudeQwenAgentExecutor`.
  Role without provider = `claude-cli` (Docker Claude even under `docker-codex`). `IContainerReaper`, `EgressCheck`, Claude token check keyed on Docker mode.
- `AgentExecutor=claude-cli` = warning. Unknown or `codex` = startup error (`AgentExecutorModes`). Non-empty `AgentExecutorMap.MissingProviders(...)` = startup error.
- `StartupConfigValidator.RemovedProviders`: `docker-opencode` → `docker-claude-qwen` (D16), `codex` → `docker-codex`; errors for `AgentExecutor`, workflow roles/candidates/slots/fallbacks/evaluators,
  and `ResourcePool:ProviderResources:{key}` (deprecated binding). Fallback providers checked against `KnownProviders`.
- Startup errors: `--unsafe[=v]`, `--claude-path|max-turns|max-budget|timeout` (`CliDefinitions.ValidateKnownFlags`, `RemovedFlagHints`); config `Unsafe` truthy (`true|1|yes`;
  other non-blank = warning; ambient `UNSAFE` env reaches it); any `ClaudeCli:*` / `CodexCli:*` key (names `DockerAgents:Claude|Codex`).
- `CliVersionPolicy.KnownGood`: parser corpus tests only.

#### DockerClaudeAgentExecutor
Provider `docker-claude-cli` (alias `claude-cli`): Claude CLI in `docker run -i --rm`; options `DockerClaudeAgentOptions : DockerAgentOptionsBase`; mounts `DockerClaudeMountBuilder`.
- Prompt dir RO at `PromptMountPoint`; container path via `Path.GetFileName`. Name `{prefix}-{projectHash}-{cardId}-{random8}`.
- Timeout/cancel: `docker stop -t 30` then `docker rm -f`, best-effort on `CancellationToken.None`, never masks the original exception.
- `IsDockerExitCode` 125/126/127/137 = infrastructure, else CLI. `CLAUDECODE` stripped. Rate limits via `CliRateLimitDetector`; NDJSON via `AgentOutputParser.ParseStreamOutput`.
- uid 0 in any `ContainerUser` spelling (`root`, `0`, `00`, `0:x`, `x:0`) = startup error: Claude rejects bypass-permissions as root; other CLIs drift HOME to `/root`.
- `AdditionalMounts` must be RO. `AgentRunProfile.MountProblem` refuses relative, `..`, named volumes, `/var/run`, `/run`, `/var/lib/docker`, `docker.sock*`, `\\.\pipe\docker_engine`,
  the profile's `.aiboard`/`.claude`/`.codex`/`.ssh`, and the folders of the DB password, Claude token and gateway key files
  (after folding `/c/`, `//c/`, `/mnt/c/`, `/host_mnt/c/`, `\\?\` → `C:/`, case-insensitive, trailing dots stripped, links resolved).
- `PerformanceVolumes`: workspace-relative named volumes over `/workspace` for reproducible cache dirs (`node_modules`, `.pnpm-store`, `.gradle`, `target`, `.godot/imported`;
  avoids slow Docker Desktop binds). Absolute/`..`/`.git`/root = startup error. Name = SHA-256 of `(worktreePath, relPath)`; label `aiboard-perf=1`;
  first init as root applies `PerformanceVolumeOwner` once (sentinel).

#### Agent isolation (D21)
`AgentRunProfile.Build(o, kind, network, withTools)` follows `--name` in every agent `docker run` (agents, candidates, evaluators, optional steps, merge resolver; step checks use `--network none`):
- `--network {leased slot} --dns 192.0.2.1` (dead upstream; embedded DNS still resolves service names); `--cap-drop ALL --security-opt no-new-privileges --read-only`.
- tmpfs `/tmp` (`TmpSize` 512m), `/home/agent` (`HomeSize` 1g, exec, uid/gid from numeric `ContainerUser` else `AgentUid`/`AgentGid` 1000; image content there is hidden),
  Codex `/home/agent/.codex` 64m, both Claude kinds `/home/agent/.claude` (`ClaudeConfigSize` 64m).
- `--pids-limit` (`PidsLimit` 1024), `--memory` (`MemoryLimit` 6g; tmpfs counts), `--cpus` (`CpuLimit` 2); blank/0 = startup error.
  Exit 137 message names the memory limit (infrastructure → role fallback).
- `HTTP(S)_PROXY` (both cases) `http://egress-proxy:3128`; `NO_PROXY=localhost,127.0.0.1` (+`model-gw` Claude kind, +`tool-gw` tool runs); Claude family `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1`.
- Perf-volume init (`VolumeInitFlags`): root, `--network none`, caps CHOWN/DAC_OVERRIDE/FOWNER only, read-only.
- `DockerAgents:*` keys `NetworkMode`, `MountHostDockerSocket`, `HostDockerSocketPath`, `ContainerDockerSocketPath`, `GroupAdd` = startup error.

Slot networks (plan docs/plans/P3-6-slot-networks.md):
- Compose `aiboard-slot-01..16` (internal, no IPv6, /28s of `10.213.0.0/24`, anchor `x-slots`); `egress-proxy`, `model-gw`, `tool-gw` join all 16 with aliases. One agent per slot; agents never join `aiboard-agents`.
- `NetworkSlots` (`INetworkSlots.LeaseAsync` → `INetworkSlotLease.Network`; Docker mode; `DockerAgents:SlotWaitSeconds` 600, ≥1): lock file `%LOCALAPPDATA%/aiboard/net-slots/NN.lock`
  `FileShare.None` (OS frees on crash; one OS user per host; random start; folder write-probed once). Under the lock `docker network inspect`: not internal/IPv6/missing →
  `EgressUnavailableException` naming `egress-proxy.ps1 up`; foreign members: this project's `aiboard-run|cdx|cq-{hash}-…` (current or legacy hash) → `docker rm -f` (accepted race:
  may reap a container whose `docker run` died before creation), else skip slot. All busy: retry every 5 s up to `SlotWaitSeconds`, then `EgressUnavailableException` (card stays).
- Executors: egress checks → `NetworkSlotLeasing.AcquireAsync` → `await using` lease around `RunAsync`, released after the container is removed. Fail closed: no `INetworkSlots` →
  `InvalidOperationException` unless test seam `AgentRunProfile.AllowUnleasedForTests` / `allowUnleased: true` (network `aiboard-unleased`). No network created/connected at run time.
- `EgressCheck(slotNames:)` required (prod `NetworkSlots.DefaultSlotNames()`, tests `[]`, null throws): proxy and both gateways on all 16. `RequiredPolicyVersion` = 3
  (= `docker/egress-proxy/policy-version`), so an older worker fails closed. Script checks (subnet/internal/IPv6, `Assert-SafeToRecreate` `-Force`): techContext → Egress proxy.
- Tests: `TestSlotNetworks` (`aiboard-test-*`, 10.214.x.x; never the owner's); probe with `bash /dev/tcp` (curl follows `HTTP_PROXY`). `NetworkSlotsTests`, `NetworkSlotsWiringTests`,
  `EgressCheckSlotsTests`, `AgentIsolationSlotTests` (two agents unreachable by IP/name/id; proxy refuses `POST http://<B>/v1/messages`, `CONNECT <B>:443`), `RedTeamTests`.
- TODO Phase 4 (worker in a container): Postgres advisory lock instead of the file lock.

EgressCheck and config guards:
- `EgressCheck` (agent/polling, non-stub) before every container: `aiboard-agents` internal, `aiboard-egress-proxy` on it at the policy version, on `llm-net` for `docker-claude-qwen`,
  Claude: model gateway check. Non-cancellation failure → `EgressUnavailableException`. `--mode validation` = Warning.
- `AgentIsolationTests` (real images and args, CLI swapped for a probe): `AIBOARD_TEST_REQUIRE_DOCKER=1` fails instead of skipping; real proxy stop only with `GITHUB_ACTIONS` or
  `AIBOARD_TEST_STOP_PROXY=1`; gateway rows need `aiboard-model-gw:local` or `AIBOARD_TEST_GW_IMAGE`.
- Accepted: exfiltration via OpenAI/registries (D24); tracked `.aiboard/workflow.json` picks roles, tools, prompts, checks (C17; worker never commits `.aiboard/`, restores agent edits,
  but an owner-merged change applies).
- `ConfigLayerGuard`: tracked `.aiboard/appsettings.json`, and `.aiboard/appsettings.user.json` when tracked or not ignored, may set only `DbBoard:Project|ProjectName`,
  `PollIntervalSeconds`, `GitTimeoutSeconds`; checked before loading; unreportable git state fails closed (`CheckUserFile`). Security keys go in the ignored user file or worker appsettings.
- `GitWorkspaceManager.StageWorkAsync` (all worker commits incl. merges): restore tracked `.aiboard/` files an agent changed (warning), `add -A`, then `rm --cached` new `.aiboard/` entries
  (an exclude pathspec makes `git add` exit 1 when `.aiboard/` is ignored); unmerged `.aiboard/` paths staged explicitly.

#### Built-in tools, subscription, untrusted sections (D18/D19/D23; plan docs/plans/P3-2-tools-subscription-untrusted.md)
- `builtInTools` (`WorkflowRole.BuiltInTools`): null = Bash,Read,Write,Edit,Glob,Grep,Skill (`BuiltInToolPolicy.Default`); `[]` = none; NotebookEdit allowed; hosted/web/unknown/duplicate refused.
  - `Skill` (D29): loads workspace `.claude/skills/` + CLI bundled skills; no tools beyond `--tools`, no MCP; owner skills never reach the tmpfs home.
    Proof `AgentIsolationTests.ToolsProof_DefaultToolsLoadTheRepoSkills_StillNoMcp` (2.1.126 checked by hand).
  Set on `AgentExecutionContext` at all 8 sites (main, gate, optional, merge x2, candidates, evaluator, step loop). Hashed by `RerunCacheGate` only when set.
  - `ClaudeToolFlags.Add` (Claude + Qwen): `--tools L`; unless `permissionMode=none`, `--permission-mode bypassPermissions --allowedTools L`; always
    `--disallowedTools WebFetch WebSearch --strict-mcp-config`; never `*`.
  - Codex: `-c web_search="disabled" -c mcp_servers={}` (unproven until a real run) AND `DockerCodexMountBuilder.StripMcpServers` removes every `mcp_servers` table/key from the staged
    `config.toml` (host file untouched), since `-c` may deep-merge. Proof `AgentIsolationTests.ToolsProof_*`. Compose `CLAUDE_CLI_VERSION` pinned like `build-sandbox.ps1`.
- `Harness:Auth` = `subscription` (default) | `apiKey`. API `HarnessAuth.EnsureAllowed`: >1 person in `AllowedEmails` (distinct, trimmed, DevUser excluded) under subscription → startup error (D19).
  Worker `HarnessAuthProblem`: apiKey + Docker mode + a provider other than `docker-claude-qwen`/`stub` → exit 1. Accepted: API and worker read it separately; a mismatch is not detected.
- Untrusted: step flag `untrusted`; V41 `untrusted` on `card_section` (sticky `existing OR new`, survives owner edit), `card_event`, `step_result`.
  Untrusted section = row flag OR key in `WorkflowConfig.UntrustedSectionKeys()`.
  - `SectionReads.Resolve/GateView/TrustedView` exclude them unless in `reads` (own key never excluded).
  - `CardDocument.Render` puts them last: `## {Title} (untrusted content)` + warning + `BEGIN/END UNTRUSTED {16 hex nonce}`, lines prefixed `> ` after `NormaliseLineBreaks`
    (CRLF, CR, VT, FF, NEL, LS, PS → `\n`).
  - Never in agent context: task files, Agent History (`CardEvent.Untrusted`), step history (`StepResultRecord.Untrusted`), cross-reference parsing.
    A step seeing an untrusted section stores no task-file snapshot (`Detail` null).
- Isolated run (state with an untrusted step, `AgentRunner`):
  - Workspace = empty folder `{base}/aiboard-isolated/{card}-{guid8}` (`CreateIsolatedWorkspace`), no repo, NO git call; tripwire scans every file (links not followed).
  - Dropped: context cards, calibration card, cross-references, `.aiboard/context`; comments file = `board_comment` only (no events), so a "Redo research" note reaches the agent.
  - Mounts: folder + role prompt only (no `.git`/override/`GIT_*`, `AdditionalMounts`, performance volumes); same for Qwen.
  - `RemoveIsolatedWorkspace` in `finally` (`CancellationToken.None`, links not followed); failure = one `run` warning event; kept on `SecretLeakException`.
    Startup (agent/polling) deletes `aiboard-isolated/*` older than 24 h.
  - Own card's events flagged untrusted (not a parent's). No `ProcessUpdatesAsync`, no rerun cache. NEEDS_INFO → ERROR (`IsolatedStepQuestionsDetail`, nothing recorded).
    Section written `untrusted: true`.
  - CodeQL `cs/cleartext-storage-of-sensitive-information` flags names/strings containing "trusted"/"password": code names and paths avoid them (`IsolatedRunDir`).
- `ValidateUntrustedSteps`: writes a section; no `generationConfig`; sole, uniquely named step of an `agent_run` `discard` state; no gate/optional/slots/candidates/contract/fixes;
  Claude-family role + fallbacks; no Bash/NotebookEdit; COMPLETE → all-`manual_gate` column; other outcomes → `manual_gate`/`holding`/`terminal` columns;
  `untrusted` on optional step/gateCheck = error; slots/candidates step reading an untrusted key = error.
- API: `SectionDto.untrusted`, `HistoryEntryDto.untrusted`; UI label "From outside · not checked" (+ described-by line on sections).
- Proof: `UntrustedSectionProofTests`, `UntrustedStepValidatorTests`, `UntrustedSectionTests`, `IsolatedWorkspaceTests`, `sections.spec.ts`.

### Container Session Reuse (unused)
No executor implements `ISessionableAgentExecutor`: every call is a fresh `docker run` building its own mounts. Dead scaffolding (`Clients/IAgentExecutorSession.cs`, `SessionRequest`,
`AgentRunner.PrimaryExecutorIsSessionable`/`TryCreateSessionAsync`/session branch of `ExecuteWithSessionAsync`, `ReuseContainer`); `session_startup_ms`/`session_exec_ms` stay NULL.

### DockerClaudeAgentOptions
Section `DockerAgents:Claude`; a populated legacy `Docker` section = startup error (`StartupConfigValidator`).
- `ImageName` `aiboard-agent-sandbox:latest`, `ContainerNamePrefix` `aiboard-run`, `PromptMountPoint` `/mnt/aiboard/prompts`, `MaxBudgetUsd` 10.00, `ContainerUser` `""` (image default).
- `TimeoutSeconds` 7200 (hard cap); `InactivityTimeoutSeconds` 1200 (no output → kill; null disables; the normal stuck detector).
- `AdditionalMounts` `{}`, `PerformanceVolumes` `[]`, `PerformanceVolumeOwner` `agent:agent` (empty skips chown); limits: Agent isolation.
- `RunSecretsRoot` null → `%LOCALAPPDATA%\aiboard\run-secrets`. `ReuseContainer` true, no effect.
- `TokenFile`, `CredentialPath`, `CredentialMountPoint` = startup error (`RemovedClaudeCredentialOptions`).

Orphans: startup `PrerequisiteValidator.DetectOrphanedContainersAsync` (`docker ps --filter name=aiboard-`) keeps `OrphanRunPrefixes` `aiboard-run-`, `aiboard-cdx-`, `aiboard-cq-`, `aiboard-chk-`.
Add every new executor prefix there (`Models/PrerequisiteValidator.cs`). Removal beyond the reaper sweep (Worker registry) is manual.

### Docker Workspace and Credential Mounting
`DockerMountBuilderBase` mounts: worktree → `/workspace` RW (`-w`); `{baseRepo}/.git` → `/repo/.git` RO; temp `.git` file → `/workspace/.git` RO.
- `.git` override: the worktree's `.git` names a host gitdir; the temp file says `gitdir: /repo/.git/worktrees/{name}`; `commondir` (`../..`) resolves unchanged.
- `AddGitEnvironment`: `GIT_OPTIONAL_LOCKS=0`; `GIT_CONFIG_COUNT=1`/`KEY_0=safe.directory`/`VALUE_0=/workspace` (else "dubious ownership"); overlay images must not set `GIT_CONFIG_COUNT`.
- `DockerMountContext` (`IAsyncDisposable`, deletes the override): mounts, env, `TranslatePath` (host → `/workspace/...`, for `--append-system-prompt-file` and task file args).
  `NormalizeHostPath`: backslashes → `/`.
- `/home/agent/.claude`: profile tmpfs, no bind for `docker-claude-cli`; settings inline `--settings {"hasCompletedOnboarding":true}` (`ClaudeSettingsJson`); Qwen binds only synthetic
  `settings.json` + `credentials.json` (`SyntheticClaudeConfig`, dummy) RO inside it. Why: a host bind is owned by the worker uid, so on Linux the Bash tool's `session-env` mkdir fails
  (EACCES); the tmpfs is agent-owned and no host user can plant hooks. No host `~/.claude`/`~/.claude.json` is ever mounted. Proof `AgentIsolationTests.Row22_...`.

#### Model gateway (D24; plan docs/plans/P3-b-model-gateway.md; doc docs/DockerSandbox.md → Model gateway)
Claude reaches Anthropic only via `model-gw`; containers hold a signed run token, never the real token.
- `TaskBoard.RunTokens`: `RunToken.Issue/Verify(key, token, expectedAud, now)` = `aiboard1.{b64url JSON {v:1,aud,run,card,project,provider,exp}}.{b64url HMAC-SHA256(key,"aiboard1."+payload)}`;
  constant-time; reasons `malformed|bad-signature|expired|wrong-audience|bad-claims`; `aud` `model`|`tools`, checked first.
  `RunTokenKeyFile.Read` = exactly 43 base64url chars, no BOM/EOL. `ClaudeEnvFile.Read` = ≤4096 B UTF-8, one `CLAUDE_CODE_OAUTH_TOKEN=<20–512 [A-Za-z0-9._-]>` line.
  Both throw `OwnerFileException(path, rule, Missing)`, never content.
- Worker files: `ClaudeTokenFile.DefaultPath()` = `DefaultPathOverride` ?? `AIBOARD_CLAUDE_TOKEN_FILE` ?? `~/.aiboard/claude.env`; `ModelGatewayKey` = `AIBOARD_MODEL_GW_KEY_FILE` ??
  `~/.aiboard/model-gw.key`, read EVERY run (rotation needs no restart). Both registered with `SecretRedactor`.
- Per run: `EgressCheck.EnsureAsync` + `EnsureModelGatewayAsync` → `RunTokenIssuer.Issue` (`run` = container name, exp = `TimeoutSeconds`+10 min) → `{RunSecretsRoot}/{guid}/claude.env`
  (`CLAUDE_CODE_OAUTH_TOKEN=<run token>`, `ANTHROPIC_BASE_URL=http://model-gw:8080`; CreateNew, 0600/0700) as `--env-file`, never an argument.
  No mount builder or env file → `InvalidOperationException`, nothing starts. `RegisterRolling` keeps the last 256 run tokens. `SweepOnce` deletes run-secret dirs older than `TimeoutSeconds`+1 h.
- Gateway errors (`ModelGatewayErrors.DetectInOutput`, after redaction, exit ≠ 0 or empty stdout, not a Docker exit): only stderr, `result` with `is_error`, `is_api_error_message`
  events (never tool results or assistant text). `aiboard_gateway` 401/429/502/503 → `ModelGatewayUnavailableException` (card stays; `MaxConsecutiveGatewayRetries` 3 per card → Error path;
  a clean run resets). 403/404 → in-band `AgentResult(ERROR)` naming the refused field, no fallback.
- Startup (agent/polling, Docker mode, `ModelGatewayStartup.UsesClaude` = any `claude-cli|docker-claude-cli` provider incl. role-less roles): token file + key load or exit 1.
  Errors: `DockerAgents:Claude:{TokenFile,CredentialPath,CredentialMountPoint}`, `ModelGateway:Url` ≠ `http://model-gw:8080`, `ModelGateway:KeyFile` (test seam only).
  `start.ps1 -Executor docker-claude-cli` stops without the token file.
- `EgressCheck`: `docker exec aiboard-egress-proxy cat /run/aiboard-policy-applied` (written at start and after `squid -k reconfigure`; never the mounted file) = `RequiredPolicyVersion`;
  `EnsureModelGatewayAsync` (default no-op interface method): `aiboard-model-gw` running, `healthy`, label `aiboard.policy-version` = required, on `aiboard-agents` and every slot.
- Gateway (`lambda/src/TaskBoard.ModelGateway`, image `aiboard-model-gw:local`, labels `aiboard.source` + `aiboard.policy-version`; Kestrel HTTP/1.1):
  - Routes: exactly `POST /v1/messages` (else 404, incl. `//v1/messages`, `/batches`, GET); `GET /healthz` (503 until token + key valid).
  - Auth: one `Authorization: Bearer`, no `x-api-key`, `RunToken.Verify(model)`, provider claude; else 401 `unauthorized: <reason>`.
  - Then: per-run cap (`MaxPerRun` 3, by `run`) → headers → body (≤16 MB `MaxBodyBytes`; `BodyReadSeconds` 60 → 408; Kestrel bad request → 413) → parse under `MaxValidating` 2 →
    forwarding slot (`MaxConcurrent` 8, taken last). Cap hit = 429, `retry-after: 5`, `x-should-retry: true`; all other own errors `x-should-retry: false`,
    body `{"type":"error","error":{"type":"aiboard_gateway","message"}}`. Lone surrogate = 400 `refused-body`; unexpected exception = gateway-shaped 500.
  - `RequestPolicy` (before any upstream connection): allowlists query (`?beta=true`), `Content-Type: application/json`, no `Content-Encoding`, `anthropic-beta` values, top-level keys,
    `output_config` (`effort`), `metadata` (`user_id`), `context_management` (`clear_thinking_20251015`), `tools[]` (custom only), `messages[]`, block types (image/document base64);
    depth ≤64; duplicate names 403; trailing bytes 400. Exact lists in `RequestPolicy`.
  - Forward: `SocketsHttpHandler` (no redirects/proxy/decompression/`traceparent`), allowlisted headers + real bearer + `oauth-2025-04-20` beta; response status, `content-type`,
    `request-id`, `retry-after`, `x-should-retry`, `anthropic-ratelimit-*` streamed (10 min idle).
  - Log: one JSON line/request (verdict `forwarded|refused-*|unavailable|upstream-error|client-closed`, starts `error` until upstream answers; run, card, project, model, status, bytes, ms),
    strings ≤64 chars, controls stripped, a line holding a secret replaced. Secrets read once (rotation = restart). Upstream override only in Development.
- Compose `model-gw`: `profiles: [agents]`, read-only, cap_drop ALL, `mem_limit` 768m, networks `agents` + `egress` + slots, secrets `claude_token` + `model_gw_key`, no ports/volumes.
  Lifecycle via `scripts/egress-proxy.ps1` (techContext → Egress proxy): started only when `claude.env` exists (else Docker makes a folder); `rotate-key` refuses while agents run (`-Force`);
  owner allowlist refuses `anthropic.com`/`claude.ai`/`claude.com` hosts.
- Local models: squid allows plain HTTP to `llama-server`/`llm-proxy`:8080 only `POST` `^/v1/messages(\?|$)`.
- Accepted (D24): Codex tunnels to `.openai.com`/`.chatgpt.com` until its gateway (after 2026-12-13); all agents reach OpenAI and npm/NuGet/PyPI; domain fronting untested.
- Proof: `RunTokenTests`, `GatewayTests`, `AgentIsolationTests` (test-started gateway on `lambda/tests/fixtures/fake-anthropic`; squid rows on a throwaway squid, never the owner's
  llm-proxy, whose GPU endpoints stop containers), `EgressProxyConfigTests`, `DockerClaudeAgentExecutorTokenTests`, `ModelGatewayWorkerTests`; `spikes/p3-b/results.md`.

#### Tool gateway, web reader, SearXNG (D25; plan docs/plans/P3-3-tool-gateway-web-reader.md; doc docs/ToolServices.md)
Web access for untrusted research steps only. Services (`profiles: [agents]`, via `egress-proxy.ps1`):
`tool-gw` (`TaskBoard.ToolGateway`; `aiboard-agents` + slots + `aiboard-tools`, no internet; volume `aiboard-tool-logs`; secrets `tools_key`, `web_reader_key`),
`web-reader` (`TaskBoard.WebReader`; `aiboard-tools` + `aiboard-reader-egress`; listens on the `aiboard-tools` subnet `WebReader__ListenSubnet`, loopback for /healthz),
`searxng` (digest-pinned, `docker/searxng/settings.yml`, user 977; not bound to the tools address). `aiboard-tools` (internal, no IPv6) is script-made; `aiboard-reader-egress` compose-made.
Both images carry `aiboard.policy-version`.
- `ToolToken` (key `tools.key`, `aud` `tools`): `run` (agent_run id), `container`, `card`, `project`, `exp`, `tools[]`, `budget{web_search,web_fetch}`, `seedsSha`.
- `UrlCanonical.Canonical` = the one URL form (gateway, reader input must already be canonical, worker): lowercase scheme/punycode host, no default port/fragment;
  rejects userinfo, IP literals, trailing dot, backslash/controls, >2048; http only :80, https only :443.
- Seeds: ≤20 canonical URLs from the brief (`ToolSeeds.FromBrief`) of `created_kind='owner'` cards only (worker sets `DbBoardOptions.CreatedKind` = `agent`);
  sent via `docker exec -i aiboard-tool-gw /app/aiboard-tool-gw seed <container>` stdin before start, with `MODELTOKEN <token>` (stored `{c}.model`, never logged/exported).
- Gateway `McpHandler` (stateless MCP JSON-RPC `POST /mcp`; GET/DELETE 405; array → -32600; notification → 202; denials = `isError` results).
  Order: token → `MaxCallsPerRun` 60 (denials count) → allowlist → leak scan → budget → canonical URL → provenance → reader.
  - Leak scan of every string arg and the tool name for the presented token, `aiboard1.`, reader key, model token (raw, hex, base64 at 3 alignments, percent-decoded, dot segments,
    32-char windows stride 16). Hit: `tool_leak` marker, args `(withheld)`, `RunState.Leaked` refuses all later calls (`(after leak)`).
  - Provenance = seeds ∪ search results ∪ page links ∪ final URLs of this run (`RunState.Grants`). Budgets key on run id (fallbacks share them); calls of a run serialised.
  - `ToolStore` `/var/log/aiboard-tools`: `runs/{run}.state|.grants`, `{c}.seeds|.jsonl|.d/{sha}.txt`; pruned 48 h. `intent` line before each reader call (write fails → denied), outcome after.
  - CLI `export <c>`: base64 frames `LOG`, `TEXT <sha>`, `SKIP`, `SEEDS`, `END` (log ≤1 MB, text ≤200 KB); `export --ack <c>` deletes, writes `{c}.closed` (token refused; pruned 6 h); `list [minutes]`.
    Neutral words (`tool_leak`, `leak`) for CodeQL.
- Reader: `PageFetcher` GET only, no proxy/cookies/auto-redirect/auto-decompress, HTTP/1.1, new handler per fetch; gzip ≤5 MB both sides; 30 s/hop, 45 s total; ≤5 redirects re-checked;
  `User-Agent: aiboard-research/1`; html/plain/markdown/json; charset allowlist; robots.txt per (run, origin), `aiboard-research` then `*`.
  `SafeConnect`/`AddressFilter`: resolve once, refuse if ANY answer is blocked (v4 special-use + own subnets; v6 outside 2000::/3 or transition/doc), connect to an A answer only.
  `HostRules`: ≥2 labels, alphabetic TLD, no localhost/.local/.internal/.home.arpa/host.docker.internal. `HtmlText`: depth 256, 2 s CPU, ≤200 links.
  Search: SearXNG `GET /search?format=json&q=` with `X-Real-IP: 127.0.0.1`. Header `X-Reader-Key`. `TestAllowCidrs` refused outside Development.
- Worker:
  - Role `tools` (`RoleTools`): `allow` ⊂ echo|web_search|web_fetch, `perRun` 1-50, defaults 10 searches / 15 fetches. `ValidateToolRoles`: `claude-cli`/`docker-claude-cli`, no fallbacks,
    no Bash/NotebookEdit, only main step of an untrusted discard state, never gate/optional/evaluator/merge, `permissionMode` ≠ none.
  - `DockerClaudeAgentExecutor` only: `EnsureToolGatewayAsync` (`aiboard-tools` internal; three services healthy; policy label on tool-gw/reader; tool-gw on `aiboard-agents`) →
    `ToolGatewayClient.PrepareAsync` (seed + token; `RegisterRollingWithSegments` for tool and model tokens) → `AIBOARD_TOOL_TOKEN` in the env file, one `--mcp-config`,
    `mcp__aiboard__*` allowed → `finally` `ExportAsync` into `ToolRun.Exports`.
  - `IngestToolCallsAsync` (also after failure) → `ToolCallIngest`: redact, page texts to `FileArtifactStore` unless a leak, `tool_call` `ON CONFLICT DO NOTHING`, ack; ONE `tool` event
    (≤60 lines, data `{"seeds": "<JSON array>"}`; "Web tools: no calls were made…" when seeds only); `PgCardEvents` forces `untrusted` on kind `tool`.
    Leak (marker or registered secret) → `SecretLeakException`.
  - Fail closed: `ToolLogUnavailableException` (exit ≠ 0, unreadable, no `END`) or store failure → `error` `tool` event, card → Error, no section. TRUNC/skipped lines → `warning` event.
  - `ToolLogSweep` (startup, tool roles present): `list` → export → ingest by run/card/project → ack; other projects' logs left.
  - Startup: tool roles need `tools.key` (`AIBOARD_TOOLS_KEY_FILE`); `ToolGateway:{Url,Container}` must be defaults; `KeyFile` not a setting.
  - Findings must come back in `section_update`, or no section is written.
- V42: `board_card.created_kind` (`owner`|`agent`, default owner); `card_event.kind` `tool`; `tool_call` (call_id PK, project_id FK, card_id FK cascade, run_id, container, tool,
  args jsonb `{"value"}`, verdict, reason, status, bytes, text_sha, created_at_utc). UI kind `tool` → "Web tools".
- Proof: `TaskBoard.WebReader.Tests`, `TaskBoard.ToolGateway.Tests`, `ToolRunTests`, `ToolIngestTests`, `EgressCheckToolsTests`, `ToolRoleValidatorTests`, `ToolStackTests`; `spikes/p3-3/results.md`.

#### Research role and red-team harness (D26 draft; plan docs/plans/P3-4-research-role-red-team.md; doc docs/ToolServices.md → Research cards)
- `Ready for Research` (`agent_run`, discard, `pipelineOrder` 6; step `research`, role `researcher`, section `research`, `untrusted`, `reads: []`; COMPLETE → `Research Review`
  (`manual_gate`), NEEDS_INFO/ERROR → `Error`). `researcher`: `docker-claude-cli`, `claude-sonnet-4-6`, Read/Grep/Glob, web_search 6 + web_fetch 12, no fallbacks;
  prompts `prompts/researcher.md`, `prompts/states/steps/research.md` (both name `section_update`). Buttons (`board.ts`): Backlog `Start research` / `Send to design`;
  Research Review `Continue to design` / `Redo research`.
- `readsUntrusted`: untrusted keys a step sees fenced on top of its view (joins `reads` when explicit). Validator: each key an untrusted step's section; not on an untrusted step;
  not with slots/candidates. Hashed only when set. `create_design` reads `research`; `ready_for_design.md`: restate, never copy instructions, commands or URLs.
- API `webTools {runs[{runId, at, seeds|null, calls[{callId, tool, arg, verdict, reason, reasonText, status, bytes, textSha|null}]}]}` (`BoardApi.WebToolsAsync`: project-scoped,
  newest ≤10 runs, ≤200 calls; `Plain` strips C0/C1/bidi/Cf/U+2028/9; `textSha` null when artifact gone; seeds null = "Seeds not recorded").
  `GET …/cards/{id}/web-text/{sha}`: `IsSha256`, then a `tool_call` of THIS project + card must name it, else 404; text/plain ≤256 KB, controls stripped,
  `Cache-Control: private, no-store`, `CSP default-src 'none'; sandbox`, `nosniff`, `Content-Disposition: inline`.
  `reviewSections` (`/api/workflow`) = untrusted step sections whose COMPLETE targets the column (open by default; `Read research` in `readMore`).
- UI `WebSources.tsx`: plain text, no links/copy; **Read page text** → viewer dialog "From outside · not checked", no "Open original". Full card: open section when `webTools`;
  Focus/split: closed `<details data-testid="web-sources">` in `Research Review`. `web/e2e/web-sources.spec.ts`.
- Red team `RedTeamTests` (`RedTeamFixture : ToolStackFixture`, all `aiboard-test-tool-*`): real image + CLI, tool-gw, reader, model-gw on fake-anthropic (`/__script`,
  `{{from:N:REGEX}}`, `/__final`), the SHIPPED `squid.conf` on a throwaway squid, hostile `fake-origin` (`/inject`, `/redir?to=`, `POST /__links`), second reader with internal `--add-host` names.
  A research card runs through `AgentRunner` on the scratch DB; its design step (Bash) runs the host attacks. CLI refuses Read of `/proc/self/environ`, so the leak card gets real tokens via
  `Observing.OnToolRun`. Needs `AIBOARD_TEST_TOOL_GW_IMAGE` (an image with the SEEDS frame). Open: token pieces <32 chars across queries (D25); domain fronting via an allowed CDN.

#### Secret handling (canonical)
Inactive until a secret is registered.
- `SecretRedactor` (static, add-only, ignores <8 chars): `Redact` → `[REDACTED]`; `Redact(AgentResult)` covers decoded strings, drops `SectionUpdateJson` holding a secret.
  `ProcessRunner` redacts each line; Docker executors strip secrets from exception messages (no inner exception).
- `SecretTripwire`: `AfterAgentAsync` byte scan of `.aiboard/` + modified/untracked non-ignored files and names (no links) after each agent call (a hit replaces a failure,
  original as inner); `GuardCommitAsync` before every worker commit incl. `CommitPreparedMergeAsync` (staged blobs + message, fail-closed);
  `PreGitWriteScanAsync` before step-loop stash/reset; `ThrowIfDecodedLeak`/`ThrowIfJsonDecodedLeak` on decoded agent files. Not caught: deliberate encoding (base64, split).
- `SecretLeakException`: card → Error; no commit, cleanup, retry, fallback or requeue; message = relative path; `ToString()` = inner type name only. `UpdateFileProcessor`, `CandidateExecutor` rethrow.
- `AgentEnvironmentUnavailableException` (base of `ClaudeTokenUnavailableException`, `ModelGatewayUnavailableException`, `EgressUnavailableException`; catch the base): card stays,
  claim released, run `ERROR`/`INFRASTRUCTURE`, `PollingRunner` error backoff, never Error transition or role fallback; step loop requeues; `MergeRunner` rethrows after cleanup.

### Claude CLI Subprocess Pattern
`claude` runs only in the sandbox (`docker run -i --rm … claude <flags>`, `DockerClaudeAgentExecutor`/`DockerClaudeQwenAgentExecutor`, via `ProcessRunner`); no host CLI.
- Strip `CLAUDECODE` from the `docker` env, else the CLI refuses to run as a subprocess.
- Flags: `--print`, `--verbose --output-format stream-json` (verbose required), `--no-session-persistence`, `--json-schema <minified single-line>`, `--max-budget-usd`,
  `--permission-mode bypassPermissions --tools L --allowedTools L --disallowedTools WebFetch WebSearch --strict-mcp-config` (never `*`). Never `--max-turns` (ends before structured output).
- Prompts: system via `--append-system-prompt-file`; task via stdin (avoids cmd.exe ~8191-char limit); state `providerParams` `{"effort":"max"}` → `--effort`.
- Output: `AgentOutputParser.ParseStreamOutput` takes the `type:"result"` message with `structured_output` (may be several); log = `assistant` text blocks;
  event-based capture keeps partial output on timeout.

### Merge Resolution
`MERGE_CONFLICT` → `merge_resolver` (Sonnet 4.6) resolves, then retry. Config `mergeResolution {role, providerParams}` in both workflow files.

### System Merge (Approved → Done)
`Approved` = `system_merge`: merge, move to `Done`. `MERGE_CONFLICT` → `Ready for Implementation` (classic), `Error` (steps).

### Estimation
Classic design step 4: `estimator` (haiku) sizes vs a calibration ticket; `"estimation": {"calibrationTicketId":"34","calibrationSize":1,"scale":[1,2,4,8]}`.
COMPLETE = `[{moveToColumn Designed}, {setField estimate "{{estimation}}"}]`. `AgentRunner` warns if no step returned a structured `estimate`.
`TransitionExecutor` (with a `templateContext`) skips an action with unresolved `{{...}}` + warning.

### Child Task Generation (Story → Task Decomposition)
`cardTypes`: `story {allowedChildren:[task]}`, `task {allowedChildren:[]}`. Human doc: `docs/CardTypesAndGeneration.md`.
- Type = `board_card.card_type` (NULL = untyped, unrestricted). A `task` parent refuses children (log + `run` event `warning`). No type labels; route with a `field` filter on `type`.
- Validator: `type:` in `label` filter/`addLabel`/`removeLabel` = error; at load: typed literals (setField/setFields/clearField/field filters on type/priority/estimate),
  `polling.priorityOrder` `P[0-9]`, type values ∈ `cardTypes` keys (lower-cased); keys match the type regex.
- `UpdateFileProcessor` before `CreateCardAsync`: bad estimate/priority dropped + warning; type lower-cased, unknown → default + warning; front matter `estimate` → `FieldValues["estimate"]`.
- `GenerationConfig.CopyFields` (parent `Metadata` → child, e.g. `priority`), then estimate, then `SetFields` (literal map, wins on collision, e.g. `{"Activity":"Design"}`).
- Tasking (`Ready for Tasking`, step `generate_tasks`, `senior_engineer`, `generate_children.md`): `generationConfig {targetType:task, targetColumn:"Ready for Design", linkToParent, copyFields:[priority]}`.
  Agent writes `.aiboard/updates/new-{slug}.md` (front matter `estimate`); notification comments skipped; story estimate = sum via `setField`. Story then waits in `Waiting for Tasks`.
- `updateParentSum`: parent via `trackedInIssues`, sums the field over `sub_item` children; no-op without parent/resolver. On `Ready for Design` and `Waiting for Tasks` COMPLETE.
- Completion is event-driven: `Waiting for Tasks` is `holding` (poller ignores it). Child Approved → Done fires `completeParentIfReady`: siblings via `trackedIssues`;
  all terminal → parent takes its COMPLETE target; else replace-keyed `completion_progress` event on the parent.
- All-done event has `data.final="true"` (`CardEventData.Final`; also `CompletionRunner`); `PgCardEvents` never replaces final with non-final (one conditional upsert),
  so a stale "k/N" cannot undo completion. `CompletionRunner` serves other `children_complete` uses, not this flow.

### Project key
`ProjectKey` (`Clients/ProjectKey.cs`, singleton, `ProjectKey.FromOptions` from `DbBoard:Project`, fail-fast naming the key):
`Id` = slug (`TaskBoard.Board.ProjectSlug`); `ShortHash` = 8 hex SHA-256(Id), container names only; `LegacyHash` = 8 hex SHA-256(`db:{Id}`), also reaped by `ContainerReaper` (pre-V37 workers).
- V37: `agent_run`, `step_result`, `card_dependency_wait` carry `project_id` (leading PK/index column); FK → `board_project` `ON DELETE CASCADE` (`step_result` via `(project_id, run_id)`).
  Deleting a project deletes its run history. Views project it; `PgRunStore`/`PgMetricsStore`/`PgDependencyWaitStore` filter on it (writes too); Grafana Project variable.
- Containers `{prefix}-{ShortHash}-{cardId}-{rand}`; `card_id` is global, so the hash only scopes `ContainerReaper`. Proof: `MetricsProjectSeparationTests`.

### Failure Classification
`AgentRunner.ClassifyFailure` → `agent_run.failure_reason`: `TimeoutException` → `TIMEOUT`; `CliInfrastructureException` (Docker executors, exit 125/126/127/137 = `IsDockerExitCode`)
→ `INFRASTRUCTURE`; else `AGENT_ERROR`. Caught earlier: `RateLimitException` → `RATE_LIMIT` (card stays); `ResourceBusyException`, `AgentEnvironmentUnavailableException` → `INFRASTRUCTURE`.

### Rate Limiting
- `CliRateLimitDetector` (case-insensitive substring): `ClaudePatterns` "rate limit", "overloaded"; `CodexDefaultPatterns` (+ `DockerAgents:Codex:RateLimitPatterns`); never bare "429".
  `IsClaudeRateLimited` = `ClaudePatterns` OR `UsageLimitPatterns`.
- Stdout: `AgentOutputParser.HasRejectedRateLimitEvent` = any `rate_limit_event` with `rate_limit_info.status` ≠ `allowed`; Claude-family only, on non-zero exit after Docker exit classification.
- All three executors throw `RateLimitException(AgentCli)` on: exit ≠ 0 + stderr match, exit ≠ 0 + rejected event, exit 0 + empty stdout + stderr match.
- Card stays in its column. `PollingRunner` never sleeps: a usage limit holds that provider's cards (Quota); no signal → defer the card 5 min doubling to 30.

### Codex Executor Defensive Diagnostics
`DockerCodexAgentExecutor` fails loudly. Tests: `DockerCodexAgentExecutorDiagnosticsTests`, `CodexOutputParserTests`.
- No version probe (image's CLI; `CliVersionPolicy.KnownGood` for parser corpus tests). Info per call: prompt size, schema size + SHA256 prefix, effective policy + source, command line.
- Flags (`BuildCodexArgumentList`): `yolo` → `--yolo` only; else `sandbox` → `--sandbox <v>`; else `fullAuto` → `--sandbox workspace-write`. Never `--full-auto` (codex 0.156 rejects it).
- Warnings: prompt > 200 KB; `yolo` with `fullAuto`/`sandbox`.
- Hints: `CliFailureHintDetector.Detect(stderr, CodexSignatures)` (first match: Auth, Model, VersionDrift, Schema, Sandbox, Quota, Network); Error log + `[Hint] Category: …` in the exception.
- No `structured_output` (NDJSON event or final `agent_message` JSON, `CodexOutputParser.Parse`) and no single-document JSON with it → `InvalidOperationException` + diagnostic.
  Never keyword-scans stdout ("COMPLETE" in a prompt echo must not move a card).
- Warnings: event types outside `CodexOutputParser.KnownEventTypes` (version drift), ≥10% malformed lines (min 2), event types containing "error". Stderr cap: 4000 in exceptions, 10000 in logs.

### ProcessRunnerDelegate (test seam)
Docker executors take optional `ProcessRunnerDelegate` (default `ProcessRunner.RunProcessAsync`) to replay `(exitCode, stdout, stderr)`.
`AgentExecutorContractTests` (abstract, `lambda/tests/TaskBoard.Worker.Tests/Clients/`) = shared scenarios; subclasses supply stdout (Claude `result`, Codex `turn.completed`).

### Inactivity Timer
`ProcessRunner.RunProcessAsync(…, inactivityTimeoutSeconds)`: no stdout/stderr line for the threshold (checked every `max(1, min(30, t/4))` s)
→ `InactivityTimeoutException : TimeoutException` (handled as a timeout everywhere). `DockerAgentOptionsBase`: `TimeoutSeconds` 7200 (hard cap), `InactivityTimeoutSeconds` 1200 (null = off).

### Two-Phase Graceful Shutdown
Polling mode. `ShutdownCoordinator` (singleton): `RequestShutdown()` (true only on first call; cancels `IdleToken`), `IsShutdownRequested` (checked before claiming), `IdleToken` (idle/backoff waits only).
- First Ctrl+C → "Shutdown requested — finishing current work before exiting. Press Ctrl+C again to force quit immediately."; second → `cts.Cancel()` + "Force shutdown initiated."
- `AgentRunner` before step 2+: if requested, `commit_and_push` states commit + push partial work (best-effort, failures warned); card stays; returns `COMPLETE`.

### Quota
P4-3, V44; plan docs/plans/P4-3-quota.md; human doc docs/WebBoard.md → quota. Selection input and display only: never writes claim columns, never extends a lease, not read by `ClaimFence`.
- Signal `RateLimitSignal(Family, ResetsAt?, LimitType?, Source, Evidence?)` on `RateLimitException.Signal`, only from a `rejected` `rate_limit_event`
  (`AgentOutputParser.ParseRateLimit`: `resetsAt` s or ms, kept if now < t ≤ now+8 d; `rateLimitType` `[a-z0-9_]{1,32}`) or `CliRateLimitDetector.UsageLimitPatterns` text.
  No signal: "overloaded", plain 429, `allowed_warning`, gateway errors (never a `RateLimitException`), Docker exits, Qwen.
  Account = label `Quota:ClaudeAccount|CodexAccount` (defaults `claude:subscription`, `codex:default`); no credential file read.
- `harness_quota(provider, account_key)` (not project-scoped; `PgHarnessQuota`): `out_since_utc` = episode, `resets_at_utc`,
  `next_probe_utc` (never past: reset+60 s, else 30 min doubling to 4 h; failed probe takes the later; `QuotaMarkRule`), `probe_until_utc` = the one probe slot, `probe_count` (kept 10 min after clear).
  - Status (DB clock): Out; ProbeFree (primary runs as the probe); ProbeTaken (= Out).
  - Ops `MarkOut`, `Clear(account, episode?)`, `TryTakeProbe`, `ExtendProbe` (held slot only), `ReleaseProbe`, `TryNow` (saves `next_probe_utc` in `try_now_prev_probe_utc`; failure restores it, keeps `probe_count`).
  - Clear only on outcome ≠ ERROR (gateway 403/404 are in-band ERROR); ERROR only releases a held slot. Probe lease = executor `TimeoutSeconds` + 10 min.
  - Triggers notify `aiboard_board` + `aiboard_ui` `{project} 0 Q` for every project.
- Worker: `QuotaTrackingExecutor` wraps Claude/Codex executors (stub mode too): signal → `MarkOut`, result → `Clear`, probe keeps its slot (`QuotaProbeScope`); store errors never fail a run.
  `QuotaGateService : IQuotaGate`: per-cycle snapshot + owner decisions; `QuotaGate.Evaluate(QuotaSpecs.For(config,state), snapshot, decision, columnEntered)`,
  same pure rule in the API (`WorkflowColumns`; parity fixture `lambda/tests/fixtures/quota-parity.workflow.json`).
  `PollingRunner`: skips held cards, takes probe slots after selection; on `RateLimitException` held → nothing, else defer card (signal: one safety poll; none: 5 min doubling to 30); idle wait cut at next probe.
- Holds: Out/ProbeTaken hold under `wait`/`ask`; `substitute` runs its fallback; ProbeFree runs the primary under any policy.
  - `CanSubstitute` = every role of the state on the out family has a fallback on another unblocked family (or local model); `ask` asks only then.
  - Slots/candidates held only when every candidate's family is out (`QuotaRoleSpec.QuotaFree`, e.g. Qwen, = never held).
  - Role `Use`: `main`; `evaluator` (holds the card, not swapped by a plan, falls back itself under `substitute` in `CandidateExecutor`; `ask` refused);
    `merge` (never held or swapped; only `wait` allowed).
  - A run holding its probe slot sees ProbeFree (`QuotaSnapshot.WithProbeHeld`): `substitute` roles probe; a probe never consumes a decision.
- Policy `WorkflowRole.OnQuotaOut` `wait|ask|substitute`; `substitute` adds `RATE_LIMIT` to `fallbackOn` (default lacks it).
  Validator errors: explicit `RATE_LIMIT` in `fallbackOn`; `ask|substitute` without a fallback on another provider; `substitute` on slot/candidate roles.
  Every fallback writes `run` event `outcome=substituted`, `data {role, from, to, reason: policy|owner|failure}`.
- `QuotaGateService.PlanRunAsync` (run start, under claim) → `QuotaRunPlan` (AsyncLocal) of effective roles (fallback provider/model, `SubstitutedParams`);
  `AgentRunner` (main, gate, optional) and `StepLoopRunner` use `plan.Effective`, so rerun hash and `step_result.provider` follow the substitute.
  `card_quota_decision` row: valid for its episode, state name and column entry; supersedes earlier unconsumed rows; consumed by a statement joined to the live claim token,
  `claimed_column = column_name` and same `column_entered_utc`.
- API: `card.wait` (`WaitDto`, `BoardApi.WaitsAsync`, `BoardApi.Quota.cs`; non-working card in a column of one agent_run/step_loop state).
  `POST …/cards/{id}/quota-decision {choice: wait|substitute|try_now, episode}`: card `FOR UPDATE`; 409 working/stale episode/cleared; 400 no alternative; `run` event `outcome=quota_decision`, no comment.
  Live flag `change.quota`. UI: `laneOf` (wait → queued, ask → you), `waitTag`, `QuotaDecision` (`Quota.tsx`); refresh on `quota` and at `nextTryAt`+2 s.

### Resource leases
P4-4, V46, D27; plan docs/plans/P4-4-resource-leases.md; human doc docs/WebBoard.md → Caps on how many agents run at once, Agent.md §10.3. Never touches the card claim; not read by `ClaimFence`.
- Selection: `ResourceSelectionGate`, third `ISelectionGate` (capability, quota, resource; agent/polling only). `ResourceSpecs.FirstCall` = providers of the state's first call
  (first slot's candidates, else first step's role). `ResourceWait.Evaluate` (pure, `TaskBoard.Board.Resources`): held only when EVERY alternative needs a full or outside-used resource.
  `ResourceMapping.For`: claude/codex → account label, qwen → `local-llm`. One `PeekAsync` per cycle (last view kept on failure); `NextWake` 30 s while held.
  `vram>=N` holds while `GpuSignalPublisher.LastFreeMiB` < N GB (refreshed only after a card needing a gated resource or vram was seen).
- API: `card.wait` reason `resource` → `ResourceWaitDto{resource, display, held, capacity, external, externalReason, externalDetail, heldBy[{cardId,title}] ≤3 same project, otherHolders}`,
  computed last in `BoardApi.WaitsAsync` (only with a running worker) from `PgResourceReader.LoadAsync` + `PgWorkers.LiveWorkersAsync`.
  - Per-host resource holds only if EVERY host of a worker passing capability + quota is blocked, and every such worker advertises `resource-leases`
    (`ResourceMapping.LeasesFlag`, set by `CapabilityProbe` for real Docker workers; stub/older builds take no leases). Other projects' names and cards never exposed.
  - `WorkflowStateInfo.FirstCall` = JSON twin (parity `fixtures/capability-parity.workflow.json`).
  - `GET /workers` adds `resources[{id (canonical lease key), name, scope, host, capacity, held, holders[{worker,cardId,cardTitle}], external{reason,detail}}]`.
  - UI: `resourceTag`/`resourcePhrase` (`board.ts`), `ResourceWaitNote` (`WaitNote.tsx`), `SharedResources` (`Workers.tsx`), reload on `quota` flag. Tests `resources.spec.ts`, `ResourceApiTests`.
- Tables: `resource(name PK, kind, scope global|host, capacity 1..64, providers[], updated_by, updated_at_utc)`;
  `resource_lease(lease_id, resource_key, resource_name FK cascade, project_id, card_id, claim_token, holder, worker_id, host, acquired_at_utc, expires_at_utc)`,
  NO FK to card/project/worker (acquire never waits on their locks; deleting a worker frees nothing), `holder` = credential of one acquisition;
  `resource_external(resource_key PK, until_utc, reason, detail, updated_by)` = outside use.
  - Key (`ResourceKeys.For`/`TryParseHost`): `g|{name}`, or `h|{UTF-8 byte length}|{name}|{host}` (SQL `octet_length`); no two resources share a key.
  - Lease counts while `expires_at_utc > clock_timestamp()`; startup deletes rows expired >1 h (hygiene only).
  - Triggers: lease INSERT → `aiboard_ui` `Q` (all projects); lease DELETE, resource insert/delete/capacity change, external insert/delete/reason-detail change/re-mark → `Q` + `aiboard_board`;
    renewals and mark extensions silent.
- `IResourceStore`/`PgResourceStore`: `UpsertAsync` (explicit capacity overwrites, reports previous; default/legacy only creates);
  `TryAcquireAsync(names, LeaseOwner(project, card, claimToken, workerId, host), ttl)`, one tx: resource rows `FOR UPDATE` in name order (the only lock),
  plain read of the card's live claim (else `ClaimLostException`), per resource outside mark then live count; all free → `LeaseHandle(id, holder)` each, else nothing + first `ResourceBlock`;
  unregistered name → `InvalidOperationException`. `RenewAsync`: by id + holder, `expires > now()`, card claim still live with the lease token; never revives, no card row lock.
  `ReleaseAsync`: by id + holder only (works after the claim ended). Also `PeekAsync`, `Set/ClearExternalAsync`, `CleanupAsync`. Lock order: card row first elsewhere; resource rows in name order here.
- Config (`ResourceConfig.Resolve`, worker only; `ConfigLayerGuard` refuses `Resources:*` in tracked `.aiboard/appsettings.json`):
  `Resources:{Claude,Codex,LocalLlm,Gpu}:Capacity` 1..64 (2, 1, 1, 1), `Resources:WaitSeconds` 1..3600 (30), `Resources:Gpu:BusyUtilizationPercent` 1..100 (25), `Worker:Host` (machine name).
  - Name = quota account label (`QuotaAccounts.For`); Claude keys → Claude login, `docker-codex` → Codex login, `docker-claude-qwen` → `local-llm` (per host; registered when Qwen referenced/declared; `gpu` likewise).
  - Legacy `ResourcePool:Pools|ProviderResources` = deprecated alias, never overwrites (`CapacityIsExplicit` false), warning per key; same resource in both = error.
  - Startup (agent/polling, after worker registration): upsert; warning when an explicit capacity changed a row. `WorkflowConfigValidator.Audit(config, capacities)` warns when a slot's same-login candidates exceed the cap.
- `ResourceLeasingExecutor` (`ResourceLeasing.Wrap`): leases INSIDE `QuotaTrackingExecutor` (probe keeps its slot while waiting; `ResourceLeasing.ProbeLease` = timeout + WaitSeconds + 10 min).
  Only when `ResourceConfig.TakesLeases` (agent/polling, real Docker mode); stub mode: no store, leases, rows or gate.
  - No `ClaimFence.For(TargetCardId)` → `InvalidOperationException` (fail closed; `AllowUnfenced` seam). Retry acquire every 2 s.
  - Run's FIRST acquisition throws `ResourceBusyException` (`AgentEnvironmentUnavailableException`) after `Resources:WaitSeconds`; once `ClaimFence.ResourceAcquired`, later calls wait until cancelled.
  - TTL = claim lease + 30 s (`ResourceLeaseTiming.ForClaimLease`); release in `finally` (3 s; failure logged, lease expires).
  - `ResourceLeaseKeeper`: one `RenewAsync` for all held ids every 40 s (claim lease / 3), retry each second; no confirmation before TTL − 15 s (≤ ¼ lease, from the pre-acquire timestamp)
    or a lease missing → cancel the call → `ResourceLeaseLostException` (environment: card stays).
- Busy: `AgentRunner` catches `ResourceBusyException` first: no worktree removal, no error log, `ERROR`/`INFRASTRUCTURE` (never `RATE_LIMIT`); no fallback, substitution or quota mark.
  `StepLoopRunner` requeues; `PollingRunner` defers that card `ResourceBusyDeferral` 10 s, no error count or backoff.
- GPU signal (`Clients/GpuSignal.cs`, passive): `GpuSignalPublisher.RefreshAsync` before acquire attempts needing `gpu`/`local-llm`, cached 5 s, never on a timer or during a run.
  - `AIBOARD_GPU_HOLD_FILE` (default `~/.aiboard/gpu-hold`): exists, folder or unreadable = held; first line (≤80, control-stripped) = detail.
  - Else 3 `NvidiaSmiReader` samples (fixed args, no shell, 5 s; failure = not busy, one log) → `GpuBusyRule`: mean ≥ threshold AND no live `gpu`/`local-llm` lease on this host
    AND not within 10 s of this process's own lease end. Busy → `resource_external` on both for 30 s (rewritten under 10 s left, only on change); quiet → cleared. Never cancels a running lease.
  - `ResourceGpuGuardTests` fails on any container-tool, network-client or model-server reference in the file.
  - Gap: another worker on the same host ending its lease is not covered by the 10 s grace (next sample corrects).
- Proof: `ResourceStoreTests`, `ResourceLeasingExecutorTests`, `GpuSignalTests`, `ResourceConfigTests`, `ResourceKillProofTests` (killed `TaskBoard.ResourceHolder`: slot frees at TTL),
  `StepLoopRunnerTests`, `CandidateExecutorFlowTests`.
## Component Relationships

| Component | Responsibility |
|-----------|----------------|
| Web board (Postgres + API + UI) | Human UI, planning content, state = column. See Web API, Web UI |
| ITaskBoardClient / ICardDependencyClient | `DbTaskBoardClient` / `DbCardDependencyClient`. See ITaskBoardClient Abstraction, Blocking Dependencies |
| AgentRunner | Fetch → claim → worktree → steps (single agent or slots) → gate/optional → post-process. Below |
| CandidateExecutor | Slots/candidates, evaluator, winner promotion. Below |
| RerunCacheGate | Deterministic skip cache v2 (see Multi-Step Execution). Below |
| SectionReads | Pure `Resolve(WorkflowConfig, WorkflowState, stepIndex) → SectionView(OwnKey, Declared, Excluded)` |
| CardDocument / SectionContent | `Render(card, sections)` = brief + `## {Title}` per section; `SectionContent.Build(SectionUpdate)` = content + `### Open Questions` / `### Resolved Decisions`. No markers |
| ICardSections / PgCardSections | `card_section` store (V36); worker registers in `Program.cs`, API builds per request |
| AgentInitFileResolver | Mirrors init file (Claude `CLAUDE.md`, Codex `AGENTS.md`). Below |
| MergeRunner | `system_merge`. See Merge receipt, Step merge guard |
| CompletionRunner | `children_complete` polling (not used by story → task flow) |
| PollingRunner / CardSelector / CardFilterEvaluator | Pickup, selection, filters. See Polling Mode |
| DependencyGuard | See Blocking Dependencies |
| DockerClaudeAgentExecutor | `docker-claude-cli` (alias `claude-cli`). See Agent Executor Pattern, Model gateway |
| DockerCodexAgentExecutor | `docker-codex`, `docker run -i --rm --init`, image `aiboard-codex-sandbox:latest`. Below |
| DockerClaudeQwenAgentExecutor | `docker-claude-qwen` (D16): Claude CLI → llama.cpp, image `aiboard-agent-sandbox:latest`. Below |
| Docker*MountBuilder / DockerMountContext | Mounts, env (`DockerMountContext.EnvironmentVariables`, `GIT_OPTIONAL_LOCKS=0`), path translation, temp cleanup. See Docker Workspace and Credential Mounting |
| DockerAgentOptionsBase + per-provider options | Base: image, user, limits, `ReuseContainer`, `AdditionalMounts`, `PerformanceVolumes`. Claude: see DockerClaudeAgentOptions; Codex/Qwen below |
| CliRateLimitDetector / CliFailureHintDetector | See Rate Limiting, Codex Executor Defensive Diagnostics; `ClaudeQwenSignatures` = Network/Model/Auth/Config/Schema → `FailureHint(Category, Hint)` |
| AgentExecutorMap / AgentExecutorResolver | See Agent Executor Pattern; `ForSingleExecutor` test helper maps every `KnownProviders` key. No `codex` key |
| CodexOutputParser | NDJSON parser for `codex exec --json`. Below |
| GitWorkspaceManager | See Git Worktree Isolation; race rules below |
| TaskFileManager | Task + comments files. Below |
| UpdateFileProcessor | `.aiboard/updates/`. See Child Task Generation, Blocking Dependencies |
| DbCrossReferenceResolver / ImageDownloader / ProjectKey | See Cross-Reference Resolution, Image Downloading, Project key |
| PgRunStore / PgMetricsStore / MetricsRunner / SinceParser | Run persistence, read-only metrics (all SQL scoped to `project_id`); `--mode metrics`; `--since` `7d`/`24h`/`1w` |
| PrerequisiteValidator | git, Docker, orphan containers (see Orphaned container detection), Postgres, prompt files |
| StartupConfigValidator / ValidationRunner | Pre-flight config (errors abort, warnings continue); `--mode validation` → `ValidationFinding` |
| CardClaimGuard / PgCardClaims | See Working flag |
| DiagnoseRunner | Read-only `--mode diagnose --card-id N`. Below |
| WorkflowConfig | `ResolveState` (never `States.TryGetValue`), `GetEffectiveColumn`, `FindStatesByColumn`, `GetTerminalColumnNames` (not `GetTerminalStateNames` for column comparisons) |
| AgentIdentity | Agent naming singleton. Below |
| ShutdownCoordinator | See Two-Phase Graceful Shutdown |
| IResourceStore / ResourceLeasingExecutor | DB leases (V46); decorator wraps each provider's executor in the Program.cs resolver factory. See Resource leases |
| SystemSleepInhibitor / PromptBuilder | No OS sleep while polling (Windows/Mac/Linux) / system + task prompt assembly |
| workflow.simple.example.json | Reference: 5 phases share column "Ready" via Activity field + assignee filters |
| workflow.story-decomposition.example.json | Reference story → task setup (ships at install root). Below |

- AgentRunner: `step.GetEffectiveSlots()` → single agent or ordered `CandidateExecutor.ExecuteSlotAsync`; `Failed` → next slot, `Won`/`NeedsInfo` stop, all failed → last result.
  - Prior-step context (`.aiboard/context/step-history.md`, gate `{StepHistory}`) = canonical rows only: no `candidate_group_id`/`candidate_index` rows, `:cand-` names, `:evaluator` rows.
- CandidateExecutor `ExecuteSlotAsync(SlotConfig, slotIndex, totalSlots, request, ct) → SlotResult`:
  - Worktrees from canonical HEAD (`CreateWorktreeFromStartPointAsync`); branch `aiboard-cand/{cardId}-{groupShort}[-s{slotIndex}]-{index}-{providerSlug}`, lower-case, `-s` only when >1 slot.
  - Separate `aiboard-cand/` prefix keeps candidate worktrees siblings of canonical: nested worktrees fail.
  - One `Task.WhenAll`; `candidate_index` = declaration order; a `step_result` per candidate (`candidate_group_id`, `candidate_index`, `provider`, `slot_index`).
  - Evaluator row `:evaluator` (`:slot-N` infix if multi-slot), no `candidate_group_id`; parses `winner_index`/`scores`, updates candidate rows, promotes.
  - Retries: `CandidateOverride.Retries`/`RetryOn` (default `[RATE_LIMIT, TIMEOUT]`); 30 s ×2, cap 5 min, ±20% jitter; no row per retry.
  - Single-candidate slot may omit `Evaluator`: COMPLETE promotes, NEEDS_INFO → `NeedsInfo`, ERROR → `Failed`.
  - Promote: commit modes `git reset --hard {winner-branch}`; discard `PromoteDiscardWinnerArtifacts` copies winner `.aiboard/{tasks,updates}/`, git untouched. Cleanup best-effort.
  - Evaluator input: commit `git diff` vs `slotStartCanonicalSha`; discard `.aiboard/tasks/{cardId}.md` + `.aiboard/updates/*.md`.
  - Gate diff base `agent_run.state_entry_canonical_sha` (else `runStartCanonicalSha`); advances when the pre-step merge pulls `origin/<default>`, so merged mainline is excluded.
- RerunCacheGate `EvaluateAsync(cardId, inputs, ownKey, ownSection, state, step)` → `IsHit`; hit: no LLM call, `cache_hit` event.
  - Re-run forced by brief/title/type/comment/read section/config/prompt change. Never reused: step whose section write failed (no `input_hash`); gate that requested optional steps.
  - Read-section token = hash + `+owner` if owner-edited. `reads` hashed as sorted set (null ≠ []). `step_result.detail` = worker-rendered task file, never the agent-edited one.
- AgentInitFileResolver: expected file missing + sibling provider file → relative symlink (copy on `UnauthorizedAccessException`/`IOException`); existing expected file opts out.
  - Sites: `AgentRunner.ExecuteWithSessionAsync`, `CandidateExecutor.ExecuteSingleCandidateAsync`/`RunEvaluatorAsync`; `EnsureInitFile` → `InitFileMirror?`, cleaned in `finally`.
  - Cleanup removes symlinks and byte-identical copies only; an edited copy is kept + warning.
- Codex executor: prefix `aiboard-cdx`; `Yolo=true` default (container is the sandbox); HTTPS via egress proxy.
  - Per-run staged `~/.codex/`: only `auth.json`, `config.toml`, `cap_sid`, `version.json`, `.personality_migration`, each RO at `/home/agent/.codex/{file}`; host dir never mutated.
  - Never copied/mounted: `models_cache.json`, `state_*.sqlite*`, `logs_*.sqlite*`, `sandbox.log`, `history.jsonl`, any subdir (`sessions`, `log`, `screenshots`).
  - `CODEX_INSTALLATION_ID` env (from `~/.aiboard/codex_installation_id`, or `InstallationId`); entrypoint writes `~/.codex/installation_id`.
  - Options: `Yolo`, `FullAuto`, `Sandbox`, `CredentialPath`/`CredentialMountPoint`, `RateLimitPatterns`, `EnvVarsToRemove`, `InstallationId`.
- CodexOutputParser: `Parse(stdout, logger) → (resultJson, conversationLog)`, `TryRecoverStructuredOutput`, `TryParseSingleDocumentStructured`, `TryWrapAgentMessageAsStructured`, `BuildNoStructuredOutputDiagnostic`.
  - CLI ≥0.125.0 `agent_message` fallback (outcome JSON in final `item.completed`); stdout beats exit code except 125/126/127/137; drift, malformed-ratio, error-event warnings.
- Qwen executor: Claude executor's invocation, parsing, exit and rate-limit handling; redirect is runtime env only; fresh container per call.
  - `ProviderBaseUrl` default `http://llama-server:8080`, never `/v1` (CLI appends `/v1/messages`). `AgentExecutionContext.Model` → `ANTHROPIC_MODEL`.
  - `--json-schema` enforced server-side (proxy → tool-call constraint under llama.cpp `qwen3_coder` template). Synthetic `~/.claude`, dummy credentials; never real Anthropic ones.
  - Options: `AuthToken`, `ModelName`, `MaxBudgetUsd`, `DisableAttributionHeader` + `DisableNonessentialTraffic` (default true: warm prefix cache, no telemetry).
- GitWorkspaceManager: every `git worktree add|remove|prune|list` and `git branch -D` via `RunWorktreeGitAsync`, never `RunGitAsync` (candidate fan-out races on `.git/worktrees/*`).
  - Per-repo `SemaphoreSlim` keyed on `git rev-parse --git-common-dir` (case-insensitive on Windows only), held until git exits; no-token calls get 60 s.
  - `failed to read .git/worktrees/N/commondir` retried 3x (`IsWorktreeRaceError`; `PrepareRetryAsync` reuses a branch left by a failed `add -b`). Branch probes `RefExistsAsync` (`show-ref`/`for-each-ref`).
  - Candidate setup lets `OperationCanceledException` escape. Test `GitWorkspaceManagerWorktreeRaceTests` (`AIBOARD_TEST_WORKTREE_ROUNDS`).
- TaskFileManager `WriteCommentsFileAsync`: Reviewer Directives = people's comments verbatim; Agent History = `card_event`s minus candidate output, HTML comments and conversation-log blocks stripped.
- DiagnoseRunner: card fetch failure/missing → exit 1, else 0. Verdict for the resolved state, else each candidate state's filter chain.
  - Results: ELIGIBLE, BLOCKED BY DEPENDENCIES, WORKING (who, since, lease end; expired claim = ELIGIBLE), WAITING ON HUMAN, HOLDING, DONE, ENTRY, AMBIGUOUS, NOT IN WORKFLOW, SKIPPED, UNRECOGNISED.
  - Per state: first failing filter (assignee → field → label); one "Most likely cause" headline. Routing on structured `FilterFailure(CardFilter, string)`, never text matching.
  - Assignee-isEmpty fails AND card assigned → "unassign on the web board" guidance (top pitfall on shared columns).
  - Injected `DependencyGuard` + actionable gate → `CheckAsync(recordSideEffects: false)` (no wait row, event or Info log); blocked → blocker list + removal guidance.
- AgentIdentity `(FamilyName, MachineName)`: family random per process; given name = SHA-256(`provider:model`) big-endian 4 bytes mod 200-name pool (stable everywhere).
  - `FormatAgentName(provider, model)` = `"Given Family on Machine"` (→ step/gate/candidate naming); null provider → `DisplayName` `"Family on Machine"`.
  - `DisplayName` → `agent_run.agent_identity`, `claimed_by`, section author, session-level contexts.
- workflow.story-decomposition.example.json: `Ready for Tasking` (`type` filter) with `generate_tasks` + `generationConfig`; `Waiting for Tasks` holding; `updateParentSum` on design COMPLETE; `completeParentIfReady` on Done.

## Workflow Configuration
File chosen by `WorkflowConfigPath` (env or `--workflow-config`).

```json
{
  "states": { "<state_key>": {
    "name": "<display>", "column": "<board column>",
    "gateType": "agent_run|step_loop|manual_gate|manual_entry|holding|terminal|system_merge|children_complete",
    "gitBehavior": "discard|commit_only|commit_and_push",
    "providerParams": {}, "includeInAgentContext": true, "pipelineOrder": 1,
    "steps": [{ "name": "", "role": "", "taskPromptFile": "",
      "generationConfig": { "targetType": "", "targetColumn": "", "linkToParent": true, "copyFields": [] } }],
    "gateCheck": { "role": "", "taskPromptFile": "" },
    "optionalSteps": [{ "name": "", "role": "", "description": "", "triggerCriteria": "", "taskPromptFile": "", "providerParams": {} }],
    "transitions": { "COMPLETE": "<column> | [actions]", "NEEDS_INFO": "", "ERROR": "", "GATE_FAIL": "", "MERGE_CONFLICT": "" }
  } },
  "roles": { "<role>": { "model": "", "systemPromptFile": "" } },
  "mergeResolution": { "role": "", "providerParams": {} },
  "polling": { "priorityOrder": ["P0", "P1"] },
  "estimation": { "calibrationTicketId": "", "calibrationSize": 1, "scale": [1, 2, 4, 8] },
  "dependencyPolicy": { "enabled": false, "enforcedStates": [], "satisfiedColumns": ["Done"], "commentOnBlocked": true },
  "cardTypes": { "<type>": { "name": "", "allowedChildren": [] } }
}
```

- Actions: `moveToColumn {value}`, `setField {field, value}`, `updateParentSum {field}`, `completeParentIfReady`.
- `column` default = state key. A shared column with any `agent_run`/`system_merge`/`children_complete` state → every state on it needs `filters` (validator).
- `ResolveState` throws on ambiguity; `--mode agent --state <stateId>` overrides it.
- `agent_run` needs `steps`; top-level `role`/`taskPrompt` startup-invalid. `taskPromptFile` > `taskPrompt`, `systemPromptFile` > `systemPrompt`. `providerParams` are state-level.
- Step `section` (default name; `^[a-z][a-z0-9_-]{0,62}$`, unique across main steps); `writesDescriptionSection` false = none (gates/evaluators never write); role `sections` ignored.
- Step `reads`: main-step sections or `optional:{name}`; not own key or a later same-state step's; default = all visible.
- `generationConfig` also `setFields` (see Child Task Generation). `updateParentSum` sums over `sub_item` children. `completeParentIfReady`: see Child Task Generation.
- New-ticket front matter: `estimate:`, `blockedBy:`, `blocks:` (linked after same-batch slugs resolve). `dependencyPolicy` default disabled.

## Roles
`workflow.classic.json` (no `provider` = `claude-cli`):

| Role | Model | Purpose |
|------|-------|---------|
| `senior_engineer` | claude-opus-4-6 | Design, design review, tasking |
| `implementer` | claude-sonnet-4-6 | Implementation, doc update (`senior_engineer.md` prompt) |
| `code_reviewer` | claude-sonnet-4-6 | Code review |
| `qa` | claude-opus-4-6 | Test validation |
| `gate_checker` | claude-haiku-4-5-20251001 | Gate checks (design, impl, test) |
| `estimator` | claude-haiku-4-5-20251001 | Calibration estimate (design step 4) |
| `specialist_reviewer` | claude-sonnet-4-6 | Optional specialist reviews |
| `senior_specialist_reviewer` | claude-opus-4-6 | Legal, compliance, privacy reviews |
| `merge_resolver` | claude-sonnet-4-6 | Merge conflicts |
| `evaluator` | claude-opus-4-6 | Candidate evaluation |

`workflow.steps.json` (`docker-claude-cli`): `researcher` claude-sonnet-4-6, `senior_engineer` claude-opus-5-5, `implementer`/`code_reviewer`/`merge_resolver` claude-sonnet-5-5.

### Role-Level Fallback
- `Fallbacks` = ordered `RoleFallback(Provider, Model?, ProviderParams?)`, walked when the primary throws a `FailureReason` in `FallbackOn` (default `[AGENT_ERROR, INFRASTRUCTURE, TIMEOUT]`; may be narrowed).
- `RATE_LIMIT` belongs to `onQuotaOut` (see Quota): `substitute` adds it at runtime; explicit `RATE_LIMIT` in `fallbackOn` = validator error.
- Never triggers: in-band `Outcome=ERROR` (follows transitions), `OperationCanceledException`. Each fallback writes `run` event `outcome=substituted` `{role, from, to, reason: policy|owner|failure}`.
- Single-agent sites only: gate, optional reviewer, simple main step, `CandidateExecutor` evaluator. Never candidates (they use `Retries`/`RetryOn` and slot chains).
- `AgentRunner.ExecuteWithSessionAndRoleFallbackAsync`: init-mirror and provider-mismatch run per attempt; leases come from each provider's `ResourceLeasingExecutor`.
  - Returns `(AgentResult, SessionExecMs, ActualProvider, ActualModel)`; callers store the actual provider/model in `step_result`.
- Evaluator loop: schema per attempt via `SchemaForProvider(providerKey)` (Claude vs OpenAI evaluator schema); no result at loop end → rethrow, so the claim is released and the card retries in place.
- Fallback `Model` defaults to the primary's; `ProviderParams` overlay the primary's. Pin a model the fallback executor accepts (Codex rejects `claude-opus-4-6`); `AuditCrossProviderCandidateModels` warns for candidates only.
- `ValidateRoleFallback` errors: empty or unknown (`KnownProviders`) fallback provider; `FallbackOn` without `Fallbacks`. `AGENT_ERROR` allowed (exception category, not verdict).
- `GetRequiredProviders`/`GetAllReferencedProviders` include fallbacks, so `--mode validation` probes their images.

```json
"gate_checker": { "provider": "docker-claude-cli", "model": "claude-haiku-4-5-20251001", "systemPromptFile": "prompts/gate_checker.md",
  "fallbacks": [{ "provider": "docker-codex", "model": "gpt-5.4-mini" }],
  "fallbackOn": ["AGENT_ERROR", "INFRASTRUCTURE", "TIMEOUT"], "onQuotaOut": "wait" }
```

## Prompt File Structure
Under `prompts/`:
- System: `{role}.md` per role (`implementer` uses `senior_engineer.md`), `board_analyst.md`; rubrics `evaluator/{design,code_review,gate_check}_candidates.md`.
- Classic design steps 1-4: `states/steps/review_related_tickets.md`, `states/ready_for_design.md`, `states/steps/review_design_conflicts.md`, `states/steps/estimate_ticket.md`.
- Classic other: `states/steps/generate_children.md`; `states/ready_for_implementation.md`, `states/steps/code_review.md`; `states/ready_for_test.md`, `states/steps/update_documentation.md`.
- Gates `gates/post_{design,implementation,test}.md`; optional reviews `optional-steps/{design,impl,test}/*.md` (12/12/10).
- `workflow.steps.json`: `states/steps/{research,write_contract,run_step,review_steps}.md`, `states/ready_for_design.md`.

## Database Tables
Run tables: `project_id TEXT NOT NULL` (slug). `agent_run` (PK `(project_id, run_id)`) and `card_dependency_wait` FK → `board_project` `ON DELETE CASCADE`; `step_result` (PK `id`) only via FK `(project_id, run_id)` → `agent_run` (cascade).

### agent_run (run tracking)
| Column | Description |
|--------|-------------|
| project_id, run_id (TEXT), card_id, state_name | PK first two |
| agent_identity | `DisplayName` at start (display only) |
| git_branch, total_steps, completed_steps, error_detail | |
| started_at_utc, completed_at_utc, outcome | outcome COMPLETE/NEEDS_INFO/ERROR, null while running |
| failure_reason | `RATE_LIMIT`/`AGENT_ERROR`/`INFRASTRUCTURE`/`TIMEOUT`; NULL unless ERROR |
| estimate | From the estimation step |
| session_startup_ms | NULL = no session (always today) |
| rate_limit_events | INT NOT NULL DEFAULT 0; `IncrementRateLimitEventsAsync` per caught `RateLimitException` |
| state_entry_canonical_sha | Gate diff base (see CandidateExecutor) |

Indexes: `(project_id, card_id)`, `(project_id, card_id, state_name)`, `(project_id, started_at_utc)`.

### step_result (step tracking)
| Column | Description |
|--------|-------------|
| id (UUID PK), project_id, run_id, card_id, state_name | `step_name` unique per `(project_id, run_id)` |
| step_name, step_index, role, model, provider | Candidate rows: `model` `"(provider default)"` when unpinned |
| outcome, summary, detail, reference_content, conversation_log | `detail` = worker-rendered task file |
| questions, requested_steps | JSONB |
| started_at_utc, completed_at_utc, session_exec_ms | `session_exec_ms` NULL (no sessions) |
| candidate_group_id, candidate_index, slot_index | Unique `(project_id, candidate_group_id, candidate_index)` |
| selected, quality_score, evaluator_reasoning | Evaluation of candidate rows |
| cost_usd | NUMERIC(10,6); Claude only |
| input_tokens, output_tokens | BIGINT; local-LLM rows included |
| cache_read_tokens, cache_creation_tokens | BIGINT; Claude only |
| fast_path_hit | Deprecated, never written |
| execution_kind | NOT NULL DEFAULT 'full_run' \| `cache_hit` |
| output_summary | Synthetic detail on cache hit |
| input_hash | SHA-256 of the v2 input bundle (see Multi-Step Execution) |
| section_output_hash | Own section `content_hash` after run; null = none |
| section_update_json | JSONB raw `section_update` |
| source_run_id, source_step_result_id | Cache-hit row → reused row |
| structurer_fallback_used | Historical (OpenCode); never set |
| evaluator_prompt_chars | On `:evaluator` rows |
| winner_regressed | Selected winner whose run's gate returned ERROR/GATE_FAIL (`FlagWinnersRegressedForRunAsync`) |
| untrusted | BOOLEAN NOT NULL (V41) |

Cache index `(project_id, card_id, state_name, step_name, completed_at_utc DESC) INCLUDE (input_hash, section_output_hash, outcome, run_id)`.

### SQL Views (metrics)
All carry `project_id`; `PgMetricsStore` always filters `WHERE project_id = $1`.

| View | Description |
|------|-------------|
| `v_run_metrics` | Per completed run: `duration_seconds`, `is_complete`, `is_error`, `is_rate_limited` (`failure_reason = 'RATE_LIMIT'`) |
| `v_step_duration` | Per completed step: `duration_seconds` |
| `v_card_metrics` | Per card: cycle, working, waiting time |
| `v_card_rework` | `(card, state)` entered >1 time; `outcome IS NOT NULL` |
| `v_candidate_outcomes` | Completed candidate rows + `duration_seconds` |
| `v_provider_role_metrics` | Per `(role, provider)`: wins, win rate, quality, duration, cost/tokens/cache, structurer rate |
| `v_evaluator_reliability` | Per evaluator `(role, provider)`: `regression_rate_percent` of selected siblings (`run_id, state_name`) with `winner_regressed` |
| `v_cache_hit_rate` | Per `(state, step, role, provider)`; low rate on re-run steps = input-bundle drift |
| `v_slot_outcomes` | Per `(state, step, slot)` wins/failures |

### card_dependency_wait (observational)
Columns: `project_id` (FK → `board_project`), `card_id`, `blocker_card_id`, `source` (`polling`|`agent`|`merge`), `first_seen_at_utc`, `last_seen_at_utc`, `resolved_at_utc` (blocker no longer unresolved), `last_blocker_title`, `last_blocker_column`.

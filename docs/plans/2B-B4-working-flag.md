# Phase 2B · B4: Working state is a flag, not a column

Roadmap row B4. Planned against the post-B3 tree: the Postgres board is the only board (B2), and the run log is typed `card_event` rows written through `ICardEvents` (B3, V34). Line numbers are from the current tree; B2/B3 are editing some of these files, so find the code by symbol.

## Goal and proof

- A card stays in its stage column while a worker runs it. The live claim on `board_card` is the only "working" signal.
- No workflow file has an `IN_PROGRESS` transition or an `in_progress` state. The validator rejects both with a clear message.
- A dead worker's card is retried when its lease runs out. Nothing is moved; there is no recovery pass.
- The web board shows a working card under "In progress" with an "Agent working" tag, in its own stage column.
- Proof grep, expected to return only the validator's removed-key constants, their tests, and V35:
  ```
  git grep -nE "IN_PROGRESS|in_progress|GateTypes\.InProgress|TransitionKeys\.InProgress|RecoverAbandoned|WorkingColumns|TryClaimInPlace|Running Step|Writing Contract|Reviewing Code" -- lambda/src lambda/tests web/src web/e2e prompts "workflow*.json" db/migrations/V35*
  ```
- `dotnet test` (worker and API), `npm run build`, `npm run test:e2e` pass.
- **Owner proof (manual).** On the dev board, start a design run on a small card. While it shows "Agent working", kill the worker (`taskkill /F`). Start a worker again. Within about 2 minutes (the lease) the log shows the card picked up again, the old agent container is stopped, and the card ends in **Designed**. Screenshots before the kill, after the kill, and at the end.

## What exists today (evidence)

### Where the working column is used

| Place | What it does | Evidence |
|---|---|---|
| `TransitionKeys.InProgress`, `GateTypes.InProgress` | Constants | `Models/WorkflowConstants.cs:9, 29` |
| `WorkflowConfigValidator` | Accepts `in_progress` as a known gate type; validates `IN_PROGRESS` targets like any transition | `WorkflowConfigValidator.cs:56`, 225-257 |
| `AgentRunner` step 2b | Runs the `IN_PROGRESS` transition before any work | `AgentRunner.cs:121-127` |
| `AgentRunner` shutdown | Moves the card back to `targetCard.ColumnId`; notice says "Card returned to …" | `AgentRunner.cs:540-568` |
| `AgentRunner` rate limit | Same restore move | `AgentRunner.cs:1374-1405` |
| `AgentRunner.BuildCommentPrefix` | Names the working state ("implementer in Designing") via the `IN_PROGRESS` target | `AgentRunner.cs:3666-3679` |
| `MergeRunner` | Moves to `IN_PROGRESS` (Merging) before the merge | `MergeRunner.cs:72-80` |
| `CompletionRunner` | No `IN_PROGRESS` use | grep |
| `StepLoopRunner` | Requires an `IN_PROGRESS` column (56-58). Claims by moving Steps → Running Step (`PgCardClaims.TryClaimAsync`, 62-69). Restores to Steps on rate limit or cancel (115-140). Auto-accept moves back to Steps (280). | `StepLoopRunner.cs` |
| `PgCardClaims` | `TryClaimAsync` (move + claim), `TryClaimInPlaceAsync`, `RecoverAbandonedAsync` (move back) | `Claims/PgCardClaims.cs:16-93` |
| `CardClaimGuard` | Claims in place, except `step_loop` which it passes through (28). `RecoverAbandonedAsync` and `WorkingColumns()` map working columns back to triggers. | `CardClaimGuard.cs:26-72` |
| `PollingRunner` | Calls `RecoverAbandonedAsync` each cycle (86-94). Defers a card that is still in the column it was picked from (196-202, 250-262). | `PollingRunner.cs` |
| `Program.cs` agent mode | Claims through `CardClaimGuard` "so a polling worker … nor recovers it from its working column" | `Program.cs:803-810` |
| `DependencyGuard` | No column logic; it runs before any move (`AgentRunner.cs:104-116`, `MergeRunner.cs` ~58). Only doc and test names mention `IN_PROGRESS`. | grep |
| `DiagnoseRunner` | `case GateTypes.InProgress` prints "IN PROGRESS" (265-273); `ExtractMoveTargets` skips `IN_PROGRESS` (448-450) | `DiagnoseRunner.cs` |
| `ValidationRunner` | No direct use; runs the validator | grep |
| Web lanes | `in_progress` and `system_merge` → "agents"; `agent_run` and `step_loop` → "queued" | `web/src/board.ts:8-30` |
| Web tags | An "agents" row shows `card.column` ("Running Step") | `Home.tsx:84`, `Ticket.tsx:97` |
| API `GET /workflow` | Lists every state's column, including `in_progress` ones | `WorkflowColumns.cs:43-58` |
| V32 trigger | Notifies on `UPDATE OF column_name, claim_token` | `V32__board_card_notify.sql` |
| Metrics | `agent_run.state_name = state.Name`, the trigger state (`AgentRunner.cs:345-348`). Views read only `agent_run`/`step_result` (V16). No change. | |
| Workflow files | 5 working states each in `workflow.classic.json`, `workflow.steps.json` and `workflow.story-decomposition.example.json`. `workflow.simple.example.json` uses `IN_PROGRESS: [assign {{agent}}, moveToColumn "In progress"]` plus an `assignee isEmpty` filter as a WIP lock. | grep |
| Dev DB | One card in a working column: `e2e-demo` card in **Implementing**. No live claims. | `SELECT … GROUP BY column_name` |

### Bugs and gaps this slice must handle

1. **60 s pause between auto-accepted steps (current bug).** The step loop is picked from **Steps**, and auto-accept moves the card back to **Steps** (`StepLoopRunner.cs:280`). `MadeNoProgressAsync` sees the same column and defers the card for `SafetyPollInterval` (`PollingRunner.cs:196-202`, 256). After B4 every run keeps the card in place, so "same column" can no longer mean "no progress".
2. **Claimed cards become selectable.** Today a running card sits in a working column that no worker polls. After B4 it stays in a trigger column, so other workers would select it, fail the claim, and defer it. Selection must skip live claims.
3. **Lease expiry sends no notification.** Expiry is time, not an UPDATE. With a 10-minute lease and a 60 s safety poll, a dead worker's card waits up to 11 minutes.
4. **The dead worker's container keeps running.** Killing the worker does not stop `docker run` containers. The session container has a fixed name, `aiboard-{hash}-{cardId}` (`AgentRunner.cs:2659`). A retry would either collide on that name or share the worktree with a still-running agent. This was already true with recovery; a shorter lease makes it likely.

## Design

### V35: `db/migrations/V35__claim_is_working_flag.sql`

```sql
-- B4: a card stays in its stage while a worker runs it; the live claim is the working flag.
ALTER TABLE board_card
    ADD COLUMN claimed_by     TEXT NULL,         -- worker display name ("Family on MACHINE")
    ADD COLUMN claimed_at_utc TIMESTAMPTZ NULL,
    ADD COLUMN claimed_column TEXT NULL;         -- column at claim time; working only while the card is still there

-- Working columns are gone. Cards left in one go back to the stage that leads there and run again.
UPDATE board_card SET column_name = CASE column_name
        WHEN 'Designing'        THEN 'Ready for Design'
        WHEN 'Writing Contract' THEN 'Ready for Contract'
        WHEN 'Running Step'     THEN 'Steps'
        WHEN 'Reviewing Code'   THEN 'Ready for Code Review'
        WHEN 'Merging'          THEN 'Approved'
        WHEN 'Tasking'          THEN 'Ready for Tasking'
        WHEN 'Implementing'     THEN 'Ready for Implementation'
        WHEN 'Testing'          THEN 'Ready for Test'
        WHEN 'In progress'      THEN 'Ready' END,
    updated_at_utc = NOW()
WHERE column_name IN ('Designing','Writing Contract','Running Step','Reviewing Code','Merging',
                      'Tasking','Implementing','Testing','In progress');

-- Workers are stopped while this runs: drop every claim.
UPDATE board_card SET claim_token = NULL, claim_expires_utc = NULL WHERE claim_token IS NOT NULL;
```

**Why SQL and not startup code.**
- This is a one-time fix. Startup code would stay in the worker forever.
- Flyway can't read workflow files. But the working-column names are fixed: they come from the four checked-in workflows (listed above). The dev DB has exactly one such card.
- The API and the worker may load different workflow files. A startup fix in one process could disagree with the other.
- A step-loop card that was in Running Step with a `running` attempt is handled: `StepLoopRunner` re-queues leftover running attempts on the next pickup (`StepLoopRunner.cs:99-105`).

**No trigger change.** Claim and release still change `claim_token` and still notify (V32). The new columns are set in the same UPDATEs.

**"Working" rule.** A card is working when `claim_token IS NOT NULL AND claim_expires_utc > NOW() AND column_name = claimed_column`. It is computed in SQL with DB time, so there is no clock skew between API, worker and DB. The `claimed_column` check means a card the worker has already moved on (to **Designed**, say) stops showing as working at once. That holds even if the worker dies before releasing.

The lock itself does not change: a claim blocks a new claim until it is released or expires, whatever the column.

### Board library (`lambda/src/TaskBoard.Board/`)

- **`Clients/ITaskBoardClient.cs`:** new `public sealed record CardWorking(string By, DateTimeOffset Since, DateTimeOffset Until);`. `BoardCard` gets a trailing `CardWorking? Working = null`, so positional constructors elsewhere don't change.
- **`Clients/Db/DbTaskBoardClient.cs`:**
  - `CardColumns` adds `CASE WHEN <working rule> THEN claimed_by END, … claimed_at_utc …, … claim_expires_utc …`. `ReadCard` fills `Working` when `claimed_by` is not null.
  - New `public Task<MoveOutcome> MoveUnlessWorkingAsync(string cardId, string column, CancellationToken ct)`, not on the interface; only the API uses it. It is one `UPDATE … WHERE card_id=$1 AND project_id=$2 AND NOT (<working rule>)`. On 0 rows, a second SELECT tells `Working` from `NotFound`. `enum MoveOutcome { Moved, Working, NotFound }`.
- **`Claims/PgCardClaims.cs`:**
  - Delete `TryClaimAsync` (move + claim) and `RecoverAbandonedAsync`.
  - Rename `TryClaimInPlaceAsync` to `TryClaimAsync(long cardId, string column, string token, string claimedBy, TimeSpan lease, CancellationToken ct) → Task<ClaimResult>`. `record ClaimResult(bool Won, string? TookOverFrom)`.
    - SQL: lock the row (`FOR UPDATE` in a CTE that reads the old `claim_token`/`claimed_by`). Then one UPDATE sets `claim_token`, `claim_expires_utc = NOW() + lease`, `claimed_by`, `claimed_at_utc = NOW()`, `claimed_column = column`, with the same conditions as today: still in `column`, and no live lease.
    - `TookOverFrom` = the old `claimed_by` (or `"unknown"`) when the old token was not null, which means an expired claim was replaced.
  - `ReleaseAsync` also nulls `claimed_by`, `claimed_at_utc` and `claimed_column`.
  - `DefaultLease` = 2 minutes (was 10), renewed every 40 s (`lease / 3`, unchanged code). See owner decision 1.
  - Update the class doc: no in-progress column, no recovery.

### Worker (`lambda/src/TaskBoard.Worker/`)

- **`Models/WorkflowConstants.cs`:** delete `TransitionKeys.InProgress` and `GateTypes.InProgress`. The compiler then finds every runtime use.
- **`Models/WorkflowConfigValidator.cs`:**
  - Remove `in_progress` from `KnownGateTypes` (56).
  - Add private constants `RemovedInProgressTransition = "IN_PROGRESS"` and `RemovedInProgressGate = "in_progress"`. They are only used for these errors:
    - `State '{id}' ({name}) has an IN_PROGRESS transition. A card now stays in its column while a worker runs it; the claim shows it. Remove the IN_PROGRESS transition.`
    - `State '{id}' ({name}) has gateType 'in_progress'. Working columns were removed; delete this state.`
  - The gate-type error must not also print the generic "unknown gateType" error for the same state.
- **`Processing/CardClaimGuard.cs`:**
  - Constructor adds `AgentIdentity identity` and `IContainerReaper? reaper = null`.
  - `RunAsync` claims every gate type, `step_loop` included (delete the pass-through at 28). It claims with `card.ColumnId` and `identity.DisplayName`.
  - On `TookOverFrom is not null`:
    - log a warning: "Card {id}: took over from {who}, whose lease ran out".
    - `await reaper.StopCardContainersAsync(cardId)` before `run()`. Best effort: never throws, logs failures.
  - Delete `RecoverAbandonedAsync`, `WorkingColumns()` and `ClaimedGateTypes`. Rewrite the class doc.
- **New `Processing/ContainerReaper.cs`** (`IContainerReaper` + `DockerContainerReaper`):
  - Lists `docker ps -a --format {{.Names}} --filter name=aiboard-`, then keeps names matching `^aiboard-(?:[a-z]+-)*{tenantHash}-{cardId}(?:-|$)`. That covers `aiboard-run-`, `aiboard-cdx-`, `aiboard-cq-`, `aiboard-oc-`, the `-struct-` structurer, and the session container `aiboard-{hash}-{cardId}`.
  - Each match: `docker rm -f`.
  - Registered only when Docker is available (same probe as the executors); otherwise null.
  - Uses `ProcessRunner`; tests use the `ProcessRunnerDelegate` seam.
- **`Processing/AgentRunner.cs`:**
  - Delete step 2b (121-127).
  - Shutdown (540-568): delete the move. The notice text becomes `Card stays in **{column}** and runs again.` The `CompleteRunAsync` and return texts become "card stays in its column for re-processing".
  - Rate limit (1374-1405): delete the move. Text: `**Rate limited**: the card stays in **{column}** and runs again when the limit resets, or on another worker.` Drop "may be stuck in IN_PROGRESS" from both log lines.
  - `BuildCommentPrefix`: `activeStateName = state.Name`; delete the `IN_PROGRESS` lookup. The prefix becomes "implementer in Ready for Implementation (…)". The web's boilerplate regex (`board.ts:148`) still matches. Event bodies are not hashed (B3 "Cache hash"), so the cache is unaffected.
- **`Processing/MergeRunner.cs`:** delete the `IN_PROGRESS` move (72-80).
- **`Processing/Steps/StepLoopRunner.cs`:**
  - The constructor drops `PgCardClaims claims` and `TimeSpan? leaseOverride`. After B3 it ends `…, ICrossReferenceResolver? crossRefs = null, QuestionRecorder? questionRecorder = null, ICardEvents? cardEvents = null)`. B3's binding decision 15 put `cardEvents` after `leaseOverride`; with `leaseOverride` gone it follows `questionRecorder`.
  - `ExecuteAsync`: delete `RunningColumn`, the `IN_PROGRESS` requirement and the claim. It calls `RunClaimedAsync` directly (rename it `RunAsync`); the guard has claimed already.
  - Rate limit and cancel: re-queue the attempt and rethrow. Delete `RestoreAsync`.
  - Auto-accept (277-282): delete the move. Return `new AgentRunResult(AgentOutcome.COMPLETE, null, RunAgain: true)`.
  - Update the class doc.
- **`AgentRunResult`** (`AgentRunner.cs:3820`): add trailing `bool RunAgain = false`. Meaning: "the card stays where it is on purpose and should run again now".
- **`Processing/PollingRunner.cs`:**
  - Delete the `RecoverAbandonedAsync` block (85-94). Keep `project` for `boardChanges.Start`.
  - **Skip working cards.** `eligible = selectionResult.Eligible.Where(c => c.Working is null && !_deferred.ContainsKey(c.Id))`.
  - **Deferral rule.** Replace `MadeNoProgressAsync` with `internal static bool ShouldDefer(BoardCard picked, BoardCard? now, AgentRunResult result)`:
    - `ClaimedElsewhere` → true.
    - `result.RunAgain` → false.
    - `now is null` (re-read failed) → false.
    - Otherwise true when `now.ColumnId == picked.ColumnId`.

    The re-read stays in `RunAsync`. This fixes bug 1.
  - **Wake at lease expiry.** New `internal static TimeSpan IdleWait(IEnumerable<BoardCard> cards, DateTimeOffset now)` = `min(SafetyPollInterval, earliest Working.Until among the cycle's cards − now + 2 s)`, at least 1 s. Use it for both `WaitAsync` calls when `boardChanges` is set. This fixes bug 3: a dead worker's card is retried 2-3 s after the lease ends, not at the next 60 s poll. Clock skew only shifts the wake, and the safety poll still bounds it.
- **`Processing/DiagnoseRunner.cs`:**
  - Delete `case GateTypes.InProgress` and the `IN_PROGRESS` skip in `ExtractMoveTargets`.
  - For an actionable state with `card.Working`, print:
    ```
    Pickup result: WORKING
      Claimed by {By} since {Since:u}; lease until {Until:u}.
      If that worker has stopped, the card runs again when the lease ends.
    ```
  - An expired claim reads as no claim (`Working` is null), so it diagnoses as ELIGIBLE.
- **`Program.cs`:**
  - Agent-mode comment (803-804): "so a polling worker can't run it at the same time".
  - Register `IContainerReaper` when Docker is available.
  - `CardClaimGuard` resolves `AgentIdentity` from DI, which is already a singleton (457-458).
- **`DependencyGuard.cs`:** no code change. Update any doc comment that says "before the IN_PROGRESS transition" to "before any agent work, under the claim".

### Step loop after B4

- **Before:** Steps → (claim moves it) **Running Step** → Steps (auto-accept), Step Review (needs owner) or Error. Recovery moves Running Step → Steps.
- **After:** the card stays in **Steps**. The claim shows the run, and the step row shows which step (`task_step.status = running`). Outcomes:
  - auto-accept: the card stays, `RunAgain`; the release notifies and the next step starts at once.
  - presented or failed: **Step Review** (`NEEDS_INFO`).
  - all accepted: `COMPLETE` → **Ready for Code Review**.
  - error: **Error**.
  - rate limit or stop: the attempt is re-queued and the card stays.
  - dead worker: the lease ends, the next pickup re-queues the leftover attempt and runs attempt n+1.

### Workflow files

- **`workflow.steps.json`:** delete the `IN_PROGRESS` lines (15, 35, 53, 72, 89) and the states `Designing`, `Writing Contract`, `Running Step`, `Reviewing Code`, `Merging` (21, 41, 59, 79, 95).
- **`workflow.classic.json`:** delete the `IN_PROGRESS` lines (134, 192, 346, 477, 510) and the states `Designing`, `Tasking`, `Implementing`, `Testing`, `Merging` (145, 200, 353, 485, 519).
- **`workflow.story-decomposition.example.json`:** same, at 37/48, 86/92, 131/139, 169/176, 194/200. Update `_comment` if it mentions working columns.
- **`workflow.simple.example.json`:**
  - Delete the five `IN_PROGRESS` arrays, the `in_progress` state (203-208), every `{ "type": "assignee", "operator": "isEmpty" }` filter, and every `{ "type": "unassign" }` action.
  - The `Activity` field still tells the shared-column states apart.
  - `_comment`: "A worker's claim marks a card as being worked; no assignee lock or working column is needed."
  - See owner decision 5.

### API (`lambda/src/TaskBoard.Api/`)

- **`Board/BoardApi.cs`:**
  - `CardSummaryDto` gets a trailing `WorkingDto? Working = null`, with `record WorkingDto(string By, DateTimeOffset Since, DateTimeOffset Until)`. `Summary(c)` maps `c.Working`. The list and detail endpoints both carry it.
  - `POST …/{id}/move` uses `MoveUnlessWorkingAsync`. On `Working` it returns `409 { error: "An agent is working on this card. Wait for it to finish." }`. See owner decision 2.
  - Step, contract and question decisions don't change: they act on cards in manual columns, which are never working.
- **`Board/WorkflowColumns.cs`:** `Load` throws on a state with `gateType: "in_progress"`, with the validator's message. The API and the worker then agree on which workflow files are valid.

### Web (`web/src/`)

- **`api.ts`:** `CardSummary.working?: { by: string; since: string; until: string } | null`.
- **`board.ts`:**
  - `laneOf(card: CardSummary, columns: Column[])`: if `card.working`, return `"agents"`. Otherwise by gate type:
    - `agent_run`, `step_loop`, `system_merge` → `"queued"`. `system_merge` moves from "agents" to "queued": an unclaimed **Approved** card is waiting for a worker.
    - the `in_progress` case is deleted.
    - the rest as today.
  - New `stageName(column)`: "Ready for X" → "x" (lower case); "Steps" → "steps"; "Approved" → "merge"; otherwise the column.
  - New `workingTag(card)` = `Agent working · ${stageName(card.column)}`.
  - Update the header comment.
- **Callers:** `App.tsx:60`, `Home.tsx:8`, `Ticket.tsx:44` pass the card.
- **`Home.tsx` `Row`:** the tag is `workingTag(card)` for "agents", `card.column` for "other", else `laneText[lane]`. Order inside "In progress" is unchanged: working, queued, waiting.
- **`Ticket.tsx`:**
  - The header tag uses `workingTag(card)` for "agents".
  - Under the header, when `card.working`, show a plain `<p className="working-note">` (not a live region; the page polls every 10 s): `{by} has been working on this since {HH:MM}. If that worker stops, it runs again after {HH:MM of until}.`
- **`Steps.tsx`:** the timeline takes `working: boolean`. A step with status `running` or `verifying` on a card that is not working shows "Stopped; will retry" instead of "Agent working". The dead-worker window then looks honest.
- **`styles.css`:** `.working-note` uses the teal "working" tokens (D11). Check contrast in light and dark.

## Tests

### Worker (`lambda/tests/TaskBoard.Worker.Tests/`)

- **`Processing/CardClaimGuardTests.cs`** (real DB). Rewrite:
  - Keep `TwoWorkersPickingTheSameCard_OnlyOneRunsIt`; drop the "Reviewing Code" move from `Run()`.
  - New `ClaimShowsWorkingInPlace`: during `run()` the card is still in **Ready for Design**. `GetCardAsync(...).Working.By == identity.DisplayName`. After the run, `Working` is null and all claim columns are null.
  - New `MovedOnDuringRun_IsNotWorking`: `run()` moves the card to **Designed**; `Working` is null before release.
  - New `ExpiredClaim_IsTakenOver_AndTheCardsContainersAreStopped`: set an expired claim via SQL with `claimed_by = 'Dead on HOST'`. `RunAsync` runs once, and a substitute `IContainerReaper` received `StopCardContainersAsync(cardId)` exactly once.
  - New `LiveClaim_IsNotTakenOver`: run not called, `ClaimedElsewhere`, reaper not called.
  - New `StepLoopCard_IsClaimedByTheGuard`.
  - Delete `RunningCard_IsNotRecovered…`, the `CardLeftInAWorkingColumn…` theory and `WorkingColumns_…`.
- **`Processing/StepLoopRunnerTests.cs`:**
  - Constructor (103) drops `claims`/lease.
  - 253: assert the card is in **Steps** (rate limit or stop), with no Running Step wording.
  - Replace 267-298 (Running Step + `RecoverAbandonedAsync`): card in **Steps** with an expired claim and a `running` attempt → `Guard(ctx).RunAsync(card, state, () => runner.ExecuteAsync(...))` re-queues it and starts attempt n+1. With a live claim, `ClaimedElsewhere` and the attempt is untouched.
  - Auto-accept test: the result has `RunAgain = true`, and the card is in **Steps** with no `MoveCardToColumnAsync` call.
- **`Processing/PollingRunnerTests.cs`:**
  - Drop `IN_PROGRESS`/`Designing` from the configs (23-29, 297-303, 385-391).
  - 114-115, 174-175: assert dispatch by the executor call or the COMPLETE move, not by a "Designing" move.
  - New pure tests:
    - `ShouldDefer`: ClaimedElsewhere → true; RunAgain → false; same column → true; moved → false; re-read failed → false.
    - `IdleWait`: no claims → 60 s; claim ending in 10 s → 12 s; claim ended → 1 s.
  - New `WorkingCard_IsNotDispatched`: a board returning a card with `Working` set → the runner is not called.
- **`Processing/ShutdownPollingRunnerTests.cs`:** drop `IN_PROGRESS`; assert no dispatch another way (24-29, 101-102).
- **AgentRunner tests:**
  - `AgentRunnerTests.cs`: delete `…WithInProgressTransition_MovesCardBeforeAgentRuns` (288). Rename `…WithoutInProgressTransition_SkipsInProgressMove` (331) to `ExecuteAsync_DoesNotMoveCardBeforeTheAgentRuns`.
  - `AgentRunnerShutdownTests` (78): no move; notice text "stays in".
  - `AgentRunnerRateLimitTests` (104): no move; notice text.
  - `AgentRunnerFailureReasonTests` (112), `AgentRunnerRoleFallbackTests` (99, 109), `EstimationTests` (496), `AgentRunnerMergeStepTests` (29): drop `IN_PROGRESS` and the in-progress state from the configs; fix any move-count assertions.
- **`Processing/MergeRunnerTests.cs`** (16, 64, 335, 342): no Merging move; Approved → Done.
- **`Processing/DependencyGuardTests.cs`** (220-314): rename to `…_ReturnsNeedsInfoWithoutMoving` and assert no `MoveCardToColumnAsync` at all.
- **`Processing/DiagnoseRunnerTests.cs`:** replace `InProgressColumn_ReportsInProgressNote` (259, config 83-86) with `ClaimedCard_ReportsWorking` and `ExpiredClaim_ReportsEligible`.
- **`Processing/CardSelectorTests.cs`** (24-56, 180, 207): remove `in_progress` states. Make the "skip" cases `holding`/`manual_gate`.
- **`Models/WorkflowStateResolutionTests.cs`** (341, 414-416): use `holding` instead of `in_progress`.
- **`WorkflowConfigValidatorTests.cs`:**
  - New: an `IN_PROGRESS` transition → the B4 message.
  - New: gate type `in_progress` → the B4 message only (not also "unknown gateType").
  - New theory `RepoWorkflowFiles_AreValid_AndHaveNoWorkingColumns` over the four root `workflow*.json` files. `Validate()` is empty, and the text has no `IN_PROGRESS`/`in_progress`.
    - If an example fails for an unrelated, pre-existing reason, report it; for that file assert only the B4 rule.
- **`Processing/PgBoardChangesTests.cs`** (125): the "Designing" move is an arbitrary column; rename it to "Designed" for grep cleanliness. Add `ClaimWithNewColumns_StillWakesOnce`: the claim UPDATE now sets `claimed_*` too and must still notify once.
- **`Clients/DbBoardClientTests.cs`:**
  - New `Working_IsLiveClaimInPlaceOnly`: live → set; expired → null; `claimed_column` ≠ column → null; both `GetCardAsync` and `GetBoardCardsAsync`.
  - New `MoveUnlessWorking`: Moved, Working, NotFound.
- **New `Processing/ContainerReaperTests.cs`:** the name regex matches the run, cdx, cq, oc, struct and session names for `{hash}-{cardId}`. It does not match another card id that shares a prefix (`…-12` vs `…-123`), another tenant hash, `aiboard-postgres` or `aiboard-grafana`. A replayed `docker ps` output calls `rm -f` per match.
- **Leave alone:** arbitrary column strings that don't model a working column (`CandidateExecutor*Tests` `StateName: "Implementing"`, `CompletionRunnerTests`, `TransitionExecutorTests`, `DbBoardClientTests:173`, `EvaluatorScoringDeserializationTests`). They are outside the proof grep's patterns.

### API (`lambda/tests/TaskBoard.Api.Tests/ApiTests.cs`)

- **List and detail:** `working` is null for a fresh card. Set a live claim via SQL → `{by, since, until}`. Expired → null. `claimed_column` ≠ column → null.
- **Move:** a working card → 409 with the message, and the column is unchanged. After expiry → 204.
- **`GET /workflow`** for `workflow.steps.json` has no `in_progress` column and exactly these columns:
  - Backlog, Ready for Design, Design Questions, Designed
  - Ready for Contract, Contract Review
  - Steps, Step Review
  - Ready for Code Review, Review Questions, Tested
  - Approved, Done, Error
- **`WorkflowColumns.Load`** throws on an `in_progress` state (temp file).

### Playwright (`web/e2e/`)

- **`fixtures.ts`:** new `seed.claim(cardId, { by = "Cairns on HOST", secondsLeft = 120 })`. It sets `claim_token`, `claim_expires_utc = NOW() + secondsLeft`, `claimed_by`, `claimed_at_utc = NOW()`, and `claimed_column = column_name`. A negative `secondsLeft` gives an expired claim.
- **`home.spec.ts`:**
  - 10 and 59: `seed.card(…, "Running Step")` becomes `seed.card(…, "Steps")` + `seed.claim(id)`.
  - Assert the row's tag reads `Agent working · steps`.
- **New `working.spec.ts`:**
  - **Same column, two looks.** Two cards in **Ready for Design**, one claimed. The claimed one is under "In progress" first, with `Agent working · design`; the other shows "Queued for an agent". Screenshot to `test-results/screens/`.
  - **Expired claim reads as queued.**
  - **Ticket page.** A claimed card shows the working note with who, since and retry time, and no decision box or move buttons.
  - **Step timeline.** A `running` step on an unclaimed card shows "Stopped; will retry". On a claimed card it shows "Agent working".
  - **Keyboard.** Tab to the working row, Enter opens the ticket, focus lands on the heading.
  - **axe, light and dark** (`emulateMedia({ colorScheme: "dark" })`), on home and on the ticket.
  - **`@phone`:** no sideways scroll; the tag wraps.

## Docs

- **`memory-bank/systemPatterns.md`:**
  - Replace "IN_PROGRESS Transition" (96) with "Working flag": claim columns, the working rule, the 2-minute lease, takeover + reaper, no recovery pass.
  - Polling paragraph (~30): skip working cards, `ShouldDefer`/`RunAgain`, `IdleWait`.
  - Step loop paragraph (114): drop "loop column → IN_PROGRESS column", `RecoverAbandonedAsync` and `WorkingColumns()`; the guard claims `step_loop` too.
  - DB board (108): V35 columns and `MoveUnlessWorkingAsync`.
  - Web API (112): `working` on summaries; 409 on move.
  - Web UI (116): lanes from claim + gate type; `workingTag`.
  - Rate limiting and two-phase shutdown: "card stays".
  - `DependencyGuard`: "runs before any agent work".
  - Session container: "mutual exclusion by the claim".
  - Workflow schema (518): remove `in_progress` and `IN_PROGRESS`; state that the validator rejects them.
  - Component table: `CardClaimGuard`, `ContainerReaper`, `DiagnoseRunner`.
- **`memory-bank/projectBrief.md`:** drop the "-ing" rows from the pipeline table B2 left.
- **`memory-bank/techContext.md`:** V35 in the migration chain; the shutdown decided-item says "card stays".
- **`docs/WebBoard.md`:** Home lanes (18); safety rails (112-113) rewritten: claim in place, 2-minute lease, a dead worker's card runs again and its containers are stopped, no working columns; the step loop never leaves **Steps** while it runs.
- **`Readme.md`:** AgentRunner flow (78) "claim it (2-minute lease)"; drop the "-ing" rows (112-126) and the `IN_PROGRESS` line in the config example (222).
- **`Agent.md`:**
  - Delete the `in_progress` row (302), `IN_PROGRESS` in examples (399, 440), and the assignment-as-WIP-lock advice (326, 420).
  - Replace troubleshooting row 914 with "Card shows Agent working but nothing runs → the lease ends within 2 minutes and the card runs again".
- **`docs/Roadmap.md`:** mark B4 done after the proof.
- **No new `docs/` file,** so no README index change. **No Decisions entry** unless the owner overrides a default below.

## Order of work

**Step 0 (Executor A), first**, because the worker compiles against it:
- V35, applied with `docker compose run --rm migrate`. Stop all workers first.
- `TaskBoard.Board`: `CardWorking`, `BoardCard.Working`, `DbTaskBoardClient` read + `MoveUnlessWorkingAsync`, `PgCardClaims` API.
- `DbBoardClientTests` additions.

Then, in parallel, with disjoint files:
- **Executor A (API, web, docs):**
  - `lambda/src/TaskBoard.Api/`, `lambda/tests/TaskBoard.Api.Tests/`
  - `web/`
  - `docs/` (except `docs/plans/`), `Readme.md`, `Agent.md`, `memory-bank/`
- **Executor B (worker):**
  - `lambda/src/TaskBoard.Worker/`
  - `lambda/tests/TaskBoard.Worker.Tests/` (except `Clients/DbBoardClientTests.cs`)
  - the four root `workflow*.json` files

**Finish (B, after A):** full `dotnet build` + `dotnet test` (worker and API), `npm run build`, `npm run test:e2e`, the proof grep, then the owner proof (kill a worker).

**Model:** Sonnet for both. The risky parts are subtle: the claim CTE and takeover detection, the deferral and wake rules, the container-name regex, and the lane change. Haiku could do the mechanical removal of `IN_PROGRESS` from about 15 test configs, but splitting that off costs more review than it saves.

## Risks

- **B3 churn.** `StepLoopRunner`'s constructor and the notice texts are also edited by B3. Start B4 only after B3's build is green.
- **Overlapping runs after takeover.** The reaper only reaches containers on this Docker host. A worker on another machine whose lease expired (network partition) can keep running. That is Phase 4 (worker pool) territory; today there is one machine. The step loop's base-SHA reset and stash limit the damage on the same worktree.
- **Shorter lease, false takeover.** A worker blocked for more than 2 minutes without renewing (DB down) loses its claim. `Hold` keeps retrying, and `onLost` logs it. The run is not stopped (same as today). If this shows up in logs, raise the lease.
- **A dead run's `agent_run` row stays open** (`completed_at_utc` null). Unchanged from today; out of scope.
- **Uncommitted work in a `commit_and_push` worktree** from a dead run is picked up by the retry's commit. Unchanged from today (recovery did the same).
- **V35 re-runs work.** The `e2e-demo` card in **Implementing** goes to **Ready for Implementation** and runs again if a worker polls that project. That is the retry the slice promises.
- **The owner moves a card just as a worker claims it.** The 409 check and the claim are both single conditional UPDATEs on the same row, so one of them wins cleanly.
- **Notification storm.** Each claim now wakes the other workers, which then skip the working card: one extra cheap cycle per claim. Acceptable.

## Owner decisions (defaults chosen; say if you want otherwise)

1. **Lease 2 minutes** (was 10), renewed every 40 s. A killed worker's card runs again in about 2 minutes instead of about 11.
2. **The API refuses to move a working card** (409). The UI never offered moves for running cards; now the API matches. A dead worker's card unlocks when the lease ends.
3. **V35 moves cards out of working columns back to their stage**, so they run again (one dev card: `e2e-demo`, **Implementing** → **Ready for Implementation**). The alternative is moving them to **Error** for a manual look.
4. **A takeover stops the old worker's containers for that card** (`docker rm -f`, this host only). Without it, a retry can share the worktree with the old agent.
5. **`workflow.simple.example.json` drops the assignee WIP lock.** The claim does that job now.
6. **A working card's tag reads "Agent working · {stage}"**, in the "In progress" lane above queued cards. An unclaimed **Approved** card now shows as "Queued for an agent" instead of "agents".

## Decisions from the plan review (binding; they override anything above)

1. **Step 0 also edits the four workflow files.** Remove the `in_progress` states and `IN_PROGRESS` transitions there, so the API, API tests and e2e start against the new loader. The validator tests stay with B.
2. **Step 0 keeps the old `PgCardClaims` members** (`TryClaimAsync(from,to)`, `RecoverAbandonedAsync`, `TryClaimInPlaceAsync`) as `[Obsolete]` forwarders until B deletes them, so the worker still builds. A verifies with `dotnet build` of Board + Api plus the API tests. `DbBoardClientTests` and other Worker.Tests run at Finish.
3. **The working rule is one shared SQL constant ending `IS TRUE`.** The move uses `… IS NOT TRUE`. Test: a live token with NULL `claimed_column` → the move succeeds.
4. **`ShouldDefer`** defers only when `workflowConfig.ResolveState(now)` is the same state that was picked, and `RunAgain` is false. Null `now` means the read threw or the card is gone: do not defer and log. Test with the shared-column workflow (`workflow.simple.example.json`).
5. **Add `BoardCard.ClaimedUntil`** for any live claim, computed on DB time.
   - Polling selection skips claimed cards, and `IdleWait` keys on `ClaimedUntil`.
   - `Working` (live claim in the claimed column) is only for display and the 409.
   - `IdleWait` takes the remaining seconds from SQL (`EXTRACT(EPOCH FROM claim_expires_utc - now())`), not from the local clock.
   - The post-run wait becomes `min(pollInterval, IdleWait, 60s)`.
6. **A lost claim cancels the run.** `ClaimLease` gets an `onLost` that cancels a linked CTS passed into the `run` delegate. The cancelled run skips its transitions and events (it is no longer the owner), logs a warning, and does not move the card to Error. Test: a lost claim leads to cancel and no transition.
7. **`CardEffect` and every API-side move are blocked on a working card** (one conditional UPDATE, → 409). That covers `POST answers` with `MoveTo`, `contract/approve|reject` and step `accept|reject`. Add API tests for each: 409 while working; works when not working.
8. **API-side moves set `claimed_column = NULL`** (the lock stays; the flag goes), so a stale holder never shows as "working" after an owner move.
9. **Claim SQL:**
   ```sql
   UPDATE board_card c SET claim_token=$3, claim_expires_utc=now()+$4, claimed_by=$5, claimed_at_utc=now(), claimed_column=$2
   FROM (SELECT card_id, claim_token AS old_token, claimed_by AS old_by FROM board_card WHERE card_id=$1 FOR UPDATE) o
   WHERE c.card_id=o.card_id AND c.column_name=$2 AND (c.claim_token IS NULL OR c.claim_expires_utc < now())
   RETURNING o.old_token, o.old_by
   ```
   `Hold` starts before the reaper call. The reaper runs inside the try that disposes the hold.
10. **ContainerReaper:**
    - Build the name pattern from the configured `ContainerNamePrefix` values (escaped), plus `aiboard-chk-` and the session `aiboard-{hash}-{card}` form.
    - Step-check containers are reaped too; add them to `ContainerReaperTests`.
    - Risks: two databases on one host with the same project slug and card id share names. Host (`--unsafe`) executors leave CLI processes that the reaper can't stop.
11. **Step −1:** run `SELECT project_id, column_name, count(*) FROM board_card WHERE column_name IN (<nine names>) GROUP BY 1,2` on the dev DB and confirm each mapped target exists in that project's workflow before V35.
12. **Proof grep residue** also allows `WorkflowColumns.cs` and its API test (the `in_progress` rejection literal).
13. Fix the `Program.cs` log line "Card has been restored to its trigger column" (about 822–828).
14. **The claim guard is required wherever a card can run:** agent mode with a null `targetCard`, and `PollingRunner` with a null `claimGuard`. The step loop must never run unclaimed; throw or refuse at startup.
15. **Web e2e:** a 409 on move shows its message in the `role="alert"`.
16. **`Agent.md`:** the `assign`/`unassign` actions and the `assignee` filter still exist. Reword their text; do not delete it.

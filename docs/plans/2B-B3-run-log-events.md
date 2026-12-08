# Phase 2B · B3: Run log out of comments

Roadmap row B3. Planned against the post-B2 tree: the Postgres board (`DbTaskBoardClient`) is the only `ITaskBoardClient`; GitHub, Trello, stub board and queue code are gone. Line numbers are from the pre-B2 tree; where B2 is editing a file, find the code by symbol.

## Goal and proof

- Everything the worker writes about a run goes to a new `card_event` table: step output, gate verdicts, cache hits, candidates, run notes, halts, notices. `board_comment` holds only what people write.
- The ticket page looks the same: same entries, same titles, same order, same text.
- Agents still see the earlier run output in `.aiboard/tasks/{id}-comments.md`, with the same sections and text as today.
- The rerun cache hashes the same comment bodies as today. The exceptions are listed under "Cache hash".
- Proof grep, expected to return only `db/migrations/V34__card_event.sql`, which reads the old marker to convert old rows:
  ```
  git grep -nIE "aiboard-log|aiboard_log|AiboardLogMarker|CommentRouter|CommentRetention|AppendAgentComment|UpsertAgentComment|DeleteAgentCommentsByMarker|author_kind|retentionPolicy" -- lambda web/src web/e2e prompts db/migrations
  ```
  The grep also matches V27, which created `author_kind`. Applied migrations are never edited.
- `dotnet test` (worker and API), `npm run build`, `npm run test:e2e` all pass.

## What exists today (evidence)

### Producers: every place the worker writes a marker comment

All of them go through `ICommentRouter.PostAsync` (`Processing/CommentRouter.cs`) or call `ITaskBoardClient` directly. The kinds are defined in `Processing/AiboardLogMarker.cs:29-53`.

| Kind | Where (pre-B2 line) | Retention |
|---|---|---|
| `run` | `AgentRunner.PostRunCommentAsync` 3453. Callers: merge kickback 156, git note 1324, run error 1464, postprocess 3200. Also `MergeRunner.PostMergeRunCommentAsync` 411 (callers 88-219, 393, 403). | append |
| `step` | `AgentRunner` 1184-1195 | append |
| `cache_hit` | `AgentRunner` 1170-1177 (step), 2178-2186 (gate) | append |
| `gate` | `AgentRunner.PostGateCommentAsync` 2382 (callers 2281, 2294, 2304, 2348, 2364). `SurfaceSectionDiagnosticAsync` 3478-3530 (callers 677, 939, 2535). | append |
| `optional` | `AgentRunner` 2592-2603 | append |
| `candidate` | `CandidateExecutor` 1958-1972 | append |
| `step_loop` | `StepLoopRunner.CommentAsync` 420-424 (steps `done`, `halt`, `{label}`). `AgentRunner` rework 1563-1567 (step `rework`). Both write the marker as a raw string. | append |
| `shutdown_notice` | `AgentRunner` 552-556 | delete and repost |
| `rate_limit_notice` | `AgentRunner` 1386-1399. Without the router it falls back to the legacy marker `<!-- agent-rate-limit:N -->`. | delete and repost |
| `dependency_blocked` | `DependencyGuard.CheckAsync`, around 134-151. Without the router it falls back to `BlockedCommentMarker` (line 56). | delete and repost |
| `completion_progress` | `CompletionRunner.PostProgressCommentAsync` 157-173 | delete and repost |
| (none) `<!-- aiboard:children-progress -->` | `TransitionExecutor.CompleteParentIfReadyAsync` 256-289, through `UpsertAgentCommentAsync`. It is not an aiboard-log marker, so today it counts as an operator comment in the hash. | upsert |
| `cross_card_notification` | `UpdateFileProcessor.ProcessCommentFileAsync` 438-462 | delete and repost |
| `created_ticket_dedupe` | `UpdateFileProcessor` 266-287 (ad-hoc creation only) | upsert |
| `evaluator` | Never emitted. Only referenced at `CommentRouter.cs:147` and `TaskFileManager.cs:338`. | dropped |

The API side:
- `BoardApi.cs:29` `AgentMarker`.
- 400s at 109 (card body), 148 (comment) and `BoardApi.Questions.cs:59` (answers).
- `Neutralise` (`BoardApi.Questions.cs:105`) rewrites `aiboard-log` → `aiboard_log`.
- Human comments are posted through `AppendAgentCommentAsync` (`BoardApi.cs:154`), with `CommentAuthorKind=human` (169).

### Consumers: everything that reads the markers or the agent comments

- **`TaskFileManager.WriteCommentsFileAsync` 252-320.**
  - Splits comments into "Reviewer Directives" and "Agent History" with `ContainsAgentMarker` (358).
  - Drops candidate and evaluator entries (`IsCandidateOrEvaluatorAudit` 336).
  - Strips every `<!-- -->` (341) and the conversation-log `<details>` block (344).
- **`RerunCacheGate`.** `EvaluateAsync` 58 and `EvaluateGateAsync` 214 hash every comment without the marker.
- **`AgentRunner.CountGateCheckFailuresAsync` 2897-2910.** Counts gate ERROR comments for the state by substring. This drives the gate retry cap (2335).
- **`UpdateFileProcessor.HasCreatedTicketMarker` 1035-1050.** The slug dedupe. Its input is the comments AgentRunner passes in (975 → 59 → 322).
- **`AgentRunner.ResolveCrossReferencesAsync` 3233-3260.** Scans the text of all comments, agent ones included, for `#N` references.
- **Prompts that tell agents about markers:**
  - `PromptBuilder.cs:114`
  - `prompts/states/steps/generate_children.md:103`
  - `generate_required_children.md:105`
  - `generate_optional_children.md:11-12, 86`

  Agents never actually see markers: the comments file strips them (341).
- **`DbTaskBoardClient`.** Upsert, append and delete by marker substring with `author_kind='agent'` (64-97). `InsertCommentAsync` 213-222.
- **The API.** `CommentsAsync` (`BoardApi.cs:174-183`) returns `isAgent` from `author_kind`.
- **The web.**
  - `web/src/board.ts:112-143` `toChunk` parses only the leading marker for `kind` and `step`, then maps them to titles.
  - `Ticket.tsx:46-47` takes the latest agent entry as the verdict.
  - `api.ts:28-33` types.
- **The step workflow.** `workflow.*.json` has no `rerun.comments.retentionPolicy` (verified). The config only exists in `WorkflowConfig.cs:101-106` and `WorkflowConfigValidator.cs:478-541, 627-650`.
- **Untouched.** The description markers (`step-section`, `managed-section`, `open-questions`, in `DescriptionWriter`/`RerunHashBuilder`) are card data, not run log. They belong to B5.

## Design

### Table: `db/migrations/V34__card_event.sql`

```sql
CREATE TABLE card_event (
    event_id       BIGSERIAL PRIMARY KEY,
    card_id        BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    kind           TEXT NOT NULL CHECK (kind IN ('run','step','cache_hit','gate','optional','candidate','step_loop',
                       'shutdown_notice','rate_limit_notice','dependency_blocked','completion_progress',
                       'cross_card_notification','created_ticket_dedupe')),
    state_name     TEXT NULL,
    step_name      TEXT NULL,          -- step name, 'gate_check', or step-loop label|done|halt|rework
    run_id         TEXT NULL,
    outcome        TEXT NULL,          -- COMPLETE|NEEDS_INFO|ERROR|warning|escalated|git_note|section_diagnostic|…
    attempt        INT NULL,
    author         TEXT NOT NULL,      -- DbBoard:AgentUser (what the UI shows today as the comment author)
    body           TEXT NOT NULL,      -- markdown, no marker line
    data           JSONB NOT NULL DEFAULT '{}'::jsonb, -- slot, candidate, provider, source_run, kind_detail, slug, source_card, source_step
    replace_key    TEXT NULL,          -- same key on the same card replaces the earlier event
    created_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX idx_card_event_card ON card_event (card_id, created_at_utc, event_id);
CREATE UNIQUE INDEX ux_card_event_replace ON card_event (card_id, replace_key) WHERE replace_key IS NOT NULL;
```

**Choices:**
- **No `project_id`.** `card_id` is global and the project is reached through `board_card`. This matches `board_comment`, `task_step` and `card_question`, and the cascade keeps the e2e cleanup working.
- **No `title` column.** The UI derives titles from `kind` + `step` exactly as today, so stored titles could only drift.
- **Kind names stay as they are today**, so the UI titles and the old rows map one-to-one. The CHECK constraint makes them typed: a new kind needs a migration.
- **Replace means "move to the bottom".** It's an `INSERT … ON CONFLICT (card_id, replace_key) WHERE replace_key IS NOT NULL DO UPDATE SET <all columns>, created_at_utc = clock_timestamp()`. One statement replaces the router's two-step delete-and-repost (`CommentRouter.cs:78-97`), and its "delete failed" fallback goes away. For `created_ticket_dedupe` (true upsert today) the move is harmless: it is written once per slug.

**Replace keys:**
- `shutdown_notice`
- `rate_limit_notice`
- `dependency_blocked`
- `completion_progress`
- `cross_card_notification:{sourceCard}:{sourceStep}`
- `created_ticket_dedupe:{slug}`

Every other kind appends.

### Converting the existing rows (same migration)

Dev DB only, but the proof is "the ticket history looks the same", so existing cards keep their history.

1. Insert one `card_event` per `board_comment` row with `author_kind = 'agent'`, keeping `card_id`, `author`, `created_at_utc`, and ordered by `comment_id`.
   - **Marker parsing.** A temporary function `pg_temp.marker_field(marker, key)` uses `regexp_match(m, '(?:^|\s)' || key || ':("(?:[^"\\]|\\.)*"|\S+)')`, then unquotes and unescapes.
   - **`kind`:**
     - The marker kind, when it's in the allowed list.
     - `<!-- aiboard:children-progress -->` → `completion_progress`.
     - `<!-- agent-dependency-blocked` → `dependency_blocked`.
     - `<!-- agent-rate-limit:` → `rate_limit_notice`.
     - Anything else → `run`.
   - **Fields:** `state`, `step`, `run`, `outcome`, `attempt` (only when it is `^\d+$`) go to the columns. `slot`, `candidate`, `provider`, `source_run`, `kind_detail`, `slug`, `source_card`, `source_step` go into `data` via `jsonb_strip_nulls(jsonb_build_object(...))`.
   - **`body`:** the text after the first `-->` when the body starts with an HTML comment, leading newline trimmed; otherwise the whole body.
   - **`replace_key`:** computed per the rules above, then set to NULL on all but the newest row per `(card_id, key)` (`row_number()`), so the unique index holds.
2. `DELETE FROM board_comment WHERE author_kind = 'agent';`
3. `ALTER TABLE board_comment DROP COLUMN author_kind;` Every row left was written by a person through the API. From now on, "agent or human" is decided by which table a row is in, not by a column.

Before writing step 3, check that no view uses `author_kind` (`git grep author_kind db/`).

### Board library (`lambda/src/TaskBoard.Board/`)

- **New `Events/CardEvent.cs`:**
  ```csharp
  public static class CardEventKind { public const string Run = "run", Step = "step", CacheHit = "cache_hit", Gate = "gate",
      Optional = "optional", Candidate = "candidate", StepLoop = "step_loop", ShutdownNotice = "shutdown_notice",
      RateLimitNotice = "rate_limit_notice", DependencyBlocked = "dependency_blocked",
      CompletionProgress = "completion_progress", CrossCardNotification = "cross_card_notification",
      CreatedTicketDedupe = "created_ticket_dedupe"; }
  public sealed record CardEvent(string CardId, string Kind, string Body, string? State = null, string? Step = null,
      string? RunId = null, string? Outcome = null, int? Attempt = null, string? ReplaceKey = null,
      IReadOnlyDictionary<string, string>? Data = null);
  public sealed record CardEventRecord(long Id, string Kind, string? State, string? Step, string? RunId, string? Outcome,
      int? Attempt, string Author, string Body, IReadOnlyDictionary<string, string> Data, DateTimeOffset CreatedAt);
  ```
- **New `Events/ICardEvents.cs`:**
  - `Task AddAsync(CardEvent e, CancellationToken ct)`: append, or replace when `ReplaceKey` is set.
  - `Task<IReadOnlyList<CardEventRecord>> ListAsync(string cardId, CancellationToken ct)`: ordered by `created_at_utc, event_id`.
- **New `Events/PgCardEvents.cs`:**
  - Takes `NpgsqlDataSource` and `IOptions<DbBoardOptions>`, scoped to the project.
  - The insert is `INSERT … SELECT … FROM board_card WHERE card_id = $1 AND project_id = $2`; zero rows means `KeyNotFoundException` (same contract as `DbTaskBoardClient.RequireCardAsync`).
  - `author` = `AgentUser`.
- **New `Events/NullCardEvents.cs`:** a no-op `Instance`. It is the default for optional constructor parameters, so tests that don't care need no change.
- **`Clients/ITaskBoardClient.cs`:**
  - Delete `UpsertAgentCommentAsync`, `AppendAgentCommentAsync` and `DeleteAgentCommentsByMarkerAsync`.
  - Keep `GetCardCommentsAsync`, documented as "conversation only (people)".
  - The worker gets no comment-writing API at all.
- **`Clients/Db/DbTaskBoardClient.cs`:**
  - Delete the three methods.
  - Add a public `AddCommentAsync(cardId, body, ct)` that is not on the interface; only the API uses it. It inserts `(card_id, author, body)` with author = `AgentUser`, which for the API is the signed-in user.
  - Drop the `author_kind` parameter from `InsertCommentAsync`.
- **`Clients/Db/DbBoardOptions.cs`:** delete `CommentAuthorKind`.
- **`CardEffect.cs`:** delete `CommentKind` and drop the column from its INSERT.

### Worker (`lambda/src/TaskBoard.Worker/`)

- **Delete** `Processing/AiboardLogMarker.cs` (including the `CommentRetention` enum) and `Processing/CommentRouter.cs`.
- **Constructor change.** Replace `ICommentRouter? commentRouter = null` with `ICardEvents? cardEvents = null` (stored as `cardEvents ?? NullCardEvents.Instance`) in:
  - `AgentRunner` (35)
  - `CandidateExecutor` (51)
  - `MergeRunner` (16)
  - `CompletionRunner` (26)
  - `DependencyGuard` (54)
  - `UpdateFileProcessor` (32)

  Add the same parameter to `StepLoopRunner`. Keep the position, so DI and positional test constructors still line up.
- **`Program.cs`:**
  - Replace the `ICommentRouter` registration with `AddSingleton<ICardEvents, PgCardEvents>()`.
  - Delete the `CommentRouter.Bind(workflowConfig)` block.
- **Write sites.** Each becomes one `cardEvents.AddAsync(new CardEvent(...))`. The body is exactly the text that today follows the marker line, which keeps the history identical. The fields that were in the marker go into the record fields:
  - `AgentRunner`:
    - `PostKindCommentAsync` and `PostRunCommentAsync` become `PostEventAsync(CardEvent)`.
    - Shutdown (552): key `shutdown_notice`.
    - Cache hits (1170, 2178): `Data` `source_run`.
    - Step (1184).
    - Rate limit (1386): key `rate_limit_notice`; drop the `agent-rate-limit` fallback.
    - Rework (1565): `step_loop`, step `rework`.
    - `PostGateCommentAsync`.
    - Optional (2592).
    - `SurfaceSectionDiagnosticAsync`: kind `gate`, outcome `section_diagnostic`, `Data` `kind_detail`; one branch instead of two.
  - `CandidateExecutor` 1958: `Data` `slot`, `candidate`, `provider`.
  - `MergeRunner.PostMergeRunCommentAsync`.
  - `CompletionRunner.PostProgressCommentAsync`: key `completion_progress`.
  - `DependencyGuard`: key `dependency_blocked`; delete `BlockedCommentMarker`.
  - `UpdateFileProcessor`:
    - Ticket creation: key `created_ticket_dedupe:{slug}`, `Data` `slug`.
    - Cross-card note: key `cross_card_notification:{src}:{step}`, `Data` `source_card` and `source_step`.
  - `StepLoopRunner.CommentAsync`: kind `step_loop`, step = label|done|halt.
  - `TransitionExecutor`:
    - `ExecuteAsync` gets a trailing `ICardEvents? cardEvents = null`.
    - `CompleteParentIfReadyAsync` writes `completion_progress` (key `completion_progress`) on the parent. This replaces the `aiboard:children-progress` comment and merges it with `CompletionRunner`'s entry.
    - Pass `cardEvents` at all 15 call sites: AgentRunner 10, CompletionRunner 2, MergeRunner 2, StepLoopRunner 1.
- **Read sites:**
  - **`TaskFileManager.WriteCommentsFileAsync(workspace, cardId, title, comments, events, ct)`:**
    - "Reviewer Directives" = all comments.
    - "Agent History" = events where `Kind != candidate`, mapped to `(Author, Body, CreatedAt)`.
    - Keep `StripHtmlMarkers` and `StripConversationLog` on both, and the same headers, order and early return when both are empty. The output for the same history must match today's byte for byte; test this.
    - Delete `ContainsAgentMarker` and `IsCandidateOrEvaluatorAudit`.
    - Callers: AgentRunner 244/338, 1199-1206, 2606-2612; StepLoopRunner 328-330. Each also calls `cardEvents.ListAsync`. The guard becomes `comments.Count + events.Count > 0`.
  - **`RerunCacheGate.EvaluateAsync` and `EvaluateGateAsync`:** drop the `ContainsAgentMarker` filter (58, 214). The input is already conversation only. Fix the doc lines 39 and 194.
  - **`CountGateCheckFailuresAsync`:** `ListAsync`, then count `Kind == gate && State == stateName && Outcome == "ERROR"`. Same rule as today, typed.
  - **`UpdateFileProcessor`:**
    - Delete the `currentSourceComments` parameter (59, 241, 317) and the AgentRunner argument (975).
    - `HasCreatedTicketAsync(sourceCardId, slug)` reads `cardEvents.ListAsync` for `ReplaceKey`/`Data.slug`. Replace `HasCreatedTicketMarker`.
    - Fix the doc at line 13.
  - **`ResolveCrossReferencesAsync` (3233):** scan comments plus all event bodies, so `#N` mentions in agent output still resolve as today.
- **Config:**
  - Delete `RerunCommentsConfig` and `RerunConfig.Comments` (`WorkflowConfig.cs:101-106`).
  - Delete `KnownRerunCommentKinds`, `KnownRerunRetentionPolicies`, the retention part of `ValidateRerunConfig`, and `AuditRerunCommentKinds` (`WorkflowConfigValidator.cs`).
  - JSON deserialization is not strict, so a leftover key is ignored. No workflow file has it.
- **Prompts:**
  - `PromptBuilder.cs:114` and the three `generate_*children.md` files: "check the Agent History in the comments file for tickets already created (lines `Created #N — Title`); do not create them again. The orchestrator also skips a slug it already created for this card."
  - `generate_optional_children.md:11-12`: "the `decompose_story_required` entry in Agent History; its Update file actions list…".
- **Doc comments:** `IRunStore.cs:65`, `ITaskBoardClient.cs:30-46`.

### API (`lambda/src/TaskBoard.Api/`)

- **`BoardApi.cs`:**
  - Delete `AgentMarker` and the two 400s (109, 148). Classification no longer depends on text, so a person can write anything.
  - `POST …/comments` calls `Client(...).AddCommentAsync`.
  - `Opts` drops `CommentAuthorKind`.
- **`GET …/cards/{id}`** returns `History` instead of `Comments`:
  - `HistoryEntryDto(string Kind, string? Step, string Author, string Body, DateTimeOffset CreatedAt, bool IsAgent)`.
  - Comments have `Kind = "comment"`, `IsAgent = false`. Events have `IsAgent = true`.
  - Merged server-side, ordered by `CreatedAt`, then events before comments, then id.
  - `CommentsAsync` becomes `HistoryAsync` (comments SQL without `author_kind`, plus `PgCardEvents.ListAsync`).
  - Register `PgCardEvents` per request: same pattern as `Client`, project-scoped.
- **`BoardApi.Questions.cs`:**
  - Delete the 400 at 59 and `Neutralise`.
  - Keep `QuoteBlock` and `OneLine` (the `> ` quoting and quoted labels): they still separate the agent's words from the owner's.

### Web (`web/src/`)

- **`api.ts`:** `type HistoryEntry = { kind: string; step: string | null; author: string; body: string; createdAt: string; isAgent: boolean }`. `CardDetail.history` replaces `comments`.
- **`board.ts`:**
  - `toChunk(e: HistoryEntry)` uses `e.kind` and `e.step` instead of `leadingMarkerRe`/`attrRe`. Delete both regexes and the "only a leading marker is trusted" comment.
  - The titles map, `stripBoilerplate` and the `**` removal stay as they are, so titles and text match today.
  - `kind === "comment"` gives the human chunk.
  - Update the header comment (line 2).
- **`Ticket.tsx:46`:** `detail.history.map(toChunk)`. No other change.

## Cache hash

- **Operator-comment leg.** Before: comment bodies without the marker, in `comment_id` order. After: every `board_comment` body, in `comment_id` order. After V34 these are the same rows, so hashes stay the same, except:
  1. Cards that carried marker-less agent comments, which counted as operator input before and now move to events:
     - parent stories with `aiboard:children-progress`
     - legacy `agent-rate-limit:` / `agent-dependency-blocked` rows

     Their next run misses the cache once.
  2. Steps whose task prompt file changes: `generate_children`, `generate_required_children`, `generate_optional_children`. The task prompt contents are hashed (`AgentRunner` 594 → 661). Each misses once.
- **No other change.** `PromptBuilder` text is added by the executors and is not hashed (`AgentRunner` 586-594). The order of agent entries never entered the hash.

## Tests

### Worker (`lambda/tests/TaskBoard.Worker.Tests/`)

- **Delete** `Processing/CommentRouterTests.cs` and the retention tests in `WorkflowConfigValidatorTests.cs` (around 2514-2606).
- **New `Clients/PgCardEventsTests.cs`** (real DB; returns early without one, like `DbBoardClientTests`):
  - append order
  - replace moves the entry to the bottom and keeps one row
  - a card from another project → `KeyNotFoundException`
  - `Data` round-trip
  - cascade on card delete
- **`Clients/DbBoardClientTests.cs`:** replace `Comments_UpsertByMarker_Append_DeleteByMarker` (123-140) with an `AddCommentAsync` + `GetCardCommentsAsync` test.
- **Swap comment assertions for event assertions.** Change `boardClient.Received().AppendAgentCommentAsync(... Contains("kind:X") ...)` and `GetCardCommentsAsync` stubs with marker bodies to a substituted `ICardEvents`: `Received().AddAsync(Arg.Is<CardEvent>(e => e.Kind == …))` and `ListAsync` returns. Files:
  - `AgentRunnerTests`, `AgentRunnerDesignTests`, `EstimationTests`
  - `Processing/AgentRunnerGateCheckTests`: the gate retry count now comes from `ListAsync`.
  - `AgentRunnerOptionalStepsTests`, `AgentRunnerRateLimitTests`, `AgentRunnerRerunRedesignTests`, `AgentRunnerMergeStepTests`, `AgentRunnerShutdownTests`
  - `CandidateExecutorFlowTests`, `CandidateExecutorSlotsTests`, `CandidateExecutorEvaluatorPromptTests`
  - `CandidateLoserNonLeakageTests`: candidate events must stay out of Agent History.
  - `CompletionRunnerTests`, `DependencyGuardTests`, `MergeRunnerTests`, `TransitionExecutorTests`
  - `UpdateFileProcessorTests`: dedupe via events.
  - `DiagnoseRunnerTests`: the fake boards at 105-107 and 485 drop the deleted members; assert no event is added with `recordSideEffects:false`.
  - `RerunCacheGateTests`: the filter test becomes "all comments are hashed".
  - `PromptContentTests`: rewrite the 247 message; add "no step prompt mentions `aiboard-log`".
  - `StepLoopRunnerTests` 445: read events, not comments.
- **Hand-written `ITaskBoardClient` fakes** (`CandidateExecutor*Tests`, `CandidateLoserNonLeakageTests`): delete the removed members.
- **`TaskFileManagerTests`:** rebuild on `(comments, events)` inputs. Add one golden test: the same history gives the same file text as the pre-B3 builder. Capture the expected string from the current code before changing it.

### API (`lambda/tests/TaskBoard.Api.Tests/ApiTests.cs`)

- The `Detail` record uses `History`.
- Delete the forged-marker 400 (262).
- 268 becomes `("owner@example.com", "Looks good", "comment", false)`.
- 274-284: write an event through `PgCardEvents` (kind `step`, step `qa`). Assert that `History` is `[comment, event]` in time order, with `kind`/`step` passed through and `IsAgent = [false, true]`.
- New: a comment containing an HTML comment posts fine and comes back as a human entry.
- Questions: an answer text containing `<!--` is accepted and quoted, not rejected.

### Playwright (`web/e2e/`)

- **`fixtures.ts`:**
  - `comment(cardId, body, author = "owner@example.com")` writes human comments (no `author_kind`).
  - New `event(cardId, kind, body, { step?, state?, outcome? })` inserts into `card_event` with author `aiboard-agent`.
  - `comments()` drops `author_kind`.
- **Specs:**
  - `ticket.spec.ts` (6, 41, 51, 60, 70), `steps.spec.ts` (195, 207): `seed.comment(id, "<!-- aiboard-log kind:K step:S -->\n…")` becomes `seed.event(id, "K", "…", { step: "S" })`.
  - The injection test (41-44): the event body is `All good <img …> <!-- hidden -->`; assert the verdict shows `<!-- hidden -->` verbatim.
  - `questions.spec.ts:60-61`, `steps.spec.ts:122-123`: assert the comment exists with the owner as author; `author_kind` no longer exists.
  - `questions.spec.ts:120-133`: rename to "agent text in a question is quoted in the owner's answer". Use `<!-- hidden -->`; assert the `> ` quoting and the quoted label; drop the neutralise assertions.
- **New `history.spec.ts`:**
  - **History looks the same.** Seed `step create_design` event → human comment → `gate` event → `cache_hit` event. Titles in order: `Step: create design`, `Comment`, `Gate check`, `Reused earlier result: …`, with `h-agent`/`h-human` classes. Take a screenshot to `test-results/screens/`.
  - **Keyboard.** A long agent entry expands with Tab + Enter on its summary.
  - **axe in light and dark** (`emulateMedia({ colorScheme: "dark" })`) on that ticket.
  - **`@phone`:** no sideways scroll on the history.
- **Proof for the owner:** a before/after screenshot of one real dev-board card. Take it before running V34 and again after, then compare.

## Docs

- **`memory-bank/systemPatterns.md`:**
  - Multi-step section (49-50): step and run "comments" become `card_event` events.
  - Rerun cache (56): "comments (conversation only)".
  - `ITaskBoardClient` list (104): replace the upsert line; add `ICardEvents`.
  - DB board (108): V34 `card_event`; delete the `author_kind` and marker-upsert facts.
  - Web API (112): `History` and the merged timeline; delete the marker 400s and `Neutralise`.
  - Step loop (114): `step_loop` events.
  - Web UI (116): titles from the event kind.
  - `DependencyGuard` (165): replace the blocked-comment marker with the `dependency_blocked` event (key).
  - `TaskFileManager` row (481).
  - `input_hash` (686).
- **`memory-bank/techContext.md`:** V34 in the migration chain.
- **`docs/WebBoard.md`:** the history section (events vs comments, one timeline).
- **`docs/RerunRedesign.md` comment sections (133-280):** describe the `card_event` kinds, replace keys and hashing; delete the marker grammar and the retention config.
- **`docs/CandidateEvaluation.md`** (40, 257, 268) and **`Agent.md`** (789, 799, 803): "event" instead of "aiboard-log comment".
- **`docs/Roadmap.md`:** mark B3 done after the proof.
- **No new `docs/` file,** so no README index change.

## Order of work

Two executors. Step 0 runs first because the worker compiles against its types.

**Step 0 (Executor A):**
- V34 (apply with `docker compose run --rm migrate`).
- `TaskBoard.Board/Events/*`.
- The `ITaskBoardClient`, `DbTaskBoardClient`, `DbBoardOptions` and `CardEffect` edits.
- Capture the `TaskFileManager` golden string from the current code and hand it to B.

Then, in parallel, with disjoint files:
- **Executor A (board, API, web, docs):**
  - `lambda/src/TaskBoard.Board/`, `lambda/src/TaskBoard.Api/`, `lambda/tests/TaskBoard.Api.Tests/`
  - `lambda/tests/TaskBoard.Worker.Tests/Clients/DbBoardClientTests.cs` and the new `PgCardEventsTests.cs`
  - `web/`, `db/migrations/V34__card_event.sql`
  - `docs/` (except `docs/plans/`), `Agent.md`, `memory-bank/`
- **Executor B (worker):** `lambda/src/TaskBoard.Worker/`, `lambda/tests/TaskBoard.Worker.Tests/` (except the two `Clients/` files above), `prompts/`.

Finish (B, after A): full `dotnet build` + `dotnet test` (worker and API), `npm run build`, `npm run test:e2e`, the proof grep, and the before/after screenshot.

**Model:** Sonnet for both. The work is a wide refactor with subtle points: hash parity, migration SQL with regex parsing, replace semantics, and the exact text of the comments file. Haiku would likely miss one; at most it could do the mechanical test-assertion swaps under Sonnet review.

## Risks

- **Comments-file drift changes what agents read.** The golden test pins the exact text. Events keep `author` = `AgentUser`, so the headers stay the same.
- **Migration regex misparses a marker.** The worst case is a wrong title on an old entry. Check: the count of agent comments before equals the `card_event` count after, plus the before/after screenshot. Dev data only.
- **`DROP COLUMN author_kind` is irreversible.** Every row left after the delete is human by construction, and nothing reads the column after B3; the proof grep catches stragglers.
- **Hidden marker readers.** The proof grep is over `lambda/ web/ prompts/`; the build catches removed members.
- **Merge order of equal timestamps.** Ties are broken as events, then comments, then id. Old rows keep their `created_at_utc`, so the order matches.
- **Gate retry cap.** It now counts events. Old gate ERROR comments are converted with `state`/`outcome`, so the count carries over.
- **B2 churn.** If B2 hasn't landed, Program.cs and the test fakes conflict. Start B3 only after B2's build is green.

## Owner decisions (defaults chosen; say if you want otherwise)

1. **Convert existing agent comments to events in V34.** Default: yes. Old cards keep their history, and V34 is the single place the old marker text survives. The alternative is deleting them: a simpler migration, but old cards lose their run log.
2. **Drop `board_comment.author_kind`.** Default: yes. The table now says who wrote a row, so the column is redundant.
3. **One progress entry per parent story.** `TransitionExecutor` and `CompletionRunner` both write `completion_progress`. Default: yes; today they can leave two separate progress comments.

## Decisions from the plan review (binding; they override anything above)

1. **Marker-less agent rows in V34.** The DB client never stored upsert markers, so classify agent rows that don't start with `<!-- aiboard-log` by body:
   - `^Child task #\d+ complete\. Progress:` or `^All \d+ child tasks complete` → `completion_progress`
   - `created #\d+: ` → `created_ticket_dedupe` (no replace key)
   - anything else → `run`

   The legacy-marker rules for `children-progress`, `agent-rate-limit` and `agent-dependency-blocked` can stay as harmless extra matches.
   - The cache hash exceptions also cover created-ticket rows.
   - These rows move from "Reviewer Directives" to "Agent History" in the comments file. That is an intended fix, an exception to "byte for byte".
   - The web gets titles for the new kinds ("Progress", "Created tickets", "Run note"); old "Agent note" titles may change for those rows. State this in Goal.
2. **Gate retry cap.** Today the cap never fires because `state:"…"` is quoted. The new rule counts gate ERROR events for the state since the last non-ERROR gate event for that state (consecutive, not lifetime). Add a test using a state name with a space. Old converted events count under the same rule.
3. **Step −1 (before V34):**
   - Take the "before" screenshot of a real dev-board card.
   - Record `SELECT count(*) FROM board_comment WHERE author_kind='agent'`.
   - `docker compose exec postgres pg_dump -U aiboard -t board_comment aiboard > <scratchpad>/board_comment.before.sql` (not in the repo).
   - Dry-run the conversion SQL inside `BEGIN … ROLLBACK` and check the counts per kind before writing V34.
4. **Dedupe sentence:** remove "The orchestrator also skips a slug it already created for this card" from the `generate_*children` prompts. Structured generation does not write the dedupe event. Behaviour is unchanged.
5. `HasCreatedTicketAsync` matches `Kind == created_ticket_dedupe && Data["slug"] == slug`. It lists events once per `ProcessUpdatesAsync` call.
6. **Executor A's tests in `TaskBoard.Worker.Tests`** (`DbBoardClientTests`, `PgCardEventsTests`) run only at Finish. A verifies with `dotnet build lambda/src/TaskBoard.Board lambda/src/TaskBoard.Api` plus the API tests.
7. **Golden fixture.** Step 0 writes `lambda/tests/TaskBoard.Worker.Tests/Fixtures/comments-file.golden.md` from today's code, plus a fixture input list in the same folder. The inputs: a human comment with `<!-- x -->`, step, gate, cache_hit and candidate (dropped) entries, a replaced notice, a `<details>` log block, and an entry that is empty after stripping. B's new code must reproduce it, except the documented changes from items 1 and 11.
8. **`TransitionExecutor`:** the recursive call at about line 273 also passes `cardEvents`.
9. **Replace keys** are per card, as today. `created_ticket_dedupe` now dedupes on the DB board: an intended fix.
10. **Playwright masquerade tests:**
    - A human comment starting with `<!-- aiboard-log kind:step step:qa -->` renders as a human "Comment" with its text verbatim and never becomes the verdict.
    - An event whose body starts with that marker keeps its typed title and shows the text verbatim.
11. **Hiding channel:** the comments file stops stripping HTML comments from human comments (Reviewer Directives keep them verbatim). The cache hash is unchanged; the file text changes for agents (an intended fix). Agent event bodies keep the current stripping.
12. A DI test checks that `ICardEvents` resolves to `PgCardEvents` in the worker's service collection. `NullCardEvents` is test-only, in the test project.
13. **Proof grep** adds `CommentAuthorKind|CommentKind|IsCandidateOrEvaluatorAudit|ContainsAgentMarker|HasCreatedTicketMarker` and also covers `Agent.md`, `docs` and `memory-bank` (excluding `docs/plans` and `docs/Roadmap.md`). Allowed residue: V27 and V34.
14. V34 strips a leading marker only when it matches `^\s*<!--\s*aiboard-log\s`.
15. `StepLoopRunner` takes `ICardEvents` as its last constructor parameter, after `leaseOverride`.
16. **Namespace and wiring:**
    - New types live in the `TaskBoard.Board.Events` namespace.
    - `ListAsync` joins `board_card` on `project_id`.
    - The API builds `PgCardEvents` with the project only.
17. V34 converts evaluator rows to `candidate`, not `run`.

# Phase 2B · B5: Typed card data

Roadmap row B5. Planned against the post-B4 tree: the Postgres board is the only board (B2), the run log is `card_event` rows (B3, V34), and "working" is the live claim, not a column (B4, V35). Next free migration: **V36**. Line numbers are from the current tree; B2–B4 edit some of these files, so find the code by symbol.

## Goal and proof

- Agent output about a card (design, reviews, estimate notes) lives in a new `card_section` table, one row per section. `board_card.body` holds only what the owner wrote (the brief). No HTML markers in card text.
- Card type, priority and estimate are `board_card` columns. No `type:*` labels; no `priority`/`estimate` keys in `fields`.
- Each step declares the section it writes (`section`, default its name) and the sections it reads (`reads`, default "everything visible"). The rerun cache hashes the brief, type, human comments and the **read** sections only.
- The owner can edit a section in the web UI.
- **Proof (automated, real DB):** `TypedCardDataProofTests.DesignEdit_RerunsExactlyTheStepsThatReadIt`. Four design steps plus a gate. After an owner edit of `design`:
  - `review_related_tickets` (does not read design): cache hit.
  - `create_design` (writes design): cache hit; the owner's text stays.
  - `review_design_conflicts`, `estimate_ticket` (read design): run again.
  - gate: runs again.
  The test prints a per-run hit/miss table.
- **Owner proof (manual):** on the dev board, open a **Designed** card, edit **Design**, save. Screenshot the section with "Edited by you". Then run the proof test and read the table.
- Proof grep, expected to return only `type:` refusal code and its tests (validator, `DbTaskBoardClient`, API create):
  ```
  git grep -nE "managed-section|step-section|open-questions-start|resolved-decisions-start|DescriptionWriter|CardDescriptionParser|ComputeSectionHash|SectionHashDiagnostic|UpdateCardBodyAsync|UpdateCardBodyFromTaskFile|LabelPrefix|CardTypeField|PriorityFieldName|WritesDescriptionSection|type:(story|task|epic)" -- lambda/src lambda/tests web/src web/e2e prompts "workflow*.json"
  ```
- `dotnet test` (worker and API), `npm run build`, `npm run test:e2e` pass.

## What exists today (evidence)

### Where card data lives

| Data | Storage today | Evidence |
|---|---|---|
| Owner brief | `board_card.body`, everything before `<!-- aiboard:managed-section-start -->` | `RerunCacheGate.ExtractOperatorAuthoredPortion` 266-271 |
| Agent sections | Same `body`, `<!-- step-section:{step} -->…<!-- /step-section:{step} -->` blocks inside the managed block, keyed by **step name**; open questions / resolved decisions in marker-wrapped subsections | `DescriptionWriter.cs` (whole file); `BuildSection` 209-259 |
| Legacy section path | Agent edits its task file; the worker copies the task-file body back to `board_card.body` when `section_update` is null | `AgentRunner.cs` 956-964 → `UpdateCardBodyFromTaskFileAsync` 3291-3310 |
| Dead code | `PostProcessAsync` (3172, no callers); `CardDescriptionParser` (tests only); role `sections` (read nowhere; only a comment at `WorkflowConfigValidator.cs:366`) | grep |
| Card type | Label `type:{key}` (`CardTypeDefinition.LabelPrefix`, default `"type"`), or a field named by `cardTypeField` | `WorkflowConfig.cs:68-71, 117-119`; `UpdateFileProcessor.cs` 386-395, 711-760, 795-803; `DbTaskBoardClient.cs` 121-124 |
| Priority | `fields.priority` (jsonb); key named by `polling.priorityFieldName` | `CardSelector.cs` 113-141; web `board.ts:207` |
| Estimate | `fields.Estimate` (name from `estimation.fieldName`, default `"Estimate"`), written by `setField {{estimation}}`, summed by `updateParentSum`, front matter `estimate:` on generated children | `TransitionExecutor.cs` 66-73, 100-169; `UpdateFileProcessor.cs` 380-384; `WorkflowConfig.cs:82-86` |
| Metadata | `DbTaskBoardClient.ReadCard` flattens `fields` + `issueNumber` + `parentCardId` into `BoardCard.Metadata` (case-insensitive) | `DbTaskBoardClient.cs` 236-247 |
| Filters | `label` exists/notExists, `field` equals/…, `assignee` | `CardFilterEvaluator.cs` 26-90; `workflow.story-decomposition.example.json` filters on `type:story`/`type:task` labels |

### How agents see and write it

- Task file `.aiboard/tasks/{id}-{slug}.md` = front matter (`id`, `title`, `list`, `list_id`) + the **whole** body, managed block included (`TaskFileManager.BuildTaskFileContent` 56-91). Written once per run (`AgentRunner.cs` ~327) and by the step loop (`StepLoopRunner.cs:327`).
- Agents write their section through `section_update` (strategy `leave|replace|append_with_revision_notes`, `content`, `open_questions`, `resolved_decisions`; `AgentSchemas`, `IAgentExecutor.cs` 120-133). The wire contract stays as is in B5.
- `{TaskBody}` in gate and optional-step prompts = the in-process body with managed sections (`AgentRunner.cs:1969`, 2423).
- Prompts still tell several agents to write into the task file: `prompts/states/ready_for_design.md` 1, 29; `steps/review_related_tickets.md` 21; `steps/review_design_conflicts.md` 15; `steps/code_review.md` 33; `states/ready_for_test.md` 60; `board_analyst.md` 18, 24; "Use the task file for content that should appear on the ticket" in `senior_engineer.md` 52, `code_reviewer.md` 20, `qa.md` 56.
- `StubAgentExecutor` appends `## Technical Design` to the task file (31-48); that is where the repeated stub text on dev cards 23 and 80 comes from.
- Candidate evaluator (discard mode) reads each candidate's task file as its "card body" (`CandidateExecutor.cs` 999-1027).

### Rerun cache today

- Input hash (`RerunHashBuilder.ComputeInputHash` 34-71): operator prefix of body + non-agent comments + `section_output_hash` of **earlier steps of the same state** (`AgentRunner.cs` 648-655) + step config JSON + system prompt + task prompt.
- Hit also needs the step's own section hash to equal the prior run's (`RerunCacheGate.cs` 100-107). An owner edit of a step's own section re-runs that step, which may overwrite the edit.
- Gate: same, with the hashes of all the state's step sections (`AgentRunner.cs` 2076-2083) and the resolved gate prompt.
- Not cached: `producesContract` / `producesFixes` steps (`AgentRunner.cs:623`), optional steps, the step loop.
- Gaps: sections written in **other** states (the design, for code review) are never hashed. The title is not hashed.

### Dev DB (2026-12-07)

| Card | Project | Labels | Fields | Body |
|---|---|---|---|---|
| 23 | e2e-demo | — | `priority: P1` | brief + 4× stub "Technical Design" (legacy path) |
| 37 | e2e-demo | `type:story` | — | brief |
| 38, 39, 41, 42 | e2e-demo | `type:task` | — | empty |
| 40 | e2e-demo | `type:task` | `priority: P0` | brief |
| 80 | phase1-demo | `type:task` | — | brief + 8× stub text |
| 399 | proof | `type:task` | — | brief + managed block: `create_design` (with resolved decisions), `write_contract` (placeholder) |

Postgres 17. A generated column can't use `convert_to` (not immutable; checked), so the section hash is set by a trigger.

## Design

### Words

- **Brief**: `board_card.body`. Only people write it.
- **Section**: one `card_section` row. Key = the step's `section` (default: the step name; optional steps: `optional:{name}`). Title = key prettified (`design` → "Design").
- **Plan**: the contract. It is already typed (`task_step`, V28). B5 adds nothing for it.

### V36: `db/migrations/V36__typed_card_data.sql`

```sql
-- B5: type, priority and estimate become columns; agent sections leave the description.
ALTER TABLE board_card
    ADD COLUMN card_type TEXT NOT NULL DEFAULT 'task' CHECK (card_type ~ '^[a-z][a-z0-9_-]{0,31}$'),
    ADD COLUMN priority  TEXT NULL CHECK (priority ~ '^P[0-9]$'),
    ADD COLUMN estimate  NUMERIC(8,2) NULL CHECK (estimate >= 0);

CREATE TABLE card_section (
    card_id        BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    section_key    TEXT NOT NULL CHECK (section_key ~ '^(optional:)?[a-z][a-z0-9_-]{0,62}$'),
    content        TEXT NOT NULL CHECK (content <> '' AND length(content) <= 100000),
    content_hash   TEXT NOT NULL,                     -- sha256 hex of UTF-8 content; set by trigger
    position       INT  NOT NULL,                     -- first-write order
    updated_by     TEXT NOT NULL,                     -- agent display name or owner email
    updated_kind   TEXT NOT NULL CHECK (updated_kind IN ('agent','owner')),
    source_step    TEXT NULL,
    source_run_id  TEXT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at_utc TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (card_id, section_key)
);

CREATE FUNCTION card_section_hash() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.content_hash := encode(sha256(convert_to(NEW.content, 'UTF8')), 'hex');
    RETURN NEW;
END $$;
CREATE TRIGGER card_section_hash BEFORE INSERT OR UPDATE OF content ON card_section
    FOR EACH ROW EXECUTE FUNCTION card_section_hash();
```

**Data conversion (same file):**
1. `card_type` = the first label matching `^type:[a-z][a-z0-9_-]{0,31}$` (lower-cased suffix); else a `fields` key `type` (any case) whose lower-cased value matches; else the default `task`. Then remove every `type:*` label.
2. `priority` = `upper(value)` of a `fields` key `priority` (any case) matching `^P[0-9]$`. `estimate` = a `fields` key `estimate` (any case) matching `^[0-9]+(\.[0-9]+)?$`. Then drop the keys `priority`, `estimate`, `type` (any case) from `fields`. Invalid values are dropped; Step −1 lists them.
3. Sections, for bodies containing the start marker:
   - `regexp_matches(body, '<!-- step-section:([^ >]+) -->\n(.*?)\n?<!-- /step-section:\1 -->', 'g') WITH ORDINALITY`.
   - Key: `create_design` → `design`; else the step name.
   - Content: drop the four `open-questions`/`resolved-decisions` marker lines (keep their `###` text); drop a first line equal to `## ` + `initcap(replace(step,'_',' '))`; trim.
   - Skip sections whose content is then `_No durable section update from this step._`.
   - `position` = ordinality − 1; `updated_by` = `'migration'`; `updated_kind` = `'agent'`; `source_step` = the step name.
   - Body = everything outside the managed block, trimmed at the end.
4. Legacy stub text in bodies (cards 23, 80) stays in the brief. It was never in a managed block.

Workers stopped while V36 runs (as for V35).

### Board library (`lambda/src/TaskBoard.Board/`)

- **`Clients/CardFields.cs`** (new, `TaskBoard.Worker.Clients` namespace like its neighbours): `Type = "type"`, `Priority = "priority"`, `Estimate = "estimate"`, `IsTyped(name)` (case-insensitive). `ParsePriority`, `ParseEstimate` (invariant culture, ≥ 0), `ParseType` (regex above); each throws `ArgumentException` with a plain message.
- **`Clients/ITaskBoardClient.cs`:**
  - `BoardCard` gets trailing `string CardType = "task", string? Priority = null, decimal? Estimate = null` (after B4's members).
  - `CreateCardRequest.CardType` is the type key (`"task"`), not a label.
  - Delete `UpdateCardBodyAsync`. Only people write the brief (Step 0 keeps it `[Obsolete]`; see Order of work).
- **`Clients/Db/DbTaskBoardClient.cs`:**
  - `CardColumns` adds `card_type, priority, estimate`. `ReadCard` fills the typed members **and** puts `type`, `priority`, `estimate` (invariant strings, when non-null) into `Metadata`. Field filters, `copyFields`, `updateParentSum` and `DiagnoseRunner` keep working through `Metadata` unchanged.
  - `SetFieldAsync`/`ClearFieldAsync`: a typed name (any case) updates its column after parsing; other names go to `fields` as today. Clearing `type` sets `task`.
  - `CreateCardAsync`: `CardType` → `card_type`; typed keys in `FieldValues` → columns (`CardType` wins over a `type` key); the rest → `fields`.
  - `AddLabelAsync`, and labels in `CreateCardAsync`: a label starting `type:` → `ArgumentException("Card type is a field now: set 'type'.")`.
- **`Sections/` (new, namespace `TaskBoard.Board.Sections`):**
  - `CardSection(string Key, string Title, string Content, string ContentHash, int Position, string UpdatedBy, string UpdatedKind, string? SourceStep, DateTimeOffset UpdatedAt)`.
  - `SectionText`: `Canonicalize` (moved from `RerunHashBuilder`: CRLF→LF, NFC, trailing whitespace per line, one trailing newline), `Title(key)` (moved from `DescriptionWriter.PrettifyStepName`, drops `optional:`), `MaxLength = 100_000`.
  - `ICardSections`:
    - `ListAsync(string cardId, ct)` → ordered by `position`.
    - `ListForCardsAsync(IReadOnlyCollection<string> cardIds, ct)` → by card id.
    - `WriteAgentAsync(cardId, key, content, author, sourceStep, runId, ct)` → `CardSection`. Upsert: insert with `position = coalesce(max+1, 0)`; update keeps `position`. Content canonicalized; over the cap → truncated with a trailing `…(truncated)` line and a warning.
  - `PgCardSections : ICardSections` (every query joins `board_card` on `project_id`, like `PgCardEvents`). Extra, API only: `WriteOwnerAsync(cardId, key, content, baseHash, user, ct)` → `OwnerEdit { Saved, Unchanged, NotFound, Stale, Working }`.
    - One `UPDATE … SET content, updated_by, updated_kind='owner', updated_at_utc=now() WHERE card_id=$1 AND section_key=$2 AND content_hash=$3 AND EXISTS (card in project AND NOT <B4 working rule>) RETURNING …`.
    - 0 rows → one SELECT tells `NotFound` / `Working` / `Stale`. Canonical content equal to the stored content → `Unchanged`, no write.
  - Owners edit existing sections only; they don't create or delete them (deferred).

### Worker (`lambda/src/TaskBoard.Worker/`)

**Workflow model (`Models/WorkflowConfig.cs`):**
- `WorkflowStep`: add `string? Section = null`, `List<string>? Reads = null`; rename `WritesDescriptionSection` → `WritesSection`. Helper `SectionKey => WritesSection == false ? null : Section ?? Name`.
- `OptionalStepDefinition`: rename to `WritesSection`. Key stays `optional:{Name}`.
- `CardTypeDefinition`: delete `LabelPrefix`. `WorkflowConfig`: delete `CardTypeField`. `PollingConfig`: delete `PriorityFieldName`. `EstimationConfig`: delete `FieldName` (and the `EstimationFieldName` prompt key, `AgentRunner.cs:460`; no prompt uses it).
- `WorkflowRole.Sections` becomes `List<string>? Sections = null` and is ignored. Removing the parameter would touch 279 test constructors; deferred.

**Validator (`Models/WorkflowConfigValidator.cs`):**
- Each main step's `SectionKey` matches `^[a-z][a-z0-9_-]{0,62}$` ("set `section` explicitly" when the step name doesn't).
- No two main steps in the workflow share a `SectionKey`.
- `section` with `writesSection: false` → error.
- Each `reads` entry is a `SectionKey` of some main step or `optional:{name}` of some optional step. A step may not read its own key.
- A `label` filter, `addLabel` or `removeLabel` with a value starting `type:` → `"Card type is a field now. Use { \"type\": \"field\", \"field\": \"type\", … }."`
- Card type keys match the `card_type` regex.
- Delete the label/field discriminator check (421-430) and the `priorityFieldName` check (843-846).

**Which sections a step sees (`Processing/SectionReads.cs`, new, pure):**
- `Resolve(WorkflowConfig, WorkflowState, int stepIndex) → SectionView(string? OwnKey, IReadOnlySet<string>? Declared, IReadOnlySet<string> Excluded)`.
- Explicit `reads`: visible = `reads` ∪ own key.
- No `reads` (default, conservative): visible = every section on the card except those written by **later** main steps of this state and by this state's optional steps. Re-running a state then hashes the same set as the first run.
- Hashed = visible minus the own key.

**Rerun cache (`RerunCacheGate`, `RerunHashBuilder`):**
- `InputHashInputs(string Brief, IReadOnlyList<string> Comments, IReadOnlyList<(string Key, string? Hash)> Sections, string StepConfigJson, string SystemPrompt, string TaskPrompt)`.
  - `Brief` = title + `\n` + type + `\n` + body.
  - `Sections` sorted by key, rendered `key=hash` or `key=absent`. Declared keys with no row are hashed as `absent`, so a later write invalidates.
  - Comments: every human comment (post-B3: all `board_comment` rows), in id order.
  - The hash text starts with `v2\n`.
- `EvaluateAsync(cardId, inputs, ownKey, ownSection, state, step, ct)`: hit iff a prior COMPLETE exists, the input hashes are equal, and (`prior.SectionOutputHash is null` **or** the own section still exists).
  - An owner edit of a step's own section does not re-run it. Readers re-run.
  - Deleting a section the step wrote re-runs it.
  - A step that returned `leave` on its first run (no section) can still hit; the placeholder coercion is gone.
- `SerializeStepConfig`: `section` = `SectionKey`, `reads` (null vs list kept distinct), `writesSection`; drop `writesDescriptionSection`.
- Gate: hashed sections = the keys of this state's main steps that exist, plus everything else already present in the resolved prompt via `{TaskBody}`.
- Priority and estimate are not hashed: agents don't see them, and reprioritising must not re-run work. Type is hashed: it is in the task file.
- Delete `ComputeSectionHash`, `SectionHashDiagnostic*`, `ExtractOperatorAuthoredPortion`, `AgentRunner.SurfaceSectionDiagnosticAsync` (3478) and its `card_event` call.

**Agent runner (`Processing/AgentRunner.cs`):**
- Constructor: add `ICardSections? cardSections = null` as the last parameter. Null = no sections (tests only; a DI test asserts `PgCardSections` is registered, as in B3 decision 12).
- Run start: load the target's sections and the context cards' sections (`ListForCardsAsync`). Replace `currentBody` (472) with an in-process `Dictionary<string, CardSection>` updated after each write.
- Task files: initial write renders all sections. **Before each step that runs** (cache miss, all step shapes including candidates), rewrite the target's task file with that step's visible sections. Candidates copy `tasks/` from the canonical worktree after this.
- Section write (906-964): on a miss, `replace`/`append_with_revision_notes` with an own key → `WriteAgentAsync(content = SectionContent.Build(update))`; `leave` → no write. `sectionOutputHash` = own section's `ContentHash` (or null) after the step. A cache hit records the current own hash.
- Delete the legacy task-file sync (956-964, `UpdateCardBodyFromTaskFileAsync` 3291-3310) and the dead `PostProcessAsync` (3172).
- Task-file edits are ignored. After each step, if the target task file differs from what was written, log a warning and add a `run` event (outcome `warning`): `"The agent edited its task file; that file is read-only and the change was dropped. Sections change only through section_update."`
- `{TaskBody}` (1969) and optional steps (2423) use `CardDocument.Render(card, sections)`.
- Optional steps (2508-2535): same write path, key `optional:{name}`.
- Cross-references: parse the brief **and** all section contents for `#N` (the design mentions tickets).
- Gate upstream hashes (2076-2083): from the dictionary.

**Rendering:**
- `Processing/SectionContent.cs` (replaces `DescriptionWriter`): `Build(SectionUpdate)` = content + optional `### Open Questions` / `### Resolved Decisions` bullet lists. LF only, no markers, no auto heading.
- `Processing/CardDocument.cs`: `Render(BoardCard, IEnumerable<CardSection>)` = brief, then each section as `## {Title}` + content. When the content already starts with a heading, `## {Title}` is still written (the title names the section; the agent's heading is its content).
- `TaskFileManager.BuildTaskFileContent(card, listName, sections, …)`: front matter adds `type: {card.CardType}`; body = `CardDocument.Render`. `WriteAllTaskFilesAsync` takes `IReadOnlyDictionary<string, IReadOnlyList<CardSection>>`; new `WriteTaskFileAsync` for the per-step rewrite. Delete `StripAnnotations`, `TrimToSummary` (only the deleted sync used them). Keep `ExtractBodyFromTaskFile` (task-file snapshot, `AgentRunner.cs` 1091-1097).
- Delete `DescriptionWriter.cs`, `CardDescriptionParser.cs`.

**Other worker code:**
- `StepLoopRunner` (327): pass the card's sections (all visible; the step loop is not cached).
- `CandidateExecutor`: `AppendDiscardCandidateOutputs` shows the candidate's `Section` content (built with `SectionContent.Build`) instead of its task file. `PromoteDiscardWinnerArtifacts` stops mirroring `tasks/` (still mirrors `updates/`).
- `UpdateFileProcessor`: `CardType` = type key; front matter `estimate` → `FieldValues["estimate"]`; delete `BuildTypeLabel`, the `CardTypeField` branch (386-395) and the label lookup (734-745). The parent type for `allowedChildren` = `parentCard.CardType`.
- `CardSelector.GetPriorityRank`: `card.Priority` against `polling.priorityOrder`.
- `TransitionExecutor`: no change (field names route in the client). Templates in repo workflows use lower-case `estimate`.
- `StubAgentExecutor`: return `Section: new SectionUpdate(Replace, DesignContent)`; stop editing the task file. `DesignContent` drops its `## Technical Design` heading.
- `PromptBuilder.AppendSharedSections`: add "The task file is READ-ONLY. Your section changes only through `section_update`." (PromptBuilder text is not hashed.)
- `DiagnoseRunner`: print `Type`, `Priority`, `Estimate` lines; no other change.
- `Program.cs`: register `ICardSections` → `PgCardSections` (project from `DbBoard:Project`).

### Prompts (`prompts/`)

- `_partials/section_update_contract.md`, `senior_engineer.md`, `code_reviewer.md`, `qa.md`, `estimator.md`, `specialist_reviewer.md`, `senior_specialist_reviewer.md`:
  - "Your section is shown in the task file under its title. The owner may have edited it; keep the owner's changes unless a comment says otherwise."
  - "The task file is read-only." Delete "Use the task file for content that should appear on the ticket."
- `states/ready_for_design.md`: the design goes in `section_update.content` (strategy `replace`), same headings. Drop the `<details>` wrapping (the board shows plain text).
- `steps/review_related_tickets.md`, `steps/review_design_conflicts.md`, `steps/code_review.md`, `states/ready_for_test.md`, `board_analyst.md`: "write findings into the task file under X" → "put findings in `section_update.content`".
- `steps/write_contract.md`, `run_step.md`, `review_steps.md`: "the design is in the task file under **Design**".
- Each changed task prompt misses the cache once (its text is hashed). It misses anyway (v2).

### Workflow files

- **All four:** delete role `sections`, `cardTypes.*.labelPrefix`, `polling.priorityFieldName`, `estimation.fieldName`; `setField`/`updateParentSum` field `Estimate` → `estimate`.
- **`workflow.steps.json`:** `create_design` `"section": "design"`; `write_contract` and `code_review` `"reads": ["design"]` (they stay uncached; `reads` limits what their task file shows).
- **`workflow.classic.json` → Ready for Design:**
  - `review_related_tickets` `"reads": []`
  - `create_design` `"section": "design", "reads": ["review_related_tickets"]`
  - `review_design_conflicts` `"reads": ["design", "review_related_tickets"]`
  - `estimate_ticket` `"reads": ["design"]`
  - Ready for Implementation and Ready for Test: `"reads": ["design"]` on `implement`, `code_review`, `qa_validation`.
- **`workflow.story-decomposition.example.json`:** same design-state reads; the `type:story`/`type:task` label filters → `{ "type": "field", "field": "type", "operator": "equals", "value": "story" }`. Update `_comment`.
- **`workflow.simple.example.json`:** `create_design` `"section": "design"`.

### API (`lambda/src/TaskBoard.Api/`)

- **`Board/BoardApi.cs`:**
  - `CardSummaryDto` gets trailing `string Type = "task", string? Priority = null, decimal? Estimate = null`. `Summary()` also hides `type`/`priority`/`estimate` from `Fields`.
  - `CardDetailDto` gets `IReadOnlyList<SectionDto> Sections`, with `SectionDto(string Key, string Title, string Content, string ContentHash, string UpdatedBy, string UpdatedKind, DateTimeOffset UpdatedAt)`. `Body` is the brief.
  - `CreateCardBody` gets `string? Type, string? Priority`.
    - `Type` must be a `cardTypes` key when the workflow declares any; default `task`.
    - A `type:` label → 400. An invalid priority → 400 with the parse message.
  - New `PUT /api/projects/{p}/cards/{id}/sections/{key}` body `{ content, baseHash }`:
    - 400: empty content, over 100 000 chars, or containing `aiboard-log` (if B3 kept that rule).
    - `Saved` → 200 with the new `SectionDto`; `Unchanged` → 200; `NotFound` → 404; `Stale` → 409 `"This section changed since you opened it. Reload to see the latest text."`; `Working` → 409 (B4 message).
- **`Board/WorkflowColumns.cs`:** also read `cardTypes` keys (`CardTypes` property, empty when absent).
- **`Program.cs`:** register `PgCardSections` per request like `PgStepStore`.

### Web (`web/src/`)

- **`api.ts`:** `CardSummary.type: string; priority: string | null; estimate: number | null`. `CardDetail.sections: Section[]`. `api.editSection(project, id, key, content, baseHash)`. `createCard` sends `type` instead of `labels`.
- **`board.ts`:** `isStory`/`isEpic`/`kindOf` use `card.type`; `rankForOwner` uses `card.priority`.
- **`Home.tsx:125`:** create sends `{ title, body, type: kind }`.
- **New `Sections.tsx`:**
  - One `<details>` per section, in order, under a "Card sections" heading, placed **above** the decision box. Evidence comes before the question.
  - `design` is open when the card is in **Designed**; others start closed.
  - Each shows: title; meta line `Written by {updatedBy} · {time}` or `Edited by {you|name} · {time}` for `owner`; content as plain text (`pre-wrap`; no HTML or markdown rendering, same rule as agent text).
  - **Edit** button → labelled `<textarea>` (`Edit {title}`), **Save** / **Cancel**. Save sends `baseHash`. A 409 or 400 shows its message in the existing `role="alert"`. After save, reload; focus returns to the Edit button.
  - Edit is disabled with the B4 working note when `card.working`.
- **`Ticket.tsx`:** render `Sections`; the details summary at 193 becomes "Details: description and manual moves". Header shows priority and estimate chips when set (text, not color alone).
- **`styles.css`:** section meta and editor; light and dark tokens (D11).

## Tests

### Worker (`lambda/tests/TaskBoard.Worker.Tests/`)

- **New `Processing/TypedCardDataProofTests.cs`** (real DB; returns early without one, like the other DB tests):
  - Real `PgRunStore`, `PgCardSections`, `DbTaskBoardClient`, temp git repo, substitute executor.
  - Fixture config: classic's Ready for Design (4 steps, the reads above) + a gate.
  - The executor returns a fixed `replace` section per step and records step names.

  | Run | Change before it | Executor calls |
  |---|---|---|
  | 1 | — | all 4 + gate |
  | 2 | none | none |
  | 3 | owner edits `design` via `WriteOwnerAsync` | `review_design_conflicts`, `estimate_ticket`, gate. `design` still holds the owner's text |
  | 4 | priority P2 → P0 | none |
  | 5 | brief edited (SQL) | all 4 + gate |

  - Print the hit/miss table to test output.
- **`Processing/RerunHashBuilderTests.cs`:** rewrite for v2: sorted keys (input order does not matter), `absent` ≠ empty, title and type change the hash, priority is not an input, `Canonicalize` tests move to `SectionTextTests`.
- **`Processing/RerunCacheGateTests.cs`:** own section owner-edited → hit; own section deleted → miss; `leave` with no section → hit; read section changed → miss; unread section changed → hit; declared-but-absent then created → miss.
- **New `Processing/SectionReadsTests.cs`:** default excludes later main steps and same-state optional sections, includes other states'; explicit reads; own key visible, never hashed.
- **`Processing/AgentRunnerRerunRedesignTests.cs`:** an in-memory `ICardSections` test helper (`Helpers/InMemoryCardSections.cs`) replaces body-based setup.
  - `MultiStepState_StepASectionDrift_…` becomes `OwnerEditOfStepASection_StepAHits_StepBReruns`.
  - `GateCheck_TaskBody_*` assert `CardDocument.Render`.
  - `SectionUpdate_Suppressed_WhenWritesSectionIsFalse`.
  - New: per-step task file shows only visible sections; an agent task-file edit is dropped and logged as a warning event.
- **`Processing/DescriptionWriterTests.cs` → `SectionContentTests.cs`;** delete `CardDescriptionParserTests.cs`.
- **`TaskFileManagerTests.cs`:** rendering with sections, `type:` front matter, filtered view; delete the `StripAnnotations`/`TrimToSummary` tests.
- **`AgentRunnerTests.cs`, `AgentRunnerDesignTests.cs`, `AgentRunnerIntegrationTests.cs`, `EstimationTests.cs`:** replace `UpdateCardBodyAsync` expectations (21 sites) with section writes; the stub now returns a section.
- **`Processing/UpdateFileProcessorTests.cs`:** `CardType` is the key; `estimate` routed; parent type from `CardType`; no label/field discriminator cases.
- **`Processing/CardSelectorTests.cs`:** priority from `BoardCard.Priority`.
- **`Processing/CardFilterEvaluatorTests.cs`:** `field type equals story` passes via `Metadata`.
- **`Processing/CandidateExecutorEvaluatorPromptTests.cs`:** discard outputs show section content.
- **`WorkflowConfigValidatorTests.cs`:** each new rule; `type:` label filter → message; repo workflow files valid (extend B4's theory).
- **`PromptContentTests.cs`:** no prompt says to write into the task file (`"into the task file"`, `"Use the task file for content"`, `"update ONLY the file for this task"`).
- **DI test:** `ICardSections` resolves to `PgCardSections`.
- **Owned by A** (run at Finish): `Clients/DbBoardClientTests.cs` (typed read/write, `SetFieldAsync("Estimate","3")` → column, bad priority → `ArgumentException`, `type:` label refused, `Metadata` has typed keys, create with `CardType`); new `Clients/PgCardSectionsTests.cs` (upsert keeps position, hash = SHA-256 of UTF-8 content, owner edit outcomes incl. `Working` with a B4 claim, project scoping, cascade).

### API (`lambda/tests/TaskBoard.Api.Tests/ApiTests.cs`)

- Detail includes sections in order with hashes.
- `PUT` section: 200 + `owner` kind + user name; unchanged → 200, no write; stale hash → 409; working card → 409; unknown key or other project → 404; empty or oversize → 400.
- Create with `type: "story"`, `priority: "P1"` → summary shows them and `fields` does not; `type:story` label → 400; type not in `cardTypes` → 400; bad priority → 400.

### Playwright (`web/e2e/`)

- **`fixtures.ts`:** `seed.card(…, { type, priority, estimate })` writes columns (default `type: "task"`); new `seed.section(cardId, key, content, { kind, by })`.
- **`ticket.spec.ts`** 25, 81: `labels: ["type:story"]` → `type: "story"`.
- **New `sections.spec.ts`:**
  - **Design above the question.** A **Designed** card with a `design` section: the section is open and above the decision box. Screenshot to `test-results/screens/`.
  - **Edit and save.** Edit, change text, Save. The new text shows with "Edited by" and the DB row has `updated_kind = owner`.
  - **Stale.** Change the row via SQL after opening the editor; Save shows the 409 message in the alert; the text is kept in the box.
  - **Working.** With B4's `seed.claim`, Edit is disabled and the working note shows.
  - **Keyboard.** Tab to Edit, Enter, type, Tab to Save, Enter; focus returns to Edit.
  - **axe, light and dark,** with the editor open and closed.
  - **`@phone`:** a 300-character unbroken line wraps; no sideways scroll.
- **`home.spec.ts`:** a story card shows "Story"; priority ordering via the column.

## Docs

- **`memory-bank/systemPatterns.md`:**
  - DB board: V36 columns, `card_section`, `CardFields` routing, `Metadata` carries typed keys, `type:` labels refused.
  - Rerun cache: rewrite (v2 inputs, `SectionReads`, hit rule, owner edits).
  - Multi-step execution: sections, per-step task file, task file read-only.
  - Child generation, estimation, polling: typed columns; drop the label/field discriminator text.
  - Workflow schema: `section`, `reads`, `writesSection`; remove `labelPrefix`, `cardTypeField`, `priorityFieldName`, `estimation.fieldName`, role `sections`.
  - Web API and Web UI: sections endpoint and panel.
  - Component table: `CardDocument`, `SectionContent`, `SectionReads`, `PgCardSections`; delete `DescriptionWriter`.
- **`memory-bank/techContext.md`:** V36 in the chain; the rerun-cache decided item.
- **`docs/RerunRedesign.md`:** replace the description/managed-section narrative with sections + declared reads, and the "owner edit re-runs readers, not the writer" rule, with the proof table.
- **`docs/CardTypesAndGeneration.md`:** type is a column; filter on field `type`; no labels.
- **`docs/WebBoard.md`:** card sections panel and editing.
- **`Agent.md`, `Readme.md`:** workflow schema and config example (`section`/`reads`; removed keys).
- **`docs/Roadmap.md`:** mark B5 done after the proof.
- No new `docs/` file, so no README index change.

## Order of work

**Step −1 (A, before V36):**
- `SELECT version FROM flyway_schema_history ORDER BY installed_rank DESC LIMIT 1` = 35 (B4 applied). Workers stopped; no live claims.
- `pg_dump -t board_card` to the scratchpad (not the repo).
- Dry-run the V36 conversion inside `BEGIN … ROLLBACK`. Report per card: `card_type`, `priority`, `estimate`, dropped values, sections created (key, first 60 chars), and the new body length. Expect card 399 → one `design` section, body = the brief only.

**Step 0 (A):**
- V36 (`docker compose run --rm migrate`).
- `TaskBoard.Board`: `CardFields`, typed `BoardCard`, `DbTaskBoardClient` routing, `Sections/*`.
- Shims so the worker still builds until B finishes:
  - `UpdateCardBodyAsync` stays on the interface, `[Obsolete]`.
  - `CreateCardAsync` strips a leading `type:` from `CardType`.
- Verify: `dotnet build` of Board + Api; API tests.

Then, in parallel, with disjoint files:
- **Executor A (API, web, docs):**
  - `lambda/src/TaskBoard.Board/`, `lambda/src/TaskBoard.Api/`, `lambda/tests/TaskBoard.Api.Tests/`
  - `lambda/tests/TaskBoard.Worker.Tests/Clients/DbBoardClientTests.cs`, `Clients/PgCardSectionsTests.cs`
  - `web/`, `db/migrations/V36__typed_card_data.sql`
  - `docs/` (except `docs/plans/`), `Readme.md`, `Agent.md`, `memory-bank/`
- **Executor B (worker):**
  - `lambda/src/TaskBoard.Worker/`
  - `lambda/tests/TaskBoard.Worker.Tests/` (except A's two files)
  - `prompts/`, the four root `workflow*.json` files

**Finish (B, after A):**
- Remove the two Step 0 shims (B may touch those two spots in `TaskBoard.Board`).
- Full `dotnet build` + `dotnet test` (worker and API), `npm run build`, `npm run test:e2e`, the proof grep, the proof test with its table, then the owner's manual edit screenshot.

**Model:** Sonnet for both. The risky parts are the hash composition and hit rule, the per-step task-file view, the migration regex, and the prompt rewrites (agents must stop writing the task file). Haiku could do the 21 `UpdateCardBodyAsync` test swaps, but they need the new section helper and review; not worth a third executor.

## Risks

- **Agents keep writing the task file.** The sync is gone, so that text is lost. Mitigations: prompts rewritten, `PromptBuilder` line, and the warning event when the task file changed. A design step that returns COMPLETE with no section shows as an empty Design panel at the owner gate.
- **Default reads are broad.** Steps without `reads` re-run on any other-state section change. That is the safe direction (a wasted run, never a stale hit). Checked-in workflows declare reads where it matters.
- **Context cards are still unhashed.** Related tickets' briefs and sections reach agents through `.aiboard/tasks/` but not the hash (true today). Deferred.
- **One-time full cache miss.** v2 hashes never equal v1. Every cached step runs once more after V36.
- **Owner edit then writer re-run.** If the writer misses for another reason (new comment), it may replace the owner's text. It sees that text in its task file and the prompt says to keep it. The `section_update_json` of every agent write stays in `step_result`; owner edits have no history (deferred).
- **Migration regex misparses.** Dev data only; Step −1 dry run and the dump.
- **B3/B4 churn.** `AgentRunner`, `DbTaskBoardClient`, `BoardCard` and `CardSummaryDto` are also edited by B3/B4. Start B5 after B4's build is green.
- **`Metadata` keeps typed keys.** It keeps filters and transitions generic, but a reader could still treat `priority` as a loose field. Typed members are the documented way; dropping the `Metadata` copies is deferred.

## Deferred

- Owner editing of the brief, type, priority and estimate in the UI (display only; the API create accepts type and priority).
- Creating or deleting sections from the UI; section edit history; a history event for owner edits.
- Caching contract, code-review, optional and step-loop runs; rekeying on contract + commit (Roadmap §6).
- Hashing context cards.
- Deleting `WorkflowRole.Sections` (279 test constructors) and the `Metadata` copies of typed fields.

## Owner decisions (defaults chosen; say if you want otherwise)

1. **An owner edit of a section never re-runs the step that wrote it; only steps that read it re-run.** Re-running the writer could overwrite your edit. To get a fresh design, comment and send it back.
2. **A step without `reads` sees and hashes everything visible** (conservative). The checked-in workflows declare `reads` for the design, implementation and test steps.
3. **Type is hashed; priority and estimate are not.** Reprioritising never re-runs work.
4. **The design section key is `design`.** Other sections keep their step name.
5. **V36 converts existing data:** type labels and priority/estimate fields to columns, managed sections to rows (placeholders dropped). Legacy stub text stays in the brief.
6. **Owners edit existing sections only, as plain text, with a conflict check** (409 when it changed since you opened it, or while an agent works).
7. **Priority is `P0`–`P9`** (DB check). Type is a lower-case key from `cardTypes`, default `task`.
8. **Agents can no longer change the description.** Anything an agent writes to its task file is dropped, with a warning on the card.

## Decisions from the plan review (binding; they override anything above)

1. **`reads` is declared only in the design state.** That is all the proof needs. Implementation and test steps keep the default.
   - Remove `reads` from `workflow.steps.json` `write_contract`/`code_review` (they are uncached).
   - Risk: an explicit `reads` replaces the implicit "earlier steps of this state" dependency.
   - The validator warns when a step with explicit `reads` omits an earlier same-state writer.
2. **`UpdateFileProcessor` validates typed values before `CreateCardAsync`.**
   - An invalid estimate or priority is dropped with a warning.
   - Type is lower-cased. If it is not a `cardTypes` key, it becomes the default with a warning.
   - `ParseEstimate` caps at 999999.99.
   - Add tests.
3. **`card_type` is nullable, with no DB default.** NULL means untyped. Untyped parents keep today's "no restriction" for `allowedChildren`.
   - V36 leaves cards without a `type:` label as NULL.
   - The API create default is the workflow's first `cardTypes` key only when the caller passes a type; otherwise NULL.
   - Generation test fixtures set `CardType: "story"` where they need it.
   - Add a test: an explicitly typed `task` parent → refusal, logged and recorded as a `run` event with outcome `warning`.
4. **Goal note:** the dev board runs `workflow.steps.json`, where nothing cached reads `design`. The proof is the automated real-DB test with the classic design-state fixture. The manual owner check is that a section edit saves, shows, and 409s on conflict.
5. **Gate and optional views:** before the gate and before each optional step, rewrite the task file with the full view. Add a test.
6. **`WriteOwnerAsync` uses B4's shared working-rule constant** (`IS NOT TRUE`). Add the test: live token with NULL `claimed_column` → edit succeeds.
7. **Validator: no reading a later main step in the same state.** `reads` may not include its own key or a later main step's key in the same state.
8. **Validator checks typed literals at load:**
   - `setField`/`setFields`/`clearField`/field filters on `type`/`priority`/`estimate`
   - `priorityOrder` entries match `P[0-9]`
   - type values are `cardTypes` keys (after lower-casing)

   `ParseType` lower-cases.
9. **API create validates before calling the client.** Separate 400 messages for bad priority, `type:` label and typed keys in `Fields`. "Parent card not found." stays only for a missing parent.
10. **Content checks:**
    - The API rejects whitespace-only content.
    - `WriteAgentAsync` skips a whitespace-only `replace`.
    - `\0` is stripped.
    - A failed write logs a warning and the run continues, as today.
11. **No `aiboard-log` rule on `PUT sections`.** Add a masquerade e2e: section text with `<!-- … -->`, `<script>` and markdown renders verbatim.
12. **Owner-edit signal:** `CardDocument.Render` adds "Edited by the owner; this text overrides earlier agent output." under a section's title when `updated_kind = owner`.
13. **Risk:** with default visibility, `implement` no longer sees `code_review` findings in its task file on rework; they remain in the comments file. Accepted.
14. The gate's `{TaskBody}` excludes this state's `optional:*` sections, so a re-run gate is stable.
15. **Prompts:**
    - Fix `_partials/section_update_contract.md` (no placeholder or marker wording) and the `section_update` text in `gate_checker.md`, `merge_resolver.md`, `evaluator.md` and `board_analyst.md`.
    - `PromptContentTests` scans every prompt for forbidden wording ("edit the task file to change the card", "marker-wrapped", "placeholder").
16. **Proof test mechanics:**
    - Between runs, move the card back to Ready for Design. Run through the claim guard, as polling does after B4.
    - Build the hit/miss table from `step_result.execution_kind`.
    - Assert the `design` content after runs 3 and 5. Run 5 overwrites the owner's text, which is expected and stated in the test.
17. **Playwright adds:**
    - `@phone` edit and save
    - the empty-content 400 in the alert
    - dark-mode axe on the 409 state
    - no "Card sections" heading for a card with zero sections

    Header chips are deferred (item 19), so no chip assertions.
18. **Docs:** also update `docs/ClaudeQwenSandbox.md`, `docs/CodexSandbox.md`, `docs/OpenCodeSandbox.md` and `memory-bank/productContext.md`. The proof grep covers `Agent.md`, `docs` (excluding `docs/plans` and `docs/Roadmap.md`) and `memory-bank`.
19. **Deferred, not in B5:**
    - the `WritesDescriptionSection` → `WritesSection` rename
    - `DiagnoseRunner` changes
    - web header chips for priority and estimate
    - `CreateCardBody.Priority`
    - deleting `EstimationFieldName`

    Order of work: sections + cache v2 first (they carry the proof), typed columns second.
20. **V36 SQL:**
    - Use a non-greedy section regex (`[^ >]+?`).
    - Lower-case labels before the type regex.
    - Match `PrettifyStepName` exactly, or store the step name and prettify in C#.
    - Guard estimate overflow (`NUMERIC(8,2)`; out of range → NULL with a NOTICE).
    - Drop typed `fields` keys case-insensitively with a key loop.
    - Dry-run in Step −1.
21. Migrated content goes through the C# canonical form only on first rewrite. A one-time "changed" per migrated row is accepted.
22. **`ReadCard`** sets typed `Metadata` keys after the `fields` loop. The estimate is formatted without trailing zeros (`3`, `2.5`).
23. **`WriteTaskFileAsync`** reapplies `referenceContext` and `imageMapping`. The "agent edited the task file" check compares against the annotated text. Candidate worktrees never warn.
24. **B's test fixes:** `CardSelectorTests.cs` (110, 130, 224 `PollingConfig`) and `EstimationTests.cs` (533 `EstimationConfig`).

# Re-run Architecture Redesign

## Context

When a card is re-run through a phase (after NEEDS_INFO answered, infrastructure failure fixed, gate fail, operator clarification, etc.), four problems emerge:

1. **Skip detection is unreliable.** `RerunPreambleBuilder` injects a "bail with COMPLETE if nothing relevant changed" prompt. The LLM's judgment is the only enforcement; no audit trail; no way for downstream steps to distinguish "skipped because cached" from "didn't run."
2. **Comments are confusing.** Step comments are upserted by marker, replacing prior runs' content. Operators can't tell what happened across runs; prior reasoning is lost; the chronology of problems, reruns, and operator clarifications is invisible.
3. **Gate checks fail multi-run tickets.** Gate sees only the current run's diff (`runStartCanonicalSha` → HEAD), missing work committed in prior runs. Comments don't help because they were upserted/replaced. Result: gate rejects work that was actually performed correctly across runs.
4. **Truncated diff rejection.** When the diff exceeds the gate-check role's context budget, the gate rejects with "diff truncated, can't verify."

## Migration Assumptions

- This redesign ships as one coordinated change set, not as independent incremental releases.
- The project is unreleased and in active development. No backward compatibility with legacy comments, legacy fast-path markers, or mixed old/new ticket state is required.
- Fresh tickets use the card-sections and run-log model wholesale.
- Existing development cards may be manually cleaned up or recreated; no automated legacy migration is required.

## Goals

- Skip steps deterministically when their inputs haven't changed.
- Provide a single clear "current state" view (the card's sections) and a complete chronological log (the run log).
- Let gate checks see cumulative work across runs.
- Stop rejecting on truncated diffs.
- Let the owner edit a section of the card without anything breaking, and re-run exactly the steps that depend on it.
- Keep comment history useful without letting high-volume candidate runs drown the card.

## Implementation Order

All four fixes ship together. The order below is implementation sequencing only, not release sequencing. Each Problem lands as its own commit on a single branch; the branch ships as one PR.

1. **Problem 4** (truncated diff packet) — independent, fully spec'd; clean warm-up commit.
2. **Problem 2** (card sections and run log) — creates the section substrate, the run-log events, the schema, and the legacy-marker replacement.
3. **Problem 1** (deterministic skip detection) — uses section hashes + persisted hashes; replaces `RerunPreambleBuilder` entirely.
4. **Problem 3** (gate-check awareness) — shifts gate diff base and feeds persisted step records / cache decisions into gate context.
5. **Follow-up**: comment compaction mode — useful, but not required for the rerun redesign MVP.

---

## Problem 2 — Card Sections and the Run Log

The core architectural shift: separate "current truth" (the card's brief and sections) from "transaction history" (the run log).

### What a card holds

A card keeps three kinds of text apart:

- **The brief** (`board_card.body`). Only people write it. Agents never change it.
- **Sections** (`card_section`, migration V36). One row per section: what an agent wrote about the card, such as the design or a review. Each row has a key, the text, a SHA-256 of the text (set by a database trigger), a position (order of first write), who wrote it (`agent` or `owner`) and, for agents, the step and run.
- **The run log** (`card_event`, below). Everything the worker says about what it did.

A section's key is its step's `section` setting (default: the step name). Optional specialist reviews use `optional:{name}`. The title shown to people is the key made readable (`design` becomes "Design"). The design step is configured with `"section": "design"`, so the design is one stable section no matter what the step is called.

**Rules:**
- A section holds *current truth*: concise, polished, the latest iteration. It is not a journal; it never accumulates "Run 3: no new info / Run 4: still no new info."
- Sections appear in **first-write order**. Updating a section keeps its position.
- Optional specialist reviewers write their own section (`optional:{name}`).
- There are no markers in card text. Open questions and resolved decisions are plain `### Open Questions` and `### Resolved Decisions` bullet lists inside the section's text.
- Agents write a section only through `section_update` in their structured output. The task file an agent sees is **read-only**: if the agent edits it anyway, the change is dropped and the run log gets a warning event.

### What an agent sees

Before each step the worker writes the card to the agent's task file: front matter (including `type`), the brief, then each visible section under a `## {Title}` heading. A section the owner edited carries the line "Edited by the owner; this text overrides earlier agent output." under its title, so an agent knows to keep it.

Which sections are visible to a step is set by the step's `reads`:

- **`reads` omitted (the default):** everything on the card except sections written by *later* steps of this state and by this state's optional steps. This is conservative: re-running a state shows each step the same set it saw the first time.
- **`reads: ["design"]`:** exactly those sections, plus the step's own.

Priority and estimate are not shown to agents.

### Owner Edits to Sections

The owner can edit an existing section in the web board (plain text, with a conflict check: the save is refused if the text changed since the editor opened, or while an agent is working on the card). Owners do not create or delete sections.

Policy:
- **An owner edit never re-runs the step that wrote the section.** Re-running the writer could overwrite the edit. To get a fresh design, comment and send the card back.
- **Steps that read the section re-run.** The edit changes the hash they depend on.
- The edit is visible to every later agent, with the "Edited by the owner" line.
- If the writer re-runs for another reason (a new comment, say) it may replace the owner's text. It sees that text in its task file and its prompt says to keep the owner's changes unless a comment says otherwise. Every agent write is kept in `step_result.section_update_json`; owner edits have no history yet.

### Agent Contract Schema

The agent's structured output carries an explicit section-update field:

```json
{
  "outcome": "COMPLETE | NEEDS_INFO | ERROR",
  "detail": "string — full reasoning, goes into the run log",
  "questions": [...],
  "section_update": {
    "strategy": "leave | replace | append_with_revision_notes",
    "content": "string — new section content; required when strategy != leave",
    "open_questions": ["string", ...],
    "resolved_decisions": ["string", ...]
  }
}
```

- `leave` — nothing is written. Used when the latest iteration found nothing new. A step that returns `leave` on its first run simply has no section; it can still be cached.
- `replace` — the section's text is replaced wholesale.
- `append_with_revision_notes` — same as replace, but `content` includes lessons-learned / durable-decision notes from prior iterations.
- `open_questions` and `resolved_decisions` are agent-supplied lists; the orchestrator appends them to the content as `### Open Questions` / `### Resolved Decisions` bullet lists.
- A whitespace-only `replace` is skipped. NUL characters are removed. Text over 100,000 characters is cut with a trailing `…(truncated)` line. A failed write logs a warning and the run continues.

The agent decides strategy based on prompt instructions; the orchestrator is mechanical.

**Writer responsibilities by role:**
- Main steps and optional reviewers: write their own section.
- Gates: do not write a section. Verdicts go in the run log.
- Candidate group: only the winning candidate's `section_update` is applied; the **evaluator** commits it on the group's behalf. Losing candidates' sections are discarded. Their reasoning stays visible on the ticket page, but is not written into downstream agent context.
- Evaluator: does not write its own meta-section. Its only write responsibility is committing the winner's update.

### Run Log: Events, Not Comments

The card's conversation and the orchestrator's run log are kept apart. People's comments live in `board_comment`. Everything the worker writes about a run lives in `card_event` (migration V34), and the ticket page shows both as one timeline in time order. Which table a row came from decides whether it is shown as agent output; text never decides it, so a person can write anything in a comment, including text that looks like a log marker, without it being mistaken for run output.

Run-log entries are chronological. Every step writes a fresh event per run; nothing is upserted over an earlier run's output. Each event has a typed `kind`, the `state_name` and `step_name` it belongs to, the `run_id` and `attempt`, an `outcome`, a free `data` map (slot, candidate, provider, source run, slug), and a markdown `body` with no marker line:

```markdown
> **create_design** · attempt 3 · COMPLETE
> Smith Cooper on aimachine-1 · docker-claude-cli / claude-opus-4-6 · run a3f8c2

<agent's full reasoning — content from the `detail` field>

### Open Questions
- <repeated from section_update.open_questions for scroll-to-bottom visibility>
```

**Kinds.** The database constrains `kind` to this list, so adding one takes a migration:

- `run`: run lifecycle feedback such as merge kickback, git post-processing, or an unexpected run error
- `step`: main step output
- `candidate`: per-candidate output within a slot
- `gate`: gate check pass/fail
- `optional`: optional specialist reviewer output
- `cache_hit`: "step skipped, inputs unchanged since run X / attempt Y"
- `step_loop`: step-loop notices (step label, `done`, `halt`, `rework`)
- `dependency_blocked`, `completion_progress`, `rate_limit_notice`, `shutdown_notice`, `cross_card_notification`, `created_ticket_dedupe`

**Replace keys.** Status notices should stay current instead of piling up. An event with a `replace_key` replaces the earlier event with the same key on the same card, and moves to the bottom of the timeline (one `INSERT … ON CONFLICT` statement, so there is no delete-then-post gap). Keys: `shutdown_notice`, `rate_limit_notice`, `dependency_blocked`, `completion_progress`, `cross_card_notification:{sourceCard}:{sourceStep}`, and `created_ticket_dedupe:{slug}`. The last one is also the dedupe record that stops double-creation when the same source step retries. Every other kind appends.

**Preamble fields:**
- Line 1: step name · attempt number · outcome
- Line 2: agent given+family name on machine · provider / model · run ID short

**Attempt counting:** `step_result` row count for `(project, card, state, step) WHERE candidate_index IS NULL OR candidate_index = 0`, +1. One row per attempt regardless of candidate fan-out. Multi-slot fallback within one run counts each slot try as an attempt. Confirmed semantics: "attempt 1 of run, candidate 1 of 5". A re-run after the operator answers becomes "attempt 2," with its own candidate set. Cache hits also increment the counter (a cache hit is a real attempt, just with a no-op outcome).

**Multi-candidate variant.** Each candidate writes its own `candidate` event (`data` carries `slot`, `candidate`, `provider`):

```markdown
> **create_design** · attempt 2 · cand 3 of 5 · COMPLETE
> Adams Cooper on aimachine-1 · codex / gpt-5.4-mini · run a3f8c2

<candidate's full output>
```

The evaluator's verdict is written the same way, as a `candidate` event whose body names the winner:

```markdown
> **create_design** · attempt 2 · evaluator · COMPLETE
> Brooks Cooper on aimachine-1 · docker-claude-cli / claude-opus-4-6 · run a3f8c2

**Winner:** Candidate 3 (codex / gpt-5.4-mini, score 8.5/10)

<evaluator's reasoning + per-candidate scores>
```

The evaluator commits the winner's `section_update` to the card's section on the group's behalf. Losing candidates' output stays visible on the ticket page, but downstream agents never see it: the comments file built for agents leaves out every `candidate` event. Per-candidate rows and evaluator rows are likewise excluded from agent-visible context.

### Gate-Check Events

Same chronological pattern. A gate fail in attempt 1 and a gate pass in attempt 2 are two separate `gate` events, both visible:

```markdown
> **gate_check (post_design)** · attempt 1 · GATE_FAIL
> Cole Cooper on aimachine-1 · docker-claude-cli / claude-haiku-4-5 · run a3f8c2

<gate's reasoning>
```

Default: gate checks do **not** write a section (their judgment is in the event). A step can opt out of writing a section with `writesDescriptionSection: false`. The gate retry cap counts consecutive gate ERROR events for the state since the last non-ERROR gate event for that state.

### Migration

V34 converts the existing agent comments into events (the old `aiboard-log` marker is parsed once, in that migration, and nowhere else), deletes them from `board_comment`, and drops `board_comment.author_kind`. After V34 every `board_comment` row was written by a person. Legacy `<!-- agent-step:... -->` style markers are not supported.

V36 did the same for the card body: each step's marked block inside the managed region of the body became a `card_section` row (the `create_design` section became `design`, empty placeholder sections were skipped), and the body kept only the owner's brief. After V36 no card text contains markers.

### Implementation Work

1. **Schema** — `section_update` in the agent contract JSON schemas (`AgentSchemas.OutcomeSchema`, `OutcomeSchemaOpenAI`, evaluator variants).
2. **Parser** — `section_update` extracted in `AgentOutputParser.ParseResult` and surfaced on `AgentResult` as an optional record.
3. **Section store** — `ICardSections` / `PgCardSections` (V36 `card_section`). `WriteAgentAsync` upserts by key and keeps the position; the owner edit is one conditional `UPDATE` that needs the section's current hash and a card that is not being worked. `SectionContent.Build` renders a `section_update` to text; `CardDocument.Render` renders the brief and sections for the task file and for `{TaskBody}` in gate prompts.
4. **Run-log events** — all run-log output is written as `card_event` rows through `ICardEvents.AddAsync` (append, or replace by key for status notices). The worker has no comment-writing API; `board_comment` is people only.
5. **Attempt counter** — `IRunStore.GetStepAttemptCountAsync(project, card, state, step) → int`, computed as `COUNT(*) WHERE candidate_index IS NULL OR candidate_index = 0`.
6. **System prompt updates** — all roles are told: a section is current truth, concise, not a journal; when to `leave` vs `replace` vs `append_with_revision_notes`; the task file is read-only; keep the owner's edits.
7. **Workflow config** — top-level `rerun` block: `rerun.defaultBranch` (null: auto-detect via `git symbolic-ref --short refs/remotes/origin/HEAD` at startup) and `rerun.diff.summaryThresholdBytes` (Problem 4 threshold, default 51200). Per step: `section` (default the step name), `reads` (default every visible section) and `writesDescriptionSection` (default true; gates and evaluators never write).
8. **Persistence** — `step_result.section_output_hash` (the step's own section hash after the run), the raw `section_update` JSON (`section_update_json`, for replay and debugging), and the cache metadata.
9. **Tests** — section store (upsert, position, hash, owner edit outcomes, project scoping); section reads (visibility rules); rerun cache gate and hash builder; the end-to-end proof below.

### Resolved Design Decisions

- **Run-log storage:** typed `card_event` rows with a constrained `kind` and optional replace key, not marker text inside comments.
- **Agent output storage:** one `card_section` row per section, not text appended to the card body. The body is the owner's brief and nothing else.
- **No markers.** Nothing in card text needs a parser: sections are rows, questions and decisions are ordinary lists.
- **Section hash:** a database trigger sets `content_hash` to the SHA-256 of the UTF-8 text on every insert and update. (A generated column can't do it: `convert_to` is not immutable.) That hash is both the cache input and the `baseHash` an owner edit must send back.

---

## Problem 1 — Deterministic Skip Detection

**Approach:** persist `(project, card, state, step) → (input_hash, section_output_hash, completed_at, output_summary, source_run_id)` on every COMPLETE. On step entry: compute the current input hash; if it matches the persisted record, the prior outcome was COMPLETE, and the section the step wrote still exists, skip the LLM call.

This replaces `RerunPreambleBuilder`. The LLM no longer decides whether a step can skip. The orchestrator decides mechanically.

**Cache-hit recording:** do not add a new agent outcome enum unless truly needed. Prefer:
- `outcome = COMPLETE`
- `execution_kind = "cache_hit"` (a `step_result` column)
- `source_run_id = <prior run id>`
- `source_step_result_id = <prior step result id>`
- `detail = "Skipped: inputs unchanged since run X / attempt Y."`

**Input hash (version 2)** is built from:

- The brief, preceded by the card's title and type
- All human comments (`board_comment`), in id order, regardless of when posted
- The sections the step **reads**, sorted by key, each as `key=hash` or `key=absent` (a section the step reads that does not exist yet is hashed as `absent`, so a later write invalidates)
- The step's own workflow config (provider, model, candidate and slot config, prompts, retry policy, and its `section`, `reads` and `writesDescriptionSection`)
- The step's role system prompt file contents
- The step's task prompt file contents

The hash text starts with `v2`, so a change to this recipe makes every earlier row miss once.

The step's own section is **not** an input, because it is the step's output and would create a feedback loop. **Priority and estimate are not inputs** either: agents never see them, and reprioritising a card must not re-run its work. Type is an input, because it is in the task file.

**Hit rule:** a hit needs a prior `COMPLETE` canonical row for the same card, state and step; equal input hashes; and either no recorded section hash (the step wrote nothing) or the step's own section still exists.

- An owner edit of the step's own section does **not** miss. The step does not re-run and the owner's text stays.
- Steps that read that section miss, because its hash is in their input.
- Deleting a section the step wrote misses, so the step writes it again.

**Transitive invalidation:** if upstream step A re-runs and produces a byte-identical section, step B sees the same hash in its input and caches. If A produces different text, B re-runs. Re-runs do not cascade unconditionally; the cascade is gated on output equality.

**Hash exclusions:**
- run-log events (`card_event`), including `cache_hit` (otherwise the first cache hit would invalidate every later run by changing the log)
- timestamps, run IDs, attempt numbers, agent names
- priority and estimate

**Normalization for hashing:** LF line endings, trim trailing whitespace per line, NFC Unicode normalization, one trailing newline. UTF-8 bytes hashed with SHA-256. Section text is stored in this canonical form.

**Cache hit handling:** when a step skips, the orchestrator still writes a brief `cache_hit` event ("step skipped — inputs unchanged since run X / attempt Y, prior result reused") so the log captures the decision. The section is not touched. The attempt counter increments.

**Not cached:** contract and fix-producing steps, optional steps, and the step loop.

**Force-rerun:** deterministic cache invalidation is data-based. Edit something the step reads (the brief, a comment, a section it reads), or its workflow config or prompt files. Deleting a human comment is itself an input change and re-runs dependent steps, on purpose: the agent's earlier reasoning may have used it.

### Proof: an owner edit re-runs exactly the steps that read it

`TypedCardDataProofTests.DesignEdit_RerunsExactlyTheStepsThatReadIt` runs the classic Ready for Design state against a real database: four steps and a gate, with these declared reads.

| Step | Writes | Reads |
|---|---|---|
| `review_related_tickets` | `review_related_tickets` | nothing |
| `create_design` | `design` | `review_related_tickets` |
| `review_design_conflicts` | `review_design_conflicts` | `design`, `review_related_tickets` |
| `estimate_ticket` | `estimate_ticket` | `design` |
| gate | none | every section of the state |

The test runs the state five times, moving the card back to Ready for Design between runs. Each run's hit or miss comes from `step_result.execution_kind`, and the test prints the table.

| Run | What changed before it | What ran |
|---|---|---|
| 1 | nothing | all four steps and the gate |
| 2 | nothing | nothing (all cache hits) |
| 3 | the owner edits `design` | `review_design_conflicts`, `estimate_ticket`, the gate. `create_design` hit and `design` still holds the owner's text |
| 4 | priority P2 to P0 | nothing |
| 5 | the brief is edited | all four steps and the gate (and `create_design` overwrites the owner's text, as expected) |

---

## Problem 3 — Gate Check Awareness

**Two changes:**

1. **Diff base shift.** Each `agent_run` row stores a `state_entry_canonical_sha` — the gate-check diff base, which is the **merge-base between the card branch and mainline**. The gate diffs `state_entry_canonical_sha → worktree HEAD`, so it sees the card's own committed work (and any merge-conflict resolutions) but not mainline's progress merged in along the way.
   - **First claim** for `(project, card, state)`: the SHA is read from the canonical worktree's HEAD after the optional merge step — equal to the merge-base when the branch was freshly cut from mainline.
   - **Re-runs** in the same state copy the value forward from the earliest matching run, so a re-run gate sees cumulative committed work across runs, not just this run's possibly-empty diff.
   - **Mainline merge into the branch (Approach D):** the orchestrator merges `origin/<default-branch>` into existing card branches before each non-discard run. Whenever it does, that run advances `state_entry_canonical_sha` to the merged mainline SHA (the new merge-base) and broadcasts it to every `agent_run` row for `(project, card, state)` (`IRunStore.UpdateStateEntryShaForCardStateAsync`). Without this, the stale pre-merge SHA would surface every merged-in mainline commit as an "unrequested change" and the gate rejects work that was actually in scope. The "up to date" case still reports `origin/<default-branch>`'s SHA so a re-run can advance a stale base without merging anything.
   - If the column is ever null on a run that needs it, the gate falls back to `runStartCanonicalSha` (this run's HEAD after the merge step). Default branch is read via `git symbolic-ref --short refs/remotes/origin/HEAD` or the `rerun.defaultBranch` override; aiboard hard-fails with an operator hint if neither is set (`git remote set-head origin --auto` to fix). This mechanism is provider-agnostic — it relies only on a `origin` remote with a discoverable default branch, not on GitHub.
2. **Persisted-step-record consumption.** Gate prompt receives the `step_result` records for the current state across all runs (or a digested view of them), so a step that completed in a prior run — or bail-skipped via Problem 1's cache — is visible to the gate as "yes, this happened, here's the prior output." The gate stops rejecting on "this run's comments don't show all the required actions."

Gate context should include:
- the card's sections for the state;
- current run step records;
- prior successful step records reused by cache hits;
- cumulative diff or large-diff summary;
- created tickets / rejected update files;
- build/test evidence when available.

**Gate-check caching.** Gate checks themselves participate in the deterministic-skip system. The gate's input bundle is the gate prompt template + diff base + the hashes of the state's sections + the current state's persisted step records. If the bundle hash matches a prior gate run with `outcome = COMPLETE`, the gate skips with `kind:cache_hit`.

---

## Problem 4 — Truncated Diff (independent)

**Approach:** when the raw diff exceeds a configurable threshold (e.g. 50 KB; configured via `rerun.diff.summaryThresholdBytes`), send a structured large-diff packet instead of rejecting outright.

Packet:
- `git diff --name-status`
- per-file line counts
- top-K files by change magnitude inline
- omitted-file list
- build/test command output if available
- explicit note that this is summary mode

Gate prompt rule:
- A gate may pass in summary mode only when the visible files + tests/build evidence are sufficient for the configured gate.
- If not sufficient, it should return NEEDS_INFO or ERROR with specific omitted files/evidence needed, not a generic "diff truncated" rejection.

## Follow-up — Comment Compaction

High-volume reruns and candidate groups can produce too many comments. Do not solve this inside the main rerun path. Add a separate maintenance operation later.

Proposed mode:

```powershell
aiboard --mode compact --card-id N
```

Behavior:
- Reads the run log, the card's sections, and `step_result` history.
- Produces a compact "Run History Summary" section or one summary comment.
- Preserves human/operator comments as authoritative inputs by default.
- May delete/archive old agent comments only when the provider supports it and the operator explicitly opts in.
- Never deletes evidence needed for deterministic hashing; hashes use persisted records and current sections, not the run log.

This should be a separate ticket after the rerun redesign lands.

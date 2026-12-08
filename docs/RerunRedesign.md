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
- Fresh tickets use the new description/comments model wholesale.
- Existing development cards may be manually cleaned up or recreated; no automated legacy migration is required.

## Goals

- Skip steps deterministically when their inputs haven't changed.
- Provide a single clear "current state" view (description) and a complete chronological log (comments).
- Let gate checks see cumulative work across runs.
- Stop rejecting on truncated diffs.
- Allow operator edits to managed step sections without treating the card as corrupted.
- Keep comment history useful without letting high-volume candidate runs drown the card.

## Implementation Order

All four fixes ship together. The order below is implementation sequencing only, not release sequencing. Each Problem lands as its own commit on a single branch; the branch ships as one PR.

1. **Problem 4** (truncated diff packet) — independent, fully spec'd; clean warm-up commit.
2. **Problem 2** (description/comments split) — creates the managed-section substrate, the new comment API, the schema, and the legacy-marker replacement.
3. **Problem 1** (deterministic skip detection) — uses section markers + persisted hashes; replaces `RerunPreambleBuilder` entirely.
4. **Problem 3** (gate-check awareness) — shifts gate diff base and feeds persisted step records / cache decisions into gate context.
5. **Follow-up**: comment compaction mode — useful, but not required for the rerun redesign MVP.

---

## Problem 2 — Description-as-State / Comments-as-Log

The core architectural shift: separate "current truth" (description) from "transaction history" (comments).

### Description Structure

```markdown
<operator-authored requirements; never overwritten by agents>

<!-- aiboard:managed-section-start -->

<!-- step-section:review_related_tickets -->
## Related Tickets Review
<concise current state for this step>
<!-- /step-section:review_related_tickets -->

<!-- step-section:create_design -->
## Technical Design
<concise current state>

<!-- open-questions-start -->
### Open Questions
- Should we use Postgres or MySQL?
  - **Operator:** Postgres please.
<!-- open-questions-end -->

<!-- resolved-decisions-start -->
### Resolved Decisions
- Postgres chosen over MySQL: index requirements
<!-- resolved-decisions-end -->
<!-- /step-section:create_design -->

<!-- aiboard:managed-section-end -->
```

**Rules:**
- Everything before `aiboard:managed-section-start` is operator-authored; agents never modify it.
- Each step gets exactly one section, delimited by `<!-- step-section:NAME -->` and `<!-- /step-section:NAME -->`.
- Sections appear in **visitation order**: each state appends its own section the first time it writes. There is no pre-declared pipeline order in the description.
- Sections hold *current truth* — concise, polished, latest iteration. Not journals; never accumulate "Run 3: no new info / Run 4: still no new info."
- Optional specialist reviewers triggered by gate failure also write description sections, in their own `<!-- step-section:NAME -->` block. Section header text comes from the optional step's name (snake_case prettified to Title Case). Their sections appear in visitation order alongside main-step sections.
- `### Open Questions` is an optional subsection where the agent surfaces unanswered questions. It is wrapped in `<!-- open-questions-start -->` ... `<!-- open-questions-end -->` HTML markers so the parser can find it robustly even if an operator reformats the contents. Operators may inline-answer (`**Operator:** ...`) or answer via comment.
- `### Resolved Decisions` is an optional subsection capturing durable choices worth preserving across iterations. It is wrapped in `<!-- resolved-decisions-start -->` ... `<!-- resolved-decisions-end -->` HTML markers for the same reason.
- Operator clarifications anywhere in the operator-authored area, or operator edits to managed-section content, trigger deterministic hash invalidation (Problem 1). The example's inline `**Operator:** ...` text is illustrative; operator intent is inferred from section-hash drift, not from any inline label or marker.

### Operator Edits to Managed Sections

Operators are allowed to edit managed step sections. We cannot and should not prevent this.

Policy:
- Edits to earlier completed sections are preserved and become normal inputs to later steps. Example: operator edits the design section after design approval; implementation reads the edited design.
- Edits to the current step's section or a future step's section are visible to the re-running agent, but the agent is not obligated to preserve them. If the step writes `replace`, its new section becomes current truth.
- The system detects edits by persisting `section_output_hash` for each completed step. If the current section hash differs from the persisted output hash, that section has been externally modified.
- External modification invalidates deterministic cache for the step that owns the modified section, and (transitively) for every downstream step that depends on its `section_output_hash`.
- No special "operator edit" markup is required. Human intent is inferred from section hash drift, not from inline labels.
- Malformed or duplicate step markers make the relevant step ineligible for cache and produce a clear diagnostic comment.

### Agent Contract Schema Change

Extend the agent's structured output with an explicit section-update field:

```json
{
  "outcome": "COMPLETE | NEEDS_INFO | ERROR",
  "detail": "string — full reasoning, goes into the chronological comment",
  "questions": [...],
  "section_update": {
    "strategy": "leave | replace | append_with_revision_notes",
    "content": "string — new section content (markdown); required when strategy != leave",
    "open_questions": ["string", ...],
    "resolved_decisions": ["string", ...]
  }
}
```

- `leave` — orchestrator does not modify the existing step section. Used when the latest iteration found nothing new. On the very first run for a step (no prior section), `leave` is coerced to a placeholder section (`_No durable section update from this step._`) so future hashing has a stable input.
- `replace` — orchestrator replaces section content wholesale.
- `append_with_revision_notes` — same as replace, but `content` includes lessons-learned / durable-decision notes from prior iterations.
- `open_questions` and `resolved_decisions` are agent-supplied lists; orchestrator renders them into the section's marker-wrapped subsections.

The agent decides strategy based on prompt instructions; the orchestrator is mechanical.

**Writer responsibilities by role:**
- Main steps and optional reviewers: write their own section.
- Gates: do not write the description. Verdicts go in comments.
- Candidate group: only the winning candidate's `section_update` is applied; the **evaluator** commits it on the group's behalf. Losing candidates' sections are discarded. Their reasoning stays visible on the ticket page, but is not written into downstream agent context.
- Evaluator: does not write its own meta-section. Its only description-write responsibility is committing the winner's update.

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
- `gate`: gate check pass/fail (also section diagnostics, with outcome `section_diagnostic`)
- `optional`: optional specialist reviewer output
- `cache_hit`: "step skipped, inputs unchanged since run X / attempt Y"
- `step_loop`: step-loop notices (step label, `done`, `halt`, `rework`)
- `dependency_blocked`, `completion_progress`, `rate_limit_notice`, `shutdown_notice`, `cross_card_notification`, `created_ticket_dedupe`

**Replace keys.** Status notices should stay current instead of piling up. An event with a `replace_key` replaces the earlier event with the same key on the same card, and moves to the bottom of the timeline (one `INSERT … ON CONFLICT` statement, so there is no delete-then-post gap). Keys: `shutdown_notice`, `rate_limit_notice`, `dependency_blocked`, `completion_progress`, `cross_card_notification:{sourceCard}:{sourceStep}`, and `created_ticket_dedupe:{slug}`. The last one is also the dedupe record that stops double-creation when the same source step retries. Every other kind appends.

**Preamble fields:**
- Line 1: step name · attempt number · outcome
- Line 2: agent given+family name on machine · provider / model · run ID short

**Attempt counting:** `step_result` row count for `(tenant, card, state, step) WHERE candidate_index IS NULL OR candidate_index = 0`, +1. One row per attempt regardless of candidate fan-out. Multi-slot fallback within one run counts each slot try as an attempt. Confirmed semantics: "attempt 1 of run, candidate 1 of 5". A re-run after the operator answers becomes "attempt 2," with its own candidate set. Cache hits also increment the counter (a cache hit is a real attempt, just with a no-op outcome).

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

The evaluator commits the winner's `section_update` to the description on the group's behalf. Losing candidates' output stays visible on the ticket page, but downstream agents never see it: the comments file built for agents leaves out every `candidate` event. Per-candidate rows and evaluator rows are likewise excluded from agent-visible context.

### Gate-Check Events

Same chronological pattern. A gate fail in attempt 1 and a gate pass in attempt 2 are two separate `gate` events, both visible:

```markdown
> **gate_check (post_design)** · attempt 1 · GATE_FAIL
> Cole Cooper on aimachine-1 · docker-claude-cli / claude-haiku-4-5 · run a3f8c2

<gate's reasoning>
```

Default: gate checks do **not** write to the description (their judgment is in the event). Configurable per role via `writesDescriptionSection`. The gate retry cap counts consecutive gate ERROR events for the state since the last non-ERROR gate event for that state.

### Migration

V34 converts the existing agent comments into events (the old `aiboard-log` marker is parsed once, in that migration, and nowhere else), deletes them from `board_comment`, and drops `board_comment.author_kind`. After V34 every `board_comment` row was written by a person. Legacy `<!-- agent-step:... -->` style markers are not supported.

### Implementation Work

1. **Schema** — add `section_update` to the agent contract JSON schemas (`AgentSchemas.OutcomeSchema`, `OutcomeSchemaOpenAI`, evaluator variants).
2. **Parser** — extract `section_update` in `AgentOutputParser.ParseResult`; surface on `AgentResult` as a new optional record.
3. **Description writer** — new component: takes the existing card body + step name + `section_update` and returns the new body. Find-and-replace within the managed section, preserving operator content. Initializes the managed-section markers at the end of the description on first write. Sections appear in visitation order — each state appends its own section the first time it writes; updates preserve position.
4. **Run-log events** — all run-log output is written as `card_event` rows through `ICardEvents.AddAsync` (append, or replace by key for status notices). The worker has no comment-writing API; `board_comment` is people only.
5. **Attempt counter** — new `IRunStore.GetStepAttemptCountAsync(tenant, card, state, step) → int`, computed as `COUNT(*) WHERE candidate_index IS NULL OR candidate_index = 0`.
6. **System prompt updates** — all roles instructed on:
   - Section purpose: "current truth, concise, not a journal"
   - Strategy choice: when to `leave` vs `replace` vs `append_with_revision_notes`
   - Question handling: `open_questions` go in section AND at bottom of comment
   - Length expectations: short for "no information / no actions needed" cases
7. **Workflow config additions** — new top-level `rerun` block:
   - `rerun.defaultBranch` (null → auto-detect via `git symbolic-ref --short refs/remotes/origin/HEAD` at startup)
   - `rerun.diff.summaryThresholdBytes` (Problem 4 threshold, default 51200)
   Plus per-step `writesDescriptionSection: bool` (default true; gates and evaluators are explicit false; main steps and optional reviewers default true).
8. **Comment classification** — none needed: agent output is in `card_event`, people's comments are in `board_comment`.
9. **Persistence** — persist `section_output_hash`, normalized `section_update` content (raw JSON in a JSONB column for replay/debugging + rendered section hash in a TEXT column for the cache-key path), and log metadata needed for cache/gate context.
10. **Tests** — description writer (initialization, operator-content preservation, replace/leave/append semantics, ordering, malformed markers, operator edit hash drift, first-run `leave` placeholder); event writer (preamble shape, multi-candidate, evaluator, replace-key behaviour per kind); attempt counter; agent-contract schema (section_update parsing edge cases).

### Resolved Design Decisions

- **Run-log storage:** typed `card_event` rows with a constrained `kind` and optional replace key, not marker text inside comments.
- **Open Questions / Resolved Decisions HTML markers:** present (`<!-- open-questions-start -->` / `<!-- resolved-decisions-start -->` and matching close markers) so the parser finds them robustly even after operator reformatting.
- **`strategy: "leave"` on first run:** orchestrator coerces to a placeholder section (`_No durable section update from this step._`) so future hashing has a stable input.
- **DB representation of `section_update`:** both raw JSON in a JSONB column (replay/debugging) and a separate TEXT column for `section_output_hash` (cache-key path).

---

## Problem 1 — Deterministic Skip Detection

**Approach:** persist `(tenant, card, state, step) → (input_hash, section_output_hash, completed_at, output_summary, source_run_id)` on every COMPLETE. On step entry: compute current input hash; if it matches the persisted record, the prior outcome was COMPLETE, and the relevant output section has not drifted unexpectedly, skip the LLM call.

This replaces `RerunPreambleBuilder`. The LLM no longer decides whether a step can skip. The orchestrator decides mechanically.

**Cache-hit recording:** do not add a new agent outcome enum unless truly needed. Prefer:
- `outcome = COMPLETE`
- `execution_kind = "cache_hit"` (new `step_result` column)
- `source_run_id = <prior run id>`
- `source_step_result_id = <prior step result id>`
- `detail = "Skipped: inputs unchanged since run X / attempt Y."`

**Input hash composition** is uniform across steps:

- All comments (`board_comment`, people only), full set, regardless of when posted
- Operator-authored portion of the description (everything before `<!-- aiboard:managed-section-start -->`)
- All prior steps' `section_output_hash` values, concatenated in visitation order
- The step's own workflow config (comprehensive: `providerParams`, candidate / slot config, retry policy — anything that affects the agent's approach or how the run is structured)
- The step's role system prompt file contents
- The step's task prompt file contents

Per-step input declarations are deferred. All steps treat all prior steps' `section_output_hash` values as inputs. Future per-step input declarations may narrow this when the cost becomes measurable.

The step's own agent-managed section is **not** included as a normal input, because it is the step output and would create a feedback loop. Instead, compare its current normalized hash to the persisted `section_output_hash`:
- same hash: output section unchanged; cache may hit if input hash also matches;
- different hash: section was externally modified; owning step must re-run or at minimum cache miss;
- malformed/missing section: cache miss with diagnostic.

**Transitive invalidation:** if upstream step A re-runs and produces a byte-identical `section_update`, downstream step B sees the same upstream `section_output_hash` in its bundle and caches. If A produces a different section, B's bundle hash differs and B re-runs. Re-runs do NOT cascade unconditionally — the cascade is gated on output equality.

**Hash exclusions:**
- run-log events (`card_event`), including `cache_hit` (otherwise the first cache hit would invalidate every subsequent run by changing the comment set)
- timestamps
- run IDs
- attempt numbers
- agent names
- generated wording noise outside declared input sections

**Normalization for hashing:** LF line endings, trim trailing whitespace per line, NFC Unicode normalization, single trailing newline at section close. UTF-8 bytes hashed with SHA-256.

**Cache hit handling:** when a step skips, the orchestrator still writes a brief `cache_hit` event ( "step skipped — inputs unchanged since run X / attempt Y, prior result reused") so the chronological log captures the decision. The description's section is not touched. Attempt counter increments.

**Force-rerun:** deterministic cache invalidation should be data-based, not marker-deletion-based. Operators can force a re-run by editing relevant input text/sections or using an explicit future CLI flag (`--force-step create_design`) if needed. Note: deleting an operator comment is itself an input change and re-runs dependent steps — this is intentional, since the agent's prior reasoning may have been informed by that comment. Editing a step's workflow config (provider, model, candidate count, providerParams, prompt files) likewise invalidates that step's cache.

---

## Problem 3 — Gate Check Awareness

**Two changes:**

1. **Diff base shift.** Each `agent_run` row stores a `state_entry_canonical_sha` — the gate-check diff base, which is the **merge-base between the card branch and mainline**. The gate diffs `state_entry_canonical_sha → worktree HEAD`, so it sees the card's own committed work (and any merge-conflict resolutions) but not mainline's progress merged in along the way.
   - **First claim** for `(tenant, card, state)`: the SHA is read from the canonical worktree's HEAD after the optional merge step — equal to the merge-base when the branch was freshly cut from mainline.
   - **Re-runs** in the same state copy the value forward from the earliest matching run, so a re-run gate sees cumulative committed work across runs, not just this run's possibly-empty diff.
   - **Mainline merge into the branch (Approach D):** the orchestrator merges `origin/<default-branch>` into existing card branches before each non-discard run. Whenever it does, that run advances `state_entry_canonical_sha` to the merged mainline SHA (the new merge-base) and broadcasts it to every `agent_run` row for `(tenant, card, state)` (`IRunStore.UpdateStateEntryShaForCardStateAsync`). Without this, the stale pre-merge SHA would surface every merged-in mainline commit as an "unrequested change" and the gate rejects work that was actually in scope. The "up to date" case still reports `origin/<default-branch>`'s SHA so a re-run can advance a stale base without merging anything.
   - If the column is ever null on a run that needs it, the gate falls back to `runStartCanonicalSha` (this run's HEAD after the merge step). Default branch is read via `git symbolic-ref --short refs/remotes/origin/HEAD` or the `rerun.defaultBranch` override; aiboard hard-fails with an operator hint if neither is set (`git remote set-head origin --auto` to fix). This mechanism is provider-agnostic — it relies only on a `origin` remote with a discoverable default branch, not on GitHub.
2. **Persisted-step-record consumption.** Gate prompt receives the `step_result` records for the current state across all runs (or a digested view of them), so a step that completed in a prior run — or bail-skipped via Problem 1's cache — is visible to the gate as "yes, this happened, here's the prior output." The gate stops rejecting on "this run's comments don't show all the required actions."

Gate context should include:
- current managed description sections for the state;
- current run step records;
- prior successful step records reused by cache hits;
- cumulative diff or large-diff summary;
- created tickets / rejected update files;
- build/test evidence when available.

**Gate-check caching.** Gate checks themselves participate in the deterministic-skip system. The gate's input bundle is the gate prompt template + diff base + all upstream `section_output_hash` values + the current state's persisted step records. If the bundle hash matches a prior gate run with `outcome = COMPLETE`, the gate skips with `kind:cache_hit`.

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
- Reads chronological agent comments, managed sections, and `step_result` history.
- Produces a compact "Run History Summary" managed section or one summary comment.
- Preserves human/operator comments as authoritative inputs by default.
- May delete/archive old agent comments only when the provider supports it and the operator explicitly opts in.
- Never deletes evidence needed for deterministic hashing; hashes use persisted records and current sections, not old comments.

This should be a separate ticket after the rerun redesign lands.

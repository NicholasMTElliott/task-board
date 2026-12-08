# UX1: Trustworthy decisions and quick wins (web board)

Target file: `docs/plans/UX1-decision-trust-quick-wins.md`. Source: [UX review 2026-12-08](../reviews/2026-12-08-ux-review.md), owner decision D15.

## Goal

When the owner opens a decision:
- The form matches the decision the card is actually waiting on, and a draft answer is never lost.
- The proof shown is the proof for that decision.
- The board says honestly what happens next: how many steps will stop for the owner, what blocks the card, which merge was recorded.
- After deciding, the owner stays on the receipt with **Review next** focused.

Scope: review problems 1–5 and 7–9, the three "Quick" rows and the first two "Medium" rows of §5.

## Review claims checked against the code

1. **Problem 5 is partly wrong.** The worker already attaches the server check output as `log` evidence captioned `Server check: {cmd} → PASS` (`StepLoopRunner.cs:431-436`). Real problems:
   - It isn't linked from the check badge.
   - `checkOutput`/`checkExitCode` from `/steps` are never rendered (only in `web/src/api.ts:62`).
   - Only the caption separates it from agent evidence. An agent can attach a `.log` captioned the same way (captions are agent-written, `StepFiles.cs:220`; kinds come from file extensions, `StepFiles.cs:153-165`, so an agent can produce `log` but not `diff`).
   - Fix: show the output from the database column; compute evidence `source` on the server.
2. **Problem 4 is understated.** A step with no check command never auto-accepts: `StepCheckRunner.cs:101` returns `"none"`, and `StepLoopRunner.cs:441-444` requires `"pass"`. So "No step waits for you; each is accepted when its check passes" (`web/src/Steps.tsx:62-64`) is also wrong in Checkpoints mode whenever a step has no check. `web/e2e/steps.spec.ts:45` asserts "1 step waits for you" while seeding step 3 with `check: null`; two steps actually wait.
3. **Problem 1 is wider.**
   - Step questions: if `/questions` fails on a Step Review card with a failed-attempt question, `StepDecision` renders (`Ticket.tsx:59`). Its "Retry with this answer" rejects the attempt directly (`BoardApi.Steps.cs:80-92`, `PgStepStore.cs:382-400`), leaving the `card_question` rows open, so Home shows a stale question.
   - A failed `/steps` load is swallowed (`Ticket.tsx:21`). Step Review then falls through to the generic box: a textarea with no buttons (`actionsFor` returns `[]`, `board.ts:115`).
   - The generic "answer" makes two requests, a comment then a move (`Ticket.tsx:73-78`), contradicting "Decisions are all or nothing" (`docs/WebBoard.md:137`).
4. **Problem 2: the fixture text is not what the worker writes.** `history.spec.ts:11` uses "Nothing changed since the last run." The real cache-hit body is `**Step: x** — cache hit … Skipped: inputs unchanged since run …` (`AgentRunner.cs:1122-1126`). The boilerplate regex `^Step: \S+$` (`board.ts:161`) doesn't strip it, so the verdict would read "Step: estimate_ticket — cache hit". Same bug, different text.
5. **Problem 3 is stronger.** `workflow.steps.json` (the API and worker default) has no `dependencyPolicy`, so `DependencyGuard.cs:89` never blocks and every BLOCKER shown in that workflow is false. Also confirmed:
   - The API returns all dependencies, satisfied or not (`BoardApi.cs:109,117`).
   - Neither blocker box renders for plan, step or question decisions (`Ticket.tsx:61,173`; `ask` is non-empty, `board.ts:63-66`).
6. Minor: the "Size" legend is at `web/src/Home.tsx:142` (the fieldset is at :141).
7. Already true:
   - Ticket is keyed by card (`App.tsx:100`), so a draft can't leak across cards.
   - Sections restore focus to Edit after saving (`Sections.tsx:46-52`).
   - Only worker events set the merge banner (`board.ts:181-182`), but any agent text can trigger it.
8. Not a bug: priority can be set on create via `fields.priority` (`BoardApi.cs:234-237`), but the New card form doesn't offer it (`Home.tsx:125`). Out of scope.

## Slices (delivery order; each ships alone with tests green)

Slices 1–5 are mostly UI. Slices 6–8 are server-resolved and delivered independently. Slice 9 depends on slice 8's dependency rule.

### Slice 1: Decision loading, draft retention, atomic generic decisions (P1; Medium row 1)

**Owner sees**
- "Loading this decision…" while loading, never a wrong form.
- First-load failure: "Couldn't load this decision: {error}" plus **Try again**, and no generic form.
- Refresh failure: current questions and typed answers stay, with a banner "Couldn't refresh. Your answers are kept. [Try again]".
- Drafts survive a failed refresh, navigating away and back, and slow responses.
- If the agent replaces its batch, the new questions show, plus a notice with the earlier notes as plain text.
- Generic decisions (approve design, approve and merge, legacy answer, accept as is, park) post the note and the move in one transaction, refused if the card moved since it was opened.
- Plan approval is refused if the plan changed since it was opened.

**Files**
- Web: `web/src/Ticket.tsx` (state machine, request sequencing, gating); `web/src/Questions.tsx` (drafts as props; batch-change notice); new `web/src/drafts.ts` (`useQuestionDrafts(project, cardId)`, sessionStorage); `web/src/api.ts` (`decide()`, `approveContract(…, stepIds)`).
- Board lib: `lambda/src/TaskBoard.Board/CardEffect.cs` (`ExpectColumn`); new `CardMovedException.cs`; `Clients/Db/DbTaskBoardClient.cs` (`DecideAsync`); `Steps/PgStepStore.cs` (`DecideContractAsync` step-set check).
- API: `lambda/src/TaskBoard.Api/Board/BoardApi.cs` (endpoint and filter mapping); `BoardApi.Steps.cs`.

**UI rules (binding)**
- Each resource (card, questions, steps) is `{status:"loading"} | {status:"ok", data} | {status:"failed", error, last?}`.
- Each fetch carries a sequence number; a response older than the newest applied one is dropped.
- A decision submit bumps an epoch; responses to requests started before it are dropped.
- Which form shows in the owner lane:
  - Questions `ok` and non-empty → `QuestionsDecision`.
  - Questions loading, or failed with no earlier data → loading or retry state.
  - Questions failed with earlier data → keep it, with the refresh banner.
  - The generic form shows only when questions are `ok` and confirmed empty.
  - In the plan and step review columns (Contract Review / Step Review) the generic form never shows; a `/steps` failure shows retry.
- Drafts use the sessionStorage key `aiboard:q:{project}:{cardId}:{questionId}`, cleared after a successful send. Drafts for question IDs no longer open move into the "questions changed" notice until dismissed.
- The batch stays fully expanded (D15).

**API**
- New `POST /api/projects/{p}/cards/{id}/decide`. Body: `{ "fromColumn": "Designed", "to": "Ready for Contract", "note": "optional" }`.
  - `204`: applied via `CardEffect(MoveTo: to, Comment: note, CommentAuthor, ExpectColumn: fromColumn)` in one transaction.
  - `400`: unknown `to`, or `note` over 4000 characters.
  - `404`: card in another project.
  - `409`, with these messages:
    - "This card moved since you opened it. Its current decision is shown now."
    - `WorkingMessage`.
    - "This card has open questions. Answer them in the questions form."
- `POST …/contract/approve` takes an optional `{ "stepIds": [...] }`. If the set doesn't equal the non-stale step IDs → `409 "The plan changed since you opened it. The new plan is shown now."` With no body, it behaves as today.
- `POST …/move` is unchanged and stays the manual "Move to…".

**Data.** `board_card.column_name` (the existing `CardEffect` `SELECT … FOR UPDATE`); `card_question.status='open'` in the same transaction; `task_step.step_id WHERE NOT stale`.

**Tests**
- e2e, new `web/e2e/decision-loading.spec.ts` (`page.route` to fail or delay; `page.clock` for the 10 s poll):
  - A refresh fails mid-typing: text kept, banner shown, the generic form never appears, and send works after retry.
  - Slow `/questions` (2 s) → loading, never the generic form.
  - First-load failure → retry, no generic form.
  - A Step Review card with a step question and `/questions` failing shows no StepDecision and no "Retry with this answer".
  - Changed batch (withdraw and re-ask via the seed) → new questions plus the old draft in the notice.
  - A draft survives navigating to the parent and back.
  - A late poll after Send doesn't bring the form back.
  - A plan replaced before approval → 409 message and the new plan.
  - axe in light and dark on the loading and retry states.
- Fixtures: `withdrawQuestions`, `replaceSteps`.
- API, new `DecideEndpointTests.cs`:
  - The move and comment are atomic.
  - A column mismatch → 409 with no comment written.
  - A working card → 409 with nothing written.
  - Open questions → 409.
  - Other project → 404.
  - Unknown `to` → 400.
  - Contract approve: matching ids → 204; mismatch → 409 with status still `proposed`; no body → 204.

**Risks**
- sessionStorage holds draft text in the tab (same origin; cleared on send).
- Tests expecting "Answer saved, but moving the card failed" are removed, since the path is now atomic.

### Slice 2: Receipt stays, Review next focused (D15)

**Owner sees.** After any ticket-page decision (plan approve or send back, step accept or send back, answers, generic decide):
- The receipt stays in place, with **Review next: #43 {title}** (a link) and **Back to inbox**.
- Focus goes to Review next, or to Back to inbox with "Nothing else needs you right now." when the queue is empty.
- There is no auto-advance.
- Following Review next focuses the new ticket's `h1` (`tabIndex=-1`).
- Dismiss stays.

**Files.**
- `web/src/App.tsx`: pass `queue = rankForOwner(you-lane cards)` to Ticket; set an in-app-navigation flag on hashchange.
- `web/src/Ticket.tsx`: a `Receipt` with a ref and a focus effect; `h1` focus after in-app navigation.
- `web/src/styles.css`.

**API.** None. Next = the first queued card that isn't the current one.

**Tests.** e2e, `web/e2e/receipt.spec.ts`:
- Accept with two others waiting → "Step 2 accepted.", Review next focused and naming the next card, URL unchanged, decision region gone.
- Enter opens the next card with its `h1` focused.
- Answering questions behaves the same way.
- Empty queue → Back to inbox focused.
- Phone: Review next is in the viewport.
- axe in light and dark.

**Risks.** The 10 s poll must not remount the receipt. It sits outside the conditional decision tree, and a `page.clock` test checks that focus survives a poll.

### Slice 3: Step Review proof (P5; Quick row 1)

**Owner sees**
- The header reads "Step 2 of 3 · Attempt 2". Fix steps read "Fix F-1 (code review round 1)".
- A retry leads with **You asked:** plus `ownerNote` (plain text, collapsed after 6 lines).
- "Check passed · exit 0" with a **Server check output** disclosure, from `attempt.checkOutput` (database), as plain text.
- The evidence list no longer repeats the server log. Items are labelled **From the server** (diff, or the matching check log) or **Attached by the agent**.
- **Compare with attempt 1** (before Accept) shows that attempt's verdict, "Sent back: …", check and output, and evidence. Images load only when opened.
- Earlier attempts in the timeline become disclosures with the same contents.
- After "Show evidence N", **Back to criterion** returns focus to the criterion button.

**Files**
- `web/src/Steps.tsx`: `StepDecision` `position` prop; `AttemptProof`, `ServerCheck`, `CompareAttempt`; evidence ids `ev-s-{id}`.
- `web/src/Questions.tsx`: `ev-q-{id}`. Today's fake ids `q.id*100+i` (`Questions.tsx:82-85`) can collide with step evidence ids.
- `Ticket.tsx`, `api.ts`, `styles.css`.
- `lambda/src/TaskBoard.Board/Steps/StepModels.cs`: `EvidenceView` gets a trailing `string Source = "agent"`.
- `PgStepStore.cs`: evidence query.

**API.** `GET …/steps` adds `steps[].attempts[].evidence[].source: "agent" | "server"`:
- `server` when `kind='diff'`.
- `server` when `kind='log'` and `artifact_sha256 = encode(sha256(convert_to(a.check_output,'UTF8')),'hex')`.
- `agent` otherwise.

**Data.** `step_attempt.{n, owner_note, check_status, check_exit_code, check_output}`, `step_evidence`, `task_step.{label, kind, rework_round}`.

**Tests**
- e2e, `steps.spec.ts`:
  - The attempt-2 header and "You asked: …".
  - The output disclosure opens with the keyboard.
  - The server log isn't duplicated in the evidence list.
  - Spoof: an agent log with the server-style caption but other content → "Attached by the agent".
  - Compare shows attempt 1's image and note.
  - Criterion → evidence → Back to criterion.
  - axe in light and dark.
- Fixture: `AttemptSeed.checkExitCode`.
- API, new `StepEvidenceSourceTests.cs`: diff → server; matching log → server; same caption with other content → agent; image → agent.

**Risks.** The source match relies on the worker hashing exactly `check.Output` (true today, `StepLoopRunner.cs:430-434`). A test pins it.

### Slice 4: Plan review states the real stop count and offers the mode (P4; Quick row 2)

**Owner sees.** The plan decision shows a **When do you check steps?** radio group ("Only planned stops" / "Every step"). It uses the existing `POST …/approval-mode`, updates the summary at once, and reverts with an alert if the server refuses. The summary:
- **Every step:** "You review all 4 steps, one at a time."
- **Checkpoints, s > 0:** "You review 2 of 4 steps: 1 marked by the plan, 1 with no automatic check. The rest are accepted when the server check passes. A failed check or a BLOCKER also stops for you."
- **Checkpoints, s = 0:** "No planned stops: each step is accepted when the server check passes. A failed check or a BLOCKER still stops for you."
- Each step tag says why it stops: "Stops for you: marked" or "Stops for you: no automatic check".
- A note says "Code review may add fix steps."

**Files.** `web/src/Steps.tsx`: extract `ApprovalModeControl` from `StepTimeline` and use it in `ContractDecision`; a pure `planStops(steps, mode)`. Plus `styles.css`.

**API.** None.

**Data.** `task_step.needs_owner`, `task_step.check_command`, `board_card.approval_mode`. The rule mirrors `StepLoopRunner.cs:441-444`: auto-accept needs checkpoints mode, `!needs_owner`, check `pass` and no BLOCKER.

**Tests.** e2e, `steps.spec.ts`:
- Fix the assertion at :45.
- Counts for flagged, no-check and every-step cases.
- Switching the mode updates the copy and the seed reads back `approval_mode`.
- A 500 reverts the radio and shows an alert.
- Arrow-key operation.
- axe in light and dark.

### Slice 5: Phone and intake polish (P7, P9; Quick row 3)

**Owner sees**
- **Step and plan decisions:**
  - Only **Accept step N** and **Request changes** show at first.
  - Request changes reveals the labelled textarea (focused) plus **Send back with changes** and **Cancel**. The text is kept across toggles.
  - A failed attempt still shows its answer box, since that is its only action.
- **Timeline rows:** the status chip and check badge get their own wrapping row (`.step-status`, `grid-column: 2 / -1` on phone).
- **Phone ticket head:** the `h1` (`#42 Title`) drops to `--step-1`, so the decision question is the large text; the type and column line joins the tag row.
- **Ticket head metadata:** "Task · P1 · Estimate 3 · in Step Review", when those values exist.
- **New card:** the legend reads **Card type**, with Task selected by default. No tier yet.

**Files.** `Steps.tsx`, `Ticket.tsx`, `Home.tsx`, `styles.css` (near :238 and :263; ticket head media query).

**API.** None.

**Tests**
- `theme.spec.ts`, phone test rewritten:
  - Without scrolling, `.ask` and `.check-line` are in the viewport.
  - The first evidence image is above Accept.
  - There is no textarea between the evidence and Accept.
  - `.step-status` doesn't overlap `.step-label`.
  - At 200% root font size, Home and Step Review don't scroll sideways.
- Send-back tests click Request changes first; reveal, cancel and retain.
- "Card type" legend with Task checked.
- The metadata line.
- axe in light and dark.

### Slice 6: Server-resolved decision proof (P2 part 1; Medium row 2)

**Owner sees**
- The verdict above "Approve the design?" or "Approve and merge?" comes from the result that produced the decision (for example `create_design`), never from a cache hit, gate notice or run notice.
- A provenance line: "From: Step: create design · 10:14".
- Gate warnings from the same run follow.
- No match → "No agent result is recorded for this decision. Read What happened below before deciding."
- Plan, step and question decisions keep their structured proof.

**Files**
- `lambda/src/TaskBoard.Api/Board/WorkflowColumns.cs`: parse `States`, each with name, column, gateType, `steps[{name, section}]` and transitions. A transition is a string, or an array of `{type:"moveToColumn", value}`. Derive `TerminalColumns` and `ManualEntryColumns`.
- New `DecisionProof.cs`: a pure static `Resolve`.
- `BoardApi.cs`: `HistoryAsync` also returns the event records.
- `web/src/api.ts`, `Ticket.tsx`, `board.ts`: delete the `latestAgent` use.

**API** (`GET …/cards/{id}`)
- `history[]` adds `eventId` (null for comments), `state` and `outcome`.
- New field:
  ```json
  "decisionProof": { "status": "events" | "structured" | "missing" | "none", "eventIds": [812, 815], "sectionKey": "design" | null }
  ```

**Rules (binding)**
- **`none`:** the column isn't manual_gate or holding.
- **`structured`:** the card has open questions, OR the column is the `producesContract` state's COMPLETE target, OR it is the `step_loop` state's NEEDS_INFO target.
- **Producers:** states with any transition outcome O pointing at this column.
- **Error columns** (reached via ERROR or MERGE_CONFLICT): the latest event with outcome ERROR or MERGE_CONFLICT, excluding `cache_hit` and notice kinds.
- **Other columns:**
  - A producer's primary step is its first step with an explicit `section`, else its first step.
  - The headline is the latest `step` event for (producer state, primary step) whose outcome is one of that producer's outcomes into this column.
  - Else, the latest `step` event of any producer state with a matching outcome.
  - Then append `gate` events with the same `run_id`.
- **`sectionKey`:** the primary step's section, if present on the card.
- **`missing`:** nothing matched.

**Data.** `card_event.{event_id, kind, state_name, step_name, run_id, outcome}`, `card_section.section_key`, `card_question`, and the workflow file.

**Tests**
- New `DecisionProofTests.cs` (pure resolver against `workflow.steps.json` and `workflow.classic.json`):
  - A Designed card with a later `cache_hit` → `create_design`.
  - Missing state.
  - Error → latest ERROR event.
  - A gate event from the same run is appended.
  - Structured cases.
  - Comments are never chosen.
- `WorkflowColumns` parses array transitions.
- Endpoint: history fields present.
- e2e: `history.spec.ts`/`ticket.spec.ts` seeds gain `state` and `outcome`, and the verdict equals the `create_design` line. Missing-state text.

**Risks.** Events migrated by V34 may lack `state_name`, so those cards show missing proof (explicit). The rules depend on workflow shape; the classic-workflow tests pin them.

### Slice 7: Merge receipt on Done (P2 part 2)

**Owner sees**
- "Done. Merge recorded on mainline: merge commit a1b2c3d4e5f6 (accepted step tip d4e5f6a7b8c9)."
- Or "Done · merge receipt unavailable", with the reason "no receipt recorded" or "the receipt is for older work".
- No phrase matching and no hard-coded `mainline`.

**Files.** New `lambda/src/TaskBoard.Api/Board/MergeReceiptView.cs` (pure `Resolve(events, MergeExpectation?)`); `BoardApi.cs` (card detail takes `PgStepStore`); `board.ts` (replace `outcomeLine`); `Ticket.tsx`, `api.ts`.

**API** (`GET …/cards/{id}`; null unless the card is in a terminal column):
```json
"merge": { "status": "recorded" | "unavailable", "reason": null | "no_receipt" | "older_tip",
           "branch": "mainline", "mergedSha": "<40 hex>", "acceptedSha": "<40 hex>" | null, "recordedAt": "…" }
```

**Data**
- The latest `card_event` with `kind='run'`, `data->>'merge_receipt'='true'` and `merged_sha`, as written by `MergeRunner.WriteReceiptAsync`.
- Step cards: the receipt's `expected_sha` must equal `PgStepStore.GetMergeExpectationAsync(...).ExpectedSha`, with no problem and no unaccepted step. This mirrors `FindVerifiedMergeReceiptAsync(requireExpected)`.
- The API never runs git; D14 stays in the worker.

**Tests**
- New `MergeReceiptTests.cs`:
  - A current-tip receipt → recorded, with all fields.
  - An older tip → `older_tip`.
  - None → `no_receipt`.
  - A classic card without `expected_sha` → recorded.
  - A person's "merged into mainline" comment → unavailable.
  - A non-terminal card → `merge: null`.
- e2e: rewrite `ticket.spec.ts:49-69` with `event(…, {data})` and `receipt(...)` fixtures; axe in light and dark.

### Slice 8: Dependency state with the worker's policy (P3)

**Owner sees**
- Satisfied prerequisites are no longer shown as BLOCKER.
- Unsatisfied ones appear once, directly above whichever decision is shown (or under the header when there is none). Each links the prerequisite and says what is available there, for example "#12 Import DB is in Tested: needs you: Approve and merge?", via `askFor` and `laneOf`.
- When the policy enforces: "BLOCKER: agents won't run Approved until these are done."
- When it doesn't: "Depends on" as a note, plus "Agents don't wait for it on this board."

**Files**
- New `lambda/src/TaskBoard.Board/Clients/DependencySatisfaction.cs`: `IsSatisfied(CardDependency, ISet<string> satisfiedColumns)` and `IsClosedSatisfied`, moved out of `DependencyGuard`.
- `DependencyGuard.cs`: calls the shared rule (pure refactor).
- `WorkflowColumns.cs`: parse `dependencyPolicy {enabled, enforcedStates, satisfiedColumns}`. An empty `satisfiedColumns` means the terminal columns, as in `GetTerminalColumnNames`. Match worker semantics: case-insensitive, state name or column.
- `BoardApi.cs`; `Ticket.tsx` (one `DependencyNote`); `api.ts`.

**API.**
- `blockedBy[]` adds `satisfied`.
- New `"dependencyGate": { "enforced": bool, "holdsAt": [...] }`, where `enforced` = enabled AND `enforcedStates` non-empty.

**Data.** `board_card_dependency`, the blocker's `column_name` and `is_closed`, and the workflow `dependencyPolicy`.

**Tests**
- New `DependencyStateTests.cs`:
  - Blocker in Done → satisfied.
  - Closed blocker → satisfied.
  - Blocker in Designed → not satisfied.
  - The steps workflow → `enforced:false`.
  - A temp workflow with the policy on → `enforced:true` and `holdsAt`. `ApiFactory` gets a `WorkflowPath` init property.
- The worker `DependencyGuard` tests pass unchanged.
- e2e:
  - A satisfied blocker is hidden.
  - An unsatisfied one shows once beside a question decision and once beside a step decision (`.dependency-note` count is 1), with a working link.
  - axe in light and dark.
- Fixture: `depend()`.

### Slice 9: Inbox ranking with a real wait and one reason line (P8; D15)

**Owner sees**
- Order among equally urgent cards: **priority**, then **open tasks that depend on this card** (more first), then **longest waiting**, then card id.
- The top card shows one reason, comparing it with the second card:
  - "First: a failed run stops this card until you act."
  - "First: an agent is waiting for your answer."
  - "First: an agent is paused mid-task until you check this step."
  - "First: priority P1."
  - "First: 2 open tasks depend on this."
  - "First: waiting longest, since Tue 09:14."
  - "First by card number."
  - With a single card: "Waiting since 09:14 (3 h)."
- Every tile shows a priority tag when set, and "waiting 3 h" in its meta line.
- The Step Review ask reads "Step 2, attempt 2 is ready for you to check".
- Backlog: New card stays first. More than 5 backlog cards collapse into `<details><summary>Backlog cards (18)</summary>`.

**Files**
- New migration `db/migrations/V38__card_column_entered.sql` (the next free V number at implementation time).
- `DbTaskBoardClient.cs`: `BoardCard.ColumnEnteredAt`.
- `DbCardDependencyClient.cs`: `GetOpenDependentCountsAsync(project, excludedColumns)`.
- `PgStepStore.cs`/`StepModels.cs`: `StepProgress.CurrentAttempt`.
- `BoardApi.cs`; `board.ts` (`rankForOwner`, `rankReason`, `waited()`); `Home.tsx`, `api.ts`, `styles.css`.

**Migration**
- `ADD COLUMN column_entered_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()`.
- Backfill `= updated_at_utc` (approximate).
- A `BEFORE UPDATE OF column_name` trigger sets `NEW.column_entered_utc := NOW()` when `NEW.column_name IS DISTINCT FROM OLD.column_name`. That catches every move path.

**API** (`GET …/cards` summaries): `waitingSince`, `unblocks`, `steps.currentAttempt`.

**Data**
- `waitingSince`: `column_entered_utc`.
- `unblocks`: `COUNT(DISTINCT blocked_card_id)` over dependencies whose blocked card is in the project, open, not in a satisfied or terminal column, and not in manual_entry. One query per list.
- `currentAttempt`: `MAX(n)` for the current step, folded into the progress query.

**Tests**
- New `InboxRankDataTests.cs`:
  - `waitingSince` changes on API move, `/decide` and a contract decision.
  - It doesn't change on comment, section edit or field set.
  - `unblocks` excludes Done, closed and Backlog dependents.
  - `currentAttempt` is right.
- Worker: `ColumnEnteredAt` moves on a move, not on `SetFieldAsync`.
- e2e, `home.spec.ts`:
  - Three Tested cards of equal priority: the one with 2 dependents ranks first, then 3 h before 10 min, then id.
  - The exact reason line for each factor.
  - Priority tag shown.
  - A backlog of 8 collapses, and New card is reachable before the summary.
  - A backlog of 5 or fewer shows the list.
  - Phone; axe in light and dark.
- Fixture: `waiting()`.

**Risks**
- The migration touches a hot table (one column, one BEFORE trigger); V32's AFTER notify trigger is unaffected.
- Backfilled waits are approximate.
- `unblocks` counts whether or not the policy enforces, hence the copy "depend on this", not "releases".

### Slice 10: Docs and records

- `docs/WebBoard.md` sections:
  - What you see: ranking, reason line, Review next.
  - Ticket: proof provenance, single dependency note, merge receipt.
  - Steps: attempt, You asked, server output, compare, plan stop count and mode.
  - Questions: drafts kept; batch expanded.
- `docs/Roadmap.md`: a UX1 row.
- Memory bank: the Web UI and Web API paragraphs, in the final pass.
- D15 already records the owner decisions; add a decision only if implementation forces a new owner choice.

## Binding decisions

1. After any owner decision on the ticket page, the receipt stays and **Review next** gets focus (Back to inbox when the queue is empty). No auto-advance.
2. Inbox order: urgency (Error, Questions, Step Review, approvals), then priority, then `unblocks` (higher first), then `waitingSince` (older first), then card id. The top card shows exactly one reason line naming the factor that separates it from the second.
3. Question batches stay all expanded. No pager.
4. A decision box renders only from resolved data. The generic form needs confirmed-empty questions and never appears in the plan or step review columns. A failed refresh keeps the last data.
5. Question drafts live in sessionStorage keyed by project, card and question ID, cleared on successful send.
6. Generic decisions use the atomic `POST /decide` with `fromColumn`. `/move` stays for manual moves.
7. Server check output comes from `step_attempt.check_output`, never from evidence captions. Evidence `source` is computed on the server.
8. One shared dependency rule in the Board lib. When the policy doesn't enforce, the board says "Depends on", not BLOCKER.
9. `waitingSince` is the column-entry time, kept by a database trigger; older rows are backfilled from `updated_at_utc`.
10. Decision proof never comes from `cache_hit` or notice events. Missing proof is explicit.
11. The merge receipt is read only. The API matches it to the current expected tip via `StepChain` and never runs git. The D14 guard stays in the worker.
12. All agent text is plain text: proof bodies, check output, owner notes, receipt fields.
13. No new npm or NuGet packages. Timing tests use Playwright `page.clock` and `page.route`.

## Out of scope

- Focus view (UX2); live push / SSE (UX3); section conflict compare (P6, UX2).
- The one-question pager (rejected, D15).
- ETAs; S/M/L tiers; priority and estimate editing; the Pipeline view; plan totals.
- Phase 4/5 items; the `includeStale` archive.
- Worker changes beyond the `DependencyGuard` refactor.

## Proof (under a minute)

Screenshots in `web/test-results/screens/`:
1. `ux1-question-refresh-failed.png`
2. `ux1-receipt-review-next.png`
3. `ux1-step-review-attempt2-light.png` and `-dark.png`
4. `ux1-step-review-phone.png`
5. `ux1-plan-mode.png`
6. `history-light.png` (re-shot)
7. `ux1-done-receipt.png` and `ux1-done-no-receipt.png`
8. `ux1-dependency-note.png`
9. `ux1-home-ranking.png` and `-phone.png`
10. `ux1-new-card.png`

Plus the `npm run test:e2e` summary (desktop and phone) and `dotnet test` with `AIBOARD_TEST_REQUIRE_DB=1`.

## Amendments from the Fable plan review (binding; they override the slices above where they conflict)

**Re-slicing.**
- Slice 1 splits:
  - **1a:** UI state machine and drafts; no server change. This is the High fix and ships first.
  - **1b:** `/decide` and contract `stepIds`.
- The priority tag and the backlog collapse move from slice 9 to slice 5 (UI only).
- Slice 9 = the migration, `waitingSince`/`unblocks`/`currentAttempt`, and the reason line. It does not depend on slice 8: terminal columns come from `WorkflowColumns`.

**A1. Slice 6 Error headline (replaces the Error rule).** The latest of:
- a `step` or `optional` event with outcome `ERROR`;
- a `run` event with outcome `error` or `result` (case-insensitive);
- a `step_loop` event with step `halt`.

Never use these kinds: `cache_hit`, `shutdown_notice`, `rate_limit_notice`, `dependency_blocked`, `completion_progress`, or `run` with outcome `warning`, `git_note`, `merge_kickback` or `merge_receipt`. All comparisons are case-insensitive. Tests seed these exact worker shapes: `AgentRunner.cs:1427` (run/error), `StepLoopRunner.cs:596,613` (step_loop halt), `MergeRunner.cs:687` (run/result), `AgentRunner.cs:1140` (step ERROR).

**A2. Slice 3 evidence source (replaces the source rule).**
- "From the server" applies only to `diff` evidence and to the check output rendered from `step_attempt.check_output`.
- Never label a `log` as server.
- The hash match is used only to hide the duplicate of the server log, and only when `check_output <> ''`. Compute the hash in C# with the same `Encoding.UTF8.GetBytes` the worker uses, not in SQL.
- The API field is `source: "server"` (diff only) or `"agent"`, plus `duplicatesCheckOutput: bool`.
- Spoof tests: an empty agent `.log`, and an agent `.log` identical to the check output. Neither is labelled server; the identical one is only hidden as a duplicate.

**A3. Producer matching.** `card_event.state_name` holds the workflow state's `name` (`AgentRunner.cs:1128,1139`). Match it to the workflow `name`, falling back to the state key, case-insensitively. A gate append needs the same `run_id` AND `kind=gate`.

**A4. `CardEffect` with `ExpectColumn`.** One transaction, in this order:
1. Project-scoped `SELECT … FOR UPDATE`.
2. Column mismatch → `CardMovedException`.
3. Open-questions check.
4. Working check.
5. Comment.
6. Move.

409 precedence: moved, then questions, then working. Map `CardMovedException` in the API group filter (`BoardApi.cs:51-55`). Contract approve: the `stepIds` comparison runs after the conditional `contract_status` UPDATE in the same transaction (`PgStepStore.cs:425-438`). Step ids change on re-propose (`PgStepStore.cs:161`).

**A5. Keep-last-data for every resource.**
- Card, questions and steps all follow `failed + last data → keep the form + refresh banner`. Retry-only appears on first load.
- Persist in `drafts.ts`: question drafts, the step and plan reject notes, and the generic note.
- Key formats:
  - `aiboard:q:{project}:{cardId}:{questionId}`
  - `aiboard:n:{project}:{cardId}:{kind}`, where `kind` is `step-{stepId}`, `plan` or `generic`
- Clear on a successful send.

**A6. Question draft content** = `{selected, text}` (`Questions.tsx:13-18`). Both persist. The changed-batch notice shows the old text plus the chosen option labels.

**A7. Manual "Move to…"** calls `/move` only and never posts the note (`Ticket.tsx:66-78,209`). Only the decision buttons use `/decide`.

**A8. Review next.**
- The target updates live on each poll in the same DOM node (stable key), so focus survives.
- No live-region announcement on change.
- If the queue empties while focus is on it, the text switches to "Back to inbox" in place.
- `h1` focus after in-app navigation waits for the first successful card load (the `h1` isn't rendered while loading, `Ticket.tsx:38-42`).

**A9. Slice 7 reasons.**
- Add `reason: "not_merged"`: no receipt and no event from the `system_merge` state (stories via Waiting for Tasks, manual moves to Done). It renders as plain "Done.".
- Mirror `MergeRunner.cs:572-573` exactly:
  - no step rows → no `expected_sha` requirement;
  - step rows but no live steps → unavailable.

**A10. Slice 8 data.** `blockedBy[]` entries add `type` and `working`, so `askFor`/`laneOf` work without the card list. The `enforced:true` copy is e2e-tested by stubbing the card detail with `page.route`, since the e2e API is pinned to `workflow.steps.json`.

**Nits.**
- **Migration:** run the backfill before creating the trigger. Note "stop worker and API before migrating" as for V34. Document that `NOW()` is transaction start time.
- **`page.clock`:** `clock.install()` before `goto`; App's own 10 s poll fires too.
- **`planStops`:**
  - A whitespace-only check counts as no check.
  - A step that is flagged and has no check counts once, as "marked".
- **Compare:** label it "Compare with previous attempt (n−1)".
- **Fixtures:** `web/e2e/fixtures.ts:98-103` already takes `state` and `outcome`; add `data` for receipts.

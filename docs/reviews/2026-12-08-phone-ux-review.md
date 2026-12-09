# Phone UX review (2026-12-08)

Independent review of the phone experience after Stage UX1, by Codex `gpt-6.2-astra` (read-only). Input: the phone tour (`web/e2e/phone-tour.spec.ts`, 29 screens × light/dark at 412 × 839) plus `web/src`. It is the input for Stage UX2.

Note on ranking: D15 orders inbox **ties** by priority, then tasks unblocked, then wait, after the kind order (Error → Questions → Step Review → approvals). The review brief stated it as a global order; the implementation follows D15.

---

- **Keep Home.** The first card explains why it needs attention, the whole tile is tappable, and the empty inbox is clear. Give intake a reachable entry and make the remaining queue easier to scan.
- **Redesign the phone ticket around the decision.** In the captured plan, step, and design reviews, the primary button starts at about 1,610, 2,100, and 2,280 CSS px respectively. Bring the question, decisive proof, and action into the same viewport.
- **Use UX2 Focus for this.** One card, one decision, an explicit receipt, then **Review next**. Preserve the OS-following slate palette and the fully expanded question batch. Keep the full card one tap away.

## What the phone tour establishes

I opened all 29 light/dark pairs. The tour index records **412 × 839 CSS px**, despite the brief describing 390 px. All 58 captures report zero horizontal overflow. Positions below are approximate document coordinates from the full-page PNGs, measured from the top. The wireframes target 390 px. The captures do not exercise a physical keyboard opening, browser chrome, or a Cloudflare Access sign-in round trip. `web/test-results/screens/phone-tour/INDEX.md`, `web/e2e/phone-tour.spec.ts:24`

**Legibility and touch.** Keep the roughly 17 px body and 15 px metadata. Muted text on slate measures 5.14:1 in light and 9.82:1 in dark. Blocker text on its wash measures 5.53:1 and 7.80:1. Labels carry the meaning in both. The light primary buttons measure about 46 px high in the captures. The Board breadcrumb, single-line disclosure summaries, evidence numbers, Clear choice, and type/mode radio labels often have only a 20–32 px high hit area. Padding on a surrounding section does not enlarge its summary. Keyboard focus has a visible outline. `web/src/styles.css:20`, `:34`, `:62`, `:87`, `:164`, `:169`, `:268`, `:296`, `:352`

### Screen-by-screen findings

Screenshot names below are in `web/test-results/screens/phone-tour/`. Each finding covers both themes.

| Screens | What works | What costs the owner time or confidence |
|---|---|---|
| **Home, 01–04** · `02-home-lanes-collapsed-light.png` | Empty Home explains where work will appear. Populated Home shows the P0 failure, age, and reason first. Backlog and Done open on demand. | The project picker and email occupy two header rows. One long title dominates the first tile. The second tile starts above the fold, but its question is below it. Expanded lanes repeat status tags on every row. `App.tsx:83`, `Home.tsx:24`, `Home.tsx:56`, `styles.css:134` |
| **New card, 05–06** · `06-new-card-form-filled-dark.png` | Title takes focus. Task defaults correctly. The type descriptions and “What should be true when it’s done?” are good prompts. | Intake lives below six decisions and five in-progress cards in this seed. Add to backlog sits near y=2,785. The long title shows only its tail while editing. Radio rows are shallow, and keyboard fit is unverified. `Home.tsx:136`, `Home.tsx:167`, `styles.css:164` |
| **Design, sections, editor, history, 07–11** · `07-ticket-design-approval-light.png`, `09-ticket-section-editor-dark.png` | The real design, author, same-run gate, and distinct Save/Cancel are available. Leaving the editor restores focus. | The first viewport starts the expanded Design section. The same prose returns as decision proof and history. The actual question starts around y=1,580. The editor and approval can coexist while the owner has unsaved text. “Three lines” of history can be three long paragraphs. `Sections.tsx:28`, `Sections.tsx:46`, `Ticket.tsx:288`, `Ticket.tsx:296`, `Ticket.tsx:463` |
| **Plan and merge, 13/20** · `13-ticket-plan-review-light.png`, `20-ticket-tested-approve-merge-dark.png` | The plan correctly says two of five stops and explains why. Merge identifies the code-review source and same-run gate. | Plan mode, count, and early steps fit first. Approve follows every criterion. Merge spends most of its first screen on one wrapped verdict. Its gate just fits, but the optional note pushes Approve to y≈970. A source newline is a poor phone summary boundary. `Steps.tsx:154`, `Steps.tsx:163`, `board.ts:187`, `Ticket.tsx:313` |
| **Story, dependency, working, retry, backlog, 12/25–28** · `12-ticket-story-with-children-light.png`, `25-ticket-dependency-note-dark.png` | Child rows are easy to tap. The dependency names the prerequisite and says this workflow does not wait. Worker identity and retry timing are readable. Backlog has one clear action above the fold. | The four children show titles only, despite the tour caption promising columns. The dependency follows the open Design section. Missing proof directs the owner to an empty history in 25. In 27 the red retry status competes with “Queued” even though the owner need do nothing. In 28 the optional note is more prominent than the owner's brief under Details. `Ticket.tsx:253`, `:288`, `:302`, `:340`, `:361`, `Steps.tsx:330` |
| **Step review, 14–15** · `14-ticket-step-review-light.png`, `15-ticket-step-review-details-open-dark.png` | Attempt number, prior request, server check, agent image, server diff, previous attempt, and return-to-criterion all exist. Two criteria explicitly lack linked evidence. | The first fold cuts the agent paragraph before the ask. Check appears around y=1,110, blocker around y=1,220, Accept at y≈2,100, or 2,650 with details open. Passing tests and the unresolved wording need to be seen together. The tiny evidence number is hard to hit. Images open a new tab. The striped fixture proves placement only. `Steps.tsx:259`, `:275`, `:479`, `:500`, `:542`, `web/e2e/phone-tour.spec.ts:81` |
| **Questions, 18–19** · `19-ticket-agent-questions-error-light.png` | Large selectable labels, explicit recommendation, consequences, and free text support a considered answer. SQLite remains visibly selected after a failed send. | First fold reaches Q1 evidence. Send and the answered count sit near y=2,500. “Answer Formats, Naming first” appears at the bottom without taking focus to Formats. Finding the missing control requires scrolling back through the batch. `Questions.tsx:23`, `:70`, `:96`, `:113` |
| **Decision receipts, 16–17** · `16-receipt-review-next-dark.png`, `17-receipt-empty-queue-light.png` | Both receipts fit above the fold. The owner sees what happened, where the agent goes, and the next card's title. Focus goes to Review next or, for an empty queue, Back to inbox. | Back and Dismiss are small neighboring text targets. Timeline, mode, and comment controls immediately restart the reading task. Give the receipt a quiet stopping point. `Ticket.tsx:71`, `:269`, `:350`, `styles.css:193` |
| **Done, 22–24** · `22-ticket-done-merge-receipt-light.png`, `24-ticket-done-no-receipt-dark.png` | Recorded branch, commit, and accepted tip appear above the fold. History starts folded. | Review-mode radios still appear on finished work. Screen 24 actually says **Done.** Its fixture creates a Done card directly, so the tour does not demonstrate the separate “merge receipt unavailable” state. `Steps.tsx:309`, `board.ts:199`, `web/e2e/phone-tour.spec.ts:275` |
| **Failure and missing card, 21/29** · `21-ticket-error-light.png`, `29-ticket-not-found-dark.png` | The failure cause is immediately intelligible. The 404 offers a way back above the fold. | Six repeated stack frames precede Park. The headline suggests retry, but choosing a retry destination is under Details after history and comments. On a known missing card, Try again is the largest target and Back is a small red link. `board.ts:73`, `board.ts:119`, `Ticket.tsx:85`, `Ticket.tsx:361` |

## Phone format and navigation

**Inbox → tap any waiting card → Focus on that card’s existing URL → decide → stay on receipt → tap Review next.** Next uses the live inbox order and names its destination. Empty queue focuses Back to inbox. Browser Back restores inbox position. Full card opens sections, editing, history, comments, manual moves, and the complete timeline. Nondecision cards open their status or outcome directly. Keep project switching and account identity available in the compact header.

**One ordering decision needs reconciliation.** The brief specifies priority → tasks unblocked → wait. The implementation sorts failure/question/step/approval **before** those factors. D15 describes the factors as tie-breakers. The count is open dependents, which can include advisory dependencies. Use one shared comparator and reason line for Home and Next. If the brief's global priority order is intended, change both together and test a P0 merge against a P3 question. `board.ts:239`, `board.ts:253`, `docs/WebBoard.md:21`, `docs/Decisions.md:21`

### Wireframes · 390 px

Each `FOLD` marks the bottom of the initial viewport. Bracketed bottom rows stay within thumb reach. Content can grow at larger text sizes.

```text
INBOX
Imports v                       [+ Card]
Waiting on you (6)
[P0] Nightly sync failed
Out of memory loading the 2 GB export.
Waiting 30 h · First: failed run
[Review failed run                    >]
----------------------------------------
Choose import database          P1 · 5 h
Review progress meter, step 2   P1 · 2 h
Approve exporter merge         P2 · 26 h
---------------- FOLD ------------------
In progress (5) >   Backlog (8) >   Done >

DESIGN / PLAN APPROVAL
< Inbox        #9834 Import       Card >
Approve the design?
Stream each export. Keep rejected rows.
Risk: archived accounts reuse IDs.
Design result · same-run gate passed
[Read design]                 [Add note]
  Plan version of this screen:
  Approve this 5-step plan?
  You review 2: progress UI + docs.
  [Planned stops v]   [All 5 step titles]
  [Open criteria, checks and proof]
[Request changes]      [Approve design]*
---------------- FOLD ------------------
* Plan uses [Approve plan].

STEP REVIEW
< Inbox        #9841 Import       Card >
Review step 2 of 3 · Attempt 2
Progress now appears at the top.
You asked: show rejected count there.
SERVER: Passed · exit 0    [View output]
BLOCKER: Keep 'Rejected' or use 'Skipped'?
[Agent image: progress at top         >]
[Server diff: 2 files, +10/-3         >]
3 criteria · 2 without linked evidence
[Criteria]          [Previous attempt]
[Request changes]        [Accept step 2]
---------------- FOLD ------------------

AGENT QUESTIONS
< Inbox        #9844 Import       Card >
3 questions · 1 answered
[Database ✓]    [Formats]       [Naming]
Database · Where should staged rows go?
[View evidence]   Existing board uses PG.
( ) Postgres · Recommended
    Reuses DB. Tests need Docker.
(o) SQLite · Standalone
    Adds a dependency.   [Edit note]
Formats · Which files must v1 read?
[ ] CSV       [ ] JSON       [ ] Excel
1 of 3 answered       [Go to unanswered]
---------------- FOLD ------------------
Naming · What should we call the table?
[Your answer                          ]
When complete, bottom action: [Send answers]

RECEIPT
< Inbox        #9841 Import       Card >
Step 2 accepted.
The agent moves on to step 3 of 3.
Next waiting card
#9842 Approve the exporter rewrite
                               [Details]
[Back to inbox]            [Review next]
---------------- FOLD ------------------
Empty queue: Nothing else needs you.
Bottom action and focus: [Back to inbox]

MERGE APPROVAL
< Inbox        #9845 Exporter     Card >
Approve and merge?
Exporter streams rows. Mapping has tests.
Code review · 4:11 PM       [Read review]
Same-run gate: Passed          [Details]
Approval queues the merge. The worker
records the commit after it lands.
[Add note]
[Send back]          [Approve and merge]
---------------- FOLD ------------------
```

### Interaction rules

- **One bottom action bar.** Put the decision heading, material warning, and proof summary before the controls in DOM and reading order. Keep a blocker or missing-proof message visible when it changes what acceptance means. On short or zoomed screens, offer **Review proof** to reach that summary before presenting approval. Preserve existing loading, stale-data, and failed-attempt rules. A failed attempt offers **Retry with this answer**. A presented attempt with an agent blocker still allows the owner to judge it.
- **Tap to commit.** Reserve swiping for scrolling, image panning, and browser navigation. A horizontal gesture while examining a diff must never accept, reject, merge, or skip a card. Use explicit verbs, one submission while pending, and the existing receipt.
- **Evidence stays in context.** Open image or diff full-screen on the same card. Show source, caption, criterion, and attempt. Support pinch zoom for images and wrap/scroll for diffs. Close, Escape, or Back restores the exact trigger and scroll position. Keep full agent text available behind **Read full result** after a short verbatim excerpt. Always expose blockers, gate warnings, and absent proof outside that disclosure.
- **Write beside the proof.** Request changes opens a keyboard-aware composer with the relevant criterion or proof excerpt above the field. **View proof** minimizes the composer and retains the draft. Hide the approval bar while typing. Restore focus on cancel or return. Keep existing note requirements per action. In questions, leave every question expanded. Jump links move focus, incomplete Send identifies the first unanswered group, and completion enables one batch submission.

## Ranked implementation list

| Rank | Severity | Screens and problem | Concrete change | Effort |
|---|---|---|---|---|
| 1 | HIGH | 07/13–15/20 · decision and proof are screens apart | Add phone `DecisionFocus` and `DecisionBar` in `Ticket.tsx`. Compose existing `ContractDecision` and `StepDecision` around ask, short result, check, warnings, evidence, then action. Move secondary sections into Full card. | L |
| 2 | HIGH | 09 · owner can approve stored design while editing another version | Lift dirty/conflict state from `SectionView`. Resolve the draft before design approval. On 409 show stacked **Your draft / Latest saved** with changed passages, preserve text, and save against the reviewed hash. | M |
| 3 | HIGH | 14/15/18 · new-tab images and narrow inline diffs lose context | Share an `EvidenceViewer` from `EvidenceList` across steps and questions. Preserve provenance, zoom, Back, and criterion focus. | M |
| 4 | HIGH | 18/19 · incomplete answers require a reverse search | Add live progress and first-missing focus to `QuestionsDecision`. Keep every `QuestionBlock` mounted and draft-backed. | M |
| 5 | HIGH | Across screens · undersized secondary targets and keyboard occlusion risk | At the existing `max-width:40rem` breakpoint add `--tap-min:44px`, 48 px primary controls, safe-area bottom padding, and scroll padding equal to actual bar height. Enlarge clickable labels, links, and summaries themselves. | M |
| 6 | MEDIUM | 01–06 · tall tiles bury intake | In `Home`, keep one featured decision, compact the rest, and open `NewCard` from the header as its own form. Retain the `52rem` single-column inbox breakpoint. | M |
| 7 | MEDIUM | 21/29 · recovery destination is hard to find | Disclose repeated trace lines. Put the existing move picker beside Park as **Choose retry stage**. Make Back to inbox primary on 404 and Retry primary for transient failures. | M |
| 8 | MEDIUM | 12/16–17/22–28 · controls compete with status and receipts | Show child status, a single primary receipt link, and plain review-mode text on Done. Fold comments and history. Surface the brief before Send to design. | S |

**UX2 acceptance check.** UX1 already shipped trustworthy loading, draft retention, server-resolved proof, dependency policy, real wait times, attempt comparison, stop counts, and receipt focus. Build on those components. Validate Focus at **390 px and 412 px** using the long tour fixtures in both themes. Check first-viewport proof and blocker, 44 × 44 hit boxes, 200% text, real soft keyboard, Access return with draft, and keyboard travel from criterion → evidence → receipt → next. The existing phone test scrolls Accept into view and checks only 40 px height. Add a true missing-receipt fixture alongside plain Done. `docs/Roadmap.md:240`, `docs/Roadmap.md:256`, `web/e2e/theme.spec.ts:74`, `web/e2e/phone-tour.spec.ts:275`
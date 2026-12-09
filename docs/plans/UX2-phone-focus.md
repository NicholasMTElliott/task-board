# UX2: Phone Focus and section conflict compare (web board)

Sources: [the phone UX review](../reviews/2026-12-08-phone-ux-review.md) (main source), [the 2026-12-08 UX review](../reviews/2026-12-08-ux-review.md) (section conflict row, problem 6), D11, D15. Format follows [UX1](UX1-decision-trust-quick-wins.md).

## Bottom line

- **On a phone, a decision card opens in Focus at its existing URL.** The decision heading, proof summary, check, blocker and primary action fit the first viewport. A sticky **DecisionBar** holds the actions; the receipt then offers **Review next**. Desktop keeps today's page, using the same decision components (one code path for decision logic).
- **No API changes.** Latest section text and hash come from `GET …/cards/{id}` sections (`BoardApi.cs:34`); child status from App's card list; retry-from-Error from `/decide`.
- **Order:** trust fix first (approving while a section edit is unsaved, plus conflict compare), then tap targets, DecisionBar, Focus layout, evidence viewer and question progress, then Home, recovery and receipt polish.

**Out of scope:** SSE/live push (UX3); a desktop split inbox+focus layout; any one-question pager (D15); swipe gestures; a server-side design-hash check on `/decide` (see Risks); section revisions retained across sessions; new npm/NuGet packages. Inbox ranking stays per D15 (tie-breakers after the kind order); Home and Next already share `rankForOwner` (`App.tsx:78`, `board.ts:253`).

## Facts in the code this plan relies on

- Sections render before the decision (`Ticket.tsx:288-293`). A stale save resends the hash taken when the editor opened; the only feedback is the server message (`Sections.tsx:54-77`, `BoardApi.cs:213`, `PgCardSections.cs:184`). Nothing tells Ticket an edit is unsaved.
- Evidence images open in a new tab (`Steps.tsx:542`); "Show evidence" only scrolls (`Steps.tsx:493`).
- Question progress is static text; a failed Send only lists the missing headers (`Questions.tsx:23-26, :78`).
- A failed `Res` loses the HTTP status (`resource.ts:43`), so 404 and network failure look the same (`Ticket.tsx:83-89`).
- Viewport meta lacks `viewport-fit=cover` (`web/index.html:5`).
- Children carry no column (`BoardApi.cs:160`).
- The tour approves with `getByRole("button").first()` (`phone-tour.spec.ts:221`); it breaks once secondary actions come first.

## Slices (delivery order; each ships alone with tests green)

### Slice 0: Harness and baseline (S)
- `web/playwright.config.ts`: add a `phone-390` project (`devices["Pixel 7"]`, viewport 390×844, `grep: /@phone/`).
- New `web/e2e/ux.ts`: `inFirstViewport(loc)` (`scrollY === 0`, element fully above the bar's top, `elementFromPoint` at its centre hits it or a descendant); `tapTargets(scope)` (≥44×44 for `button, a[href], summary, select` and labels wrapping inputs; prose links `p a`, `li a` excluded by name); `zoomText(page, 2)` (CSSOM only — the CSP forbids `<style>`, `theme.spec.ts:99`); `axeBoth(page)` (light + dark).
- `phone-tour.spec.ts`: output to `phone-tour/{project}/`; add a first-viewport (`fullPage:false`) `-fold.png` per screen; INDEX table with the y of `.ask`, `.check-line`, `.callout-blocker` and the primary action; a true missing-receipt fixture (Done card with an `Approved`/system_merge `run` event and no receipt) next to plain Done.
- **Proof:** run on today's UI, keep as `phone-tour-before/` (gitignored); copy the numbers into the Roadmap proof (e.g. step Accept ≈ 2,100 px).

### Slice 1: Section drafts and conflict compare (review rank 2; M)
- An open edit is saved per tab; reload or an Access round trip reopens it with "Your unsaved edit is restored."
- While any section has an unsaved edit, generic, plan and step decision buttons are disabled with a visible reason ("Save or discard your edit to Design first. Approving now would use the saved text.") and **Go to your edit**. Answering questions is not blocked.
- On a save 409 the page re-reads the card. If the section hash changed: stacked **Latest saved** panel ("Edited by X · 10:14", changed passages marked **Added** / **Removed** in text and colour, unchanged runs folded), then **Your draft**, still editable. **Save my draft** sends the reviewed latest hash as `baseHash` (another change → another 409, compare refreshes); **Discard my draft**. A 409 with the hash unchanged (card working) shows the server message as today.
- Files: `drafts.ts` (`useSectionDraft`, key `aiboard:s:{project}:{card}:{key}` = `{text, baseHash, baseContent}`, cleared on save/discard); new `lineDiff.ts` (pure LCS over lines; above 1,500 lines → "whole text changed"); new `SectionConflict.tsx`; `Sections.tsx` (`onDirtyChange(key, dirty)`); `Ticket.tsx` (`draftBlock` into `blocked`); `styles.css`. API: none.
- Tests: rewrite `sections.spec.ts:74` (compare shown, draft kept, save against latest hash succeeds, second change re-conflicts); Approve disabled while unsaved, enabled after Discard; draft survives reload; axe light/dark; `unit-linediff.spec.ts` (desktop only, imports `../src/lineDiff`).
- Proof: `ux2-section-conflict-{light,dark}.png`.

### Slice 2: Touch targets and safe areas (rank 5; M)
- At the existing `max-width:40rem` breakpoint: `--tap-min:44px`; primary buttons 48 px; `min-height/min-width: var(--tap-min)` on the controls themselves: `summary`, `button.link` (`styles.css:199`), `.crumbs a` (`:169`), `.ev-ref` (`:296`), `.clear-choice` (`:347`), `.mode label` (`:268`), `.kind-pick label` (`:164`), option inputs.
- `index.html:5`: `viewport-fit=cover, interactive-widget=resizes-content`. `.shell` left/right `env(safe-area-inset-*)` padding. `html { scroll-padding-bottom: calc(var(--bar-h,0px) + .75rem) }`.
- Tests: `tapTargets` on Home, ticket and receipt at 390 and 412; 200% text without overflow. Proof: tour shows no overflow at 390.

### Slice 3: DecisionBar and Composer, shared at all widths (M)
- Every decision ends with `DecisionBar` (`role="group"`, label "Decide"); DOM order = visual order, secondary first, primary last. A status line explains disabled buttons ("Can't send until this refreshes"), linked by `aria-describedby`.
- `Composer` replaces `useReveal`/`RequestChangesButtons` (`Steps.tsx:193-219`): **Request changes** opens it with the relevant proof quoted above the field in plain text (step title + criteria, plan summary, or verdict); buttons **Send back with changes**, **Cancel**, **View proof**. View proof minimises it to "Your note is kept · Continue note" and focuses the proof summary; Cancel refocuses Request changes. A failed attempt still opens the composer at once with **Retry with this answer**. Note requirements per action unchanged.
- Generic decision moves into new `GenericDecision.tsx`. New `DecisionBar.tsx` (`DecisionBar`, `Composer`, `useBarHeight` setting `--bar-h` via ResizeObserver). `board.ts`: `consequenceFor(to)` ("Approval queues the merge…"), sharing wording with `receiptFor`.
- Tests: existing desktop tests pass unchanged (button names kept); `questions.spec.ts:88` reads progress from `.decision-bar`; new: Cancel and Continue note keep the text and restore focus.

### Slice 4: Focus layout on phone (rank 1; L)
- Routing: `parseHash` gains a view segment — `#/p/{p}/c/{id}/full` (Full card) and `#/p/{p}/new` (slice 7). Ticket key stays `${project}/${card}` so receipt and drafts survive switching Focus ↔ Full.
- When: `useFocusLayout()` = `matchMedia("(max-width:40rem), (pointer:coarse) and (max-height:30rem)")`; Focus iff the view isn't `full` AND the card was a decision when opened (lane `you` or `backlog`, not working), latched in a ref so a poll never flips the layout under the owner. Other cards keep today's layout.
- Header `FocusNav`: **< Inbox** · `h1` "#id title" (2-line clamp; still takes focus after navigation) · **Card >**. Banners (refusal, refresh-failed, unconfirmed) unchanged.
- `DecisionFocus` order: (1) kicker ("Step 2 of 3 · Attempt 2"); (2) `h2.ask`; (3) `.proof-summary` (`tabIndex=-1`): verdict clamped to 3 lines + **Read full result**, "You asked", check badge + **View output**, BLOCKER callouts and the dependency BLOCKER/note always outside any disclosure (CAUTION shown, NOTE folded), same-run gate line + **Details**, missing proof (no longer pointing at "What happened below" when there is no history); (4) evidence strip ("Agent image: Home with progress >", "Server diff: 2 files, +10 −3 >"); (5) folded extras: criteria count, Compare with previous attempt, plan **Planned stops** / **All 5 step titles** / **Criteria, checks and proof** (mode radios stay visible), **Read design** / **Read full brief**; (6) Composer, then DecisionBar.
- Bar: `position:sticky; bottom:0` inside the decision, `padding-bottom: calc(.75rem + env(safe-area-inset-bottom))`; static when the viewport is under 30rem tall or the bar exceeds 35% of it; hidden while the composer is open or a decision textarea has focus. **Review proof**: if `.proof-summary` isn't fully above the bar on first render (short/zoomed screens), the bar shows only Review proof, which scrolls to and focuses the summary; actions appear once the summary has been fully visible (IntersectionObserver, `rootMargin` = −bar height).
- After a decision the receipt replaces the decision: **Back to inbox**, **Review next** (focused, same DOM node as UX1 A8), **Details** (→ Full card). If the card leaves the owner's lane while open: "This card no longer needs you: it's in {column}" + Review next + Full card. Desktop: same components, bar static. Back: Full → Focus, Focus → Inbox.
- Files: new `Focus.tsx`, `viewport.ts`; `App.tsx`, `Ticket.tsx`, `Steps.tsx` (`compact` prop on `StepDecision`/`ContractDecision`), `GenericDecision.tsx`, `styles.css`.
- Tests (`web/e2e/focus.spec.ts` @phone, 390 and 412): design, plan, step, merge, backlog from tour fixtures — `inFirstViewport` on heading, check line, blocker, primary action; no Tab-focused control under the bar; receipt focuses Review next, Enter opens the next `h1`; Back from Full → Focus; a poll that moves the card shows "no longer needs you" and no bar; unconfirmed → disabled with reason; 200% → Review proof then actions, no overflow; landscape 844×390 → static bar, Accept reachable; axe both themes. Rewrite `theme.spec.ts:39-89` (scrolls to Accept, checks only 40 px at `:76-78`) into first-viewport + 44 px checks; `sections.spec.ts:192`, `history.spec.ts:121` open `/full` first.
- Proof: tour fold shots 07/13/14/20 and the metrics table, before vs after.

### Slice 5: EvidenceViewer (rank 3; M)
- Evidence (strip, criterion number or image) opens a full-screen `<dialog>` (`showModal`) on the same card with provenance: source label, caption, criterion text, "Step 2 · Attempt 2" or "Question: Database". Images fit width, **Actual size** (scrollable, `touch-action: pan-x pan-y pinch-zoom`), **Open original**. Diffs/logs fetched as plain text with **Wrap lines** (default on phone). Close, Escape and Back (`history.pushState` with the same hash, closed on `popstate`) restore scroll and focus the trigger. Question evidence uses the same viewer.
- Desktop keeps the inline list; "Show evidence N" / Back to criterion as in UX1 (`steps.spec.ts:181-190, :300-310` unchanged); only an image click now opens the viewer instead of a new tab.
- Files: move `EvidenceList`, `EvidenceItem`, `TextEvidence`, `showEvidence` from `Steps.tsx` into `Evidence.tsx` (Batch A); new `EvidenceViewer.tsx`; `Questions.tsx`.
- Tests: keyboard path criterion → evidence (viewer, close focused) → Escape → focus back on the criterion button → Accept → Review next → next `h1`; Back closes the viewer, URL unchanged; wrap toggle; a spoofed agent log still reads "Attached by the agent"; `tapTargets` on the dialog; axe both themes.

### Slice 6: Questions progress and first-missing focus (rank 4; M)
- "3 questions · 1 answered"; a jump row with one button per question (Database ✓, Formats, Naming; visually-hidden "Answered" beside ✓) moving focus to its fieldset (`tabIndex=-1`). Bar: "1 of 3 answered", **Go to unanswered**, **Send answers**. An incomplete Send keeps the alert ("Answer Formats, Naming first.") and focuses the first unanswered fieldset. Every `QuestionBlock` stays mounted and draft-backed (D15). Progress text is not a live region.
- Tests: focus on Formats after an incomplete Send; jump buttons; drafts survive; tour 19 shows focus on Formats; axe both themes.

### Slice 7: Home compaction, New card page, inbox Back (rank 6; M)
- At ≤52rem: one featured tile plus compact tiles (title clamped to 2 lines, short kind label, priority, wait). Phone top bar is one row: project select (truncated), need-count, **+ Card** (→ `#/p/{p}/new`, the existing form as a page), **Account** `<details>` with the email. After **Add to backlog**, return Home with "Added #57 to the backlog." Browser Back from a ticket restores inbox scroll (App saves `scrollY` on leaving Home, restores on `popstate`); forward links land at the top. Desktop tiles unchanged; Backlog lane's New card keeps working (`home.spec.ts:265,304`).
- Tests: Back restores position; `/new` title focused, radios 44 px, Back works; `tapTargets` on the top bar; axe; 390 and 412.

### Slice 8: Recovery (rank 7; M)
- Error: `foldRepeats(text)` collapses consecutive identical lines to "… (repeated 6 times)"; stack lines after the first two go behind **Show stack trace (N lines)**. Bar: **Park in backlog** and **Choose retry stage** (select of agent_run/step_loop columns, preselected from the failing event's `state`) → **Retry from {stage}** via `api.decide(…, "Error", to, note)`.
- Missing card: `Res.failed` gains `code` (`resource.ts`). 404 → "Card #N isn't on this board." with **Back to inbox** as focused primary, no Try again. Other failures → **Try again** primary, Back to inbox secondary.
- Tests: 409 if the card moved; retry destination recorded; 404 focus; 44 px.

### Slice 9: Status, receipts, Done (rank 8; S)
- Child rows show lane and status tags (from App's card list). Receipt has one primary action; Back and Dismiss are separated 44 px targets (Dismiss stays on desktop; UX1 tests it). Done shows review mode as text ("Steps were checked at planned stops only") instead of radios (`Steps.tsx:311`). CommentBox folds behind **Add a comment**. History folded in the phone Full card. "Stopped; will retry" uses the agent colour with "Will retry automatically" (D11: red means blocked). Backlog brief shows above Send to design.
- Tests: tour screens 12, 22–28; the missing-receipt fixture reads "unavailable".

### Slice 10: Docs
- `docs/WebBoard.md` (Focus and Full card, DecisionBar and Review proof, the viewer, section conflict, question progress, retry stage, 404); `docs/Roadmap.md` (UX2 table in UX1's `# | Slice | Proof` format + status line); `memory-bank/systemPatterns.md` Web UI paragraph (layout latch, routes, bar rules, draft keys `aiboard:s:`; Web API unchanged); README index if plans are listed. A decision record only if the owner rules on an open question.

## Binding decisions
1. No API changes; the conflict compare re-reads `GET …/cards/{id}`.
2. Tap to commit; no gesture commits anything; one submission at a time while pending.
3. All agent text is plain text (excerpts, viewer, diffs, compare view, consequences, trace folding).
4. UX1 rules unchanged: `Res` states, epochs, settling, `blocked`/unconfirmed, `/decide`, server-resolved proof, Review next in the same node.
5. The Focus layout is decided once per opening and never flips on a poll.
6. An unsaved section edit blocks approve, plan and step submits; questions are not blocked.

## Risks and edge cases
- Stale data while the bar is visible: the server refuses (409) and the UI re-reads, as in UX1; the bar unmounts with its decision.
- Working card: latches into Focus but shows a status with no bar.
- Long agent text: clamped with Read full result; blockers capped at 6 lines with Show all, never hidden.
- Zoomed text, short screens, landscape: Review proof and the static-bar rule.
- iOS safe areas, WebKit soft keyboard, pinch zoom: Chromium can't emulate (`env()` = 0) — manual check. `interactive-widget` on Android — manual check.
- UX1 tests assuming today's DOM: `theme.spec.ts:39`, `sections.spec.ts:74,192`, `history.spec.ts:121`, `questions.spec.ts:88`, `phone-tour.spec.ts:221` (`.first()` → click by name), receipt Dismiss. Desktop tests otherwise rely on kept names/labels ("Note for the agent (optional)" stays visible on desktop: `decision-loading.spec.ts:208`, `review-fixes.spec.ts:60`).
- Approving a design another tab just changed: still possible (low risk; agents don't write in Designed). Optional later: `/decide {expectSection:{key,hash}}`.
- Back after Review next returns to the previous card, remounted without its receipt — accepted.

## Manual checks (not automatable)
Real soft keyboard on Android Chrome and iOS Safari (composer field above the keyboard, bar hidden while typing, Send reachable after); Access round trip (session expires → reload through Access → section, note and answer drafts restored; sessionStorage survives the same-tab redirect); iPhone home-indicator inset and landscape notch; pinch zoom in the viewer; TalkBack/VoiceOver order heading → proof → bar; New card typing on a phone.

## Size and batching
| Slice | Size |
|---|---|
| 0 Harness and baseline | S |
| 1 Section conflict | M |
| 2 Touch targets | M |
| 3 DecisionBar and Composer | M |
| 4 Focus layout | L |
| 5 EvidenceViewer | M |
| 6 Questions progress | M |
| 7 Home and New card | M |
| 8 Recovery | M |
| 9 Status and receipts | S |
| 10 Docs | S |

- **Batch A (one agent, first):** slices 0 and 2; pure refactors (`Evidence.tsx`, `GenericDecision.tsx`, `parseHash` view segment, `Res.code`).
- **Batch B (two agents in parallel, file-disjoint after A):** B1 = slices 3 → 4 → 6 (`Ticket`, `Steps`, `Questions`, `DecisionBar`, `Focus`); B2 = slices 1 → 5 → 7 (`Sections`, `drafts`, `lineDiff`, `Evidence*`, `Home`, App top bar). B2 hands `onDirtyChange` to B1 as one prop.
- **Batch C (one agent):** slices 8 and 9, the after-run of the tour at 390 and 412, then slice 10.

## Proof (under a minute)
`phone-tour/{phone,phone-390}/INDEX.md` before/after y positions (every decision screen's heading, check, blocker and primary under 839/844); fold shots 07, 13, 14, 18, 20; `ux2-section-conflict-{light,dark}.png`, `ux2-viewer-image.png`, `ux2-viewer-diff.png`, `ux2-questions-first-missing.png`, `ux2-error-retry-stage.png`, `ux2-review-proof-200.png`; `npm run test:e2e` summary (desktop, phone, phone-390); `dotnet test` with `AIBOARD_TEST_REQUIRE_DB=1` unchanged.

## Binding amendments (Fable review, 2026-12-08)

These override the plan above where they conflict.

**Facts**
- **A1** `PgCardSections.cs` is `lambda/src/TaskBoard.Board/Sections/PgCardSections.cs:184`; `SectionDto` is `BoardApi.cs:35`; the lost status is `resource.ts:45` — `ApiError.status` exists (`api.ts:112`), so `code = e instanceof ApiError ? e.status : undefined`.
- **A2** Child status: Ticket only receives `queue` (`App.tsx:78,119`). Pass `cards` to Ticket only when `cardsFor === project`; a child missing from the list shows no tag, never a guess.
- **A3** `desktop` has no grep (`playwright.config.ts:27`): give it `grepInvert: /@phone-only/`; tag `focus.spec.ts` and the tour `@phone-only`.
- **A4** Also affected by Focus: `receipt.spec.ts:106`, `review-fixes.spec.ts:142`, `decision-loading.spec.ts:230`, `dependency.spec.ts:129`, `working.spec.ts:107`, `theme.spec.ts:91`.

**Latch and receipt**
- **A5** Latch only when both card detail and `columns` are loaded (`laneOf` → `"other"` with empty columns, `board.ts:15-16`).
- **A6** Working cards use today's layout (slice 4 wins over Risks). Latch the `matchMedia` result at open too (rotation/keyboard never swaps the tree mid-typing).
- **A7** Same card needs the owner again (Accept as is → Tested; next step presented; questions stay): while the receipt shows, no bar; show "This card needs you again: {ask}", which dismisses the receipt. "No longer needs you" only when `decisionCount === 0`.
- **A8** One `Receipt` component for both layouts, keeping `nextRef` and `key="primary"` (UX1 A8). On Focus ↔ Full, focus goes to `h1` (fix `headingFocused`, `Ticket.tsx:22,65`).

**Bar and Composer**
- **A9** Review proof uses a zero-height sentinel at the end of the summary (not "summary fully visible"). Activating Review proof reveals the actions; reveal is one-way (polls never re-hide); recreate the observer when bar height changes; Review proof applies only while the bar is sticky; actions replace Review proof and focus moves to the primary.
- **A10** On phone a restored note draft starts minimised ("Your note is kept · Continue note") with the bar visible. Desktop keeps the inline field beside Accept.
- **A11** Generic decision: phone **Add note** opens a note-only composer (Done / Cancel); the bar's actions send it. `answering` and failed attempts keep the field open with the primary inside the composer. Desktop label unchanged.
- **A12** Use `aria-disabled="true"` + a click guard instead of `disabled` (so the reason is announced); `blocked: boolean` → `blockReason?: string` ("unconfirmed" vs "unsaved edit" read differently).

**Sections**
- **A13** Dirty = draft ≠ base after the same trailing-newline normalisation (`Sections.tsx:56`); opening the editor alone doesn't block. A restored draft whose `baseHash` ≠ current hash opens in the compare view. **Go to your edit** opens the collapsed `<details>` (`Sections.tsx:85`). After a 409 compare `section.contentHash` from props; if `reload()` returns false (`resource.ts:34-47`) show the server message + Try again. A failed sessionStorage write (100k chars × 3 fields, `SectionText.cs:22`) must not claim "restored".
- **A14** Line diff strips common prefix/suffix first and caps on n×m, not line count. Mark with `<ins>`/`<del>` plus visible words. Add a `--done-wash` token in both themes (only `--stop-wash` exists, `styles.css:14-15,47-48`).

**Viewer and Back**
- **A15** Push `{viewer:true}`. On the dialog `close` event (Close, Escape, Android Back) call `history.back()` if `history.state?.viewer`; `popstate` handler idempotent; unmount while open also pops the entry. Slice 7 scroll restore ignores viewer pops, runs only for Home after Home renders (`popstate` fires before `hashchange`, `App.tsx:35-39`); set `history.scrollRestoration = "manual"`.

**Recovery**
- **A16** Retry list = `agent_run`, `step_loop` **and `system_merge`** columns (from `/api/workflow`). `HistoryEntry.state` is a state name: preselect only when it equals a listed column name, else nothing selected and Retry disabled. Carry `state` through `Chunk` (`board.ts:144`).
- **A17** `code === 404` shows the missing-card screen even with `last` data (today stale data + banner, `Ticket.tsx:82,91`).

**Harness**
- **A18** `inFirstViewport` awaits `document.fonts.ready` and images and asserts `innerHeight`; elements inside the bar are checked against the viewport. `tapTargets` excludes only anchors with sibling text in the same block (dependency links `Ticket.tsx:402` and child rows are navigation); includes unwrapped radios/checkboxes, `textarea`, `[role=button]`; skips hidden elements.

**Batching**
- **A19** Batch A lands every seam as a no-op: `blockReason`; `Sections` `onDirtyChange` wired in Ticket; the `cards` prop; an `EvidenceOpener` context (default = today's scroll); `TopBar.tsx` extracted from `App.tsx:83-101`; a `useInboxScroll` call; route `view`/`new` segments; per-component CSS files imported by their components. Then: **B1** owns `App`, `Ticket`, `Steps`, `Questions`, `DecisionBar`, `Focus`, `GenericDecision`; **B2** owns `Sections`, `drafts`, `lineDiff`, `SectionConflict`, `Evidence*`, `Home`, `TopBar`; `styles.css`, `fixtures.ts`, `ux.ts` frozen after A; `phone-tour.spec.ts` belongs to C.

**Adopted optional suggestions:** reduced-motion scrolling for Review proof, jump row and Go to unanswered (as `Steps.tsx:496`); dialog `aria-labelledby`, surface/ink tokens and a dark-mode `::backdrop`; bar opaque `--paper` with a `--control` top border; Error retry receipt reads "Retrying from {stage}". Word-level diff marking and poll-time conflict detection are deferred.

# UX3: Live push and a desktop split inbox + Focus (web board)

Sources: [the 2026-12-08 UX review](../reviews/2026-12-08-ux-review.md) (§2 rows "Claim and stage" and "Postgres notifications", §4 "One inbox, two reading modes", §5 "live project stream, reconnect reconciliation", §6 motion and notification fatigue, open question 4), [Roadmap](../Roadmap.md) Stage UX2 status line ("Next: UX3"), D11, D15. Format follows [UX2](UX2-phone-focus.md). Fable's review amendments are folded in; see the list at the end.

## Bottom line

- **The board updates itself within seconds.** A new migration (V39) notifies a new channel, `aiboard_ui`, with `{project} {card} {L|D}` for every change the board shows. Lease renewals stay silent. The API holds one LISTEN connection and serves an authenticated, project-scoped Server-Sent Events stream, `GET /api/projects/{p}/live`. Each visible tab refetches only what changed and reconciles fully on every `hello`. Whenever the stream isn't confirmed live, the tab polls every 10 s, as today.
- **Live updates never take the page from the owner.** A refetch never remounts a decision whose identity is unchanged. It never moves focus. It never runs during a send or while a decision settles. Lease renewals and reorderings are never announced. The one announcement names cards that newly need the owner. Working cards show elapsed time: "Agent working · design · 12 min". Elapsed time is not an ETA (review open question 4).
- **On wide screens a decision card opens as a split.** The inbox list ("Needs you" ranked by `rankForOwner`, then "Agents") is on the left. The UX2 Focus decision is on the right, using the same components and the same latch rule as the phone. **Review next** moves the selection (D15: no auto-advance). `/full` still gives the full card.
- **Order:** harness and live audit, then notifications, the API stream, the client (3a stream, 3b announcements), elapsed time, then the split. Live push goes first. It makes the split honest: cards arrive in and leave the list as they change.

**Out of scope:** a Pipeline view; notifications or push to the phone OS; Phase 4 queue, capacity, quota and ETA; SignalR or WebSockets; desktop multi-select; cross-tab stream sharing; j/k or other single-key shortcuts (WCAG 2.1.4 would need a way to turn them off; Tab and links do the job); auto-opening the first card on Home (D15); per-project access rules on the stream (every allowlisted user sees every project today); history replay (`Last-Event-ID`); new npm/NuGet packages.

## Facts in the code this plan relies on

**Notifications and the worker listener**
- V32 notifies `aiboard_board` with the bare project id. It fires on `INSERT OR UPDATE OF column_name, claim_token` (`db/migrations/V32__board_card_notify.sql:6,12`). Workers compare the payload to their project exactly (`PgBoardChanges.cs:47`). A richer payload on this channel would break them.
- `PgBoardChanges` is the pattern to copy. It keeps one connection that LISTENs, signals once on (re)connect, pings with `SELECT 1` every minute and retries every 5 s (`lambda/src/TaskBoard.Board/Clients/Db/PgBoardChanges.cs:13-14,46-57,63-68`). The worker gives it its own non-pooled `NpgsqlDataSource` (`lambda/src/TaskBoard.Worker/Program.cs:545-547`). Its tests wait on `Listening` (`lambda/tests/TaskBoard.Worker.Tests/Processing/PgBoardChangesTests.cs:79-83`).
- A lease renewal updates only `claim_expires_utc` (`lambda/src/TaskBoard.Board/Claims/PgCardClaims.cs:56`). A claim sets `claim_token`, `claimed_by`, `claimed_at_utc` and `claimed_column` (`:33-34`). A release clears them (`:67-68`). So "not renewals" means: never fire on `claim_expires_utc` alone.
- `board_card` has `title, body, column_name, parent_card_id, labels, assignees, fields, is_closed, updated_at_utc` (`V26__db_board.sql:10-23`). Later migrations add `approval_mode, contract_status` (V28), the claim columns (V31, V35), `card_type, priority, estimate` (V36) and `column_entered_utc` (V38). `updated_at_utc` and `column_entered_utc` change with other columns and are not listed.
- Child tables reach a card through `card_id`: `board_comment` (V26:30), `board_card_dependency` (blocked and blocker, V26:40-41), `task_step` (V28:13), `card_question` (V30:5), `card_event` (V34:5), `card_section` (V36:9). `step_attempt` goes through `step_id` (V28:32), and `step_evidence` through `attempt_id` (V28:61). Only `board_card` carries `project_id` (V26:12).
- The highest migration is `V38__card_column_entered.sql`. The next one is **V39**.

**API**
- One pooled `NpgsqlDataSource` serves every request (`lambda/src/TaskBoard.Api/Program.cs:28`). There are no hosted services yet.
- The CSP is `default-src 'self'; …` with no `connect-src` (`Program.cs:53`). `default-src` covers it, so a same-origin `EventSource` is allowed with no change.
- Only non-GET/HEAD/OPTIONS requests go through the Sec-Fetch/Origin check (`Program.cs:58-75`). The stream is a GET and is unaffected. Cross-site reads stay blocked: no CORS headers are sent, and the dev cookie is `SameSite=Strict` (`Program.cs:97-98`).
- The fallback policy needs an allowlisted user on every endpoint (`Program.cs:20-24`). It is checked once, when the request starts.
- The auth handler validates the JWT lifetime with 1 min skew (`Auth/AccessAuthenticationHandler.cs:82-83`). The principal it builds carries only the name and the auth method (`:90-93`), not the expiry. A dev-cookie user has no expiry (`:95-107`).
- `RequireProjectAsync` gives 404 for an invalid or unknown project (`Board/BoardApi.cs:359-366`). The card list is the heavy read: cards, step progress, open questions and dependent counts (`BoardApi.cs:105-123`).
- `WorkingDto(By, Since, Until)` (`BoardApi.cs:21`). `Since` is `claimed_at_utc`, set when the claim is taken (`DbTaskBoardClient.cs:27,359`; `PgCardClaims.cs:34`).
- Test host: `ApiFactory` uses the real DB, test RSA keys and `Token(expires:)` (`lambda/tests/TaskBoard.Api.Tests/ApiTests.cs:41-107`).

**Web**
- App polls the card list every 10 s while the tab is visible (`web/src/App.tsx:66-70`). It drops older and other-project responses (`:45-63`). A failed list read sets a permanent error banner (`:62`, `:80-84`).
- Ticket polls card, steps and questions every 10 s (`web/src/Ticket.tsx:123-127`). `useResource` drops a response when it is stale: an older sequence number than the last applied, or an older decision epoch (`web/src/resource.ts:36-39`). A dropped read resolves `false`, the same as a failure.
- `load()` is true only when all three reads were applied (`Ticket.tsx:98`). `decided()` sets `settleFailed` when its load returns false (`:186`). So a newer live read that wins the race makes the settle read "fail", and the owner sees "Couldn't refresh this card after your decision" for nothing.
- `submitted()` takes the send lock and bumps the epoch, but doesn't set `settling` (`Ticket.tsx:58-65`). `settling` starts only in `decided()`, after the POST returns (`:178-188`). A read that starts between the two is applied. So a live update mid-send can briefly show `NoLongerNeeds` (`gone`, `:341`), because `decisionCount` is still 0. The 10 s poll has the same race today, but rarely hits it.
- Decision forms are keyed by what they decide: the generic decision by column plus entry time (`:327`), a step by step and attempt id (`:246`), a plan by step ids (`:239`). A refetch with the same decision keeps the form and its local state.
- The phone Focus latch is decided once, from card detail plus columns (`Ticket.tsx:34-36,154,160-161`). `useFocusLayout` reads `FOCUS_QUERY` once (`web/src/viewport.ts:4,12-15`). The full card offers "Back to decision" when latched (`Ticket.tsx:377`).
- `FocusHeader` (‹ Inbox · h1 · Card ›), `Receipt` (stable `key="primary"` node) and `NoLongerNeeds` are in `web/src/Focus.tsx:11-23, 30-63, 76-88`. `useBarGate(compact)` makes the bar sticky on any screen at least 30rem tall (`web/src/DecisionBar.tsx:67-75`). The bar hides while typing via `useTyping(sticky)` (`:151,184`).
- The evidence policy follows the media query, not `compact`. Video and text evidence open in the viewer only when `matchesFocusLayout()` (`web/src/Evidence.tsx:110,119`). "Show evidence N" opens the viewer only on a phone (`web/src/EvidenceViewer.tsx:71`). So in a desktop split, evidence stays inline.
- App ranks the queue with `rankForOwner` (`App.tsx:73`, `web/src/board.ts:315`). The Ticket is keyed `${project}/${card}` (`App.tsx:96`).
- `workingTag` gives "Agent working · {stage}" with no time (`board.ts:55`). It is used on Home rows (`Home.tsx:138`), the ticket head (`Ticket.tsx:381`) and child rows (`:438`). `waited()` already formats durations (`board.ts:329-337`).
- The top bar's "N need you" is a plain link, not a live region (`web/src/TopBar.tsx:40-44`).
- GETs have no timeout. A 401 reads "You are signed out. Reload the page to sign in again." (`web/src/api.ts:129,158`).
- Widths: shell 72rem (`styles.css:75`), ticket 46rem (`ticket.css:2`), Home's two-column break at 52rem (`home.css:13`).

**Playwright**
- `desktop` is 1280×900 and runs everything not tagged `@phone-only` (`web/playwright.config.ts:31`). The API env is at `:40-47`. Baseline: desktop 179, phone 76, phone-390 76 (Roadmap UX2 status).
- Nine `waitForLoadState("networkidle")` calls would never settle with an open stream: `dependency.spec.ts:135`, `history.spec.ts:126`, `home.spec.ts:214`, `sections.spec.ts:263`, `theme.spec.ts:52,113`, `touch-targets.spec.ts:176`, `working.spec.ts:112,117`.
- Fake-clock specs drive the 10 s poll. There are 25 `clock.*` calls: `decision-loading` 8, `review-fixes` 11, `receipt` 3, `ux2-review-fixes` 2, `home` 1. Example: `review-fixes.spec.ts:225,228` runs the clock 10.5 s to start "poll A".
- There are 43 `getByRole("status")` locators in `web/e2e/`. A new App-level `role="status"` node would match them by accident.
- Exact "Agent working · …" assertions: `working.spec.ts:16,38`, `home.spec.ts:28`. The Seed already has `moveCard`, `claim`, `event`, `comment` (`web/e2e/fixtures.ts:94-150`).

## Design decisions (binding unless the owner rules otherwise)

1. **New channel `aiboard_ui`; V32 unchanged.** Why: (a) workers would wake on every section, event and comment, including their own writes during a run, and rescan the board for nothing; (b) worker payload matching is exact, so the format can't grow; (c) UI changes are a superset of worker changes, so the API needs only one channel.
2. **The payload never carries content.** It is `{project} {card_id} {L|D}`, at most about 90 bytes (slugs are `^[a-z0-9][a-z0-9-]{0,62}$`). `L` = the card list may have changed (card row, steps, attempts, questions, dependencies). `D` = only the card's detail changed (sections, comments, events, evidence). Postgres drops identical payloads within one transaction, so a bulk write collapses for free.
3. **SSE, not SignalR.** One GET, `text/event-stream`, written directly. There is no replay. Every connection starts with `hello`, and the client reconciles fully on it.
4. **Server-side coalescing.** Each subscriber keeps a set of pending card ids. After the first id arrives, the server waits 250 ms, then writes one `change` frame. More than 200 pending ids collapse to `reset`.
5. **"Live" is earned, not assumed.** A tab treats the stream as live only from a `hello` until the next error or a watchdog timeout. At any other time it polls every 10 s.
6. **One layout latch per opening**, in Ticket, for phone and wide screens alike. A live update never swaps the layout.

## Slices (delivery order; each ships alone with tests green)

### Slice 0: Harness, live audit and baseline (S)
- Before shots at 1280 and 1440: Home, Designed, Step Review, Error, a working card. Saved to `test-results/screens/ux3-before/` (gitignored).
- **Split audit.** Force the Focus latch on at desktop width with a temporary flag. List every desktop test that opens a decision card and asserts full-card content (sections, timeline, history, crumbs, "Note for the agent (optional)"). Record the list in this plan, as UX2 A4 did. Those tests will open `/full` in slice 5.
- **Split audit result (A2, run with `UX3_FORCE_SPLIT=1`, 9 s test timeout; 57 of 181 desktop tests fail, 124 pass).** These open `/full` in slice 5 (or, for the decision-flow ones, need a look at whether the Focus tree already covers them). The audit is rerunnable: `UX3_FORCE_SPLIT=1 npx playwright test --project=desktop --timeout=9000 --grep-invert "seams|Split layout|UX3|unit-"`.
  - `decision-loading` (4): 103 plan-review retry, 156 draft survives the parent link, 204 moved-card refusal, 219 approve with a note.
  - `dependency` (1): 71 note beside a step decision.
  - `history` (9): 19, 35, 47, 67, 76, 87, 101, and the axe light and dark pair at 112 (all assert the timeline).
  - `home` (1): 318 ticket head kind, priority, estimate.
  - `question-progress` (1): 96. `questions` (2): 43, 66. `ticket` (2): 4, 24.
  - `review-fixes` (5): 56, 82, 117 light and dark, 182.
  - `sections` (12): every test that edits or inspects the section panel (10, 44, 65, 99, 113, 132, 145, 174, 186, 207, 234 light and dark). Sections live only on the full card.
  - `steps` (10): 38, 149 (plan review), 165, 230, 239, 252, 273, 283, 300, 393 (step review and timeline).
  - `theme` (1): 40. `ux2-review-fixes` (9): 124, 141, 178, 196, 236, 248, 264, 306, 327.
  - Most are full-card assertions (sections, timeline, history, crumbs, "Note for the agent (optional)"). The decision-flow ones (`questions`, `ticket`, `review-fixes`, `ux2-review-fixes`, `decision-loading`) mostly look for desktop-layout labels the Focus tree words differently; check each when migrating.
- **Live audit (done in A2: `networkidle` replaced by `settled(page)` in 9 places, `killLive(owner)` before each `clock.install` in `decision-loading`, `review-fixes`, `receipt`, `ux2-review-fixes`, `home`):**
  - Replace the nine `networkidle` waits with explicit waits on the element or response they were waiting for.
  - Client kill switch: `LiveProvider` reads `localStorage["aiboard:live"] === "off"` and never opens a stream. That gives status `off` and today's 10 s poll. The fake-clock specs (the 25 `clock.*` calls) set it in `addInitScript`, so they keep testing the poll path. Live specs leave it unset.
  - The new announcer and connection notes use `aria-live="polite"` without `role="status"`, plus `data-testid` (`live-announcer`, `live-offline`, `list-retry`). They can't match the 43 `getByRole("status")` locators. Where an existing locator is ambiguous on a page, scope it to its container (`.receipt`, `.home`).
- Seed: `renew(cardId)` (`UPDATE … SET claim_expires_utc = now() + 2 min` only), `ui(project)` (a raw `LISTEN aiboard_ui` client filtered to the seed's project), `killLiveListener()`. The kill matches only the e2e API's listener, by the exact `application_name` set in the e2e env (slice 2). It never matches a dev API's or another test class's listener.
- `ux.ts`: `liveState(page)` (reads `data-live`), `waitLive(page)` (waits for `data-live="live"`), `requestsTo(page, pattern)` (counts requests in a window), `msUntil(page, locator)` (time from a write to the element showing).
- `playwright.config.ts` env: `LiveUpdates__HeartbeatSeconds=2`, `LiveUpdates__ReconnectSeconds=1`, `LiveUpdates__RetryMs=500`, `LiveUpdates__ListenerName=aiboard-api-live-e2e-{random per run}` (exported for the Seed).

### Slice 1: UI notifications in Postgres (S)
- `db/migrations/V39__board_ui_notify.sql`:
  - `board_ui_notify(project text, card bigint, kind char)` → `pg_notify('aiboard_ui', project || ' ' || card || ' ' || kind)`. It skips a null project (the card is already gone in a cascade).
  - `board_card`: `AFTER INSERT OR DELETE` → `L`. `AFTER UPDATE … WHEN ((OLD.column_name, OLD.claim_token, OLD.claimed_column, OLD.title, OLD.body, OLD.fields, OLD.labels, OLD.assignees, OLD.priority, OLD.card_type, OLD.estimate, OLD.is_closed, OLD.parent_card_id, OLD.approval_mode, OLD.contract_status) IS DISTINCT FROM (NEW.…))` → `L`. Use `WHEN`, not `UPDATE OF`: `UPDATE OF` also fires when a column is set to its old value.
  - `card_question`, `task_step` (INSERT, UPDATE, DELETE) → `L`. `step_attempt` → `L`, through `task_step`. `board_card_dependency` (INSERT, DELETE) → `L` for both the blocked and the blocker card.
  - `card_section`, `board_comment`, `card_event` (INSERT, UPDATE, DELETE) → `D`. `step_evidence` (INSERT) → `D`, through attempt and step.
  - Child triggers look the project up by `card_id` (primary key).
- The migration adds triggers only. It needs no downtime and no backfill.
- Tests (`lambda/tests/TaskBoard.Api.Tests/BoardUiNotifyTests.cs`, raw `LISTEN aiboard_ui`, payloads filtered to the test's own project):
  - one test per table write → the expected payload;
  - renewal → nothing, then a real change → the first payload names that change (a positive control, so there is no sleep-and-hope);
  - claim and release → `L`;
  - a no-op `UPDATE … SET title = title` → nothing;
  - a 100,000-char section → payload under 100 bytes;
  - 50 events in one transaction → one payload;
  - a rolled-back write → nothing;
  - V32 still sends only the bare project id (worker compatibility).

### Slice 2: API live stream (M)
- **`LiveHub`** (`lambda/src/TaskBoard.Api/Live/LiveHub.cs`, a `BackgroundService` singleton):
  - Its own non-pooled data source: `Pooling=false; Keepalive=10; Application Name={ListenerName}`. `ListenerName` defaults to `aiboard-api-live-{pid}-{8 hex}`, so it is unique per process. It is exposed as `LiveHub.ApplicationName` for API tests and settable from config for e2e. This is the API's only extra DB connection.
  - LISTEN and reconnect as in `PgBoardChanges`, but with a 15 s `SELECT 1` ping. `Listening` changes broadcast `down` to every stream, then `reset` once listening again.
  - The `Notification` handler does O(1) work: parse, then add to that project's subscribers. It never awaits a client. A listener that stops reading would stall Postgres's shared notify queue for workers too (see Risks).
  - Subscribers: `ConcurrentDictionary<project, set>`, each `{pending ids with L/D flags, reset flag, signal}`. It uses `TimeProvider` for every timer.
- **Endpoint** `GET /api/projects/{project}/live` (`Live/LiveApi.cs`, in the `/api` group, so the fallback policy applies):
  - `RequireProjectAsync` → 404. `Enabled=false` → 404. More than `MaxStreams` (default 100) → 503 `{error}`.
  - Token with less than `MinStreamSeconds` (60) left → **204** (EventSource stops for good; the client backs off, slice 3a).
  - Headers: `Content-Type: text/event-stream`, `Cache-Control: no-cache, no-transform`, `X-Accel-Buffering: no`. Call `DisableBuffering()` on the body feature. Flush after every frame.
  - First write: `retry: {RetryMs}`, then `event: hello` + `data: {"serverTime","live":bool}`.
  - Loop: wait for the signal or the heartbeat, which is a real event, `event: ping` + `data: {}`, every `HeartbeatSeconds` (default 25). It is an event rather than an SSE comment so the client's watchdog can see it. Coalesce for `CoalesceMs` (250). Write `event: change` + `data: {"list":[ids],"detail":[ids]}` (a list id is not repeated in detail), or `event: reset`, or `event: down`.
  - Each write has its own 10 s timeout. A client slower than that is dropped. With the pending-set cap, memory per stream stays bounded.
- **Stream end:** `event: bye` + `data: {"reason"}`, then the response completes, at the first of:
  - `reason: "auth"`: at the token's `exp`. The handler adds claim `aiboard:exp` (unix seconds) from the validated token's `ValidTo`; a dev cookie has none. Ending at `exp`, not earlier, means a reconnect with the same token is refused (204 or 401), not looped.
  - `reason: "age"`: `MaxStreamMinutes` (30, ±10% jitter).
  - `reason: "shutdown"`: `ApplicationStopping`. Without this, an open stream would hold Kestrel shutdown for its full timeout.
  - The client aborting.
  EventSource reconnects on its own after `age` and `shutdown`, and the new request is authenticated again.
- Config `LiveUpdates:{Enabled=true, HeartbeatSeconds, MaxStreamMinutes, MinStreamSeconds=60, CoalesceMs, MaxStreams, RetryMs, ReconnectSeconds=5, ListenerName}`.
- Tests (`LiveStreamTests.cs`; real DB; reads with `ResponseHeadersRead`; `FakeTimeProvider` where time matters):
  - 401 with no token, 403 for a user not on the allowlist, 404 for an unknown project, 404 with `Enabled=false`, headers correct, `hello` first;
  - a card moved in project A reaches A's stream within 2 s and B's never;
  - renewal → no `change` frame (positive control as in slice 1);
  - with `CoalesceMs=1000`: 30 events on one card within 100 ms → exactly one frame; a comment → `detail` only; a move → `list`;
  - `event: ping` arrives (1 s config);
  - token with 20 s left → 204, at most one `hello` across a reconnect attempt;
  - token with 5 min left, fake time advanced to `exp` → `bye auth`;
  - `StopAsync` → `bye shutdown` and the stream ends within 2 s;
  - killing this factory's listener (`LiveHub.ApplicationName`) → `down`, then `reset` after reconnect;
  - 300 distinct cards → one `reset`;
  - `MaxStreams=1` → the second stream gets 503.

### Slice 3a: Client stream, refetch and deferral (L)
- New `web/src/live.ts`: `LiveProvider` (in App, per project) exposes `{ status: "connecting" | "live" | "down" | "off", subscribe(fn) }` through context.
  - **One stream per visible tab.** Open when the tab is visible. Close after 30 s hidden. On `visibilitychange` → visible, reopen and reconcile at once.
  - **Hidden tab:** frames and polls mark the tab dirty and fetch nothing. Becoming visible reconciles at once if dirty.
  - `hello` → status `live` (`down` if `live:false`), then a full reconcile. `change` → subscribers. `reset` → full reconcile. `down` → status `down`. `ping` feeds the watchdog. `bye` → status `connecting` and let EventSource reconnect.
  - **Any `error` → status `connecting`, so 10 s polling, until the next `hello`.**
  - **Watchdog:** no frame for 2.5 × heartbeat → close, recreate, reconcile.
  - **Retry cap:** five failures in a row without a `hello` (an Access login redirect shows up as a network error that EventSource retries forever), or a `CLOSED` state (204, 401, 403, 503) → close. Status `down`, then reopen on our own backoff, 30 s doubling to 5 min.
  - A 404 at open → status `off`. The stream is disabled or the project is gone; stop trying until reload.
  - Kill switch: `localStorage["aiboard:live"] === "off"` → status `off`, no stream (slice 0).
  - Only the frame type and card ids are read from frames. No text from a frame is ever shown.
- **Clock skew:** `skewMs` comes from the `Date` header of every API response (Kestrel sends it by default; `api.ts` records it). `hello.serverTime` refines it. Elapsed time and lease timers don't depend on the stream.
- **App:**
  - `list` ids or `reset` → `refreshSoon()`: trailing debounce 300 ms, at most one fetch a second, through the existing stale-drop path.
  - Poll every 60 s while `live`, 10 s otherwise.
  - Lease timer: refresh at the earliest `working.until` + 2 s, but never sooner than 5 s from now. Schedule it once per distinct `until`. An expired lease changes nothing in the DB, so nothing notifies.
  - `data-live={status}` on the top bar.
- **Ticket:**
  - Reloads (`loadSoon()`, 250 ms debounce, at most one per second) on a `list` or `detail` hit for its own card, on a `list` hit for any id in its `blockedBy`, `children` or `parent`, and on `reset`.
  - Poll 60 s / 10 s as App. Lease timer for its own card, with the same 5 s floor and once per `until`.
  - **Deferral:** live, poll and lease-timer loads are deferred, not run, while the send lock is held **or** `settling` is true. `decided()` and `refused()` already reload. When settling ends, one trailing load runs if anything was deferred. This closes both races in the facts above, the mid-send `NoLongerNeeds` and the false settle failure.
  - **Safety net in `useResource`:** a read dropped only because a newer read in the same epoch was already applied successfully resolves `true` (it was superseded, not failed). An epoch change still resolves `false`.
- **Rules a live update must keep:**
  - Never remount a decision whose key is unchanged. Never write a note or draft.
  - Never call `focus()`. One exception: when the focused element is removed because the card left the owner (`gone`), focus goes to the `NoLongerNeeds` notice (`tabIndex=-1`), not to `<body>`.
- Tests (`web/e2e/live.spec.ts`, desktop). `waitLive(page)` before every write:
  1. Home: `seed.moveCard(id, "Designed")` → the card shows under "Waiting on you", `msUntil` < 5000. Five moves; report the median and the worst.
  2. `seed.claim` → "Agent working · design · under a minute" within 5 s. Then `seed.renew` → `requestsTo(/\/cards$/)` = 0 over 2 s.
  3. Open decision kept: type a note on a Designed card, then write an event and a comment on this card and move another card. The detail refetch happens (wait for the response). The textarea is still focused, its value is unchanged, and an expando marker set on its DOM node is still there.
  4. Mid-send: hold the `/decide` response with `page.route`, move the card in the DB, release → the receipt shows and `NoLongerNeeds` never appears (checked with a MutationObserver).
  5. Settle: delay the settle read of `/cards/{id}` with `page.route`, trigger a live change → no "Couldn't refresh this card after your decision" alert. Exactly one trailing load after settling.
  6. Server reconnect: `killLiveListener()` → `data-live` goes to `down`, then `live`. A change made during the gap shows, and a `/cards` request starts within 1 s of `live`.
  7. Client reconnect: `page.route` fulfils the first `/live` with a finite body (`hello`, then the end), then `route.fallback()`. A change made before the second connection shows within 5 s of the second `hello`. `data-live` goes `connecting`, then `live`.
  8. Watchdog: a routed `/live` that sends `hello` and then nothing → recreated after 2.5 × heartbeat.
  9. Hidden tab, emulated by overriding `document.visibilityState` and dispatching `visibilitychange`: a change causes no fetch; visible → one reconcile.
  10. Kill switch: `aiboard:live=off` → no `/live` request; the 10 s poll still updates the list.
  11. No CSP violations in the console; axe unchanged.

### Slice 3b: Announcements and the failure note (S)
- **Announcement (id-based):** App diffs the ids in the "you" lane between list reads. Ids that are new since the last read, and that didn't come from the owner's own decision on this tab (ids decided here are remembered until the next read), are announced, merged over 2 s: "1 more card needs you: #57 Import database." or "3 more cards need you." It stays silent on first load, on a project switch, on reorders, on removals and on lease renewals. The node is `<div aria-live="polite" data-testid="live-announcer" class="visually-hidden">`, with no `role="status"`.
- **List failure:** a failed list read shows "Can't reach the board. Retrying…" (`data-testid="list-retry"`, `aria-live="polite"`), cleared on the next success. It replaces the permanent banner for list reads only (`App.tsx:62`). After 30 s not live, the top bar shows quiet text: "Live updates off · checking every 10 s" (`data-testid="live-offline"`).
- Tests: a card arriving in "you" → the announcer text once, naming it. The owner's own move of a card into a "you" column → silent. A renewal or a reorder → silent. A list read failing (routed 500) → the retry note, cleared on the next success. Existing `getByRole("status")` tests still pass unchanged.

### Slice 4: Elapsed time on working cards (S)
- `board.ts`: `elapsed(since, now)` formats like `waited()`: "under a minute", "12 min", "2 h 5 min", "3 d". It clamps at 0 and uses `Date.now() + skewMs` (slice 3a). `workingTag(card, now)` → "Agent working · design · 12 min".
- `useMinuteClock()` re-renders once a minute (aligned to the minute). Elapsed text is never in a live region.
- Shown on Home "In progress" rows, the ticket head tag, child rows and the split's Agents group. The working note keeps "since 10:14".
- Tests: the unit spec (`unit-elapsed.spec.ts`, desktop only, as `unit-linediff`); `working.spec.ts:16,38` and `home.spec.ts:28` become prefix matches; one test with a `since` 65 min ago reads "1 h 5 min".

### Slice 5: Desktop split inbox + Focus (L)
- **When:** `SPLIT_QUERY = "(min-width: 64rem)"` (inbox 20rem + gap + decision ≤ 44rem fits the 72rem shell), read once at open like `FOCUS_QUERY`. Between 40rem and 64rem, today's full page stays.
- **Latch (Ticket):** one rule for both screens, from card detail plus columns, as today (`Ticket.tsx:160`): `focus = (phone || wide) && lane ∈ {you, backlog} && !working`. Ticket reports `onLayout("split")` when `wide` latched Focus, otherwise `onLayout("page")`. App renders the inbox pane only on `split`. The phone result is unchanged. A missing card never latches, so the 404 screen shows.
- **Routes:** unchanged. `#/p/{p}/c/{id}` is the split for a decision card on a wide screen. `/full` forces the full page, which shows "Back to decision" (`Ticket.tsx:377`). Home stays Home; nothing opens automatically (D15).
- **Layout:**
  - App renders `<div className={split ? "split" : undefined}>{split && <InboxPane/>}<Ticket key=…/></div>`. The Ticket's child slot doesn't change, so it doesn't remount when the pane appears.
  - Through a Review next or a pane click, App keeps the pane until the new Ticket reports its layout. A non-split report removes the pane, so there is no flicker between two split cards.
  - The pane is App-level, not keyed by card, so its scroll position survives Review next.
  - CSS `split.css`: grid `20rem 1fr`. The pane is `position: sticky; top: 0; max-height: 100dvh; overflow-y: auto`.
  - **Narrowed after latching:** under 64rem, `split.css` hides the pane and goes to one column. The DOM, the latch and focus are unchanged. Widening shows the pane again.
- **Right side:** the Focus tree exactly as on the phone (`compact`): proof summary, evidence strip, folded extras, Composer, sticky DecisionBar at the bottom of the viewport. Two wide-screen differences, both keyed on the media query, not on a new prop:
  - The bar stays visible while typing: `useTyping` is enabled only when `FOCUS_QUERY` matched (`DecisionBar.tsx:184`).
  - Evidence keeps the desktop policy: video and text inline, "Show evidence N" scrolls (`Evidence.tsx:110,119`, `EvidenceViewer.tsx:71`).
- **`InboxPane`** (`web/src/InboxPane.tsx`), a `<nav aria-label="Inbox">`:
  - "Needs you ({n})" as an `<ol>` of links in `rankForOwner` order. Each row: `#id title` (2-line clamp), the ask (`questionLine`/`askFor`), priority, waiting. The first row carries `rankReason`.
  - "Agents" as a `<ul>`: working cards ("design · 12 min"), then queued cards ("merge queued").
  - The open card has `aria-current="page"` and a visible marker, not colour alone.
  - When the open card is no longer in Needs you (decided, or moved by a live update), it stays pinned under "Open" at the top, with its column ("now in Ready for Contract"). It goes when the owner navigates away.
  - Rows are keyed by card id, so a reorder keeps focus on the same row and says nothing.
  - On a selection change the selected row is scrolled into view with `block: "nearest"`, never on a live update.
  - A "Skip to decision" button first in the pane focuses the right side's `h1`. It is a button, not a `#` anchor, because routing is hash-based.
- **Agents rows** link to the card's page. A working card is not a decision, so it opens the full page (the latch). The Back button returns to the split.
- **Header in split:** `FocusHeader` gets a `split` variant: kicker "Review {i} of {n}" (omitted when the card isn't in the queue), `h1`, and **Exit focus** → `/full`. "‹ Inbox" is dropped; the pane is the inbox, and the top-bar count links Home.
- **Receipt:** unchanged (one `Receipt`). **Review next** is a link to the next card. The new ticket's `h1` takes focus (`focusHeading`), and `aria-current` moves in the pane. Nothing advances by itself.
- **Card leaves the inbox (live):** the right side shows `NoLongerNeeds` (existing `gone` rule, `decisionCount === 0`) and the pane pins the card under "Open". No layout flip, no focus move (slice 3a exception only).
- **Empty inbox:** the pane says "Nothing to review. Agents will put work here when it needs a decision." above Agents. The receipt says "Nothing else needs you right now." (existing). A new arrival updates the pane and announces once (slice 3b). It never replaces the open card.
- **Test migration:** the tests from the slice 0 audit open `/full` (helper `fullUrl(seed, id)`). Decision-flow tests that only use the bar's button names run in the split unchanged.
- Tests (`web/e2e/split.spec.ts`, desktop at 1280; one run at 1024 and one at 1023 for the edge):
  - the split shows for Designed, Step Review, questions, Error and Backlog cards; working and Done cards → full page; 1023 px → full page;
  - keyboard: Tab from the top bar reaches Skip to decision, then pane rows (`aria-current` on the open one); Enter on row 2 → its `h1` is focused; Tab reaches the bar; Accept → Review next focused → Enter → next `h1`; the pane's `scrollTop` is unchanged;
  - `/full` → full card with Back to decision; Exit focus → `/full`;
  - typing a note keeps the bar visible; a video evidence item plays inline;
  - live: the open card moved by `seed.moveCard` → `NoLongerNeeds` and the pinned "Open" row within 5 s; a new card arriving → the pane gains a row, the open decision is kept, focus is unchanged;
  - empty inbox state;
  - open at 1280, resize to 640 → the pane is hidden, one column, the same decision node, focus unchanged; resize back → the pane returns;
  - axe light and dark (`axeBoth`); `tapTargets` not required (desktop).
- Proof: `ux3-split-{light,dark}.png`, `ux3-split-receipt.png`, `ux3-split-no-longer.png`, `ux3-split-empty.png`, `ux3-split-narrowed.png`, `ux3-home-elapsed.png`, against the slice 0 before shots.

### Slice 6: Docs (S)
- `docs/WebBoard.md`: a "Live updates" section (channel, stream, status and fallback, kill switch, what is never announced) and a "Wide screens" section (split, latch, narrowing, Exit focus, evidence policy).
- `docs/Roadmap.md`: a UX3 table in the UX2 format plus a status line.
- `memory-bank/systemPatterns.md`: Web API (`/live`, `LiveHub`, `aiboard_ui`, `aiboard:exp`, 204 near expiry), Web UI (`live.ts` states, watchdog, poll 60/10 s, deferral while sending or settling, superseded-is-success, split latch, `InboxPane`) and the polling paragraph (V32 stays worker-only).
- `memory-bank/techContext.md`: V39 in the migration chain, `LiveUpdates:*` config, the e2e kill switch.
- `README.md`: the `docs/plans/` index row names UX3.
- A Decisions row for the owner defaults below once confirmed (D17).

## Risks and edge cases
- **SSE through Cloudflare Tunnel.** Cloudflare streams `text/event-stream` but closes a connection idle for about 100 s; the 25 s `ping` event covers it. Any compression or buffering on the path would hold frames back: send `no-transform`, no compression middleware. The client watchdog catches a stream that stays open but goes quiet. **Manual check** through the real tunnel: a move shows in under 2 s, and the stream survives 10 idle minutes.
- **Access session expiry.** The edge checks Access only when a request starts, so the server ends the stream at the token's `exp`. A reconnect with less than 60 s left gets 204. With an expired session the edge likely redirects to the login page, which EventSource reports as a network error and retries forever. The retry cap (five failures) turns that into `down` and backoff. Polling then fails with today's sign-in message (`api.ts:158`) or a network error, and Reload goes through Access; drafts survive (UX2). **Manual check** with a 15-minute Access session.
- **CSP.** `default-src 'self'` already covers `connect-src` for the same origin. A future cross-origin API would need `connect-src`. Slice 3a test 11 guards it.
- **Connection limits.** HTTP/1.1 (local `127.0.0.1:5080`) allows 6 connections per origin, shared by all tabs. Each visible tab holds one stream; hidden tabs drop theirs after 30 s. More than about four visible tabs of the board on a local HTTP/1.1 origin would starve requests. This is accepted and documented. Over the tunnel, HTTP/2 multiplexes. `MaxStreams` caps the server; past it, clients poll.
- **Notification storms.** A step loop writing many events: same-transaction payloads merge in Postgres, then the server's 250 ms coalescing, then client throttles of one list and one ticket fetch per second. `D` changes never refetch the list.
- **NOTIFY serialises commits.** Postgres takes a database-wide lock at commit for every transaction that issued `NOTIFY`, so such commits run one at a time. V39 makes most board writes notify, including worker event and section writes. That's negligible at one owner and a few workers. Measure the commit time of a step-loop burst before Phase 3 scales the worker pool.
- **Postgres notify queue.** A LISTEN session that stops reading holds the shared queue for every channel (8 GB, then `NOTIFY` fails). The worker's `aiboard_board` would fail with it. So the handler never blocks, and the 15 s ping plus TCP keepalive detect a dead connection. A stuck process is still a risk. Watch `pg_notification_queue_usage()` in a Grafana panel (follow-up).
- **DB connections.** +1 LISTEN connection per API process. Stream requests hold no pooled connection after `RequireProjectAsync`. Refetches cost what the 10 s poll costs today, at a lower rate while idle (60 s).
- **Lease expiry is silent in the DB.** It is covered by the lease timers (5 s floor, once per `until`) and the 60 s safety poll.
- **Clock skew.** The `Date` header on every response sets it, without needing the stream. Elapsed time is clamped at 0.
- **Races with the owner's own decision.** Loads are deferred while sending and while settling, and a superseded read counts as applied. Slice 3a tests 4 and 5 prove both.
- **Split changes desktop tests.** The slice 0 audit sizes it. Expect tens of tests to switch to `/full`. The decision components themselves are the ones UX2 already tests on the phone.
- **Phone behaviour on desktop.** The split uses the phone Focus tree: sticky bar, a restored note starts minimised. That differs from UX2 A10 ("desktop keeps the inline field") for the split only; the full page keeps A10. The bar stays visible while typing, and evidence stays inline on wide screens.
- **Test flakiness.** Every "nothing happened" assertion is paired with a positive control. Live tests wait for `data-live="live"` before writing and allow 5 s, with the median reported. Heartbeat, reconnect and retry are shortened by config, and coalescing is tested at 1000 ms. Token expiry uses `FakeTimeProvider`. The listener kill names this run's listener only. The fake-clock specs run with the kill switch on, so they keep their poll timing. CI's shared Postgres has other LISTENers, so payloads are filtered by the test's own project.

## Manual checks (not automatable)
- Through the real Cloudflare Tunnel and Access: move latency, a 10-minute idle stream, Access session expiry mid-stream, then reload.
- Two monitors with two visible windows on one project: both update, with two streams.
- Screen reader (NVDA and VoiceOver) on the split: pane, Skip to decision, `aria-current`, one announcement naming a new card, silence on renewals.

## Size and batching
| Slice | Size |
|---|---|
| 0 Harness, live audit, split audit | S |
| 1 V39 notifications | S |
| 2 API live stream | M |
| 3a Client stream, refetch, deferral | L |
| 3b Announcements, failure note | S |
| 4 Elapsed time | S |
| 5 Desktop split | L |
| 6 Docs | S |

- **Batch A (in parallel):** A1 = slices 1 → 2 (DB and API only). A2 = slices 0 and 4, plus no-op seams: `LiveProvider` with status `off` and the kill switch; `onLayout` and `SPLIT_QUERY` in `viewport.ts`; `InboxPane` empty; deferral of the 10 s poll while sending or settling, plus superseded-is-success (that fixes today's races on its own).
- **Batch B (one agent):** slices 3a → 3b on A1's endpoint.
- **Batch C (one agent):** slice 5, then slice 6.

## Proof (under a minute)
- `live.spec.ts`: the median and the worst move-to-screen time over five moves (assert < 5 s, report the median; target under 2 s; poll fallback 10 s).
- `requestsTo` = 0 after a lease renewal.
- Before/after shots at 1280: Home with elapsed, Designed split, receipt with Review next, no-longer-needs, empty inbox, narrowed to 640, light and dark.
- Test counts: `dotnet test` (API: baseline 126 + about 28 new), `npm run test:e2e` per project (desktop baseline 179 + about 25 new; phone and phone-390 unchanged at 76 each), all with `AIBOARD_TEST_REQUIRE_DB=1`.

## Owner defaults (default, owner may override)
1. **Split by default at 64rem (1024 px) and wider, for every decision card.** Exit focus is per card (`/full`), not a saved preference. Narrowing after opening hides the pane (slice 5).
2. **The split uses the phone Focus behaviours** (sticky bar, minimised restored note), except that the bar stays visible while typing on wide screens. Evidence keeps the desktop policy (inline video and text, keyed on the media query). The full page keeps UX2 A10.
3. **Announce new cards that need the owner:** id-based, polite, naming the card, in a node existing tests can't match (`aria-live` with a test id, no `role="status"`).

## Review amendments (Fable, 2026-12-08)
| Id | Finding | Where it landed |
|---|---|---|
| H1 | Live breaks `networkidle` waits, fake-clock specs and `getByRole("status")` | Facts (Playwright); Slice 0 live audit (explicit waits, kill switch, test ids, scoped locators); Slice 3b node |
| H2 | Error handling, heartbeat as an event, watchdog, retry cap | Design decision 5; Slice 2 `event: ping`; Slice 3a status, watchdog, retry cap; tests 7–8 |
| H3 | No reconnect loop at `exp − 30 s` | Slice 2 ends at `exp`, 204 under 60 s left; test "20 s left" |
| H4 | Own-decision echo races the settle | Facts (`resource.ts:36-39`, `Ticket.tsx:98,186`); Slice 3a deferral while settling + superseded-is-success; test 5 |
| H5 | Latch in Ticket, not from the list summary | Design decision 6; Slice 5 latch and `onLayout` |
| H6 | Latched split in a narrowed window | Slice 5 layout (pane hidden under 64rem); test at 640 px |
| M1 | Drop cross-tab leader election | Old decision 5 removed; Slice 3a one stream per visible tab; Risks (connection limits); Out of scope |
| M2 | Hidden tab: dirty, no fetch | Slice 3a; test 9 |
| M3 | Reload on related cards | Slice 3a Ticket (blockedBy, children, parent) |
| M4 | Lease timer floor; skew without the stream | Slice 3a lease timers, `Date` header skew; Slice 4 |
| M5 | Test robustness | Slice 0 (`waitLive`, listener name); Slice 2 (`CoalesceMs=1000`, `FakeTimeProvider`, per-process name); Slice 3a tests (< 5 s, median, routed finite body) |
| M6 | Id-based announcement | Slice 3b |
| Low | `Enabled=false` → `off`; 15 s ping + Keepalive; NOTIFY commit serialisation; "force the Focus latch on desktop"; split slice 3 | Slices 2 and 3a; Risks; Slice 0; Slices 3a/3b |
| Owner | Defaults 1–3 | Owner defaults; Slice 5 right side (bar while typing, evidence policy) |

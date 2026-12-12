# P4-1a: worker registry and the Workers screen

Status: plan, 2026-12-12. Stage 1a of [P4-worker-pool.md](P4-worker-pool.md), written to its Review amendments W1 to W6 and L1 (binding) and to the slice 0 result in `spikes/p4-1a/results.md` (PR #143). Lease length (1b), quota (P4-3), capabilities (P4-2) and the laptop are not in this stage.

## Bottom line

- **Resume already works.** Slice 0 proved the exit row "kill a worker mid-step and the job resumes" on today's lease: about 120 s from kill to takeover, one accepted attempt, no writes from the dead or the frozen worker. This stage does not touch that mechanism.
- **What is missing is the owner's view.** Nothing records which workers exist. The owner cannot tell "no worker is running" from "a worker is busy" from "a worker died". This stage adds that view and nothing that acts on it.
- **Display only (W1).** The registry never authorises a takeover, never extends a lease and never decides what is reaped. The only liveness signal that moves a card is still the claim lease.
- **Parts:**
  - a `worker` table and `board_card.claimed_worker_id`;
  - a heartbeat that rides on the lease renewal (W2) and uses the database clock (W3);
  - `running|stopping|stopped` states, with "lost" derived;
  - `GET /api/projects/{p}/workers`, a sweeper in the API, and a `W` live notification (L1);
  - a Workers screen for desktop and phone;
  - container reaping that knows which worker owned a container (W5), which also closes slice 0's gap 1 (no reaper in stub mode);
  - the kill proof extended to assert what the registry shows.

## Facts this plan relies on

- **Claims:** `CardClaimGuard` claims every card a worker runs. `PgCardClaims.TryClaimAsync` sets `claimed_by` (a display name), a token and a 2-minute lease. `ClaimLease` renews every 40 s and cancels the run when no renewal was confirmed before the last confirmed lease end minus the margin, judged by a `Stopwatch`.
- **Slice 0 found two gaps:**
  1. `IContainerReaper` is registered only in Docker mode (`Program.cs`). A stub-mode worker's `aiboard-chk-*` check container survived the takeover and the whole next run.
  2. An `agent_run` row is written when the run ends, so a killed run leaves no row. The registry cannot be built on `agent_run`.
- **`AgentIdentity`** is `(FamilyName, MachineName)`, random family name per process. Two workers on one host have different display names (the proof relies on this).
- **Notifications:** V39/V40 triggers `pg_notify('aiboard_ui', '{project} {card} {L|D}')`. `LiveHub` ignores any payload that is not exactly that shape, so a new `W` kind is ignored by an old API during a rolling restart.
- **One process, one project:** a worker runs one `DbBoard:Project`. A registry row therefore has a `project_id`, and the screen is per project.
- **Docker reaper today:** `DockerContainerReaper.StopCardContainersAsync(card, claimedAt)` removes the card's containers created before the new claim, by name pattern `{prefix}-{projectHash}-{card}-…`, on this host only.
- **Slot networks (P3-6):** a killed worker's slot lock is freed by the OS, and the next lessee removes a leftover container of this project under the lock. The reaping here is the same `docker rm -f`, so the two cannot conflict.

## Design

### 1. Schema (one migration, number assigned at merge; S4)

```
worker(
  worker_id        uuid primary key,          -- one per process start
  project_id       text not null references board_project on delete cascade,
  display_name     text not null,             -- AgentIdentity.DisplayName
  host             text not null,             -- Environment.MachineName
  os               text not null,
  mode             text not null,             -- polling | agent
  version          text not null,             -- assembly informational version
  state            text not null check (state in ('running','stopping','stopped')),
  started_at_utc   timestamptz not null default now(),
  last_seen_utc    timestamptz not null default now(),
  stopped_at_utc   timestamptz null,
  lost_at_utc      timestamptz null           -- set by the API sweeper only; see 4
)
board_card.claimed_worker_id uuid null references worker(worker_id) on delete set null
```

- No `current_card_id` and no `current_stage` (W4). The screen joins `board_card` on `claimed_worker_id` where the working rule holds (`claim_expires_utc > now()` and `column_name = claimed_column`).
- No capabilities column yet (P4-2 adds it with its own migration).
- Index on `(project_id)` only (M2: no index on `last_seen_utc`, which is written every beat).
- `claimed_worker_id` is set in `TryClaimAsync` and cleared in `ReleaseAsync`, in the same statements that set and clear the token.
- Deleting a `worker` row does not touch a live claim: the column goes to NULL, the token keeps its lease.
- The V39 card trigger's `WHEN` list is unchanged: `claimed_worker_id` always changes together with `claim_token`, which is already in it.

### 2. The worker session and the heartbeat (W2, W3)

- **`IWorkerSession`** (new singleton, worker process): holds `WorkerId`, registers the row at startup (`INSERT … state='running'`) in `agent` and `polling` modes, and owns the state changes. Other modes (metrics, validation, diagnose, init) register nothing.
- **One liveness path.** Two writers, one meaning:
  - **While a card is held:** the lease renewal statement also bumps the worker row. It is one data-modifying statement:
    `WITH r AS (UPDATE board_card SET claim_expires_utc = now() + $3 WHERE card_id = $1 AND claim_token = $2 AND claim_expires_utc > now() RETURNING 1), w AS (UPDATE worker SET last_seen_utc = now(), lost_at_utc = NULL WHERE worker_id IN (SELECT worker_id FROM worker WHERE worker_id = $4 FOR NO KEY UPDATE SKIP LOCKED) AND EXISTS (SELECT 1 FROM r)) SELECT count(*) FROM r` (B1: the result is the card update only).
    A renewal that fails (claim lost, expired) bumps nothing.
  - **Every 15 s, from a timer** (the idle worker has no lease): `UPDATE worker SET last_seen_utc = now() WHERE worker_id = $1 AND state <> 'stopped'`. The timer skips its beat when `IWorkerSession.LeaseHealthy` is false. `LeaseHealthy` is true when no card is held, or every held lease still has a confirmed end in the future by the same monotonic clock `ClaimLease` uses. So a stuck or failing renewal cannot be hidden by the timer: the worker stops reporting at the same moment it would cancel its run. This keeps W2: the heartbeat feeds, and is fed by, the self-fence clock.
- **DB clock only (W3).** Every timestamp is `now()` in SQL. The API returns `secondsSinceSeen = extract(epoch from now() - last_seen_utc)` computed in the query. No worker or API wall clock is compared with another.
- **Suspended Linux worker: wall-clock jump check, not the sleep inhibitor.** A frozen process (the slice 0 suspend test) is already caught: `Stopwatch` keeps counting. A whole-system suspend is not: on Linux `CLOCK_MONOTONIC` does not count suspended time, so the worker wakes believing its lease has time left while the database says it expired. (DB writes stay fenced either way; what runs unfenced is git, the shared worktree and a container, until the next renewal.) Chosen fix: each `ClaimLease` loop turn and each heartbeat turn compares the wall-clock delta (`TimeProvider.GetUtcNow`) with the `Stopwatch` delta. If wall minus monotonic exceeds 5 s, the confirmed lease end is no longer trusted: renew at once, and call `onLost` if that renewal does not succeed. Reasons: it works for lid-close and forced suspend, which `SystemSleepInhibitor` cannot stop (it only asks the OS not to idle-sleep); it needs no per-OS code; and a fake `TimeProvider` makes it testable. The inhibitor stays as it is; nothing relies on it. `ClaimLease` gains an optional `TimeProvider` (default system).
- **No new takeover rule.** `TryClaimAsync` still accepts a claim only when `claim_expires_utc < now()`.

### 3. States and Ctrl+C

- `running` at registration; `stopping` when `ShutdownCoordinator.RequestShutdown()` first returns true (first Ctrl+C, finishing the current card); `stopped` + `stopped_at_utc` when the host exits normally. The second Ctrl+C, a crash or a kill cannot write: the row keeps `running` or `stopping` and goes stale.
- **Lost is derived** (W4): `state in ('running','stopping') and last_seen_utc < now() - LostAfter`. `LostAfter` is 45 s (three missed 15 s beats), `Workers:LostAfterSeconds`, read by the API only. The `status` field the API returns is `running | stopping | stopped | lost`.
- "Lost" means "has not reported for 45 s". It does not mean the card has been taken over: the card is retried when its lease ends, up to 2 minutes after the last renewal. The screen says so in words.
- The shutdown hook writes `stopped` with a 3 s timeout and swallows failures (the database may be the reason for shutting down).
- `mode=agent` (one card, then exit) registers, runs, writes `stopped`.

### 4. API, sweeper, live updates (L1)

- **`GET /api/projects/{project}/workers`**, in the `/api` group so the Access fallback policy applies. Unknown project → 404. Project-scoped in SQL. Response:
  `{ lostAfterSeconds, workers: [{ id, name, host, os, mode, version, state, status, startedAt, secondsSinceSeen, card: { id, title, column, workingSince } | null }] }`.
  - `card` comes from the join in design 1, the working rule only (an expired claim is not "working").
  - Newest first within status; at most 100 rows. The API returns names and titles as data; the UI renders them as plain text.
  - No pid, no environment, no paths.
- **Sweeper** (`WorkerSweeper : BackgroundService` in the API; `Workers:SweepSeconds` default 30, a test can lower it):
  1. `UPDATE worker SET lost_at_utc = now() WHERE state IN ('running','stopping') AND lost_at_utc IS NULL AND last_seen_utc < now() - LostAfter`. This stores nothing the screen needs (status is derived); it exists so the change is a real row change that fires the notification.
  2. A heartbeat that arrives later clears it: the heartbeat statement also sets `lost_at_utc = NULL`.
  3. `DELETE FROM worker WHERE (state = 'stopped' OR lost_at_utc IS NOT NULL) AND last_seen_utc < now() - interval '1 day'`.
  Several API instances running the sweeper is harmless (idempotent statements).
- **Trigger:** AFTER INSERT OR DELETE on `worker`, and AFTER UPDATE `WHEN (OLD.state, OLD.lost_at_utc) IS DISTINCT FROM (NEW.state, NEW.lost_at_utc)`. A heartbeat alone (`last_seen_utc`) never notifies. Payload `{project} 0 W` (card id `0`, kind `W`).
- **`LiveHub`:** a payload with kind `W` sets a `workers` flag on the project's subscribers. The `change` frame gains `workers: true` (coalesced with the card ids in the same `CoalesceMs` window). `reset` and `down` need no change. Old clients ignore the unknown field.
- **`live.ts`:** `LiveEvent` change gets `workers: boolean`. The Workers page refetches on `workers: true` and on `reset`; `pollMs(status)` gives the fallback (60 s when live, else 10 s). The existing live tests and `ids()` handling are updated for the new field.
- **Staleness on screen without a notification (code review H1):** heartbeats are silent, so the page cannot extrapolate `secondsSinceSeen`: a healthy worker would flap to "Not responding" between reads. The page shows the server's `status` only (never derives lost), reads at least every `lostAfter/3` (15 s) whatever the stream says, reads at the moment a worker the server called running could have crossed the line (`msUntilWorthAsking`), and reads on any change of the card list (≤1 read/s; chosen over a V43 `W` on `claimed_worker_id`, which would need a migration for something the card list already announces).

### 5. Reaping: W5 and slice 0's gap 1

- **Stub-mode gap (cheap, in scope).** The reaper is registered only inside `if (dockerMode)`, because its prefixes come from the Docker executors' options. Step-check containers (`aiboard-chk-*`) exist in every mode. Register `DockerContainerReaper` in every mode that claims cards, with the agent prefixes taken from the options' default constants when the Docker options are not configured. If `docker` is unavailable, the reaper already logs a warning and returns; it logs it once per process instead of once per takeover. Slice 0's "YES, the check container survived" assertion becomes "no".
- **W5: two reap points, one rule (B2).** The existing takeover reap (containers of the taken card created before the new claim) stays. A startup sweep is added: after registration, the worker lists this project's agent and check containers on its Docker host (`docker ps -a`, name pattern with the project hash, any card), THEN reads the cards' claims (H2), and:
  - **Keep** a container when its card has a live claim (`claim_expires_utc > now()`), whoever holds it. W5's "live worker" means "live claim" (W1: only the lease says who is alive). No heartbeat status, no host compare.
  - **Remove** it (by container id) only when its card has no live claim.
  - Containers whose name does not match this project's pattern, or whose card id is not a number, are left alone.
  - A container labelled `aiboard.worker={id}` whose id is not in this database's `worker` table is left alone (M4).
  - It never runs while the process is shutting down.
- **Same-host live workers are safe:** the proof runs A and B on one host; B's startup sweep must not remove A's live container (its card has a live claim).
- **Cross-host removal** (a claim held by a worker on another host while a container sits on this one) needs a Docker daemon id and moves to P4-5.
- **Stale rows:** the API sweeper (design 4) deletes old rows. A worker never edits another worker's row.

### 6. The Workers screen

- **Route:** `#/p/{project}/workers` (`route.ts` gains `workers?: true`). Reachable from the TopBar: a link "Workers" with a count of running workers. When cards wait in agent columns and no worker is running, the link reads "No worker running" with a warning mark and text (not colour alone). Both come from the same `GET` plus the card list already loaded; the count is not polled separately.
- **Layout, wide screens:** a `<ul>` of rows (not a `<table>`, so the same markup works on a phone). Each row: name (heading level 2 inside the list), host and OS, status word, "Working on #N title (stage, 4 min)" as a link to the card, "Last seen under a minute ago" or "Lost 3 min ago", version. Running and stopping workers first, then lost; stopped workers are folded in a `<details>` "Stopped workers (N)".
- **Phone:** one card-style row per worker, full width, the card link at least 44 px tall, no horizontal scroll at 390 px; status word first so it is read before the name.
- **Meaning, in words on the page:** a short sentence under the heading: "Lost means no report for 45 seconds. A card a lost worker held is retried by another worker when its 2-minute lease ends." The empty state: "No worker is running. Cards that need an agent will wait. Start one with `pwsh scripts/start.ps1 -Workspace <repo> -WorkerOnly`."
- **Live:** `useLive().subscribe` for `workers: true`/`reset`; failed reads show the existing "Couldn't refresh" pattern with Try again; `useMinuteClock` re-renders the ages. The focus does not move on a live update. An announcement (`aria-live=polite`) of "N workers running" is NOT added: the page is a status board, not an inbox, and the existing live announcer is for cards that need the owner.
- **Text safety:** names, hosts, versions and card titles render as plain text; nothing from a worker is interpreted.
- **Theme:** the existing tokens, light and dark. Status is shown by the word and a shape, never colour alone.

### 7. The kill proof, extended

`KillWorkerProofTests` gains registry assertions. Each scenario:

- Before the fault, `GET workers` (the store call the endpoint uses) shows A `running` with the card as its current card, and B `running`, idle.
- 50 to 60 s after the fault (before the takeover) A reads `lost` while the card is still A's claim: this pins "lost does not mean taken over".
- After the takeover B shows the card as its current card, A's row has no card, `claimed_worker_id` equals B's id.
- After the run, the card is back to no claim and B is idle.
- Suspend scenario: after A resumes, its row reads `running` again (its heartbeat cleared `lost_at_utc`), it holds no card, and the state snapshot is still identical.
- Stub-mode reaping: A's check container is gone when B's run starts (replaces the slice 0 "YES" note).
- A graceful stop: a third scenario starts a worker, sends a Ctrl+C-equivalent (`GenerateConsoleCtrlEvent`, or the worker's `--mode agent` exit path where that is not possible on the CI host) and asserts `stopping` then `stopped`, and that the row is not shown as lost.

## Slices

| # | Slice | Proof |
|---|---|---|
| 1 | Migration; `IWorkerSession` (register, state, timer heartbeat); `claimed_worker_id` in claim and release; renewal bumps the worker row in the same statement; `LeaseHealthy`; wall-clock jump check in `ClaimLease` (`TimeProvider`) | DB tests: registers and stops; renewal and heartbeat move `last_seen_utc` with the DB clock; a failed renewal bumps nothing; the timer skips while the lease is unhealthy; `claimed_worker_id` set, cleared, kept after takeover; a fake-clock jump of 10 s with a stopwatch gap forces a renewal and, when it fails, `onLost`; the existing `CardClaimGuardTests` still pass |
| 2 | Graceful states; API endpoint; sweeper; `W` trigger; `LiveHub` and `change.workers`; `live.ts` and its tests | API tests: scoping (another project's workers are invisible; unknown project 404), `secondsSinceSeen` and `status` for seeded `last_seen` values, a heartbeat never notifies, an insert and a state change do, the sweeper marks and deletes and a later heartbeat clears; `BoardUiNotifyTests` and `LiveStreamTests` extended; Ctrl+C test for `stopping` and `stopped` |
| 3 | Reaper: register in every mode; once-only unavailable warning; startup sweep (keep/remove rule); worker-aware takeover log | `ContainerReaperTests` with the fake docker covering every keep/remove row (live claim kept whoever holds it, incl. NULL worker id, lost worker, different host string; no live claim removed; foreign names and unknown-worker labels untouched; a claim landing between the container list and the claim read); one in-process real-Docker test; the slice 0 test flips its stub-mode assertion |
| 4 | Workers screen, TopBar link, route, styles | Playwright `workers.spec.ts`: running, working with card link, lost, stopped folded, empty state, live insert and live lost, age text, 401 and failed-read banner; axe light and dark; keyboard path (skip to a card link and activate it); phone 412 and 390 (no horizontal scroll, tap targets); screenshots into `test-results/screens/` |
| 5 | Kill proof extended (design 7); docs and memory bank | the extended test, three runs in a row; `docs/WebBoard.md` Workers section; Roadmap Phase 4 row; memory bank (`systemPatterns` working flag and live stream, `techContext` migration chain); README index entry |

Slices 1 to 3 do not change what the owner sees except a log line, so each can ship before the UI. Slice 4 needs 2.

## Exit table

| Row | Proof |
|---|---|
| A worker registers, heartbeats on the DB clock and shows `running` | slice 1 tests |
| The heartbeat shares the lease's statement and its fence clock (W2) | renewal statement test; timer-skip test |
| A killed worker reads `lost` within 45 s (API status); the page within one sweep or one minute; the card is still its claim until the lease ends | extended kill proof |
| A taken-over card shows B as its worker; A shows no card | extended kill proof |
| Ctrl+C shows `stopping` then `stopped` | slice 2 test; extended kill proof |
| A system suspend is detected without relying on the sleep inhibitor (W3) | fake-clock jump test |
| The registry changes nothing about takeover (W1, B1): the WHERE clause of claim and renewal is unchanged and no registry state can make a claim or renewal fail | worker row deleted mid-hold, row lock held on `worker`, a lost-but-leased worker's card not claimable |
| Mixed versions: an old worker's claim gets `claimed_worker_id` NULL and is not reaped | trigger test with the old statement text; sweep keep row |
| A worker row deleted mid-run does not stop the run; the next heartbeat re-registers | slice 1 test |
| A W-only change frame (`{list:[],detail:[],workers:true}`) is delivered | `LiveStreamTests` |
| A container with no live claim is reaped on takeover and at startup; one with a live claim, whoever holds it, is not (W5, B2) | reaper tests; kill proof |
| Stub-mode workers reap check containers (gap 1) | kill proof |
| The Workers screen works on desktop and phone, light and dark, with a keyboard, with axe clean | `workers.spec.ts` |
| Live: a worker appearing, changing state or going lost updates the page without a reload | `workers.spec.ts`, `LiveStreamTests` |

## Review amendments (Fable plan review 2026-12-12, "sound with changes"; binding; they override the design above where they differ)

**Blockers**

- **B1. A missing `worker` row never breaks a claim or a renewal.**
  - The renewal result is the card update only (statement in design 2; the worker update takes `FOR NO KEY UPDATE SKIP LOCKED`, so a locked or missing row skips the bump and the renewal still returns).
  - `TryClaimAsync` sets `claimed_worker_id = (SELECT worker_id FROM worker WHERE worker_id = $6)`: NULL when the row is gone.
  - The timer heartbeat is an upsert: when 0 rows were updated it re-registers the row.
  - Tests: delete the row mid-hold, renewal true, run not cancelled, next claim wins; a row lock held on `worker`, renewal still returns.
- **B2. Reap rule for 1a:** keep iff the card has a live claim, whoever holds it; remove only with no live claim. No heartbeat status, no host compare. W5's "live worker" reads as "live claim" (W1). Cross-host removal keyed on a Docker daemon id moves to P4-5. Slice 3's table adds three keep rows: live claim + NULL worker id; live claim + lost worker; live claim + different host string.

**High**

- **H1.** The migration adds a BEFORE UPDATE OF `claim_token` trigger on `board_card`: when the token changed and `claimed_worker_id` did not change in the same statement, set `claimed_worker_id` to NULL (old workers, e2e fixtures). No backfill. Test with the old statement text.
- **H2. Sweep order:** list containers first, then read claims (a container exists only after its claim). A fake-docker test lands a claim between the two. Remove by container id.
- **H3. The jump check.**
  - On a jump the lease clock is charged (`confirmedUntil -= jump`), then renew at once: `false` → `onLost`; an exception or timeout → the normal retry until the (charged) cutoff.
  - One in-process detector (1 to 2 s tick, no DB) signals every held lease. The bound: a renewal is attempted within 2 s of wake.
  - The baseline is the last confirmed renewal.
  - The code uses `TimeProvider.GetTimestamp()` and `Task.Delay(…, timeProvider)` so a fake clock can create the gap.
  - Windows `QueryPerformanceCounter` does count time in system sleep, so on Windows the stopwatch alone catches a suspend; Linux `CLOCK_MONOTONIC` does not. The check is cheap on both. (Source: Microsoft's QPC documentation; not observable in CI.)

**Medium**

- **M1.** `LeaseHealthy` = `clock < cutoff` (confirmed end minus margin). The timer also beats while a card is held.
- **M2.** The heartbeat is a `PeriodicTimer`, non-overlapping, 5 s command timeout, failures swallowed with one log line per outage, never touching the run token. No index on `last_seen_utc`.
- **M3.** `LiveApi` writes `change` only when there are ids; `LiveSubscriber.Drain` and `OnlyIds` are updated so a W-only change is a frame. `LiveStreamTests` case for `{list:[],detail:[],workers:true}`.
- **M4.** Every agent and check container gets the label `aiboard.worker={workerId}`. The sweep leaves containers whose label is a worker id unknown to this database (the same project slug in a scratch DB must never reap the live board). Unlabelled containers follow B2.
- **M5.** `App` owns one workers resource (project load, `workers:true`, `reset`, `pollMs`); the TopBar and the Workers page read it. On the phone "Workers" sits in the Account panel, and so does the "No worker running" warning. The warning is suppressed while any card has `working`.
- **M6.** Words: "Not responding" instead of "Lost"; "Finishing its card, then stopping". A not-responding worker's card shows "Card #5 will be retried in about 1 min" from `working.until`. (API `status` value stays `lost`; the UI maps it.)
- **M7.** Playwright adds: dark on the phone, `zoomText`, TopBar states on desktop and phone, focus kept on live updates, the `killLive` poll fallback, a 200-character name and title with no horizontal scroll at 390, and status asserted as text.

**Low**

- **L1.** `DetectOrphanedContainersAsync` runs after the sweep, or its warning skips swept containers.
- **L2.** Check container names are `aiboard-chk-{hash}-{cardId}-{label}-{n}-{suffix}` (`StepLoopRunner.cs` `DockerSafe($"{cardId}-{label}-{n}")`): the card id follows the hash, so the card-id rule matches.
- **L3.** Delete and FK lock order: the sweeper's DELETE and a claim's `claimed_worker_id` subselect cannot deadlock because the claim only reads the worker row (the renewal's lock is SKIP LOCKED).
- **L4.** The graceful-stop test uses a new process group (`CREATE_NEW_PROCESS_GROUP` then `GenerateConsoleCtrlEvent` on that group) or the `--mode agent` exit path, never the test's own group.
- **L5.** Exit-row wording fixed (above).
- **L6.** Exit rows added: mixed version, row deleted mid-run, W-only frame. The H1 trigger is in slice 1.

## As built (2026-12-12)

All five slices are built (one commit each). Deviations from the plan and the amendments:

- **H3 detector.** Each `ClaimLease` loop ticks every second and checks the wall clock itself, instead of one shared detector signalling every lease. The bound (a renewal attempted within about 2 s of waking) holds; a process holds one or two leases, so a shared timer would add code for nothing.
- **Migration number.** V43 (S4: renumber at merge if another stage lands first).
- **`worker_ui_*` triggers and the claim guard trigger** are in the same migration as the table.
- **Graceful stop.** The unit test covers `ShutdownRequested` raising once and the session writing `stopping` and `stopped`. The process-level test uses `--mode agent` (exit writes `stopped`, mode `agent`). A real Ctrl+C on a child console (`stopping` in a live process) was not automated: `GenerateConsoleCtrlEvent` needs a new process group with `CREATE_NEW_PROCESS_GROUP`, which .NET's `Process` cannot start. It is a manual check.
- **Heartbeat and DB clock.** The kill proof reads the registry with the API's own rule in SQL (the API host is not started by the worker test project); the API endpoint is tested separately.
- **Kill proof numbers** (stub workers, one host): A reads "lost" 41 to 45 s after the kill or suspend, 75 s before the card is taken over (about 119 s); B is named as the card's worker while it runs it; A's check container is removed by B's reaper at the takeover (slice 0 found it still running); after waking, a suspended A reports again as running with no card.
- **Playwright** adds `workers.spec.ts`. Desktop-only: the "keeps beating for over 70 s, never flaps" test (about 80 s) and the top-bar tests.
- **Code review fixes (2026-12-12):**
  - H1 (no flapping, see design 4).
  - M1: the page also reads on card-list changes.
  - M2: top-bar words ("0 workers", "1 worker finishing"; "No worker running" only as the warning).
  - M3: the claim's worker lookup is `FOR KEY SHARE SKIP LOCKED`, so a locked or deleted worker row yields a NULL id and the claim still wins.
  - L1: a worker that takes over its own expired claim restores its id after the guard trigger cleared it.
  - L2: the takeover reap skips containers labelled with a worker id this database does not know. A label naming a worker row deleted after `Workers:KeepHours` cannot be told from another database's id (ids are random), so such a container is left for the orphan warning and a manual `docker rm -f`.
  - L3: a suspected sleep marks the lease unconfirmed (`Healthy` false, heartbeat quiet) and renews at once, retrying every second; it cancels only when the renewal says the claim is gone, is stuck, or the uncharged cutoff passes. A stepped wall clock plus a brief database outage therefore cannot kill a healthy run.
  - L4: the kill proof removes a claimless decoy container at B's startup, and a real-Docker sweep test covers keep, remove and unknown-worker rows.
- **Reaper in stub mode** is the cheap fix for slice 0's gap 1, done in slice 3: the reaper is registered in every mode.

Proof runs: see the commit messages of the five slices; the full-suite results are in the stage report.

## Risks

- **Two meanings of "lost".** An owner may read "lost" as "the card is already moving". The page and the API doc say it is a report about the worker, and the card is retried at lease end. If this still confuses, 1b (a shorter lease) narrows the gap; the registry must not paper over it.
- **A database outage looks like every worker lost.** Heartbeats fail together, and the lease fails the same way. The API cannot read the table either, so the screen shows its failed-read banner, not a wall of lost workers.
- **The startup sweep removes the wrong thing.** The rule keeps a container whenever its card has a live claim, and the takeover reap's "created before the new claim" rule stays. Unmatched names and unknown-worker labels are never touched. Slice 3's table covers each row.
- **The sweep keeps too much.** A dead worker's container on a card that another worker has since claimed is kept until that claim's takeover reap or its end. That is accepted; the takeover reap already covers the common case.
- **`ClaimLease` change.** The renewal statement and the jump check touch the code the fencing proofs rely on. The existing `CardClaimGuardTests` (stuck renewal, stale worker, expired lease never revived) and the slice 0 proof must stay green; they are the gate for slice 1.
- **Several workers, one project, many rows.** A worker that restarts often leaves rows. The sweeper deletes them after a day; the screen shows at most 100 and folds the stopped ones.
- **Notification load.** Heartbeats do not notify, so the stream sees only inserts, deletes and state or lost changes.
- **Migration number.** Assigned when the stage merges (S4); other stages are also adding migrations.

## What this stage does NOT do

- **No heartbeat-based takeover** and no change to lease length (W1; lease length is 1b, the owner's decision).
- **No capability matching** (P4-2), no quota or Wait cards (P4-3), no exclusive resources in the database (P4-4), no laptop worker or worker-to-API protocol (P4-5, S3).
- **No controls** on the screen: no stop, drain or restart button. It is read-only.
- **No per-run "run by worker X" in card history.** The card shows its current worker only while it is held.
- **No cross-host reaping of another host's containers.** Each worker reaps its own host (W5).
- **No change to the `agent_run` table.** A killed run still leaves no row; the registry does not need one.

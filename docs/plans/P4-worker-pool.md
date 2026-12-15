# Phase 4: worker pool (plan)

Status: draft, 2026-12-12 (overnight), for the owner's decisions in the morning. Roadmap §4 and Phase 4: leases and heartbeats, capability matching, a second worker (the laptop), GPU as an exclusive resource, the GPU broker, tiers, standing rules, the substitution policy, notifications, review-queue backpressure.

**Exit (Roadmap):**
- Kill a worker mid-step and the job resumes.
- A whitehole frame-rate run on the laptop through the broker.
- A "quota out → Wait" card.

## Bottom line

Phase 4 splits into stages that each ship alone. Four can be built and proven on this PC alone (two worker processes stand in for two machines); two need the laptop.

| Stage | What | Needs the laptop | Exit row |
|---|---|---|---|
| P4-1 | **Worker registry + heartbeats + Workers screen.** Workers register, heartbeat every 15 s, and show on a Workers page (host, capabilities, current card, last seen). A dead worker's claim is taken over within one lease; its leftover containers are reaped. | no | "kill a worker mid-step and the job resumes" |
| P4-2 | **Capability matching.** Workflow roles and states declare `requires` (e.g. `gpu`, `docker`, `harness:codex`, `os:linux`, `ram>=16`); workers advertise capabilities from config plus probes; selection skips cards a worker can't run; the card says "waiting for a worker with …". | no | — |
| P4-3 | **Quota out → Wait card + substitution policy.** A rate-limited harness marks a `harness_quota` row (reset time when the CLI gives one). Cards wait visibly ("Claude quota out, resets 14:00") with **Wait** / **Use <alternative>** (needs your OK, D-roadmap §4). Policy per role: `wait` (default), `ask`, `substitute`. | no | "quota out → Wait" card |
| P4-4 | **Exclusive resources in the DB** (built, D27: slices 1, 2 and 4 of its plan; the selection gate and the web part wait for P4-2). `ResourcePool` (in-process) becomes `resource_lease` rows claimed with the job (GPU, local-LLM slot). Coordinates across processes and machines. The GPU is shared with the owner's other sessions (ComfyUI, llama), so the GPU lease also honours an external "GPU busy" signal. | no (one GPU here) | — |
| P4-5 | **Capture checks and CI checks** (replaces the laptop worker and the GPU broker, D28; [plan](P4-5-capture-and-ci-checks.md)). A check catalog in the workflow; container checks whose `/out` files become server evidence (whitehole renders on the CPU in a container); CI checks that dispatch a trusted workflow for the attempt's commit and record its result. | no (the laptop is reached through its CI runner) | "a whitehole step shows capture stills and the laptop's frame-rate result" |
| ~~P4-6~~ | ~~GPU broker~~: dropped (D28), folded into P4-5. | — | — |

Tiers, standing rules, notifications and review-queue backpressure come after P4-6 or move to Phase 5. They are listed under "Later", not planned here.

## Facts this plan relies on

- **Claims:** a worker claims a card in place (`PgCardClaims`, 2-minute lease renewed every 40 s, `ClaimFence` fencing, `ContainerReaper` on takeover). That already covers "a dead worker's card is retried when its lease ends", but nothing records workers themselves.
- **Rate limits:** a `RateLimitException` keeps the card in its column and the poller backs off 30 min. Nothing shows the owner why or until when.
- **`ResourcePool`:** per-process `SemaphoreSlim`s keyed by provider.
- **The worker runs on the host** (D20); `start.ps1 -WorkerOnly` runs it beside `board.ps1 up`.
- **Live updates:** V39 triggers notify the UI; a new table needs its own trigger to show live.

## P4-1 worker registry (first stage to build)

- **V43 `worker`:**
  - columns: `worker_id` (uuid, per process start), `project_id`, `host`, `display_name` (AgentIdentity), `started_at`, `last_seen`, `capabilities` jsonb, `version` (git sha of the build), `current_card_id`, `current_stage`, `state` (`idle|working|stopping`);
  - a heartbeat every 15 s from a background task, the same connection pool;
  - rows older than 1 day with `last_seen` past 2 min are deleted at startup.
- **Takeover:** `PgCardClaims.TryClaimAsync` also accepts a claim whose `claimed_by` worker has `last_seen` older than 45 s (3 missed heartbeats), even before the 2-minute lease ends. So a killed worker's card resumes in under a minute. Fencing is unchanged (the dead worker can't write, its token is gone).
- **API + UI:**
  - `GET /api/projects/{p}/workers`;
  - a **Workers** page: one row per live worker (name, host, state, card link, last seen "12 s ago"), dead ones folded;
  - the TopBar shows "2 workers" (or "No worker running", a warning, when cards are queued and no worker is live).
  - Playwright: axe, keyboard, phone, dark.
- **Proof:** a test that starts two worker processes (stub executor, a slow stub step) on a scratch DB, kills the one holding the card (`Kill(entireProcessTree)`), and asserts the other finishes the card and the history shows one takeover. Plus a live check with the real Docker executor on a scratch project: kill mid-step, the second worker resumes, and the orphan container is reaped.

## P4-3 quota out (second)

- **V44 `harness_quota`:** `(provider, account_key)`, `state` (`ok|out`), `out_since`, `resets_at` (nullable), `last_message`.
  - Set by the executors' rate-limit path. Parse a reset time from Claude's `rate_limit_event` (`resetsAt`) or the CLI text, when present.
  - Cleared on the next successful run of that provider.
- **Selection:** cards whose role resolves to an `out` provider are not picked while `resets_at` is in the future (or for 30 min when unknown).
- **Card:**
  - The card shows "Waiting: Claude quota out, resets 14:00" in the queued lane.
  - Decisions: **Keep waiting**, or **Use <fallback>**, offered when the role has a `fallbacks` entry on another provider.
  - Choosing it writes a one-run substitution: the card runs the fallback once, and history says so.
- **Policy:** per role `onQuotaOut: wait|ask|substitute` (default `wait`). `ask` puts the card in "Waiting on you". `substitute` uses the fallback without asking but announces it in the history and the inbox digest.
- **Proof:** a stub executor that throws `RateLimitException` with a reset time → the card shows the Wait state; Use fallback → it runs on the stub fallback; a Playwright spec covers both.

## Review amendments (Fable plan review 2026-12-12, "sound with changes"; binding)

**P4-1**

- **W1. One liveness signal only.** Heartbeats never authorise a takeover. That would break the fencing invariant: an unfenced step store, git and the shared worktree, and the reaper killing a live run. Faster takeover comes only from a shorter lease (`Worker:LeaseSeconds`, renew every lease/3, margin 15 s). The registry is display-only.
- **W2.** The heartbeat is the same statement or transaction as the lease renewal, and feeds the same self-fence clock.
- **W3. DB clock only.** Write `last_seen = now()` server-side; the API returns `secondsSinceSeen` computed in SQL. A suspended Linux worker: either a wall-clock jump check in `ClaimLease`, or `SystemSleepInhibitor` is required on workers. State which.
- **W4. Schema.**
  - Add `board_card.claimed_worker_id uuid`, set in `TryClaimAsync`. `claimed_by` is a display name, not a key.
  - `worker` has no `current_card_id` and no `current_stage` (derive them by join). `state` is `running|stopping|stopped`; "lost" is derived from `last_seen`.
- **W5. Reaping on other hosts:** at startup and at each takeover, a worker reaps the containers on ITS host whose card's `claimed_worker_id` is not a live worker on this host. Stale rows are swept by the API on a timer.
- **W6. P4-1 splits in two.**
  - 1a: registry + Workers screen + the kill proof on today's lease. Run the kill test against mainline first; the exit row may already hold. The test uses two workers on one host and asserts on the shared worktree and the container.
  - **Slice 0 result (2026-12-12, `spikes/p4-1a/results.md`):** the exit row already holds on one host. Kill and suspend both resume in about 120 s (the lease). Two gaps: stub-mode workers have no container reaper, and a dead `agent_run` leaves no row, so the registry must take lost runs from the card's claimed worker id, not `agent_run`.
  - 1b: lease length (owner decision).

**P4-3**

- **Q1. Reset times.** `AgentOutputParser` returns `(status, resetsAt, rateLimitType)` from `rate_limit_event`, passed through the three Claude throw sites.
  - Store `rateLimitType`: a weekly limit shows a date.
  - The stderr path and Codex give null, shown as "reset time unknown, retrying at HH:MM".
  - Capture one real rejected event before relying on the shape.
  - A gateway 429 is never quota.
- **Q2. Replace the 30-minute whole-worker sleep.** Quota gates selection per provider. The worker waits on `WaitAsync(min(resets_at − now, safety poll))`. A decision write wakes it. Selection accounts for candidates and slots, or skips those states.
- **Q3. `onQuotaOut` owns RATE_LIMIT.**
  - Remove RATE_LIMIT from the default `fallbackOn`. `wait`/`ask` never auto-fall-back; `substitute` is the only automatic path and writes a history event.
  - The validator refuses `fallbackOn: [RATE_LIMIT]` together with `onQuotaOut`. Say what slots do.
  - "Use <fallback>" on Steps cards needs new wiring in `StepLoopRunner`.
  - A one-run substitution feeds the rerun hash and `step_result.provider`.
- **Q4. Accounts.** Claude = `claude:subscription|apiKey`. Codex = hash of `auth.json` `account_id`. Qwen = no quota. apiKey mode = short in-process backoff, no Wait card. The quota state lives in the DB. It clears when `resets_at` passes (SQL), then one probe run. An unknown reset is probed after 30 min, doubling. A "Try now" decision.

**Live UI**

- **L1. Workers page.**
  - Notify only on insert, delete or a `state` change.
  - An API timer marks lost workers, and that update fires the notify.
  - A new `{project} 0 W` payload with a `workers` flag in `change`, handled in `live.ts`; tests updated.
  - "Last seen" uses `useMinuteClock`.
- **L2. Wait card.**
  - On a quota change, notify `L` for the queued cards of that provider.
  - A server-computed `card.wait {reason, provider, resetsAt, rateLimitType, canSubstitute}`, checked by `laneOf` before the gateType.
  - Its own decision endpoint and row (`card_quota_decision`), consumed by the worker under the claim.
  - `rankForOwner`/`askFor` and the Agents pane show "waiting for quota".

**Scope**

- **S1.** P4-4 also enforces the Roadmap §4 Claude concurrent-run cap (default 2) and Codex runs serialised per login, across processes.
- **S2.** Drop the "inbox digest" from `substitute` (Later).
- **S3.** P4-5's laptop needs a worker-to-API protocol (today workers talk to Postgres directly). That needs its own plan.
- **S4.** Migration numbers are assigned at merge time.

## Owner decisions (please answer in the morning)

1. **Order:** P4-1a → P4-3 → P4-1b (dropped, D27) → P4-2 → P4-4 → laptop stages (recommended), or quota first?
2. **Lease length** (P4-1b). **Decided 2026-12-13 (D27): keep 2 minutes; P4-1b is dropped.** The options as asked:
   - 60 s lease (recommended): a dead worker's card resumes within about 60 s; a run survives a 45 s DB outage.
   - Keep 2 min: about 2 min to resume; a run survives about 105 s of DB outage.
   - `board.ps1 up` restarts are the usual outage.
3. **Substitution default:** `wait` (recommended, as the Roadmap says), or `ask`? Also: OK to remove RATE_LIMIT from the default `fallbackOn` (no shipped workflow uses fallbacks)?
4. **The laptop:** which machine, OS, GPU; on the same LAN? Needed for P4-5/P4-6 only; those also need a worker-to-API plan.

## Later (not planned here)

Tiers + standing rules, notifications (phone push for decisions, blocks, substitutions, idle GPU), review-queue backpressure, a metrics screen. Several of these overlap Phase 5.

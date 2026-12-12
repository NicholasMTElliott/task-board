# P4-3: quota out, the Wait card and the substitution policy

Status: built (slices 1 to 5), 2026-12-12; see "Built: deviations" at the end. Stage 3 of [P4-worker-pool.md](P4-worker-pool.md), written to its Review amendments Q1 to Q4 and L2 (binding) and to the owner's Phase 4 exit row "a quota out → Wait card". Style follows [P4-1a-worker-registry.md](P4-1a-worker-registry.md). Lease length (1b), capabilities (P4-2), exclusive resources and the Claude concurrency cap (P4-4, S1) and the laptop are not in this stage.

## Decisions assumed (owner: flip any of these)

| # | Assumed | If flipped |
|---|---|---|
| A1 | `onQuotaOut` default is `wait`. | `ask` as default: every quota-out card with a fallback lands in "Needs you". Change the default constant and one Playwright expectation. |
| A2 | `RATE_LIMIT` leaves the default `fallbackOn`. No shipped workflow declares fallbacks, so nothing changes today. | Keep it in the default: `wait` and `ask` would have no meaning for roles with fallbacks (the chain would fire first). Not recommended. |
| A3 | Stage order P4-1a → P4-3 → P4-1b. The two stages share no code. P4-3 does not need the registry. | P4-3 first is safe; only the migration numbers swap (S4). |
| A4 | A `wait` card is shown in the "Queued" lane with a reason. Only `ask` puts a card in "Needs you". | `wait` into "Needs you" too: one line in `laneOf`; but a card the owner cannot act on would then fill the inbox. |
| A5 | The probe after a reset is a real queued card, not a synthetic call. | A synthetic probe needs a new tiny executor path and spends quota; rejected for now. |
| A6 | Quota is per account, across projects (one Claude login serves every project in the database). | Per project would double-count the same login. |

## Bottom line

- **Today:** a rate-limited run throws `RateLimitException`; the card stays in its column; the poller sleeps 30 min to 2 h, whole worker, every provider (`ComputeAgentRateLimitDelay`). The owner sees one replace-keyed notice event. Nothing records which login is out, for how long, or lets another provider's cards run meanwhile.
- **After:** the provider and the account are recorded in the database with the reset time when the CLI gives one. Selection holds only the cards that need that provider; other cards keep running. The held card says why and until when. Per role, `onQuotaOut` says whether to wait, ask the owner, or substitute. A substitution is a one-run decision, written to the history.
- **Rules kept from P4-1a:** quota is display and selection input only. It never writes a claim, never changes a lease, never authorises a takeover and is never read by `ClaimFence`. The only writes to a card by this stage are the owner's decision rows.

## Facts this plan relies on

- **Parser:** `AgentOutputParser.HasRejectedRateLimitEvent(stdout)` returns true for the first `rate_limit_event` whose `rate_limit_info.status` is not `allowed`. It returns a bool only: `resetsAt` and `rateLimitType` are thrown away. `CliRateLimitDetector.IsClaudeRateLimitedStdout` wraps it. It is consulted only on a non-zero exit (and stderr patterns on exit 0 with empty output), so an `allowed_warning`-style event on a successful run never reaches it.
- **Throw sites:** three in `DockerClaudeAgentExecutor` (stderr on non-zero exit, stdout event on non-zero exit, stderr on empty exit 0), three in `DockerClaudeQwenAgentExecutor`, two in `DockerCodexAgentExecutor` (stderr), and one synthesised in `AgentRunner` when every slot failed on rate limit. None passes `resetAt`. `RateLimitException.ResetAt` exists and is unused; its doc says "null for Claude CLI".
- **Fixtures:** the only `rate_limit_event` text in the repo is hand-written in tests (`CliRateLimitDetectorTests`, `DockerClaudeAgentExecutorContractTests`). `Fixtures/Cli/{claude,codex}` hold no rejected event. The shape `{"status":"rejected","resetsAt":<unix seconds>,"rateLimitType":"five_hour","overageStatus":…}` is therefore unverified (see Risks).
- **Gateway:** a gateway-made 429 has error type `aiboard_gateway`. `ModelGatewayErrors.Detect*` runs before the rate-limit checks and turns 401/429/502/503 of that type into `ModelGatewayUnavailableException` (an `AgentEnvironmentUnavailableException`, never a `RateLimitException`). An upstream Anthropic 429 is forwarded as is and reaches the CLI as a normal rate limit. So a gateway 429 is never quota, by construction, and this stage must keep it that way (a test pins it).
- **Handling today:** `AgentRunner` catches `RateLimitException`, counts it, posts the replace-keyed `rate_limit_notice` event, completes the run as `ERROR/RATE_LIMIT` and rethrows; the claim guard releases the claim; `PollingRunner` sleeps `ComputeAgentRateLimitDelay`. `StepLoopRunner` requeues the attempt and rethrows. `CandidateExecutor` retries per candidate (`RetryOn`), then returns an ERROR result with a rate-limit flag, and `AgentRunner` throws a fresh `RateLimitException` only when every slot failed that way, losing the provider.
- **Fallbacks:** `RoleInvoker.DefaultFallbackOn` = RATE_LIMIT, AGENT_ERROR, INFRASTRUCTURE, TIMEOUT. It runs at the gate, optional-step, simple-step and evaluator sites only. `StepLoopRunner` takes `state.Steps[0]`'s role and calls the executor directly: no role fallback there. `WorkflowConfig.GetRequiredProviders` includes fallback providers, so it cannot be used to decide "does this card need Claude".
- **Harness auth:** `Harness:Auth=apiKey` with any Docker provider other than `docker-claude-qwen`/`stub` is refused at worker startup (P3-2). So Claude is subscription-only today, and the gateway holds exactly one real token (`claude.env`).
- **UI:** `laneOf(card, columns)` reads `card.working` then `gateType`; `rankForOwner` sorts by `urgency`; `askFor` maps columns to ask text; `InboxPane` lists working and queued cards under Agents. The live stream carries `change {list, detail}` and, after P4-1a, `workers`.

## Design

### 1. The parser (Q1)

- **`RateLimitSignal`** (new record, `Clients/`): `Provider` (`claude|codex`), `AccountKey`, `ResetsAt` (nullable `DateTimeOffset`), `LimitType` (nullable string, ≤ 32 chars, `[a-z0-9_]` only, else null), `Source` (`event|stderr|stdout-text`).
- **`AgentOutputParser.ParseRateLimit(stdout) → (resetsAt, limitType)?`** replaces the bool: same line walk and same "status ≠ allowed" rule, but returns the fields. `HasRejectedRateLimitEvent` stays as a thin wrapper so existing tests keep passing.
  - `resetsAt`: a JSON number. Below 1e11 = unix seconds, else milliseconds. Accepted only if it lies between now − 5 min and now + 8 days; anything else (past, absurd, string, missing) = null. A weekly limit therefore keeps its date, a bad value cannot park a provider for a year.
  - `rateLimitType`: string, validated as above.
  - The first rejected event wins; a later one with a reset time fills only a null reset.
- **`RateLimitException`** gains `Signal` (nullable). `ResetAt` becomes `Signal?.ResetsAt` (kept for the existing property). The three Claude throw sites pass the parsed signal, with `Provider=claude`, `AccountKey=claude:subscription`. The stderr and empty-output sites pass a signal with null reset. Codex passes `Provider=codex`, null reset (no event shape exists for Codex). Qwen passes no signal: a local model has no quota; its throw keeps today's short backoff.
- **Slots and candidates keep the signal.** `CandidateExecutor`'s per-candidate result carries the `RateLimitSignal` next to `RateLimited`; the `AgentRunner` throw at the end of a failed slot chain carries the earliest-known signal per provider (a list, not one).
- **No quota from non-quota signals.** A gateway-type error, `INFRASTRUCTURE`, `TIMEOUT` and Docker exit codes never produce a signal.

### 2. Accounts (Q4)

- `QuotaAccount.For(provider)`:
  - Claude: constant `claude:subscription`. There is one login behind the gateway and subscription is the only allowed auth (see Facts).
  - Codex: `codex:default`, or the optional config label `Quota:CodexAccount` (H6: no step reads a real `auth.json`). Claude likewise takes the optional label `Quota:ClaudeAccount`.
  - Qwen, stub: no account, no quota.
- The key is hashed before it reaches the database (`SHA-256("{provider}:{id}")`, hex). The API shows the provider name only.
- **apiKey mode:** unsupported for Claude today (startup refuses it), so there is nothing to build. The design leaves a seam: `QuotaAccount` returns `claude:apikey` when `Harness:Auth=apiKey` is ever allowed for Claude, and a signal for that account is not stored; the run backs off in process (60 s doubling to 5 min, the existing `ComputeErrorDelay` shape) and no Wait card is shown, since an API key has no window to wait for. A unit test pins the branch so the day the refusal is lifted, this is already decided.

### 3. Quota state in the database (Q4, L2)

One migration, number assigned at merge (S4).

```
harness_quota(
  provider        text not null,
  account_key     text not null,                  -- hashed, see 2
  state           text not null check (state in ('ok','out')),
  out_since_utc   timestamptz null,               -- episode id; set when state becomes 'out'
  resets_at_utc   timestamptz null,               -- from the CLI, null = unknown
  limit_type      text null,
  next_probe_utc  timestamptz null,               -- when one probe run may go
  probe_until_utc timestamptz null,               -- probe slot lease
  probe_count     int not null default 0,
  last_message    text null,                      -- redacted, <= 300 chars
  updated_at_utc  timestamptz not null default now(),
  primary key (provider, account_key)
)
card_quota_decision(
  decision_id     bigserial primary key,
  project_id      text not null references board_project on delete cascade,
  card_id         bigint not null references board_card on delete cascade,
  provider        text not null,                  -- the provider that was out
  episode_utc     timestamptz not null,           -- harness_quota.out_since_utc at decision time
  choice          text not null check (choice in ('wait','substitute')),
  decided_by      text not null,
  decided_at_utc  timestamptz not null default now(),
  consumed_at_utc timestamptz null,
  consumed_run_id text null
)
```

- Not project-scoped (A6): one account, one row. A project delete does not touch it. The decision table is project-scoped and cascades with the card.
- **Marking out** (`IHarnessQuotaStore.MarkOutAsync(signal)`), one upsert: sets `state='out'`; keeps `out_since_utc` if already out (same episode), else `now()`; `resets_at_utc` = signal's if given, else keeps an existing known value; `next_probe_utc` = `resets_at_utc` if known, else `now() + 30 min × 2^probe_count` capped at 4 h; `probe_count` +1 only when the mark came from a probe run.
- **Clearing** (`ClearAsync`): `state='ok'`, `out_since_utc`, `probe_*` null. Called only after a probe or any later run of that account succeeded, i.e. the executor returned a parsed result. In-process the decorator remembers "this account was out when I started" so a healthy run writes nothing.
- **"Out" is computed in SQL** at read time: out = `state='out' AND (next_probe_utc IS NULL OR next_probe_utc > now())`. Past `next_probe_utc` the account is **probe-open**: cards may be selected, but only one run at a time passes (below). So a dead worker or a never-run card cannot leave an account out forever. No sweeper is needed.
- **Probe slot** (`TryTakeProbeAsync(provider, account)`): `UPDATE … SET probe_until_utc = now() + 10 min WHERE state='out' AND next_probe_utc <= now() AND (probe_until_utc IS NULL OR probe_until_utc < now()) RETURNING 1`. Taken at selection, before the claim; released (`probe_until_utc = NULL`) if the claim is lost or the run ends without a verdict. An expired `probe_until_utc` frees itself.
- **Executor decorator** `QuotaTrackingExecutor : IAgentExecutor` wraps the Claude and Codex executors in `AgentExecutorMap`. It is the single place that sees every call (agent steps, gates, optional steps, evaluators, merge resolver, step loop, candidates): on `RateLimitException` with a signal → `MarkOutAsync`, rethrow; on a returned result → `ClearAsync` if flagged. It does not alter the exception or the result, and it holds no claim state (it never reads `ClaimFence`).
- **Triggers:** `harness_quota` UPDATE/INSERT `WHEN (state, out_since_utc, resets_at_utc, next_probe_utc) IS DISTINCT` → `pg_notify('aiboard_board', project_id)` and `pg_notify('aiboard_ui', project_id || ' 0 Q')` for every project (the table has no project). `card_quota_decision` INSERT → `aiboard_board` for the project and the existing `{project} {card} L`. `LiveHub` adds kind `Q`: sets a `quota` flag, sent as `change.quota: true` in the same coalescing window (an old API ignores the payload, as for `W`).

### 4. Selection gating (Q2)

- **Primary providers of a state** (`WorkflowConfig.GetPrimaryProviders(state)`, new): the role provider of every main step, the gate check, and every optional step, plus every candidate or slot provider of a step. Fallback providers are excluded. Role with no provider = `claude-cli` (existing default). Names fold to a quota family: `claude-cli`/`docker-claude-cli` → claude, `docker-codex` → codex; others have none.
- **`IQuotaGate`** (worker singleton, reads `harness_quota` once per poll cycle into a snapshot): `IsHeld(state, policyLookup) → HoldReason?`. A state is held when some family it needs is out (or probe-open and the probe slot is taken elsewhere) and the role using it has policy `wait`, or `ask` without a usable decision. A `substitute` role is never held while a usable fallback exists.
- **Slots and candidates (decision):** a state with slots or candidates is held when every family in a step's chain is out, and runs otherwise (the slot chain already advances on rate limit, and the decorator still records the outage). `onQuotaOut: substitute` is refused by the validator on roles used by such steps: slots are their own substitution mechanism. `RATE_LIMIT` in `RetryOn` and slot chains behave as today.
- **Where:** next to the `_deferred` filter in `PollingRunner`/`CardSelector.SelectAll`. A held card is skipped without a claim and without a log line per cycle (one line when a hold begins and when it ends). A probe-open card takes the probe slot at selection.
- **Idle wait (replaces the whole-worker sleep).** `PollingRunner` catches `RateLimitException` as today only for exceptions with **no signal** (Qwen, unrecognised). For an exception with a signal the decorator has already written the row, so the loop does not sleep: it re-selects at once and `IsHeld` skips the card. The idle wait becomes `WaitAsync(min(IdleWait(cards), time to the earliest next_probe_utc of an account that holds a queued card, SafetyPollInterval))`. A `harness_quota` change or a decision insert wakes it through the existing `aiboard_board` channel. Other providers' cards run during the outage.
- **After the mark:** `AgentRunner`'s catch keeps its run bookkeeping (count, run completion `RATE_LIMIT`). The replace-keyed `rate_limit_notice` event is kept but its text names the provider and the reset time instead of "runs again when the limit resets".

### 5. `onQuotaOut` and the validator (Q3)

- **`WorkflowRole.OnQuotaOut`** (`onQuotaOut`): `wait` (default) | `ask` | `substitute`.
- **`RoleInvoker`:**
  - `DefaultFallbackOn` loses RATE_LIMIT. `EffectiveFallbackOn(role)` adds it back only when `onQuotaOut = substitute`, or for a run that carries a one-run substitution decision. Automatic fallback on rate limit therefore exists only under `substitute` or the owner's explicit choice.
  - Before attempt 0, `BuildAttempts` starts at the first fallback whose family is not out when the role is `substitute` and the primary family is out, or when the run carries a decision. A mid-run rate limit under `substitute` falls through the chain as today (the exception is already recorded by the decorator).
  - Every substitution writes one `run` event (`outcome: substituted`, `data {role, from, to, reason: policy|owner}`) and `step_result.provider/model` already record the actual executor (`ExecuteWithSessionAndRoleFallbackAsync` returns it).
- **Effective role at one seam.** A substituted run swaps the role (`QuotaSubstitution.Apply(role, decision) → WorkflowRole` with the fallback's provider, model and merged params) at the points where `AgentRunner` and `StepLoopRunner` look up `workflowConfig.Roles[...]` (`AgentRunner` main-step, gate, optional-step and merge lookups; `StepLoopRunner` line 57). Everything downstream sees the fallback as the role: the rerun hash (`RerunCacheGate` hashes step config and provider/model), the executor choice, `step_result.provider/model`. A result produced on the substitute is therefore a cache hit only for another substituted run with the same inputs; a later normal run misses and re-runs on the primary (correct: the config differs).
- **`WorkflowConfigValidator.ValidateRoleFallback`** adds:
  - `onQuotaOut` not one of the three values → error;
  - `ask` or `substitute` with no fallback on a different family than the primary → error ("nothing to substitute");
  - `fallbackOn` containing `RATE_LIMIT` → error naming `onQuotaOut: substitute` (the old meaning now has one spelling; no shipped workflow is affected);
  - `substitute` on a role used by a step with slots/candidates, or as the evaluator → error;
  - `onQuotaOut` on a role whose provider has no quota (stub, qwen) → warning in `Audit`.
- **`StepLoopRunner` wiring (new).** It resolves the effective role once per pickup: policy `substitute` and primary out → the fallback; an unconsumed `substitute` decision for this episode → the fallback, and consumes the decision (under the claim, below). Mid-attempt rate limit still requeues the attempt and rethrows; the next pickup substitutes if the policy or a decision says so. The attempt's history event (`step_loop`) names the provider that ran.

### 6. The Wait card and its decision (L2)

- **`card.wait`**, server-computed in the card list and card detail (the API cannot read `claim_*` rules from here and does not need to): present only when the card is not working, sits in an `agent_run`/`step_loop` column, and `IQuotaGate`'s same rule says held. Shape:
  `{ reason: "quota", provider, resetsAt|null, limitType|null, nextTryAt, policy: "wait"|"ask", needsOwner, canSubstitute, substituteProvider|null, decided: "wait"|null, episode }`.
  - The API needs role providers, fallbacks and `onQuotaOut` from the workflow: `WorkflowColumns` is extended to parse `States[].Steps[].Role` and `Roles[].{provider, fallbacks, onQuotaOut}` (it already parses states and transitions). The API computes it with the same pure function the worker uses (`QuotaGate.Evaluate`, in `TaskBoard.Board`, no process state), so the two cannot disagree. A test feeds both the same workflow and quota rows.
  - `nextTryAt` = `resets_at` if known, else `next_probe_utc`. The text distinguishes: "resets 14:00" (known) from "reset time unknown, trying again at 14:30".
  - `decided = "wait"` when a decision for this card and episode says wait.
- **Lane and ranking (web).**
  - `laneOf`: after `card.working`, before gateType: `card.wait?.needsOwner && !decided` → `you`; any other `card.wait` → `queued`, with tag text "Waiting for Claude quota · resets 14:00" (`waitTag(card)` in `board.ts`).
  - `rankForOwner` urgency: the ask sits in the approvals tier (same as Step Review); ties by the existing priority and `waitingSince` order.
  - `askFor`: "Claude quota is out until 14:00. Wait, or run this step on Codex?" (no ask text when `needsOwner` is false).
  - `InboxPane` Agents list: a queued card with `wait` reads "{stage} · waiting for quota" instead of "{stage} queued".
  - Decision UI: a small `QuotaDecision` component rendered by `Ticket` for a card with `wait` (full card, Focus, split): primary "Wait" and, when `canSubstitute`, "Use Codex for this run"; plus "Try now" (secondary, always when the reset is unknown or past). It goes through the existing send lock, `decided()` epoch/settle flow and receipt, so a second tab or a stale page behaves like the other decisions. For `wait` policy the same component is shown on the card page but the card is not in "Needs you".
- **`POST /api/projects/{p}/cards/{id}/quota-decision`** `{choice: "wait"|"substitute"|"try_now", episode}`:
  - one transaction: project-scoped `SELECT … FROM board_card FOR UPDATE` (card row first, the lock order of every decision path), then:
    - `CardWorkingException` → 409 `WorkingMessage` if the working rule holds;
    - episode differs from the account's current `out_since_utc`, or the quota is no longer out → 409 "The quota state changed. The card was re-read." (the UI re-reads everything, as for `CardMovedException`);
    - `wait`/`substitute`: insert `card_quota_decision` (`substitute` only when `canSubstitute`, else 400);
    - `try_now`: `UPDATE harness_quota SET next_probe_utc = now()` for the card's out account (account-wide, says so on the button: "Try now (any waiting Claude card may go)").
  - 404 foreign card or card with no `wait`; 400 unknown choice. No move, no claim write, no comment edit. A human-visible comment is added by the existing path (`board_comment`: "Chose to use Codex for this run because Claude quota is out until 14:00.").
- **Consumption (worker, under the claim).** At run start (`AgentRunner` after `CardClaimGuard` has the claim; `StepLoopRunner` at pickup): `UPDATE card_quota_decision SET consumed_at_utc = now(), consumed_run_id = $run WHERE decision_id = $d AND consumed_at_utc IS NULL AND EXISTS (SELECT 1 FROM board_card c WHERE c.card_id = $card AND c.claim_token = $fenceToken AND c.claim_expires_utc > now())`. 0 rows → no substitution this run and no error. A decision whose episode no longer matches (quota cleared first) is ignored: the owner's intent was "while out". One decision, one run; a rate limit on the substitute marks that account out and the card holds again with a fresh ask.
- **Claims untouched.** The endpoint does not claim. The worker's consume statement only reads the claim to fence itself, as other fenced writes do; nothing writes `claim_*` or `claimed_worker_id`.

### 7. Probe-based clearing (Q4)

- Quota clears two ways, both from evidence: the lease on `next_probe_utc` passing opens one probe (4), and a successful executor result clears the row (3). A reset time in the past is not trusted as "ok": it only permits the probe.
- Unknown reset: first probe 30 min after the mark, doubling per failed probe, capped at 4 h. Known reset: probe at `resets_at`; a failed probe falls back to the unknown schedule.
- A probe is the next real queued card of that account (A5). Which card it is follows normal selection order. If no card is queued, nothing probes and the row simply stays probe-open; the UI shows nothing for it (no card, no Wait).
- "Try now" sets `next_probe_utc = now()`. Without a card to take the probe it has no effect, and says so.

## Slices

| # | Slice | Proof |
|---|---|---|
| 1 | `RateLimitSignal`, `ParseRateLimit` with the plausibility rules, `RateLimitException.Signal`, signals at every Claude and Codex throw site, slot results carrying signals, `QuotaAccount` (Codex field check on a copy of a real file, nothing printed), opportunistic capture (below) | Parser table test: rejected with reset (seconds and milliseconds), without reset, `allowed`, `allowed_warning` on exit 0 (not consulted), string/absurd/past/far-future reset, type with control characters, malformed lines, event after prose; executor contract tests per throw site assert provider, account and reset; gateway 429 (`aiboard_gateway`) stays `ModelGatewayUnavailableException` with no signal; Qwen has none; existing `CliRateLimitDetectorTests` pass |
| 2 | Migration, `IHarnessQuotaStore`, `QuotaTrackingExecutor`, probe slot, `GetPrimaryProviders`, `IQuotaGate`, selection hold, idle wait and wake, no whole-worker sleep for signalled exceptions, notice text | DB tests (scratch DB): mark/keep episode/clear, out computed from `next_probe_utc`, one probe winner among racing takers, expired probe lease frees; polling test with stub executors: a Claude card throws, a Codex card runs in the same cycle, the Claude card is skipped until `next_probe_utc`, then exactly one probe runs and a success clears; slot/candidate state holds only when every family is out; trigger notifies the worker channel |
| 3 | `onQuotaOut`, `RoleInvoker` and validator changes, `card_quota_decision` store, effective-role seam in `AgentRunner` and `StepLoopRunner`, consumption, `substituted` run events | Validator table (each rule, incl. `fallbackOn: [RATE_LIMIT]`); `RoleInvokerTests`: `wait` and `ask` never fall back on RATE_LIMIT, `substitute` does (pre-run and mid-run), other failure classes unchanged; rerun-hash test: substituted run hashes the fallback config and records its provider; step loop test: decision consumed once, attempt runs on the fallback, a second pickup does not substitute; consume statement refused after a stale claim token (fencing) |
| 4 | `WorkflowColumns` role parsing, `QuotaGate.Evaluate` shared, `card.wait` in list and detail, decision endpoint, `LiveHub` `Q` kind and `change.quota`, `live.ts`, `laneOf`/`rankForOwner`/`askFor`/Agents pane, `QuotaDecision` component | API tests: scoping, `wait` shape for each policy, 409s (working, stale episode, quota cleared), 400/404, decision write does not touch `claim_*`; worker/API parity test; `BoardUiNotifyTests` and `LiveStreamTests` extended for `Q`; Playwright `quota.spec.ts`: wait card text and lane, ask in "Needs you", Wait/Use/Try now, stale page 409, live appearance and disappearance, Agents pane text, axe light and dark, keyboard, phone 412 and 390 (bar, targets), screenshots |
| 5 | End-to-end stub proof, docs, memory bank, Roadmap row | A script-free test on a scratch DB: a stub Claude executor throws with a reset 90 s ahead; the card shows Wait; a second card on a stub Codex role completes; `ask` card → Use fallback → runs on the stub fallback, history says so; reset passes, probe succeeds, row clears. `docs/WebBoard.md` section, `docs/DockerSandbox.md` pointer, memory bank (`systemPatterns` quota, `techContext` chain), README entry kept |

Slices 1 and 2 change what the owner sees only in the notice text and in other providers' cards no longer idling. Slice 4 needs 2 and 3.

## Exit table

| Row | Proof |
|---|---|
| A rejected Claude event yields provider, account and, when present, a plausible reset time | slice 1 tests |
| A gateway 429 never marks quota | slice 1 test |
| A quota-out provider holds only its own cards; other providers' cards keep running; the worker no longer sleeps 30 min | slice 2 polling test |
| One probe after the reset, success clears, failure backs off | slice 2 DB and polling tests |
| `wait` and `ask` never auto-fall back; `substitute` is the only automatic path and is announced in the history | slice 3 tests |
| The owner can Wait or Use the alternative for one run; the run records the substitute's provider and hash | slice 3 + 4 tests, slice 5 end-to-end |
| The card says why it waits and until when; the reset-unknown case says so | Playwright `quota.spec.ts` |
| Quota writes no claim and weakens no fence | decision and consume tests; grep-style test that the quota stores write no claim column |
| Phase 4 exit row "a quota out → Wait card" | slice 5 end-to-end (a live card on a real limit is a follow-up) |

## Risks

- **The event shape is unverified.** Only hand-written test lines exist. Do not provoke a real limit to capture one: it burns the owner's window and may lock them out of their own sessions. Instead:
  1. The parser is tolerant by construction: anything unexpected yields a null reset, which degrades to the 30-minute doubling probe. The worst case of a wrong shape is a late retry, not a stuck or wrongly-cleared account.
  2. The plausibility window bounds a wrong unit.
  3. Opportunistic capture (slice 1): the first time any run throws a `RateLimitException` with a signal, the worker stores the one matched `rate_limit_event` line (or the stderr line that matched), redacted and cut to 2 KB, in the `rate_limit_notice` event's `data` and in the log. Only that line, never surrounding output. The first real occurrence then becomes the fixture, added to `Fixtures/Cli/claude/` in a follow-up commit, and the exit row's live card is taken from it.
  4. The gateway already forwards `anthropic-ratelimit-*` response headers and logs one JSON line per request with status. If the event turns out to lack a reset, the same information may be in those headers; that would be a gateway change and a separate plan.
- **Account key for Codex.** `codex:default` is correct for one login per worker; two workers with two logins share a state unless `Quota:CodexAccount` differs per worker.
- **Probe cost.** A probe is a real card on a still-limited account and fails fast; that burns one attempt of one card, not a rate limit of its own. Doubling caps at 4 h.
- **Shared-state race.** Two workers may both see "out" and both run before either marks it. Cost: one extra failed run. Accepted; the probe slot only governs the reopened state.
- **Hold rule drift between worker and API.** One pure function and a parity test. A divergence would show as a card queued in the UI that the worker runs, or the reverse.
- **One-run substitution and review quality.** A step review written by Codex is judged by the owner as usual; the history names the provider. Not a risk to the board, noted for the owner.
- **Migration order with P4-1a.** Both add migrations; numbers are assigned at merge (S4). The two share no table, but both extend the `LiveHub` payload parsing. Whichever merges second rebases `live.ts` and the `change` frame tests.
- **Clock.** All comparisons use the database clock (`now()`), as W3 requires. The worker's 30-minute/doubling arithmetic happens in SQL; the worker only waits.

## Review amendments (Fable plan review 2026-12-12, "sound with changes"; binding, they override the text above)

**Blocker and hold rule**

- **B1. No hot loop.**
  - After ANY `RateLimitException` the poller defers that card in `_deferred` until `min(next_probe_utc, SafetyPollInterval)`, unless the fresh snapshot already holds it. If the mark did not land (store failure), the card is deferred per card (H7); the loop never spins.
  - The primary-provider set (`GetPrimaryProviders`) also includes the evaluator and merge-resolver roles.
  - Test: a signalled throw plus a store failure leaves no second pickup inside the defer window.
- **H7.** A no-signal `RateLimitException` (Qwen, unrecognised) defers that card 5 min, doubling to 30 min. The `catch (RateLimitException)` worker sleep in `PollingRunner` is deleted.
- **H1. `next_probe_utc` is never in the past.** `next_probe_utc = GREATEST(resets_at_utc + 60 s, now() + backoff(probe_count))` when the mark comes from a probe or `resets_at_utc <= now()`. The parser's lower bound is now, not now − 5 min. A non-probe mark while already out never moves `next_probe_utc` unless it brings a later reset. Test: a failed probe with a known reset.
- **H2. Hold table** (policy × quota state):

| Quota state | `wait` | `ask` | `substitute` |
|---|---|---|---|
| out (before `next_probe_utc`) | hold | hold; owner asked when the state can substitute (H3) | run the fallback |
| probe-open, slot free | run the PRIMARY (it is the probe); `needsOwner` false | same | same |
| probe-open, slot taken | hold | hold | run the fallback |

  In probe-open the API shows `wait` only when the slot is taken; with the slot free it shows none (the worker will run it). Worker/API parity is asserted for out and slot-taken; probe-open-slot-free is documented as "may run any moment".
- **H3. Per-state aggregation.** `canSubstitute` is true only when EVERY role of the state on the out family (main steps, gate, and optional steps: optional steps are included) has a fallback on a family that is not out. `needsOwner` only then; otherwise the card is plain `wait`. The decision row stores the state name (M5). The validator warns when one state mixes `ask`/`substitute` roles with same-family roles that cannot substitute.
- **H4. "overloaded" is not quota.** Only a rejected `rate_limit_event` or usage-limit text yields a signal. `overloaded` (`ClaudePatterns` still matches it) yields a `RateLimitException` with no signal: a short per-card defer (H7). Added to the parser table and the "no quota from non-quota signals" tests.
- **H5. Model-specific limits.** `harness_quota.out_model` is stored when `limit_type` is model-scoped (type not `five_hour`/`seven_day`-style account windows). That is more than this stage can finish safely, so this stage does the fallback the review allows: `probe_count` is not reset by a clear that is followed by a mark within 10 minutes, and the model-scoped behaviour is recorded as a Risk. Account-wide hold applies.
- **H6. No real credential files.** No step reads `~/.codex/auth.json` or `~/.claude`. Account labels `Quota:CodexAccount` / `Quota:ClaudeAccount`, defaults `codex:default` / `claude:subscription`. Hash derivation inside `DockerCodexMountBuilder` is skipped.

**Probe, clear, announce**

- **M1. Probe lease.** The decorator extends `probe_until_utc` at call start to now + `TimeoutSeconds` and releases it on the verdict. The poller marks the probe with an AsyncLocal. The slot is taken after the dependency check.
- **M2. Episode-bound clear.** `ClearAsync(account, episode)` with `WHERE out_since_utc = $episode`; the in-process flag is dropped. Clear only on a structured result, not an `is_error` result.
- **M3. Silent substitution.** The `substituted` run event is written for EVERY fallback (`reason: policy|owner|failure`). Usage-limit text patterns are added to the parser in slice 1.
- **M4. Validator change breaks documented config.** The error text gives the fix. `Audit` warns "has fallbacks; a rate limit now waits". `Agent.md` and `memory-bank/systemPatterns.md` (Role-Level Fallback example) are updated in slice 3. `substitute` is allowed on the evaluator (its own fallback loop, `CandidateExecutor.cs:1229`); it stays refused on roles used by slot/candidate steps.
- **M5. Decision row.** `card_quota_decision` adds `state_name` and `column_entered_utc`; both are in the consume `WHERE`. The latest unconsumed row wins; a `wait` after a `substitute` cancels it.
- **M6.** Account labels come from config; tests use a unique label per test (the scratch DB row is shared).
- **M7.** The API emits `wait` only when the column maps to one actionable state, else none. Risks: the API and worker are assumed to read the same workflow file.
- **M8. Live.** A `quota` change triggers `refreshSoon` in `App` and `loadSoon` in a `Ticket` whose card has `wait` or sits in an agent column. A client timer fires at `nextTryAt` + 2 s (like the lease timer).
- **M9. Dates.** A reset not today reads "resets Mon 14 Dec, 09:00" (local time); a Playwright case covers it.

**Low**

- **L1. Try now.** The endpoint's "out" = `state='out'`. A Try-now probe does not raise `probe_count`. It is account-wide from a project-scoped endpoint: fine under D19.
- **L2.** A `wait` card with no fallback shows status text and "Try now" only (no no-op Wait button). On 390 px, "Try now" is in the folded extras.
- **L3.** An `ask` card in an `agent_run` column: `QuotaDecision` replaces the generic note+move form. It counts in `decisionCount` while `needsOwner && !decided`; `NoLongerNeeds` applies only when none remains.
- **L4.** Role swap only (no `BuildAttempts` start index); the swapped role keeps only the later fallbacks. A mid-run fallback under `substitute` stores the primary's input hash with the fallback's output: the history event says so.
- **L5.** The decorator wraps where executor instances are built, keyed by provider family, in stub mode too. A bool `AlreadyRecorded` on the exception replaces the signal list on the slot throw.
- **L6. Exit table.** "One live card when a real limit occurs" is a follow-up, not an exit row. The grep row reads "no write to claim columns". A captured event line is scrubbed before it becomes a committed fixture.
- **Migration.** V44 (V43 is used by P4-1a, PR #144; if #144 changes, rename at merge).

## What this does NOT do

- No quota for Qwen or the stub, no per-card cost or token budgets, no usage dashboard.
- No change to claims, leases, fencing, takeovers or the worker registry. No heartbeat input.
- No Claude concurrency cap and no Codex per-login serialisation (P4-4, S1).
- No synthetic probe call, no polling of any provider's quota API, no deliberate exhaustion of a window.
- No notifications beyond the board itself (phone push, digest: Later, S2).
- No apiKey Claude support (refused at startup today); only the decided seam.
- No cross-host behaviour beyond what the database already gives: workers on another machine need the worker-to-API plan (S3).
- No substitution on slot or candidate steps, and none for the evaluator or the merge resolver. Policy `substitute` and the owner's one-run decision cover the main steps, gate and optional steps of the pickup whose primary family is the one that is out.

## Built: deviations from the plan above

- **Account key is stored as the config label**, not hashed: with H6 it is a label such as `claude:subscription`, never a credential.
- **Live:** the `Q` notification becomes `change.quota: true` (a card list refetch), as planned; there is no per-card `L` fan-out (the database cannot map a card to a provider). A decision insert does notify `L` for its card.
- **The chosen alternative stays on screen.** After "Use Codex for this run" the card still shows `card.wait` with `decided: "substitute"` ("Will run on Codex") until a worker picks it up, so the owner can change their mind (**Wait instead**). Not in the plan; without it a wrong click could not be undone.
- **The owner's decision is a `run` history event, not a comment**: a comment would change the rerun hash of every cached step of the card.
- **Triggers:** `harness_quota` also notifies on DELETE.
- **Clear without an episode** (a run that was not the probe) only works while the account is probe-open; with the probe's episode it is exact.
- **Opportunistic capture:** the matched `rate_limit_event` line is stored (redacted, 2 KB) in the `rate_limit_notice` event's `data.rate_limit_event`. The existing unit fixtures already carry a shape that looks observed (a comment cites production cards from 2026-05-10), but nothing in the repo proves what `resetsAt` means for a weekly window; the first captured line settles it.
- **Chains** (slots, candidates) take no probe slot: their candidates call the wrapped executors, which record and clear on their own.
- **Not done:** model-scoped limits (H5): a model-scoped limit holds the account, and `probe_count` is kept for 10 minutes after a clear; the step loop records the substitute in its history event only (attempts have no provider column).
- **Evaluator and merge resolver (code review):** an evaluator holds the card like any role but a plan never swaps it. `CandidateExecutor` falls back on a usage limit only under `onQuotaOut: substitute`, and writes the same `substituted` history event as every other fallback (it used to fall back on any exception silently); `ask` on an evaluator role is a validator error. The merge resolver never holds a card (it is needed only on a conflict; the per-card defer covers it) and any policy but `wait` on it is a validator error.
- **Review fixes:** a run holding its own probe slot sees its family as ProbeFree (a `substitute` role now probes, and a probe never consumes a decision); a probe that fails gives its slot back before the card is judged, so a failed mark cannot cause a hot loop; a failed Try-now probe restores the earlier schedule and the count (`try_now_prev_probe_utc`); a chain with a quota-free candidate is never held; only a non-ERROR result clears an account; the decision is consumed only on the same column visit and supersedes older rows; the plan's history line says "will use", since an early return can follow; the owner's decision event is shown as the owner's (`data.by_owner`).
- **Step-loop plan id:** the step loop has no run id, so its plan uses a generated one for the consume statement.
- **Parity:** the worker and the API each build the quota spec; `lambda/tests/fixtures/quota-parity.workflow.json` with one expected line per state is asserted in both test projects.

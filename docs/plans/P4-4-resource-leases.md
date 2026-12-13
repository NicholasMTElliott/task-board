# P4-4: exclusive resources and concurrency caps in the database

Status: plan, 2026-12-12. Stage 4 of [P4-worker-pool.md](P4-worker-pool.md), written to its Review amendment S1 (the Claude concurrent-run cap, Codex serialised per login, across processes) and S4. Builds on [P4-1a-worker-registry.md](P4-1a-worker-registry.md) (PR #144: `worker`, display only), [P4-3-quota.md](P4-3-quota.md) (PR #145: account keys, `IQuotaGate`, probe slot, `card.wait`, the `Q` live kind) and [P4-2-capabilities.md](P4-2-capabilities.md) (`ISelectionGate`, `IGpuReader`, `W`). Merge order: #144 (V43), #145 (V44), P4-2 (V45), then this (V46). The "Review amendments" section at the end is binding and overrides the text above. Style follows P4-1a. The laptop (P4-5), broker jobs that use the GPU (P4-6) and moving the slot networks (see Design 8) are not in this stage.

**Owner decisions, 2026-12-13 (D27), binding over the text below.** Every cap is configurable under `Resources:*`. Defaults: Claude 2, Codex 1 per login, local model 1, GPU 1. The lease length stays 2 minutes, so P4-1b is dropped and the TTL is the claim lease (2 minutes) plus 30 s. The A-rows below are accepted as written. **Built:** slices 1 to 5 (6 is these docs). Deviations of the build: the GPU usage reader is `IGpuUsageReader` in `Clients/GpuSignal.cs`, separate from P4-2's `IGpuReader` (which reads the card's name and total memory for capabilities): they query different columns of the same tool, and the usage reader must not use `ProcessRunner` (the guard test), so they were not merged; the gate is `ResourceSelectionGate` (`ISelectionGate`, third in the chain) and the wait rule is the pure `ResourceWait.Evaluate`, shared with the API; the API maps a provider to its resource by key and account label alone (`ResourceMapping`), so a legacy `ResourcePool` binding is honoured by leases but not explained on the card; the Workers screen's per-machine rows use `Worker:Host` as the worker's host (the registry now stores it, not the raw machine name); a per-host resource waits on a card only when every host of a worker that can run the card is blocked; an `external` mark carries an optional `detail` (the hold file's first line); a resource wait that times out closes the run row as `INFRASTRUCTURE`, like the other environment exceptions (`RATE_LIMIT` would inflate `is_rate_limited` and look like quota); `vram>=N` holds a card in the gate while the last GPU sample shows less free memory than N GB (unknown memory holds nothing).

## Decisions assumed (owner: flip any of these)

| # | Assumed | If flipped |
|---|---|---|
| A1 | A lease is taken around each executor call (agent step, gate, optional step, evaluator, merge resolver, candidate, step-loop attempt), not around the whole card claim. | Per card: simpler to reason about, but a card holds its Claude slot while it sits in a manual gate wait inside a run, and candidates can't use the cap's spare capacity. |
| A2 | Claude cap default 2 (Roadmap §4), `Resources:Claude:Capacity`. Codex cap 1 per login. Cap 0 is refused at startup. | Another default: one config line. |
| A3 | The cap is global across projects and workers: one login serves every project in the database (as A6 of P4-3). | Per project would double-count the same login. |
| A4 | Each worker writes the capacity it has configured into the `resource` row at startup (last start wins); a worker that changes an existing value logs a warning naming both numbers. | The owner sets caps only through a future screen or a CLI verb, and config becomes a seed (`ON CONFLICT DO NOTHING`). Safer against two machines disagreeing; costs a tool. |
| A5 | The GPU "busy" signal is a read-only `nvidia-smi` sample by the worker on its own host, plus an owner-written hold file `~/.aiboard/gpu-hold`. Both on by default. | Hold file only: no surprise reads, but it relies on the owner remembering to write it. |
| A6 | A run's FIRST lease acquisition waits up to `Resources:WaitSeconds` (default 30 s; H2), holding its card claim. Later acquisitions in the same run wait until the claim is lost or shutdown (H1). A full cap is also checked before the claim, so it normally costs no claim at all. | Wait zero: any race loses the card back to its column. Longer first wait: parks the worker on one card. |
| A7 | The in-process `ResourcePool` is replaced, not kept beside the new lease. The old config is read once as a deprecated alias (Design 7). | Keep both: two meanings of one name. |
| A8 | `NetworkSlots` stays on its file lock now and moves to `resource_lease` in P4-5 (Design 8). | Move now: no gain until a worker runs in a container. |
| A9 | Qwen runs need the `local-llm` resource (as today's config). `gpu` is defined and proven here; broker jobs (P4-6) will take `gpu` and `local-llm` together. | Qwen also takes `gpu`: then `local-llm` and `gpu` always move together and one of them is redundant. |

## Bottom line

- **Today:** `ResourcePool` is a set of `SemaphoreSlim`s inside one process, opt-in, empty by default. It limits nothing across two workers. It is wrapped around the executor in `AgentRunner` and `CandidateExecutor` only; **`StepLoopRunner` calls the executor directly**, so the main flow of `workflow.steps.json` is outside it. The Roadmap's Claude cap (default 2), Codex-per-login serialisation and the GPU exclusivity do not exist yet.
- **This stage:** one `resource_lease` table in Postgres. A lease is a row with an expiry that the holder renews and the database clock judges. One decorator around each executor (the same seam P4-3 uses for quota) takes and releases leases, so every caller is covered with no per-site wrapping.
- **Resources:** `claude:{account}` (cap 2), `codex:{account}` (cap 1), `local-llm` (cap 1, per host), `gpu` (cap 1, per host, with an external busy signal).
- **A full cap is visible:** the card says "Waiting for a free Claude slot (2 of 2 in use)". Selection skips such cards without claiming them, composed with the capability and quota gates.
- **Nothing here touches the card lease.** Leases are separate rows, lock after the card row and never inside it.

## Facts this plan relies on

- **Claims:** `PgCardClaims` claims a card in place, 2-minute lease renewed every 40 s, `ClaimFence` fences card writes, a stale worker's renewal never revives an expired lease. A takeover runs `ContainerReaper` on this host.
- **`ResourcePool`** (`Processing/ResourcePool.cs`): `Pools` (name to `MaxConcurrent`) and `ProviderResources` (provider to names); resources acquired in alphabetical order; released in reverse. Wrapped at `AgentRunner.ExecuteWithSessionAsync`, `CandidateExecutor.ExecuteCandidateWithRetriesAsync` and `RunEvaluatorAsync`. `StartupConfigValidator` rejects bindings on removed providers. The one real use is `local-llm` with `MaxConcurrent: 1` for `docker-claude-qwen` (docs/ClaudeQwenSandbox.md, Agent.md section 10.3).
- **Executor seam:** `AgentExecutorMap.Build` picks the executor type per provider key; the wrapping (P4-3's `QuotaTrackingExecutor`, this stage's decorator) happens in the Program.cs resolver factory, the single place that sees every call.
- **Account keys:** `QuotaAccounts.For(provider)` gives plain labels: `claude:subscription` (or the `Quota:ClaudeAccount` label), `codex:default` (or `Quota:CodexAccount`), none for Qwen and stub. The label is the resource name (no hash; labels come from config, not from credentials), so the Claude cap and the Claude quota row describe the same login. (Amendment M5; where this text or the table below says "hashed", read "the label".)
- **Stub mode:** the stub executor takes no leases (no resources, as listed in Design 4), so stub-mode tests of the cap use a test provider mapped to a resource, not the stub key. Slice 2's proofs say which.
- **Codex login:** the Codex executor stages a per-run copy of `~/.codex` credential files (docs/CodexSandbox.md). Serialising runs per login stops two runs refreshing at once; it does not change whether a refresh made in a staged copy is kept. Not this stage's job.
- **Slot networks (P3-6):** `NetworkSlots` hands out `aiboard-slot-01..16` with `FileShare.None` lock files; its plan says a worker in a container needs a Postgres lock instead.
- **The GPU is shared** with the owner's other sessions (ComfyUI, llama). `llm-proxy` and `llama-server` control it and are off limits to tests and agents; this stage never talks to them or to their stacks.
- **Lock order of every decision path:** the card row first.
- **`worker` (#144)** has `worker_id`, `host`, `project_id`, display fields.

## Design

### 1. Schema (one migration: V46, after P4-2's V45; S4; see amendments M1, M3 for the changes to the tables above)

```
resource(
  name            text primary key,        -- 'claude:<account>', 'codex:<account>', 'local-llm', 'gpu'
  kind            text not null,           -- claude | codex | local-llm | gpu | custom
  scope           text not null check (scope in ('global','host')),
  capacity        int  not null check (capacity between 1 and 64),
  providers       text[] not null,         -- provider keys that need it (docker-claude-qwen, ...)
  external_busy_until_utc timestamptz null,-- set by a worker that saw outside use; see 5
  external_busy_reason    text null,       -- 'hold-file' | 'gpu-utilization' | 'vram'
  updated_by      text null,               -- worker display name of the last writer
  updated_at_utc  timestamptz not null default now()
)
resource_lease(
  lease_id        uuid primary key,
  resource_key    text not null,           -- name, or name || '@' || host for scope 'host'
  resource_name   text not null references resource(name) on delete cascade,
  project_id      text not null references board_project on delete cascade,
  card_id         bigint not null references board_card on delete cascade,
  claim_token     text not null,           -- the card claim that took it (fencing, display)
  worker_id       uuid null,               -- no FK: a swept worker row must not free a slot
  host            text not null,
  acquired_at_utc timestamptz not null default now(),
  expires_at_utc  timestamptz not null
)
index resource_lease (resource_key, expires_at_utc)
```

- A lease **counts** while `expires_at_utc > now()` (database clock only, W3). Nothing has to delete an expired row for the count to be right.
- `claim_token`/`worker_id` are for display and fencing. No `worker` foreign key: deleting a worker row (the sweeper) must never release a slot.
- Not project-scoped for counting (A3); `project_id` is for the card link and cascade.
- Triggers: `resource_lease` INSERT and DELETE (not renewal UPDATE) notify `aiboard_ui` `{project} 0 Q` for every project (P4-3's kind, now "capacity changed": quota or resources) and `aiboard_board {project}` for every project, so an idle worker re-selects when a slot frees. `resource` UPDATE `WHEN` capacity or external-busy fields are distinct, the same two notifies. No notify on renewals.

### 2. The store: acquire, renew, release

`IResourceStore` (`TaskBoard.Board`, `PgResourceStore`):

- **`TryAcquireAsync(names[], card, fenceToken, worker, ttl)`**, one transaction, all or nothing:
  1. `SELECT … FROM resource WHERE name = ANY($1) ORDER BY name FOR UPDATE`. This serialises acquirers per resource and fixes a lock order. It is the only lock taken; renewals update lease rows, not `resource`, so they never wait on it.
  2. For each resource: compute its `resource_key` (host scope appends this worker's host), count live leases, compare to `capacity`.
  3. Require the card's claim: `EXISTS (SELECT 1 FROM board_card WHERE card_id = $c AND claim_token = $t AND claim_expires_utc > now())`, a plain read (no row lock). A stale worker cannot take a slot.
  4. Under the external signal (5): any named resource with `external_busy_until_utc > now()` blocks.
  5. All free: insert one lease row per resource, `expires_at_utc = now() + ttl`, return the ids. Else insert nothing and return the first blocker with `{held, capacity, external}`.
- **`RenewAsync(leaseIds[], ttl)`**: one statement for every lease the process holds: `UPDATE … SET expires_at_utc = now() + ttl WHERE lease_id = ANY($1) AND expires_at_utc > now()`. It returns the ids it renewed; a lease missing from the result is lost. It never revives an expired lease (same rule as the card lease).
- **`ReleaseAsync(leaseIds[])`**: `DELETE … WHERE lease_id = ANY($1)`. Idempotent.
- **`PeekAsync(names[], host)`**: counts, no locks, for selection and the API.
- **TTL = card lease + 30 s grace** (`Worker:LeaseSeconds` after P4-1b). A dead worker's card is retried when its card lease ends, and the takeover reaps its container first; the extra 30 s keeps another worker from taking the slot before that reap in the common case.
- **Lock order:** card row (claim, decisions) → `resource` rows in name order → `resource_lease` rows. `TryAcquireAsync` never locks the card row. No path takes a `resource` lock and then waits for a card row. The statement transactions are short; no lock is held while the executor runs.
- **Cleanup:** `DELETE … WHERE expires_at_utc < now() - interval '1 hour'` at worker startup and by the P4-1a API sweeper's timer. Not needed for correctness.

### 3. The decorator and the keeper

- **`ResourceLeasingExecutor : IAgentExecutor`** wraps each provider's executor in the Program.cs resolver factory, **inside** P4-3's `QuotaTrackingExecutor` (amendment H3: quota outside, lease inside, so a probe keeps its slot while it waits for a lease; a rate limit still marks quota and the lease is released on the way out). It is built per provider key with that provider's resource names from `resource.providers` as loaded at startup (config; Design 7). A provider with no resources (stub, or a role-less default) is not wrapped.
- **Per call:**
  1. Read the fence (`ClaimFence`: card id and token). No fence (direct tooling, tests) = acquire with a null card is refused: the decorator throws `InvalidOperationException` rather than run unleased, like the slot-network executors (fail closed). A test seam allows a fence-less run.
  2. `TryAcquireAsync`. Blocked: wait for the wake (an `aiboard_board` notify, or a 2 s timer), re-try, up to `Resources:WaitSeconds`. Past the limit throw `ResourceBusyException : AgentEnvironmentUnavailableException`: the card stays in its column, the claim is released, `PollingRunner` backs off with `ComputeErrorDelay`, a step-loop attempt is requeued, never an Error transition, never a role fallback. (The same family as `EgressUnavailableException`.)
  3. Start a `ResourceLeaseKeeper` for the lease ids: renew every `lease/3` (40 s today), one statement per tick for all of the process's leases (several candidates share it), a monotonic confirmed-end clock with the same margin rule as `ClaimLease` (15 s, at most a quarter of the lease). No confirmed renewal before the cutoff, or a lease missing from a renewal result: cancel the call through a linked token. The executor's existing cancellation path stops and removes the container.
  4. Run the inner executor. `finally`: stop the keeper, release the leases, with `CancellationToken.None` and a 3 s timeout; a failed release is logged and the lease expires by itself.
- **The wait logs once** when it begins and when it ends, with the resource name and who holds it (project, card number), no per-cycle line.
- **Step checks** (`aiboard-chk-*`, `--network none`) make no model call and take no lease.
- **`AgentRunner` and `CandidateExecutor` stop calling `IResourcePool`**; the interface and `ResourcePool` are deleted in slice 2 (A7). Candidates running in parallel each take their own lease through the decorator, so a three-candidate Claude slot under cap 2 runs two and waits for the third; this is the old pool's behaviour, now correct across workers. `Resources:WaitSeconds` is generous enough for that (a candidate run is minutes).
- **Why per call (A1):** a card that is alive but between calls (reading a section, committing, a manual gate) holds nothing. The cost is that a card can wait for a slot between two steps. The pre-claim check and the order of polling keep this rare, and it is the same trade the old pool made.

### 4. Which caps and which keys

| Resource | Providers | Scope | Default capacity | Key |
|---|---|---|---|---|
| `claude:<hash>` | `docker-claude-cli`, `claude-cli` | global | 2 (`Resources:Claude:Capacity`) | `QuotaAccount.For("claude")` hashed |
| `codex:<hash>` | `docker-codex` | global | 1 (serialised per login; `Resources:Codex:Capacity`, 1 to keep the contract) | `QuotaAccount.For("codex")` hashed |
| `local-llm` | `docker-claude-qwen` | host | 1 | fixed |
| `gpu` | none in this stage (A9); a test provider proves it | host | 1 | fixed |

- Claude and Qwen apply to the **calls the worker makes**, not to containers it started earlier. An apiKey Claude (not allowed today, P3-2) would key as `claude:apikey` and take no lease: there is no seat to protect (matches P4-3's seam).
- `stub`: no resources.
- The account hash is the same function P4-3 uses, so a future per-label split (`Quota:ClaudeAccount`) splits both together.

### 5. The GPU's external "busy" signal

The owner's GPU also serves ComfyUI and llama for other sessions. The board needs to know "someone outside us is using it" without touching those stacks.

- **Chosen: two signals, both read by the worker on its own host, neither touching Docker, llm-proxy, llama-server or any other stack.**
  1. **Hold file** `~/.aiboard/gpu-hold` (`AIBOARD_GPU_HOLD_FILE` overrides). If it exists, the GPU is held. The first line (max 80 chars, controls stripped) is the reason shown. The owner writes it with one line of PowerShell when starting a render or a game. It also works where `nvidia-smi` cannot run (a worker inside a container).
  2. **A read-only `nvidia-smi` sample** by the worker (`IGpuReader`, shared with P4-2's capability probe; `nvidia-smi --query-gpu=utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits`, fixed arguments, no shell, 5 s timeout, one call per sample). Busy when the mean of 3 samples taken 1 s apart is at or above `Gpu:BusyUtilizationPercent` (default 25) **and no live lease holds `gpu@host` or `local-llm@host`** (if one does, the load is probably ours, and the cap already blocks anyone else). A job that declares `vram>=N` (P4-2) is also blocked when `memory.total - memory.used` is below N.
- **Why not "ask llm-proxy" or inspect other containers:** they control the GPU and are off limits; the Docker socket must not be used against other stacks; and a process list does not exist on Windows under WDDM. `nvidia-smi` is a read-only query that sees every consumer, which is why it is the main signal. Why also a file: a model loaded but idle shows as VRAM in use and 0% utilisation, so the sample can miss "reserved but quiet" use that only the owner knows about.
- **When it is read:** only by a worker that has a card or an acquire waiting on a GPU-gated resource (`gpu`, `local-llm`): the pre-claim `ResourceGate` and the retry loop in `TryAcquireAsync`. Never on a timer, never while idle, never during a run. Cached for 5 s per process.
- **Publishing:** when the signal is busy the worker writes `external_busy_until_utc = now() + 30 s` and the reason on the `resource` row for each affected resource (only when the value changes or has under 10 s left), and clears it when the signal goes quiet. `TryAcquireAsync` step 4 honours it for every worker on the host, and the API reads it for the card. The row says "held outside the board", never what the other program is.
- **A run in progress is never interrupted** by a new outside use. The signal gates new leases only. The Workers screen shows it.
- **Fail open on no signal:** `nvidia-smi` absent, non-zero exit or unparsable output is "unknown": a log line once per process, not busy. A GPU box without the tool should use the hold file.
- **Proof without touching the real GPU:** the reader is an interface; tests give canned CSV and fake utilisation, and a temp hold file. The real `nvidia-smi` call is a manual check in the exit table (owner runs it once; read-only).

### 6. Selection: the resource gate

- **`ResourceGate : ISelectionGate`** (P4-2's chain, last in order; capability, then quota, then resource). `Evaluate`: for the state's primary providers (the same family rule as `IQuotaGate`: a state with slots or candidates is held only when every family in a step's chain is saturated), look up each provider's resources and `PeekAsync` once per poll cycle into a snapshot. Any needed resource at capacity, or externally busy, holds the card. One log line when a hold begins and ends.
- **Peek only, side effects last.** The gate takes nothing. The PollingRunner's order stays: gates (peek), then P4-3's probe slot, then the claim. The probe slot is released if the claim is lost, as #145 does; a lease wait that ends in `ResourceBusyException` also releases it.
- **Idle wait:** the existing wait gains `min(…, 30 s)` while any queued card is held on a resource, so an external busy that clears without a notify is noticed; lease inserts and deletes wake it through `aiboard_board`.
- **Composition with quota:** a card whose Claude quota is out is held by quota first (a longer wait is the one worth showing); resource only applies when quota is open or probe-open.

### 7. Config and migration of `ResourcePool`

```
"Resources": {
  "Claude":   { "Capacity": 2 },
  "Codex":    { "Capacity": 1 },
  "LocalLlm": { "Capacity": 1 },
  "Gpu":      { "Capacity": 1, "BusyUtilizationPercent": 25 },
  "WaitSeconds": 600
}
```

- Missing section: the defaults above for Claude and Codex (so the Roadmap cap is on without config), `local-llm` and `gpu` only when a Qwen provider is referenced or declared. Capacity is range checked at startup (`StartupConfigValidator`: 1 to 64, ints only).
- **Legacy `ResourcePool`** (A7): read once. `Pools.{name}.MaxConcurrent` and `ProviderResources.{provider}` become custom resources `{name}` (scope `global` unless the name is `local-llm`, which is `host`), with a deprecation warning that names the key. A `ResourcePool` entry that conflicts with `Resources` is an error. The old removed-provider rule (error 9c) stays. Docs (`docs/ClaudeQwenSandbox.md`, `Agent.md` 10.3) move to `Resources` in slice 6; the owner's one `local-llm` entry keeps working untouched until then.
- **Startup upsert (A4):** a worker writes its resolved resources with `INSERT … ON CONFLICT (name) DO UPDATE SET capacity, providers, kind, scope, updated_by, updated_at_utc`. A changed capacity for an existing row logs one warning naming both values and the previous writer. It does not shrink below the live lease count: the cap applies to new acquisitions.

### 8. The slot networks: later (A8)

- `NetworkSlots` needs a slot **identity** (which of 16 networks), not only a count. `resource_lease` has no slot column on purpose; P4-5 (a worker in a container, no lock directory shared with its neighbours) adds a nullable `slot smallint` and a `slot-net@host` resource with capacity 16, assigning the lowest free slot under the same `resource` row lock. The `INetworkSlots` interface does not change.
- Until then the file lock is correct for every worker on one host, which is the only configuration P4-4 targets. A note in `NetworkSlots.cs` points here. No behaviour change in this stage.

### 9. API and UI

- **`card.wait`** gains `reason: "resource"` (precedence after capability and quota, P4-2 A6): `{resource: "claude", held, capacity, external: false|true, externalReason|null, heldBy: [{cardId, title}] (up to 3, same project only), needsOwner: false, nextTryAt: null}`. Computed by a shared pure function from the `resource` and `resource_lease` rows (project-scoped SQL for the holder list; counts global), cards in agent columns and not working, whose primary providers' resources are full. Titles are plain text; another project's holders are counted, never named.
- **Web:** the `waitTag` text: "Waiting for a free Claude slot (2 of 2 in use)" / "Waiting for the GPU (in use outside the board)". The Ticket `WaitNote` (P4-2) adds the holders as links when in the same project. The Agents pane reads "{stage} · waiting for a Claude slot".
- **Workers screen:** a "Shared resources" list under the workers: name in words ("Claude", "Codex", "Local model", "GPU"), "1 of 2 in use", who holds each (worker name, card link), and "Held outside the board: {reason}" for an external hold. Plain text; names never a link target other than the card.
- **Live:** `Q` (already in `LiveHub` and `live.ts` from #145) now also means "resources changed": the Workers resources list and the card `wait` re-read on it. `BoardUiNotifyTests` and `LiveStreamTests` gain the lease and `resource` triggers; heartbeats and renewals stay silent.

## Slices

| # | Slice | Proof |
|---|---|---|
| 1 | Migration, `IResourceStore`/`PgResourceStore` (acquire, renew, release, peek, cleanup), triggers | Scratch-DB tests: capacity respected under 20 racing acquirers from two store instances; all-or-nothing across two resources (no partial rows when the second is full); an expired lease no longer counts and is never revived by renewal; renewal bumps only live ids; release is idempotent; a stale or missing claim token cannot acquire; host scope keeps two hosts apart and one host together; deleting a `worker` row frees nothing; lock-order test (card-row `FOR UPDATE` held in another transaction does not block acquire; acquire does not block a decision); inserts and deletes notify, renewals do not |
| 2 | `Resources` config and startup upsert, legacy `ResourcePool` alias, `ResourceLeasingExecutor` + keeper + `ResourceBusyException`, wired in `AgentExecutorMap`, `IResourcePool`/`ResourcePool` and their call sites removed, `StartupConfigValidator` rules | Decorator tests with a fake store and clock: lease held for the call and released on success, exception and cancellation; keeper cancels the call when a renewal fails or the cutoff passes; wait then `ResourceBusyException` at the limit, and the three catch sites treat it like the other `AgentEnvironmentUnavailableException`s; no fence refuses. Cross-process proof: two worker-style hosts, cap 2, three concurrent stub calls: two run, the third waits, then runs. **`StepLoopRunnerTests`: a step-loop attempt now takes the Claude lease (it did not before).** Candidate test: three candidates under cap 2. `ResourcePoolTests` replaced by the same scenarios against the decorator (`local-llm` cap 1). Config tests: defaults, bad capacity, legacy alias warning and conflict error, capacity change warning |
| 3 | `ResourceGate`, composition in the P4-2 chain, idle wake and the 30 s re-check, probe-slot release on wait failure | `PollingRunnerTests`: a Claude card is skipped while two leases are live and picked after one is released (woken by the notify); a Codex card runs in the same cycle; a held card is never claimed; quota-out wins over resource when both apply; slot and candidate states hold only when every family is full; the probe slot is released when the claim is refused |
| 4 | `IGpuReader`, hold file, utilisation rule, `external_busy_*` publishing, `gpu` and `local-llm` gating, kill-and-expire proof | Canned CSV and fake-utilisation tests (busy, quiet, mixed samples, our own lease present, `vram>=N`); hold file present, absent, long and control-character first line; unparsable and missing binary are "unknown", not busy; publishing writes only on change and clears on quiet; a run already holding a lease is not cancelled when outside use appears; **kill proof: a holder is killed (`Kill(entireProcessTree)`), its leases expire at TTL, and the next worker acquires; a kill during the wait for a lease leaves no row** |
| 5 | API `wait` resource, shared pure function, resources on the Workers screen, `Q` handling, web tag, note, Agents pane text | API tests: scoping (other projects' holders are counted, not named), `external` shape, no wait when a slot is free, precedence (capability, quota, resource), worker/API parity. Playwright `resources.spec.ts`: wait tag and note on the full card, split and phone Focus; Workers resources list incl. an external hold and a 200-char name; live appearance and clearing through `Q`; axe light and dark; keyboard (skip to a holder card link, the disclosure); phone 412 and 390 (no horizontal scroll, tap targets); `zoomText`; screenshots |
| 6 | Docs, memory bank, Roadmap row, owner migration note | `docs/WebBoard.md` section; `docs/ClaudeQwenSandbox.md` and `Agent.md` 10.3 moved from `ResourcePool` to `Resources`; Roadmap Phase 4 rows ("GPU as an exclusive resource", the Claude cap); memory bank (`systemPatterns` selection gates, working flag vs lease, executor seam; `techContext` migration chain and `Resources` config); README index entry kept |

Slices 1 and 2 are the whole of the caps (S1). Slice 4 can follow later without blocking them.

## Exit table

| Row | Proof |
|---|---|
| No more than N Claude calls run at once across processes (default 2) | slice 2 cross-process test |
| Codex runs one at a time per login | slice 2 test (cap 1) |
| The local-LLM slot works as the old pool did, across processes | slice 2 test; owner config migrates with a warning |
| **The step loop is inside the cap** (it was outside `ResourcePool`) | `StepLoopRunnerTests` |
| A killed holder frees its slot at expiry; a stale worker cannot take or keep one | slice 1 and 4 tests |
| A card waiting for a slot is not claimed, and says so | slice 3 and 5 tests |
| A card never waits on a resource while holding a Claude slot it doesn't need (leases are per call) | slice 2 decorator tests |
| The GPU is exclusive on a host and honours an outside-use signal without touching the other stacks | slice 4 tests; no Docker call, no request to llm-proxy or llama-server anywhere in the signal code (a guard test greps the type's dependencies) |
| The owner's real `nvidia-smi` is read once, read-only, and prints sensible numbers | manual: `pwsh` one-liner from `docs/WebBoard.md`; recorded in the stage report |
| A held-outside GPU shows on the Workers screen and on the waiting card | `resources.spec.ts` |
| The Workers screen and waiting cards pass axe, keyboard, phone and dark | `resources.spec.ts` |
| Renewals and heartbeats stay silent on the live stream | `BoardUiNotifyTests` |

## Risks

- **A resource wait holds a card claim.** Up to `WaitSeconds`, the worker is parked on one card. The pre-claim `ResourceGate` is what stops this normally; the in-run wait is the race fallback. If it proves too sticky, A6's "wait zero" is one setting.
- **Leases tied to a dead worker's container.** The lease TTL is the card lease plus 30 s, and the takeover reap normally removes the container first. A container that outlives both (Docker daemon down on that host) can briefly exceed the cap. The startup sweep from #144 and the next takeover remove it; the cap is a cost limit, not a safety boundary.
- **Per-call leases mean a card can wait between two steps.** Accepted (A1). A heavily shared Claude login makes multi-step cards slower, not stuck.
- **Two workers configured with different capacities (A4).** The last start wins and warns; the Workers screen shows the effective value. A screen or CLI to set it centrally is a follow-up if this bites.
- **`nvidia-smi` cost and false readings.** About 100 to 300 ms per call on Windows, once per 5 s and only when a GPU-gated card is waiting. Threshold and sample count are config. A short spike can delay a lease by one cycle; a loaded-but-idle model is invisible to the sample, which is why the hold file exists.
- **Notify volume.** Two notifies per executor call. Coalesced by `LiveHub` (250 ms), and idle when nothing runs.
- **Removing `IResourcePool`.** Third-party config or tests may name it. The config alias keeps the owner's file working; code references are internal only.
- **The decorator order with quota.** Quota outside, lease inside (H3): a rate limit still marks quota and the lease is released on the way out. A test pins the order.
- **Migration number.** V46 after P4-2's V45 (S4: renumber at merge if the order changes).

## What this stage does NOT do

- **No change to the card claim, its lease, `ClaimFence` or the registry's display-only rule.** A lease never authorises a takeover.
- **No worker-to-API protocol** (S3) and no cross-host container reaping (P4-5).
- **No GPU broker jobs** (P4-6), no `godot.capture`, no laptop. The `gpu` resource is proven with a test provider only.
- **No control over the other GPU users.** No request to llm-proxy or llama-server, no Docker socket call against their stacks, no process listing.
- **No central screen to set capacities** (A4); config only.
- **No per-project fairness** on a shared Claude login: first come, first served within the cap.
- **No change to Codex credential refresh persistence,** only serialisation.
- **The slot networks stay on the file lock** (Design 8).
- **No quota logic.** Quota (P4-3) decides whether a login has seats left in its window; this stage decides how many may run at once.

## Review amendments (Fable plan review 2026-12-12, "sound with changes", no blockers; binding; they override the design above where they differ)

**High**

- **H1. Fan-out above the cap must not livelock.** `CandidateExecutor` aborts the whole run on `AgentEnvironmentUnavailableException`, so a candidate that times out waiting for a lease would kill its siblings and the slot.
  - `Resources:WaitSeconds` applies only to a run's FIRST acquisition. Every later acquisition in the same run (further candidates, step 2 and later, the gate, the evaluator) waits until the claim is lost, the call is cancelled or shutdown is requested. The run tracks "has acquired once" next to the claim fence.
  - `WorkflowConfigValidator.Audit` adds a warning when the same-family candidates (or slot candidates) of one slot exceed that family's configured capacity ("3 Claude candidates, capacity 2: the third waits for a sibling").
  - Exit row: a slow stub with 3 candidates under cap 2, running longer than `WaitSeconds`, completes with all three results and no abort.
- **H2. `ResourceBusyException` must not sleep the worker.** It is caught next to `RateLimitException` in `PollingRunner`: defer that card only (the `_deferred` path), `continue` with no error count and no `ComputeErrorDelay`, not recorded as an `INFRASTRUCTURE` error run, and no worktree deletion. The first-acquisition wait defaults to about 30 s (A6 above), not 600. A step-loop attempt is requeued as for other environment exceptions. Proof: a Codex card runs in the same cycle while a Claude card is resource-held; the held card's run is not counted as an error.
- **H3. A probe must not lose its slot while it waits for a lease.** `QuotaTrackingExecutor` is OUTSIDE and the lease INSIDE (Design 3 fixed). The probe slot lease (P4-3) is sized to executor timeout + `WaitSeconds` + a margin. A test pins the order and that a probe waiting 20 s for a lease still owns its probe slot.

**Medium**

- **M1. No FKs from `resource_lease` to `board_card` or `board_project`.** Expiry and the startup and sweeper cleanup remove rows; `card_id` and `project_id` stay as plain columns. This keeps acquire from ever blocking behind a card `FOR UPDATE` or a cascade delete. The lock claim in Design 2 stands as: acquire takes only `resource` row locks and plain reads. Slice 1's lock-order test covers a held card `FOR UPDATE`, a card delete in flight and a project delete.
- **M2. Which resources a card is gated on.** `ResourceGate` and the API wait look only at the resources of the FIRST executor call the card will make (the first step's role, or the first slot's candidates). Later calls wait in the run (H1). The gate no longer computes "every family saturated" (supersedes the family rule in Design 6; capability and quota keep their own rules).
- **M3. External busy state is per `resource_key`.** `external_busy_until_utc` and `external_busy_reason` leave `resource`. New table `resource_external(resource_key text primary key, until_utc timestamptz not null, reason text not null, updated_by text, updated_at_utc timestamptz not null default now())`; `host` scope means a busy GPU on one machine does not block another. `TryAcquireAsync` step 4 joins on `resource_key`. Trigger as for `resource`. A configurable `Worker:Host` (default `Environment.MachineName`) names the host in keys, so two machines with the same name can be told apart.
- **M4. Only an explicit capacity updates the row.** The startup upsert writes `capacity` with `DO UPDATE` only for values the owner set in `Resources:*`; defaults and legacy-alias values use `ON CONFLICT DO NOTHING`. `Resources:*` joins the P3-5 repo-tracked-config refusal list (the allowlist in `ConfigLayerGuard` / Program.cs permits only `DbBoard:Project`, `DbBoard:ProjectName`, `PollIntervalSeconds`, `GitTimeoutSeconds`, so a tracked `.aiboard/appsettings.json` is already refused; slice 2 adds a test that `Resources:Claude:Capacity` there stops startup).
- **M5. Facts.** Fixed in the "Facts" section: the wrap is in the Program.cs resolver factory; account keys are plain labels from `QuotaAccounts.For`, used as the resource name. Stub mode takes no leases; stub-mode proofs use a test provider mapped to a resource.
- **M6. Notifies.** `aiboard_board` (wake workers) is sent on lease DELETE only; an INSERT does not wake anyone. `Q` (UI) fires on insert and delete as before. `resource_external` changes send both.

**Low**

- Test the false positive right after our own `local-llm` lease ends: utilisation lags, so a sample taken in the first seconds after release must not publish an external hold. The utilisation rule ignores samples for 10 s after this host's last lease on `gpu` or `local-llm` ended.
- Sample `nvidia-smi` in an async refresh (the gate's per-cycle refresh), never inside the synchronous `Evaluate`; the gate reads the cached value.
- `Worker:Host` is configurable (M3).
- **Starvation risk (P4-6):** two waiters that each need two resources can starve behind a stream of single-resource takers (no fairness queue). Accepted here; P4-6 broker jobs take `gpu` and `local-llm` together and must revisit it.
- The exit row for the real `nvidia-smi` read is not automatable and is replaced by the H1, H2 and H3 rows below; the manual read stays as a recorded stage-report check, not an exit row.
- **Migration:** V46, after P4-2's V45. Slices 1 and 2 do not depend on P4-2; slices 3 to 5 depend on P4-2's gate chain (`ISelectionGate`, `IGpuReader`, `W`).

**Exit rows added**

| Row | Proof |
|---|---|
| Three candidates under cap 2 with a slow stub (longer than `WaitSeconds`) all complete; no run abort | slice 2 test (H1) |
| A resource-held Claude card does not sleep or error the worker; a Codex card runs in the same cycle | `PollingRunnerTests` (H2) |
| A probe waiting for a lease keeps its probe slot | slice 2/3 test (H3) |
| `resource_lease` acquire never blocks behind a card or project lock | slice 1 lock-order test (M1) |
| A host's GPU hold does not block another host's `gpu` | slice 4 test (M3) |
| `Resources:*` in repo-tracked config stops startup | slice 2 test (M4) |

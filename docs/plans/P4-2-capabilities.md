# P4-2: capability matching

Status: plan, 2026-12-12. Stage 2 of [P4-worker-pool.md](P4-worker-pool.md). Builds on [P4-1a-worker-registry.md](P4-1a-worker-registry.md) (PR #144: the `worker` table, `claimed_worker_id`, registry is display only) and [P4-3-quota.md](P4-3-quota.md) (PR #145: `IQuotaGate`, `GetPrimaryProviders`, `card.wait`, the `Q` live kind). Merge order: #144 (V43), then #145 (V44), then P4-2 (V45), then [P4-4-resource-leases.md] (V46; its slices 3 to 5 depend on this stage's gate chain). The "Review amendments" section at the end is binding and overrides the text above. [P4-4-resource-leases.md](P4-4-resource-leases.md). Style follows P4-1a. Lease length (1b), exclusive resources and caps (P4-4), the laptop (P4-5) and the broker (P4-6) are not in this stage.

## Decisions assumed (owner: flip any of these)

| # | Assumed | If flipped |
|---|---|---|
| A1 | A card's requirements are the union of: what its providers imply (`docker`, `harness:claude`, ...), `requires` on every role the state uses, and `requires` on the state. Fallback roles are not included. | Include fallbacks: a card would wait for a worker that can run every fallback, which blocks cards that only need the primary. Not recommended. |
| A2 | A stub-mode worker advertises `executor:stub`, `docker` and every `harness:*` flag (H2), so it still runs every card (tests, `start.ps1 -Smoke`). It does not satisfy explicit `requires` such as `gpu`. | Stub satisfies nothing implicit: smoke and most tests would need `Worker:Capabilities` config. |
| A3 | `--mode agent --card-id N` on a worker that lacks a requirement refuses (exit 1, names what is missing). No override flag. | Add `--ignore-requires`: faster for an owner debugging, but it turns the matching into advice. |
| A4 | Capabilities are advice for placement, not security. A worker that lies only misplaces cards. | Signing worker capabilities needs the P4-5 worker identity; do it there if wanted. |
| A5 | Facts are probed at startup and every 5 minutes; a change writes the row. Declared tags come only from config. | Probe every heartbeat: more `docker` calls for no gain. |
| A6 | When several holds apply to one card, `card.wait` shows one: capability, then quota, then resource (P4-4). | Show all as a list. More text for the same card; the first one is the one the owner can act on. |
| A7 | "No worker running" (P4-1a) suppresses capability waits: with no live worker every queued card would otherwise say "waiting for a worker with ...". | Show both. Noisy. |

## Bottom line

- Today every worker takes every card it can pick. A second machine (the laptop) with no logins and no coding agents would grab Claude cards, fail and bounce them. Placement needs a vocabulary.
- **Parts:**
  - a requirement grammar, `requires` on roles and states, validated at load;
  - a capability set per worker: config tags plus cheap probes, stored on the `worker` row from #144;
  - one shared pure matcher (`TaskBoard.Board`), used by the worker's selection and by the API;
  - selection skips cards this worker can't run, composed with the quota gate from #145 in one `ISelectionGate` chain;
  - `card.wait` gains `reason: "capability"` with the missing items; the UI says "waiting for a worker with ...";
  - the Workers screen lists what each worker can run.
- **Nothing here touches claims or leases.** Matching only decides what a worker looks at. A card a worker can't run is not claimed, not logged per cycle and not an error.

## Facts this plan relies on

- **Registry (#144):** `worker` has no capabilities column on purpose ("P4-2 adds it with its own migration"). `IWorkerSession` registers at startup and owns state changes. The API derives `status` (`running|stopping|stopped|lost`) from `last_seen_utc` in SQL. A `W` live kind and trigger exist; the trigger fires on insert, delete and on `(state, lost_at_utc)` changes only.
- **Quota (#145):** `WorkflowConfig.GetPrimaryProviders(state)` returns the providers a state needs, folded to families (`claude-cli`/`docker-claude-cli` to claude, `docker-codex` to codex). `IQuotaGate.IsHeld(state, policyLookup)` runs in `PollingRunner`/`CardSelector.SelectAll` next to the `_deferred` filter, skips without claiming, and logs only when a hold begins and ends. `card.wait {reason: "quota", ...}` is computed by a pure function in `TaskBoard.Board` shared by worker and API, and `laneOf` reads it after `card.working` and before `gateType`.
- **Selection today:** `CardSelector.SelectAll(cards, workflow, executorResolver.AvailableProviders)` already drops cards whose provider has no executor. That is a startup-time filter on providers, not a capability model.
- **Startup checks that already say what a worker can do:** Docker availability (`PrerequisiteValidator.IsDockerAvailableAsync`), the Claude token and gateway key (`ModelGatewayStartup.UsesClaude`), `EgressCheck`, `IDockerImageProbe` (validation mode). This stage reuses them; it adds no new way to look at credentials.
- **Workflow:** `WorkflowRole` has `provider`, `fallbacks`, `builtInTools`, `tools`. `WorkflowState` has `steps`, `gateCheck`, `optionalSteps`. Neither has `requires`.
- **The API parses the workflow** through `WorkflowColumns` (extended by #145 to read roles and step roles). It never reads worker config.

## Design

### 1. Requirements: grammar and where they live

- **Grammar** (one string per requirement, lower case):
  - flag: `docker`, `gpu`, `harness:claude|codex|qwen`, `os:windows|linux|macos`, `executor:stub`, or any owner tag `[a-z][a-z0-9_-]{0,31}` (`godot`);
  - number: `ram>=16` (GB), `vram>=12` (GB), `cpu>=8`. Only `>=` and only those three names;
  - at most 16 per list, each at most 40 chars.
- **`WorkflowRole.Requires`** (`requires`, optional string list) and **`WorkflowState.Requires`**.
- **Implicit requirements** (`Requirements.Implicit(provider)`, code, not config): `docker-claude-cli` and its alias `claude-cli` give `docker` + `harness:claude`; `docker-codex` gives `docker` + `harness:codex`; `docker-claude-qwen` gives `docker` + `harness:qwen`; `stub` gives none. A `step_loop` state adds `docker` (the check container). These make today's workflows place correctly with no workflow edit.
- **`Requirements.For(workflow, state) → Requirement[]`** (pure, `TaskBoard.Board`): the union per A1, over main steps, the gate check, optional steps, and ALL candidate and slot providers and evaluator roles of the state (deliberately stricter than #145's chain rule, which holds only when every family in a chain is out: a worker that can't run one candidate would run a different result than the others). The merge resolver is excluded, as in quota (M3). Like #145, the model is one state per column. Cached per workflow load. Equal requirements collapse; numeric requirements keep the highest bound.
- **Validator (`WorkflowConfigValidator.ValidateRequires`):** grammar errors, unknown number names, `ram>=0`, over-long lists. `--mode validation` adds a Warning per requirement that no running worker advertises and that this worker lacks ("no worker advertises `godot`").

### 2. Worker capabilities

`WorkerCapabilities` (record, JSON):

```
{ "os": "windows", "ramGb": 32, "cpu": 16, "gpu": {"name": "...", "vramGb": 24} | null,
  "flags": ["docker", "harness:claude", "harness:qwen", "godot"], "probedAt": "..." }
```

- **Sources:**
  - `Worker:Capabilities:Tags` (config list, grammar as above): declared, trusted. The owner states `godot`, `broker`, ...
  - `Worker:Capabilities:Harnesses` (config list, default derived): harnesses this worker offers. Default (H1) = every Docker executor the workflow references whose sandbox image is present, whatever `docker-*` mode the worker runs in (`AgentExecutorMap` registers all three in every Docker mode, so a Codex role can run under `docker-claude-cli`). The only extra condition is Qwen's, which is exactly the existing `EgressCheck` fact that our own `aiboard-egress-proxy` is attached to `llm-net` (M4): no HTTP to llama-server or llm-proxy and no inspection of their containers; a guard test fails if the probe code names them. Claude already needs its token and key to start. **No credential file is read or stat'd by this stage.**
  - **Probes (cheap, no side effects):**
    - `docker`: `docker info` once (already run at startup in Docker mode), refreshed by the A5 timer, 3 s timeout.
    - sandbox image present: `docker image inspect <ImageName>` for each referenced Docker executor's image. A missing image removes that harness flag, with a log line naming the image.
    - OS: `RuntimeInformation`. RAM: `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes` (container-aware). CPU: `Environment.ProcessorCount`.
    - GPU and VRAM: one read-only `nvidia-smi --query-gpu=name,memory.total --format=csv,noheader,nounits` run by the worker on its own host (no Docker call, no request to llm-proxy or llama-server). Absent binary or non-zero exit = no GPU, no error. This is the same `IGpuReader` P4-4 uses for the busy signal; whichever stage merges second reuses it.
  - Stub mode: A2.
- **`ICapabilityProbe`** is a seam; tests give canned results. No probe runs in unit tests.
- **Storage:** migration V45 (after #145's V44; S4) adds to `worker`; it also drops and recreates the trigger `worker_ui_update` with the widened `WHEN`:
  `capabilities jsonb not null default '{}'`, `capabilities_at_utc timestamptz null`.
  `IWorkerSession` writes them at registration and, on A5's timer, when the set changed (compared in process; no write when equal). The heartbeat statement does not carry them.
- **Notifications:** the `W` trigger's UPDATE `WHEN` clause gains `OLD.capabilities IS DISTINCT FROM NEW.capabilities`. A capability change therefore refreshes the Workers page and the cards' `wait` through the existing `W` kind. No new kind.
- **Mixed versions:** an old worker leaves `capabilities = {}`. The API treats `{}` as "unknown, matches nothing explicit and everything implicit" for display and never as a reason to show a capability wait (it would hide a worker that can in fact run the card). A test pins this.

### 3. The shared matcher

`CapabilityMatch.Missing(Requirement[] required, WorkerCapabilities caps) → Requirement[]` (pure, `TaskBoard.Board`; the same assembly the API and worker share, as for `QuotaGate.Evaluate`). Flags compare exactly; `os:` against `os`; numbers against `ramGb`, `gpu.vramGb`, `cpu`. An empty result = can run. A parity test feeds worker and API code the same workflow and worker rows.

### 4. Selection: one gate chain

- **`ISelectionGate`** (new, worker): `Evaluate(BoardCard, WorkflowState, SelectionContext) → SelectionHold?` where `SelectionHold(Kind, Reason)`; `Kind` is `Capability`, `Quota`, `Resource`. `SelectionGates` runs them in a fixed order and returns the first hold:
  1. `CapabilityGate` (new): this worker's own `WorkerCapabilities` against `Requirements.For(state)`. In-memory; no I/O.
  2. `QuotaGate` (#145): `IQuotaGate` adapted behind the interface, using #145's real surface (M1): `RefreshAsync`, `Evaluate(card, state) → QuotaVerdict` (with `OwnerSubstitute`), `NextWake`, `DeferAfterRateLimitAsync`, `QuotaSpecs.For`. `ISelectionGate` therefore has `RefreshAsync`, `Evaluate` and `NextWake`; the check stays in `PollingRunner` only. `IQuotaGate` stays injected for probes and plans, and the `quotaGate:` constructor parameter is kept, so #145's tests that build `PollingRunner` need no change (if it is dropped instead, the "suite passes unchanged" claim goes). Only its hold decision is wrapped; the probe slot is still taken by the PollingRunner as the last step before the claim (P4-4 relies on this: peek gates first, side effects last).
  3. `ResourceGate` (P4-4).
- **Where:** the one place #145 puts the quota check, next to the `_deferred` filter in `PollingRunner`. The change to #145's code is mechanical: its call becomes `gates.Evaluate(...)`. A held card is skipped with no claim; one log line when a hold begins and ends per `(card, kind)`, as #145 does.
- **Idle wait:** a capability hold has no wake-up of its own: nothing this worker can see changes it. The existing wait is unchanged. Another worker with the capability takes the card.
- **Direct runs (A3):** `--mode agent --card-id N` evaluates the capability gate (not quota, not resources) and exits 1 with "This worker cannot run card #N: it needs `gpu`, `harness:codex`. Capabilities of this worker: ...".
- **`ShouldDefer`, `ClaimedElsewhere` and the other polling paths are untouched.**
- **Substitution note for #145:** `card.wait.canSubstitute` must also require a live worker that satisfies the fallback role's requirements. Otherwise "Use Codex for this run" is offered when no worker can run Codex. Done in slice 4 by passing the fallback's requirements to the same matcher.

### 5. API and `card.wait`

- **`WorkflowColumns`** parses `requires` on roles and states (it already parses roles and step roles after #145).
- **Live workers** for a project: the rows the Workers endpoint already reads, status `running` only (`stopping` takes no new cards). One query per card-list read, cached for the request.
- **Computation (list and detail, queued cards in `agent_run`, `step_loop` and `system_merge` columns, not working):**
  `missing = ⋂ over live workers of Missing(requirements, worker.capabilities)`. If no live worker or any live worker with empty `missing` or unknown capabilities (`{}`), no capability wait. Otherwise
  `wait = {reason: "capability", missing: ["gpu", "harness:codex"], workers: 1, needsOwner: false, ...}` where `missing` is the smallest missing set of any live worker (the one closest to able); ties break by fewest items, then lexicographic on the sorted list, so two reads agree (M2; a test has W1 lacking `gpu` and W2 lacking `harness:codex`).
  With no live worker, none (A7).
- `card.wait` is one object. Its `reason` becomes a union: `capability | quota | resource`. #145's fields stay as they are for `quota`. Capability waits never set `needsOwner`: the fix is starting or configuring a worker, not a card decision.
- **Web:**
  - `laneOf`: `card.wait` with `needsOwner` false stays in the queued lane (#145's rule); the tag text comes from `waitTag(card)`: "Waiting for a worker with a GPU" / "Waiting for a worker with `godot`" (flag names get plain-word forms for `gpu`, `docker`, `harness:*`; owner tags verbatim, as plain text).
  - Ticket: a small `WaitNote` under the header for any `card.wait`: reason in words, then "Running workers: 1. None of them has: a GPU. Start a worker that does, or change `requires` in the workflow." (links nowhere; the Workers page link is the one nav).
  - Inbox pane Agents list: "{stage} · waiting for a worker with a GPU".
  - Workers screen (#144): each worker row gains a "Can run" line (OS, RAM, GPU if any, harnesses and tags as plain text, folded to 2 lines on a phone with a disclosure) and a "Probed 3 min ago" age via `useMinuteClock`.
  - TopBar: unchanged. A card waiting on a capability while workers run is not a worker problem to flag globally.
- **Text safety:** tag names and worker names are owner and config data; rendered as plain text; the grammar caps length.

## Slices

| # | Slice | Proof |
|---|---|---|
| 1 | Grammar, `Requirement`, `WorkflowRole.Requires` and `WorkflowState.Requires`, `Requirements.Implicit/For`, `CapabilityMatch`, validator rules, `--mode validation` warning | Table tests: grammar accept/reject; union rule per A1 including candidates, slots, evaluator, gate, optional steps, step loop `docker`; numeric bound collapse; matcher rows (flag, os, numbers, empty, stub A2); fallback roles excluded; shipped `workflow.steps.json` and `workflow.classic.json` give the expected sets |
| 2 | Migration, `WorkerCapabilities`, probes, config, session writes, trigger clause, mixed-version rule | DB tests (scratch DB): registration stores the set; an unchanged re-probe writes nothing; a changed set writes once and fires `W` once; heartbeat never writes it; old-worker row `{}` is handled. Probe tests with fakes: docker down removes `docker` and all harness flags; a missing image removes its harness; nvidia-smi absent gives no GPU; canned CSV parses (name, MiB to GB rounding). No credential file is touched (a test fails if the probe code references the Codex or Claude credential paths) |
| 3 | `ISelectionGate`, `SelectionGates`, `CapabilityGate`, `QuotaGate` adapter, PollingRunner wiring, direct-run refusal | `PollingRunnerTests`: a worker without `gpu` skips a `requires: [gpu]` card and runs the next one in the same cycle; no claim row written for the skipped card; one log line per begin/end; a worker with the capability picks it; quota hold still wins its own tests (#145's suite passes unchanged through the adapter); direct run refuses with the message |
| 4 | `WorkflowColumns` requires, API `wait` capability, substitution check, web tag and note, Agents pane text, Workers "Can run" | API tests: scoping, the smallest-missing-set rule, no wait when any live worker matches or has `{}` or none is live, `stopping` worker not counted, `canSubstitute` false when no worker can run the fallback, worker/API parity. Playwright `capabilities.spec.ts`: wait tag and note on the full card, split and phone Focus; Agents pane text; Workers "Can run" with a 200-char tag; live change when a capable worker appears (`W`); axe light and dark; keyboard path to the Workers link and the disclosure; phone 412 and 390 (no horizontal scroll, tap targets); `zoomText`; screenshots |
| 5 | Two-worker proof, docs, memory bank, Roadmap row | A test with two worker sessions on a scratch DB (stub executors, different capabilities): a `requires: [gpu]` card is skipped by the first and run by the second; the card shows the capability wait while only the first is live and clears when the second registers. `docs/WebBoard.md` section, `docs/Roadmap.md` Phase 4 row, memory bank (`systemPatterns` selection and registry, `techContext` migration chain), README entry kept |

Slices 1 to 3 change nothing the owner sees on a one-worker setup (A2 and implicit requirements keep today's behaviour). Slice 4 needs 2 and 3.

## Exit table

| Row | Proof |
|---|---|
| Roles and states declare `requires`; bad ones are refused at load | slice 1 tests |
| A worker advertises config tags plus probed facts, stored on its row | slice 2 tests |
| A card a worker can't run is skipped without a claim, and another worker runs it | slice 3 and 5 tests |
| Today's single-worker setups behave the same (stub, Docker Claude) | slice 1 shipped-workflow rows; existing polling suites unchanged |
| The card says "waiting for a worker with ..." and clears when one appears, composed with quota waits | slice 4 API tests and Playwright |
| The API and the worker agree on what is missing | parity test |
| No credential file is read or stat'd for capabilities | slice 2 guard test |
| A worker with unknown capabilities (old build) never produces a capability wait | slice 2 and 4 tests |
| Workers screen shows what each worker can run, on desktop and phone, light and dark, with a keyboard, axe clean | `capabilities.spec.ts` |
| `--mode agent` on an unsuitable worker refuses and names the gap | slice 3 test |

## Risks

- **A typo in `requires` parks a card forever.** `requires: [gpuu]`. The wait says what is missing, and `--mode validation` warns when no running worker advertises it. It cannot be refused at load: tags are open.
- **Implicit requirements surprise an existing setup.** Because all three Docker executors are registered in every Docker mode (H1), a shipped setup advertises every harness whose image is present, so nothing newly waits. A card waits only when an image is missing. A shipped-setup test asserts this for `workflow.steps.json` and `workflow.classic.json` under each Docker mode and under stub. The startup error (`MissingProviders`) is unchanged.
- **Probe cost and flapping.** `docker info` every 5 minutes is cheap. A Docker Desktop restart flips `docker` off and on: two row writes, two `W` notifications, and the claim of a held card is not affected.
- **Capability wait hides a real outage.** With one live worker lacking `gpu`, a `gpu` card waits with a reason. If the owner meant that worker to have it, the "Can run" line on the Workers page is where it shows. A7 prevents the same card also reading "waiting for a worker" when none run.
- **Merge conflict with #145.** The `ISelectionGate` change edits the lines #145 adds in `PollingRunner`. Doing it after #145 merges, as one mechanical commit with #145's tests untouched, keeps the risk small.
- **Migration number.** V45; P4-4 takes V46 (S4: renumber at merge if the order changes).

## What this stage does NOT do

- No resource caps, leases or GPU busy signal (P4-4). The GPU probe here is a static fact (is there one, how much VRAM), not "is it in use".
- No signed or verified capabilities (A4) and no worker identity: P4-5.
- No tiers, no per-card owner overrides of placement, no "pin this card to worker X".
- No scheduling by cost or speed: a capable idle worker takes the next card by the existing order.
- No worker-to-API protocol (S3). Workers still write the row directly.
- No change to claims, leases, fencing or the registry's display-only rule.

## Review amendments (Fable plan review 2026-12-12, "sound with changes", no blockers; binding; they override the design above where they differ)

**High**

- **H1. Harness default.** The Codex harness flag defaults on for every Docker executor the workflow references whose sandbox image is present, whatever the `docker-*` mode (Design 2 fixed). The earlier "used to fail at startup" risk was wrong and is replaced. Slice 2 adds a shipped-setup test: `workflow.steps.json` and `workflow.classic.json` under each Docker mode and under stub produce no capability wait on a worker with the images.
- **H2. Stub keeps working.** A stub worker also advertises `docker` (A2), so implicit `docker` and `step_loop` requirements are met. Slice 3 adds a test running the whole `workflow.steps.json` in stub mode through selection (the `start.ps1 -Smoke` and e2e stub paths stay unchanged).
- **H3. Fallbacks and quota.** When the quota verdict routes a role to a fallback (policy `substitute`, or the owner's one-run substitution), capability is re-evaluated with the EFFECTIVE role's requirements.
  - `PlanRunAsync` (#145) skips fallbacks this worker can't run and holds the card if none is left (a test: a worker without `harness:codex` holds a card whose only fallback is Codex, and a worker with it runs it).
  - For the API's `canSubstitute`, "no live worker" and a `{}` capabilities row count as allowed (the same unknown-is-allowed rule as capability waits), so the button is not hidden by missing information.

**Medium**

- **M1. The real #145 surface.** Design 4 now names `RefreshAsync`, `Evaluate(card, state) → QuotaVerdict` with `OwnerSubstitute`, `NextWake`, `DeferAfterRateLimitAsync` and `QuotaSpecs.For`; the check is in `PollingRunner` only. `ISelectionGate` carries `RefreshAsync`, `Evaluate` and `NextWake`. `IQuotaGate` stays injected for probes and plans, and the `quotaGate:` constructor parameter stays (or the "suite unchanged" claim is dropped).
- **M2. `missing`** is the smallest set of any live worker, with a deterministic tie-break (fewest items, then lexicographic). Test: W1 lacks `gpu`, W2 lacks `harness:codex`.
- **M3.** The one-state-per-column rule of #145 is adopted. The merge resolver is excluded from requirements, as quota does.
- **M4. Qwen probe.** The `harness:qwen` condition is ONLY the existing `EgressCheck` fact that our own `aiboard-egress-proxy` is on `llm-net`. No HTTP to llama-server or llm-proxy, no inspection of their containers. A guard test fails if the capability probe code names them.

**Low**

- The dead "Claude minus failed startup check" text is removed (Claude needs its token and key to start at all).
- The union over ALL candidates and slots is deliberately stricter than #145's chain rule (stated in Design 1).
- V45 drops and recreates the trigger `worker_ui_update` (stated in Design 2).
- Playwright adds the split-pane Agents text and a seeded `{}` worker row (shows "capabilities unknown", never a capability wait).

**Both stages**

- Order: V43 (#144), V44 (#145), V45 (this), V46 (P4-4). `LiveStreamTests` covers the Workers page re-reading on `Q`. P4-4 slices 3 to 5 depend on this stage's gate chain.

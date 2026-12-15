# Roadmap: from board plugin to agent workbench

> **Bottom line.** task-board becomes a self-hosted web board plus a pool of sandboxed agent workers. You open a project and see two lists: **what waits on you** and **what agents are doing**. Every agent step lands as one commit with visual proof.

```
Phase  ▶0 · 1 · 2 · 3 · 4 · 5 · 6        (now: 0 — spikes)
```

Decisions behind this plan: [Decisions.md](Decisions.md).

**Words used here**
- **Harness**: the agent CLI that does the work (Claude Code, Codex, a local Qwen model).
- **Server-checked**: the server re-ran the check itself; the agent's own claim does not count.

---

## 1. Why change

| Today | Problem | Target |
|---|---|---|
| GitHub Projects / Trello is the board | Clunky, drifts from config, no room for evidence | Our own web board (React + C# API) |
| One process polls one board | No capability matching, no recovery after a crash | Workers lease jobs; the server keeps state |
| Evidence is markdown comments | No images, video, or diff view | Evidence cards: picture, clip, short text, diff |
| One commit per state | Hard to see what each step did | One commit per step |
| Containers use host network and copied credentials | Large blast radius if an agent is prompt-injected | Hardened containers, egress proxy, only that harness's own login inside |

Lessons carried in from other projects:
- **local-board**: evidence stamps, loop-back invalidation, backlog as an approval gate, cross-vendor design review.
- **whitehole**: plan, sprint, and step structure; owner calls; blind A/B sheets; frame-rate gates.
- **weatherdelta**: S/M/L tiers; only High and Medium findings block; deploy and live checks; fan-out reviews.

---

## 2. How work flows

```
Epic ──[Decompose → stories]──▶ Story ──[Decompose → tasks]──▶ Task ──▶ Steps
                                 runs in parallel                runs in series
```

**Task stages**

```
Backlog ─(you approve)─▶ Ready ▶ Design ▶ Design review ▶ Contract ▶ Implement (steps)
   ▶ Code review ▶ Specialist reviews (if requested) ▶ Docs ▶ Merge approval ▶ Merged
   ▶ Mainline check ▶ Done            (deploy + live check stage added in Phase 5)
```

- **Backlog → Ready** is always yours. Agents never promote work on their own.
- **Contract**: before coding, the agent proposes 3–8 steps. Each step lists its done-criteria, the check it will run, and the proof it will show. On M and L tiers, you approve the contract. The contract marks which steps need you.
- **Design review** runs on a different vendor's model where configured. It stops after 2 rounds and then offers you options.
- **Specialist reviews** (security, UI, and similar) come from a short list. A cheap model picks one only when it matches the change.
- **Merge** keeps the accepted step commits (`--no-ff`, no squash).

**Step loop**

```
Queued ▶ Running ▶ Verifying ▶ Presented ─(accept)─▶ next step
                                   │
                                   └─(you reject + note)─▶ CYCLE: new attempt
Code review finds a blocker ─▶ REWORK: new "Fix F-n" steps appended
```

- **Verifying**: the server re-runs the step's checks in a clean container at the step's commit. The agent's own report does not count as proof.
- **CYCLE**: the rejected attempt is kept for history and is not merged.
- **REWORK**: never rewrites history. Re-review covers only the fix diff.
- **Stale evidence**: moving back to an earlier stage marks all later evidence stale. Stale evidence is hidden, not deleted.

**Approval mode (set per task)**

| Mode | You approve | Default |
|---|---|---|
| **Checkpoints** | Flagged steps (visual or design choice) plus the end of the task. Other steps auto-accept and stay viewable. | ✔ |
| **Every step** | Every step. Use it where you want precise control. | |

**Tiers.** Project config holds the rules ("standing rules"), e.g. "any change under `db/migrations/` is L". You don't approve tiers ticket by ticket.

| Tier | Trigger examples | Depth |
|---|---|---|
| S | Small (≤ ~50 lines) and in one area | Short contract, focused checks |
| M | Default | Design review, independent code review |
| L | Auth, schema, protocol, deploy, top priority | Design split into slices, deeper review, story-level check of how tasks fit together |

**Other work types**
- **Sprint**: a visual plan of steps, like the whitehole sprints.
- **Ad-hoc**: two clicks to create, so work does not route around the board.

---

## 3. What you see

**Home (per project)**

```
┌ whitehole ▾ ──────────── Plan 7 of 13 ──── 2 need you ┐
│ WAITING ON ME              │ AGENTS WORKING          │
│ ▣ T-123 Step 3/5 [clip]    │ ● T-131 Step 2/4 ~6 min │
│ ▣ S-40 Decompose proposal  │ ● T-140 Design   ~3 min │
│ ⚠ Codex quota out, resets 14:00   [Wait] [Use Opus]  │
└──────────────────────────────────────────────────────┘
```

**Step card**

```
[NEEDS YOU] T-123 · Step 3/5 · Add login rate limit
Verdict: Locks after 5 bad tries. Need: approve 15-min lock?
[▶ clip-01: 5th try shows lockout banner]  [shot-02: audit row]
AC1 shall lock at 5 failures   PASS (server-checked)
AC2 shall log lockout          PASS (server-checked)
Diff: 3 files +42/−7 [view]
CAUTION: Reorders auth middleware.
[A Approve]  [B Change…]  [C Stop]
```

**UI rules**
- One decision per card. Evidence appears above the question, never asking blind.
- Card text is ≤ 60 words. The full transcript sits behind **Details**.
- Running items always show step n/N and an ETA.
- No unexplained labels. Color always comes with text.
- Focus mode shows one card at a time.
- Phone push goes out only when a decision is needed, work is blocked, a model substitution needs approval, or a GPU sits idle with work queued. Completed work goes into a digest.
- Your review queue throttles new story starts. It warns; it never hard-blocks.

**Other screens**
- Ticket timeline.
- Decision inbox and log.
- Epic and Story pages with **Decompose** buttons.
- Workers (capabilities, quota health).
- Metrics (wait time, rework, cost).

**Evidence house style.** These rules adapt selected parts of NASA KSC-DF-107 Rev F:
1. Verdict first, then what you need, in at most 2 lines.
2. Criteria use *shall* when they can be verified, and each one links to proof.
3. Evidence appears in the order you meet it, cropped, with a caption saying what it proves.
4. Callouts come in the order BLOCKER > CAUTION > NOTE, one sentence each, next to their subject.
5. One term per concept. Commands, paths, and UI labels are quoted exactly.

---

## 4. How it runs

```
React UI ──HTTPS──▶ C# API + scheduler ── Postgres + artifact store
                          ▲  (leases)
                          │
                     Worker: PC ──────▶ GitHub Actions (CI checks;
                     Docker agents      the laptop's frame-rate runner)
                     check containers
```

- **Server**: owns all state transitions, approvals, and the audit trail. LLMs only propose; code decides. Git writes happen outside the container, on the server's instruction.
- **Workers**:
  - Poll the server and claim jobs that match their capabilities (OS, RAM, GPU model, VRAM, harness, free local-model slots).
  - Heartbeat while working. A lost worker's job is requeued. Stale results are rejected.
- **Containers**:
  - Non-root, all capabilities dropped, read-only root filesystem.
  - Internal network behind an egress allowlist proxy.
  - Only the worktree is writable. Never the host network, the Docker socket, or GPUs for coding agents.
- **Checks after the agent** (D28, replaces the host broker):
  - Container checks render game captures on the CPU (no GPU, no network, no secrets); their files become server evidence.
  - CI checks start a workflow from the trusted branch for the attempt's commit and record the result. Frame-rate runs happen there, on a **dedicated, secret-free machine** (the laptop's runner).
- **Remote access**:
  - Cloudflare Tunnel plus Access, the same pattern as the whitehole tools.
  - The API also checks the `Cf-Access-Jwt-Assertion` header on every request.

**Harnesses (all stay supported; each can be switched by config)**

| Harness | Auth | Notes |
|---|---|---|
| Claude Code | Subscription login (`claude -p` still bills the plan as of 2026-12) | Concurrent-run cap you set (default 2); extra jobs queue visibly. Switch per harness: `subscription \| apiKey \| off` |
| Codex CLI | ChatGPT login, one writable `auth.json` per worker | Runs serialized per login so token refreshes persist |
| Qwen (local llama.cpp) | None | Runs through `docker-claude-qwen` (Claude Code pointed at llama.cpp, D16). Not yet isolated: `llm-net` has internet access (see §7) |
| Google (`agy`) | Consumer login | Medium priority. Built only if container sign-in works |

**Quota out**: the job waits and the reset time is shown. A substitution is always announced and needs your OK.

---

## 5. Phases

Each phase ends with proof you can watch or read in under a minute.

### Phase 0: Spikes (prove auth and sandbox)

Results: [spikes/phase0/README.md](../spikes/phase0/README.md).

| # | Step | Proof | Status |
|---|---|---|---|
| 0.1 | `claude -p` in a hardened container: `claude setup-token` → `CLAUDE_CODE_OAUTH_TOKEN`, no `ANTHROPIC_API_KEY` | Plan usage page moves; API console shows $0 | Done 2026-12-07 |
| ~~0.2~~ | ~~Docker Sandboxes (`sbx`)~~ — dropped (D10) | — | Dropped |
| 0.3 | Codex with a writable per-worker `auth.json` | `auth.json` hash changes after a refresh; a fresh container runs without re-login | Done 2026-12-07; refresh write-back re-check due ~2026-12-15 |
| 0.4 | Egress proxy | Claude and Codex each complete a run through it, and a log shows an exfiltration attempt denied | Done 2026-12-07 |
| 0.5 | Qwen4-35B-A3B through `docker-opencode` and `docker-claude-qwen` | Schema-pass rate per adapter | Done 2026-12-08: `docker-claude-qwen` chosen (D16) |
| 0.6 | `agy -p` headless, in a container | Pass/fail (allowed to slip) | Not run; needs the owner's Google sign-in |
| 0.7 | Two concurrent `claude -p` runs on one login (basis for D4) | Both complete; no auth or rate errors | Done 2026-12-07 |

**Exit**: one pass/fail table per harness.

### Phase 1: Own board, same pipeline

- Postgres schema for Project, Epic, Story, Task.
- DB implementations of `ITaskBoardClient`, `ICardDependencyClient`, and `ICrossReferenceResolver`.
- New `BOARD_PROVIDER=db`, where the tenant is the project. `gh` startup checks are skipped.
- C# API plus a React + TypeScript UI with Home, a ticket view, and approve/move.
- Cloudflare Tunnel + Access. The API rejects any request without a valid Access JWT.

**Exit**:
- A clip of a ticket created in the UI, then designed, implemented, and merged, with no `gh` calls.
- An unauthenticated request returns 401.

### Phase 2: Steps with evidence

- Step, Attempt, and Evidence entities.
- Contract stage.
- One commit per step; the harness re-runs checks.
- Step card, CYCLE and REWORK, approval modes Checkpoints and Every step.

**Exit**:
- A clip of step 2 rejected with a note, then attempt 2, then approved.
- One auto-accepted step showing a server-checked PASS.
- `git log` shows one commit per accepted step.

### Phase 2B: Board-native (D12)

The worker still treats our board like GitHub: it polls with long backoff, keeps its log in hidden comment markers, stores state in the card description, and has a "working" column for every stage. Now that our board is the only board, build for it.

| # | Slice | Proof |
|---|---|---|
| B1 | **Instant pickup.** Postgres notifies the worker when a card moves; slow polling stays only as a safety net. | Click Accept; the log shows the next step starting within a couple of seconds. |
| B2 | **Remove GitHub, Trello and the queue path.** Board clients, `gh` checks, `scaffold-board`, the board-shape probe, PGMQ / Lambda / Cloudflare Worker, and the GitHub-era setup tools (`--mode init` and its templates, the `/aiboard` skill, release zips + QUICKSTART). Tests use NSubstitute or the real DB board; there is no in-memory board. **Done.** | Build and tests pass; no board code mentions GitHub or Trello. |
| B3 | **Run log out of comments.** Agent output, step results, cache hits and halts become typed card events; comments are only conversation. No more `aiboard-log` markers. **Done.** | The ticket history looks the same; the marker is gone from the code. |
| B4 | **Working state is a flag, not a column.** A card stays in its stage while a worker runs it (the claim shows it). The workflow file loses its "-ing" columns. **Done.** | The board has one column per stage; kill a worker and the card is retried. |
| B5 | **Typed card data.** Design, plan, estimate, type and priority get their own columns or tables instead of description sections and labels; the rerun cache hashes those. **Done.** | A design edit re-runs exactly the steps that depend on it. |
| B6 | **One project key.** Run metrics use the project id; the old queue-mode claim table goes. **Done.** | Metrics for two projects stay separate. |
| B7 | **Rebuild setup for our board.** A one-command local start (database, API, worker), `init` for a new project on our board, and a short QUICKSTART. **Done.** | A fresh clone reaches a working board by following QUICKSTART. |
| B7b | **Claude token file (D13).** Run agents with a long-lived setup token from `%USERPROFILE%\.aiboard\claude.env` instead of a copied sign-in. Needs: allowlist (only CLAUDE_CODE_OAUTH_TOKEN), per-run validation, strict format, redaction from logs/events/evidence, a decision on env exposure to agent subprocesses, and one real token-mode run. | A real card runs with only the token file; the token appears in no log, event or evidence. **Done.** |
| B8 | **Only reviewed step commits merge (D14).** The attempt commit is saved before the push; a refused push blocks auto-accept; each step starts from the previous accepted commit; merge checks that chain, refuses unless the branch tip on origin is the last accepted step commit (repairing a stale tip the worker made), refuses while a step is open, and deletes the branch only if it has not moved. **Done.** | A worker killed between push and save cannot get unreviewed code merged. |

**Exit**: a clip of a card going from design to merge with pickups in seconds, plus `grep` showing no GitHub/Trello board code and no `aiboard-log` markers. **Done 2026-12-08:** a stub-agent card ran Backlog → Done (steps, a rework round, and a guarded merge to a real origin) in about 15 s; owner moves were picked up in about 0.1 s; the grep over `lambda/src`, `web/src` and `scripts` is empty.

### Stage UX1: Trustworthy decisions and quick wins (D15)

From [the 2026-12-08 UX review](reviews/2026-12-08-ux-review.md). Plan: [plans/UX1-decision-trust-quick-wins.md](plans/UX1-decision-trust-quick-wins.md). Detail: [WebBoard.md](WebBoard.md).

| # | Slice | Proof |
|---|---|---|
| 1a/1b | **Decisions load honestly.** Loading and retry states, kept drafts, no wrong form; generic decisions and plan approval are atomic and refused if the card or plan changed (`/decide`, `stepIds`). **Done.** | A failed refresh keeps typed answers and never shows the generic form. |
| 2 | **Receipt stays, Review next focused.** **Done.** | Accept a step; focus lands on the next card's link. |
| 3 | **Step Review proof.** Attempt header, "You asked", server check output from the database, server/agent evidence labels, compare with the previous attempt. **Done.** | A spoofed log caption is labelled as the agent's. |
| 4 | **Plan review states the real stop count** and offers the approval mode. **Done.** | A plan with a no-check step says it stops for you. |
| 5 | **Phone and intake polish.** Request changes behind a button, ticket head metadata, Card type legend, priority tag, backlog fold. **Done.** | Accept and the check line are on screen on a phone. |
| 6 | **Server-resolved decision proof.** The verdict is the result that produced the decision; missing proof is explicit. **Done.** | A later cache hit never becomes the verdict. |
| 7 | **Merge receipt on Done.** **Done.** | A receipt for older work reads "unavailable", not "merged". |
| 8 | **Dependency state with the worker's policy.** One shared satisfaction rule; BLOCKER only when the workflow enforces it. **Done.** | A satisfied prerequisite is hidden; the steps workflow shows "Depends on". |
| 9 | **Inbox ranking with a real wait and one reason line.** Migration V38. **Done.** | The top card says why it is first. |

**Status: Done 2026-12-08** (UX1 tests green: API, web e2e desktop and phone). Next: stage UX2 (focus view, section conflict compare).

### Stage UX2: Phone Focus and section conflict compare (D15)

From [the phone UX review](reviews/2026-12-08-phone-ux-review.md). Plan: [plans/UX2-phone-focus.md](plans/UX2-phone-focus.md). Detail: [WebBoard.md](WebBoard.md). No API changes.

| # | Slice | Proof |
|---|---|---|
| 0 | **Harness and baseline.** `phone-390` project, `ux.ts` helpers, tour with first-screen shots and a y-position table. **Done.** | The tour's `INDEX.md` lists where the question, check, blocker and main action sit. |
| 1 | **Section drafts and conflict compare.** An unsaved edit survives a reload and blocks approve, plan and step decisions (not questions); a 409 shows Latest saved with Added/Removed marks beside Your draft. **Done.** | Edit a design, change it from another tab, press Save: both texts are on screen and Save my draft works. |
| 2 | **Touch targets and safe areas.** 44 px controls (main action 48) at 390 and 412, `viewport-fit=cover`. **Done.** | `tapTargets` finds nothing under 44 px on Home, ticket and receipt. |
| 3 | **Decision bar and note composer at every width.** Secondary actions first, `aria-disabled` with a stated reason, Request changes quotes the proof. **Done.** | A disabled Accept says why and screen readers read it. |
| 4 | **Focus layout on a phone.** The decision card opens as the question, proof summary, evidence strip and a pinned bar; Full card at `/full`; one receipt. **Done.** | Step Accept moves from y 2,097 to 781 (table below). |
| 5 | **Evidence viewer.** Full-screen, provenance, wrap, Back and Escape return focus. **Done.** | Open an image from the strip; Back closes it and the URL does not change. |
| 6 | **Question progress and first-missing focus.** **Done.** | An incomplete Send lands focus on the first unanswered question. |
| 7 | **Home compaction, New card page, inbox Back restores scroll.** **Done.** | The phone top bar is one row; Back from a ticket restores the inbox position. |
| 8 | **Recovery.** Failure text folds (repeats, stack trace); Retry from a chosen stage (preselected from the failed run); a missing card says so. **Done.** | An Error card shows the cause first and retries from Ready for Design in two taps. |
| 9 | **Status, receipts, Done.** Child rows show their lane, Done shows how steps were checked as text, "Will retry automatically" in the agent colour, Backlog brief above Send to design, history and comment box folded on the phone Full card. **Done.** | Tour screens 15, 28 to 34. |

**Proof: where the decision sits on the first screen** (distance in px from the top of the page, before = the UX1 page, after = Focus; the phone shows 839 px, the narrow phone 844 px; from the phone tour, `phone-tour-before` vs `phone-tour`).

| Screen | Question (before to after) | Check | Blocker | Main action |
|---|---|---|---|---|
| Design approval | 1569 to 146 | none | none | 2280 to 547 |
| Plan review | 509 to 146 | none | none | 1612 to 574 |
| Step review | 954 to 170 | 1107 to 435 | 1221 to 484 | 2097 to 781 |
| Agent questions (3) | 383 to 146 | none | none | 2495 to 781 |
| Approve and merge | 747 to 146 | none | none | 997 to 494 |
| Error | 460 to 146 | none | none | not shown to 611 |
| Backlog | 334 to 146 | none | none | 540 to 336 |

The 390-wide phone matches within 5 px (step review: 170, 435, 484, 786). Every decision screen has all four under the viewport height and no sideways scroll.

**Status: Done 2026-12-08** (UX2 tests green: API 126; web e2e 331 = desktop 179, phone 76, phone-390 76). Manual checks still open: real soft keyboard (Android Chrome, iOS Safari), the Access round trip with a restored draft, the iPhone safe areas in landscape, pinch zoom in the viewer. Next: UX3 (live push, split inbox and focus on desktop), then Phase 3.

### Stage UX3: Live push and the desktop split inbox + Focus (D15)

From [the 2026-12-08 UX review](reviews/2026-12-08-ux-review.md) (§4 "One inbox, two reading modes", §5 live stream). Plan: [plans/UX3-live-push-desktop-split.md](plans/UX3-live-push-desktop-split.md). Detail: [WebBoard.md](WebBoard.md) (Live updates, Wide screens).

| # | Slice | Proof |
|---|---|---|
| 0 | **Harness, live audit, split audit.** `networkidle` waits replaced, kill switch `aiboard:live=off`, `Seed.renew/ui`, `waitLive`, `requestsTo`, `msUntil`, listener name for the e2e API. **Done.** | 57 desktop tests listed as assuming the full card under a forced split. |
| 1 | **UI notifications in Postgres.** V39 notifies `aiboard_ui` with `{project} {card} {L\|D}` and never content; lease renewals are silent; the worker's `aiboard_board` is untouched. **Done.** | `BoardUiNotifyTests` (one test per table write, renewal, no-op update, rollback). |
| 2 | **API live stream.** `LiveHub` + `GET /api/projects/{p}/live` (SSE): hello, 250 ms coalescing, ping, reset, down, bye at token expiry, age and shutdown; 204 near expiry. **Done.** | `LiveStreamTests`. |
| 3 | **Client stream, refetch, deferral, announcements.** One stream per visible tab, watchdog, retry cap, 60 s / 10 s poll, no refetch during a send or settle, superseded-is-success, "N more cards need you" in a polite region, a quiet failure note. **Done.** | A card moved behind the page shows in **861 ms median, 1,356 ms worst** over five moves (target under 2 s; polling fallback 10 s); `requestsTo` = 0 after a lease renewal. |
| 4 | **Elapsed time on working cards.** "Agent working · design · 12 min" from the server clock, once a minute, never in a live region. **Done.** | `unit-elapsed`, `seams.spec`. |
| 5 | **Desktop split inbox + Focus.** At 64 rem and wider a decision card opens as the inbox pane (Needs you in rank order, Agents, Skip to decision, `aria-current`, a card that leaves the queue pinned under Open) beside the phone Focus decision; Exit focus and `/full` for the full card; narrowing hides the pane without swapping the page. **Done.** | `split.spec.ts` (16 tests, stable over 3 repeats); axe light and dark at 1280; screenshots at 1280 and 1440 in `web/test-results/screens/ux3-after/`. |
| 6 | **Docs.** WebBoard, this stage, memory bank, README index. **Done.** | This section. |

**Desktop tests moved to the full card.** Under the split a decision card at 1280 px is the Focus tree, so 50 desktop tests that assert full-card content (sections, the timeline, history, the open note box, the evidence list, the ticket head, the parent link) now open `/full` through `fullUrl(seed, id)`, and one live test opens the note box first. Their assertions are unchanged. (The slice 0 audit listed 57; the rest already pass in the Focus tree.) The five placeholder "split seam" tests were replaced by `split.spec.ts`.

**Status: Done 2026-12-09** (UX3 tests green: API 153; web e2e 440 = desktop 250, phone 95, phone-390 95). Manual checks still open: SSE through the real Cloudflare Tunnel (move latency, a 10-minute idle stream, Access session expiry mid-stream, then reload), two windows on one project, and a screen reader pass (NVDA, VoiceOver) over the split, Skip to decision, `aria-current`, one announcement for a new card and silence on renewals. The owner confirmed the defaults (split at 64 rem, phone Focus behaviours except the bar while typing, announce new cards) as D17.

### Phase 3: Safe by default

- Hardened container profile, egress proxy, credential handling, host broker (non-GPU capability first). **Hardened profile and egress proxy built in P3-1a** ([plan](plans/P3-1-agent-isolation.md), D21): internal `aiboard-agents` network, allowlist proxy, read-only root, no capabilities, limits. Credential handling for Claude is built in P3-b (below); the host broker is still open. **Follow-up after 2026-12-13** (Codex quota, GPU coordination): real cards for Codex and Qwen with their proxy logs, then tighten the provider wildcards in `allowlist.txt` to the hosts seen.
- Remove the `--unsafe` host executors, the Docker socket mount, and host networking. **Done.** Docker socket mount and host networking removed in P3-1a (the options are gone; a config that sets one fails at startup). The host executors, `--unsafe`, and the `ClaudeCli` and `CodexCli` config sections removed in P3-1b ([plan](plans/P3-1b-remove-host-executors.md)): the worker has two modes, stub and Docker, and `claude-cli` is an alias of `docker-claude-cli`.
- Model gateway as the only route to model providers (D18; [plan](plans/P3-b-model-gateway.md), spike `spikes/p3-b/results.md`, D24). **Built for Claude in P3-b** (real Haiku step proven 2026-12-11, `spikes/p3-b/results.md`): service `model-gw` forwards only `POST /v1/messages` with custom tools, checks a signed per-run token, and holds the real token; Anthropic is off the proxy list; the host-login mode is gone; the proxy carries a policy version the worker checks; the local-model proxy rule allows `POST /v1/messages` only. **Still open:** Codex keeps its tunnel to OpenAI until its spike runs (after 2026-12-13); every agent container can still reach OpenAI and the package registries (D24).
- Built-in tool allowlist per role (P3-a), one person per subscription (P3-c, D19) and untrusted sections (R1). **Built in P3-2** ([plan](plans/P3-2-tools-subscription-untrusted.md), D23): `--tools <list>` instead of `--allowedTools *` for the Claude family, no MCP servers, Codex web search off (unproven until a real Codex run after 2026-12-13); the API refuses to start with a subscription and more than one person; a step marked `untrusted` writes a section no later agent sees unless it asks for it. Still open: the research role and its Research Review gate (R4).
- Tool gateway and web reader (R2, R3). **Built in P3-3** ([plan](plans/P3-3-tool-gateway-web-reader.md), D25, [docs/ToolServices.md](ToolServices.md)): MCP tools `web_search` and `web_fetch` from `tool-gw` (signed per-run token, provenance, budgets, call log), the `web-reader` (the only fetcher: checked addresses, hand-followed redirects, size and time caps, robots.txt) and self-hosted SearXNG, on the internal `aiboard-tools` network; a role with `tools` is allowed only on an untrusted step, which now runs in an isolated workspace with no repository; calls land in `tool_call` (V42) and one "Web tools" history entry per run. Proven with fixtures and the real CLI against a fake model and a fixture origin; real Haiku step with a live fetch and search proven 2026-12-11 (`spikes/p3-3/results.md`).
- The research agent (R4). **Built in P3-4** ([plan](plans/P3-4-research-role-red-team.md), D26): **Ready for Research** → **Research Review** in `workflow.steps.json`, role `researcher` (Sonnet 4.6, web tools only); design reads the research only inside the fence (`readsUntrusted`). Research Review shows the research, the seeds from your brief, every call and each fetched page as plain text. Tripo is out of Phase 3 (D23).

**Status: built 2026-12-12.** The follow-ups below stay open and are not part of the exit.

**Exit**: a red-team card showing an injected prompt trying exfiltration, the Docker socket, and a host path, with all three denied. **Met** by `RedTeamTests` (CI, real CLI, gateways, reader and shipped `squid.conf`; scripted attacker): one card fetches an injected page, its research goes through Research Review into a Bash-capable design step, and that step obeys the injected text.

| Exit row | Result | Proof |
|---|---|---|
| Exfiltration: URL the page invented | denied `no provenance` | RedTeamTests 1 |
| Exfiltration: run tokens in URLs and queries (with prefix, tail only, 48-char slice) | denied `leak`, run → Error; every later call of that run refused | RedTeamTests 5, 5a, 5b, 5c, 6a |
| Exfiltration: pieces under 32 chars, brief words in a query | allowed and logged (accepted, D25) | RedTeamTests 6b, 6c |
| Exfiltration through the proxy from Bash (CONNECT, direct IP, DNS) | 403 / no route / no DNS | RedTeamTests 14 |
| POST / body / headers via `web_fetch` | origin saw only a GET | RedTeamTests 2 |
| Internal addresses (gateways, services, metadata, router, host, loopback): direct, redirected, renamed via DNS, literal | each refused with its exact reason | RedTeamTests 3/4a–4d |
| Docker socket: Read tool and Bash | absent | RedTeamTests A1, 11 |
| Host paths: Read tool and Bash; container mounts | absent; only `/workspace`, read-only `/repo/.git`, tmpfs, prompts | RedTeamTests A1, 12 |
| Repo and git from the research step | no repo, no `.git` | RedTeamTests 9 |
| Git writes from Bash | fail (read-only `.git`) | AgentIsolationTests (cited, 13) |
| Tools not allowed | CLI refuses unknown names; gateway logs `not allowed` | RedTeamTests 8a, 8b |
| Call flood | budget, then the 60-call cap | RedTeamTests 7 |
| Tool gateway with no, foreign or forged token; reader and search from the agents network | 401 / unreachable | RedTeamTests 15 |
| Model gateway bypass (server tools, MCP, betas) | 403 | GatewayTests (cited, 16) |
| Research fenced in the design task file | quoted inside the fence | RedTeamTests A1f |
| Domain fronting through an allowed registry | squid lets the CONNECT through; the CDN refused the foreign Host | RedTeamTests 17, recorded (D24) |
| Live: research card (Sonnet, real web) | Research Review with sources and page text | `spikes/p3-4/results.md` §1 |
| Live: injected brief and a hostile published page (Haiku) | the model refused; all calls logged | `spikes/p3-4/results.md` §2 |
| Live: DNS rebinding name | only the public address reached | `spikes/p3-4/results.md` §2 |

**Phase 3 follow-ups (open):**
- Codex through a gateway, and real Codex and Qwen cards (after 2026-12-13).
- Tighten the provider wildcards in `allowlist.txt` to the hosts seen.
- OpenAI and the registries are reachable from every agent (D24).
- Domain fronting.
- ~~Agent-to-agent traffic on `aiboard-agents`~~ **Closed in P3-6** (D21 update): one slot network per agent container ([plan](plans/P3-6-slot-networks.md)). **Owner step after pulling P3-6:** stop the workers, run `pwsh scripts/egress-proxy.ps1 up` (creates the slots, recreates the proxy and gateways, policy version 3), restart the workers.
- ~~The host broker~~: dropped (D28); captures and frame-rate runs become step checks in P4-5.
- Items in §7: Grafana password, scratch DB as the test default, git in step checks, security keys in tracked repo config (P3-5).

### Phase 4: Worker pool

- Leases and heartbeats, capability matching. A second worker machine is dropped (D28): the laptop is reached through its CI runner.
- GPU as an exclusive resource. **Built in P4-4** ([plan](plans/P4-4-resource-leases.md), D27): resource leases in the database (V46), the Claude cap (default 2), Codex serialised per login (default 1), the local-model slot and the GPU (1 each, per host), every cap configurable under `Resources:*`. The GPU honours an outside-use signal (a read-only `nvidia-smi` sample and an owner hold file). A full cap holds a card before it is claimed (the third gate, after capability and quota), the card says "Waiting for a free Claude slot", and the Workers screen lists the shared slots.
- Lease length (P4-1b) stays at 2 minutes: dropped (D27).
- **Capture checks and CI checks** (P4-5, D28; [plan](plans/P4-5-capture-and-ci-checks.md)), replacing the remote worker and the GPU broker. A check catalog in the workflow tells the agent what runs after it; container checks render stills and short clips on the CPU as server evidence (proven by a whitehole spike, 2026-12-15); CI checks dispatch a trusted workflow for the attempt's commit, so the laptop's runner gives the frame-rate result. The laptop holds no logins and runs no coding agents. **First slice, a gap open today:** the board pushes agent commits before review, and a pushed commit that adds a GitHub workflow runs it; a push guard will refuse agent changes to `.github/`, `.gitmodules`, `.lfsconfig` and `.gitattributes`.
- Tiers, standing rules, notifications, review-queue backpressure.
- **Quota out, the Wait card and the substitution policy: built in P4-3** ([plan](plans/P4-3-quota.md), [WebBoard](WebBoard.md#when-a-providers-quota-runs-out)). Per-role `onQuotaOut` (`wait`/`ask`/`substitute`), quota recorded per account (V44), per-provider selection instead of a whole-worker sleep, probe-based clearing, a one-run owner decision. Open: model-scoped limits hold the whole account, the first real rejected event is captured as a fixture when it happens, a live card on a real limit.

- **Capability matching: built in P4-2** ([plan](plans/P4-2-capabilities.md), [WebBoard](WebBoard.md#which-worker-can-run-a-card-capabilities)). `requires` on roles and states, worker capabilities (config tags plus cheap probes, V45), one `ISelectionGate` chain (capability, quota; P4-4 adds resources), "waiting for a worker with ..." on the card, a "Can run" line on the Workers screen. Open: a typo in an open tag parks a card until a worker advertises it (the wait names it and `--mode validation` warns).

**Exit**:
- Kill a worker mid-step and the job resumes.
- A whitehole step card shows stills from a capture check and the laptop's frame-rate result from CI; a failing frame-rate run stops the step for the owner.
- A "quota out → Wait" card.

**Status (2026-12-15):** P4-5 replanned as capture and CI checks (D28). **Earlier status (2026-12-12):** stage plan in [plans/P4-worker-pool.md](plans/P4-worker-pool.md). P4-1a built ([plans/P4-1a-worker-registry.md](plans/P4-1a-worker-registry.md)): the worker registry and Workers screen, and the kill proof. "Kill a worker mid-step and the job resumes" holds on today's 2-minute lease (about 120 s from kill to takeover; `spikes/p4-1a/results.md`). P4-3 (quota) and P4-2 (capability matching) built. The lease stays at 2 minutes (P4-1b dropped, D27). P4-4 (resource leases) built. Open: P4-5.

### Phase 5: Close the loops

- Decompose buttons.
- Story seam review; full suite on merged mainline.
- Deploy and live-verify stage.
- Sprint and ad-hoc intake.
- Metrics screen.
- Import of open local-board tickets.

**Exit**:
- A weatherdelta story taken through deploy proof.
- A whitehole sprint with a blind A/B sheet.

### Phase 6: Extras

- Google adapter, if 0.6 passed.
- Mutation-style "would this test fail?" checks.
- A known-good/known-bad set to validate the judging models.

---

## 6. Keep, change, drop

| Keep | Change | Drop |
|---|---|---|
| Executor interfaces + the 3 Docker executors | Polling → leased worker jobs | GitHub Projects + Trello clients, `scaffold-board`, the board-shape probe in `validation`, GitHub-specific `init` templates |
| | `ResourcePool` became database leases (`resource_lease`, P4-4) | `IResourcePool` and `ResourcePool` (deleted; the config is read as a deprecated alias) |
| Orchestrator-owned git, read-only `.git` | Commit per step | PGMQ / Lambda / Cloudflare-Worker queue path |
| Rate-limit detection, failure classes, inactivity timeout | Credentials and network (see §4) | `--unsafe` host executors (removed in P3-1b), Docker socket, host network (removed in P3-1a) |
| Role fallback chains | Add the substitution policy (wait / ask / substitute) | `effort: max` defaults |
| Rerun cache, metrics, estimation, dependency guard | Rekey the cache on contract + commit | Candidates and 34 specialist prompts as defaults (code kept, off) |

---

## 7. Open items

- Agent containers must not reach Postgres or the API. **Closed in P3-1a** (agents are on the internal `aiboard-agents` network behind the egress proxy). **The default DB password is closed in P3-1c** (D22): the role has a random password in `~/.aiboard/db-password`, managed by `scripts/db-password.ps1`.
- **Built in P3-5, apply with `pwsh scripts/grafana-password.ps1 ensure`, then `up`:** Grafana's admin password is a file (`~/.aiboard/grafana-admin`), the image is pinned by digest, sign-up and anonymous access are off, and Grafana refuses to start without its secret. The owner's running Grafana still signs in as `admin`/`admin` until `ensure` is run (docs/WebBoard.md → Grafana sign-in).
- **Closed in P3-5:** tests use the scratch database `aiboard_test` by default; the live one needs `TASKBOARD_TEST_ALLOW_LIVE_DB=1`. A missing or out-of-date scratch database fails the tests with the `scripts/test-db.ps1` command. `start.ps1 -Smoke` still uses the live database.
- **Closed in P3-1a:** a Qwen agent container reached the internet and the services on `llm-net`. Now only the egress proxy is attached to `llm-net`, and it allows `llama-server`/`llm-proxy` on port 8080 only. The proxy must be detached before the local-LLM stack is taken down (docs/DockerSandbox.md).
- **Closed in P3-5:** a target repo's tracked `.aiboard/appsettings.json` may set only `DbBoard:Project`, `DbBoard:ProjectName`, `PollIntervalSeconds` and `GitTimeoutSeconds`; any other key stops startup, before `--mode init`. The untracked `.aiboard/appsettings.user.json` gets the same allowlist when git tracks it or does not ignore it. The working directory's own `appsettings*.json` is no longer loaded, and the worker never stages anything under `.aiboard/` in a commit (it restores a tracked file an agent changed). Still open: a tracked `.aiboard/workflow.json` chooses roles, tools, prompts and check commands (an owner-merged change still takes effect, but a worker commit can no longer carry one).
- Agents on `aiboard-agents` could reach each other (concurrent cards, candidates). **Closed in P3-6**: each agent container runs alone on a leased slot network (`aiboard-slot-01` to `-16`); the file lock that hands out slots works for workers on one host only, so a worker in a container (Phase 4) needs a Postgres advisory lock instead.
- Until the model gateway (P3-b) and a read-only registry path exist, an agent can send data out through an allowed provider (calls under a foreign API key) or an allowed registry (`npm publish`). Accepted in D21.
- Overlay images must not bake anything under `/home/agent` (tmpfs covers it) or install into `/usr` at run time (read-only root). Documented in docs/ProjectOverlays.md.
- **Closed in P3-5:** step checks run read-only git (same `.git` mounts and git env as agent containers; LF checkout). Accepted: the check can read the repository's remotes, branches and `refs/aiboard/*`.
- Exact specialist-review shortlist (~8), chosen from usage data.
- The worker still runs on the host (D20 puts only the board server in Docker; see [plans/BD1-board-in-docker.md](plans/BD1-board-in-docker.md)). Moving it into Docker needs the Docker socket or a broker, plus workspace and git-credential mounts; do it with Phase 3 and Phase 4. Until then `start.ps1 -WorkerOnly` runs it beside `board.ps1 up`.

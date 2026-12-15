# Project Brief: AI Kanban Agent Orchestrator

## Purpose
The project's own Postgres-backed kanban board is an asynchronous, state-driven control plane.
Autonomous AI agents act as SDLC roles and move tickets through a structured pipeline.

## Direction (phases: docs/Roadmap.md; owner decisions: docs/Decisions.md)
Target: self-hosted web board (React+TS UI, C# ASP.NET Core API, Postgres + artifact store) + leased worker pool running agents in hardened Docker.
- Hierarchy Epic → Story (parallel) → Task (serial) → Step → Attempt. One commit per step; harness-verified evidence (image/video/md/diff) per step.
- Approval mode per task: Checkpoints (flagged steps + task end; default) | Every step.
- Backlog→Ready = owner approval only.
- Tiers S/M/L by config rules. Concurrency caps owner-set: Claude 2, everything else 1 (D27).
- Harnesses: Claude, Codex, Qwen required; Google medium. Per-harness `subscription|apiKey|off`.
  Subscription = single-user setups only (owner testing, D19); multi-user = API keys. Quota out → wait + announced substitution.
- Agents: Docker only, egress allowlist, no host shell, no broker (D28); game captures = CPU-rendered check containers (no GPU/network/secrets);
  frame-rate gates = CI checks on a dedicated secret-free runner.
- Remote access: Cloudflare Tunnel + Access + API JWT check. Board server components run only in Docker (D20); the worker runs on the host.

## Status (per-row detail: docs/Roadmap.md)
| Phase | State |
|---|---|
| 1, 2, 2B | Built (token file D13, step merge guard D14) |
| UX1-UX3 | Built: decision trust; phone Focus + section conflict compare; live push, elapsed time, desktop split inbox |
| Board in Docker | Built (D20) |
| 3 | Built (see below) |
| 4 | Built so far (see below); planned: P4-5 capture + CI checks (docs/plans/P4-5-capture-and-ci-checks.md, D28; no remote worker, no broker) |

- Phase 3: agent isolation + egress proxy (D21), host executors removed, DB password file (D22), tool allowlist + untrusted sections (D23),
  model gateway (D24), tool gateway/web reader/SearXNG (D25), research role + `RedTeamTests` (D26), slot networks, scratch test DB, Grafana password file.
- Phase 4: worker registry (`KillWorkerProofTests`, ~120 s resume), quota out (V44), capability matching (V45), resource leases + caps (V46, D27),
  stale-worker fence on step/run stores. The claim lease stays 2 min.

Open: Codex gateway; real Codex/Qwen cards; registries and OpenAI reachable from every agent (D24); Phase 0 spike rows.
Owner TODO: apply the Grafana password (`scripts/grafana-password.ps1 ensure`, then `up`).

## v1 Success Target
A single operator places a card in a "Ready for" column, runs a CLI command, and the system runs the right agent, updates the card and moves it on,
pausing at manual approval gates.

## v1 Scope
In:
- End-to-end pipeline Backlog → Done, including automated merge; multi-step states (e.g. implement → code review).
- Roles: Senior Engineer, QA, Implementer, Code Reviewer, Gate Checker, Estimator, Merge Resolver.
- Manual approval gates at Designed and Tested; Questions holding columns for human-in-the-loop.
- `ITaskBoardClient`; the Postgres board (`BoardProvider=db`, default) is the only board. GitHub is only a git remote.
- Working state = the card's live claim ("Agent working"); the card stays in its stage column (no working columns).
- Direct (`--mode agent --card-id N`) and polling (`--mode polling`) modes; git worktree isolation.
- Gate checks after design, implementation, test; optional specialist reviews requested by gate checks.
- Blocking dependencies (blocked cards skipped/refused until satisfied); multi-agent candidate evaluation.
- One project per worker process (`DbBoard:Project`); run data keyed by project id, so projects share one Postgres.

Out: SLA timers / retry policies, state replay, Mission Control dashboard, complex RBAC, autonomous production deployment.

## Pipelines
`workflow.steps.json` (API default): Backlog → [Ready for Research → Research Review, optional] → Ready for Design → Designed → Ready for Contract
→ Contract Review → Steps ⇄ Step Review → Ready for Code Review → Tested → Approved → Done (+ holding columns). See systemPatterns → Step loop.

`workflow.classic.json`:
| # | State | Role(s) | Gate Type |
|---|-------|---------|-----------|
| 1 | Backlog | — | manual_entry |
| 2 | Ready for Design | senior_engineer ×3 + estimator (+ optional reviews) | agent_run |
| 3 | Design Questions | — | holding (NEEDS_INFO) |
| 4 | Designed | — | manual_gate |
| 5 | Ready for Tasking | senior_engineer (story decomposition + estimates) | agent_run |
| 6 | Waiting for Tasks | — | holding (event-driven via `completeParentIfReady`) |
| 7 | Ready for Implementation | implementer + code_reviewer (+ optional reviews) | agent_run |
| 8 | Implementation Questions | — | holding (NEEDS_INFO) |
| 9 | Ready for Test | qa + implementer (doc update) (+ optional reviews) | agent_run |
| 10 | Tested | — | manual_gate |
| 11 | Approved | — | system_merge |
| 12 | Done | — | terminal |
| 13 | Error | — | holding |

# Project Brief: AI Kanban Agent Orchestrator

## Purpose
Turn the project's own Postgres-backed kanban board into an asynchronous, state-driven control plane where autonomous AI agents act as specialized SDLC roles (Senior Engineer, QA), automatically progressing tickets through a structured pipeline.

## Direction (in progress, phases tracked in docs/Roadmap.md)
Target: self-hosted web board (React+TS UI, C# ASP.NET Core API, Postgres + artifact store) + leased worker pool running agents in hardened Docker. Owner decisions: docs/Decisions.md.
- Hierarchy Epic → Story (parallel) → Task (serial) → Step → Attempt. One commit per step; harness-verified evidence (image/video/md/diff) per step.
- Approval mode per task: Checkpoints (flagged steps + task end; default) | Every step.
- Backlog→Ready = owner approval only.
- Tiers S/M/L by config rules. Claude concurrency cap owner-set, default 2.
- Harnesses: Claude, Codex, Qwen required; Google medium. Per-harness `subscription|apiKey|off`; subscription = single-user setups only (owner testing, D19), multi-user = API keys. Quota out → wait + announced substitution.
- Agents: Docker only, egress allowlist, no host shell; host work via pinned broker scripts; GPU game captures only on dedicated secret-free worker.
- Remote access: Cloudflare Tunnel + Access + API JWT check. Board server components run only in Docker (D20); worker on the host until Phase 3/4.
- Status: Phases 1, 2, 2B (B1–B8) built (B7b token file = D13, B8 step merge guard = D14); web UX stages UX1 (decision trust), UX2 (phone Focus, section conflict compare) and UX3 (live push, elapsed time, desktop split inbox + Focus) built; board server in Docker behind the tunnel (BD1) built; Phase 3 stage P3-1a (agent isolation: hardened profile, internal network, egress proxy = D21) built; P3-1b (host executors and `--unsafe` removed: stub and Docker are the only modes) built; P3-1c (real DB password in `~/.aiboard/db-password`, D22) built; P3-2 (per-role built-in tool allowlist, `Harness:Auth` one person per subscription, untrusted sections; D23) built; P3-a, P3-c, R1 isolation and the scratch test DB (`scripts/test-db.ps1`; tests use `aiboard_test` by default, live needs `TASKBOARD_TEST_ALLOW_LIVE_DB=1`) built; Grafana admin password from a file (P3-5; the owner applies it to the running Grafana with `scripts/grafana-password.ps1 ensure`, then `up`) built; P3-b (model gateway = the only route to Anthropic, run tokens, host login removed, D24) built and proven with a real Haiku step; P3-3 (tool gateway, web reader, SearXNG; web tools for untrusted steps in an isolated workspace; D25; V42) built and proven with a real Haiku step (live fetch + search); P3-4 (research states, `researcher` role, `readsUntrusted`, Web sources panel, `RedTeamTests` exit harness; D26) built, so Phase 3 is built (exit table in docs/Roadmap.md; live cards in spikes/p3-4/results.md); P3-6 (one internal slot network per agent container, 16 in compose, so agents cannot reach each other; D21 update) built; open: Codex gateway, real Codex/Qwen cards after 2026-12-13, registries and OpenAI reachable from every agent (D24), host broker, Phase 0 spike rows. Phase 4 started: P4-1a (worker registry: `worker` table, heartbeat on the lease renewal, Workers screen, startup container sweep; display only, the claim lease alone decides takeover) built; the kill-a-worker exit row is proven by `KillWorkerProofTests` (spikes/p4-1a/results.md; ~120 s resume); P4-3 (quota out: `onQuotaOut`, Wait card, per-provider hold, one-run substitution; V44) built; P4-2 (capability matching: `requires` on roles/states, worker capabilities from tags + probes, `ISelectionGate` chain, "waiting for a worker with ..."; V45) built; P4-4 (resource leases in the database: Claude cap 2, Codex 1 per login, local model 1, GPU 1 with an outside-use signal, all configurable, V46; D27; the lease stays 2 minutes, P4-1b dropped) built. Per-row status: docs/Roadmap.md. Everything below describes the existing implementation until replaced.

## v1 Success Target
A single founder/operator can place a card in a "Ready for" column on their kanban board, run a CLI command, and the system will autonomously execute the appropriate agent, update the card, and move it to the next state — pausing at manual approval gates for human confirmation.

## v1 Scope

### In Scope
- Full end-to-end pipeline from Backlog to Done (including automated merge)
- Multi-step agent execution within states (e.g., implement → code review)
- Senior Engineer, QA, Implementer, Code Reviewer, Gate Checker, Estimator, and Merge Resolver roles
- Manual approval gates at Designed and Tested
- Board abstraction (`ITaskBoardClient`); the Postgres board (`BoardProvider=db`, default) is the only board. GitHub is only a git remote
- Working state is the card's live claim, shown as "Agent working"; the card stays in its stage column (no working columns)
- Human-in-the-loop via Questions holding columns
- Direct CLI invocation (`--mode agent --card-id N`) and polling mode (`--mode polling`)
- Git worktree isolation for agent execution
- Gate checks after design, implementation, and test steps
- Optional specialist-reviewer steps triggered by gate checks
- Blocking dependencies between tickets; blocked cards are skipped/refused until blockers are satisfied
- Multi-agent candidate evaluation: parallel candidate branches per step with evaluator-selected promotion
- Single active project per worker process (`DbBoard:Project`); run data keyed by project id, so multiple projects share one Postgres instance

### Out of Scope (v1)
- SLA timers / retry policies
- State replay
- Mission Control dashboard
- Complex RBAC
- Autonomous production deployment

## Pipelines
`workflow.steps.json` (API default): Backlog → [Ready for Research → Research Review, optional] → Ready for Design → Designed → Ready for Contract → Contract Review → Steps ⇄ Step Review → Ready for Code Review → Tested → Approved → Done (+ holding columns). See systemPatterns.md → Step loop.

`workflow.classic.json`:
| # | State | Role(s) | Gate Type |
|---|-------|---------|-----------|
| 1 | Backlog | — | Manual entry |
| 2 | Ready for Design | Senior Engineer + Estimator (4 steps + optional specialist reviews) | agent_run |
| 3 | Design Questions | — | Holding (NEEDS_INFO) |
| 4 | Designed | — | Manual gate |
| 5 | Ready for Tasking | Senior Engineer (story decomposition + best-guess estimates) | agent_run |
| 6 | Waiting for Tasks | — | holding (event-driven via completeParentIfReady) |
| 7 | Ready for Implementation | Implementer + Code Reviewer (2 steps + optional specialist reviews) | agent_run |
| 8 | Implementation Questions | — | Holding (NEEDS_INFO) |
| 9 | Ready for Test | QA + Doc Updater (2 steps + optional specialist reviews) | agent_run |
| 10 | Tested | — | Manual gate |
| 11 | Approved | — | system_merge |
| 12 | Done | — | Terminal |
| 13 | Error | — | Holding |

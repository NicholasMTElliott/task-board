# Project Brief: AI Kanban Agent Orchestrator

## Purpose
Turn the project's own Postgres-backed kanban board into an asynchronous, state-driven control plane where autonomous AI agents act as specialized SDLC roles (Senior Engineer, QA), automatically progressing tickets through a structured pipeline.

## Direction (in progress, phases tracked in docs/Roadmap.md)
Target: self-hosted web board (React+TS UI, C# ASP.NET Core API, Postgres + artifact store) + leased worker pool running agents in hardened Docker. Owner decisions: docs/Decisions.md.
- Hierarchy Epic → Story (parallel) → Task (serial) → Step → Attempt. One commit per step; harness-verified evidence (image/video/md/diff) per step.
- Approval mode per task: Checkpoints (flagged steps + task end; default) | Every step.
- Backlog→Ready = owner approval only.
- Tiers S/M/L by config rules. Claude concurrency cap owner-set, default 2.
- Harnesses: Claude, Codex, Qwen required; Google medium. Subscription auth preferred; per-harness `subscription|apiKey|off`. Quota out → wait + announced substitution.
- Agents: Docker only, egress allowlist, no host shell; host work via pinned broker scripts; GPU game captures only on dedicated secret-free worker.
- Remote access: Cloudflare Tunnel + Access + API JWT check.
- Current phase: 0 (auth/sandbox spikes). Everything below describes the existing implementation until replaced.

## v1 Success Target
A single founder/operator can place a card in a "Ready for" column on their kanban board, run a CLI command, and the system will autonomously execute the appropriate agent, update the card, and move it to the next state — pausing at manual approval gates for human confirmation.

## v1 Scope

### In Scope
- Full end-to-end pipeline from Backlog to Done (including automated merge)
- Multi-step agent execution within states (e.g., implement → code review)
- Senior Engineer, QA, Implementer, Code Reviewer, Gate Checker, Estimator, and Merge Resolver roles
- Manual approval gates at Designed and Tested
- Board abstraction (`ITaskBoardClient`); the Postgres board (`BoardProvider=db`, default) is the only board. GitHub is only a git remote
- IN_PROGRESS transitions (card moves to "X-ing" column while agent works)
- Human-in-the-loop via Questions holding columns
- Direct CLI invocation (`--mode agent --card-id N`) and polling mode (`--mode polling`)
- Git worktree isolation for agent execution
- Gate checks after design, implementation, and test steps
- Optional specialist-reviewer steps triggered by gate checks
- Blocking dependencies between tickets; blocked cards are skipped/refused until blockers are satisfied
- Multi-agent candidate evaluation: parallel candidate branches per step with evaluator-selected promotion
- Single active project per worker process (`DbBoard:Project`); multi-tenant DB partitioning lets multiple projects share one Postgres instance

### Out of Scope (v1)
- SLA timers / retry policies
- State replay
- Mission Control dashboard
- Complex RBAC
- Autonomous production deployment

## Pipelines
`workflow.steps.json` (API default): Backlog → Ready for Design → Designed → Ready for Contract → Contract Review → Steps ⇄ Step Review → Ready for Code Review → Tested → Approved → Done (+ in-progress and holding columns). See systemPatterns.md → Step loop.

`workflow.classic.json`:
| # | State | Role(s) | Gate Type |
|---|-------|---------|-----------|
| 1 | Backlog | — | Manual entry |
| 2 | Ready for Design | Senior Engineer + Estimator (4 steps + optional specialist reviews) | agent_run |
| 3 | Designing | — | In-progress |
| 4 | Design Questions | — | Holding (NEEDS_INFO) |
| 5 | Designed | — | Manual gate |
| 6 | Ready for Tasking | Senior Engineer (story decomposition + best-guess estimates) | agent_run |
| 7 | Tasking | — | In-progress |
| 8 | Waiting for Tasks | — | holding (event-driven via completeParentIfReady) |
| 9 | Ready for Implementation | Implementer + Code Reviewer (2 steps + optional specialist reviews) | agent_run |
| 10 | Implementing | — | In-progress |
| 11 | Implementation Questions | — | Holding (NEEDS_INFO) |
| 12 | Ready for Test | QA + Doc Updater (2 steps + optional specialist reviews) | agent_run |
| 13 | Testing | — | In-progress |
| 14 | Tested | — | Manual gate |
| 15 | Approved | — | system_merge |
| 16 | Merging | — | In-progress |
| 17 | Done | — | Terminal |
| 18 | Error | — | Holding |

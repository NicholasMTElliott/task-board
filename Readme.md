# AI Kanban Agent Orchestrator

An autonomous, state-driven multi-agent workflow system built on top of a kanban board.

This project runs its own Postgres-backed web board as an asynchronous control plane where AI agents act as specialized SDLC roles (Senior Engineer, Implementer, Code Reviewer, QA, Gate Checker, Estimator, Merge Resolver), automatically progressing tickets through a structured pipeline.

The board is the human-facing surface.
The orchestrator is the automation brain.
Agents execute work in isolated git worktrees.

> **Direction (2026-12).** The project is building a pool of sandboxed agent workers around its own web board. See [docs/Roadmap.md](docs/Roadmap.md). The sections below describe the current implementation.

---

## Documentation Index

| Doc | What it covers |
|---|---|
| [QUICKSTART.md](QUICKSTART.md) | From a source clone to a board where an agent moves a card: `pwsh scripts/start.ps1`, options, stopping, troubleshooting |
| [docs/Roadmap.md](docs/Roadmap.md) | Where the project is going: web board, step-level evidence, worker pool, phases with proof |
| [docs/Decisions.md](docs/Decisions.md) | Owner decisions log, one line each |
| [docs/reviews/2026-12-07-ux-review.md](docs/reviews/2026-12-07-ux-review.md) | Independent UX review of the web board (ranked problems, step-card and home designs, theme options) and what was adopted |
| [docs/reviews/2026-12-08-ux-review.md](docs/reviews/2026-12-08-ux-review.md) | Board-native UX re-review after Phase 2B: what our own data makes possible, ranked problems, inbox + Focus layout, delivery order |
| [docs/reviews/2026-12-08-phone-ux-review.md](docs/reviews/2026-12-08-phone-ux-review.md) | Phone review after UX1 (29-screen phone tour): screen-by-screen findings, phone Focus wireframes, ranked changes for UX2 |
| [docs/WebBoard.md](docs/WebBoard.md) | The web board: DB board tables, API with Cloudflare Access checks, React UI, the step plan/check/accept flow, the database password (file, rotate, recover), the caps on how many agents run at once (Claude, Codex, local model, GPU), Playwright UX tests; run locally and publish |
| [docs/ToolServices.md](docs/ToolServices.md) | Web tools for research agents: the tool gateway, web reader and SearXNG, one call step by step, provenance and budgets, the isolated workspace, setup, what it does not protect against |
| [docs/CardTypesAndGeneration.md](docs/CardTypesAndGeneration.md) | Card types (labels vs. fields), child generation, dependency front matter |
| [docs/CandidateEvaluation.md](docs/CandidateEvaluation.md) | Running several agents per step and picking a winner |
| [docs/RerunRedesign.md](docs/RerunRedesign.md) | Deterministic re-run cache and description-as-state design |
| [docs/DockerSandbox.md](docs/DockerSandbox.md) | Claude CLI sandbox: build, enable, verify; network isolation, egress proxy allowlist, the model gateway (setup token, run tokens), limits |
| [docs/CodexSandbox.md](docs/CodexSandbox.md) | Codex CLI sandbox setup |
| [docs/ClaudeQwenSandbox.md](docs/ClaudeQwenSandbox.md) | Claude CLI pointed at local Qwen |
| [docs/ProjectOverlays.md](docs/ProjectOverlays.md) | Adding project tooling to sandbox images |
| [docs/CliVersionTesting.md](docs/CliVersionTesting.md) | CLI version pinning and parser corpus tests |
| [docs/plans/](docs/plans/) | Stage plans for Phase 2B, the web UX stages (UX1 decision trust, UX2 phone Focus, UX3 live updates and the desktop split inbox), BD1 (the board server in Docker, published through a Cloudflare Tunnel), the Phase 3 research agent and tool services plan, P3-1 (agent isolation: internal network, egress proxy, hardened containers), P3-1b (removing the host executors), P3-2 (built-in tool allowlist per role, one person per subscription, untrusted sections), P3-b (the model gateway: Claude's only route to Anthropic), P3-3 (the tool gateway, web reader and SearXNG), and P3-4 (the research role, the red-team exit harness and the Phase 3 close-out), and P3-6 (slot networks: one internal network per agent container), P4 (the worker pool), P4-1a (the worker registry and the Workers screen), P4-3 (quota out: the Wait card, per-provider selection gating, `onQuotaOut`, the owner's one-run choice), P4-2 (capability matching: `requires` on roles and states, worker capabilities, "waiting for a worker with ..."), P4-4 (exclusive resources and concurrency caps in the database: the Claude cap, Codex per login, the local-LLM slot, the GPU and its outside-use signal) and P4-5 (capture checks and CI checks: a check catalog the agent is told about, container checks that render game stills on the CPU as server evidence, CI checks that read a trusted workflow's result for the step's commit; it replaces the superseded remote-worker plan and the GPU broker) |

---

## Vision

Use a Kanban board as an orchestration layer for autonomous AI agents.

A ticket moves into a "Ready for" state -> a specific AI role is triggered -> the agent does the work -> transitions the ticket to the next state -> optionally waits for human approval -> continues.

The board becomes:
- Human review surface
- Approval gate
- Planning document repository
- Workflow trigger engine

The orchestrator becomes:
- State machine
- Agent runtime
- Safety layer

---

## Core Principles

1. The kanban board is the human UI.
2. All planning text lives on the card/issue.
3. Agents are stateless and run in isolated git worktrees.
4. State transitions are deterministic.
5. Human approval is first-class.
6. Infrastructure cost approaches zero at idle.

---

## Architecture

```
Execution modes (every mode needs DbBoard:Project and Database:ConnectionString;
--board-id defaults to DbBoard:Project and a different value is refused):
  --mode agent --card-id N                    (direct, single card)
  --mode polling                              (automatic, priority-sorted pickup; the database wakes the worker on card moves)
  --mode metrics [--card-id N | --since 7d]   (operational metrics report)
  --mode validation                           (read-only workflow check: static rules, prompt files, Docker images)
  --mode diagnose --card-id N                 (explain why a card isn't being picked up)

AgentRunner flow (agent_run states):
  Fetch card → claim it in place (2-minute lease, renewed while it runs; the card stays in its column)
  → create git worktree, resolve cross-references
  → write task files + comments file
  → [optional] create Docker container session (ISessionableAgentExecutor)
  → execute steps sequentially; each step routed through session (docker exec) or direct executor
  → optional gate check (lightweight Haiku validation) — also routed through session
  → optional specialist reviews — also routed through session
  → dispose session (docker stop + docker rm)
  → post-process: write step events, handle git, move to outcome column

StepLoopRunner flow (step_loop states): one attempt per pickup; see docs/WebBoard.md

MergeRunner flow (system_merge states):
  Fetch card → find work branch → merge to main (--no-ff)
  → on conflict: abort + transition to MERGE_CONFLICT target
  → on success: push, cleanup branch, move to Done

CompletionRunner flow (children_complete states):
  Poll child cards → check all reached terminal state → move parent to Done

Event-driven parent completion (completeParentIfReady):
  Child task reaches Done → check parent's siblings → all done? → transition parent to Done
```

---

## Board Structure (`workflow.steps.json`)

The web board's columns come from the workflow file. `workflow.steps.json` is the step-loop workflow and the API default. `workflow.classic.json` is the older design → implement → test pipeline on the same board.

| # | Column | Role(s) | Gate Type |
|---|--------|---------|-----------|
| 1 | Backlog | -- | Manual entry |
| 2 | Ready for Research | Researcher (untrusted step, web tools) | agent_run |
| 3 | Research Review | -- | Manual gate |
| 4 | Ready for Design | Senior Engineer | agent_run |
| 5 | Design Questions | -- | Holding (NEEDS_INFO) |
| 6 | Designed | -- | Manual gate |
| 7 | Ready for Contract | Senior Engineer (writes the step contract) | agent_run |
| 8 | Contract Review | -- | Manual gate |
| 9 | Steps | Implementer (one step per pickup) | step_loop |
| 10 | Step Review | -- | Manual gate |
| 11 | Ready for Code Review | Code Reviewer | agent_run |
| 12 | Review Questions | -- | Holding (NEEDS_INFO) |
| 13 | Tested | -- | Manual gate |
| 14 | Approved | -- | system_merge |
| 15 | Done | -- | Terminal |
| 16 | Error | -- | Holding |

Research is optional: from Backlog the owner chooses **Start research** or goes straight to **Send to design**. See [docs/ToolServices.md](docs/ToolServices.md), "Research cards".

---

## Roles

| Role | Model | Purpose |
|------|-------|---------|
| `researcher` | claude-sonnet-4-6 | Research from the web (`workflow.steps.json`): `web_search` and `web_fetch` only, `Read`/`Grep`/`Glob`, untrusted step |
| `senior_engineer` | claude-opus-4-6 | Design pipeline (3 steps: review related tickets, create design, review conflicts) |
| `implementer` | claude-sonnet-4-6 | Code implementation (uses senior_engineer system prompt) |
| `code_reviewer` | claude-sonnet-4-6 | Post-implementation code review |
| `qa` | claude-opus-4-6 | Test validation |
| `gate_checker` | claude-haiku-4-5-20251001 | Lightweight gate checks after design, implementation, and test |
| `estimator` | claude-haiku-4-5-20251001 | Ticket estimation (design step 4, calibration-based sizing) |
| `specialist_reviewer` | claude-sonnet-4-6 | On-demand specialist reviews requested by gate checks |
| `senior_specialist_reviewer` | claude-opus-4-6 | High-stakes specialist reviews (legal, compliance, privacy) |
| `merge_resolver` | claude-sonnet-4-6 | Merge conflict resolution |

---

## How It Works

1. Operator creates a card on the web board in **Backlog**. Cards carry a type (`story`, `task`, `bug`) as a label or field.
2. Operator writes requirements/scope and moves card to **Ready for Design**.
3. Operator runs `aiboard --mode agent --card-id 3 --workspace .` (or `--mode polling` for automatic pickup).
4. Design runs 4 steps: review related tickets -> create technical design -> review for cross-ticket conflicts -> estimate ticket size. Gate check validates output and may trigger optional specialist reviews. Card moves to **Designed** with estimate written to board field. If the card has a parent story, the story's estimate is recalculated as the sum of its children.
5. Operator reviews design. **For user stories**, approves by moving to **Ready for Tasking**. **For tasks/bugs**, approves by moving to **Ready for Implementation**.
6. *(Stories only)* Tasking decomposes the story into child tasks. Each task inherits the story's priority, gets a best-guess estimate, and is placed in **Ready for Design**. The story moves to **Waiting for Tasks** and completes automatically when all child tasks reach **Done**.
7. Implementation runs 2 steps: implement code (Sonnet) -> code review (Sonnet). Gate check validates output and may trigger optional specialist reviews. Card moves to **Ready for Test**.
8. Test runs 2 steps: QA agent validates implementation -> documentation agent updates memory bank if needed. Gate check validates output (including doc updates) and may trigger optional specialist reviews. Moves to **Tested** on success.
9. Operator approves by moving to **Approved**. System auto-merges the PR branch and moves to **Done**.

If the agent needs more information, the card moves to a **Questions** column with questions posted as a comment. The operator answers and moves the card back to re-trigger.

On error, the card moves to **Error** with details posted as a comment.

---

## Agent Contract

Each agent returns structured JSON output:

```json
{
  "outcome": "COMPLETE | NEEDS_INFO | ERROR",
  "detail": "GitHub-flavored markdown summary",
  "questions": [
    {
      "question": "Which component should own the token check?",
      "header": "Auth",
      "context": "Both modules validate sessions today; the design doesn't say which wins.",
      "evidence": [{ "file": "auth-flow.png", "caption": "Current call path" }],
      "options": [
        { "label": "Auth module", "description": "Keep it next to login.", "pros": ["One place for auth"],
          "cons": ["Gateway can't reject early"], "ramifications": "Small change; gateway stays thin.", "recommended": true },
        { "label": "API gateway", "pros": ["Rejects bad tokens early"], "cons": ["Needs the signing keys"],
          "ramifications": "Gateway config grows; keys must be shared." }
      ]
    }
  ]
}
```

The orchestrator:
1. Records the `detail` as a run-log event on the card (one per step).
2. Transitions the card to the next column based on `outcome`.
3. Agents do NOT move cards directly -- the orchestrator controls all transitions.

---

## Workflow Configuration

File-based config (`workflow.classic.json` shown) maps columns to roles and transitions:

```json
{
  "states": {
    "Ready for Design": {
      "name": "Ready for Design",
      "gateType": "agent_run",
      "gitBehavior": "discard",
      "pipelineOrder": 1,
      "providerParams": { "effort": "max" },
      "steps": [
        { "name": "review_related_tickets", "role": "senior_engineer", "taskPromptFile": "prompts/states/steps/review_related_tickets.md" },
        { "name": "create_design", "role": "senior_engineer", "taskPromptFile": "prompts/states/ready_for_design.md", "section": "design" },
        { "name": "review_design_conflicts", "role": "senior_engineer", "taskPromptFile": "prompts/states/steps/review_design_conflicts.md" },
        { "name": "estimate_ticket", "role": "estimator", "taskPromptFile": "prompts/states/steps/estimate_ticket.md" }
      ],
      "gateCheck": {
        "role": "gate_checker",
        "taskPromptFile": "prompts/gates/post_design.md"
      },
      "transitions": {
        "COMPLETE": [
          { "type": "moveToColumn", "value": "Designed" },
          { "type": "setField", "field": "estimate", "value": "{{estimation}}" }
        ],
        "NEEDS_INFO": "Design Questions",
        "ERROR": "Error",
        "GATE_FAIL": "Ready for Design"
      }
    }
  },
  "roles": {
    "senior_engineer": {
      "model": "claude-opus-4-6",
      "systemPromptFile": "prompts/senior_engineer.md"
    }
  },
  "polling": {
    "priorityOrder": ["P0", "P1", "P2"]
  },
  "estimation": {
    "calibrationTicketId": "34",
    "calibrationSize": 1,
    "scale": [1, 2, 4, 8]
  },
  "dependencyPolicy": {
    "enabled": false,
    "enforcedStates": ["Ready for Implementation", "Ready for Test", "Approved"],
    "satisfiedColumns": ["Done"],
    "commentOnBlocked": true
  },
  "cardTypes": {
    "story": { "name": "User Story", "allowedChildren": ["task"] },
    "task": { "name": "Task", "allowedChildren": [] }
  }
}
```

- `steps` array defines sequential agent invocations within a state (each with its own role and prompt). A step's output is stored as a card section keyed by its `section` (default: its name); `reads` lists the sections it sees and is cached on (see [docs/RerunRedesign.md](docs/RerunRedesign.md))
- `gateCheck` runs a lightweight agent after all steps complete to validate output
- `providerParams` passes executor-specific flags (e.g., `effort` for Claude CLI)
- `gitBehavior`: `discard` (design/test/tasking), `commit_and_push` (implementation)
- `taskPromptFile` / `systemPromptFile` point to markdown files under `prompts/`
- `pipelineOrder` determines polling priority (higher = picked first)
- `transitions` values can be a string (column name) or an array of actions (`moveToColumn`, `setField`, `updateParentSum`)
- `estimation` configures calibration-based ticket sizing (scale, calibration ticket, board field)
- `dependencyPolicy` enables blocking dependencies. When enabled, polling skips blocked cards and direct agent/merge runs refuse them until blockers are in `satisfiedColumns` (or closed when the provider exposes only issue state)
- `cardTypes` defines card type hierarchy for child task generation (e.g., stories → tasks). A card's type, priority and estimate are columns (`card_type`, `priority`, `estimate`), not labels or free-form fields; `type:*` labels are refused. Filter on a type with a `field` filter on `type`; `setField`, `copyFields` and `setFields` route the names `type`, `priority` and `estimate` to their columns
- `generationConfig` on a step specifies child ticket creation: `targetType`, `targetColumn`, `linkToParent`, `copyFields` (fields to inherit from parent, e.g., priority), `setFields` (literal field→value map applied to the new card — useful for putting children into a specific pipeline stage, e.g. `{"Type": "Task", "Activity": "Design"}`; wins over `copyFields` on key collision)
- `updateParentSum` transition action recalculates a parent card's field as the sum of its children's values (used for estimate rollup)

See [docs/CardTypesAndGeneration.md](docs/CardTypesAndGeneration.md) for a walkthrough of card types as a column, `generationConfig.setFields`, and dependency front matter on generated tickets.

---

## Tech Stack

| Layer | Technology |
|-------|------------|
| Board | Postgres-backed web board: React UI, ASP.NET Core API, `DbTaskBoardClient` behind `ITaskBoardClient` |
| Orchestrator | C# / .NET 10 |
| Agent executors | Three Docker implementations behind `IAgentExecutor` (`docker-claude-cli`, `docker-codex`, `docker-claude-qwen`) plus the stub. Agents run only in Docker; `claude-cli` is an alias of `docker-claude-cli`. See [Agent.md §7](Agent.md) for the full provider table, or per-sandbox how-tos: [docs/DockerSandbox.md](docs/DockerSandbox.md), [docs/CodexSandbox.md](docs/CodexSandbox.md), [docs/ClaudeQwenSandbox.md](docs/ClaudeQwenSandbox.md) |
| Multi-agent candidate evaluation | `CandidateExecutor` — opt-in per step. Runs N agents in parallel against the same task, an evaluator picks a winner, the winner's branch is promoted, and per-(role, provider) win-rate + quality-score + cost / token / structurer-fallback / evaluator-reliability / re-run-fast-path-hit metrics accumulate. See [docs/CandidateEvaluation.md](docs/CandidateEvaluation.md) |
| Resource leases (concurrency caps) | `resource` / `resource_lease` in Postgres, taken by `ResourceLeasingExecutor` around every executor call (so the step loop is covered). Caps: the Claude login (default 2), the Codex login (1), the local model (1 per host), the GPU (1 per host, with an outside-use signal); all configurable under `Resources:*`. They hold across worker processes, and a killed holder frees its slot when its lease runs out. The old `ResourcePool` config is a deprecated alias. See [Agent.md §10.3](Agent.md). |
| Agent sandbox image (Claude) | `docker/agent-sandbox/Dockerfile` — node:22-slim + Claude CLI + git + ripgrep; `aiboard-agent-sandbox:latest` |
| Agent sandbox image (Codex) | `docker/codex-sandbox/Dockerfile` — node:22-slim + Codex CLI + git + ripgrep; `aiboard-codex-sandbox:latest` |
| Git isolation | Git worktrees (`GitWorkspaceManager`) |
| Task files | `.aiboard/tasks/{id}.md` (ephemeral, gitignored) |

---

## For LLM coding agents

If you're an AI coding agent configuring this system, read **[Agent.md](Agent.md)** first. It covers the architecture, the JSON schemas for `appsettings.json` and `workflow.*.json`, every agent executor and model with pros/cons and when-to-use guidance, the role catalog, and multi-agent candidate evaluation.

Start with [QUICKSTART.md](QUICKSTART.md); [docs/WebBoard.md](docs/WebBoard.md) explains the board, API and worker in depth.

---

## Quick Start

### One command

Needs PowerShell 7.4+, Docker (running), the .NET 10 SDK, Node 22+ and git. Full walkthrough: [QUICKSTART.md](QUICKSTART.md).

```powershell
pwsh scripts/start.ps1 -Workspace C:\code\your-repo
```

It starts Postgres and applies migrations, builds the UI, API and worker, creates the board project for the repo (`--mode init`), starts the API on `127.0.0.1:5080` and a polling worker with the stub agent, and prints the dev-login link. Add `-Executor docker-claude-cli` for real Claude runs. Ctrl+C once lets the worker finish its card. Without `-Workspace` you get the board and no agents.

By hand (what the script does): `docker compose up -d --wait postgres`, `pwsh scripts/db-password.ps1 ensure`, `docker compose run --rm migrate`, then the steps in [docs/WebBoard.md](docs/WebBoard.md).

### Build the agent sandbox image (optional)

Only needed if using Docker-based agent execution. See [docs/DockerSandbox.md](docs/DockerSandbox.md) for the full enable-and-verify how-to.

```powershell
.\scripts\build-sandbox.ps1
```

Or via docker compose:

```powershell
docker compose --profile build up agent-sandbox
```

Build args: `-BaseImage`, `-AgentUid`, `-AgentGid`, `-ClaudeCliVersion`, `-Tag`, `-NoCache`.

To run real agents, set `AgentExecutor=docker-claude-cli`. The default (`stub`) runs no agent. There is no mode that runs an agent CLI on the host.

For dependency-heavy projects on Docker Desktop Windows, opt into Docker named-volume overlays for hot cache directories so test runners do not traverse thousands of small files through the host bind mount:

```json
"DockerAgents": {
  "Claude": { "PerformanceVolumes": ["node_modules", ".pnpm-store"] }
}
```

`PerformanceVolumes` is available on all Docker agents. Use it only for reproducible dependency/cache paths, not source or commit-required build outputs.

### Build the Codex sandbox image (recommended, for sandboxed Codex)

A separate sandbox wraps the OpenAI Codex CLI for sandboxed use against a real codebase. Filesystem isolation is provided by Docker, so the agent runs with `--yolo` by default — fast, autonomous, and contained. See [docs/CodexSandbox.md](docs/CodexSandbox.md) for the full setup.

```powershell
.\scripts\build-codex-sandbox.ps1
```

Registered in every Docker mode (any `AgentExecutor` of `docker-claude-cli`, `docker-codex` or `docker-claude-qwen`). Provider key `docker-codex`. The old host `codex` provider is gone: change roles that name `codex` to `docker-codex`.

### Use the Claude CLI against the local Qwen server (optional, for schema-enforced local runs)

The local-Qwen executor, `docker-claude-qwen`, runs the regular Claude CLI in the same `aiboard-agent-sandbox` image but redirected to the local llama.cpp proxy via `ANTHROPIC_BASE_URL`. Headline benefit: server-side `--json-schema` enforcement — the proxy translates the schema to a tool-call constraint that llama.cpp enforces during generation. Useful when output reliability matters (e.g. the candidate-evaluation evaluator). See [docs/ClaudeQwenSandbox.md](docs/ClaudeQwenSandbox.md).

```powershell
$env:AgentExecutor = "docker-claude-qwen"
```

### Add project-specific tooling to the sandbox (optional)

If your project's agent work needs a runtime that the upstream sandbox doesn't ship (a game engine, a JVM, a specific compiler, etc.), don't fork the upstream `Dockerfile`. Overlay it: a tiny `FROM aiboard-X-sandbox:latest` Dockerfile in your project repo, retag, and point `DockerAgents:*:ImageName` at the new tag. See [docs/ProjectOverlays.md](docs/ProjectOverlays.md) for the pattern, build-script template, and a worked Godot example.

No separate image build needed — reuses the Claude sandbox built above.
### Run an agent on a card

```powershell
$env:DbBoard__Project = "my-project"   # or pass --project my-project
$env:Database__ConnectionString = "Host=localhost;Port=5432;Database=aiboard;Username=aiboard"   # no password: it comes from ~/.aiboard/db-password (scripts/db-password.ps1 ensure creates it)
$env:WorkflowConfigPath = "./workflow.steps.json"

# Single card
dotnet run --project lambda/src/TaskBoard.Worker -- --mode agent --card-id 3 --workspace .

# Polling (auto-pickup highest priority card from trigger columns)
dotnet run --project lambda/src/TaskBoard.Worker -- --mode polling --workspace .

# Metrics report (all time / last 7 days / single card)
dotnet run --project lambda/src/TaskBoard.Worker -- --mode metrics
dotnet run --project lambda/src/TaskBoard.Worker -- --mode metrics --since 7d
dotnet run --project lambda/src/TaskBoard.Worker -- --mode metrics --card-id 3
```

### Graceful shutdown (polling mode)

Press **Ctrl+C once** to request a graceful shutdown — the runner finishes the current card and exits cleanly.
Press **Ctrl+C twice** to force quit immediately (the card stays in its column; it runs again once its 2-minute lease expires).

---

## Safety Model

- **Agents run only in Docker.** The providers are `docker-claude-cli` (alias `claude-cli`), `docker-codex` and `docker-claude-qwen`. The agent runs inside a hardened container (non-root, no capabilities, read-only root filesystem, memory/CPU/process limits) with a read-only base `.git` and no host filesystem access beyond the worktree.
- **No network except two controlled exits; no Docker socket.** Each agent container is alone on its own internal slot network (`aiboard-slot-01` to `-16`), so agents cannot reach each other. Claude reaches Anthropic only through the `model-gw` model gateway: the container holds a signed per-run token, never your Claude login or token, and the gateway forwards only `POST /v1/messages` with custom tools. Everything else leaves through the `egress-proxy` service: OpenAI and the npm, NuGet and PyPI registries by default, more hosts in `~/.aiboard/egress/allowlist.txt`. The host, Postgres, the board API and the other stacks are unreachable. Still open: data can leave through OpenAI or a package registry (D21, D24). See [docs/DockerSandbox.md](docs/DockerSandbox.md), "Network and limits" and "Model gateway".
- Agents cannot transition state directly -- the orchestrator validates all transitions.
- Manual approval gates block progression until a human moves the card.
- Automated gate checks (Haiku) validate agent output before state transitions.
- Agent execution happens in isolated git worktrees; the main repo is never modified.
- System merge includes conflict detection with retry logic (max 3 attempts).
- All agent output is written as run-log events per step (`card_event`; a re-run adds new events, nothing is upserted over earlier output).

---

## Several projects, one database

Multiple projects can share one Postgres instance without conflicting. The run tables (`agent_run`, `step_result`, `card_dependency_wait`) carry a `project_id` column (the board project id, a foreign key to `board_project` that cascades on delete); metrics views project it; stores filter on it.

The key is `DbBoard:Project`, resolved at startup. A missing or invalid value fails startup with a diagnostic naming the key. Each worker process runs one project: to run two projects against one DB, run two processes with different `.aiboard/` configs.

Docker container names embed an 8-char project hash (`aiboard-{hash}-{cardId}-…`) so the orphan reaper only touches one project's containers.

---

## Cost Strategy

Idle cost: $0. Costs scale only when an agent executes (LLM tokens are the primary cost driver).

---

## Future Expansion

- PR creation automation
- SLA timers / retry policies
- Visual dashboard

---

## Non-Goals (v1)

- Full CMS for workflow editing
- Autonomous production deployment
- Complex RBAC
- Multi-repo orchestration

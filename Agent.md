# Agent.md — LLM operator's guide to AI Board

This file is the **single source of truth** an LLM coding agent should consume to understand AI Board, configure a new project, and choose the right executor + model + role + workflow shape for the work at hand. Read it end-to-end once; subsequent edits to `appsettings.json` or `workflow.*.json` should be informed by it without going back to the source code.

---

## 1. What AI Board is

AI Board turns its own Postgres-backed Kanban board (web UI + API) into an asynchronous control plane for autonomous AI agents. A card moves into a **"Ready for X"** column → the orchestrator picks it up → invokes a specific AI role with the card's context → agent posts results back as a comment + (optionally) commits code in an isolated git worktree → orchestrator transitions the card to the next column based on the structured `outcome` the agent returned. Manual approval gates are first-class — the system pauses at human-readable columns until a person drags the card forward.

**Core invariants the orchestrator enforces:**

- The board is the only human UI. All planning lives on the card.
- Agents are stateless. Each invocation gets a fresh git worktree; the main repo working tree is never modified.
- State transitions are deterministic. Agents return `{outcome: COMPLETE|NEEDS_INFO|ERROR}` and the orchestrator decides which column the card moves to.
- Agents do NOT do git writes. The orchestrator commits + pushes after the agent exits (Docker enforces this with a read-only `.git` mount; non-Docker enforces it via prompt policy).
- Cost approaches zero at idle. Spend scales only with active steps.

**Execution modes** (CLI flags):

- `--mode agent --card-id N` — process one card directly
- `--mode polling` — watch the trigger columns, pick the highest-priority card automatically; the database wakes the worker the moment a card moves
- `--mode metrics [--card-id N | --since 7d]` — read-only metrics report
- `--mode validation` — read-only check of the workflow config (static rules, prompt files, Docker images)
- `--mode diagnose --card-id N` — read-only explanation of why a card isn't being picked up

Every mode needs `DbBoard:Project` and `Database:ConnectionString`. `--board-id` defaults to `DbBoard:Project`; a different value is refused.

Press **Ctrl+C once** for graceful shutdown (finishes the current card); **twice** to force quit.

---

## 2. Architecture in one diagram

```
Postgres board (web UI + API, tables `board_*`)
        │
        ▼
ITaskBoardClient (DbTaskBoardClient)
        │
        ▼
PollingRunner / AgentRunner (the orchestrator)
        │
        ├─► GitWorkspaceManager.CreateWorktreeAsync         (isolated working dir)
        ├─► CrossReferenceResolver / ImageDownloader        (fill the workspace)
        ├─► TaskFileManager                                 (write .aiboard/tasks/{id}.md)
        ├─► AgentExecutorResolver.Resolve(role.Provider)    (pick the right executor)
        │   ├─► DockerClaudeAgentExecutor                   (docker-claude-cli, and the claude-cli alias)
        │   ├─► DockerCodexAgentExecutor                    (docker-codex)
        │   ├─► DockerClaudeQwenAgentExecutor               (docker-claude-qwen → local Qwen)
        │   └─► StubAgentExecutor                           (agent stub for tests)
        ├─► CandidateExecutor                               (optional: parallel A/B + evaluator)
        ├─► HandleGitBehaviorAsync                          (commit / push / discard)
        └─► IRunStore.SaveStepResultAsync                   (PostgreSQL row per step)
```

For a deeper drill-down see the `docs/` folder (narrative explanations of each subsystem).

---

## 3. The Agent Contract — what every agent must return

Every agent invocation produces structured JSON. Schema (loose form):

```json
{
  "outcome": "COMPLETE | NEEDS_INFO | ERROR",
  "detail": "GitHub-flavored markdown summary, posted as the step's comment on the card",
  "questions": [
    { "question": "What is the target component?", "recommendations": ["Auth module", "API gateway"] }
  ],
  "requestedSteps": ["security_audit", "performance_review"],
  "estimate": 4
}
```

Field semantics:

- `outcome` — required. The orchestrator routes the card based on this.
  - `COMPLETE` → state's `transitions.COMPLETE` action(s) fire (typically: move to next column).
  - `NEEDS_INFO` → state's `transitions.NEEDS_INFO` (typically: move to a "Questions" holding column; `questions[]` is posted as a comment for a human to answer).
  - `ERROR` → state's `transitions.ERROR` (typically: move to "Error" column with `detail` posted).
- `detail` — markdown. Recorded as a step event on the card (`card_event`, kind `step`), shown in the card history next to people's comments. Each run adds a new event.
- `questions[]` — only used when `outcome=NEEDS_INFO`. Each `recommendations[]` becomes a numbered option the human can pick from in their reply.
- `requestedSteps[]` — only meaningful from a `gate_checker` agent. Names of optional specialist-reviewer steps the gate wants to run (must match `optionalSteps[].name` for that state).
- `estimate` — only meaningful from the `estimator` role. An integer matching one of the values in `workflow.json → estimation.scale`. Persisted to `agent_run.estimate` and (via a `setField` transition action) written to the board's `Estimate` field.

The schema is enforced server-side when the executor supports it: Claude CLI's `--json-schema` flag or Codex's `--output-schema` (both reject malformed output at the wire).
**Outcome values are also normalized** — historical `SUCCESS` → `COMPLETE`, `QUESTIONS` → `NEEDS_INFO` for backward compat with older agent outputs.

---

## 4. Configuration files and their precedence

Local setup: `pwsh scripts/start.ps1 -Workspace <repo>` (see [QUICKSTART.md](QUICKSTART.md)). It runs `aiboard --mode init --project <slug> --workspace <repo>` to create the board project and write `DbBoard.Project` to `<repo>/.aiboard/appsettings.json`, then starts the API and a polling worker. By hand: [docs/WebBoard.md](docs/WebBoard.md).

Sources merge to produce the runtime configuration. **Later overrides earlier on key collision.**

1. **Worker binary directory**: `appsettings.json`, `appsettings.{Environment}.json`, `appsettings.user.json` (committed defaults, then machine-local).
2. **`./.aiboard/`** under the process working directory (not the `--workspace` repo): `appsettings.json`, then `appsettings.user.json`. Per-project config; wins over the binary directory. The tracked `.aiboard/appsettings.json` is guarded: it may set only `DbBoard:Project`, `DbBoard:ProjectName`, `PollIntervalSeconds` and `GitTimeoutSeconds`. Any other key stops startup with a message naming the file and key (a repository's agents can edit that file). Put other settings in `.aiboard/appsettings.user.json` (untracked) or the worker's own `appsettings.json`. The user file is held to the same allowlist whenever git tracks it or does not ignore it (and startup stops if the working directory is a git repository and git cannot say which); keep it in `.gitignore`. The worker itself never stages anything under `.aiboard/` in its commits, and restores a tracked `.aiboard/` file that an agent changed.
3. **`--config <path>`**: explicit override file (must exist).
4. **Environment variables**: standard .NET provider (e.g. `DbBoard__Project=my-project`).
5. **CLI flags**: highest precedence (`--card-id`, `--board-id`, `--mode`, `--workspace`, `--state`, `--since`).

The working directory's own `appsettings*.json` is not loaded (it belongs to whatever app lives there). Still open: a tracked `.aiboard/workflow.json` chooses roles, tools, prompts and check commands.

Edit the project's `.aiboard/` files, not the binary directory's `appsettings.json`: the project copy silently wins. Note that `.aiboard/` is found from where you launch the worker, so run it from the project root.

| Setting type | Where it belongs |
|---|---|
| Project key, workflow shape (states, roles, transitions) | `./.aiboard/` (project-local) |
| Personal LLM API keys / tokens | `appsettings.user.json` (machine-local, gitignored) |
| Security-relevant keys (`DockerAgents:*`, `Database:*`, `AgentExecutor`, gateways) | `./.aiboard/appsettings.user.json` (untracked and ignored) or the worker's own `appsettings.json`; never the tracked `.aiboard/appsettings.json` |

If the worker can't find a required value (e.g. `DbBoard:Project`), the failure message names the key to set. There are no silent defaults.

`WorkflowConfigPath` (and `--workflow-config`, `--config`, `--prompt-root`) resolve by their first character: a path starting with `.` is relative to the current working directory (`./workflow.steps.json`); an absolute path is used as is; anything else (including a bare `workflow.steps.json`) is relative to the worker executable directory, where the repo workflows are not copied. Shipped workflows: `workflow.steps.json` (step loop, the API default) and `workflow.classic.json` (design → implement → test).

---

## 5. `appsettings.json` schema (full reference)

Most operators will only edit a small subset of keys. A complete annotated example with every supported section:

```json
{
  // === Top-level selection ===
  "BoardProvider": "db",                         // db (default when unset); anything else is refused
  "AgentExecutor": "stub",                       // stub (default) | docker-claude-cli | docker-codex | docker-claude-qwen; see §7
  "WorkflowConfigPath": "./workflow.steps.json",

  // === Database (board tables, run + step tracking, metrics) — required ===
  "Database": {
    "ConnectionString": "Host=localhost;Port=5432;Database=aiboard;Username=aiboard",
    // The password is not here. It is read from Database:PasswordFile, else AIBOARD_DB_PASSWORD_FILE, else ~/.aiboard/db-password
    // (created by `pwsh scripts/db-password.ps1 ensure`). A `Password=` in the string wins, but keep it out of git and out of --db-connection.
    "PasswordFile": null
  },

  // === Board ===
  "DbBoard": {
    "Project": "my-project"                      // required; the project slug (also the --board-id default)
  },

  // project_id = the board project id — keys all run data so multiple projects can share one Postgres

  // === Agent executor configs ===

  // The ClaudeCli and CodexCli sections were removed with the host executors (P3-1b): a config that
  // still has any key under them fails at startup and names DockerAgents:Claude / DockerAgents:Codex.
  // Used in every Docker mode: `claude-cli` roles run as docker-claude-cli.
  "DockerAgents": {
    "Claude": {                                  // section: DockerAgents:Claude
      "ImageName": "aiboard-agent-sandbox:latest",
      "ContainerNamePrefix": "aiboard-run",
      "ReuseContainer": true,                    // session-reuse across steps (faster)
      "TimeoutSeconds": 7200,
      "InactivityTimeoutSeconds": 1200,
      "MaxBudgetUsd": 10.00,
      "MemoryLimit": "6g",                       // hardened profile (all Docker agents); blank/0 is a startup error
      "CpuLimit": "2",
      "PidsLimit": 1024,
      "TmpSize": "512m",                         // tmpfs at /tmp
      "HomeSize": "1g",                          // tmpfs at /home/agent (nothing baked there survives)
      "AgentUid": 1000, "AgentGid": 1000,        // owner of the tmpfs home; a numeric ContainerUser wins
      "ContainerUser": "",                       // empty = image default (never root)
      // Removed (P3-1, startup error if present): NetworkMode, MountHostDockerSocket,
      // HostDockerSocketPath, ContainerDockerSocketPath, GroupAdd. Agents always run on the internal
      // slot network (aiboard-slot-NN, one agent each) behind the egress proxy: docs/DockerSandbox.md -> Network and limits.
      "PromptMountPoint": "/mnt/aiboard/prompts",
      // Removed (P3-b, D24, startup error if present): TokenFile, CredentialPath, CredentialMountPoint. The container holds
      // no Claude login or token: it gets a signed run token for the model gateway (docs/DockerSandbox.md -> Model gateway).
      // The setup token lives in ~/.aiboard/claude.env (AIBOARD_CLAUDE_TOKEN_FILE), read only by the gateway.
      "AdditionalMounts": {},                    // operator mounts; ReadOnly: true required; docker.sock, /run, ~/.aiboard etc. refused
      "PerformanceVolumes": [],                  // opt-in named-volume overlays for hot dependency/cache dirs
      "PerformanceVolumeOwner": "agent:agent"    // owner applied on first volume init; empty disables chown
    },

    // Required when AgentExecutor=docker-claude-qwen OR a role uses provider=docker-claude-qwen
    "ClaudeQwen": {                              // section: DockerAgents:ClaudeQwen
      "ImageName": "aiboard-agent-sandbox:latest",   // reuses the Claude sandbox
      "ContainerNamePrefix": "aiboard-cq",
      "ProviderBaseUrl": "http://llama-server:8080", // NO /v1 suffix (Anthropic adapter appends it)
      "AuthToken": "local",
      "ModelName": "qwen3.6-35b-a3b",
      "MaxBudgetUsd": 50.00,
      "TimeoutSeconds": 7200,
      "InactivityTimeoutSeconds": 1200,
      "DisableAttributionHeader": true,          // keeps llama.cpp prefix cache warm
      "DisableNonessentialTraffic": true,        // suppresses telemetry pings to api.anthropic.com
      "PerformanceVolumes": [],
      "PerformanceVolumeOwner": "agent:agent"
    }
  },

  // === Runtime ===
  "WorktreeBasePath": null,                      // override the default {repo}-worktrees location
  "PollIntervalSeconds": 30,                     // polling mode: how often to scan the board

  // === Logging (standard .NET) ===
  "Logging": {
    "LogLevel": { "Default": "Information", "Microsoft": "Warning" }
  }
}
```

`StartupConfigValidator` flags inconsistencies before the host starts:
- **Errors (exit)**: `BoardProvider` other than `db`; missing `DbBoard:Project` or `Database:ConnectionString`.
- **Errors (exit)**: unsafe Docker `ContainerUser=root|0`; invalid `DockerAgents:*:PerformanceVolumes` paths (absolute paths, `..`, `.git`, workspace root).
- **Errors (exit)**: `AgentExecutor=codex` or a `codex` provider anywhere (`The host codex executor was removed (P3-1b). Use docker-codex.`); any key under `ClaudeCli` or `CodexCli`; `Unsafe` set to `true`, `1` or `yes`; an unrecognized `AgentExecutor` value; legacy `Docker` section in use (migrate to `DockerAgents:Claude`).
- **Warnings (continue)**: `AgentExecutor=claude-cli` (it means `docker-claude-cli`; change the value); `Unsafe` set to anything else (delete the key).
- Config env vars are unprefixed, so an ambient `UNSAFE` environment variable reaches the `Unsafe` check. Unset it.

`DockerAgents:*:PerformanceVolumes` is for hot, reproducible dependency/cache directories that should live on Docker's native Linux volume filesystem instead of the host worktree bind mount. Good examples: `node_modules`, `.pnpm-store`, `.gradle`, `target`, `.godot/imported`. Do not use it for source directories or generated artifacts that must be committed. Each path mounts as `/workspace/{path}` after the workspace bind mount, so it shadows that subdirectory. Volume names are deterministic per worktree/path and labeled `aiboard-perf=1`.

---

## 6. `workflow.*.json` schema (full reference)

The workflow file maps board columns to roles, prompts, and transition actions. Top-level shape:

```json
{
  "states":          { "<stateKey>": { /* state definition */ } },
  "roles":           { "<roleKey>":  { /* role definition */ } },
  "mergeResolution": { "role": "merge_resolver", "providerParams": { "effort": "medium" } },
  "polling":         { "priorityOrder": ["P0", "P1", "P2"] },
  "estimation":      { "calibrationTicketId": "34", "calibrationSize": 1, "scale": [1, 2, 4, 8] },
  "dependencyPolicy": { "enabled": false, "enforcedStates": ["Ready for Implementation", "Ready for Test", "Approved"], "satisfiedColumns": ["Done"], "commentOnBlocked": true },
  "cardTypes":       { "<typeKey>": { /* card type definition */ } }
}
```

### 6.1 State definition

```json
{
  "name": "Ready for Design",
  "column": "Ready for Design",                  // optional; defaults to state key
  "filters": [                                   // optional; required if multiple states share a column. AND-combined. See schema below.
    { "type": "field",    "operator": "equals",  "field": "Activity", "value": "Design" },
    { "type": "assignee", "operator": "isEmpty" }
  ],
  "gateType": "agent_run",                       // see enum below
  "gitBehavior": "discard",                      // discard | commit_only | commit_and_push
  "pipelineOrder": 1,                            // higher = picked first by polling
  "includeInAgentContext": false,
  "providerParams": { "effort": "max" },         // forwarded to executor (Claude --effort, Codex sandbox, etc.)
  "steps": [ /* see 6.2 */ ],
  "gateCheck": { /* see 6.3 */ },
  "optionalSteps": [ /* see 6.4 */ ],
  "transitions": { /* see 6.5 */ }
}
```

**`gateType` enum:**

| Value | Meaning |
|---|---|
| `agent_run` | Run the configured `steps[]` (then optional `gateCheck` + requested `optionalSteps[]`). |
| `manual_gate` | Wait for a human to drag the card forward. |
| `manual_entry` | Card was placed here by a human (e.g. Backlog). |
| `holding` | Card sits indefinitely (Questions / Error / Waiting for Tasks). |
| `terminal` | End of pipeline (Done). |
| `system_merge` | Orchestrator runs a `git merge --no-ff` instead of an agent (Approved → Done). |
| `children_complete` | Polled completion check (legacy; new flows use the `completeParentIfReady` transition action). |

**`gitBehavior` enum:**

| Value | Behavior |
|---|---|
| `discard` | Worktree changes are dropped after the run (design / test). |
| `commit_only` | Orchestrator commits but does not push. |
| `commit_and_push` | Orchestrator commits and pushes the work branch (implementation states). |

**Filter schema** (`filters[]` entries are AND-combined; only evaluated in polling mode):

| `type` | Valid operators | Required fields | Example |
|---|---|---|---|
| `field` | `equals`, `notEquals`, `isEmpty`, `isNotEmpty` | `field`, `value` (omit `value` for `isEmpty` / `isNotEmpty`) | `{ "type": "field", "operator": "equals", "field": "Activity", "value": "Design" }` |
| `assignee` | `equals`, `notEquals`, `isEmpty`, `isNotEmpty` | `value` for `equals` / `notEquals`; none for `isEmpty` / `isNotEmpty` | `{ "type": "assignee", "operator": "isEmpty" }` |
| `label` | `exists`, `notExists` | `value` (label name; a `type:` label is refused, use a `field` filter on `type`) | `{ "type": "label", "operator": "exists", "value": "needs-security-review" }` |

Common patterns:
- **Activity-discriminated shared columns** — five workflow states all on a `Ready` column, each with `{ "type": "field", "operator": "equals", "field": "Activity", "value": "<phase>" }`. The `Activity` field is updated in COMPLETE transitions to advance the card to the next phase without moving columns.
- **Assignee filters** — `{ "type": "assignee", "operator": "isEmpty" }` still works for routing (for example, only pick up unassigned cards, or leave cards a person has taken). It is not a work lock: the orchestrator claims every card it runs in place (2-minute lease, renewed while it works), so two workers never run the same card and no assign/unassign pair is needed.
- **Label-gated specialist behavior** — `{ "type": "label", "operator": "exists", "value": "needs-security-review" }` on a state that only fires when an operator manually applies the label.

Direct agent mode (`--mode agent --card-id N`) does not apply filters; use the `--state` flag to pick a specific state when multiple share a column.

### 6.2 Step definition (within `steps[]`)

```json
{
  "name": "implement",                           // unique within the state
  "role": "implementer",                         // must exist in workflow.roles
  "taskPromptFile": "prompts/states/ready_for_implementation.md",
  "taskPrompt": null,                            // alternative: inline prompt string
  "providerParams": { "effort": "high" },        // optional per-step override of state-level params
  "section": "design",                           // card section this step writes (default: the step name)
  "reads": ["review_related_tickets"],           // sections this step sees and is cached on (default: every visible section)

  // === Optional: parallel candidate group (multi-agent A/B + evaluator) ===
  "candidates": [
    { "provider": "docker-claude-qwen", "model": "qwen3.6-35b-a3b" },
    { "provider": "docker-claude-cli",  "model": "claude-sonnet-4-6" }
  ],
  "evaluator": {
    "role": "evaluator",                         // role must exist in workflow.roles
    "taskPromptFile": "prompts/evaluator/code_review_candidates.md",
    "scoring": "WinnerWithScores"                // WinnerOnly | WinnerWithScores
  },

  // === Optional: child ticket generation (story → task decomposition) ===
  "generationConfig": {
    "targetType": "task",                        // must exist in workflow.cardTypes
    "targetColumn": "Ready for Design",
    "linkToParent": true,
    "copyFields": ["priority"],                  // copy parent → child on creation
    "setFields": { "Type": "Task", "Activity": "Design" }   // literal field→value (wins on collision with copyFields)
  }
}
```

**Card sections.** A step's `section_update` is stored as one row of `card_section`, keyed by the step's `section` (default: its name; optional steps use `optional:{name}`). The card's description (`board_card.body`) holds only what the owner wrote. Rules checked at load: section keys match `^[a-z][a-z0-9_-]{0,62}$` and are unique across the workflow's main steps; `section` can't be combined with `writesDescriptionSection: false`; each `reads` entry names a main step's section or an optional step; a step may not read its own section or a later step's section in the same state. The task file the agent sees shows its visible sections (`reads` plus its own, or everything visible when `reads` is omitted) and is read-only; edits to it are dropped with a warning. See `docs/RerunRedesign.md` for how `reads` drives the re-run cache.

**Untrusted steps (`"untrusted": true`).** A step that reads outside content (the future research step) writes a section that no later agent sees unless its step lists the section in `reads`; then it arrives last in the task file inside a quoted warning fence. Its events and step results are hidden from later agents. The step runs in a fresh throwaway worktree, creates no cards, can't ask questions (NEEDS_INFO becomes ERROR), and is never cached. The validator requires: it writes a section and has no `generationConfig`; it is the only step of an `agent_run` / `discard` state with a unique name, no gate check, optional steps, slots or candidates, and not `producesContract` / `producesFixes`; its role and fallbacks are Claude-family and its tools contain neither `Bash` nor `NotebookEdit`; `COMPLETE` leads to a `manual_gate` column. The flag is also stored on the rows (migration V41), so a rename can't un-taint stored text. See [docs/WebBoard.md](docs/WebBoard.md), "Untrusted sections".

### 6.3 Gate check (per-state, lightweight pass/fail)

```json
"gateCheck": {
  "role": "gate_checker",
  "taskPromptFile": "prompts/gates/post_implementation.md"
}
```

Runs after all `steps[]` complete. The gate agent receives the step outputs and returns:
- `outcome=COMPLETE` → state's `transitions.COMPLETE` fires.
- `outcome=ERROR` with a different transition path → state's `transitions.GATE_FAIL` fires (typically loops back to the trigger column for retry).
- `requestedSteps[]` → if set, those names are looked up in this state's `optionalSteps[]` and run sequentially before the COMPLETE transition.

### 6.4 Optional specialist-reviewer step

```json
{
  "name": "security_audit",
  "role": "specialist_reviewer",
  "taskPromptFile": "prompts/optional-steps/impl/security_audit.md",
  "description": "Reviews code for security vulnerabilities, injection risks, auth flaws, and data exposure.",
  "triggers": "Changes to authentication, authorization, API endpoints, user input processing, or cryptography.",
  "providerParams": { "effort": "medium" }
}
```

The `description` and `triggers` are passed to the gate-check agent so it can decide whether to request this step.

### 6.5 Transitions

A transition value is **either a string** (column name) or an **array of actions**:

```json
"transitions": {
  "COMPLETE": [
    { "type": "moveToColumn", "value": "Designed" },
    { "type": "setField",     "field": "Estimate",  "value": "{{estimation}}" },
    { "type": "updateParentSum", "field": "Estimate" },
    { "type": "completeParentIfReady" }
  ],
  "NEEDS_INFO":     "Design Questions",
  "ERROR":          "Error",
  "GATE_FAIL":      "Ready for Design",
  "MERGE_CONFLICT": "Ready for Implementation"
}
```

**Action types:**

| `type` | Required fields | Effect |
|---|---|---|
| `moveToColumn` | `value` (column name) | Move the card. **Strict** — failures abort the transition (state-machine integrity). |
| `setField` | `field`, `value` (supports `{{templateVar}}`) | Set a project field. Skipped with a warning if templates unresolved. |
| `clearField` | `field` | Clear a project field. |
| `assign` | `value` (username; supports `{{agent}}`) | Assign the card to a user. Use it to hand a card to a person or to mark who owns it, for example `{ "type": "assign", "value": "{{agent}}" }`. It does not lock the card; the worker's claim does that (see §6.1). |
| `unassign` | `value` (optional username; omit to remove all assignees) | Remove an assignee. Typical use: bare `{ "type": "unassign" }` in a COMPLETE / ERROR / GATE_FAIL transition to clear a person's assignment when the card moves on. |
| `addLabel` | `value` (label name) | Add a label to the card. Labels are created on first use. |
| `removeLabel` | `value` (label name) | Remove a label. Symmetric with `addLabel`. |
| `updateParentSum` | `field` | If card has a parent (via `trackedInIssues`), recompute parent's `field` as the sum across `sub_item` children. Used to roll up child estimates to the parent story. |
| `completeParentIfReady` | (none) | If card's parent has all siblings in terminal states, fire the parent's COMPLETE transition; otherwise upsert a progress comment on the parent. Drives event-driven story completion when child tasks finish. |

All actions except `moveToColumn` are **lenient** — failures are logged as warnings and execution continues to the next action.

**Template variables in action `field` / `value`:**

| Variable | Resolved to | Available in |
|---|---|---|
| `{{agent}}` | The board user the worker acts as (`DbBoard:AgentUser`), resolved once per agent run via the board client. Lets one workflow file name the acting user on any operator machine. | All transitions; resolves to empty string if the board client can't fetch the current user. |
| `{{estimation}}` | The numeric estimate captured from the `estimator` role's structured output (`structured_output.estimate`). | Only in COMPLETE transitions of states that actually ran an `estimator` step. Unresolved → action skipped with a warning. |

When templates resolve to placeholders the action can't use (e.g. unresolved `{{estimation}}` because no estimator step ran), `TransitionExecutor` skips the action with a warning rather than failing the transition.

**Outcome keys** (which transition fires):

- `COMPLETE` / `NEEDS_INFO` / `ERROR` — match the agent's `outcome`
- `GATE_FAIL` — the gate check rejected the result
- `MERGE_CONFLICT` — `system_merge` couldn't auto-merge

### 6.6 Role definition

```json
"senior_engineer": {
  "model": "claude-opus-4-6",
  "provider": "claude-cli",                      // optional; defaults to claude-cli (Docker Claude in Docker mode)
  "systemPromptFile": "prompts/senior_engineer.md",
  "systemPrompt": null,                          // alternative: inline string
  "builtInTools": ["Read", "Grep", "Glob"]       // optional; default Bash, Read, Write, Edit, Glob, Grep, Skill; [] = no tools
}
```

`builtInTools` (P3-2, D18) is the role's built-in tool list. Claude-family executors send it as `--tools` (and `--allowedTools`), with web tools denied and no MCP servers; they never send `*`. Allowed names: `Bash, Read, Write, Edit, Glob, Grep, NotebookEdit, Skill` (case-sensitive). `Skill` loads the repo's `.claude/skills/` and the CLI's bundled skills on demand (D29); it adds no tools or MCP servers. The validator rejects hosted tools (`WebFetch`, `WebSearch`, `Task`, `Agent`, ...), unknown names and duplicates. Codex has no matching list: the field is only validated for it, and the Codex executor always disables web search (`-c web_search="disabled"`) and MCP servers (`-c mcp_servers={}` plus a staged `config.toml` stripped of every `mcp_servers` table). Setting the field changes the step's rerun-cache key. See [docs/DockerSandbox.md](docs/DockerSandbox.md), "Which tools an agent has".

`tools` (P3-3, D25) gives a role MCP tools from the tool gateway: `"tools": { "allow": ["web_search", "web_fetch"], "perRun": { "web_fetch": 12, "web_search": 6 } }` (names: `echo`, `web_search`, `web_fetch`; `perRun` 1 to 50, defaults 15 fetches and 10 searches). The validator allows it only on a role that an untrusted step uses, with provider `claude-cli` or `docker-claude-cli`, no fallbacks, and no `Bash` or `NotebookEdit` in `builtInTools`. The executor adds one `--mcp-config` pointing at `http://tool-gw:8080/mcp` and approves exactly the `mcp__aiboard__*` tools of the role. See [docs/ToolServices.md](docs/ToolServices.md).

The `provider` field is what makes per-role executor selection work — you can have an `implementer` role on `docker-claude-qwen` (free local Qwen) and a `senior_engineer` role on `claude-cli` (paid Anthropic) in the same workflow.

### 6.7 Estimation block

```json
"estimation": {
  "calibrationTicketId": "34",                   // a ticket the operator agrees is size N
  "calibrationSize": 1,                          // … which is this many points
  "scale": [1, 2, 4, 8]                          // allowed sizes (Fibonacci-like)
}
```

The `estimator` role sizes the ticket relative to the calibration. Use `{{estimation}}` in a `setField` action on the field `estimate` to write the result to the card's `estimate` column.

### 6.8 Card types and child generation

```json
"cardTypes": {
  "story": { "name": "User Story", "allowedChildren": ["task"] },
  "task":  { "name": "Task",       "allowedChildren": [] }
}
```

- A card's type is the `card_type` column (a lower-case key from `cardTypes`; NULL = untyped). There are no `type:*` labels: labels starting `type:` are refused. Filter on it with `{ "type": "field", "field": "type", "operator": "equals", "value": "story" }`.
- Priority (`P0`-`P9`) and estimate (a number, 0 or more) are columns too. `setField`, `clearField`, `copyFields` and `setFields` route the names `type`, `priority` and `estimate` (any case) to their columns, and bad values are refused or dropped with a warning.
- `allowedChildren` → enforces what a story can spawn via `generationConfig`.

See `docs/CardTypesAndGeneration.md` for the full discriminator, `setFields`, and dependency-front-matter walkthrough.

**End-to-end story-decomposition pipeline.** A complete worked example ships at the install root as `workflow.story-decomposition.example.json`. It demonstrates:

- A `Ready for Tasking` state (story-only, label-filtered) running a `generate_tasks` step with `generationConfig` — the agent writes `new-{slug}.md` files to `.aiboard/updates/` and the orchestrator creates child task cards in `Ready for Design`, copying the parent's `priority` field and writing each child's `estimate` field.
- Optional `blockedBy` / `blocks` front matter on `new-{slug}.md` files, so generated tasks with hard sequencing constraints are linked before polling picks them up.
- A `Waiting for Tasks` holding state (story-only) where the parent sits while children proceed through their own pipelines.
- `updateParentSum` on the design state's COMPLETE transition, so each child's refined estimate rolls up to the parent immediately.
- `completeParentIfReady` on the task's terminal `Done` transition, so the parent automatically advances when the last sibling completes.
- Field filters on `type` (`{ "type": "field", "field": "type", "operator": "equals", "value": "story" }` vs. `"task"`) to route stories and tasks to different states sharing the same column key.

This file is a reference, not a template. Operators wanting decomposition should diff it against their workflow and merge the relevant states / transitions / `cardTypes` block.

### 6.9 Polling

```json
"polling": {
  "priorityOrder": ["P0", "P1", "P2"]           // sort order (highest first)
}
```

Priority is the card's `priority` column. In `--mode polling`, the runner scans every "Ready for" column, picks the highest-priority card, then runs `pipelineOrder` as the tiebreaker.

---

## 7. Agent executors — what's available and when to use which

There are **three real executors**, all in Docker, plus a stub. All implement `IAgentExecutor`. Provider keys are matched case-insensitively.

**Docker only.** No code path starts an agent CLI on the host. The host `claude-cli` and `codex` executors, the `--unsafe` flag and the `ClaudeCli` / `CodexCli` config sections were removed in P3-1b. `claude-cli` is still a valid provider name, because roles default to it: in Docker mode it means `docker-claude-cli`. `codex` is refused anywhere it is named; use `docker-codex`.

| Provider key | Class | Backend | Schema enforcement | Cost | Sandboxed | When to use |
|---|---|---|---|---|---|---|
| `docker-claude-cli` (alias `claude-cli`) | `DockerClaudeAgentExecutor` | Claude CLI inside Docker | Server-side via `--json-schema` | Anthropic pricing | yes | Default Claude path. `.git` mounted RO so agents can't push. |
| `docker-codex` | `DockerCodexAgentExecutor` | OpenAI Codex CLI inside Docker | Server-side via `--output-schema` | OpenAI pricing | yes | Default Codex path. Defaults to `--yolo` since Docker provides the filesystem sandbox — fast and autonomous. See [docs/CodexSandbox.md](docs/CodexSandbox.md). |
| `docker-claude-qwen` | `DockerClaudeQwenAgentExecutor` | Claude CLI in Docker → same local llama.cpp proxy | Server-side via `--json-schema` → tool-call → llama.cpp grammar | $0 (local) | yes | Free with **wire-enforced** schema. Uses the `local-llm` llama-server via the Anthropic Messages format. |
| `stub` | `StubAgentExecutor` | Fake agent responses | n/a | $0 | yes (no agent runs) | Tests / dev. The default. Maps every provider key to the stub. The board is still the Postgres board. |

**The two modes** (`AgentExecutorMap`):

- `AgentExecutor` unset or `stub` → every provider key maps to the stub. No Docker needed.
- `AgentExecutor` = `docker-claude-cli`, `docker-codex` or `docker-claude-qwen` → **Docker mode**. Startup fails fast, naming the mode, if Docker isn't running. All three Docker executors are registered whichever value you picked, and `claude-cli` is an alias of `docker-claude-cli`. So a workflow whose roles use the default `claude-cli` runs Docker Claude under `AgentExecutor=docker-codex` too. That runs Claude through the model gateway (a signed run token in the hardened container; the real token stays in the gateway), so `~/.aiboard/claude.env` and the signing key must exist at startup whenever the workflow names a Claude provider. There is no host-login mode.
- `AgentExecutor=claude-cli` is accepted with a warning and means `docker-claude-cli`. `AgentExecutor=codex` is refused. There is no auto-detect mode.
- A provider named by the workflow that no executor serves (for example `stub` in Docker mode) is a startup error that lists it.

**Per-role provider override** (the recommended pattern in production): set `AgentExecutor` to a Docker mode, then set each role's `provider` field in `workflow.json`:

```json
"roles": {
  "gate_checker":   { "model": "qwen3.6-35b-a3b",       "provider": "docker-claude-qwen",... },
  "estimator":      { "model": "qwen3.6-35b-a3b",       "provider": "docker-claude-qwen",... },
  "implementer":    { "model": "claude-sonnet-4-6",     "provider": "docker-claude-cli", ... },
  "senior_engineer":{ "model": "claude-opus-4-6",       "provider": "claude-cli",        ... },
  "evaluator":      { "model": "qwen3.6-35b-a3b-think", "provider": "docker-claude-qwen",... }
}
```

**Role fallbacks:** any role may declare a `fallbacks` chain, for example Claude primary with Codex backup. The chain is tried when the primary throws before producing a valid agent result: CLI/auth failures, parse failures, timeouts, infrastructure errors, and generic executor exceptions. By default `AGENT_ERROR`, `INFRASTRUCTURE`, and `TIMEOUT` are fallback-eligible. A role can narrow that with `fallbackOn`. `RATE_LIMIT` is not in the set: a usage limit is decided by the role's `onQuotaOut` (P4-3). `wait` (default) holds the card until the quota is back and lets other cards run; `ask` shows the owner a Wait card (Wait, or use the fallback for one run); `substitute` falls back at once and says so in the history. `onQuotaOut: ask|substitute` needs a fallback on another provider; `fallbackOn` may not list `RATE_LIMIT` (use `onQuotaOut: substitute`). A role with fallbacks and no `onQuotaOut` now waits on a usage limit. See `docs/plans/P4-3-quota.md`. This does not apply to an agent returning `outcome: ERROR`; that is a valid workflow result and follows the state's `ERROR` transition.

---

## 8. Models — what's available and how to pick

### 8.1 Anthropic Claude (via `docker-claude-cli`, alias `claude-cli`)

| Model ID | Tier | Strengths | Use for |
|---|---|---|---|
| `claude-opus-4-6` | Top | Best reasoning, slowest, most expensive | Design (`senior_engineer`), QA (`qa`), high-stakes specialist reviews (legal, privacy, SOC2) |
| `claude-sonnet-4-6` | Mid | Strong coding, good speed/cost balance | Implementation (`implementer`), code review (`code_reviewer`), standard specialist reviews, merge conflict resolution |
| `claude-haiku-4-5-20251001` | Light | Fast, cheap, structured tasks | Gate checks (`gate_checker`), estimation (`estimator`) |

`providerParams.effort` accepts `low | medium | high | max`. The Opus tier respects `max` to give the most thorough output; Sonnet/Haiku usage with `max` is wasted spend.

### 8.2 OpenAI (via `docker-codex`)

Codex CLI accepts an explicit `--model` arg. The runtime passes it from the role's `model` field (or a candidate's `model` override). Models valid against a Codex / ChatGPT account today:

| Model | Tier | Use for |
|---|---|---|
| `gpt-5.5` | Top | Hardest reasoning, slowest, most expensive — design / specialist reviews when you want to A/B against Opus |
| `gpt-5.4` | Mid | Strong general use; the standard implementation / review pick on the OpenAI side |
| `gpt-5.4-mini` | Light | Cheap and fast — gate checks, estimation, mechanical structured extraction |
| `gpt-5.3-codex` | Coding-tuned | Implementation tasks where you want a coding-specialised pretrain over generality |

`providerParams` exposed for Codex execution:
- `sandbox: read-only | workspace-write | danger-full-access` — sandbox policy passed as `--sandbox`; wins over `fullAuto`
- `fullAuto: true | false` — shorthand for `sandbox: workspace-write` when `sandbox` is unset (codex-cli removed the `--full-auto` flag; task-board emits `--sandbox workspace-write` instead)
- `yolo: true | false` — bypass all safety prompts (overrides `fullAuto` and `sandbox`)

`docker-codex` defaults to `yolo: true` because the container is the sandbox, so roles need no sandbox params. The host `codex` provider no longer exists.

**Cross-provider candidates:** if a step's role has `provider: claude-cli` (so its `model` is e.g. `claude-opus-4-6`) but a candidate sets `provider: docker-codex` without overriding `model`, the runtime now suppresses `--model` rather than passing the Anthropic name to Codex CLI (which would error). Pin `model` on the candidate to a value from the table above to silence the validator's audit warning.

### 8.3 Local Qwen3.6 (via `docker-claude-qwen`)

The executor targets the llama.cpp proxy (`local-llm` sibling project) via two virtual model aliases:

| Model alias | Mode | Wall time per turn | Use for |
|---|---|---|---|
| `qwen3.6-35b-a3b` | No reasoning, ~65 tok/s, 100–500 token answers | A few seconds | Tool-call loops, gate checks, estimation, mechanical implementation, code-review pre-checks, structured extraction |
| `qwen3.6-35b-a3b-think` | Reasoning emitted, same per-token rate, 1500–3000 token answers | 30–60 s | Design synthesis, code-review write-ups, QA test plans, summarization, "explain why", evaluator step in candidate groups |

**Rule of thumb:** single-shot synthesis → `-think`, tool-call loops → base.

**Honest caveats** (from the `local-llm/Qwen-3.6.md` model card):
- Below Claude Opus on architecture reasoning (SWE-Bench 73.4% vs 80.8%). Don't use for irreversible architectural calls without human review.
- First request after `docker compose up` or long idle takes 30–120s (cold prefix cache). Defaults are `TimeoutSeconds: 7200` hard cap plus `InactivityTimeoutSeconds: 1200` stuck detection.
- Single concurrent slot — `local-llm`'s `llama-server` runs `--parallel 1`. Use the `local-llm` resource pool (§10.3) when multiple candidates can hit it concurrently.
- Occasional hallucinated identifiers in the `-think` mode. Verify before code-gen acts on names.

---

## 9. Pre-built role catalog (in the example workflow)

`workflow.classic.json` defines these roles:

| Role | Default model | Default provider | Purpose | Card section written (by the step it runs in) |
|---|---|---|---|---|
| `senior_engineer` | `claude-opus-4-6` | `claude-cli` | Design (4-step pipeline), tasking, design review | design step: `design`; other steps: a section named after the step |
| `implementer` | `claude-sonnet-4-6` | `claude-cli` | Code implementation. Uses senior_engineer's system prompt. | a section named after the step |
| `code_reviewer` | `claude-sonnet-4-6` | `claude-cli` | Post-implementation code review | `code_review` |
| `qa` | `claude-opus-4-6` | `claude-cli` | Test plan + validation | `qa_validation` |
| `gate_checker` | `claude-haiku-4-5-20251001` | `claude-cli` | Lightweight pass/fail validation after each agent_run state | (none) |
| `estimator` | `claude-haiku-4-5-20251001` | `claude-cli` | Calibration-based ticket sizing | `estimate_ticket` |
| `board_analyst` | `claude-haiku-4-5-20251001` | `claude-cli` | **Narrow** cross-reference analysis: scan other tickets on the board, identify dependencies/overlap/conflicts. Strict scope — does NOT read source, run tests, or build. Used for the `review_related_tickets` step that precedes `create_design`. | `review_related_tickets` |
| `specialist_reviewer` | `claude-sonnet-4-6` | `claude-cli` | On-demand specialist reviews requested by gate checks | `optional:{step name}` |
| `senior_specialist_reviewer` | `claude-opus-4-6` | `claude-cli` | High-stakes specialist reviews (legal, compliance, privacy) | `optional:{step name}` |
| `merge_resolver` | `claude-sonnet-4-6` | `claude-cli` | Merge conflict resolution | (none) |
| `evaluator` | `claude-opus-4-6` | `claude-cli` | Picks winner in a multi-agent candidate group | (none) |

> **`board_analyst` vs `senior_engineer` for `review_related_tickets`**: prior to v0.0.19 this step used `senior_engineer`, whose "design + testing" system-prompt context primed agents (especially Codex with `fullAuto`) to interrogate the codebase, run tests, and exercise the application during what should be a board-only scan. Real downstream runs took 8–12 minutes and one timed out. The dedicated `board_analyst` role pairs a haiku model with a system prompt that explicitly forbids code reading and subprocess execution; the same step now runs in well under a minute. **If you're using the candidate-evaluation feature for this step, also pin `"providerParams": { "sandbox": "read-only" }` on Codex candidates** — the role-level system prompt is advisory; the sandbox flag is enforced by the CLI.

**Adapt for cost / local routing**: swap `provider` values per the §7 table. Common patterns:

- All-local (free, slower, less reliable on synthesis): all roles → `docker-claude-qwen`, with `senior_engineer` and `qa` on `qwen3.6-35b-a3b-think`, the rest on `qwen3.6-35b-a3b`.
- Hybrid (recommended starter): cheap roles (gate_checker, estimator, code_reviewer) → `docker-claude-qwen`; design + QA + specialist reviews → `claude-cli` (Anthropic).
- A/B mode: turn one or two steps into candidate groups (see §10) so `v_provider_role_metrics` accumulates head-to-head data for routing decisions.

---

## 10. Multi-agent candidate evaluation (`CandidateExecutor`)

Opt-in per step. Lets you race N agents on the same task, have an evaluator pick a winner, promote the winner's branch, and accumulate per-(role, provider) win-rate metrics.

**Concurrency model**: every candidate in a slot runs **fully in parallel**, regardless of provider. Wall-clock time is bounded by the slowest *single* candidate, not by the sum or by per-provider group totals. So `[claude×2, qwen×1, codex×2]` runs all five concurrently — if each candidate is ~3 minutes, total wall-clock is ~3 minutes.

Concurrency caps (the Claude login, the Codex login, a single shared local llama.cpp server backing multiple Qwen-target providers, the GPU) are **resource leases in the database** — see §10.3 for the `Resources` config. A candidate above a cap waits for a sibling to finish. Account-level rate limits (Anthropic, OpenAI) are handled by the per-candidate retry loop, which converts a 429 to an ERROR-with-rate-limit-flag for slot/chain-level fallback. Earlier versions of aiboard grouped candidates by provider and serialised same-provider candidates within each group; that grouping was removed in v0.0.24 because it cost wall-clock without preventing real failures.

**How to opt in** — add `candidates[]` and `evaluator` to a step:

```json
{
  "name": "implement",
  "role": "implementer",
  "taskPromptFile": "prompts/states/ready_for_implementation.md",
  "candidates": [
    { "provider": "docker-claude-cli",  "model": "claude-sonnet-4-6" },
    { "provider": "docker-claude-qwen", "model": "qwen3.6-35b-a3b" }
  ],
  "evaluator": {
    "role": "evaluator",
    "taskPromptFile": "prompts/evaluator/code_review_candidates.md",
    "scoring": "WinnerWithScores"
  }
}
```

**Constraints (validator-enforced):**
- `candidates` requires `evaluator` and vice versa.
- Each candidate must specify a `provider`.
- Evaluator's role must exist; evaluator must have `taskPrompt` or `taskPromptFile`.

**Pick the right evaluator prompt for the step type** — `prompts/evaluator/` ships three task-prompt templates calibrated to different step shapes:

| Prompt | Use for | Compares on |
|---|---|---|
| `code_review_candidates.md` | Implementation steps (`gitBehavior: commit_*`) | Per-candidate `git diff` (Correctness/Quality/Scope/Tests/Safety) |
| `design_candidates.md` | Design / tasking steps (`gitBehavior: discard`) | Per-candidate `.aiboard/tasks/*.md` body and `updates/*.md` files (Completeness/Correctness/Actionability/Scope/Conventions) |
| `gate_check_candidates.md` | Gate-check candidate groups (rare) | Per-candidate verdicts (Calibration/Reasoning/Conciseness) |

If your step is `gitBehavior: discard`, do NOT route the evaluator to `code_review_candidates.md` — its rubric anchors on diffs that won't exist for discard candidates, and the evaluator will spuriously conclude "no design artifact was produced."

**Schema enforcement on `winner_index`** — the evaluator's response schema (`AgentSchemas.EvaluatorOutcomeSchema`) makes `winner_index` required when `outcome=COMPLETE` (via JSON Schema `if`/`then`; the OpenAI variant uses parser-side enforcement). If the model returns `outcome=COMPLETE` without a usable `winner_index`, the orchestrator tries the evaluator role's configured fallback; if no fallback produces a valid verdict, it overrides the result to ERROR with a diagnostic detail rather than silently cleaning up all candidates with no promotion.

**Cross-provider candidate model leak** — when a candidate's `provider` differs from the role's `provider` and the candidate doesn't pin its own `model`, the runtime suppresses `--model` rather than passing the role's default name (e.g. an Anthropic model name) to the wrong executor (e.g. Codex CLI, which would error). Pin `model` on the candidate to silence the validator's audit warning and give yourself a known model identity to attribute metrics to.

**No artificial caps**: candidate count, duplicate-provider, and `gitBehavior=discard` were all rejected by the validator in earlier versions. They aren't anymore — eval-prompt size and wall-time are user-managed concerns; same-provider model A/B (Opus vs Sonnet on Claude) is a legitimate use case; design / tasking states (`gitBehavior: discard`) are now supported via file-based winner promotion (see below).

**What happens at runtime:**
1. N candidate worktrees spawn off canonical HEAD: `aiboard-cand/{cardId}-{groupShort}-{index}-{provider}`.
2. Candidates run fully in parallel via `Task.WhenAll`. Per-candidate `step_result` rows persist with `candidate_group_id`, `candidate_index`, `provider`.
3. Evaluator role runs against the canonical worktree with comparison material per candidate. **The material differs by `gitBehavior`:**
   - **commit modes**: each candidate's `git diff` against the canonical branch (the actual code change).
   - **discard mode**: each candidate's `.aiboard/tasks/{cardId}.md` contents (the design / card body) plus any `.aiboard/updates/*.md` files (child-card requests). Diffs are useless for discard candidates because nothing is committed and `.aiboard/` is gitignored.
   Returns `{outcome: COMPLETE, winner_index: N, scores: [{index, score, reasoning}, ...]}` when it can pick a winner. `NEEDS_INFO` candidates are eligible winners; if selected, the winning candidate's `NEEDS_INFO` propagates. If the evaluator fails before a valid verdict exists (CLI/auth/parse/timeout, or `COMPLETE` without a usable `winner_index`), the evaluator role's configured fallbacks are tried; a valid evaluator `outcome: ERROR` does not fallback because it is a real "no acceptable candidate" judgment. Saved as a `step_result` with name suffix `:evaluator` (no `candidate_group_id` so metrics views don't double-count).
4. **Winner promotion** depends on `gitBehavior`:
   - **commit modes** (`commit_only` / `commit_and_push`): `git reset --hard` the canonical worktree to the winner's branch HEAD. Winner's branch survives; loser worktrees + branches are cleaned up.
   - **discard mode**: copy the winner's `.aiboard/tasks/` and `.aiboard/updates/` contents into the canonical worktree (clearing the canonical files first so a winner that *removed* a file is reflected). All candidate branches torn down; canonical's git state is unchanged. AgentRunner's normal post-step processors (TaskFileManager updates the card body, UpdateFileProcessor creates child cards) then read the winner's outputs from canonical as if a single agent had run.
   Per-candidate rows are updated with `selected`, `quality_score`, `evaluator_reasoning`.
5. **All-error shortcut**: only all-`ERROR` candidate groups skip the evaluator. `NEEDS_INFO` is ranked with `COMPLETE` because a real blocker can be the best result.

**Score sanitisation**: scores outside `[0, 10]` are dropped to null (kept `reasoning`); duplicate `index` entries are deduped last-write-wins. The V19 partial UNIQUE index on `(project_id, candidate_group_id, candidate_index)` ensures a runtime bug that double-saves a candidate row fails loudly at the DB.

**Metrics** — query `v_provider_role_metrics` (or use `--mode metrics`):

```
role            | provider           | total_runs | wins | win_rate_percent | avg_quality_score
implementer     | docker-claude-cli  | 30         | 18   | 60.0             | 8.2
implementer     | docker-claude-qwen | 30         | 9    | 30.0             | 7.4
```

See `docs/CandidateEvaluation.md` for the full mechanics.

### 10.1 Slot-based fallback chains (subscription failover + per-candidate retries)

The single `candidates[]` + `evaluator` shape (above) is now also available as a **slot** — one of an ordered list of fallbacks. Use slots when:

1. **Your primary provider hits a quota mid-run** — Codex CLI's per-plan ChatGPT cap, Claude API monthly limits — and you want to fall through to a cheaper or local backup instead of parking the card in the Questions column.
2. **A provider is intermittently unavailable** — a transient outage of one upstream shouldn't block the step.
3. **You want different retry budgets per provider** — `gpt-5.5` is expensive (zero retries), `gpt-5.4-mini` worth one, local Qwen worth three (free).

**Shape:** add `slots[]` (ordered) instead of step-level `candidates`/`evaluator`. Each slot is its own parallel candidate group:

```jsonc
{
  "name": "implement",
  "role": "implementer",
  "taskPromptFile": "prompts/states/ready_for_implementation.md",
  "slots": [
    {
      // Slot 0: race two subscription providers
      "candidates": [
        { "provider": "docker-claude-cli", "model": "claude-sonnet-4-6", "retries": 0 },
        { "provider": "codex",             "model": "gpt-5.4",            "retries": 1 }
      ],
      "evaluator": {
        "role": "evaluator",
        "taskPromptFile": "prompts/evaluator/code_review_candidates.md"
      }
    },
    {
      // Slot 1: free local Qwen as fallback. Single candidate -> no evaluator needed.
      "candidates": [
        { "provider": "docker-claude-qwen", "model": "qwen3.6-35b-a3b", "retries": 3 }
      ]
    }
  ]
}
```

**Semantics:**
- Slots are tried **sequentially**: slot 0 first; on slot 0 failure, slot 1 fires; etc.
- **Inside** a slot, candidates run in **parallel** (just like the legacy single-slot flow). The evaluator picks one winner.
- A slot **succeeds** when its evaluator picks a winner whose outcome is COMPLETE — or, for a single-candidate slot, when the candidate completes.
- A slot **fails** (→ try next slot) when: every candidate returns ERROR, OR the evaluator returns ERROR / no `winner_index`, OR winner promotion fails.
- A slot returning **NEEDS_INFO** (winner has legitimate questions for the operator) **propagates up — no fallback**. Operator answers and re-runs from slot 0. The user explicitly chose this so a cheap fallback can't repeatedly avoid a real question by guessing.
- **Retries** fire in-place within a slot, only on `RATE_LIMIT` and `TIMEOUT` (defaults). 30s base, 2× exponential, 5min cap, ±20% jitter. Retries do NOT cross slot boundaries — that's what fallback slots are for. Override per candidate with `"retryOn": ["RATE_LIMIT"]` to opt out of timeout retries (e.g. for an expensive model where a 5-minute timeout is genuinely terminal).

**Migration from `candidates`/`evaluator` to `slots`:**
- The legacy step-level `candidates`+`evaluator` form **still works unchanged** — the runtime adapts it to a single-slot config under the hood. No JSON edits required to keep existing workflows running.
- Mixing `candidates`/`evaluator` AND `slots[]` on the same step is rejected by the validator (configure one form only).
- A 1-candidate slot with no evaluator is now legal (single-candidate slots may omit the evaluator). Previously this was an error in the legacy form too; the broadening lets you write the "single fallback provider" case naturally.

**Three common patterns:**

1. **Pure fallback chain** (no head-to-head):
   ```jsonc
   "slots": [
     { "candidates": [{ "provider": "codex", "retries": 1 }] },
     { "candidates": [{ "provider": "docker-claude-cli", "retries": 0 }] },
     { "candidates": [{ "provider": "docker-claude-qwen", "retries": 3 }] }
   ]
   ```
   Try `codex` (with one retry on transient failure). On terminal failure, try Claude. On Claude failure, try local Qwen with up to 3 retries.

2. **Head-to-head with fallback** — two slots, each with multiple parallel candidates and an evaluator. Slot 0 races subscription providers; slot 1 races local-only providers as fallback.

3. **Single candidate, just retries** — one slot with one candidate that retries up to N times. Same shape as today's single-agent step but with bounded automatic retry on rate limits.

**Persistence:** every candidate row from every attempted slot is persisted to `step_result` with a new `slot_index` column (NULL for single-slot steps). The `v_slot_outcomes` view surfaces "how often does slot 0 actually carry the day vs needing fallback?" — useful for tuning slot ordering. Per-`(role, provider)` win-rate metrics in `v_provider_role_metrics` are slot-agnostic, so existing dashboards keep working.

**Audit warning** — the validator emits a non-fatal warning if a step's **final** slot has all candidates with 0 retries. The point of fallbacks is graceful degradation; if the last line of defence has no retry budget, a transient blip on its provider parks the card in Error. Add `"retries": N` to at least one candidate, or add a cheaper-still slot.

**Not yet supported (deliberate gaps):**

- **Gate-check candidates.** `gateCheck` is a state-level field, not an entry in `steps[]`, so it can't carry `candidates[]` / `evaluator`. To compare gate checkers (e.g. Qwen vs Haiku for `gate_checker` role), run separate cards with each provider routed to the gate role and compare metrics manually, OR temporarily inline the gate as a regular `steps[]` entry that supports candidates. This is a real limitation — file an issue if blocking.
- **Cross-step session reuse for candidates.** Each candidate spawns its own short-lived process; no `IAgentExecutorSession` reuse across candidate runs (each has a different worktree mount, so sessions wouldn't help anyway).

### 10.2 Re-run fast-path (skip-on-rerun)

When a card returns from a Questions column for a re-run, every step in the state would re-execute from scratch by default — including ones that already completed successfully on the first pass. For multi-step states (design has 4 steps; impl has 2; test has 2), that wastes minutes and tokens on cycles that have nothing new to add.

The runtime detects unchanged completed steps mechanically before invoking the agent. `RerunCacheGate` hashes the card's brief, title and type, the human comments, and the card sections the step reads, compares those hashes to the most recent canonical `COMPLETE` `step_result`, then either:

- Skips the LLM call, reuses the prior output summary, records `execution_kind = "cache_hit"`, and writes a `cache_hit` event, or
- Runs the step normally and records fresh hashes for future re-runs.

**No config knobs.** This is automatic for single-agent steps and candidate-group steps. The orchestrator decides from hashes; the deleted `RerunPreambleBuilder` LLM-judgment path is no longer used.

**Detection criteria (both must hold):**

1. The most recent canonical `step_result` row for this `(card, state, step)` has `outcome = COMPLETE`.
2. The current input hash matches the stored `input_hash`, and the section the step wrote (if any) still exists.

**Force a fresh re-run.** Edit something the step's hash covers: the brief, a comment, a section the step reads, workflow JSON, the system prompt file or the task prompt file. An owner edit of a step's own section does not re-run that step (it could overwrite the edit); only the steps that read the section re-run. Run-log events and priority/estimate are never hashed.

**The previously-NEEDS_INFO step always runs fully.** Prior `NEEDS_INFO` rows do not qualify for cache reuse, so the step re-runs after the operator answers.

**Logged signals.** Cache hits write a `cache_hit` event and surface in `v_cache_hit_rate` / `--mode metrics`.

**No cache hit for first runs.** When no prior canonical `COMPLETE` row exists, the step runs normally.

---

### 10.3 Resource leases (concurrency caps)

Candidates within a slot run fully in parallel (§10.1), which is great for wall-clock but a problem when they share a bottleneck: one Claude login, one Codex login, the single local llama.cpp server (`local-llm`'s `llama-server` runs `--parallel 1`), the GPU. Without a cap, two concurrent Qwen-target candidates hammer the proxy at once; the second waits minutes for a slot, and the inactivity timer fires before any tokens stream back.

Caps are **leases in the database** (`resource` and `resource_lease`, V46), so they hold across worker processes, not only inside one. A lease is a row with an expiry: the holder renews it while its call runs, the database clock judges it, and a killed worker frees its slot when the lease runs out (the claim lease plus 30 s). Every call of an executor takes the leases its provider needs (an agent step, a gate, an optional step, an evaluator, the merge resolver, a candidate, a step-loop attempt) and gives them back when the call ends, so a card between two calls holds nothing. The step loop is inside the cap too.

| Resource | Providers | Scope | Default cap | Config |
|---|---|---|---|---|
| Claude login (named by `Quota:ClaudeAccount`, default `claude:subscription`) | `claude-cli`, `docker-claude-cli` | all projects, all hosts | 2 | `Resources:Claude:Capacity` |
| Codex login (`codex:default`) | `docker-codex` | all projects, all hosts | 1 | `Resources:Codex:Capacity` |
| `local-llm` | `docker-claude-qwen` | per host | 1 | `Resources:LocalLlm:Capacity` |
| `gpu` | none yet (broker jobs, P4-6) | per host | 1 | `Resources:Gpu:Capacity` |

```json
"Resources": {
  "Claude":   { "Capacity": 2 },
  "Codex":    { "Capacity": 1 },
  "LocalLlm": { "Capacity": 1 },
  "Gpu":      { "Capacity": 1, "BusyUtilizationPercent": 25 },
  "WaitSeconds": 30
}
```

Every capacity is a whole number from 1 to 64. Set them in the worker's own config (or `.aiboard/appsettings.user.json`); the repo-tracked `.aiboard/appsettings.json` refuses the section. A capacity you set overwrites the stored one when the worker starts and logs a warning naming both numbers if it changed; a default only creates the row. `Worker:Host` names this machine in the keys of per-host resources (default: the machine name).

**Waiting.** A run's first call waits up to `Resources:WaitSeconds` for a free slot, then the card stays in its column and the worker moves on to other cards (it does not sleep or back off; the run is logged as an infrastructure stop, not a rate limit). Once any call of the run holds a slot, a sibling that has to wait (the third candidate under a cap of 2) keeps waiting until the run is cancelled, so fan-out above the cap finishes slower but never aborts. The workflow audit warns when a slot has more same-login candidates than the cap.

**The GPU is shared** with other programs on the machine. A worker that is about to take a `gpu` or `local-llm` lease reads, passively, an owner hold file (`~/.aiboard/gpu-hold`, or `AIBOARD_GPU_HOLD_FILE`; present means held, its first line is the reason) and one read-only `nvidia-smi` sample (mean of three at or above `BusyUtilizationPercent`, ignored while one of our own leases is live or just ended). If either says busy, new GPU leases wait; a run that already holds one is never interrupted. It never talks to any other stack.

**Deprecated alias.** The old in-process `ResourcePool` section (`Pools` with `MaxConcurrent`, `ProviderResources`) is still read, with a warning that names the key: a pool becomes a resource of that name (`local-llm` and `gpu` are per host, others global) and a provider binding still applies. A legacy value only creates the row: it never overwrites a capacity that is already stored (only an explicit `Resources:*` value does). A `ResourcePool` entry that sets the same resource as `Resources:*` is a startup error.

**Other useful patterns:** a custom pool (`"ResourcePool": { "Pools": { "host-cpu": { "MaxConcurrent": 3 } }, "ProviderResources": { "docker-codex": ["host-cpu"] } }`) still caps any provider across processes. Several resources per provider are taken together, all or none, in name order.

### 10.4 Cost & token tracking

Both Claude (`stream-json` final result event) and Codex (`turn.completed`) report token usage on the wire; Claude additionally reports `total_cost_usd`. As of V22 these flow into `step_result` (`cost_usd`, `input_tokens`, `output_tokens`, `cache_read_tokens`, `cache_creation_tokens`) and surface in `aiboard --mode metrics` per `(role, provider)`:

```
── Provider × Role Metrics (candidate runs) ─────────────
  Role           Provider             Runs  Wins   Win%  AvgScore  AvgDur     Cost$    InTok   OutTok  Struct%
  implementer    docker-claude-cli      12    9   75.0%      8.20    4.2m   $0.4128    18.2k     2.4k       —
  implementer    docker-claude-qwen     12    3   25.0%      6.80    3.8m         —    42.1k     5.1k       —
```

Local-LLM rows (e.g. `docker-claude-qwen`) have null cost (no monetary cost) but populated tokens, which is the **headline signal for context-fill pressure** on Qwen-target steps. The `Struct%` column is historical (structurer fallback, no longer produced): the view yields 0.0% for new groups, and old OpenCode groups may still show nonzero values.

Two new sections supplement this:

- **Evaluator Reliability** — per-`(evaluator-role, provider)` regression rate. When a candidate winner fails the same run's gate check, it's flagged `winner_regressed = true`; the rate column is the share of evaluator verdicts whose pick didn't survive scrutiny.
- **Cache Hit Rate** — per-`(state, step, role, provider)` share of step invocations skipped by the deterministic re-run cache (`execution_kind = "cache_hit"`).

Sections are suppressed when their underlying tables are empty.

---

## 11. Setting up a brand-new project

Setup: `pwsh scripts/start.ps1 -Workspace <repo> [-Project <slug>] [-Executor <key>]` ([QUICKSTART.md](QUICKSTART.md)). `--mode init --project <slug> --workspace <repo> [--force]` creates the `board_project` row and `<repo>/.aiboard/appsettings.json` (`DbBoard.Project`); it is idempotent and refuses a different existing project without `--force`. `--project <slug>` sets `DbBoard:Project` in every mode; agent and polling refuse a project that does not exist. `start.ps1` passes `--project`, never `--config` of the target repo, so a repo's tracked config cannot set worker security options. Details: [docs/WebBoard.md](docs/WebBoard.md).

Facts that hold regardless:

- Postgres comes up with `docker compose up -d --wait postgres`. Then run `pwsh scripts/db-password.ps1 ensure` (creates the password file and sets the database password), and apply migrations with `docker compose run --rm migrate`.
- The worker needs `DbBoard:Project` and `Database:ConnectionString`. The project row is created on first card.
- Per-project config lives in the project repo's `.aiboard/` (§4). Keep runtime files out of git:

  ```gitignore
  .aiboard/*
  !.aiboard/workflow.json
  !.aiboard/appsettings.json
  ```

  Add a matching `!.aiboard/<name>.json` line for a renamed workflow file.
- Build sandbox images only for the `docker-*` executors you use: `.\scripts\build-sandbox.ps1` (Claude, Claude-Qwen) and `.\scripts\build-codex-sandbox.ps1`. The Qwen-target executor also needs the sibling `local-llm` project and its `llm-net` network. Project tooling goes in an overlay image: [docs/ProjectOverlays.md](docs/ProjectOverlays.md).
- Check wiring read-only with `aiboard --mode validation`. Fix every Error before running an agent.
- Run one card with `aiboard --mode agent --card-id <id> --workspace .`, or poll with `aiboard --mode polling --workspace .`.
- Refine routing with `aiboard --mode metrics --since 7d`. If a role's win rate drops, change its `provider` in the workflow file.

---

## 12. Operational notes worth knowing

- **Several projects, one database.** Run tables carry `project_id` (the board project id, FK to `board_project`, cascade on delete). Two projects can share one Postgres without colliding. Resolved fail-fast at startup from `DbBoard:Project`.

- **Graceful shutdown.** Polling mode honors two-phase Ctrl+C. First press finishes the current card; second press force-quits. On shutdown the runner releases its claim and the card stays in its stage; the next pickup retries it in place (no restore move).

- **Worktree paths.** Worktrees are created at `{repo}-worktrees/aiboard/{cardId}` by default. Override with `WorktreeBasePath` in `appsettings.user.json`. Candidate worktrees live at `{repo}-worktrees/aiboard-cand/{cardId}-{groupShort}-{index}-{provider}` (sibling — never nested).

- **Image downloading.** `ImageDownloader` pulls images referenced in card bodies into `.aiboard/images/{cardId}/`.

- **Cross-references.** `#5`, `#12` etc. in card bodies are resolved by `CrossReferenceResolver` and the referenced cards are pulled into the agent's workspace.

- **Run-log events.** Each step writes a `step` event (`card_event`). Rerunning a step adds a new event; status notices (rate limit, dependency blocked) replace their earlier event instead.

- **Failure classification.** `agent_run.failure_reason` enum: `RATE_LIMIT` (CLI rate-limit detected → claim released, card stays in its stage and retries in place), `INFRASTRUCTURE` (CLI shell-level launch failure or Docker daemon error), `TIMEOUT`, `AGENT_ERROR` (everything else).

- **Codex defensive diagnostics.** When a role uses `provider=docker-codex`, the executor runs in loud-failure mode: per-invocation Info logs of prompt size + schema SHA + effective sandbox policy, stderr signature detection, no silent text-keyword fallback.

- **Schema migrations.** Flyway via `docker compose run --rm migrate`. Migrations are in `db/migrations`; the latest is V33 (drops the retired queue tables). When adding a new migration, prefer `DROP VIEW IF EXISTS` before `CREATE VIEW` in any view that adds/reorders columns — Postgres rejects column reorders in `CREATE OR REPLACE VIEW`.

---

## 13. Troubleshooting quick reference

| Symptom | Likely cause | Fix |
|---|---|---|
| `No agent executor registered for provider 'X'` | The provider key in `workflow.json` doesn't match a registered executor, or its prerequisite (Docker / CLI / image) is missing. | `--mode validation` lists what's available. Build the sandbox image; check `AgentExecutor`. |
| `DbBoard:Project` or `Database:ConnectionString` missing | Required config not in any source. | Set `DbBoard:Project` in `.aiboard/appsettings.json`; set `Database:ConnectionString` in `.aiboard/appsettings.user.json` or via env (`Database__ConnectionString`). |
| Flyway migration aborts with "cannot change name of view column" | A `CREATE OR REPLACE VIEW` is reordering columns. | Add `DROP VIEW IF EXISTS <name>;` immediately before it. |
| Card shows "Agent working" but nothing runs | The worker died while holding the card. | Nothing to do: the lease ends within 2 minutes and the card runs again from the same column. The board refuses manual moves of a working card until then. |
| `ApplicationException: rate limited` then retry | Rate limit detected from CLI stderr or stdout (`AgentCli`). | Wait — `PollingRunner` backs off 30 min. |
| Qwen first request takes 60+ seconds | Cold prefix cache. Normal. | Defaults are `TimeoutSeconds: 7200` hard cap and `InactivityTimeoutSeconds: 1200` stuck detection in DockerAgents:ClaudeQwen. |
| Two concurrent candidates against Qwen are slow / time out | `local-llm` server is `--parallel 1`. Concurrent calls bust the prefix cache; the second waits and may hit the inactivity timer. | Configure the `local-llm` resource pool (§10.3) and tag `docker-claude-qwen` to it. With `MaxConcurrent: 1`, the second candidate waits cleanly on the semaphore. **Required** for any project that runs several Qwen candidates in one slot. |
| `Schema validation` stderr from Claude / Codex | Schema mismatch between the CLI version and what `AgentSchemas.OutcomeSchema` expects. | Update the CLI image; check schema SHA in startup logs. |

---

## 14. Where to read deeper

After reading this file, target reads based on the work:

- `docs/DockerSandbox.md` — real-Anthropic Docker sandbox how-to (build image, mount layout)
- `docs/ClaudeQwenSandbox.md` — Claude CLI → local Qwen, including dual-model setup
- `docs/CandidateEvaluation.md` — multi-agent candidate evaluation in depth
- `docs/CardTypesAndGeneration.md` — label-based vs field-based card type discrimination + `setFields`
- `docs/WebBoard.md` — the web board, API, step loop and running it locally

The repository also maintains `memory-bank/` (architecture-as-data notes) in lockstep with code. Prefer it for the most authoritative architectural detail.

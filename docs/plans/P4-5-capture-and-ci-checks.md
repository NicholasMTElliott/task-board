# P4-5: capture checks and CI checks (replaces the remote worker and the GPU broker)

Status: plan, 2026-12-15, reviewed (Codex, 2026-12-15, "keep the two-check design, simplify it and close the trust gaps"; folded in below). Replaces [P4-5-remote-worker.md](P4-5-remote-worker.md) (superseded) and stage P4-6 (the GPU broker) of [P4-worker-pool.md](P4-worker-pool.md). Basis: the container spike of 2026-12-15 (below), the Codex review of the old P4-5 ("do not build it as written"), and whitehole's existing GitHub Actions setup.

## Bottom line

- **No second worker, no broker, no worker API.** The board gets two new kinds of step check:
  1. **Capture check.** A container check with its own image and limits whose output files (stills) become evidence. Whitehole renders correctly in a container with no GPU and no network (spike).
  2. **CI check.** The worker starts a GitHub Actions workflow from the trusted branch for the attempt's commit, waits for that run, and records pass/fail with a link. Frame-rate gates stay on the laptop's self-hosted runner, where whitehole already runs them.
- Both are defined by the owner in **worker config** (never in a file the target repository controls). A contract step names the checks it needs. The definitions' descriptions are also how the agent learns what will run after it finishes and what it cannot do. **No new MCP server or tool.** Agents may load the repo's skills (`Skill` is now allowed, D29), but checks are never described only in a skill.
- **First, close a gap that exists today:** the board pushes agent commits to GitHub before review, and a commit that adds a workflow file runs on GitHub when it is pushed. Slice 1 refuses to push agent changes to workflow and git-config paths.
- Four slices, all on this PC. The final live proof needs a small workflow on whitehole's `mainline` and a capture image (owner).

## Why the old plan is dropped

| The old plan needed | Why it is not needed now |
|---|---|
| A laptop worker and a worker API (about 60 mirrored store methods, two credential layers, artifact uploads, SSE wake-ups) | Nothing needs to run on the laptop except whitehole's frame-rate test, and GitHub Actions already runs jobs there |
| A GPU broker with typed actions (`godot.capture`, `godot.framerate`) | Captures render on the CPU in a container (spike). Only real frame-rate numbers need the laptop's GPU, and its CI runner has it |
| `name@machine` resource keys, cross-host reaping, daemon ids | One host |
| Tripo on the broker (D18) | Out (D23). If it returns, it becomes a tool on `tool-gw`, which holds the login and gives the agent a per-run budget |

The old plan's threat model stays in the superseded file in case a remote worker is ever needed.

## Spike result (2026-12-15)

Image: .NET 10 SDK (Ubuntu 24.04), Godot 4.7.2 mono, Mesa lavapipe (software Vulkan 1.4), Xvfb, ffmpeg. Whitehole's git-tracked files only (never the untracked `tools/tripo/.profile`, which holds browser logins), `--network none`, 12 CPUs, 12 GB.

| Measure | Result |
|---|---|
| Build, then import with a warm `.godot` cache | 14 s, then 13 s. Copying the 12 GB tree into a volume took 464 s |
| 2D (splash, menu) | 23 frames/s: 10 s of video in 13 s |
| 3D (tutorial battle) | 1.6 frames/s: 90 s of the tutorial reel in 29 min |
| Picture | Correct. Movie Maker fixes the frame time, so slow rendering does not change the frames. The battle, shadows and HUD render |
| Not measured | Import with no `.godot` cache; an LFS checkout into a fresh worktree |

So: stills are cheap enough for a step check; short clips are possible later; a full reel is not (it stays on the MacBook runner). Frame rates from a CPU renderer mean nothing.

## How the agent learns what it can do

Through text the board already controls. Five channels; this plan adds two, fills one and enables one.

| Channel | What it carries | Who controls it | Change |
|---|---|---|---|
| Step contract and the `run_step` prompt | Done criteria, the free-form `check`, `proof`, the owner's change request | Contract agent; the owner approves the plan | A step names checks from the catalog; the prompt renders each one's description |
| Check catalog (worker config) | What each named check proves, where it runs, how long it takes, which paths the board refuses to push | Owner | New |
| Environment block (generated per run) | No GPU, which network exits exist, CPU, memory and time limits, that the agent cannot push or start CI | Worker, from the run's real profile, so it cannot drift | New `{Environment}` placeholder |
| Repo instructions (`CLAUDE.md`, `AGENTS.md`) | How to build, test and capture in that repo | Owner, through merges | The step loop starts mirroring them per harness (`AgentInitFileResolver`), as other states already do |
| Repo skills (`.claude/skills/`) | Longer how-tos the agent loads only when it needs them (for example "how to render stills in this sandbox") | Owner, through merges | Enabled with this plan: `Skill` joins the allowed and default tool lists (D29). Claude and Qwen only |

The prompts must say which commands the agent may run itself (the free-form `check`, the project's build and tests) and which run only on the board (catalog checks). What a whitehole agent would read for a step naming `capture` and `fps`:

```
## Checks the board runs after you finish (you cannot run these)
- capture (on this machine, no GPU, no network, about 10 min): builds your commit, plays the
  tutorial reel to Beat 4 with software rendering and keeps 6 stills as evidence.
  Frame rates from it mean nothing.
- fps (GitHub Actions on the min-spec laptop, about 40 min): the frame-rate test. Fails when
  p95 > 33.3 ms or p99 > 100 ms.

## This run
No GPU. Network: the egress proxy's allowlist only. 2 CPUs, 6 GB, 2 hours.
You cannot push, open pull requests or start CI. The board will not push changes to
.github/, .gitmodules, .lfsconfig, .gitattributes or tools/fps-test.ps1: a step that
changes them fails.
```

**Why not an MCP tool** ("capture now", "run the frame-rate test now")? A call would block the agent for up to 30 minutes. CI needs a pushed commit, and agents cannot push. A tool would also add a credentialed surface. An MCP tool is the right shape only for a mid-run action that needs a credential or host resource the container must not hold (Tripo is the example). It would then be a tool on the existing `tool-gw` (per-run token, budget, call log), not a new server.

**Skills: allowed, but not the channel for checks.** Until this plan, `Skill` was refused only because the P3-2 tool allowlist named seven tools and nothing else; it was never judged risky. It is now on the allowed and default lists (D29):
- A skill is markdown from the repo, which the agent could already `Read`. It cannot add tools beyond `--tools`, nor MCP servers (`--strict-mcp-config`). The container home is an empty tmpfs, so the owner's own skills never reach it; the CLI's bundled skills do, and the ones that need banned tools (subagents, schedules) simply fail.
- Both pinned CLIs keep it: 2.1.126 and 2.1.336 list `Skill` and a repo skill in the init line (`AgentIsolationTests.ToolsProof_DefaultToolsLoadTheRepoSkills_StillNoMcp`).
- Checks stay in the prompt anyway: it is the one channel every harness (Claude, Codex, Qwen) reads, and a check must be described the same way to all of them. Codex's skill loading is unverified.
- Skills written for the owner's desktop mislead a sandboxed agent. Whitehole's `tutorial-reel` checks `nvidia-smi`, asks peer sessions for the GPU, opens a game window and sends the file to the owner. The environment block says what the run lacks; a project that wants sandbox how-tos should add separate skills for them (for example `render-stills-in-sandbox`).

**The agent may still render for itself.** A project overlay image with Godot and lavapipe ([ProjectOverlays.md](../ProjectOverlays.md) has a Godot example) lets the agent look at its own stills while it iterates. That evidence is labelled the agent's.

## Design

### 1. Push guard (first; fixes a gap that exists today)

Today `StepLoopRunner` pushes every attempt's branch to `origin` before review (`StepLoopRunner.cs:446`), and `AgentRunner` pushes `commit_and_push` states. On GitHub a push runs every workflow in the pushed commit whose trigger matches, including one the agent just added, with the repository's secrets and on its self-hosted runners.

- Before **every** board push (step loop branch and attempt refs, `AgentRunner` commit-and-push, candidate promotion), `GitWorkspaceManager.GuardPushAsync` compares the commit's tree with a trusted baseline (the fetched `origin/{default}` merge base) using `git diff --raw -z --no-renames --no-abbrev`.
- **Refused paths** (exact paths and directory prefixes, no glob engine): `.github/`, `.gitmodules`, `.lfsconfig`, `.gitattributes` at any depth, plus each catalog check's `protects` list. Additions, deletions, mode changes, symlinks and gitlinks all count. A path the guard cannot parse, or a failed inspection, refuses.
- **Refusal** = no push, the attempt fails with a BLOCKER naming the paths ("The board does not push changes to {paths}. Make these changes yourself."). The owner makes such changes by hand. `StepLoop:PushGuard:ExtraPaths` adds project paths.
- This ships on its own, before the checks, and is worth having even if the rest of P4-5 waits.

### 2. The check catalog (worker config)

Under `StepLoop:Checks` in the worker's own config. The tracked `.aiboard/appsettings.json` cannot set it (`ConfigLayerGuard` allows four keys), and the workflow file is not used because a tracked `.aiboard/workflow.json` can choose it (C17).

```json
"StepLoop": { "Checks": {
  "capture": {
    "Kind": "container",
    "Describe": "Builds your commit and plays the tutorial reel to Beat 4 with software rendering; keeps 6 stills as evidence. Frame rates from it mean nothing.",
    "Image": "whitehole-capture@sha256:...",
    "Command": "/opt/board/capture.sh --until 'Beat 4' --stills 6",
    "Cpus": 8, "Memory": "12g", "TimeoutMinutes": 30, "Expect": { "Png": 6 }
  },
  "fps": {
    "Kind": "github",
    "Describe": "Frame-rate test on the min-spec laptop; fails when p95 > 33.3 ms or p99 > 100 ms.",
    "Repo": "OWNER/whitehole", "Workflow": "board-fps.yml", "Ref": "mainline",
    "TimeoutMinutes": 90,
    "Protects": ["tools/fps-test.ps1", "tools/ci-lib.ps1"]
  }
} }
```

- **Startup validation.** Names match `^[a-z][a-z0-9-]{0,31}$`; `Kind` is `container` or `github`; `Describe` is required, at most 400 characters. Container: an image pinned by digest, `Command`, `Cpus`, `Memory`, `TimeoutMinutes` (at most 120), `Expect`. GitHub: `Repo` as `owner/name`, a workflow file name, `Ref`, `TimeoutMinutes`.
- **The command comes from the image, not from the commit,** so the agent cannot edit the capture script. The game code it runs is the agent's; that is what is being checked.
- **The contract** gains `checks: ["capture", "fps"]` per step, and REWORK fixes may name them too. An unknown name makes the contract invalid (a step ERROR, as today). The names are stored on `task_step` when the plan is proposed, so the owner approves exactly which checks run. Plan review lists them.
- **Prompts.** `write_contract.md` gets `{CheckCatalog}` (name, describe, time). `run_step.md` gets `{Checks}` (the step's named checks) and `{Environment}`.

### 3. Capture checks

Extend `StepCheckRunner` (it already has an image, CPU, memory and a timeout: `StepCheckRunner.cs:5-13`); no new runner.

- **Workspace.** A fresh detached checkout of the exact attempt commit. LFS files come only from the local LFS store (`GIT_LFS_SKIP_SMUDGE=1`, then `git lfs checkout`; a missing object fails the check, nothing is fetched, so the commit's `.lfsconfig` cannot redirect a download). Checkout time is budgeted apart from the container's timeout (git defaults to 30 s per call). Capture checks get **no `.git` mount**.
- **Container.** The catalog image (non-root, pinned by digest), `--network none`, `--cap-drop ALL`, `no-new-privileges`, the pids limit, `--read-only` root, tmpfs `/tmp` and home, the catalog's CPU and memory. `/out` is a size-capped tmpfs (256 MB); after the command the runner copies it out as one bounded tar stream and extracts only regular files (no links, hardlinks, devices or paths).
- **No cache across attempts.** Every attempt imports from scratch. If slice 2's measurement shows that is too slow, the capture image carries an import cache built from `mainline` (trusted, read-only), copied fresh into each run.
- **Evidence.** Files pass a shared, root-aware validator (regular files, allowed types, 50 MB each, at most 20). PNGs must decode, and the catalog's `Expect` count must be met or the check fails. Rows are written with a new `step_evidence.source` column (`agent`, `diff`, `check:{name}`), set by the worker, so a check's files are never confused with the agent's. The UI labels them "From the capture check (drawn by this step's code)".
- **Order.** A capture check runs only when the free-form check passed or there is none.

### 4. CI checks

- **Credential.** `~/.aiboard/github-ci.token` (override `AIBOARD_GITHUB_CI_TOKEN_FILE`): a fine-grained token for one repository, Actions read and write, file readable by the owner only. Read by the worker, registered with `SecretRedactor`; an override path is added to `AgentRunProfile.MountProblem`'s refused folders (the default `~/.aiboard` is refused already). HTTP errors and logs are redacted. Never the ambient `gh` login; never in an agent or check container.
- **Only after a confirmed push.** Dispatch happens only when the exact attempt commit is confirmed on the configured repository's card branch (a push problem, a missing `origin`, or an unchanged attempt means no dispatch and the check is `error`). Never `HEAD`.
- **Dispatch and follow by id.** `POST /repos/{repo}/actions/workflows/{workflow}/dispatches` with `ref` = the catalog `Ref` and input `sha` (full 40 hex), asking for the run details. The worker persists the returned `workflow_run_id` on the attempt and polls that run only. It checks that the run's repository, workflow path, event (`workflow_dispatch`) and branch match the catalog. No title matching.
- **Wait.** Poll every 30 s, holding the card's claim (renewals continue), up to `TimeoutMinutes`. If the worker stops, the next pickup resumes polling the stored run id before any requeue. An attempt rejected or abandoned cancels its run.
- **Result.** `success` is pass, `failure` is fail, anything else or a timeout is error ("No runner picked it up" while still queued). Evidence: one markdown item with the workflow, the run URL as plain text, the conclusion and the duration, labelled "From CI". No artifact download: the job itself fails when a threshold is exceeded.

### 5. Results on the attempt and in the UI

- Add `step_attempt.check_results` (jsonb): `[{name, kind, status, seconds, runId, url}]`. `check_status` becomes the worst of all (error, then fail, then pass). `check_output` keeps one section per check. Migration number at merge.
- **Auto-accept:** checkpoints mode, not `needsOwner`, no BLOCKER, at least one check actually ran and passed, and every named check passed. A skipped check never counts as a pass.
- Step Review lists each named check with its status (the CI URL as text) and labels evidence by source. Plan review lists each step's checks. Playwright: axe, keyboard, phone, dark.

### 6. What whitehole needs (owner, on whitehole's `mainline`)

- **`board-fps.yml`** on the default branch:
  - `workflow_dispatch` with input `sha`; the job rejects anything but 40 hex characters.
  - `permissions: contents: read`; no `secrets.*`; a runner label only this workflow uses.
  - Checks out the measuring tools from the workflow's own commit into one folder and the game at `sha` into another, both with `persist-credentials: false`, and fails unless the game checkout's HEAD equals `sha`.
  - Runs `tools/fps-test.ps1` from the trusted folder against the game folder; the job fails when a threshold is exceeded or the measurement did not run.
  - Today's `nightly.yml` is not suitable: a dispatch on a branch runs that branch's own workflow file and scripts, and its checkout leaves the job token in `.git/config`.
- **The capture image.** The spike Dockerfile plus `/opt/board/capture.sh` (build, import, record, extract stills), non-root, built by the owner and pinned by digest in the catalog. It lives in whitehole (`tools/board/`); `docs/ProjectOverlays.md` points to it.
- **No pull requests from `aiboard/*` branches.** `build-godot.yml` runs on pull requests with the pull request's own workflow file, on the MacBook runner. The board never opens one.

## Security

| Risk | Mitigation | Left open |
|---|---|---|
| A pushed agent commit runs its own workflow on GitHub (today) | Push guard: workflow, git-config and protected paths are never pushed | Owner-made changes to those paths are the owner's |
| Agent code runs in the capture container | No network, no secrets, no GPU, no `.git`, no capabilities, read-only root, non-root pinned image, bounded output, no shared cache | A container escape on this PC (true of every check today) |
| Agent code runs on the laptop's runner | Workflow and measuring tools from the trusted branch; `contents: read`; no secrets; no persisted credentials; HEAD verified; the laptop holds no logins (D3) | Code from one run can persist on the laptop and watch later jobs (GitHub's self-hosted runner warning). Accept for a dedicated machine, or use an ephemeral runner (decision 4) |
| The agent games the measurement | Tools from the trusted branch; protected paths never pushed | The game can cheat a number it reports about itself; the owner reviews the diff |
| A forged or wrong CI run is read | The run id comes from the dispatch response; repository, workflow, event and branch verified | — |
| The CI token leaks | Worker-only file, one repository, Actions only, redacted, never mounted | Its holder can start or cancel that repository's workflows |
| Captured files are shaped by agent code | Source label set by the worker; file and PNG checks; shown as files, never as HTML | The picture shows what the agent's code drew. That is the evidence |

## Slices

| # | Slice | Proof |
|---|---|---|
| 1 | **Push guard** (separate PR, first). `GuardPushAsync` at every board push, the refused-path list, BLOCKER refusal | A table over a real repo: add, delete, chmod, symlink, gitlink and an ancestor directory change under each refused path, a rename into `.github/`, a clean change elsewhere; the push never happens for a refused row (bare origin checked) |
| 2 | **Catalog and capture checks.** Worker config, contract `checks`, `{CheckCatalog}`, `{Checks}`, `{Environment}`, init-file mirroring in the step loop, capture runner, evidence `source`, `check_results`, auto-accept rule, Step Review and plan review lines. Starts by measuring a fresh whitehole checkout and cold import | Startup validation table; prompt render tests; a fixture image writes PNGs that show as check evidence (Playwright: axe, keyboard, phone, dark); bad output (link, device, oversize, non-PNG, too few) fails; a test of the `docker run` arguments; a whitehole capture step on a scratch project shows stills; times in `spikes/p4-5/results.md` |
| 3 | **CI checks.** Token file, dispatch after a confirmed push, run id, verification, resume after restart, cancel on reject | A fake GitHub handler table (run id returned, wrong repository or branch or event, queued past the timeout, cancelled, failure, success, 401, rate limited, worker restart mid-wait); one live run on a throwaway repository with a GitHub-hosted runner |
| 4 | **Live whitehole proof and docs.** `docs/WebBoard.md` (checks), `docs/ProjectOverlays.md` (capture image), README index, Decisions, memory bank | A whitehole step with `capture` and `fps`: stills on the card, the laptop's frame-rate result linked; a failing frame-rate run blocks auto-accept |

## Phase 4 exit row

Replaces "a whitehole frame-rate run on the laptop through the broker": **a whitehole step card shows stills from a capture check and the laptop's frame-rate result from CI, and a failing frame-rate run stops the step for the owner.**

## Owner decisions

1. **Drop the remote worker and the broker** (old P4-5 and P4-6). Recorded as D28; you asked for this rewrite.
2. **Amend D3:** agent-written game code may also run in a capture container on this PC with no network, no secrets and no GPU.
3. **Push guard default:** refuse agent changes to `.github/`, `.gitmodules`, `.lfsconfig` and `.gitattributes` in every target repository (recommended), or per project only.
4. **The laptop runner:** keep it as a dedicated machine that holds nothing and accept that a run can persist on it, or give the board's job an ephemeral runner.
5. **CI credential:** a fine-grained token file (recommended); the ambient `gh` login is not offered.

## Not in this plan

- Clips and the full reel (the capture script can add clips later; the board already accepts mp4).
- Real frame rates in a container (needs a GPU; the laptop's CI has one).
- Agents starting captures or CI during their run (an MCP tool).
- Tripo (D23).
- A second worker machine; a worker in a container.

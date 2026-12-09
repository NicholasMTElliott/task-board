# Decisions

One line per owner decision. Newest last. Plan: [Roadmap.md](Roadmap.md).

| ID | Date | Decision |
|---|---|---|
| D1 | 2026-12-07 | Approval mode is set per task. Default **Checkpoints**: approve flagged steps + task end; other steps auto-accept but stay viewable. **Every step** = approve each step. |
| D2 | 2026-12-07 | UI = React + TypeScript frontend, C# (ASP.NET Core) API. SignalR optional. |
| D3 | 2026-12-07 | Agent-written game code (captures, frame-rate runs) runs only on a dedicated, secret-free worker machine. |
| D4 | 2026-12-07 | Concurrent runs per subscription: owner-set cap, default 2. Extra jobs queue visibly. |
| D5 | 2026-12-07 | Remote access via Cloudflare Tunnel + Access (whitehole pattern). API also validates the Access JWT. |
| D6 | 2026-12-07 | Work happens in this repo on `mainline`, in small phases. |
| D7 | 2026-12-07 | Defaults: keep accepted step commits on merge (`--no-ff`); on quota exhaustion wait and announce, substitution needs owner OK; import only open local-board tickets. |
| D8 | 2026-12-07 | All harnesses stay supported and switchable by config: Claude, Codex, Qwen; Google at medium priority. Subscriptions over API keys where possible. |
| D9 | 2026-12-07 | Agents run only in hardened Docker containers. Host access only through deterministic, pinned broker scripts — never an LLM with a host shell. |
| D10 | 2026-12-07 | Drop Docker Sandboxes (`sbx`). Hardened plain Docker + egress allowlist is enough; subscription tokens go in via an env file kept outside the repo. Avoids enabling Windows Hypervisor Platform. |
| D11 | 2026-12-07 | Theme: keep cool slate + cobalt "needs you" + teal "working" with the review's contrast fixes; add a dark mode in the same family (follows the OS setting). |
| D12 | 2026-12-07 | Drop GitHub Projects and Trello board support, and the webhook queue path (PGMQ / Lambda / Cloudflare Worker). The worker, workflow format and storage are built for our own board only. GitHub stays only as a git remote. |
| D13 | 2026-12-08 | B7b: the Claude setup token reaches agent containers as the `CLAUDE_CODE_OAUTH_TOKEN` env var, redacted from logs, events and evidence. The agent can read it (as it can read today's copied sign-in) until the Phase 3 egress proxy; a credential proxy is not built now. |
| D14 | 2026-12-08 | Step commits: save the attempt commit before pushing; a refused push blocks auto-accept; merge refuses unless the remote tip equals the last accepted step's commit. Unreviewed code never merges. |
| D15 | 2026-12-08 | UX (from the 2026-12-08 review): after accepting a step or answering questions, stay on the receipt with "Review next" focused; no auto-advance. Inbox ties rank by priority, then tasks unblocked, then longest wait; the top card says why. Agent question batches stay all expanded (no one-at-a-time pager). Next stage is UX1 (decision-loading fix, quick wins, server-resolved proof, receipt and blockers). |
| D16 | 2026-12-08 | Local Qwen runs through `docker-claude-qwen` (Claude Code pointed at llama.cpp). `docker-opencode` is deprecated: no new roles use it; removal is a later cleanup. Basis: in the 0.5b smoke runs OpenCode made ~10× the model requests (2,058 vs 196), generated up to ~49k tokens per task, hit the 600 s cap, failed its own stderr 404 heuristic, and ignores the evaluator schema; Claude Code on the same model and settings (thinking off) was faster and passed more tasks. The decisive scored run was not needed. |
| D17 | 2026-12-09 | UX3: on screens 64 rem (1024 px) and wider, every decision card opens as inbox pane + Focus; Exit focus goes to the full card for that card only (no saved preference). The split uses the phone Focus behaviours, except the decision bar stays visible while typing; evidence keeps the desktop policy (inline video and text). New cards that need the owner are announced politely by name, once per card (id-based), never on renewals. |
| D20 | 2026-12-09 | Board server components (Postgres, migrations, API + UI, tunnel) run only in Docker; nothing of the board server runs on the host. The worker moves into Docker with Phase 3/4 (no Docker socket; a broker instead). Agents for specific projects may get host exceptions, each recorded as its own decision. Development and tests keep the host API on loopback with dev-login. Plan: [plans/BD1-board-in-docker.md](plans/BD1-board-in-docker.md). (D18/D19 are in PR #126.) |

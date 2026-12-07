# Phase 0 spikes

Throwaway proofs that unblock Phases 1–3. Plan: [docs/Roadmap.md](../../docs/Roadmap.md) §5.
Each spike folder has a `run.ps1` and writes `results.md`.

| # | Spike | Status | Proof |
|---|---|---|---|
| 0.1 | `claude -p` on subscription, hardened container | ✅ JSON result, no API key in env, via proxy; Console $0 / no API activity | [claude/results.md](claude/results.md) |
| 0.2 | Docker Sandboxes (`sbx`) on Win 11 Home | ⏳ needs owner admin check | — |
| 0.3 | Codex writable per-worker `auth.json` | ⏳ script ready; needs owner device-code login | [codex/results.md](codex/results.md) |
| 0.4 | Egress proxy allowlist | ✅ proxy layer (7/7); Claude runs tunnel only to api.anthropic.com; Codex pending 0.3 | [egress/results.md](egress/results.md) |
| 0.5 | Qwen4-35B-A3B via `docker-opencode` / `docker-claude-qwen` | ✅ both 5/5 valid + right outcome (small sample; not decisive) | [qwen/results.md](qwen/results.md) |
| 0.6 | `agy -p` headless in container | ⏳ (may slip) | — |
| 0.7 | Two concurrent `claude -p` on one login | ✅ both exit 0, no auth/rate errors | [claude/results.md](claude/results.md) |

Images: built with `-Tag spike` at current CLI versions (Claude 2.1.336, Codex 0.167.0, OpenCode 1.19.6).

## Findings

- OpenCode image template hard-codes the Qwen 3.6 model list; Qwen 4 needed a patched template. Generate the model list from config instead.
- Codex: use a dedicated login per worker (device code into a volume), not a copy of the host `auth.json` — rotating refresh tokens can invalidate the other copy.
- Squid in `ubuntu/squid` cannot log to `/dev/stdout` as user `proxy`; log to file.
- Claude subscription auth in a container = `CLAUDE_CODE_OAUTH_TOKEN` via `--env-file` from outside the repo; no `~/.claude` mount needed.

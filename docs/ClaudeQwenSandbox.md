# Claude-CLI-on-Qwen Sandbox How-To

This sandbox runs the **Claude CLI** inside Docker but redirects it to the **local llama.cpp proxy** (typically Qwen3.6 served by the sibling [`local-llm`](../../local-llm/) project) instead of `api.anthropic.com`. It is the only local-Qwen executor in the system.

It is **off by default** and independent of the other Docker executors. Follow this guide to enable it and verify it.

---

## How it works

| | `docker-claude-qwen` |
|---|---|
| CLI | Claude CLI (`claude`) |
| Image | `aiboard-agent-sandbox:latest` (reuses the existing Claude sandbox) |
| Schema enforcement | **Server-side** via the Claude CLI's `--json-schema` → tool-call mechanism, forwarded by the proxy and constrained by llama.cpp's `qwen3_coder` jinja template |
| Wire format | Anthropic Messages (`/v1/messages`) |
| Setup overhead | Synthetic `~/.claude/settings.json` + redirect env vars |
| Failure modes | Schema rejected at the wire; CLI errors with a clear message |

It is the right choice when you need wire-enforced schema reliability (the candidate-evaluation evaluator is the headline case). The candidate-evaluation feature ([docs/CandidateEvaluation.md](CandidateEvaluation.md)) is the data-driven path to deciding, per role, whether Qwen is close enough to Claude.

---

## 1. Prerequisites

| Requirement | Check |
|---|---|
| Docker daemon running | `docker info` |
| `llm-net` bridge network exists | `docker network ls \| Select-String llm-net` |
| `local-llm` compose project running | `docker ps \| Select-String llama-server` |
| Egress proxy running and attached to `llm-net` | `pwsh scripts/egress-proxy.ps1 status` (`up` attaches it) |
| Claude sandbox image built | `docker images aiboard-agent-sandbox` |
| `.NET` worker built | `dotnet build` succeeds |

If `llm-net` is missing, start the sibling project first:

```powershell
cd ..\local-llm
docker compose up -d
```

If the Claude sandbox isn't built:

```powershell
.\scripts\build-sandbox.ps1
```

This is the same image used by `docker-claude-cli` (real Anthropic) — no separate image is needed for the Qwen-target variant. The Qwen redirect happens entirely at runtime via env vars.

---

## 2. Enable the executor

Set `AgentExecutor` to a Docker mode (`docker-claude-qwen`, `docker-claude-cli` or `docker-codex`). The worker fails fast if Docker is unavailable. Every Docker mode registers this executor; with `AgentExecutor` unset, the worker runs the stub:

```powershell
$env:AgentExecutor = "docker-claude-qwen"
```

At startup the worker logs:

```
DockerClaudeQwenAgentOptions: ImageName=aiboard-agent-sandbox:latest, Network=aiboard-slot-01..16 (one per container), ProviderBaseUrl=http://llama-server:8080, ModelName=qwen3.6-35b-a3b, AttributionHeader=off, NonessentialTraffic=off
Claude→Qwen executor registered. The agent reaches the local model through the egress proxy, which must be attached to 'llm-net' (start the local-llm compose project, then `pwsh scripts/egress-proxy.ps1 up`).
```

**How the container reaches the model.** The agent container is alone on an internal `aiboard-slot-NN` network, never on `llm-net`. The egress proxy is attached to `llm-net` and forwards plain HTTP for `llama-server` and `llm-proxy` on port 8080 only (the ComfyUI port 8188 is denied). The Claude CLI sends an ordinary `POST http://llama-server:8080/v1/messages` through the proxy. `start.ps1` and `egress-proxy.ps1 up` attach the proxy when `llm-net` exists, and the worker checks it before every Qwen run (the card stays in its column with the fix command in the log if not). Before you `docker compose down` the local-LLM stack run `docker network disconnect llm-net aiboard-egress-proxy`. Details: [DockerSandbox.md → Network and limits](DockerSandbox.md#network-and-limits).

The `AttributionHeader=off` and `NonessentialTraffic=off` lines confirm the cache-friendliness toggles are active — both prevent Claude CLI from busting llama.cpp's prefix cache or hitting `api.anthropic.com` for telemetry.

### Optional tuning (`appsettings.json`, `DockerAgents:ClaudeQwen` section)

```json
{
  "DockerAgents": {
    "ClaudeQwen": {
      "ImageName": "aiboard-agent-sandbox:latest",
      "MemoryLimit": "6g",
      "ProviderBaseUrl": "http://llama-server:8080",
      "AuthToken": "local",
      "ModelName": "qwen3.6-35b-a3b",
      "MaxBudgetUsd": 50.00,
      "TimeoutSeconds": 7200,
      "InactivityTimeoutSeconds": 1200,
      "DisableAttributionHeader": true,
      "DisableNonessentialTraffic": true,
      "PerformanceVolumes": []
    }
  }
}
```

| Key | Default | Purpose |
|---|---|---|
| `ImageName` | `aiboard-agent-sandbox:latest` | Reuses the existing Claude sandbox. |
| `MemoryLimit` / `CpuLimit` / `PidsLimit` / `TmpSize` / `HomeSize` | `6g` / `2` / `1024` / `512m` / `1g` | Limits of the shared hardened profile; see [DockerSandbox.md → Network and limits](DockerSandbox.md#network-and-limits). `NetworkMode` and the Docker-socket options were removed. |
| `ProviderBaseUrl` | `http://llama-server:8080` | **No `/v1` suffix** — Claude CLI's Anthropic Messages adapter appends `/v1/messages` itself. |
| `AuthToken` | `local` | llama.cpp accepts any non-empty token; this is a local dummy. |
| `ModelName` | `qwen3.6-35b-a3b` | **Default** model when the workflow role doesn't pin one. Per-role `model` overrides this. |
| `MaxBudgetUsd` | `50.00` | Per-call cost ceiling forwarded as `--max-budget-usd`. Generous since Qwen is free; the flag is still set so we exercise the same code path as real-Anthropic runs. |
| `TimeoutSeconds` | `7200` | Hard wall-clock cap. The inactivity timer is the normal stuck detector. |
| `InactivityTimeoutSeconds` | `1200` | Stuck detector; kills the process when no stdout/stderr has appeared for N seconds. Set null to disable. |
| `DisableAttributionHeader` | `true` | Sets `CLAUDE_CODE_ATTRIBUTION_HEADER=0` so the CLI doesn't change request headers per call (which busts the prefix cache). Recommended on per the model card. |
| `DisableNonessentialTraffic` | `true` | Sets `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1` so the CLI doesn't ping `api.anthropic.com` for telemetry / feature flags. |
| `ContainerNamePrefix` | `aiboard-cq` | Prefix on container names: `aiboard-cq-{projectHash}-{cardId}-{rand}`. |
| `RateLimitPatterns` | `[]` | Operator-extensible stderr substrings, merged with the built-in Anthropic patterns. |
| `PerformanceVolumes` | `[]` | Workspace-relative dependency/cache directories to shadow with Docker named volumes. Use only for reproducible folders such as `node_modules`, `.pnpm-store`, `.gradle`, `target`, or `.godot/imported`. |
| `PerformanceVolumeOwner` | `agent:agent` | Owner applied the first time a performance volume is initialized. Empty skips ownership initialization. |

Performance volumes are opt-in and deterministic per worktree/path. They help when a project's tests traverse large dependency trees through Docker Desktop's Windows bind-mount layer; source files and commit-required build outputs should stay on the normal worktree bind mount.

### How the credential staging works

Unlike `docker-claude-cli` (real Anthropic), this executor does **not** mount the operator's `~/.claude` from the host — that would risk leaking real Anthropic credentials into a Qwen-target run. Instead the mount builder writes a synthetic config to a temp dir on each call and binds only its two files, read-only, into `~/.claude` (which is an agent-owned in-memory folder, so the CLI can write its session state there on any host):

- `settings.json` — `hasCompletedOnboarding: true` (bypasses CLI onboarding) plus the env-var overrides as a backup signalling layer.
- `credentials.json` — dummy `{ "anthropicApiKey": "local" }` so the CLI's startup credential probe finds a file.

The temp dir is mounted RW at `/home/agent/.claude` and cleaned up when the mount context disposes. Connection routing is *also* forwarded as docker `-e` env vars (`ANTHROPIC_BASE_URL`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_API_KEY`, `ANTHROPIC_MODEL`) — belt and braces, so the CLI honours the override regardless of which path it reads first.

---

## 3. Route a role to it

```json
"gate_checker": {
  "model": "qwen3.6-35b-a3b",
  "provider": "docker-claude-qwen",
  "systemPromptFile": "prompts/gate_checker.md"
},
"senior_engineer": {
  "model": "qwen3.6-35b-a3b-think",
  "provider": "docker-claude-qwen",
  "systemPromptFile": "prompts/senior_engineer.md"
}
```

The `model` field selects between the two Qwen variants; the proxy's `-think` alias rewrites the request to enable reasoning without changing the underlying weights or endpoint.
---

## 4. A/B test against Claude

The candidate-evaluation feature can pit Qwen against Claude on the same task. Configure a step with two candidates:

```json
{
  "name": "implement",
  "role": "implementer",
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

The evaluator picks a winner per run; per-(role, provider) win rate, average quality score, and average duration accumulate in `v_provider_role_metrics` over time. After enough runs you can decide whether to standardise on one or keep both.

See [docs/CandidateEvaluation.md](CandidateEvaluation.md) for the full mechanics.

**A note on shared local LLM capacity**: candidate execution is fully parallel for all providers via one `Task.WhenAll`. Because several `docker-claude-qwen` candidates can target the same `llama-server`, protect that backend with the `local-llm` resource instead of relying on provider ordering. A workflow that uses `docker-claude-qwen` gets it with capacity 1 per host and no config; the cap is a database lease, so it also holds across worker processes. Set another capacity only if your server runs more slots:

```json
"Resources": {
  "LocalLlm": { "Capacity": 1 }
}
```

(The old `ResourcePool` section with a `local-llm` pool still works, with a deprecation warning. Move it to `Resources:LocalLlm:Capacity`; having both is a startup error.) When the GPU is busy with something outside the board (an owner hold file, or the read-only `nvidia-smi` sample), a new `local-llm` lease waits too. See [Agent.md §10.3](../Agent.md).

---

## 5. Useful diagnostics

- Orphan cleanup: startup warns on leftover `aiboard-cq-*` containers from prior crashed runs.
- Stderr signatures (via `CliFailureHintDetector.ClaudeQwenSignatures`) catch Network / Model / Auth / Config / Schema failures and surface a category + actionable hint at the top of the error log.
- The executor logs effective `ModelName` and `ProviderBaseUrl` at Info on every run — verify the expected values appear in logs.
- If you see `hasCompletedOnboarding`-related errors, the synthetic settings.json failed to mount; check the mount-context disposal logs for hints about the temp dir.

---

## 6. Known limitations

- **Single-slot server.** `local-llm`'s `llama-server` runs with `--parallel 1`. Candidate execution still starts all candidates in parallel; the `local-llm` resource (capacity 1 per host, `Resources:LocalLlm:Capacity`) serializes only the shared backend calls. Orchestrator polling runs one card at a time.
- **128K context ceiling.** llama.cpp is configured for 128K. Oversized prompts fail at the server boundary (stderr hint category `Model`).
- **Claude CLI version drift.** The CLI evolves; flag changes between versions are caught by stderr-signature category `VersionDrift`. If you see this, the CLI image needs rebuilding against the same Claude CLI version your real-Anthropic `docker-claude-cli` runs on, so the two stay aligned.
- **No session reuse (yet).** The real-Anthropic `docker-claude-cli` supports `IAgentExecutorSession` for multi-step container reuse; this Qwen-target variant does not. Each step spawns a new container. Reasonable for the candidate-evaluation use case (each candidate uses a different worktree mount anyway), but if you route this executor to non-candidate workflow roles you'll pay a fresh container startup per step. Add it if the latency matters.
- **Telemetry-vs-cache trade-off.** `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1` suppresses Claude CLI's feature-flag checks. If a future CLI feature requires those checks to enable, you'll need to set the flag back to `0` and accept the prefix-cache cost.

---

## 7. Project-specific tooling

This executor reuses the Claude sandbox image (`aiboard-agent-sandbox:latest`) — overlays you build for `docker-claude-cli` apply here automatically. See [ProjectOverlays.md](ProjectOverlays.md) for the `FROM aiboard-agent-sandbox:latest` pattern; remember to set both `DockerAgents:Claude:ImageName` and `DockerAgents:ClaudeQwen:ImageName` to the same overlay tag.

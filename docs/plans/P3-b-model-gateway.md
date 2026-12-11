# P3-b: model gateway as the only route to Claude

Phase 3 core, slice P3-b of [P3-research-and-tool-services.md](P3-research-and-tool-services.md) (D18 decision 3, D19). Spike: [spikes/p3-b/results.md](../../spikes/p3-b/results.md). One PR.

## Bottom line

- A new service, **`model-gw`** (C#, container `aiboard-model-gw`), sits on the internal `aiboard-agents` network. It is the only way an agent reaches Anthropic. Provider domains `.anthropic.com`, `.claude.ai`, `.claude.com` leave the egress proxy list.
- Agent containers no longer hold the real Claude token. They get a **signed per-run token** (HMAC, expires with the run) and `ANTHROPIC_BASE_URL=http://model-gw:8080`. The gateway checks it, swaps in the real token, and forwards **only `POST /v1/messages`** with **custom tools only**: no server tools (web search, web fetch, code execution), no `mcp_servers`, no tool betas. Spike: works on Claude CLI 2.1.126 and 2.1.336.
- **Host-login mode ends for Docker Claude** (D24). It copied `~/.claude` (the real credential) into the container. A setup token in `~/.aiboard/claude.env` becomes required.
- **Codex keeps its proxy tunnel** to `.openai.com`/`.chatgpt.com` until its spike can run (quota, after 2026-12-13). Recorded as accepted risk in D24, not claimed closed. Hosted web search is already off (P3-2).
- Qwen is unchanged (local server, no provider credential).

## Facts (mainline after P3-2; anchors re-checked during implementation)

- Spike (`spikes/p3-b/results.md`): the CLI accepts any string in `CLAUDE_CODE_OAUTH_TOKEN`; calls only `POST /v1/messages?beta=true` (SSE); sends `Authorization: Bearer`, `anthropic-beta` starting `oauth-2025-04-20`, `anthropic-version`, `x-app`, `x-claude-code-session-id`, `x-stainless-*`; body keys `context_management, max_tokens, messages, metadata, model, stream, system, thinking, tools`; tools have no `type`. Direct `https://api.anthropic.com` through the proxy is reachable today.
- Proxy list `docker/egress-proxy/allowlist.txt` (providers + npm/NuGet/PyPI), asserted exactly by `EgressProxyConfigTests`. Owner additions: `%USERPROFILE%\.aiboard\egress\allowlist.txt`, validated by `scripts/egress-proxy.ps1`.
- Compose service `egress-proxy` (`docker-compose.yml:82-112`, `profiles: [agents]`, networks `agents` + `egress`); driven only by `scripts/egress-proxy.ps1 up|reconfigure|rotate|status`, called by `start.ps1 -Workspace` and CI.
- Token mode today: `ClaudeTokenFile.Resolve` (`W/Clients/ClaudeTokenFile.cs`); `DockerClaudeMountBuilder.AddTokenModeAsync` (`:107`) writes the real token into a per-run `--env-file` (`DockerClaudeAgentExecutor.cs:489`); host login copies `~/.claude` (`DockerClaudeMountBuilder`). `AgentRunProfile` sets proxy env and `NO_PROXY` (`AgentRunProfile.cs:74-76`). `EgressCheck` (`W/Clients/EgressCheck.cs`) checks network + proxy before every container.
- Every Claude agent call (main, gate, optional, candidates, evaluator, merge resolver, step loop) goes through `DockerClaudeAgentExecutor` or `DockerClaudeQwenAgentExecutor`.

## Design

### Run token (`lambda/src/TaskBoard.RunTokens`, new class library)

- Format `aiboard1.{payload}.{mac}`; `payload` = base64url(JSON `{v:1, run, card, project, provider:"claude", exp}`), `mac` = base64url(HMAC-SHA256(key, "aiboard1." + payload)). `exp` = unix seconds = now + `TimeoutSeconds` + 10 min.
- Key: 32 random bytes, base64url, in `%USERPROFILE%\.aiboard\model-gw.key` (`AIBOARD_MODEL_GW_KEY_FILE` overrides). Created by `egress-proxy.ps1 up` when missing (folder 0700 when it creates it, file never printed). The worker reads it (`ModelGateway:KeyFile`, default that path); the gateway gets it as a compose secret. Strict format check (43 base64url chars, no BOM/CR/LF), like the DB password.
- `RunToken.Issue(key, claims)` / `RunToken.Verify(key, token, now) → claims | reason`. Constant-time compare. Referenced by Worker and ModelGateway (R2's tool gateway reuses it).

### Gateway (`lambda/src/TaskBoard.ModelGateway`, ASP.NET Core minimal; image `aiboard-model-gw:local` from `docker/model-gw/Dockerfile`)

- Kestrel `http://0.0.0.0:8080`. Routes: `POST /v1/messages` (any query string). Anything else → 404 JSON. `GET /healthz` → 200 (container healthcheck only).
- Auth: exactly one `Authorization: Bearer <run token>`, verified, unexpired, `provider = claude`. Any `x-api-key` header → 401. Failure → 401 with a reason code, never the token.
- Body: ≤ 32 MB, JSON object. Refuse (403, reason in the log and the JSON error):
  - a top-level key outside the allowlist `model, messages, system, max_tokens, metadata, stream, thinking, tools, tool_choice, temperature, top_p, top_k, stop_sequences, context_management, service_tier`;
  - any `tools[]` item whose `type` is present and not `"custom"`;
  - `mcp_servers` or `container` (both outside the allowlist anyway);
  - an `anthropic-beta` value containing `mcp`, `code-execution`, `web-search`, `web-fetch`, `computer-use`, `files-api` or `skills`.
  New CLI fields fail closed; a harness upgrade re-runs the spike and the integration test.
- Forward to `https://api.anthropic.com` (`ModelGateway:AnthropicUpstream`, test override only; startup refuses a non-https value outside Development). Request headers copied from an allowlist (`anthropic-version`, `anthropic-beta`, `content-type`, `accept`, `user-agent`, `x-app`, `x-claude-code-session-id`, `x-stainless-*`), plus `Authorization: Bearer <real token>`. Direct connection (no proxy); the gateway is on `aiboard-egress`.
- Response: status, `content-type`, `request-id`, `retry-after`, `anthropic-ratelimit-*` copied; body streamed with `HttpCompletionOption.ResponseHeadersRead` and flushed per read (SSE). 429 and errors pass through unchanged, so the CLI's rate-limit detection still works.
- Real token: compose secret file (`claude.env` format, parsed by the same strict rules as `ClaudeTokenFile`; the parser moves to `TaskBoard.RunTokens` or is shared by link). Re-read when the file's mtime changes, so a new token needs no restart. Missing or invalid → 503 `{"error":"model gateway has no Claude token"}`.
- Log: one JSON line per request to stdout: time, run, card, project, path, model, status, verdict (`forwarded|refused-*`), reason, request/response bytes, duration. Never bodies, never a token. `SecretRedactor`-style guard: the log writer refuses to write the real token or the key (test).
- Hardened compose service `model-gw`: `profiles: [agents]`, `container_name: aiboard-model-gw`, read-only root, `cap_drop: ALL`, `no-new-privileges`, non-root, `pids_limit`, `mem_limit: 256m`, tmpfs `/tmp`, networks `agents` + `egress`, secrets `claude_token` (`${AIBOARD_CLAUDE_TOKEN_FILE:-${USERPROFILE:-${HOME}}/.aiboard/claude.env}`) and `model_gw_key` (`${AIBOARD_MODEL_GW_KEY_FILE:-…/model-gw.key}`), healthcheck on `/healthz`.

### Scripts

- `egress-proxy.ps1 up|reconfigure`: also ensures the key file, builds `aiboard-model-gw:local` (`docker compose --profile agents build model-gw`) and runs `up -d --no-deps model-gw`. **Only when `claude.env` exists**: a missing secret source makes Docker create a folder there, which would break `ClaudeTokenFile`. Without it: warning "Claude runs need ~/.aiboard/claude.env; the model gateway is not started". `status` shows the gateway. Refuses a foreign-project container named `aiboard-model-gw`.
- Owner allowlist validation refuses `anthropic.com`, `claude.ai`, `claude.com` and their subdomains ("Claude goes through the model gateway (P3-b)").
- CI `build-and-test`: writes a dummy `claude.env` (fake token) and runs `egress-proxy.ps1 up`, so the gateway runs for the integration tests.

### Worker

- `ModelGatewayOptions` (`ModelGateway:{Url=http://model-gw:8080, KeyFile}`).
- `DockerClaudeAgentExecutor` (Claude, not Qwen): the per-run env file holds `CLAUDE_CODE_OAUTH_TOKEN=<run token>` and `ANTHROPIC_BASE_URL=<Url>`; `NO_PROXY` adds `model-gw`. The real token is no longer written anywhere the container sees. The run token is issued per container (`run` = container name).
- Host login removed: in Docker mode with any Claude provider referenced, startup requires a valid `claude.env` and a valid key file. `TokenFile=""` → startup error naming D24. Host-login code paths in `DockerClaudeMountBuilder` are deleted; the synthetic `~/.claude` (onboarding settings) stays.
- `EgressCheck`: for Claude runs also checks `aiboard-model-gw` is running, healthy and on `aiboard-agents`; failure → `EgressUnavailableException` (card stays, retried).
- `ClaudeTokenFile` still validates the file at startup (clear errors for the owner) and registers the token with `SecretRedactor`.

### Tests and proof

- `lambda/tests/TaskBoard.ModelGateway.Tests` (new): WebApplicationFactory + fake upstream handler. Forwards with the real token and only allowlisted headers; each refusal (path, method, missing/wrong/expired/foreign-provider token, `x-api-key`, unknown key, server tool type, `mcp_servers`, beta); SSE body arrives in chunks before upstream completes; 429 + `retry-after` pass through; token file swap picked up; missing token → 503; log lines never contain the token or key.
- `RunToken` unit tests: round trip, tamper, expiry, wrong key, malformed.
- `AgentIsolationTests` (Docker, CI): from a probe container with the real `AgentRunProfile` flags: `https://api.anthropic.com` through the proxy is refused (squid 403); `getent hosts example.com` fails; `POST http://model-gw:8080/v1/messages` with a server tool → 403, with no token → 401. Executor arg/env tests: the env file holds the run token and base URL, never the real token.
- `EgressProxyConfigTests`: new exact list without the Anthropic domains.
- **Real proof (owner-approved 2026-12-11):** one real step on a scratch project with `AgentExecutor=docker-claude-cli`, Haiku, through the running gateway: the card moves, the gateway log shows `forwarded 200` with the run's card id, the agent container's `env` shows only the run token. Results appended to `spikes/p3-b/results.md`.

## Slices (one PR)

| # | Slice | Proof |
|---|---|---|
| 0 | Spike results committed (done) | `spikes/p3-b/results.md` |
| 1 | `TaskBoard.RunTokens` (token + key file + shared `claude.env` parser) | unit tests |
| 2 | `TaskBoard.ModelGateway` + Dockerfile + tests | gateway tests |
| 3 | Compose service, `egress-proxy.ps1`, allowlist change, CI | script run locally; `EgressProxyConfigTests` |
| 4 | Worker: options, run token in env file, host login removed, `EgressCheck` | executor/startup tests; `AgentIsolationTests` additions |
| 5 | Real proof + docs (`docs/DockerSandbox.md` "Model gateway", WebBoard/QUICKSTART key file note, Agent.md, Roadmap Phase 3, Decisions D24, README index if a new doc) + memory bank | real run recorded |

## Risks

- A new Claude CLI field or endpoint fails closed until added; the error names the refused key, so the fix is quick.
- The real token still sits in the gateway container (owner-run, not reachable by agents except through the narrow API). The gateway has no shell tools exposed and no write mounts.
- Agents can still spend the owner's subscription on any prompt (that is their job); limits stay per-run budgets in the CLI.
- Codex: still a CONNECT tunnel to OpenAI until its spike (D24).
- Rotating `model-gw.key` invalidates running agents' tokens; do it between runs.

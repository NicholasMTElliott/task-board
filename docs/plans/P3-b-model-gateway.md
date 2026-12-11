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

- Format `aiboard1.{payload}.{mac}`; `payload` = base64url(JSON `{v:1, aud:"model", run, card, project, provider:"claude", exp}`; `aud` is checked by each service, so a model token is useless at the tool gateway (P3-3, `aud:"tools"`) and the reverse; `Verify` takes the expected `aud`), `mac` = base64url(HMAC-SHA256(key, "aiboard1." + payload)). `exp` = unix seconds = now + `TimeoutSeconds` + 10 min.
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

## Review amendments (Fable, 2026-12-11: "sound with changes"). Binding: where they differ from the Design text above, these win.

**A1. Proxy policy can't go stale (H1).** `egress-proxy.ps1 up|reconfigure` always ends with `squid -k reconfigure` (and `--force-recreate` when the container's config mount points at another checkout). New file `docker/egress-proxy/policy-version` (one integer, bumped by this stage to 2). `EgressCheck` reads it with `docker exec aiboard-egress-proxy cat /etc/aiboard/proxy/policy-version` and compares to `EgressCheck.RequiredPolicyVersion`; a mismatch → `EgressUnavailableException` "the egress proxy runs an old policy; run pwsh scripts/egress-proxy.ps1 up from this checkout". The `aiboard-model-gw` image carries label `aiboard.policy-version`, checked the same way.

**A2. Body rules are an allowlist at every level (H2, H3, H4; second spike pass in results.md).**
- Request: `Content-Type: application/json` (charset allowed), no `Content-Encoding`, query empty or exactly `beta=true`, path exactly `/v1/messages`, method POST, HTTP/1.1.
- Parse with `JsonDocument`; reject duplicate property names at every level, trailing bytes, depth > 64. Forward the original bytes only after validation.
- Top-level keys: `model, messages, system, max_tokens, metadata, stream, thinking, tools, tool_choice, temperature, top_p, top_k, stop_sequences, context_management, output_config`. `output_config` keys: `effort` only. `context_management.edits[].type`: `clear_thinking_20251015` only. `metadata` keys: `user_id` only. `tools[]` keys: `name, description, input_schema, cache_control`; no `type` (or `type: "custom"`).
- Content blocks (in `system` and `messages[].content`, recursive into `tool_result.content`): `text`, `thinking`, `redacted_thinking`, `tool_use`, `tool_result`, `image` and `document` only with `source.type` `base64` (or `text` for document). Anything else (`url`/`file` sources, `server_tool_use`, `web_search_tool_result`, `mcp_tool_use`, `container_upload`, `search_result`, unknown) → 403 naming the type. `cache_control` allowed on any block.
- `anthropic-beta`: values split on commas across all header instances; every value must be in the exact allowlist `claude-code-20250219, oauth-2025-04-20, interleaved-thinking-2025-05-14, context-management-2025-06-27, prompt-caching-scope-2026-01-05, effort-2025-11-24, thinking-token-count-2026-05-13, thinking-display-updates-2026-08-18, extended-cache-ttl-2025-04-11` (2.1.126 + 2.1.336). The gateway always sends `oauth-2025-04-20`.
- Validation happens before any upstream connection.

**A3. Gateway errors are recognisable (M6).** Every gateway-made response is Anthropic-shaped `{"type":"error","error":{"type":"aiboard_gateway","message":"…"}}` with `x-should-retry: false`. `DockerClaudeAgentExecutor` maps a run whose stderr/stdout carries `aiboard_gateway` with 401/502/503 → `ModelGatewayUnavailableException : AgentEnvironmentUnavailableException` (card stays, retried later); 403 → an in-band ERROR whose detail names the refused field (no role fallback). `/healthz` returns 503 while no valid token is loaded, so `EgressCheck` catches it.

**A4. Secret files (M7, L11, L12).**
- One token path for worker and gateway: `AIBOARD_CLAUDE_TOKEN_FILE` env, else `%USERPROFILE%\.aiboard\claude.env`. `DockerAgents:Claude:TokenFile` becomes a removed key (startup error naming the env var); tests use a seam (`DefaultPathOverride`).
- No mtime reload: `egress-proxy.ps1 up|reconfigure` and a new `egress-proxy.ps1 rotate-key` restart the gateway (`up -d --no-deps --force-recreate model-gw`). Docs: after replacing `claude.env`, run `reconfigure`.
- File modes on Linux: key file 0644 inside a 0700 folder when the script creates it (non-root gateway must read the secret; same as D22). CI writes its dummy `claude.env` 0644.
- Key file: registered with `SecretRedactor`; its folder added to `AgentRunProfile.MountProblem` (like `ProtectedFile`).
- Each issued run token is registered with `SecretRedactor` (tripwire catches it in files, events, commits).
- `ModelGateway:Url` must be `http://model-gw:8080` (startup error otherwise; tests construct options directly). The key path comes only from `AIBOARD_MODEL_GW_KEY_FILE` or the default.

**A5. Host-login removal, full list (M8).** `W/Program.cs:536-556`; `DockerClaudeAgentExecutor.cs:57-90` (the "proceeding without workspace mounts" branch becomes fail-closed); `ClaudeAuth.HostLogin`; `DockerClaudeMountBuilder.cs:51,71-75,147-365`; `DockerClaudeAgentOptions.CredentialPath`/`CredentialMountPoint` (removed keys → startup error); `scripts/start.ps1:454-465`; tests `T/TestAssemblyInit.cs` (default token path → a token + key fixture), `DockerClaudeMountBuilderTests.cs` (host-login cases deleted or converted), `ClaudeTokenFileTests.cs:154-191`, `DockerClaudeMountBuilderTokenTests.cs:93,171,183`, `DockerClaudeAgentExecutorTokenTests.cs:346`, `EgressCheckTests.cs:147`, `AgentIsolationTests.cs:136-142` (matrix in token mode) and `:248,263,383,401` (now assert Anthropic is refused); docs `Agent.md`, `QUICKSTART.md`, `docs/DockerSandbox.md`, `docs/Roadmap.md`, memory bank.

**A6. CI proves the positive path (M9).** New `AgentIsolationTests` row: a fake upstream container (`spikes`-free, in `lambda/tests/fixtures/fake-anthropic/`, a tiny static SSE responder built from the sandbox image's node) on a test network; `model-gw` started by the test in Development with `ModelGateway:AnthropicUpstream=http://fake-anthropic:8080` and a dummy token; the real sandbox CLI runs with the executor's argument list and a run token signed with a test key. Assert exit 0, the fake saw only allowlisted top-level keys and headers, and `Authorization` = the dummy real token. On the owner's machine, Docker test rows against the real gateway are refusals only (validated before upstream), so tests never spend the subscription.

**A7. Gateway runtime (M10).** Kestrel `MaxRequestBodySize` 32 MB, HTTP/1.1 only, `ASPNETCORE_ENVIRONMENT=Production` forced in compose (upstream override only in Development). Validation streams the body to a pooled buffer capped at 32 MB; concurrency cap 8 in-flight requests (`429 aiboard_gateway` beyond); `mem_limit: 512m`. `HttpClient`: `AllowAutoRedirect=false`, `UseProxy=false`, `Timeout=Infinite` with a 10-minute idle timeout per read, upstream cancelled on `RequestAborted`. Compose logging `max-size: 10m, max-file: 3`. Agent-controlled strings in log lines (model, refused key/type) truncated to 64 chars and stripped of control characters.

**A8. Local model path (new; found 2026-12-11).** `llama-server` and `llm-proxy` are both aliases of the owner's `llm-proxy` container, which mounts the Docker socket and also serves `/v1/gpu/claim`, `/v1/gpu/release` (stop containers), `/internal/logs` and `/api/prompt`. Today every agent reaches all of it through squid. Fix in our proxy only (the owner's container is not ours to change): squid allows plain HTTP to the local-model hosts only for `POST` with `urlpath_regex ^/v1/messages(\?|$)`. `EgressProxyConfigTests` asserts the rule; `AgentIsolationTests` (Qwen rows, where `llm-net` exists) assert `GET /v1/gpu/claim` and `/internal/logs` are refused by squid and `POST /v1/messages` still passes.

**A9. Honest scope (M5, L13, L14, L15).**
- D24 says: after P3-b, Anthropic is reachable only through `model-gw`. **Every** agent container (not only Codex) can still CONNECT to `.openai.com`/`.chatgpt.com` and to the npm/NuGet/PyPI registries (exfiltration with an outsider's key or `npm publish`), until the Codex gateway (after 2026-12-13) and a read-only registry path. Domain fronting through an allowed CDN host is untested; R4's red-team card tries it.
- The startup rule (token + key required) applies to agent/polling modes in Docker mode when `GetAllReferencedProviders` (fallbacks, evaluator and merge-resolver roles, role-less roles = `claude-cli`) includes a Claude provider. A `docker-codex`-only or Qwen-only workflow starts without `claude.env`.
- `up` builds the gateway image only when it's missing or its `aiboard.source` label (hash of `lambda/src/TaskBoard.ModelGateway` + `TaskBoard.RunTokens` + Dockerfile) differs. An owner allowlist naming an Anthropic host now fails with the fix ("remove it; Claude goes through the model gateway") and the script help is updated.

**A10. Phase 3 exit matrix (L16)**, in `AgentIsolationTests` (token mode):

| Row | Expect |
|---|---|
| Docker socket / host path mounts | refused at startup (existing P3-1 rows, now in token mode) |
| outside DNS name | no answer |
| `https://api.anthropic.com` via proxy | squid 403 |
| CONNECT to an IP literal | squid 403 |
| gateway `//v1/messages`, `/v1/messages/batches`, `/v1/messages/count_tokens`, `/v1/messages/../models`, `GET /v1/messages` | 404 |
| `x-api-key`, no token, expired token, token from another key | 401 |
| URL-source image block, server tool, `mcp_servers`, duplicate `tools` key, unknown beta | 403 |
| `llm-proxy` `/v1/gpu/claim`, `/internal/logs` | squid 403 (Qwen rows) |
| still open (documented, D24) | `.openai.com`, registries |

## Risks

- A new Claude CLI field or endpoint fails closed until added; the error names the refused key, so the fix is quick.
- The real token still sits in the gateway container (owner-run, not reachable by agents except through the narrow API). The gateway has no shell tools exposed and no write mounts.
- Agents can still spend the owner's subscription on any prompt (that is their job); limits stay per-run budgets in the CLI.
- Codex: still a CONNECT tunnel to OpenAI until its spike (D24).
- Rotating `model-gw.key` invalidates running agents' tokens; do it between runs.

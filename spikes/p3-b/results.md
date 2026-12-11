# Spike 3b.0: model gateway (2026-12-11)

Setup: `gw.mjs` (node 22, no deps) in a container on `aiboard-egress` + `aiboard-agents`, real token from `--env-file ~/.aiboard/claude.env` (Docker read it; never printed or logged). Agent container: hardened flags as `AgentRunProfile` (internal `aiboard-agents`, dead DNS, read-only root, no caps, tmpfs), `ANTHROPIC_BASE_URL=http://aiboard-spike-gw:8080`, `CLAUDE_CODE_OAUTH_TOKEN=aiboard-run-<32 hex>` (a dummy per-run value, not token-shaped), `NO_PROXY` including the gateway. The gateway checks `Authorization: Bearer <run token>`, replaces it with the real token, forwards to `api.anthropic.com`, and logs header names, `anthropic-beta`, model and tool types only.

## Results

| # | Question | Result |
|---|---|---|
| 1 | Claude CLI with a dummy, non-token-shaped `CLAUDE_CODE_OAUTH_TOKEN` + `ANTHROPIC_BASE_URL` | **Works.** 2.1.336 (local compose image) and 2.1.126 (pinned, `scripts/build-sandbox.ps1 -Tag 2.1.126`). No local shape check. `init.apiKeySource = none`. |
| 1a | Endpoints the CLI calls | Only `POST /v1/messages?beta=true` (streamed, `text/event-stream`). One request per model turn; no `count_tokens`, no other path, in a 1-turn and two multi-turn (Bash + Read) runs. |
| 1b | Headers | `Authorization: Bearer <token>`; `anthropic-beta` starts with `oauth-2025-04-20` (plus `claude-code-20250219`, `interleaved-thinking-…`, `context-management-…`, prompt caching); `anthropic-version`; `x-app`; `x-claude-code-session-id`; `x-stainless-*`; UA `claude-cli/<v> (external, sdk-cli)`. |
| 1c | Body | Keys `context_management, max_tokens, messages, metadata, model, stream, system, thinking, tools`. Tools are all custom (no `type` field) and match `--tools` exactly (`Bash`, `Read`). No `mcp_servers` with `--strict-mcp-config`. |
| 1d | Real token in the container | Never present: the container only had the run token (`env | grep -c TOKEN` = 1, the run token). |
| 1e | 429 surfaces as a rate limit | Not forced. The upstream `rate_limit_event` stream event passed through unchanged (stream is piped), so the CLI's existing detection sees what it saw before. |
| 2 | Codex through the gateway | **Not run** (Codex quota until 2026-12-13). |
| 3 | Bypass from a Bash role (raw `curl` with the run token) | Server tool `web_search_20250305` → **403**; `mcp_servers` → **403**; `GET /v1/models` → **404**; wrong bearer → **401**. Direct `https://api.anthropic.com` through the egress proxy → **reaches Anthropic (401)**: the proxy still tunnels provider domains; P3-b removes them. |
| 4 | MCP / `--disallowedTools` | See P3-2 (init-line proof). |
| 5 | Tripo hosts | Dropped (Tripo out of Phase 3, D23). |

Cost of all runs: about $0.05 (Haiku 4.5).

## Capture with the executor's real flags (2.1.126, second pass)

Flags as `BuildClaudeArgumentList` after P3-2: `--model M --permission-mode bypassPermissions --tools … --allowedTools … --disallowedTools WebFetch WebSearch --strict-mcp-config --verbose --output-format stream-json --no-session-persistence --json-schema <outcome schema> --max-budget-usd 1 [--effort E] --print`. Each run: Read a file, return structured output. All three succeeded (`structured_output` returned).

| Model / effort | Top-level keys | Notes |
|---|---|---|
| `claude-opus-4-6` / max | `context_management, max_tokens, messages, metadata, model, output_config, stream, system, thinking, tools` | `output_config = {effort:"max"}`, `thinking = {type:"adaptive"}`, `max_tokens 64000` |
| `claude-sonnet-4-6` / medium | same | `output_config = {effort:"medium"}` |
| `claude-haiku-4-5-20251001` / none | same minus `output_config` | `thinking = {type:"enabled", budget_tokens}` |

- `--json-schema` adds no body field (the CLI enforces it with a custom tool). `metadata.user_id` is a JSON string with device and session ids.
- `context_management.edits[].type = clear_thinking_20251015`.
- Content block types seen in `messages`/`system`: `text`, `thinking`, `tool_use`, `tool_result`. Tool objects: `name, description, input_schema` only.
- `anthropic-beta` on 2.1.126: `claude-code-20250219, oauth-2025-04-20, interleaved-thinking-2025-05-14, context-management-2025-06-27, prompt-caching-scope-2026-01-05`, plus `effort-2025-11-24` when effort is set. 2.1.336 also sends `thinking-token-count-2026-05-13, thinking-display-updates-2026-08-18, extended-cache-ttl-2025-04-11`.
- Cost of this pass: $0.17.

## Consequences for P3-b

- Endpoint allowlist: `POST /v1/messages` (query `beta=true` allowed). `count_tokens` not needed; keep it refused until seen.
- Tool rule: allow only tool objects with no `type` or `type: "custom"`; refuse any other type and any `mcp_servers`. Fail closed.
- The run token can be any string; use a signed, expiring token.
- Streaming must be piped unbuffered (SSE).

## Built gateway against a fake upstream (2026-12-11, no subscription spent)

`lambda/tests/fixtures/fake-anthropic/server.js` answers `POST /v1/messages` with a StructuredOutput tool call, then a closing text turn. The built gateway image (Development, fake upstream, dummy real token) with the real CLI in the executor's argument list and container profile:

| CLI | Result |
|---|---|
| 2.1.126 (pinned, by hand, first pass) | Exit 0, `structured_output` returned. The fake saw `authorization` = the gateway's dummy token only; body keys `context_management, max_tokens, messages, metadata, model, stream, system, thinking, tools`; two requests per run (one tool call, one closing turn). |
| 2.1.336 (`AgentIsolationTests.Row21`) | Exit 0, `structured_output` returned. Every body key, header name and beta passed the allowlists (A2). |

Found on the way: .NET's `HttpClient` added a `traceparent` header to upstream requests; the gateway now turns activity propagation off, so only allowlisted headers leave. The CLI reads the lower-case `no_proxy` before `NO_PROXY`: the test overrides both.

## Real proof (2026-12-11, owner's machine)

Setup: `egress-proxy.ps1 up` from the P3-b checkout (proxy recreated, policy 2 applied, run-token key created, `aiboard-model-gw` built and healthy). Scratch DB `aiboard_p3b`, project `p3b-proof`, a two-commit scratch repo, a one-step workflow (role `docker-claude-cli`, `claude-haiku-4-5-20251001`, `discard`), sandbox image `:latest` (CLI 2.1.336).

| Check | Result |
|---|---|
| Card 331 `Ready` → `Done` via `--mode agent` | COMPLETE, detail "Gateway proof card." |
| Gateway log | 2 × `verdict:"forwarded", status:200, path:"/v1/messages", card:331, project:"p3b-proof", model:"claude-haiku-4-5-20251001"`; no bodies, no token |
| Agent container env (inspected while running, values masked) | `CLAUDE_CODE_OAUTH_TOKEN` = `aiboard1.…` (231 chars, the run token), `ANTHROPIC_BASE_URL=http://model-gw:8080`, `NO_PROXY`/`no_proxy` include `model-gw`; no other credential variable |
| `https://api.anthropic.com` through the proxy | squid 403 (`AgentIsolationTests` Row4b, 3 cases, against the owner's proxy) |
| `AgentIsolationTests` (all rows except `Row1_` and the live-Qwen `Row14`) against the owner's proxy and gateway | 76/76 pass |
| Cost | $0.034 (17 in / 334 out tokens + cache) |
| Agent container after the run | removed |

Not inspected live: the container's mounts (covered by `DockerClaudeMountBuilderTokenTests`: synthetic `~/.claude` only).

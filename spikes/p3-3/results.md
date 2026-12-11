# Spike 3b.0(4): MCP tools for the agent (2026-12-11)

Setup: `mcp.mjs` (node 22, no deps) = a stateless MCP server answering JSON (no SSE) on an internal Docker network. Agent: `aiboard-agent-sandbox:2.1.126` (pinned CLI), no credentials, `--tools "Read" --disallowedTools WebFetch WebSearch --strict-mcp-config --mcp-config '<json string>'`, env `AIBOARD_TOOL_TOKEN`. No model call (the CLI stops at "Not logged in" after `init`).

Config passed as an argument:
```json
{"mcpServers":{"aiboard":{"type":"http","url":"http://aiboard-spike-mcp:8080/mcp","headers":{"Authorization":"Bearer ${AIBOARD_TOOL_TOKEN}"}}}}
```

| Question | Result |
|---|---|
| `--mcp-config` accepts a JSON string (no file in the worktree) | **Yes.** |
| `${VAR}` expansion in `headers` | **Yes.** The server saw `Authorization: Bearer <value of AIBOARD_TOOL_TOKEN>` on every request. |
| `--strict-mcp-config` + our config | Only `aiboard` loads: `mcp_servers = [{name: aiboard, status: connected}]`. |
| Tool names | `mcp__aiboard__web_search`, `mcp__aiboard__web_fetch` (listed in `init.tools` next to `Read`; `--tools` does not hide MCP tools). |
| Transport | Streamable HTTP. Sequence: `POST initialize` (no `mcp-protocol-version` header), `POST notifications/initialized` (header `2025-11-25`), `GET /mcp` with `Accept: text/event-stream` (we answered 405; the CLI carried on), `POST tools/list`. `Accept: application/json, text/event-stream` on POSTs; plain JSON responses work. |
| Stateless server | Works: no `Mcp-Session-Id` needed. |

## SearXNG (search backend, owner choice 2026-12-11)

Image `searxng/searxng@sha256:67af0a37a3c4e391971a4926940070a1716b28100922ca4275e759d650391c9e` (pulled 2026-12-11), port 8080, settings `searxng-settings.yml` (`use_default_settings`, `formats: [json]`, `limiter: false`, `image_proxy: false`, `safe_search: 1`, 5 s engine timeout). Ran on `aiboard-egress` (direct internet; it is not an agent).

- `GET /search?q=postgres+listen+notify&format=json` → 25 results in a few seconds, `unresponsive_engines: []`; first page from duckduckgo. Result fields used: `url`, `title`, `content` (snippet, ~150-400 chars), `engine`, `publishedDate`.
- Startup noise: two engines fail to load (`openstreetmap`, `torch`), a missing `limiter.toml` warning, and "X-Forwarded-For nor X-Real-IP header is set" per request (bot detection; harmless with the limiter off). The product settings disable unused engines and the reader sends `X-Real-IP: 127.0.0.1`.
- The image runs its entrypoint as root and drops privileges itself; the product service needs a writable `/etc/searxng` or a read-only settings mount plus `SEARXNG_SECRET` from a file. Checked in the build stage.

Consequences for the tool gateway: hand-rolled stateless JSON-RPC (`initialize`, `notifications/initialized`, `tools/list`, `tools/call`, `ping`) is enough; `GET /mcp` → 405; the token travels as a header from an env var, so it never sits in a worktree file.

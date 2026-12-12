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

## Fixture proof (implementer, 2026-12-11)

`ToolStackTests` (real images, real CLI `latest` and `2.1.126`, fake model upstream, fixture origin, recording proxy, throwaway networks): `init.mcp_servers = [aiboard: connected]`, tools = the allowed set plus `StructuredOutput`; seed, search result and page link fetched, an invented URL denied (`no provenance`), a robots-disallowed link refused by the reader, GET-only requests with `aiboard-research/1`, no cookie or authorization, and nothing for `tool-gw`, `model-gw` or the origin through the proxy. SearXNG started under the compose hardening (user 977, read-only root, no capabilities, tmpfs cache) on an internal network and answered `/healthz` and a JSON search (no engine reachable there, so `unresponsive_engines` listed).

## Real proof (2026-12-11, owner's machine)

Setup:
- `pwsh scripts/egress-proxy.ps1 up` from the P3-3 checkout. It created `tools.key` and `web-reader.key` and built both images. `status`: proxy (policy 2), model gateway, searxng, web-reader and tool-gw all `running healthy`.
- Scratch DB `aiboard_p33` (V42), project `p33-proof`, scratch repo, artifacts root in a scratch folder.
- Workflow: Backlog → Ready to Research (`agent_run`, `discard`, one step `research`, `untrusted: true`) → Research Review (`manual_gate`); NEEDS_INFO and ERROR go to Error (`holding`).
- Role `researcher`: `docker-claude-cli`, `claude-haiku-4-5-20251001`, `builtInTools` Read, Grep, Glob, `tools` web_search + web_fetch, perRun 3 fetches and 2 searches. `--mode validation`: 0 findings.
- Card #569, owner-created. Its brief names `https://www.postgresql.org/docs/current/sql-notify.html`.

| Check | Result |
|---|---|
| Card moves | `--mode agent`: COMPLETE, Ready to Research → Research Review, about 15 s, $0.039 per run. |
| Isolated workspace | `repo-worktrees/aiboard-isolated/569-…` created "(no repository)", gone after the run. |
| Tool calls | `tool_call`: `web_fetch` of the seed URL (allowed, 200, 7,381 chars, `text_sha` fa60c489…) and `web_search` "PostgreSQL LISTEN NOTIFY payload limits delivery" (allowed, 200, 2,197 bytes). The CLI's hosted tools stayed unused (`server_tool_use` 0/0). |
| History | One `tool` event per run, `untrusted = true`: "Web tools: 2 call(s), 2 allowed, 0 denied", one line per call. The step event is untrusted too. |
| Artifact | The page text is in the artifact store under its SHA-256 (7,404 bytes). |
| Section | `research`: `untrusted = true`, written by the agent, 1,609 chars of cited bullets. Fenced for a reader step (P3-2 rule). |
| step_result | `untrusted = true`. |
| Egress proxy | Its access log has no request for `tool-gw`, `web-reader`, `searxng` or postgresql.org: the reader leaves through `aiboard-reader-egress`, not the agents' proxy. |
| Gateway | No unacked call log left after the runs. |

The first run left no section. Haiku put its bullets in `detail` and in the chat text, not in `section_update`. That is a prompt problem, not a P3-3 defect. Run 2 named the `section_update` field in the step prompt and wrote the section. R4's `prompts/researcher.md` must name that field.

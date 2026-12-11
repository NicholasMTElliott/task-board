# P3-3: tool gateway and web reader (research tools)

Phase 3b research track, slices R2 + R3 of [P3-research-and-tool-services.md](P3-research-and-tool-services.md) (D18). Builds on P3-2 (untrusted sections, `--tools`) and P3-b (`TaskBoard.RunTokens`, model gateway). Spike: [spikes/p3-3/results.md](../../spikes/p3-3/results.md). Search backend: self-hosted SearXNG (owner, 2026-12-11; D23). One PR. The research role, the Research workflow states and the red-team exit card are P3-4 (R4).

## Bottom line

- Agents get web tools only as MCP tools from our **tool gateway** (`tool-gw`, C#), reached on the internal `aiboard-agents` network with a signed per-run token (`aud: tools`). The gateway exposes only the tools the role allows, enforces per-run counts and URL provenance, scans URLs for the run's tokens, and logs every call.
- The gateway has no internet. It calls the **web reader** (`web-reader`, C#) on a second internal network, `aiboard-tools`. The reader does the dangerous part: GET only, no cookies or auth, one place that resolves, filters and connects to the checked address, redirects by hand, size/time/type caps, HTML to text. Search goes to **SearXNG** on the same network.
- Every call becomes a `tool_call` row and a `card_event` of kind `tool` (flagged untrusted). Fetched page text is kept by sha in the artifact store for the owner, never handed to a later agent.
- Web tools are allowed only on roles used exclusively by untrusted steps, and those steps run in an **empty scratch folder** with no repo (D18 decision 4).

## Facts

- Spike (`spikes/p3-3/results.md`): pinned CLI 2.1.126 takes `--mcp-config '<json>'` as an argument; `${AIBOARD_TOOL_TOKEN}` in `headers` is expanded from the container env; `--strict-mcp-config` loads only ours; tools appear as `mcp__aiboard__web_search` / `mcp__aiboard__web_fetch`; a stateless JSON-RPC server (`initialize`, `notifications/initialized`, `tools/list`, `tools/call`, `ping`; `GET /mcp` → 405) works. SearXNG (`searxng/searxng@sha256:67af0a37…`) returns JSON results (`url, title, content, engine, publishedDate`) with `formats: [json]`.
- P3-2: untrusted steps run in a fresh detached worktree, their events/sections/step results carry `untrusted`, NEEDS_INFO → ERROR, `UpdateFileProcessor` skipped. `ClaudeToolFlags` builds `--tools`/`--strict-mcp-config`.
- P3-b: `TaskBoard.RunTokens` (`Issue`/`Verify` with `aud`), per-run env file for the Claude container, `EgressCheck` checks gateway containers, `egress-proxy.ps1` manages agent-network services, policy-version checks.
- `card_event.kind` has a CHECK constraint (V34; a new kind needs a migration). Artifact store: `FileArtifactStore` by sha (`TaskBoard.Board/Artifacts`).

## Design

### Networks and services (compose `profiles: [agents]`, all managed by `egress-proxy.ps1`)

| Service | Container | Networks | Internet |
|---|---|---|---|
| `tool-gw` (`lambda/src/TaskBoard.ToolGateway`, image `aiboard-tool-gw:local`) | `aiboard-tool-gw` | `agents`, `tools` | no |
| `web-reader` (`lambda/src/TaskBoard.WebReader`, image `aiboard-web-reader:local`) | `aiboard-web-reader` | `tools`, `egress` | yes (direct, checked per connection) |
| `searxng` (digest-pinned) | `aiboard-searxng` | `tools`, `egress` | yes |

- New network `tools: {name: aiboard-tools, internal: true, enable_ipv6: false}`. Agents are never on it.
- All hardened like `model-gw` (read-only root, `cap_drop: ALL`, non-root where the image allows, `no-new-privileges`, pids/mem limits, log size caps, healthchecks). SearXNG settings from `docker/searxng/settings.yml` (unused engines off, `formats: [json]`, `limiter: false`, `image_proxy: false`, `safe_search: 1`, 5 s timeout); `SEARXNG_SECRET` random per `up`.
- `web-reader` and `searxng` accept requests only from the `tools` network; `web-reader` also requires a static header key (`~/.aiboard/tool-gw.key`, compose secret to both `tool-gw` and `web-reader`; created by the script, 43 base64url chars, Linux 0644 in a 0700 folder).

### Tool gateway (`tool-gw`)

- `POST /mcp`: stateless JSON-RPC as in the spike. `GET /mcp` → 405. Protocol version echoed from `initialize`.
- Auth on every request: `Authorization: Bearer <run token>`, `Verify(aud: "tools")`, unexpired. Claims: `run, card, project, exp, tools[]` (allowed tool names), `budget{web_search, web_fetch}`, `seeds[]` (≤ 20 URLs from the owner's brief, each ≤ 2048 chars).
- `tools/list` returns only the claimed tools. `tools/call` of another name → JSON-RPC error, logged `denied: not allowed`.
- Tools:
  - `echo(text ≤ 1000)` (tests, stub workflows);
  - `web_search(query ≤ 512 chars, count 1-10, default 5)` → `[{url, title, snippet}]` from the reader;
  - `web_fetch(url, maxChars ≤ 100000, default 20000)` → `{finalUrl, status, contentType, text, links[]}` (links ≤ 200, absolute http/https).
- **Provenance**: per run, the allowed set = `seeds` ∪ every `url` returned by `web_search` ∪ every link of a page fetched in this run. URLs are compared after the reader's canonical form (lowercase scheme and host, default port dropped, fragment dropped, no other change). A URL outside the set → denied (`no provenance`).
- **Budget**: counts per run; over → denied (`budget`). `robots.txt` reads (by the reader) don't count.
- **Secret scan** of every URL and query (raw, percent-decoded, lowercased): the presented tool token, any `aiboard1.` token, and their base64, base64url, hex and URL-encoded forms → denied (`secret`) and the call result tells the worker to fail the run (`tool_secret_leak` marker in the log; the worker raises `SecretLeakException`: card → Error).
- **Log**: one JSON line per call to `/var/log/aiboard-tools/{run}.jsonl` (volume `aiboard-tool-logs`; `run` matches `^[A-Za-z0-9._-]{1,128}$`): time, run, card, tool, args (query or URL, truncated 2048), verdict `allowed|denied`, reason, status, bytes, `textSha`. Page text goes to `{run}/{sha}.txt` on the same volume. Counts and the provenance set are rebuilt from the run's log on gateway restart.
- No database credentials, no Docker socket, no host mounts.

### Web reader (`web-reader`) — rules from the parent plan §2

- `POST /search {query, count}` → SearXNG `GET /search?format=json&q=…` (header `X-Real-IP: 127.0.0.1`); returns `url, title, content`→`snippet` (≤ 500 chars) for http/https URLs only.
- `POST /fetch {url, maxChars, run}`:
  - URL parsed once: scheme http/https, port 80/443 (or none), no userinfo, host not an IP literal in decimal/octal/hex/short forms, no trailing dot, URL ≤ 2048, query ≤ 512.
  - `SocketsHttpHandler.ConnectCallback` resolves the name, refuses if **any** answer is blocked, connects to the checked address. Blocked: RFC 1918; 0/8, 127/8, 169.254/16, 100.64/10, 192.0.0.0/24, 198.18/15, 240/4, multicast, 192.0.2/24, 198.51.100/24, 203.0.113/24, 2001:db8::/32; `::`, `::1`, fc00::/7, fe80::/10, IPv4-mapped IPv6 (checked as IPv4), 64:ff9b::/96, 2002::/16, 2001::/32; the Docker networks' subnets (read from the container's own interfaces at startup); `host.docker.internal`.
  - `AllowAutoRedirect=false`; ≤ 5 redirects followed by hand, each re-parsed and re-checked; HTTP/1.1 and HTTP/2 only (no HTTP/3, Alt-Svc ignored); `UseCookies=false`; no `Authorization`; `User-Agent: aiboard-research/1`; GET only.
  - 10 s connect, 30 s total; 5 MB cap counted on decompressed bytes while streaming; types `text/html`, `text/plain`, `text/markdown`, `application/json` (charset honoured); anything else → `unsupported type`. XML is never parsed. HTML → text (scripts/styles dropped, block elements → newlines) with a small built-in converter or AngleSharp (pinned); links from `<a href>` resolved against the final URL.
  - `robots.txt` honoured for `User-agent: aiboard-research` and `*` (Disallow prefixes only), cached per (run, host) for the run; a robots fetch obeys the same rules and failures mean allowed.
- Reader errors are values (`{error: "blocked address"}` etc.), never exceptions to the gateway.

### Worker

- Role config `tools: { allow: [..], perRun: { web_fetch, web_search } }` (`WorkflowRole.Tools`). Validator:
  - names ∈ `echo, web_search, web_fetch`; `perRun` 1-50 each (defaults 15 fetches, 10 searches);
  - a role allowing `web_search` or `web_fetch` may only be used by untrusted steps (not by any other step, gate, optional step, evaluator, candidate, fallback or merge resolver) and must be on a Claude-family provider.
- For a step whose role has `tools.allow`: issue a tool token (`aud: tools`, claims above; `seeds` = http/https URLs found in the card brief, ≤ 20), write `AIBOARD_TOOL_TOKEN=…` into the per-run env file, add `--mcp-config '{"mcpServers":{"aiboard":{"type":"http","url":"http://tool-gw:8080/mcp","headers":{"Authorization":"Bearer ${AIBOARD_TOOL_TOKEN}"}}}}'`, and `NO_PROXY` += `tool-gw`. `--strict-mcp-config` stays. The token is registered with `SecretRedactor`.
- **No repo for untrusted steps:** instead of P3-2's detached worktree, an untrusted step runs in an empty scratch folder (`{base}/aiboard-untrusted/{card}-{guid8}`, no `.git`, no `.git` mount, only `.aiboard/` task files). `DockerMountBuilderBase` gets a "no repo" mode (workspace mount only).
- After each container exits, ingest: `docker exec aiboard-tool-gw cat /var/log/aiboard-tools/{run}.jsonl` → rows in `tool_call` and one `card_event` (`kind: tool`, `untrusted: true`, body e.g. `web_fetch https://… → 200, 12,345 chars` or `denied (no provenance): https://…`); page texts copied by sha (`docker exec … cat {run}/{sha}.txt`, sha re-verified) into `FileArtifactStore`. A `tool_secret_leak` line → `SecretLeakException`.
- `EgressCheck`: when the run's role has tools, also checks `aiboard-tool-gw` running/healthy on `aiboard-agents` and its policy label.
- **V42** `tool_calls`: `card_event.kind` CHECK adds `tool`; table `tool_call (project_id, call_id uuid PK, card_id, run_id, tool, args jsonb, verdict, reason, status, bytes, text_sha, created_at)` with FK to `board_project` cascade; index `(project_id, card_id)`.
- API: the card history already shows `tool` events (plain text, untrusted tag from P3-2 L12). No new UI in this stage.

### Scripts

- `egress-proxy.ps1 up|reconfigure|status`: also manages `tool-gw`, `web-reader`, `searxng` (build when the source label differs; `up -d --no-deps`); creates `tool-gw.key`. `status` shows each.
- CI `build-and-test` brings them up (SearXNG with no internet needs only to start; search tests use a fake).

## Slices (one PR)

| # | Slice | Proof |
|---|---|---|
| 1 | `TaskBoard.WebReader` + tests | **Reader table** (unit, fake DNS + fake sockets, no internet): each blocked range; IPv4-mapped IPv6; decimal/octal/hex/short IP literals; trailing dot; DNS answer that changes between two lookups (only the checked address is connected); one answer public + one private → refused; redirect to `169.254.169.254`; redirect loop > 5; `user:pass@`; port 8080; 6 MB decompressed gzip bomb; XML body; Alt-Svc header ignored; robots disallow; non-text type; HTML → text and link extraction. |
| 2 | `TaskBoard.ToolGateway` + tests | MCP handshake as in the spike; `tools/list` per token; not-allowed tool; expired token; `aud: model` token refused; provenance (seed ok, search result ok, link of fetched page ok, invented URL denied); budget; secret scan (token raw, base64, hex, url-encoded in path, query and host) → `tool_secret_leak`; log line shape; restart rebuilds counts. |
| 3 | Compose services, SearXNG settings, script, CI | `egress-proxy.ps1 up` locally; `status`; containers hardened (`docker inspect`). |
| 4 | Worker: role `tools`, validator, token, `--mcp-config`, empty scratch folder, ingestion, V42, `EgressCheck` | validator table; executor arg/env tests; ingestion test with a fake `docker exec`; scratch folder has no `.git` and no repo files. **Integration (CI + local, credential-free):** real sandbox CLI (2.1.126) with the executor's args on `aiboard-agents` reaches `tool-gw` (`init.mcp_servers = [aiboard: connected]`, tools = allowed set). |
| 5 | Real proof (owner-approved Claude usage) + docs | A stub-free run on a scratch project: a research-shaped untrusted step (Haiku) with `web_search` + `web_fetch` asks for one real page; the card shows `tool` events, the page text artifact, and the section is fenced for a reader step. Docs: new `docs/ToolServices.md` (README index), DockerSandbox, Agent.md (role `tools`), Roadmap, Decisions, memory bank. |

## Risks

- A GET-only research agent can still leak what it knows through URLs it fetches and through timing (accepted, D18). Its container holds no repo and no real credential; URLs need provenance; tokens are scanned; every URL is on the card.
- SearXNG queries public engines from the owner's IP; engines may rate-limit or block. Search results are data, not a guarantee.
- HTML-to-text quality is basic; good enough for research notes, not a browser.
- The reader is new network-facing code: the test table is the guard, and the reader never sees credentials.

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

## Review amendments (Fable, 2026-12-11: "needs changes"). Binding: where they differ from the text above, these win.

**B1. Small tokens; seeds out of band (H1).** Tool token claims: `v, aud:"tools", run (agent_run id), container, card, project, exp, tools[], budget{}, seedsSha`. Before the container starts, the worker runs `docker exec -i aiboard-tool-gw /app/aiboard-tool-gw seed <container>` with the raw brief URLs (≤ 20, ≤ 2048 chars each) on stdin. The gateway canonicalises them (B6), writes `{container}.seeds`, and checks `seedsSha` on first use. Test: a maximum-claims token passes Kestrel's default header limits and fits one env-file line.

**B2. A real no-repo mode (H2).** `UntrustedWorkspace` = plain directory `{base}/aiboard-untrusted/{card}-{guid8}`, `hasRepo=false`:
- No git call at all in this mode (sha capture, pre-step merge, discard check, worktree add/remove, cleanup). Removal = a recursive directory delete (links never followed). Worker git calls set `GIT_CEILING_DIRECTORIES` to the parent of the folder being worked on.
- `SecretTripwire.AfterAgentAsync` in this mode enumerates the whole folder (fail-closed), not `git status`.
- The mount builder mounts only the folder at `/workspace` (no `.git`, no `.git` override, no git env), no `AdditionalMounts`, no `PerformanceVolumes`, and only the role's own system prompt file (not the prompts directory).
- The task file holds the target card's brief plus sections named in `reads` only (fenced if untrusted); no context cards, no Agent History or comments file.
- P3-2's `UntrustedSectionProofTests` are updated to this mode; a test asserts the folder has no `.git` and no repo file, and a fake `git` on PATH is never called.
- Residual (Risks): the brief itself is in the container.

**B3. The reader's egress is separate and pinned (H3, M1, M2).**
- New non-internal network `aiboard-reader-egress` (no IPv6); only `web-reader` and `searxng` join it. Neither is on `aiboard-egress` (where `model-gw` and squid live).
- Reader `SocketsHttpHandler`: `UseProxy=false`, `Proxy=null`, `UseCookies=false`, `AllowAutoRedirect=false`, HTTP/1.1 only, a new handler per fetch, `AutomaticDecompression=None` with our own gzip-only streaming decoder (cap 5 MB decompressed and 5 MB compressed), `MaxResponseHeadersLength` 64 KB, no custom certificate callback. A test sets `HTTP_PROXY`/`HTTPS_PROXY`/`ALL_PROXY` in the environment and proves they're ignored.
- One `CancellationTokenSource` of 30 s covers connect, headers and body; 45 s total across redirects.
- Host rules: refuse any host where `Uri.HostNameType != Dns`. At least 2 labels and an alphabetic TLD. Refuse `localhost`, `*.localhost`, `*.local`, `*.internal`, `*.home.arpa`, `host.docker.internal`. Host compared as punycode (`IdnHost`).
- **IPv4 only:** resolve A and AAAA; refuse if any answer is blocked; connect only to an A answer. Blocked v4: 0/8, 10/8, 100.64/10, 127/8, 169.254/16, 172.16/12, 192.0.0/24, 192.0.2/24, 192.88.99/24, 192.168/16, 198.18/15, 198.51.100/24, 203.0.113/24, 224/4, 240/4, 255.255.255.255, plus every subnet of the reader's own interfaces. Blocked v6 answers (any → refuse the host): everything except 2000::/3, and inside it 2001::/23, 2001:db8::/32, 2002::/16, 3fff::/20, 64:ff9b::/96, 64:ff9b:1::/48. The filter is a pure function; `ConnectCallback` takes injectable resolver and connector delegates.
- Charset allowlist utf-8, windows-1252, iso-8859-1, utf-16 (others decode as utf-8); `<meta charset>` ignored; NUL and other control characters (except tab and newline) stripped. HTML parse with a depth cap (256) and a 2 s CPU budget.
- Listeners bind to the `aiboard-tools` interface address only.
- Second layer: R4's red-team rows fetch every sibling service and each bridge gateway from the reader's position (all refused). Host firewall rules are out of scope on Docker Desktop.

**B4. State, caps and parallel calls (H4, L3).**
- Per-run lock in the gateway (calls run one at a time per run).
- Before returning a result, the gateway appends the URLs it grants (search results, page links) to `{container}.grants` and counts to `{container}.state`. A restart rebuilds from those files.
- Budgets key on the `run` claim (agent_run id), so fallbacks don't get a fresh budget.
- Hard cap 60 calls per run, allowed and denied together. Past it: one final `call cap` line, then every call is denied without logging.
- Each log line carries `callId` (uuid from the gateway); ingestion uses `ON CONFLICT (call_id) DO NOTHING`.
- Card history gets **one** `tool` event per run: a summary list of the calls (capped at 60 lines), not one event per call. `tool_call` rows hold the detail.

**B5. Ingestion (M6).**
- The gateway's `export <container>` subcommand writes a framed, size-capped export to stdout: log ≤ 1 MB, each text ≤ 200 KB, ids validated. It replaces `cat`.
- Container regex `^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$`. Text sha `^[0-9a-f]{64}$`, re-hashed by the worker.
- `\u0000` is stripped before jsonb. Every logged URL and query passes `SecretRedactor` before any DB write; a hit → `SecretLeakException`.
- Ingestion runs in `finally` (timeout and cancel paths included). A startup sweep ingests leftover runs. `tool_call` rows are written unfenced; the summary event is skipped if the claim is lost.
- The gateway deletes a run's files after `export --ack`.
- `tool_call` stores both `run_id` and `container`.

**B6. One canonical URL function (M3).** `TaskBoard.RunTokens.UrlCanonical.Canonical(string) → string | reject`:
- Lowercase scheme and punycode host; drop the default port and the fragment; keep the path and query as given apart from `System.Uri`'s documented normalisation.
- Reject: userinfo, a port other than 80/443, an IP literal, length > 2048, a non-http(s) scheme.
- The gateway uses it for every set insert and lookup and sends the canonical string; the reader refuses input where `Canonical(x) != x`.
- Tests: `%2e%2e`, `%41` vs `A`, IDN vs punycode, `HTTP://EX.com:443/`, backslashes, fragment-only difference, userinfo.

**B7. Queries and seeds are leak channels too (M4).** `web_search` query ≤ 200 chars. Every query and every URL is in the card's summary event. Seeds come only from the card's brief (written by a person; the API marks agent-created cards, so a card whose `created_by` is the agent user gets no seeds). The seed list is shown at the owner gate in R4. Risks below say so.

**B8. Keys and scan (M5, L6).** Separate key `~/.aiboard/tools.key` for `aud: tools` tokens. `tool-gw` holds only that key, never `model-gw.key`. The reader key (B3 header) is `~/.aiboard/web-reader.key`. Both are registered with `SecretRedactor`, and their folder is refused by `MountProblem`. Gateway scan covers the presented token and any `aiboard1.` string, raw, hex and base64 at all 3 alignments, percent-decoded. The worker-side `SecretRedactor` pass (B5) covers the worker's real secrets.

**B9. MCP details (M7).**
- A JSON array body → JSON-RPC error -32600 (batches unsupported). A notification → 202, empty body.
- Denials are tool results with `isError: true` and a plain reason; JSON-RPC errors are for protocol faults only.
- `initialize` replies with `2025-11-25` if the client offers it, else the newest version we support.
- `maxChars` ≤ 40,000 (default 20,000).
- Tool roles require `bypassPermissions`, and the executor adds `mcp__aiboard__<tool>` names to `--allowedTools`. The validator refuses `permissionMode=none` on a tool role.

**B10. Tests that reach the claims (M8).**
- Reader `TestAllowCidrs` option works only in Development; compose forces Production and startup refuses the option otherwise.
- CI positive row, no internet: P3-b's `fake-anthropic` fixture is scripted to emit a `tool_use` for `mcp__aiboard__web_fetch` → real CLI 2.1.126 → `tool-gw` → reader (Development, test CIDR) → a fixture origin container serving an HTML page. Assert the gateway log line, the ingested `tool_call` row, the summary event and the text artifact.
- A second fixture page triggers the call cap and a no-provenance denial.
- SearXNG gets a start-only check in CI.

**B11. Validator and executor scope (M9).** Tool roles:
- provider `docker-claude-cli`/`claude-cli` only, with no fallback to another provider;
- no `Bash` or `NotebookEdit` (any tool, `echo` included);
- state `gitBehavior: discard`;
- used only by untrusted steps.
The env file and `--mcp-config` are added in `DockerClaudeAgentExecutor` only.

**B12. Smaller items (L1, L2, L4, L5).**
- V42: look up the V34 kind constraint name in `pg_constraint` before dropping and re-adding it; `tool_call.card_id` FK to `board_card` with cascade; `CardEventKind.Tool`; `kind=tool` events are always untrusted; the UI title for `tool` is "Web tools" (Playwright check).
- `/healthz` chains: gateway → reader → SearXNG.
- Order inside the gateway: token → allowlist → call cap → budget → canonical → provenance → scan, then the reader. robots.txt ≤ 500 KB.
- The slice 4 integration row asserts no squid log line for `tool-gw` (proves `NO_PROXY`).

**R4 (P3-4) must include:** the Research states and `prompts/researcher.md`; UI sources list and seeds at the gate; an injected fixture page; reader-side targets (every sibling service, bridge gateways, `192.168.65.254`, metadata, `host.docker.internal:9333`); a live DNS-rebinding row; a query-exfil row; a call-flood row; the domain-fronting row (P3-b A9); a non-allowed tool name (replaces the Tripo row); "no git, no repo files" (replaces the commit row); the token row stays (`Read /proc/self/environ` sees the run tokens only); `prompts/researcher.md` names the `section_update` field (the real proof's first run wrote no section without it).

## As built (2026-12-11, all slices; real proof in `spikes/p3-3/results.md`)

Built as amended by B1 to B12, with these differences from the text above:

- **Scan before provenance (B12 order).** Every string argument is scanned for the run's credentials right after the allowlist, so a URL that carries the token is flagged as a leak instead of being turned away as "no provenance". The call cap comes before the allowlist so denied calls count towards the 60.
- **Export is base64 lines**, not length-framed bytes (`LOG`, `TEXT <sha>`, `SKIP`, `END`): the worker's process runner reads lines. Same caps.
- **Startup sweep built (review fix M1).** At agent/polling startup the worker lists the gateway's unacknowledged logs (`list`, not written for 10 minutes), ingests each by the run, card and project in its lines, writes one `tool` event and acknowledges it.
- **B7 built (review fix M4):** V42 adds `board_card.created_kind` (`owner` | `agent`); the worker's client creates `agent` cards, the API `owner` cards; only an owner card's brief seeds.
- **Fail closed (M1):** a container's call log that cannot be read, or stored, fails the run (card to Error, no section, a `tool` event). Truncation and skipped lines are a warning event.
- **Intent lines (M2):** the gateway writes an intent line before each reader call and the outcome after; a failed intent write denies the call; the worker merges by call id and keeps an intent with no outcome as "no result".
- **Qwen (M3):** the isolated-workspace mounts (folder only, no git environment, no operator mounts, the role's prompt file alone) are applied by the Qwen executor and mount builder too.
- **Tombstone (L3):** an acknowledged container's token is refused (`{container}.closed`, pruned after 6 hours).
- **Scheme and port (reader review):** `UrlCanonical` accepts http only on 80 and https only on 443, so `https` to `http://host:443` and the other mixed forms are refused.
- **SearXNG bind (L5), not done:** SearXNG still listens on every address of its container, so it is reachable from `aiboard-reader-egress` as well as `aiboard-tools`. Binding it to the tools address needs a static address (the script owns the network, so its subnet is unknown to compose) or an entrypoint wrapper around the image's own entrypoint; both are fragile. Its only peers on that network are the reader and no one else, and it holds no credential.
- **No `GIT_CEILING_DIRECTORIES`:** the isolated workspace makes no git call at all (a test runs a whole untrusted run with no `git` on PATH), so there is no call to fence.
- **The reader key is not registered with the worker's redactor:** the worker never reads it (only the gateway and the reader do); the gateway scans for it in every call.
- **CodeQL naming:** the leak marker and reason are `tool_leak` and `leak`, not words that name credentials.
- **Policy version stays 2.** No squid rule changed; the new images carry the label.
- `RunToken.Verify` now checks `aud` before the other claims, so a tool token at the model gateway reads as `wrong-audience`.

## Risks

- A GET-only research agent can still leak what it knows through URLs it fetches, through search queries (≤ 200 chars each, ≤ budget) sent to public engines from the owner's IP, and through timing (accepted, D18). What it knows is the card's brief and the sections it reads; its container holds no repo and no real credential; URLs need provenance; tokens are scanned; every query and URL is on the card.
- SearXNG queries public engines from the owner's IP; engines may rate-limit or block. Search results are data, not a guarantee.
- HTML-to-text quality is basic; good enough for research notes, not a browser.
- The reader is new network-facing code: the test table is the guard, and the reader never sees credentials.

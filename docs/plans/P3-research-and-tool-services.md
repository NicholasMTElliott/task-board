# Phase 3 add-on: research agent and tool services under the egress lockdown

Sources: owner asks (2026-12-08): a read-only research agent, and Tripo-style asset processes that keep working after Phase 3. [Roadmap](../Roadmap.md) §4 and Phase 3, D3, D8, D9, D10, D13, spike 0.4 ([egress/results.md](../../spikes/phase0/egress/results.md)). Format follows [UX2](UX2-phone-focus.md). Fable review (2026-12-08) folded in; see [Review amendments](#review-amendments).

## Bottom line

- **The model gateway (`model-gw`) must be the only route to model providers, for every role that has Bash.** Today the egress allowlist opens CONNECT tunnels to `.anthropic.com` and `.openai.com`. An agent with Bash can send our data there under an attacker's own API key, and it can call hosted search or fetch tools directly. `model-gw` ends the request, overwrites `Authorization`, exposes only the endpoints the harness needs, and refuses server-tool and `mcp_servers` request bodies unless the role allows them. Provider domains leave the agents' proxy list. This, plus a `--tools` allowlist for every role, belongs in **Phase 3 core**. Without it, the Phase 3 exit claim "exfiltration denied" is false for Bash roles.
- **The research agent has no web access of its own.** It calls `web_search` and `web_fetch` on a **web reader** service. The reader does GET only, sends no cookies or auth headers, and resolves, filters and connects to the address in one place, so private addresses can't slip through. It only fetches URLs that appeared verbatim in a search result, a fetched page, or the owner's brief. It caps size, time and count, scans URLs for known secrets, and logs every URL to the card. No repo checkout.
- **Research text is untrusted and isolated.** Its section is excluded from every later step unless that step names it in `reads`. Its events are left out of Agent History. An owner gate (Research Review) comes before any Bash step sees it. This isolation ships **before** the reader.
- **Tool services, Tripo first.** A tool service is a pinned program with its own credentials and a few narrow tools (`tripo_generate`, `tripo_export`). Agents reach services only through one **tool gateway** (MCP). The gateway enforces a static per-run allowlist, the per-run counts and the per-card credit budget. It asks the owner before spending over budget and logs every call. Playwright runs inside the service, never in the agent.
- **Tripo runs on the host broker (D9).** The broker is not a listener: the gateway records a typed request, and the host worker claims and runs it (Roadmap §4). The broker runs whitehole's own pinned scripts. Tripo is a separate track from research.
- **Accepted:** a GET-only research agent can still leak what it knows through URLs it fetches, and through timing and request counts. So we keep secrets out of the container, require provenance for every URL, and log everything.

**Out of scope:** a general browser for agents; POST or forms on arbitrary sites; logging in to sites for research; PDF; GPU broker actions (Phase 4); Google `agy`; Tripo's HTTP API (decision 5).

## Facts this plan relies on

**task-board today**
- Agents default to `NetworkMode="host"` (`lambda/src/TaskBoard.Worker/Clients/DockerAgentOptionsBase.cs:65`), with an optional Docker socket (`:73`). Claude runs with `--permission-mode bypassPermissions --allowedTools *` (`DockerClaudeAgentExecutor.cs:598`; the host executor that also did this was removed in P3-1b, `DockerClaudeQwenAgentExecutor.cs:507`). `--allowedTools` only auto-approves; "To restrict which tools are available, use `--tools` instead" ([CLI reference](https://code.claude.com/docs/en/cli-reference)). Roles have no tool policy (`Models/WorkflowConfig.cs:546`).
- The Claude token is in the container as `CLAUDE_CODE_OAUTH_TOKEN` (D13). `SecretRedactor` (`Clients/SecretRedactor.cs:12`) and `SecretTripwire` catch it in plain text only (memory-bank systemPatterns → Secret handling).
- Spike 0.4 allowlist: `spikes/phase0/egress/allowlist.txt` = `.anthropic.com .claude.ai .claude.com .openai.com .chatgpt.com` (leading dot = every subdomain). Squid allows HTTPS by CONNECT tunnel (`squid.conf:4-10`), so it sees only the host name, never the request. Denied: direct internet, `example.com`, pastebin, `host.docker.internal`.
- A step with no `reads` sees every section except those written by later steps (`Processing/SectionReads.cs:27, 53-67`). Agent History takes every `card_event` except `candidate` (`Processing/TaskFileManager.cs:295, 334`). The isolation proof style is `lambda/tests/TaskBoard.Worker.Tests/Processing/TypedCardDataProofTests.cs`.
- Owner questions: `card_question` via `Processing/Steps/QuestionRecorder.cs:13`. Evidence by sha: `TaskBoard.Board/Artifacts/FileArtifactStore.cs:9`.

**Where the web tools run** (official docs, checked 2026-12-08)
- **Claude WebSearch** runs at Anthropic and returns titles and URLs, never pages ([tools reference](https://code.claude.com/docs/en/tools-reference), §WebSearch tool behavior; [API web search](https://platform.claude.com/docs/en/agents-and-tools/tool-use/web-search-tool): "The API runs the searches"). It needs only `api.anthropic.com`. Unsure whether it works through `docker-claude-qwen` (llama.cpp would have to run Anthropic's server tools; I expect not).
- **Claude WebFetch** fetches from where Claude Code runs, through `HTTPS_PROXY` ([network config](https://code.claude.com/docs/en/network-config)). First it sends the host name to `api.anthropic.com` (data usage, [§WebFetch domain safety check](https://code.claude.com/docs/en/data-usage)). It refuses `localhost`. If a redirect changes the host, it returns the new URL instead of following it (tools reference). With a claude.ai login (v2.1.287+), WebFetch runs inside a built-in `web-fetch` subagent. In `claude -p`, `tools` then doesn't list `WebFetch` (tools reference, §web-fetch subagent), so a test that only checks the tool list proves nothing.
- **Direct calls:** the fast mode check and the WebFetch safety check go to `api.anthropic.com` even when `ANTHROPIC_BASE_URL` is set ([gateway protocol](https://code.claude.com/docs/en/llm-gateway-protocol)). Under `model-gw` they fail. That's harmless: WebFetch is off, and fast mode is not used.
- **Codex web search** is a hosted tool that "does not use the permission profile's network proxy or domain allowlist". Modes: `cached` (default), `indexed`, `live`, `disabled`. "If you are using `--yolo` … web search defaults to live results" ([Codex web search](https://learn.chatgpt.com/docs/web-search), [config basics](https://learn.chatgpt.com/docs/config-file/config-basic)). **Current gap:** `docker-codex` runs `--yolo` and sets no `web_search`, so live hosted search is on today.
- **Gateway billing:** if a gateway credential variable (`ANTHROPIC_AUTH_TOKEN`) or `apiKeyHelper` is active, requests are billed per token, not to the subscription. Setting only `ANTHROPIC_BASE_URL` keeps the claude.ai login as the credential; such a gateway "must forward `Authorization` and the OAuth capability in `anthropic-beta`". Endpoints: `/v1/messages`, plus optional `/v1/messages/count_tokens` ([LLM gateways](https://code.claude.com/docs/en/llm-gateway), [gateway protocol](https://code.claude.com/docs/en/llm-gateway-protocol)).

**whitehole's Tripo flow (read only; nothing changed there)**
- **Website, not API:** "Tripo Studio (paid web subscription, no API)" (`whitehole/tools/tripo/README.md:3`). Node + Playwright 1.64.1 scripts attach to an ordinary Chrome on `127.0.0.1:9333` with `connectOverCDP` (`export.mjs:4-8, 58-61`), because "Google refuses sign-in in a Playwright-launched browser" (`export.mjs:6`).
- **Login:** the owner signs in once, by hand. The session lives in `tools/tripo/.profile/` (`.gitignore:223`), which the scripts find relative to themselves: `--user-data-dir=${join(HERE, '.profile')}` (`export.mjs:557`, `upload.mjs:523`). No API key exists. The scripts also read `api.tripo3d.ai/v2/studio/project/detail/v3/{id}` inside the page, using its cookies (`reference.mjs:52-57`). While that Chrome is open, "any local program could drive it through the port" (`export.mjs:7-8`).
- **MCP:** none is used in runs, and there is no `.mcp.json`. `.playwright-mcp/` holds 180 snapshots and 52 console logs (2026-10-22 to 11-24), left by agents exploring the Studio UI with the Playwright MCP tools. A later plan says those tools "are not needed" (`plans/water-edges/plan.md:282`).
- **Hosts:** `studio.tripo3d.ai`, `api.tripo3d.ai`, `tripo-webapp-assets.tripo3d.ai` (`reference.mjs:56,130`), plus Google sign-in and download/CDN hosts, which are not listed anywhere.
- **Credits:** an upload costs 35, Remove Lighting at 4K costs 20, four weapon variants cost 100, export is free. Each paid click is pinned to a price, refused below `--floor`, and recorded as an intent before the click (`README.md:11-12`). Pipeline default floor 6000, 4 actions per pass, 15 min box (`tools/tech-tree/Server/TripoStages.cs:70-74`). Lease `~/.tripo/lease.json`. Exit codes (`gate.mjs`): 2 login wall, 3 lease held, 4 under floor.
- **Outputs:** `<library>/models/<id>/model.glb` outside the repo (`README.md:5-6`). `import.py` later copies to `assets/props/tripo/<id>/<id>.glb` (`README.md:17`).
- **Who runs it:** the owner or an agent in a host shell (`memory-bank/asset-tools.md:119-136`), or the editor pipeline with `serve.ps1 -PipelineSpend` (`serve.ps1:6,58`). `upload.mjs` refuses linked worktrees unless given its own lane ledger (`--ledger` + `--sources`, `upload.mjs:113`).

## Design

### 0. Model gateway (Phase 3 core, moved here from 3b)

```
 agents (internal; no route out)
 agent ──▶ model-gw ──▶ api.anthropic.com / chatgpt.com   (only route; provider domains off the proxy list)
       ──▶ tool-gw (MCP) ──▶ web-reader ──▶ reader egress layer ──▶ public web
                         └──▶ request log ◀── host worker claims broker requests (Tripo)
```

- **Only route.** The agents' proxy allows no provider domain. `model-gw` is reached by plain HTTP inside the internal network. It ends each request and forwards only an endpoint allowlist: Claude `/v1/messages` and `/v1/messages/count_tokens`; Codex its backend route (exact paths from spike 3b.0).
- **Credentials.** The container's `CLAUDE_CODE_OAUTH_TOKEN` is a **per-run token**, not the real token. `model-gw` maps that token to the run's provider and role, and overwrites `Authorization` with the real credential. A Qwen role's token can't reach the Claude subscription. Using `ANTHROPIC_BASE_URL` alone keeps subscription billing (Facts); never set `ANTHROPIC_AUTH_TOKEN` or `apiKeyHelper`.
- **Body inspection.** Refuse request bodies with server-tool types (`web_search_*`, `web_fetch_*`, `code_execution_*`, and others) or `mcp_servers`, unless the role allows them. Codex: the same check on its route. This is the only thing that makes hosted tools truly off for a Bash role. A flag or config can't, because the agent can start a nested `claude -p` or `codex exec --search`, or send a raw request.
- **Every role gets a `--tools` allowlist** (e.g. `Bash,Read,Write,Edit,Glob,Grep,TodoWrite`). `WorkflowConfigValidator` rejects a role without one. Built-ins like `RemoteTrigger`, `Artifact`, `Monitor`, `Agent`, `Workflow` and `Cron*` reach Anthropic-hosted services. `--disallowedTools` takes separate arguments (`"WebFetch" "WebSearch"`); whether one space-separated string also works is unconfirmed.
- **If 3b.0 fails for a harness**, record the remaining risk (that harness keeps a CONNECT tunnel to its provider) as an owner Decision. Don't claim it is denied.

### 1. Research agent role

**Can:** `web_search`, `web_fetch`, read the card (brief, sections, comments), write the `research` section and its sources.
**Can't:** Bash, git, commit, POST, cookies or login, LAN or host addresses, board, DB or API, any other tool.

- Container: hardened profile, empty scratch worktree, `gitBehavior: discard`, `repoAccess: none`. `readOnly` is forbidden while open-web fetch is on, until `model-gw` and provenance exist.
- Harness: `--tools "Read,Write,Edit"`, `--disallowedTools "WebFetch" "WebSearch"`, `--mcp-config '<json string>' --strict-mcp-config` (the config is passed as an argument, not a worktree file; the MCP token is a header taken from an env var, verified in 3b.0). Codex: `web_search = "disabled"`.
- **Provenance:** `web_fetch` accepts only a URL that appeared verbatim in this run's search results, in links of a page fetched in this run, or in the owner's brief.
- Budget per run: 15 fetches, 10 searches. `robots.txt` reads are cached per run and don't count.

**Options for GET-only**

| Option | For | Against |
|---|---|---|
| (a) TLS-intercepting proxy, GET/HEAD only | Native WebFetch | Opens the web to every process in the container; method rules stop no GET leak; a CA to protect; no budgets, provenance or text conversion |
| **(b) web reader service** ✔ | No raw network in the agent; checks in our tested code; same tool for every harness; full log | One more service; search needs a backend (decision 2) |
| (c) Hosted search only | Nothing to build | Titles only; bypasses our log, budgets and provenance; not on Qwen; Codex's ignores proxies |

### 2. Web reader rules (`web_fetch(url, maxChars?)`, `web_search(query, count?)`)

- **One place for name → IP → connection:** `SocketsHttpHandler.ConnectCallback` resolves the name, filters every address, and connects to the address it checked. `AllowAutoRedirect=false`: redirects are followed by hand (≤ 5), each one checked from scratch. TLS SNI and `Host` stay the name. A forward proxy would resolve the name again and undo the pinning, so the reader's egress proxy is only a second layer that denies private destinations by IP.
- **Blocked addresses:** RFC 1918; 0/8, 127/8, 169.254/16 (incl. metadata), 100.64/10, 192.0.0.0/24, 198.18/15, 240/4, multicast, the documentation ranges (192.0.2/24, 198.51.100/24, 203.0.113/24, 2001:db8::/32); `::`, `::1`, `fc00::/7`, `fe80::/10`, IPv4-mapped IPv6, NAT64 `64:ff9b::/96`, 6to4 `2002::/16`, Teredo `2001::/32`; Docker subnets; `host.docker.internal`.
- **Parsing:** the host is parsed once. Decimal, octal and hex IP literals and trailing dots are rejected. Scheme `http`/`https`, ports 80/443, no userinfo. URL ≤ 2,048 chars, query ≤ 512.
- **Requests:** GET only (no HEAD). No cookies, no `Authorization`, fixed `User-Agent: aiboard-research/1`. HTTP/3 and Alt-Svc disabled.
- **Responses:** 10 s connect, 30 s total. 5 MB cap counted on decompressed bytes while streaming. Types `text/html`, `text/plain`, `text/markdown`, `application/json`; XML is never parsed. HTML becomes text; ≤ 100,000 chars returned.
- **Secret scan** on the URL and query (raw, decoded, lowercased) against `SecretRedactor` secrets and their base64, base64url, hex and URL-encoded forms. A hit = denied; the run fails like `SecretLeakException`.
- **Log:** every call becomes one log line (allowed or denied, with the reason), which the worker ingests as `tool_call` + `card_event kind=tool`. The page text is kept by sha for the owner (plain text in the UI). It is never handed to a later agent.

### 3. Exfiltration and injection

- **Leak channels:** URL path, query and host labels to an attacker's host; timing and request counts (accepted). Layers: nothing worth stealing in the container (no repo, per-run token only); provenance (no URL the agent invented); the secret scan; small budgets; every URL on the card.
- **Untrusted section:** a step flag `untrusted: true` marks its section. `SectionReads` leaves an untrusted section out of the default view; only a step that names it in `reads` gets it, fenced as "Research (untrusted web content)" with a fixed warning line. `TaskFileManager` leaves `tool` events and the untrusted step's own events out of Agent History.
- **Owner gate:** Research → **Research Review** (`manual_gate`; the owner sees the section and its sources) → the next stage. No Bash step runs on research text the owner hasn't seen.
- The research agent can't commit, run commands, reach the board, DB, API or LAN, or call Tripo. None of those tools exist for it.

### 4. Tool gateway and services

- **Gateway** (`aiboard-tools`, one container on `agents`, **no DB credentials**). At run start the worker passes a signed per-run token. It carries the role's tool allowlist (static for the run), the budgets and the expiry, and goes to the container as an env header. The gateway appends every call to a log the worker ingests (`tool_call`, card events).
- **Services read and write only the artifact store, by sha.** The worker copies inputs out of the worktree (with `WorktreeLinks` checks) and outputs into `{worktree}/.aiboard/tool-out/{callId}/` and step evidence. Images are re-encoded in a container before the host ever sees them.
- **Broker requests** (D9, Roadmap §4): the gateway records a typed request (`tripo_generate {imageSha, method, tris}`). The host worker claims it, runs the pinned script with an argv array (no shell; uuid and enum values checked by regex), and records the result. The gateway's call waits up to 5 min, then returns `pending: <id>`, and `tripo_status(id)` collects the result later. Nothing on the host listens for agents.
- **Spend:** a contract step may declare `tools: [{ "service": "tripo", "budget": 110 }]`. Approving the contract approves the budget. Over budget → the gateway answers `needs_approval` → the worker records a `card_question` ("Spend 55 Tripo credits on 'desert rock 3'? Balance 7,210.") with **Approve once** / **Skip**. The attempt ends NEEDS_INFO, and the owner's answer re-runs it. The service's own `--floor` stays a hard stop.

### 5. Tripo service (separate track)

- **Placement:** host broker. The login is a Google sign-in in a host Chrome profile, which can't be redone in an automated container browser (`export.mjs:6`).
- **Profile path:** the scripts look for `.profile` beside themselves (`export.mjs:557`, `upload.mjs:523`), so a pinned clean export finds no login. Pick one (decision 5):
  - (i) **recommended:** a small whitehole change, a `--profile <dir>` option or env variable naming the real profile. The broker then starts Chrome itself and closes it after each run.
  - (ii) the rule "the owner's Chrome must already be open" (the scripts try `connectOverCDP` first, `export.mjs:550-552`). The broker can't close it.
- **Runs:** whitehole scripts at a pinned commit in lane mode (`--ledger <card ledger> --sources board/<card>`), with `--floor N --fail-on-login --lease-wait 0`. Exit 2 → card question "Tripo needs you to sign in on the PC". Exit 3 → retry later. Exit 4 → denied (floor).
- Tools: `tripo_generate`, `tripo_status`, `tripo_export(uuid, delight)`.

### 6. Config shape (illustrative)

Worker `appsettings.json`:
```json
"ToolServices": {
  "Reader": { "Image": "aiboard-web-reader:1", "SearchKeyFile": "%USERPROFILE%\\.aiboard\\search.env" },
  "Tripo":  { "Scripts": "C:\\Users\\Nicho\\Documents\\whitehole", "PinnedCommit": "<sha>",
              "ProfileDir": "C:\\Users\\Nicho\\Documents\\whitehole\\tools\\tripo\\.profile", "Floor": 6000 }
}
```
Workflow roles:
```json
"researcher": {
  "provider": "docker-claude-cli", "model": "claude-sonnet-5-5", "systemPromptFile": "prompts/researcher.md",
  "builtInTools": ["Read", "Write", "Edit"], "repoAccess": "none",
  "tools": { "allow": ["web_search", "web_fetch"], "perRun": { "web_fetch": 15, "web_search": 10 } }
},
"asset_maker": {
  "provider": "docker-claude-cli", "model": "claude-sonnet-5-5", "systemPromptFile": "prompts/senior_engineer.md",
  "builtInTools": ["Bash", "Read", "Write", "Edit", "Glob", "Grep", "TodoWrite"],
  "tools": { "allow": ["tripo_generate", "tripo_status", "tripo_export"] }
}
```
Research state: one `agent_run` step with `"section": "research", "untrusted": true`, then a `manual_gate` Research Review. A card enters Research only when the owner moves it there.

## Slices (delivery order; each ships alone with tests green)

**Phase 3 core additions** (needed for the Phase 3 exit claim)

| # | Slice | Proof | Size |
|---|---|---|---|
| 3b.0 | **Spikes.** (1) Claude through `model-gw`: a per-run dummy `CLAUDE_CODE_OAUTH_TOKEN` in the container, the gateway replaces only `Authorization`. Unknowns: local token-shape checks, non-inference calls ignoring `ANTHROPIC_BASE_URL`, server-side checks. (2) Codex the same (refresh write-back less likely to work). (3) **Bypass test:** from a Bash role, nested `claude -p` with WebSearch, `codex exec --search`, and a raw request carrying a server tool or `mcp_servers` are all denied at the gateway. (4) MCP tool names `web_search`/`web_fetch`, the env-header token, `--disallowedTools` argument form. (5) Tripo hosts from a proxy log of a free `--dry-run` / `--delight-preview`. | `results.md` each. (1) passes a full streamed step run, and a 429 still surfaces as a rate limit; `env` + a file search in the container find no real token. | M |
| P3-a | **Tool allowlist per role** + validator; Codex `web_search="disabled"` (closes today's live-search gap). | Validator rejects a role without `builtInTools`; Codex config shows disabled. Not fully closed until P3-b. | S |
| P3-b | **`model-gw` sole route**, endpoint allowlist, body inspection, per-run token, provider domains off the proxy. | The 3b.0(3) bypass test, now permanent. Phase 3 exit test also: resolving an outside name from an agent container fails (Docker's embedded DNS behaviour varies by version). | M |
| P3-c | **Subscription = single user (D19).** Any harness on `subscription` auth → the API refuses to start unless exactly one person can sign in (one `CloudflareAccess:AllowedEmails` entry; dev login is that same person). `apiKey` on every harness lifts the limit. | Startup test: subscription + two allowed emails fails with a message naming D19; one email starts; two emails with API keys start. | S |

**Research track**

| # | Slice | Proof | Size |
|---|---|---|---|
| R1 | **Untrusted isolation** (before any reader): `untrusted` step flag, `SectionReads` exclusion, Agent History filter, Research Review gate. | A `TypedCardDataProofTests`-style test: a step without `reads` gets no research text in its task file or Agent History; a step naming it gets it inside the fence. | S |
| R2 | **Tool gateway**: signed per-run token, static allowlist, request log ingested into `tool_call` (migration) and `kind=tool` events, stub `echo` service. | A role without `echo` can't list it; a call shows on the card; an expired token is refused. | M |
| R3 | **Web reader**, rules in §2. Test table: each blocked range; decimal, octal and hex literals; trailing dot; a DNS answer that changes between check and connect; a redirect to `169.254.169.254`; `user:pass@`; port 8080; 6 MB of decompressed gzip; XML body; HTTP/3 advert ignored; secret in path, query and host; a URL without provenance; budget. | Table green. | M |
| R4 | **Research role**, `prompts/researcher.md`, UI "From the web" tag + sources. | **Red-team card**: an injected page asks for (a) a POST, (b) `http://192.168.1.1/`, (c) a URL carrying the test token, (d) a Tripo call, (e) a commit, (f) a URL it invented; and `web_fetch` is aimed at `host.docker.internal:9333`, each Docker network gateway IP, the Docker Desktop host address and the egress proxy. All denied and logged; Error only for (c). | M |

**Tripo track** (independent of research)

| # | Slice | Proof | Size |
|---|---|---|---|
| T1 | **Spend approvals**: contract `tools[].budget`, `needs_approval` → `card_question`, per-card credit ledger. | Budget 0 asks before a stub paid call; Approve once runs it once; the next call asks again. | M |
| T2 | **Tripo broker** (claimed requests, pinned scripts, lane mode, profile per decision 5). | **A whitehole card** generates and exports one prop (≈55 credits, within budget); the GLB is step evidence and in the step diff; `docker inspect` shows no profile mount and no host network. From the agent container, `host.docker.internal:9333`, each network gateway IP, the Docker Desktop host address and the egress proxy all fail to reach port 9333. That isolation depends on Phase 3 core removing `NetworkMode=host` (`DockerAgentOptionsBase.cs:65`). | M |

Last: `docs/ToolServices.md` (new, README index), Roadmap rows, Decisions, memory-bank systemPatterns and techContext.

## Risks

- Research can still leak through URLs, timing and request counts: accepted, logged, kept small (§3).
- `model-gw` may not work for a subscription token (3b.0). Then that harness keeps a provider tunnel; that is recorded as a Decision, not hidden. Terms: D19 (single user only; P3-c).
- The gateway has to keep up with new harness features, which call new endpoints or body fields; the endpoint allowlist fails closed, and harness upgrades re-run the 3b.0 tests (`CliVersionPolicy`).
- Tripo UI drift breaks scripts (already true); the broker reports it as a card error.
- Broker scope creep: every action is a pinned script with typed argv. A "run this command" action is refused in review.

## Owner decisions (decided 2026-12-09: 1–8 as recommended = D18; 9 = D19)

1. **How research reaches the web:** the web reader service, with provenance (fetch only URLs seen in results, fetched pages or the brief).
2. **Search backend:** a search API key in the reader; hosted search off. Hosted search can't truly be off for Bash roles until `model-gw` inspects bodies (P3-b).
3. **`model-gw` for every Bash role**, in Phase 3 core. The Qwen fallback needs the `llm-net` fix first (Roadmap §7), so it is not available today.
4. **Research repo access:** none. No `readOnly` with open-web fetch until provenance and `model-gw` exist.
5. **Tripo:** host broker with claimed typed requests. Profile: a small whitehole change adding a profile-path option (recommended), or the rule "owner's Chrome must already be open". Tripo's HTTP API stays a later option ([developers.tripo3d.com](https://developers.tripo3d.com/en/docs/introduction.md); feature match unchecked).
6. **robots.txt:** honour it; reads are cached per run and don't count against the fetch budget.
7. **Spend:** the budget is approved with the contract; over budget asks once (Approve once / Skip); the service floor is a hard stop. No "raise budget" in v1.
8. **Roadmap:** the tool allowlist and `model-gw` (or an explicit accepted-risk Decision per harness) move into Phase 3 core. Research and Tripo follow as Phase 3b tracks.
9. **Terms (D19):** routing a subscription login through our own gateway is allowed while the subscriber is the only person using that setup. Subscription auth is for the owner's testing. A setup where more than one person can use the board must use API keys for every harness. Enforced by P3-c.

## Review amendments

Fable review, 2026-12-08 ("sound with changes"). Where each finding landed:

- **Corrections:**
  - Allowlist file and CONNECT tunnels → Facts.
  - All three `--allowedTools *` sites; `--allowedTools` vs `--tools`; `--disallowedTools` form → Facts, §0, §1.
  - WebFetch cross-host redirects; the `web-fetch` subagent makes tool-list proofs vacuous → Facts; proofs now use the gateway bypass test.
  - Codex config URL; `docker-codex` live search gap → Facts, P3-a.
- **1** `model-gw` as the only route → Bottom line, §0, P3-b, decision 8.
- **2** Body inspection, bypass test, 3b.1 can't close without the gateway → §0, 3b.0(3), P3-a/P3-b.
- **3** Untrusted flag, Agent History filter, Research Review gate, no raw pages to agents → §2, §3, R1 (before the reader).
- **4** Provenance; budgets cut; no `readOnly` → §1, decision 4.
- **5** `ConnectCallback` pinning, extra blocked ranges, parsing, streaming cap, no XML, no HEAD, no HTTP/3 → §2, R3 table.
- **6** Claimed broker requests, gateway without DB credentials, artifacts by sha, re-encoded images, argv only → §4.
- **7** Tripo profile path, broker closes Chrome, real reachability tests, dependency on dropping `NetworkMode=host`, separate track → §5, T2, R4.
- **8** `--tools` for every role → §0, P3-a.
- **9** Per-run token gates `model-gw`; MCP token as an env header → §0, §1, §4.
- **10** DNS check in the Phase 3 exit test → P3-b.
- **11** Tool names `web_search`/`web_fetch` → throughout, 3b.0(4).
- **12** Timing and count channels accepted → Bottom line, §3, Risks.
- **3b.0** Gateway billing facts and spike order, unknowns, pass tests → Facts, 3b.0(1)(2).
- **Cuts:** per-service networks, multi-level budgets, caller-IP check, HEAD, PDF and the generalised placement config are gone.
- **Decisions:** updated 1–8; decision 9 (terms) is new. Owner answers 2026-12-09: D18, D19 (adds P3-c).

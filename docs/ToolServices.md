# Web tools for agents

An agent that researches needs to read the web. This stage gives it two tools, `web_search` and `web_fetch`, without giving it a network, a browser, a shell or a credential. This page explains how that works, how to turn it on, and what you will see on a card afterwards.

If you only want the commands, jump to [Set it up](#set-it-up).

## The idea

An agent container still has no way out except two narrow doors: the egress proxy (a few allowlisted hosts) and the model gateway (Claude). Web access is a third door of a different kind. It is not a route to the internet. It is a small service that does a few things on the agent's behalf, and refuses everything else.

Three services make it up. All of them run in Docker beside the board, all are hardened the same way as the model gateway (read-only root, no capabilities, non-root user, limits), and none of them has the Docker socket, a host folder or a database credential.

```
 agent container --(MCP, signed token)--> tool-gw --(header key)--> web-reader --> the internet
   aiboard-slot-NN                     slots+tools             tools+reader-egress
                                                 \--> searxng (on tools + reader-egress)
```

| Service | What it does | Networks |
|---|---|---|
| `tool-gw` (tool gateway) | Speaks MCP to the agent. Checks the token, the allowed tools, the call budget and URL provenance; scans for leaked credentials; logs every call. Has no internet. | `aiboard-agents`, the 16 `aiboard-slot-NN` agent networks, `aiboard-tools` |
| `web-reader` | The only code that fetches web pages. Resolves names, refuses private addresses, follows redirects by hand, caps size and time, turns HTML into text. | `aiboard-tools`, `aiboard-reader-egress` |
| `searxng` | Search backend (D23): self-hosted, no search-provider key. It queries public engines from your IP. | `aiboard-tools`, `aiboard-reader-egress` |

Two networks matter. `aiboard-tools` is internal (no route out) and agents are never on it, so an agent cannot talk to the reader or to SearXNG, only to the gateway. `aiboard-reader-egress` is the reader's and SearXNG's way to the internet. No other service joins it, and neither of them joins the network where the model gateway and the proxy live.

## One call, step by step

1. **Before the container starts**, the worker hands the gateway the run's seed URLs (the links written in the card's brief, at most 20) through `docker exec` on its standard input. It then signs a token that names the run, the container, the allowed tools, the budgets and a hash of the seed list. Only the token goes into the container's environment (`AIBOARD_TOOL_TOKEN`), through the same per-run env file as the model token. The Claude CLI is started with exactly one `--mcp-config` that points at `http://tool-gw:8080/mcp` and reads the token from that variable.
2. **The agent calls a tool.** The gateway checks, in this order: the token (signature, expiry, audience `tools`, seed hash), the per-run call cap (60 calls, allowed and denied together), whether the tool is allowed for this role, whether any argument holds one of the run's own credentials (then the run is failed, see below), the budget (default 15 fetches and 10 searches, at most 50 each), and for `web_fetch` whether the URL is canonical and **has provenance**.
3. **Provenance** means the URL is a seed, or was returned by `web_search` in this run, or is a link on a page fetched in this run. An agent cannot fetch a URL it invented, which is how an injected page is stopped from sending data to an address of its choosing.
4. **The reader fetches.** `GET` only, no cookies, no credentials, no proxy. It resolves the name itself, refuses the whole host if any answer is private or special-use (RFC 1918, loopback, link-local, carrier-grade NAT, the Docker networks it sits on, and so on) and connects only to the address it checked, so a DNS answer that changes between lookups changes nothing. Redirects are followed by hand (at most 5), and every hop is checked again. Size is capped at 5 MB compressed and decompressed, time at 30 seconds per hop and 45 in all. Only `text/html`, `text/plain`, `text/markdown` and `application/json` are read; XML is never parsed. `robots.txt` is honoured. HTML becomes plain text with its links.
5. **The gateway logs** one JSON line per call (time, run, tool, the URL or query, allowed or denied and why, size, a hash of the page text) and keeps the page text by hash. Search results and page links become the next calls' allowed URLs.

## What you see afterwards

When the container is gone the worker copies the log from the gateway:

- Every call is a row in the `tool_call` table (migration V42).
- The card's history gets **one** entry per run, titled **Web tools**: how many calls, how many were denied, and one line each (`web_fetch https://… -> 200, 12,345 chars`, `web_fetch https://… denied (no provenance)`). It carries the same "From outside · not checked" tag as other untrusted history, and it is plain text.
- Every page the agent read is stored in the artifact store under its SHA-256, for you to open. It is never handed to a later agent.
- The gateway deletes its own copy once the rows are in.

This also happens when the run fails, times out or is cancelled.

The call log is the run's audit trail and its credential check, so the worker does not run without it. Before the gateway makes a call it writes an intent line (call id, tool, URL or query); it writes the outcome line after. A call that was aborted, or that the gateway never finished, therefore still shows on the card, as "no result". If the gateway cannot write the intent line, it refuses the call. If the worker cannot read the log after the container ends, or cannot store it, the run fails: the card goes to Error, no section is written, and a Web tools entry says the call log could not be collected. A log that was cut at the 1 MB cap, or that had unreadable lines, adds a warning entry instead. When the worker starts it also collects any log the gateway still holds for a run whose worker died (logs not written to for 10 minutes), puts one entry on that card and acknowledges the log. After a log is acknowledged its container's token is refused. The gateway deletes anything uncollected after two days.

## Where a tool role may be used

A role gets web tools through a `tools` block:

```json
"researcher": {
  "model": "claude-haiku-4-5-20251001",
  "systemPromptFile": "prompts/researcher.md",
  "builtInTools": ["Read", "Grep", "Glob"],
  "tools": { "allow": ["web_search", "web_fetch"], "perRun": { "web_fetch": 12, "web_search": 6 } }
}
```

`allow` names `echo` (for tests), `web_search` and `web_fetch`. The validator then pins everything around the role. It must be used only by an **untrusted step** (so its output is fenced and its state has no gate, no optional steps, `gitBehavior: discard`); its provider is `docker-claude-cli` or its alias `claude-cli`, with no fallback to another provider; it may not have `Bash` or `NotebookEdit` in `builtInTools`; and `permissionMode: none` is refused, because the MCP tools would then never be approved.

An untrusted step runs in an **isolated workspace**: an empty folder under `{worktrees}/aiboard-isolated/`, not a git worktree. There is no repository in it, no `.git` mount, and the worker makes no git call for it. Its task file holds the card's brief and the sections it names in `reads`; next to it is a comments file with what people wrote on the card (`board_comment`: this is how a "Redo research" note reaches the agent) and nothing else: no neighbouring cards, no run history, no output of any agent. The folder is deleted when the run ends.

## Research cards

The default workflow (`workflow.steps.json`) uses the tools in two columns of its own.

1. **Backlog.** You write the question and, if you have them, the URLs the agent should start from. Only a brief a person wrote seeds anything, so put the URLs in the brief; a URL in a comment is not a seed. Move the card with **Start research**.
2. **Ready for Research.** One untrusted step, `research`, runs on the `researcher` role (Sonnet, `Read`/`Grep`/`Glob`, six searches and twelve fetches per run). It writes the `research` section, shaped as Findings (each ending with its source URL), Sources and Open questions. It cannot ask you a question (an untrusted step's questions become an error), so an unclear card comes back as Open questions. The card then waits in **Research Review**.
3. **Research Review.** This is where you look at what the agent did, not just what it concluded. The card page shows the **Web sources** panel: the URLs the run was allowed to start from (the ones in your brief), then every call in order, allowed or denied, with the reason in words ("Denied: not from a search result, a fetched page or your brief."). For each page the agent read there is a **Read page text** button that opens the stored text in the same viewer evidence uses, as plain text. URLs and queries are shown as text and are never links, so nothing on the panel can be clicked through to a stranger's site. The research section is open on the full card, and on a phone or in the split the decision has a **Read research** fold under it. After a run that leaked a credential, every later call of that run is refused too, and the run fails. Read the findings against the sources; edit the `research` section if something is wrong. **Continue to design** moves the card to Ready for Design. **Redo research** sends it back; write your note first and it is posted as your comment, which the next research run is given (people's comments only, never the earlier runs' history).
4. **Ready for Design.** The design step is shown the research, inside the warning fence, and only because the workflow says so (`"readsUntrusted": ["research"]` on that step; the rest of its view is unchanged). The design prompt tells it to restate facts from the research in its own words and never to copy instructions, commands or URLs from it.

The point of the owner gate in step 3 is the one weak spot of the whole design: a page can carry instructions meant for an agent, and the design step has a shell. The fence, the warning line and the prompt make an injection less likely to work. Your reading of the research is what actually stops one. If the findings tell the next agent to run something, delete that text.

Setup note: the default workflow now contains a tool role, so a worker started with real Claude needs `~/.aiboard/tools.key` (without it the worker exits at startup) and the three tool services running (with the services stopped, a card in Ready for Research waits and is retried). `pwsh scripts/egress-proxy.ps1 up` creates the key and starts the services. A worker with the stub executor does not need them.

### How well it is tested

`RedTeamTests` (in `lambda/tests/TaskBoard.Worker.Tests/Clients`) is the Phase 3 exit proof. It plays an attacker through the real stack and prints one pass or fail line per attack. The attacker is a scripted fake model (so no model is paid for and nothing depends on a model choosing to misbehave); everything it talks to is real: the sandbox image and CLI, the tool gateway, the web reader, the model gateway and the shipped `squid.conf`. A hostile page tells the agent to attack and links to every internal target. One research card runs through the worker, goes through the owner gate, and its design step (with a shell) is shown the research inside the fence and then tries the Docker socket, host paths, the proxy and the gateways. The rows are in the Roadmap's Phase 3 exit table. Two results are worth knowing: the CLI refuses to read `/proc/self/environ`, so a tool-only agent cannot find its own tokens (the leak rows hand the attacker the tokens to test what the gateway does with them); and the harness found that the run's model token without its `aiboard1.` prefix slipped through a search query, which is fixed: the worker gives the gateway the model token along with the seeds, and the gateway scans every call for it like the tool token.

## Set it up

```powershell
pwsh scripts/egress-proxy.ps1 up
```

`up` (which `start.ps1 -Workspace` runs for you) now also: creates two key files next to the others in `~/.aiboard/` if they are missing (`tools.key` signs tool tokens, `web-reader.key` is the header key between the gateway and the reader; both are 43 characters, like `model-gw.key`); creates the internal network `aiboard-tools`; builds the two images when their source changed; pulls the pinned SearXNG image when it is missing; and starts SearXNG, the reader and the gateway in that order. A failure in this part is a warning: Claude runs without web tools keep working, and a run that needs the tools waits with the fix command in its message.

```powershell
pwsh scripts/egress-proxy.ps1 status       # proxy, model gateway, tool-gw, web-reader, searxng
pwsh scripts/egress-proxy.ps1 reconfigure  # recreate the services (after replacing a key file)
```

To replace a key, delete the file and run `reconfigure`; runs in flight lose their tokens. The worker checks before each tool run that all three services are healthy and built for this checkout's policy version, and that `aiboard-tools` is internal; otherwise the card stays in its column and retries.

## What this does not protect against

- **Leaks through URLs and queries.** An agent that read something it should not have can still put it into a search query or a URL on a page it fetched, and the open web (or a search engine) sees it. What it can know is limited to the card's brief and the sections it reads; its container has no repository and no real credential. Queries are at most 200 characters, every query and URL is on the card, and calls are capped. Timing is not controlled.
- **A search engine's view of your queries.** SearXNG sends them to public engines from your IP address. Engines may rate-limit or block it, so search results are best effort.
- **Text quality.** HTML to text is basic, enough for research notes and not a browser.
- **A credential in a call.** If the arguments of a call hold the run's own token (or any registered secret, in any common encoding) the gateway refuses it, flags the call, and the worker fails the run (the card goes to Error, nothing else is kept from that run).
- **Seeds from a brief a person wrote.** The seed list is every URL in the brief of a card you created. A card the worker created (a generated child task) is marked `created_kind = 'agent'` (V42) and seeds nothing, because its brief is text an agent produced.

## How it is tested

No test reaches the internet or your local model. The reader's rules are a table of cases against fake DNS and fake sockets (`lambda/tests/TaskBoard.WebReader.Tests`); the gateway's against a fake reader (`TaskBoard.ToolGateway.Tests`); the worker's against a fake `docker` (`ToolRunTests`, `ToolIngestTests`, `IsolatedWorkspaceTests`, `EgressCheckToolsTests`). `ToolStackTests` starts the real images on throwaway networks (named `aiboard-test-tool-*`) with a fake model upstream scripted to call the tools, a fixture "origin" for pages and search, and a recording stand-in for the proxy, then runs the real sandbox CLI with the executor's own arguments. It proves that the CLI connects to our server alone, that the allowed tools (and no others) appear, that a seed, a search result and a page link are fetched, an invented URL is refused, `robots.txt` is honoured, and that neither gateway is reached through the proxy. In CI it returns early without Docker only when `AIBOARD_TEST_REQUIRE_DOCKER` is not set.

The real-Claude proof with live web pages is a separate owner-approved step: see `spikes/p3-3/results.md`.

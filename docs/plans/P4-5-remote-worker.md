# P4-5: the remote worker and its worker-to-API protocol

**Superseded 2026-12-15 (D28) by [P4-5-capture-and-ci-checks.md](P4-5-capture-and-ci-checks.md): not built.** Kept for its threat model, in case a remote worker is ever needed.

Status: plan, 2026-12-12. Stage 5 of [P4-worker-pool.md](P4-worker-pool.md), written to its Review amendments S3 (the laptop needs a worker-to-API protocol), W5 (reaping on other hosts), S4 (migration numbers at merge) and to P4-1a's B2 deferral (cross-host removal keyed on the Docker daemon id). Composes with the open plans [P4-1a](P4-1a-worker-registry.md) (registry, `claimed_worker_id`), [P4-2](P4-2-capabilities.md) (capabilities, `Requirements`, "signing needs the P4-5 identity"), [P4-3](P4-3-quota.md) (quota rows, `card.wait`) and [P4-4](P4-4-resource-leases.md) (`resource_lease`; slot identity deferred here). The GPU broker (P4-6) is not in this stage. Owner decision 4 (which machine, OS, GPU) is unanswered: the design is machine-agnostic and "What the laptop answer changes" lists what it decides.

## Decisions assumed (owner: flip any of these)

| # | Assumption | If you flip it |
|---|---|---|
| A1 | A **narrow worker API** (`/worker/v1/*`), one endpoint per store method the worker uses, with the server enforcing scope. Not remote Postgres. | Remote Postgres over `cloudflared access tcp`: much less code, but the laptop holds a database login (see "Alternatives"). |
| A2 | The **local worker keeps direct Postgres** (`Worker:Transport=postgres`, the default). The API transport is opt-in per worker. | Moving it later is a config change once the HTTP path has run for a while. |
| A3 | **Two independent credentials per remote worker:** a Cloudflare Access service token at the edge for `/worker/*`, and an API-minted worker credential checked by the API. Either alone gets nothing. | Drop the service token: simpler, but the origin then has one layer, and the Tunnel route is open to the internet for that path. |
| A4 | A worker credential is **bound to one project** and carries a **ceiling**: allowed gate types, providers, capabilities and roles. The laptop's ceiling excludes `system_merge`, Claude, tool roles and untrusted steps. This also settles P4-2's A4 (signed capabilities). | No ceiling: a stolen laptop token could claim anything in the project. |
| A5 | **Reads are scoped:** card summaries for columns the credential could claim; detail (brief, comments, sections) only for a card the worker has claimed, or a card that card references or is blocked by. | Whole-project read: simpler selection, bigger leak on theft. |
| A6 | Evidence a remote worker produces is **labelled as such**, and a diff is **re-verified on the trusted host before merge**. | Trust the laptop's diff: a compromised laptop could show the owner a diff that is not what merges. |
| A7 | The API **writes** artifacts (BD1's read-only artifact mount for the API container becomes read-write for that one directory). | A separate upload service: more moving parts, same exposure. |
| A8 | Wake-ups by **SSE** (`GET /worker/v1/wake`); the 60 s safety poll stays. | Long-poll: works the same, slower to wake. |
| A9 | Credential life **90 days**, rotation with a **24 h overlap**, revocation immediate. | Shorter life, or never-expiring with manual rotation. |
| A10 | The API **refuses a worker whose protocol version or workflow hash differs** from its own. | Warn only: a laptop with an old workflow could produce transitions the board does not expect. |
| A11 | The **machine key is the Docker daemon id** (`docker info --format '{{.ID}}'`), not the host name. Two workers on one daemon share it. | Host name: wrong when two engines run on one machine, or a name is reused. |
| A12 | The **server mints claim tokens** for HTTP workers (today the worker mints them). | Worker-minted tokens: a stolen credential could pre-pick tokens. No gain. |
| A13 | A remote worker needs an **`origin` remote** for the target repo and its own credential for it (a deploy key limited to that repo). **Merges stay on a trusted host.** | Merge from the laptop: the laptop could push to the default branch. |
| A14 | **Remote attempts never auto-accept.** A remote attempt stays `verifying` until a trusted host recomputes the diff (and optionally re-runs the check), then it is presented. (Owner decision 1; Review amendments B2, H2.) | Auto-accept on the worker's own check: a compromised laptop could self-approve. |
| A15 | **Remote-written text is treated like the worker's own words, not fenced as `untrusted`** for downstream readers, but its author credential is recorded and shown. (Owner decision 2; H5.) | Fence it: safer, but design and review agents then read remote output as quoted data. |
| A16 | **The laptop may not claim review or gate states for work its credential produced.** The ceiling is an allowlist of state names. (Owner decision 3; H5.) | Allow it: one machine could produce and approve its own work. |
| A17 | **Branch protection on the default branch is a precondition**, not a recommendation. (Owner decision 4; M5.) | Without it the D14 merge guard is the only barrier. |
| A18 | **BD1 gets a second, separate writable mount** (`/data/artifacts-incoming`), recorded as a Decisions entry. (Owner decision 5; M1.) | Make the main mount writable: rejected. |
| A19 | **Slice 6's Claude ceiling is test-only:** the second PC worker may run a Haiku step through HTTP in the proof, but the laptop's ceiling never lists Claude. (Owner decision 6.) | Allow Claude on the laptop: needs its own `claude.env` and gateway, against "no logins". |

## Bottom line

- **Build a worker API, not a database tunnel.** The worker already reaches the board through a small set of store interfaces. Mirror each one over HTTP, with the same fencing, and let the server decide what the caller may touch. The laptop never holds a database login, never sees another project, and a stolen laptop can act only on cards it holds a live claim on.
- **Two layers of identity.** The Cloudflare Access service token proves "a machine the owner enrolled at the edge". The worker credential proves "worker X, project P, with this ceiling", and is revocable by the owner without a Cloudflare change.
- **Fencing survives the network.** The server mints the claim token, binds it to the credential, and applies the existing `ClaimFence` to every card-scoped request. The lease stays on the database clock. The worker's self-fence uses only the time it sent a request plus the remaining lease the server reports, so a slow or lost response can only make it stop early.
- **The first proof is a second worker process on this PC** running through HTTP against the scratch database, with the real executor, before any laptop exists. The same store contract tests run against both transports, and a response-dropping handler proves "applied once" over a flaky link.
- **Honest limits.** A compromised remote worker can lie about what it did on cards it holds. The ceiling, scoped reads, transition checks, the merge-time diff verification and fast revocation bound that; they do not remove it. Research (web tools), merge and anything needing a login stay on the trusted host.

## Facts this plan relies on

Verified in the repo at `a429462` unless marked "from plan".

- **The worker talks to Postgres directly through these seams** (`Program.cs` registrations): `ITaskBoardClient`/`DbTaskBoardClient`, `ICardDependencyClient`, `ICrossReferenceResolver`, `ICardSections`/`PgCardSections`, `ICardEvents`/`PgCardEvents`, `PgCardClaims` (concrete; `RenewAsync` is `virtual`), `PgStepStore` (concrete), `PgQuestionStore` (concrete), `IRunStore`/`PgRunStore`, `IDependencyWaitStore`, `IMetricsStore` (metrics mode, owner tooling), `PgBoardChanges` (LISTEN `aiboard_board`), `ProjectGuard` and `InitRunner` and `PrerequisiteValidator` (startup probes), `ToolCallIngest` (direct `tool_call` SQL). From plans: the worker registry (P4-1a), the quota store (P4-3), `resource_lease` (P4-4), `claimed_worker_id` and `aiboard.worker` container labels (P4-1a).
- **Fencing is in SQL.** `CardClaimGuard` sets `ClaimFence(cardId, token)` (AsyncLocal); `DbTaskBoardClient` writes and `PgCardEvents.AddAsync` add `claim_token = token` to the statement; zero rows throws `ClaimLostException`. `PgCardClaims.RenewAsync` never revives an expired lease. `ClaimLease` cancels the run when no renewal was confirmed before `lastConfirmedEnd - SafetyMargin` (15 s, at most lease/4) on a local monotonic clock.
- **Claim token minted by the worker** today (`TryClaimAsync(card, column, token, claimedBy, lease)`).
- **The step store, question store and run store write without a fence** except through `CardLock.LockAsync` (`AskAsync`, `AppendFixRoundAsync`, `ProposeContractAsync`: the locked row must carry the fence token and a live lease).
- **Artifacts:** `FileArtifactStore` (`{sha[..2]}/{sha}`), one directory shared by the worker and the API (same machine). BD1 mounts it **read-only** into the API container. Evidence manifest limits: relative paths, 50 MB each, 20 items, png/jpg/webp/gif/mp4/webm/md/txt/log.
- **Git:** the worker owns all git writes. It pushes the card branch (`--force-with-lease` against an expected tip), pushes `refs/aiboard/attempts/{card}/{label}/{n}`, and `MergeRunner` merges to the default branch and pushes. The step merge guard (D14) refuses a merge when the remote tip is not a worker-owned SHA. Step k>1 already rebuilds its start point from `origin` (fetches the card branch and attempt refs when a commit is absent locally).
- **Auth in the API:** `AccessAuthenticationHandler` validates `Cf-Access-Jwt-Assertion`; the name is `email ?? common_name` (a service token's `common_name` is its client id). The fallback policy allows only `AllowedEmails` (or the dev cookie), so a service-token JWT is already refused on `/api/*`.
- **Live:** `LiveHub` listens on `aiboard_ui` only; `aiboard_board` (bare project id) is listened to by workers via `PgBoardChanges`. The UI SSE (`/api/projects/{p}/live`) already works through the tunnel with a 25 s heartbeat.
- **Network:** Postgres publishes on loopback only. `board.ps1` stops at the tunnel route `http://api:8080`. D20: board server components only in Docker.

## Alternatives considered

| | Remote Postgres over the tunnel (`cloudflared access tcp`) | Worker API (recommended) |
|---|---|---|
| Code | Almost none: a connection string and a local `cloudflared` listener | A contract, a server group, an HTTP client for each store, tests |
| What the laptop can reach | Everything its database role can: every project, owner sections, claims, the worker table. Row-level security could narrow it, but the store SQL and `ClaimFence` run in the client, so a stolen login writes any row with any `claim_token` | Only what a request is allowed to touch, decided server-side per credential, with fencing applied by the server |
| Revocation | Rotate the role password (every consumer restarts, D22) | Revoke one credential row; its claims are released at once |
| Auth model | A database password on the laptop plus Access TCP | Service token plus a scoped credential; no database secret leaves the board host |
| Latency | One TCP round trip per statement, many per step, over a tunnel | One HTTP call per store operation; coarse enough to batch |
| Flaky link | Npgsql connections drop mid-transaction | Idempotent operations with retry rules |
| Fit with D20/D22 | Puts a database login on a second machine | Keeps the database on the board host |
| Verdict | Rejected: it makes the laptop a full database client | Chosen |

A middle option (a generic "run this SQL" endpoint) is rejected for the same reason as the first: scope would live in the client.

**Granularity.** One endpoint per store method (a thin, typed mirror), not "claim next job" with the server choosing. The worker keeps its selection, dependency, quota and capability logic unchanged; only the data access moves. That keeps the runners identical across transports and lets the same contract tests run against both implementations.

## Design

### 1. The surface: what goes over HTTP

Every row is one seam. "Direct" means the same code as today; "HTTP" means a new `Http*` implementation behind the same interface.

| Seam | Methods the worker uses | HTTP route group | Scope enforced by the server | Idempotency |
|---|---|---|---|---|
| Claims (`ICardClaims`, extracted from `PgCardClaims`) | `TryClaim`, `Renew`, `Release` | `POST /worker/v1/claims`, `.../{card}/renew`, `.../{card}/release` | Card in this project; column is claimable under the ceiling; token minted by the server and bound to the credential | Claim carries `requestId`; a repeat returns the same claim. Renew and release are naturally idempotent |
| Board client (`ITaskBoardClient`) | `GetBoardCards`, `GetCard`, `GetComments`, `MoveCardToColumn`, `SetField`, `ClearField`, `AddLabel`, `RemoveLabel`, `Assign`, `Unassign`, `CreateCard`, `GetCurrentUser` | `GET /worker/v1/cards`, `GET .../cards/{id}`, `GET .../comments`, `POST .../move`, `PUT .../fields/{name}`, ... | Reads per A5. Writes need a live claim by this credential on that card. A move's target must be a transition target of the card's current state (checked against the API's own workflow). `CreateCard` only as a child of a claimed card, in a column its state's `generationConfig` allows | Moves and sets are naturally idempotent (same target). `CreateCard` carries `clientOpId` (unique column) |
| Sections (`ICardSections`) | `List`, `ListForCards`, `WriteAgent` | `GET/PUT .../sections` | Claim held; the key must be a section the card's state's steps write or `optional:*`; 100 000-char cut stays | `WriteAgent` is an upsert: idempotent |
| Run log (`ICardEvents`) | `Add` (append or replace by key), `List` | `POST .../events` | Claim held; kind is one the worker writes (`step`, `run`, `gate`, `step_loop`, `candidate`, `cache_hit`, ...), never `comment` or `tool` | Append carries `clientOpId` (unique column on `card_event`); replace-by-key is idempotent |
| Step store (`IStepStore`, extracted from `PgStepStore`) | `StartAttempt`, `RecordAttemptCommit`, `RecordAttemptResult`, `RecordCheck`, `AddEvidence`, `Present`, `FailAttempt`, `Requeue`, `ProposeContract`, `AppendFixRound`, the step and merge-expectation reads | `.../steps/...` | Claim held. Owner decisions (`Accept`, `Reject`, `DecideContract`, `SetApprovalMode`) are **not** in the worker API | State-conditional updates (`running|verifying` only) are idempotent; `StartAttempt` and `AddEvidence` carry `clientOpId`; `AppendFixRound` is idempotent per `(card, round)` |
| Questions (`IQuestionStore`, extracted) | `Ask`, `GetOpen` (for `QuestionRecorder`) | `.../questions` | Claim held. `AnswerAll` is owner-only and not exposed | `Ask` carries `clientOpId` (a batch withdraws the previous open batch, so a replay returns the first result) |
| Run store (`IRunStore`) | run and step-result writes, rate-limit counter | `POST /worker/v1/runs`, `.../runs/{id}/steps` | Project stamped by the server; card must be claimed by this credential | `runId` is a client uuid already; unique key |
| Dependencies (`ICardDependencyClient`, `IDependencyWaitStore`) | blockers, blocked, add/remove blocked-by, wait observations | `.../dependencies` | Reads per A5; `AddBlockedBy` only between a claimed card and a card created under it or named in its front matter | Set semantics: idempotent |
| Cross references (`ICrossReferenceResolver`) | `#N` resolution | `GET .../references` | Reachable cards only (A5) | Read |
| Registry, quota, leases (from P4-1a/3/4) | register, heartbeat, state, quota mark/clear/probe, lease acquire/renew/release | `/worker/v1/workers`, `/quota`, `/leases` | One worker row per credential; quota rows are account-wide and the server applies its own rules | Each is idempotent by key or conditional |
| Wake-ups (`IBoardChanges`, extracted from `PgBoardChanges`) | wait for a change | `GET /worker/v1/wake` (SSE) | Project-scoped | Level-triggered |
| Artifacts (`FileArtifactStore` writes) | put, exists | `PUT /worker/v1/artifacts/{sha256}`, `HEAD` | Hash recomputed; size and type limits; attached only through an evidence call on a claimed card | Content-addressed: idempotent |

**Not exposed, on purpose:** owner decisions (accept, reject, approve, answer, decide, move without a claim), comments, owner section edits, project and card creation outside a claimed parent, `PgMetricsStore`, `InitRunner`, `ProjectGuard` writes, `ToolCallIngest` (tool roles are local only), any endpoint that returns a secret, key or file path.

**Startup probes** (`PrerequisiteValidator` Postgres probe, `ProjectGuard`) get API forms: `GET /worker/v1/whoami` returns `{project, projectExists, credential label, ceiling, serverTime, protocol, workflowHash, buildSha}`; the Postgres probe is skipped in API mode.

**Contract and client placement.** DTOs and routes' shared types go in a new class library `TaskBoard.WorkerProtocol` (referenced by Api and Worker; it references nothing else, so the "Api must not reference Worker" rule holds). The Http implementations live in `TaskBoard.Worker/Clients/Remote/`. The server group is `TaskBoard.Api/Worker/WorkerApi.cs`, built on the existing stores (`PgCardClaims`, `PgStepStore`, ...) with a request-scoped `ClaimFence`, so the fencing SQL is the same code as today.

### 2. Auth: who is the remote worker

**Edge layer (Cloudflare Access service token).**
- The owner creates a second Access application for the path `board.<domain>/worker/*` with a **Service Auth** policy that names one service token per remote worker. The existing browser application keeps its email policy and does not cover `/worker/*` (the most specific path wins; documented with the exact dashboard steps).
- The worker sends `CF-Access-Client-Id` and `CF-Access-Client-Secret`; Access adds `Cf-Access-Jwt-Assertion` with `common_name` = the client id.
- `AccessAuthenticationHandler` is reused. A new policy `WorkerEdge` requires a valid JWT whose `common_name` is in `CloudflareAccess:WorkerServiceTokens` (a list in `board.env`, `CloudflareAccess__WorkerServiceTokens__0`). The existing `/api` fallback policy already refuses it (its name is not in `AllowedEmails`), and the new policy refuses an owner JWT (an email is not in the list). A test pins both directions.

**Application layer (worker credential).**
- Table `worker_credential` (new migration; number at merge, S4): `credential_id uuid`, `project_id` (FK `board_project`, cascade), `label` (shown as the worker's name base, e.g. "laptop"), `secret_hash` (SHA-256 of a 256-bit random secret; the secret itself is never stored), `previous_secret_hash` + `previous_valid_until` (rotation overlap), `access_client_id` (the service token this credential must arrive with; a mismatch is refused, so a stolen credential cannot ride another machine's token), `ceiling jsonb`, `created_at`, `expires_at`, `revoked_at`, `last_used_at`.
- Wire form: `Authorization: Bearer aiw1.{credential_id}.{secret}` (base64url). The API hashes the secret, compares in constant time, and loads the row on every request (one indexed lookup; no cache, so revocation is immediate).
- **Ceiling** (JSON): `gateTypes` (e.g. `["agent_run","step_loop"]`), `providers` (e.g. `["stub","docker-claude-qwen"]`), `capabilities` (the P4-2 vocabulary it may advertise; the server intersects what the worker sends with this, which settles P4-2's A4), `roles`, `toolRoles: false`, `untrusted: false`. The server refuses a claim whose state's `Requirements.For` (P4-2) or gate type or providers fall outside it. Until P4-2 merges, the check uses gate type and providers only.
- **Worker identity.** The worker generates its `worker_id` uuid per process start (P4-1a) and registers it; the server records `credential_id` on the `worker` row and refuses a `worker_id` already owned by another credential. `claimed_by` is `"{label} ({worker display name})"` and the new column `board_card.claimed_credential_id` (null = local worker) records who holds the claim.

**Minting, rotation, revocation (owner, on the board host).**
- `scripts/worker-credential.ps1 create|rotate|revoke|list|status`, built like `db-password.ps1`: runs the worker binary's `--mode worker-credential` against the database from the board host (owner files only), writes the secret **once** to a file the owner names (`-Out`; refuses an existing path, a folder or a world-readable location on Linux), never to stdout, an argument, a log or the process list. The owner copies the file to the laptop by hand.
- `rotate` issues a new secret and keeps the old valid for 24 h (A9), so the owner can update the laptop without downtime. `revoke` sets `revoked_at`, **clears `claim_token` on every card this credential holds** (the stale worker is fenced at once and another worker takes the card on the next poll), closes its SSE stream and marks its worker row stopped. Expiry (90 days) behaves like revocation without the claim clearing; the card lease ends it.
- The service token is created and revoked in the Cloudflare dashboard by the owner. Revoking either layer stops the worker.
- **Files on the laptop** (owner files, `~/.aiboard/`, parsed strictly like `ClaudeEnvFile`: size cap, no BOM, exact keys, errors name the path and rule, never the content): `worker-api.cred` (the `aiw1.` string) and `worker-access.env` (`CF_ACCESS_CLIENT_ID=`, `CF_ACCESS_CLIENT_SECRET=`). Both registered with `SecretRedactor` (add-only) when read. `AgentRunProfile.MountProblem` also refuses their folder. The repo-tracked config guard from P3-5 A (no security keys in tracked config) is extended to these key names. No secret in `appsettings`, an argument or an environment variable the agent container can inherit.

**What a stolen laptop can do (the review table, repeated in the exit table).**

| Asset the attacker holds | Can | Cannot |
|---|---|---|
| Both worker secrets, nothing else | Register as the worker; list claimable card summaries of **one project**; **read every card in the claimable columns by claiming it** (claims are rate limited and alerted, H4); claim cards inside the ceiling; write sections, events, steps, runs and uploads for cards **it** holds (author recorded); request a transition of a held card, which the server resolves; create children of a claimed story | Read other projects; read unclaimed, unreachable card detail; decide, approve, accept, answer, comment or edit owner sections; move a card directly; self-accept an attempt; set `MoveTo`, `merge_receipt`, `final` or trust flags; write to another card's or a decided attempt; touch the database; read any owner file or gateway key; claim `system_merge`, tool, untrusted or review states for its own work; keep acting after revoke |
| Plus the laptop's git deploy key | Push any branch to that one repository | Merge to the default branch through the board (merge needs a trusted-host worker; D14 refuses a merge when the remote tip is not a recorded worker SHA). Branch protection on the default branch is the owner's job and is recommended |
| Only the Access service token | Reach the edge | Pass the API's own checks (no worker credential) |
| Only the worker credential, from another network | Nothing: the origin is only reachable through the tunnel and requires the edge JWT | |

### 3. Fencing, idempotency and retries over HTTP

- **Server-minted claim.** `POST /claims {cardId, column, requestId}`: the server mints a 256-bit token, runs `PgCardClaims.TryClaim` with the database clock, stores `claimed_credential_id` and `claim_request_id`, and returns `{won, tookOverFrom, token, remainingMs, leaseMs, serverTime}`. A repeat with the same `requestId` returns the same result (a lost response does not strand a claim). The column must equal the card's real column (already the case) and be claimable under the ceiling.
- **Every card-scoped request carries the token** (`X-Claim-Token`, never in the URL or a log). The server sets `ClaimFence(cardId, token)` for the request scope and calls the existing store; the existing `claim_token = $token` SQL does the fencing. It also requires `claimed_credential_id` equal to the caller, so a token seen elsewhere is useless to another credential. `ClaimLostException` becomes `409 {"code":"claim_lost"}`; the client maps exactly that code back to `ClaimLostException` (an `OperationCanceledException`), so runners behave as today. Other 409s (a state-conditional update that found the attempt already decided) are distinct codes. `401/403` with `{"code":"revoked"}` becomes `WorkerRevokedException`: the run is cancelled like a lost claim and the worker stops polling with a clear message.
- **Lease on the database clock (W3).** `renew` returns `remainingMs` computed in SQL (`claim_expires_utc - clock_timestamp()`). The client's lease end is `monotonic time when the request was sent + remainingMs`, never the arrival time and never a clock reading from the server. A slow response only shortens the client's belief. The self-fence margin becomes `max(SafetyMargin, 3 × the 95th-percentile round trip of the last 20 renewals)` (cap lease/3), so a slow tunnel stops the run early rather than late. Renew every lease/3 and retry inside the interval; the whole retry loop is bounded by `lastConfirmedEnd - margin` and cancelled with the run. Nothing the worker sends contains a time the server trusts.
- **Retries.** The client retries network errors, `408`, `429` (honouring `Retry-After`), `502`, `503` and `504` (a tunnel blip or a `board.ps1 up` restart) with jittered exponential backoff (200 ms to 5 s), never beyond the renewal deadline. Other `4xx` are final. Each request has a 30 s timeout (Cloudflare closes idle proxied responses at 100 s; SSE has its own heartbeat). An outage longer than the margin cancels the run exactly as a database outage does today; the card's lease then expires and another worker takes over.
- **Applied exactly once.** Mutations either are naturally idempotent (upserts, conditional updates, set operations) or carry a client-generated `clientOpId` stored in a unique column on the row they create (`card_event`, `step_attempt`, `step_evidence`, `card_question` batch, created `board_card`, `claim_request_id`). The effect and its dedupe key are in one statement, so a retry after a lost response finds the first result and returns it. This avoids a separate idempotency table, which could not be made atomic with stores that own their transactions.
- **Order.** The client serialises calls per claim (the runners already do) and attaches a per-claim sequence number; the server logs a gap but does not reorder. State-conditional updates make out-of-order replays harmless.
- **Rate and size limits.** Per credential: 30 requests/s with a burst of 120 (429 + `Retry-After`); JSON bodies at most 1 MB; sections and events keep today's text caps. A credential over its budget for a minute is logged for the owner.

### 4. Live wake-ups

- `GET /worker/v1/wake` (SSE, same transport rules as the UI stream: `Content-Type: text/event-stream`, `Cache-Control: no-cache, no-transform`, `X-Accel-Buffering: no`). Frames: `hello {serverTime, heartbeat}`, `wake {}` (level-triggered: "something changed, select again"), `ping {}` every 25 s, `bye {reason: revoked|age|shutdown}`.
- A new `WorkerWakeHub` in the API owns one LISTEN on `aiboard_board` (a second connection beside `LiveHub`'s, same reconnect and `reset` rules) and fans out to the open worker streams of that project. It re-checks each stream's credential every ping and closes revoked ones. Connection cap per credential: 2.
- `HttpBoardChanges` implements the extracted `IBoardChanges` the way `PgBoardChanges` does: one pending signal, so a change during a run is not lost. `PollingRunner` keeps `SafetyPollInterval` (60 s) and idles on `WaitAsync`; while the stream is down it polls at 15 s and logs once. A claim that would have woken it is never lost: selection re-reads the list.
- **Selection traffic.** Selection reads the claimable summaries once per wake (the same data as today's `GetBoardCardsAsync`), with `ETag`/`If-None-Match` over a board version (the max `updated_at_utc` and count) so an idle poll costs a 304.

### 5. Git, the repo and credentials

- The laptop has its own **clone** of the target repository with an `origin` remote and its own worktrees. Nothing about git crosses the API. The worker needs `origin` to work remotely: the step chain already rebuilds each step's start point from the fetched card branch and `refs/aiboard/attempts/*`, and it already treats a failed branch push as a BLOCKER. A repository with no `origin` can only run on the machine that holds it (owner question 4).
- **Credential:** a **deploy key with write access to that one repository**, or a fine-grained token limited to it, held in the laptop's own git config or ssh agent (not in this repo, not in `~/.aiboard`, not mounted into agent containers; agents never push). The owner chooses; a laptop that signs in with the owner's full GitHub login is not supported.
- **Merges stay on a trusted host (A13).** The ceiling excludes `system_merge`; `MergeRunner` runs on the owner's PC worker. The merge guard (D14) already refuses a merge whose remote tip is not an `OwnedShas` entry; for remote workers that set is whatever the credential's worker recorded.
- **Diff verification (A6).** Evidence the worker computes is not trustworthy from a remote host. Evidence rows from a credential carry `source = remote:{label}`; the UI labels them "From worker {label}" (never "From the server"). The API's accept path is unchanged. At merge, `MergeRunner` (trusted host) fetches the expected SHA, recomputes the diff against the recorded base, and compares its hash to the stored `diff` evidence's `artifact_sha256`; a difference refuses the merge with an Error comment ("The diff the worker reported is not the commit's diff"). A **check** result from a remote worker is shown as "reported by worker {label}"; a card can require a trusted re-run of the check at merge (`StepLoop:VerifyRemoteChecks`, off by default, flagged in the exit table as a choice).
- **Prompts and workflow.** The worker runs from its own build of this repository (workflow file, prompts, role config). `whoami` returns the server's `protocol` and `workflowHash` (SHA-256 of the canonical `WorkflowConfigPath` file); `register` sends the worker's. A different protocol version is `426`; a different workflow hash makes claims return `409 {"code":"workflow_mismatch"}` and the Workers screen says "this worker has a different workflow; update it". The build SHA is shown on the Workers screen and warns when it differs from the API's.

### 6. Artifacts

- `PUT /worker/v1/artifacts/{sha256}` with `Content-Length` required and the body streamed: the server hashes while writing to a temp file in the artifact directory, refuses when the digest differs from the path, the size exceeds **50 MB** (the existing evidence cap), or the file is not one of the allowed types by extension and a magic-byte check for image and video. It then renames into the content-addressed place. Existing artifact: `200` without writing.
- Per credential: at most **500 MB per day** and **20 items per attempt** (the manifest already caps the latter). An attempt's evidence call references hashes that must exist; the call fails otherwise.
- The artifact endpoints serve with the existing nosniff and sandboxed headers; nothing about served evidence changes.
- **BD1 change (A7).** `docker-compose.board.yml` mounts the artifact directory `:rw` for the API container only (read-only root, `cap_drop ALL`, no exec on that path stays). The CI board-image job's hardening assertions are updated: the API container still has a read-only root and non-root user; the artifact mount is the one writable path.
- The `FileArtifactStore` used by the local worker is unchanged; an API-mode worker writes none locally for evidence (it streams to the API). `ToolCallIngest` page texts are tool-role only and out of scope.

### 7. Gateways, egress proxy and the laptop's stack

Everything that protects agents is **per Docker host and not shared**:

- The laptop runs its own `egress-proxy`, internal `aiboard-agents` network, slot networks and, if it ever runs a Claude role, its own `model-gw` with its own `model-gw.key` and `claude.env`. Run tokens are verified by the same host's gateway, so keys never cross machines and the API never sees them.
- **The laptop holds no logins and runs no coding agents** (Phase 4 target): its ceiling lists no Claude provider, so no `claude.env`, no `model-gw`, and `EgressCheck` is a no-op for roles it cannot run. It runs what its ceiling allows: `stub`, `docker-claude-qwen` against a model on its own network if the owner wants that, and in P4-6 the broker's pinned actions.
- `scripts/egress-proxy.ps1`, `start.ps1 -WorkerOnly` and the owner files under `~/.aiboard/egress/` are reused. `start.ps1 -WorkerOnly -Remote` (new) reads the worker credential files, runs the proxy, skips Postgres, UI and API entirely, and starts the worker with `Worker:Transport=api`.
- Tool roles (web research) are excluded by the ceiling: their gateway state, `tool_call` rows and page-text artifacts live with the trusted host's stack.
- **No Docker socket and no host path crosses the API.** The API returns no host paths; the worker computes its own worktree and mount paths.

### 8. Cross-host reaping and slot networks (W5)

- **Machine key.** At startup the worker records `docker info --format '{{.ID}}'` (A11) in its `worker` row (`docker_daemon_id`, new column in this stage's migration) and labels every container it starts `aiboard.daemon={id}` next to P4-1a's `aiboard.worker={workerId}`. If the engine cannot report an id the worker falls back to a random id persisted in `~/.aiboard/daemon-id`, so it is stable per machine and the proof still holds.
- **Reaping rule on top of P4-1a's B2.** B2 keeps any container whose card has a live claim, "whoever holds it". With daemon ids the sweep can be exact. A worker's startup sweep and takeover reap look at containers on **its own daemon** only (as today) and remove one when any of:
  1. its card has no live claim (B2's rule);
  2. its card's live claim is held by a worker whose `docker_daemon_id` differs from this daemon (the run moved to another machine, so this container is a leftover and no live run on this machine can own it);
  3. its `aiboard.worker` label names a worker row whose status is `stopped` or lost for longer than the lease.
  It keeps a container whose live claim is held by a worker on this daemon (a sibling worker process on this machine) and, as in P4-1a M4, a container whose `aiboard.worker` id is not in this database's `worker` table at all (a different project or database must never reap this one's). Rule 2 needs `claimed_worker_id → worker.docker_daemon_id`, which is why it waits for this stage.
- **Worktrees** are per machine and are not reaped across hosts. A card resumed on another machine rebuilds its start point from `origin` (fact above), so a leftover worktree on the dead machine is only disk, cleaned by that machine's own startup sweep.
- **Slot networks (P3-6, P4-4 A8).** Docker networks exist per daemon, so a slot is a per-**machine** resource and needs no cross-host coordination: each worker keeps `NetworkSlots` on its file lock. P4-4's deferral reduces to: *if* a worker later runs in a container with no shared lock directory, the lease key is `slot-net@{docker_daemon_id}` with capacity 16 and a nullable `slot smallint` identity column on `resource_lease`. That is **not built here**; this stage only fixes the key, and sets the physical resource keys in P4-4 (`gpu`, `local-llm`, slot networks) to `{name}@{daemon id}` so two machines do not share one GPU's capacity while an account-wide cap (`claude:subscription`) stays global.
- **Stale rows.** The API's sweeper (P4-1a) marks workers lost; a revoked credential's worker row is marked stopped by the revoke.

### 9. API-mode worker, end to end

1. Start: read the two credential files, `GET whoami` (project exists, protocol and workflow hash match, ceiling), `register`, open the wake stream, report daemon id, capabilities (intersected with the ceiling).
2. Poll: list claimable summaries (conditional GET), apply the unchanged selection gates (capability, quota, resource, dependency), `claim`, run the unchanged `AgentRunner`/`StepLoopRunner` against the `Http*` stores, renew as heartbeat, release.
3. Stop: first Ctrl+C finishes the card, then `register` state `stopped`.
4. API outage at start: idle with a clear message and retry; no card is touched.

`Worker:Transport` is `postgres` (default) or `api`. In `api` mode `Database:ConnectionString` is refused at startup (a laptop must not carry one), as are `--mode metrics`, `init`, `agent` against an unclaimed card and any mode needing direct SQL.

## Slices

| # | Slice | Proof |
|---|---|---|
| 0 | **Seams.** Extract `ICardClaims`, `IStepStore`, `IQuestionStore`, `IBoardChanges` from the concrete Pg classes; DI switch `Worker:Transport` with only `postgres`. No behaviour change. | The whole existing suite passes unchanged; a grep test lists every `Pg*`/`NpgsqlDataSource` use in the worker and each is either behind a seam or on the "local only" list |
| 1 | **Credentials and the two auth layers.** Migration (`worker_credential`, `board_card.claimed_credential_id`, `client_op_id` columns, `worker.docker_daemon_id`), `TaskBoard.WorkerProtocol`, `WorkerEdge` policy, bearer handler, `whoami`, `scripts/worker-credential.ps1`, the strict file parsers, board.env key | Auth matrix table test: no JWT, owner JWT, service-token JWT without bearer, bearer without JWT (edge enabled), wrong `access_client_id`, other project's credential, expired, revoked, rotated old secret inside and outside the overlap, `/api` with a worker JWT, `/worker` with an owner JWT. Script test: the secret is written once to the file and appears in no output or log |
| 2 | **Claims over HTTP.** Server-minted tokens, `requestId` replay, renew with SQL `remainingMs`, release, `ClaimFence` per request, `claim_lost` and `revoked` codes, client lease math with round-trip margin, revoke clears claims | The existing `PgCardClaims`/`ClaimFence` tests parameterised over both transports; a fault handler that applies a request then drops the response (claim, renew, release): applied once; a response delayed past the margin cancels the run; a stale worker's write after takeover is refused; revoke frees the card in one poll |
| 3 | **Board reads and writes.** Client, comments, fields, labels, `CreateCard` under a claimed parent, sections, events, dependencies, references, runs; scoped reads (A5); transition validation; ceiling checks; workflow hash and protocol gates; rate limits | Store contract tests run against both transports and compare results; a scope table (other project's card id, unclaimed card detail, unreachable card, foreign `parentCardId`, move to a non-transition column, owner-only event kind, 1 MB+ body, over-budget credential) each refused with the specific code |
| 4 | **Step store, questions and artifacts.** Step and question operations, artifact `PUT`/`HEAD` with the BD1 mount change, evidence `source`, merge-time diff verification, `StepLoop:VerifyRemoteChecks` | `StepLoopRunnerTests` parameterised over both transports; a lying-diff test (the worker reports a diff for another commit; `MergeRunner` refuses); upload table (hash mismatch, size, type, quota, traversal in any field, duplicate); CI board-image job still asserts read-only root and non-root |
| 5 | **Wake-ups and the runner.** `WorkerWakeHub`, `HttpBoardChanges`, ETag selection, `Worker:Transport=api` wiring, startup, `start.ps1 -WorkerOnly -Remote`, Workers screen label for remote workers (daemon, protocol, workflow match) | `LiveStreamTests`-style hub tests (fan-out, reset after listener loss, revoked stream closes, per-credential cap); a runner test with the stream down polls at 15 s; Playwright for the new Workers fields (axe, keyboard, phone, dark) |
| 6 | **FIRST PROOF: a second worker process on this PC through HTTP.** Scratch database (`scripts/test-db.ps1`), host API on loopback in dev mode (the edge layer is skipped only in the condition `DevUser` already uses: Development, loopback, no `Cf-Ray`), the owner worker on direct Postgres and the second worker in `api` mode with its own credential and **no connection string** | Stub run: a card goes Backlog to Done across both transports; the same card claimed by whichever worker polls first. Real run: the real Docker executor with a Haiku step on a scratch project through HTTP. Kill the API-mode worker mid-step: the other worker resumes (the exit row, over HTTP). Revoke the credential mid-step: the run stops at the next call and the card is taken over. A packet-level fault (a TCP proxy that drops or resets) during a step: the step finishes once, one attempt, no duplicate events |
| 7 | **Cross-host reaping and keys.** `docker_daemon_id` capture, `aiboard.daemon` label, the three reap rules, `{name}@{daemon}` resource keys for physical resources | Reaper table over a fake `docker ps` (each rule and each keep row, including a sibling process on the same daemon and an unknown worker label); a two-daemon test where possible, else a fake daemon id per worker and two real containers named for two ids |
| 8 | **Install and docs.** `docs/RemoteWorker.md` (what it is, the threat model in words, the Cloudflare dashboard steps, install, rotate, revoke, what to do about a lost laptop), README index row, `docs/Decisions.md` entry (draft), QUICKSTART pointer; a `worker-doctor` mode that checks credentials, edge, protocol, workflow hash, Docker, git remote and egress and prints what to fix | Doctor tests; a docs link check; the owner follows the page on this PC pretending to be the laptop (a second OS user or a second `~/.aiboard`) |
| 9 | **The laptop.** Needs the owner's machine. Install a self-contained worker publish, the owner files, the proxy, the deploy key; run the stub card and then a Qwen or stub-capability card; confirm Workers shows it with its daemon id; revoke and see it stop | Live checks recorded in `spikes/p4-5/results.md`; the laptop's stolen-laptop drill (revoke from the board host while it runs) |

Slices 0 to 7 run on this PC alone. Slices 8 and 9 need the laptop.

## Exit table

| Row | Proof |
|---|---|
| A worker in `api` mode runs a card to completion with no database connection string and no database reachability from its network | slice 6 (the process runs with the DB port unreachable) |
| Every store contract test passes against both transports | slices 2 to 4 |
| A write after takeover, after revoke, or with another credential's token is refused, and the run stops | slices 2, 3, 6 |
| A lost response or a dropped request never double-applies (claim, event, attempt, evidence, question, created card) | slices 2 to 4 fault handler; slice 6 TCP fault |
| The lease is judged on the database clock; the worker's self-fence uses only send time plus `remainingMs` and a round-trip margin | slice 2 tests with a skewed client clock and a delayed response |
| A worker credential cannot read another project, unclaimed card detail, owner files or keys; cannot decide, approve, answer, comment or edit owner sections; cannot claim outside its ceiling; cannot move a card off a transition | slices 1 and 3 tables |
| Revoking a credential stops the worker at the next call, frees its cards in one poll and closes its stream | slices 2, 5, 6 |
| The owner's browser login cannot call `/worker/*` and a worker token cannot call `/api/*` | slice 1 matrix |
| The worker secret is written once to a file and appears in no log, argument, event, section, run record or evidence | slice 1 script test; the existing secret tripwire and redactor tests extended with the new keys |
| A diff a remote worker reports that is not the commit's diff refuses the merge | slice 4 |
| A container left on one machine for a card now claimed on another is reaped; one held by a sibling on the same daemon is kept; an unknown-worker label is never touched | slice 7 |
| A second worker process on this PC completes a real Haiku step through HTTP and survives a kill-and-resume | slice 6 |
| The laptop runs a stub card and shows on the Workers screen; revoke stops it | slice 9 (live, owner's machine) |

## Risks

- **A compromised worker lies on cards it holds.** Section text, events, check results and the story children it creates are its own words. Mitigations: the ceiling, scoped claims, owner review at the same gates as today, labelled evidence, the merge-time diff check. Accepted: it can waste a card's time or write misleading prose into its own sections. That is also true of a prompt-injected local agent today.
- **The API becomes more exposed.** `/worker/*` is a new internet-facing surface behind two layers. Smaller than `/api` in what it grants but larger in volume. Rate limits, size caps, strict DTOs (unknown fields refused), per-credential budgets and a request log without bodies bound it. The surface and its checks get their own review pass before slice 6 ships.
- **Per-method mirroring is a lot of surface (about 60 methods).** The contract tests and the interface seams keep drift visible; any new store method must say which side it is on (a test fails otherwise).
- **Chatty steps over a slow link.** A step makes dozens of small calls. The Workers screen shows round-trip times; batching (events plus sections in one call) is a follow-up if measured slow.
- **Clock and suspend on a laptop.** A closed lid freezes the monotonic clock on some systems. P4-1a's wall-clock jump check applies; on a resumed machine the first renew returns `claim_lost` and the run stops (cheap and correct). The Workers screen shows "resumed".
- **Idle SSE through Cloudflare.** Proven for the UI at 25 s heartbeats; if a network path buffers, the 15 s poll fallback covers it.
- **BD1 hardening change.** The API gets a writable artifact directory. The container stays read-only elsewhere; the path is content-addressed and written only by hash-verified streams.
- **Workflow and prompt skew.** Protocol and workflow-hash gates catch most of it; prompt skew shows only as a build SHA mismatch. A stale laptop produces stale prompts, not a security issue.
- **Migration numbers.** The new migration follows P4-1a (V43), P4-3 (V44), P4-2 (V45), P4-4 (V46); renumber at merge (S4). It also extends the `worker` table that P4-1a creates, so it cannot merge before it.
- **Cloudflare plan limits.** Access service tokens, per-path applications and request size caps depend on the owner's plan; the 50 MB artifact cap fits the default 100 MB request limit.

## What the laptop answer changes (owner decision 4)

| Unknown | What it decides |
|---|---|
| OS | Install form (self-contained publish per runtime id), Docker flavour (Desktop vs engine), whether `pwsh` is already there (the scripts need PowerShell 7.4), secret-file permission checks (Windows ACLs vs mode bits), the sleep inhibitor, path normalisation for mounts |
| GPU | Whether agent containers can use it (`--gpus` on Linux with the NVIDIA toolkit, WSL2 on Windows) or Godot runs on the host through the P4-6 broker; the `gpu` capability and its `{name}@{daemon}` lease key |
| Same LAN or not | Nothing for this stage (it always goes through the tunnel); a LAN path is an optimisation, not planned |
| Always on or sleeps | Whether wake-ups and the lease margin matter; whether it is a pool member or opportunistic |
| Does the target repo have an `origin` | Whether the laptop can work on it at all |
| Host disk and RAM | Capability advertisement (`ram>=`), worktree location |

## What this does NOT do

- No GPU broker or Godot runs (P4-6); no tool or research roles, merges or Claude on the laptop.
- No Cloudflare configuration by us: the owner creates the Access application and service token (documented step by step).
- No move of the local worker to HTTP by default (A2), and no worker in a container or in Kubernetes.
- No end-to-end encryption beyond TLS to Cloudflare and to the origin through the tunnel; the API sees worker content in clear (it stores it).
- No sandboxing of the laptop itself: it is trusted to run agents in Docker like any worker host; the ceiling and scoping limit what it can ask the board for.
- No signed commits or attestation of what ran on the laptop beyond the merge-time diff check.
- No cross-host worktree cleanup, no shared artifact store between hosts, no multi-project credential, no multi-owner access (D19 still applies).
- No change to the owner's decision endpoints or to how the owner signs in.

## Review amendments (Fable security review 2026-12-12, "sound with changes", two blockers; binding, they override the text above where they differ)

**Blockers**

- **B1. Step and run stores are not fenced; ids are global.** `PgStepStore` `StartAttempt`, `RecordAttemptResult`, `RecordCheck`, `AddEvidence`, `Present` take bare ids and `PgRunStore` is keyed by `runId`. The section 1 table's "claim held" cannot be met by exposing them as they are.
  - Slice 4 adds **card-scoped variants** at `/worker/v1/cards/{card}/attempts/{id}/...`. Each is one transaction: `CardLock.LockAsync` (fence token, live lease, `claimed_column`, and `claimed_credential_id` equal to the caller), then a chain check attempt → step → card → project (every link must match the route and the credential's project), and the attempt must be the card's current `running|verifying` attempt.
  - Accepted, presented and failed attempts are **immutable**: commit, base, evidence and check cannot change. Run-store writes follow the same rule (run → card → claim held; a run id of another card or project is refused).
  - **Idempotency fix.** `StartAttempt`, `AddEvidence` and the run writes are not idempotent today, so the section 1 "state-conditional" claim is withdrawn for them: they carry `clientOpId`, stored unique per `(card_id, client_op_id)` (not globally), and a replay returns the first result.
  - A **fenced `RecordAttemptCommit` precedes every push** (already the order; now a stale or foreign worker is refused before it can push).
  - **Pre-existing gap, both transports.** CLOSED for the Pg path (docs/plans/P4-fence-step-run-stores.md): `PgStepStore` attempt writes and `PgRunStore` writes run under the claim fence with the locked-chain check. Slice 4 reuses `FencedScope` for the HTTP variants and runs the shared contract tests on both transports.
- **B2. Worker-supplied fields that carry owner or orchestrator authority.**
  - `Ask`: the endpoint **ignores `QuestionOption.MoveTo`** (it is orchestrator-authored only), computes `return_column` on the server from the asking state's column, and checks `attempt_id` against the claimed card's current attempt. Evidence file references are validated against the uploads ledger (M1).
  - **Auto-accept moves server-side** into the attempt `finish` call. For a remote credential the default is **never auto-accept** (the attempt is presented) unless a trusted host re-ran the check (H2). Owner decision 1.
  - **Event allowlist.** The server accepts only listed `kind`, `outcome`, `data` keys and `replace_key` values per gate type (a table in `WorkerEvents.cs`, tested). `merge_receipt`, `final`, `untrusted` and `created_kind` are **server-set only** and refused if sent.

**High**

- **H1. A second audience.** `CloudflareAccess:WorkerAudience` is validated per path group: `/worker/*` accepts only it, `/api/*` only `Audience`; never a shared list. Both keys (`WorkerAudience`, `WorkerServiceTokens`) join the `board.ps1` `board.env` allowlist and its validation. `/worker/*` is **404 when `WorkerAudience` is unset** (off by default). The Worker policy requires both identities explicitly (edge JWT with the worker audience and service token, plus the bearer). `/worker/{**rest}` maps to an authenticated 404, as `/api` does, so an unknown route is never anonymous.
- **H2. The trust anchor is `(base_sha, commit_sha)`.** A remote attempt stays `verifying`. A **trusted-host worker** (ceiling-free, local) fetches the attempt ref, **computes the diff itself** (stored as the server's evidence, one per attempt; the worker's own diff is kept only as labelled "reported by worker"), optionally re-runs the check (`StepLoop:VerifyRemoteChecks`), then presents. The owner reviews only trusted diffs. The merge-time check is **tree/commit equality** (the merged commit's tree equals the verified attempt's), not a hash of diff text. This replaces the slice 4 "lying diff" design (diff-hash comparison).
- **H3. One transition endpoint.** `POST /worker/v1/cards/{id}/transition {outcome, clientOpId, templateValues}`. The server resolves the target column and actions from **its own** workflow for the card's state, checks preconditions (a step-loop COMPLETE needs all live steps accepted), runs parent effects (`updateParentSum`, `completeParentIfReady`) itself, and replays by op id. **Removed from the worker API:** raw move, field, label, assign and unassign endpoints (the section 1 rows for them are replaced by this). A validator **warning** fires when a state claimable under any ceiling has a COMPLETE target that goes straight to a `system_merge` column.
- **H4. The reachable read set** is: parent, children, dependency rows and `#N` references that appear in **owner-authored text only** (brief and human comments), depth 1, excluding links this credential created. Run-store reads are for the claimed card only. Claims per credential are rate limited (about 20 per hour) with an owner-visible alert (Workers screen and event). The theft table says "can read every card in claimable columns by claiming it".
- **H5. Review independence and provenance.** The ceiling lists **state names**, not only gate types. A state that reviews or gates work is not claimable by the credential that produced that work (the claim check compares `written_by_credential` of the card's sections, events and attempts). Sections, events and created cards record `written_by_credential`; the UI shows "written by worker {label}". Whether remote text is fenced as untrusted for later readers is owner decision 2 (A15).

**Medium**

- **M1. Artifacts.** `/data/artifacts` stays `:ro` for the API. A second mount `/data/artifacts-incoming:rw` is added; the API writes hash-verified temp-then-rename files there. The **trusted worker promotes** a file into the main store during the H2 verify, so the API never writes where the owner's evidence is read from. An **upload ledger** (`credential`, `sha256`, `bytes`, `uploaded_at`) is written in the same step; evidence attach requires "uploaded by this credential". Orphans and temp files are cleaned by the API sweeper after 24 h. A uid note: the incoming directory must be writable by the container user (`APP_UID`) and readable by the worker. The earlier "no exec" claim is dropped; the mount is `noexec` where the platform supports it. CI asserts **exactly one writable mount** in the API container, at that destination.
- **M2. Quota and lease endpoints** accept only provider families and resource names inside the ceiling. The server stamps account labels and `@{machine}` suffixes; the worker cannot name them. Worker rows per credential are capped (5).
- **M3. Machine key for reaping and physical resources.** The Docker daemon id keys reaping and slot networks. `gpu` and `local-llm` key on a **machine id** (`~/.aiboard/machine-id`, created once, or config), because a daemon id can change on an engine reinstall while the GPU stays. This changes P4-4's text: its `slot-net@host` and any physical resource name become `{name}@{machine id}`, and its `resource` rows or migration need a `machine_id` column or a name convention. The first PR to merge among P4-4 and this stage fixes it; the other rebases.
- **M4. Slices.**
  - Slice 0 also **moves `PgRunStore` and `PgDependencyWaitStore` into `TaskBoard.Board`** (no worker-assembly dependency from the server group).
  - Slice 6: the API-mode worker gets **its own clone with a bare origin** (as the laptop will), not a shared checkout. The "no database reachability" claim becomes: a DI test that **no `NpgsqlDataSource` is registered in `api` mode**, plus one run with the Postgres port firewalled or the worker in a container with no route to it.
  - The dev edge skip is an **explicit `Worker:DevSkipEdge` flag**, honoured only in Development and refused otherwise (startup error). The slice 1 auth matrix **also runs under Production config** with the flag absent.
  - **Add slice 6b: the second worker through the PUBLIC hostname** (the real second Access app and a service token, SSE through Cloudflare, a 50 MB upload). This needs owner dashboard setup but no laptop.
- **M5. Branch protection** is a stated precondition (A17), an owner question, and `worker-doctor` warns loudly when the default branch of the configured repo lacks it.

**Low**

- A test pins that a client with **no `Origin` and no `Sec-Fetch-Site`** passes the CSRF middleware on `/worker/*` (the worker is not a browser) and that the browser rule still applies to `/api`.
- A claim **replay** (same `requestId`) returns the token only when `claim_request_id`, the credential **and a live lease** all match; otherwise it is a fresh claim attempt.
- `clientOpId` uniqueness is `(card_id, client_op_id)` everywhere.
- Add `scripts/worker-credential.ps1 rotate -Now` (no overlap). The docs say: suspected theft means **revoke**, not rotate.
- The workflow hash is a **safety check against skew, not a security control**; the doc says so.
- The ceiling's provider check uses the state's **full provider set** (main steps, gate, optional steps, every candidate and slot provider, evaluator), not the primary.
- The install doc **requires disk encryption or an OS keychain** for the laptop's secrets and the deploy key.

**Slice changes (summary)**

| Slice | Change |
|---|---|
| 0 | Also move `PgRunStore` and `PgDependencyWaitStore` to `TaskBoard.Board` |
| 1 | `WorkerAudience`, per-group audience, 404 when unset, board.env keys, `DevSkipEdge`, matrix under Production config, CSRF pin |
| 3 | Replace move/field/label/assign with `transition`; event allowlist; reachable read set; `written_by_credential`; state-name ceiling; claim rate limit |
| 4 | Card-scoped attempt and run endpoints in one locked transaction; immutability; `finish` with server-side accept rule; trusted-host verification and tree-equality merge check; uploads ledger and incoming mount; fix the local unfenced writes too |
| 6 | Own clone with a bare origin; DI test and firewalled run |
| 6b | New: through the public hostname |

**Exit rows added**

| Row | Proof |
|---|---|
| An attempt id of another card, another project, or a decided attempt is refused (reads and writes, both transports) | slice 4 chain table |
| A stale local or remote worker cannot write step or run rows after losing its claim | slice 4 contract tests |
| `MoveTo`, `merge_receipt`, `final`, `untrusted` and `created_kind` sent by a worker are refused or ignored | slice 3 and 4 tables |
| A remote attempt is never auto-accepted; the owner sees only a diff the trusted host computed; a commit whose tree differs from the verified one is not merged | slice 4 |
| `/worker/*` is 404 with `WorkerAudience` unset; a `/api` audience token cannot call `/worker/*` and the reverse | slice 1 matrix, Production config |
| The API container has exactly one writable mount (`artifacts-incoming`) | CI board-image job |
| A credential cannot claim a review or gate state for work it produced | slice 3 |
| The second worker completes a card through the public hostname, including SSE and a 50 MB upload | slice 6b |

**Risks added**

- The local worker's unfenced step writes (stale local worker) are closed for the Pg path (docs/plans/P4-fence-step-run-stores.md); slice 4 adds the HTTP transport.
- A trusted-host verify step adds latency to every remote attempt and needs a trusted worker to be running; a card waits in `verifying` otherwise (shown on the card).
- Per-credential claim limits can slow a legitimate laptop that drains a long queue; the limit is configurable.

**Owner decisions to answer (assumed above as A14 to A19)**

1. Remote auto-accept: never (assumed), or only after a trusted re-run of the check.
2. Remote text: unfenced for trusted readers (assumed), or fenced like `untrusted`.
3. May the laptop run review or gate states (assumed: not for its own work).
4. Branch protection on the target repos' default branch as a precondition (assumed yes).
5. The BD1 change (a separate writable `artifacts-incoming` mount) as a Decisions entry.
6. Slice 6's Claude ceiling: test-only (assumed), or also allowed on the laptop.

## Questions only the owner can answer

1. The laptop: machine, OS, GPU, always on or not (table above).
2. Do the target repos (whitehole, weatherdelta) have an `origin` the laptop can fetch and push, and is a deploy key acceptable?
3. Is the Cloudflare plan one where a second Access application with a service token is available?
4. OK that the laptop cannot merge, research or run Claude, and that merges stay on this PC?
5. A9 lifetimes (90 days, 24 h overlap) and A13 (merge guard plus recommended branch protection) acceptable?

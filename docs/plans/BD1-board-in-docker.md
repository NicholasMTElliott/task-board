# Stage BD1: board server in Docker, published through a Cloudflare Tunnel

Source: owner ask (2026-12-09): "everything should be in docker, and have nothing running on the host, certainly for the board server components", and a tunnel so only the owner can reach the board from a phone. Exceptions are allowed later for specific agents on specific projects. Fable review (2026-12-09) folded in; see [Review amendments](#review-amendments).

## Bottom line

- The API (with the built React UI and both workflow files) becomes an image, `aiboard-api:local`, built from the repo.
  - It runs as a compose service `api` next to Postgres, in Production mode only.
  - It runs as a non-root user on a read-only root filesystem, with no published port.
- A `cloudflared` container on a private `edge` network reaches the API as `http://api:8080`. It is not on Postgres's network.
- Cloudflare Access (owner's email only) is the front door. The API still validates the Access JWT and its own `AllowedEmails`.
- The board services live in a separate file, `docker-compose.board.yml`. The base `docker-compose.yml` keeps working unchanged for dev and CI; it only gains a fixed project `name:`.
- Settings and secrets live in `%USERPROFILE%\.aiboard\` and never in the repo:
  - `board.env`: four Access keys, including the owner's email.
  - `cloudflare-tunnel.token`: only the tunnel token. It is a compose secret file.
- `scripts/board.ps1 up|down|status` is the one command. It validates the files without printing secrets, migrates safely, starts the stack, and proves the tunnel connected.
- **Out of scope:** the worker in Docker (needs the Docker socket or a broker, plus workspace and git credential mounts). That belongs with Phase 3 and Phase 4 (D20). Until then the worker runs on the host; `start.ps1 -WorkerOnly` starts it without a host API.
- Development and tests are unchanged: `start.ps1`, dev-login, Playwright and CI keep the host API on `127.0.0.1`.

## Facts this plan relies on

- **API config** (`lambda/src/TaskBoard.Api/appsettings.json`): `Urls=http://127.0.0.1:5080`, `AllowedHosts=localhost;127.0.0.1`.
  - `/healthz` is anonymous and doesn't touch the DB (`Program.cs:89`).
  - Static UI comes from `wwwroot` (`Program.cs:85`). In Production, `/dev-login` is not mapped (`Program.cs:91`), so the SPA fallback (`Program.cs:110`) answers it with 200.
  - Startup throws outside dev-login mode without `CloudflareAccess:TeamDomain` + `Audience` + `AllowedEmails`, and always without a readable workflow file. An absolute `WorkflowConfigPath` is accepted (`WorkflowColumns.cs:98`).
- **Dev user** needs Development + loopback + no `Cf-Ray` + the cookie (`AccessAuthenticationHandler.cs:105-115`).
- **Behind the tunnel:**
  - Origin check uses `Sec-Fetch-Site`, or `PublicOrigin` (`Program.cs:70-74`).
  - Live push: 25 s heartbeat (`LiveHub.cs:13`); `no-transform` and `X-Accel-Buffering` are set (`LiveApi.cs:61-63`).
  - The API has no forwarded-header, HTTPS-redirect or cookie dependency in Production.
- **Artifacts:** the API only reads (`BoardApi.Steps.cs:113-115`; `PutAsync` has no caller in `TaskBoard.Api`). It writes nothing else to disk.
  - `FileArtifactStore.ResolveRoot(Artifacts:Root)` defaults to `%LOCALAPPDATA%/aiboard/artifacts` (Linux `~/.local/share/aiboard/artifacts`). The host worker writes there.
- **Build:**
  - There is no `Directory.Build.*`, `nuget.config`, `global.json` or NuGet lock file; the Api references only Board.
  - `web/tsconfig.json` covers only `src` and `vite.config.ts`.
  - The UI builds to `../lambda/src/TaskBoard.Api/wwwroot` (`web/vite.config.ts:12`).
- **Compose:**
  - The base file has no `name:`; the volume `pgdata` becomes `<folder>_pgdata`. The owner's data lives under project `task-board`.
  - Postgres had no `restart:` policy.
  - `${X:?}` in any service, profiled or not, breaks every compose command when `X` is unset (reproduced, Compose v5.8.1).
- **`cloudflared 2026.12.0`:**
  - Supports `--token-file` / `TUNNEL_TOKEN_FILE`.
  - Keeps the original `Host` header by default.
  - With a bad token under a restart policy it restart-loops and can briefly show "running".
- **Migrations:** those that convert or backfill data assume no worker or API is running (memory-bank techContext → Migration Tooling).

## Design

### 1. Image `docker/board-api/Dockerfile` (build context = repo root)

- **Stage `web`:** `node:22-bookworm-slim`.
  - Copy `web/package.json` and `web/package-lock.json`, then run `npm ci`.
  - Copy `web/` and run `npm run build`, which writes `/src/lambda/src/TaskBoard.Api/wwwroot`.
- **Stage `build`:** `mcr.microsoft.com/dotnet/sdk:10.0`.
  - Copy the two `.csproj` files, restore, then copy `lambda/src/TaskBoard.Api` and `lambda/src/TaskBoard.Board`.
  - Copy `wwwroot` from stage `web`, then `dotnet publish -c Release -o /app`.
- **Final:** `mcr.microsoft.com/dotnet/aspnet:10.0`.
  - `WORKDIR /app`. Copy `workflow.steps.json` and `workflow.classic.json` to `/config/` (not secret; the image pins them, so the live board doesn't follow whatever branch is checked out).
  - `USER $APP_UID`, `EXPOSE 8080`.
  - Env: `ASPNETCORE_ENVIRONMENT=Production`, `Urls=http://0.0.0.0:8080`, `WorkflowConfigPath=/config/workflow.steps.json`, `DOTNET_CLI_TELEMETRY_OPTOUT=1`.
  - No secrets in the image.
- **Healthcheck:** exec form `["CMD","bash","-c","exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /healthz HTTP/1.0\r\nHost: localhost\r\n\r\n' >&3 && head -1 <&3 | grep -q ' 200 '"]`. The implementer confirms bash ships in the base image. If it doesn't, use a dotnet-free fallback of their choosing, with no extra packages.
- **`.dockerignore`** at the repo root:
  - `**/bin`, `**/obj`, `**/node_modules`, `lambda/src/TaskBoard.Api/wwwroot`, `lambda/tests`, `lambda/src/TaskBoard.Worker`;
  - `.git`, `web/test-results`, `web/playwright-report`, `web/e2e`;
  - `.local-board`, `.aiboard`, `**/*.env`, `**/.env*`, `!**/*.env.example`, `**/*.token`;
  - `spikes`, `docs`, `db`, `grafana`, `prompts`, `memory-bank`.

### 2. Compose

**Base `docker-compose.yml`:** add a top-level `name: task-board`, so every checkout and worktree uses the same project and volume (`task-board_pgdata`). Also add `restart: unless-stopped` on `postgres`, so the database comes back after a reboot along with the API and tunnel. It lives in the base file because if only the overlay had it, alternating `start.ps1` and `board.ps1` would recreate the container each time.

**New `docker-compose.board.yml`** (an overlay, always used together with the base file; no profiles):

```yaml
services:
  api:
    build: { context: ., dockerfile: docker/board-api/Dockerfile }
    image: aiboard-api:local
    container_name: aiboard-api
    restart: unless-stopped
    depends_on:
      postgres: { condition: service_healthy }
    env_file: ["${AIBOARD_HOME:?run scripts/board.ps1}/board.env"]
    environment:            # wins over env_file for the same exact name; board.ps1 rejects any other key
      ASPNETCORE_ENVIRONMENT: Production
      DOTNET_ENVIRONMENT: Production
      Urls: http://0.0.0.0:8080
      AllowedHosts: ${AIBOARD_ALLOWED_HOSTS:?run scripts/board.ps1}
      Database__ConnectionString: Host=postgres;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard
      Artifacts__Root: /data/artifacts
    volumes:
      - ${AIBOARD_ARTIFACTS:?run scripts/board.ps1}:/data/artifacts:ro
    read_only: true
    tmpfs: [/tmp]
    cap_drop: [ALL]
    security_opt: [no-new-privileges:true]
    pids_limit: 256
    mem_limit: 1g
    networks: [default, edge]
  cloudflared:
    image: cloudflare/cloudflared:2026.12.0@sha256:<digest>   # implementer pins the digest
    container_name: aiboard-cloudflared
    restart: unless-stopped
    command: tunnel --no-autoupdate run
    environment: { TUNNEL_TOKEN_FILE: /run/secrets/tunnel_token }
    secrets: [tunnel_token]
    depends_on: { api: { condition: service_healthy } }
    read_only: true
    cap_drop: [ALL]
    security_opt: [no-new-privileges:true]
    pids_limit: 128
    mem_limit: 256m
    networks: [edge]
networks:
  edge: {}
secrets:
  tunnel_token: { file: "${AIBOARD_HOME:?run scripts/board.ps1}/cloudflare-tunnel.token" }
```

- **Reachability:** `api` is reachable from `default` (Postgres, Grafana, migrate) and `edge` (`cloudflared`). `cloudflared` reaches only `edge`, and it needs outbound internet. `api` needs outbound HTTPS for the Access signing keys.
- **Migrations are not a dependency of `api`.** `board.ps1` runs them explicitly, in order (§4), so an `up` never migrates under a live API.

### 3. `%USERPROFILE%\.aiboard\board.env` (template `docker/board-api/board.env.example`, committed with placeholders)

```
CloudflareAccess__TeamDomain=<team>.cloudflareaccess.com
CloudflareAccess__Audience=<AUD tag>
CloudflareAccess__AllowedEmails__0=<owner email>
CloudflareAccess__PublicOrigin=https://board.example.com
```

`AllowedHosts` is derived by `board.ps1` from `PublicOrigin`: `localhost;<host>`. The `localhost` entry is what the healthcheck's Host header needs.

### 4. `scripts/board.ps1` (`#Requires -Version 7.4`)

Every compose call uses `docker compose -p task-board -f docker-compose.yml -f docker-compose.board.yml`. `config` is only ever run with `--quiet`, because without it compose prints `board.env` values. Never run `cloudflared` with `--loglevel debug`.

**`up` (the default action):**
1. Paths:
   - `AIBOARD_HOME` = `$HOME/.aiboard`.
   - `AIBOARD_ARTIFACTS` = `$env:Artifacts__Root` if it is set and absolute, else the `FileArtifactStore` default. Create the folder if it's missing, and print the mounted path.
2. Check `board.env`:
   - It exists.
   - Its keys are exactly the four in §3, compared case-insensitively. Any other key is refused, naming the key only.
   - `PublicOrigin` is an `https://` URL with no path.
   - Never echo values other than `PublicOrigin`.
3. Check `cloudflare-tunnel.token`:
   - It exists and is a file, not a directory (Docker creates a directory at a missing bind source).
   - Size is 20–4096 bytes.
   - The first bytes contain no BOM and no NUL (a UTF-16 file from Windows PowerShell 5.1 `>`).
   - Read nothing else from it, and never print it. Each failure names the file and the rule, and points to the docs.
4. Refuse if container `aiboard-postgres` exists with a `com.docker.compose.project` label other than `task-board`.
5. If a host `aiboard` worker process is running, refuse unless `-Force` (migrations assume no worker).
6. `docker compose … stop api`, then `docker compose … run --rm migrate`, then `up -d --build --wait api` (120 s).
7. `up -d cloudflared`. Then wait up to 60 s for a `Registered tunnel connection` line in `docker logs aiboard-cloudflared` since this start. Without one: print "Tunnel not connected" plus the last 5 log lines (they hold no token) and exit 1.
8. Print `Board: <PublicOrigin>`.

**`down`:** `stop api cloudflared`. Postgres keeps running.

**`status`:**
- State, health and restart count of the three containers.
- The mounted artifacts path.
- The last `Registered tunnel connection` line, or "not connected".

### 5. `start.ps1 -WorkerOnly`

- Skips the UI build, the API build and start, and the login link. It still checks prerequisites, starts Postgres, builds the worker and runs init.
- If `aiboard-api` is running, it skips `migrate` and prints that the board migrates via `board.ps1 up`.
- It requires `-Workspace` and rejects `-Smoke`.
- Help text: pair it with `scripts/board.ps1`, so no board server runs on the host.

### 6. Docs

- `docs/WebBoard.md` → "Publish it (Cloudflare)": rewritten for the Docker path. Cover:
  - the dashboard steps: tunnel → public hostname `http://api:8080` → Access self-hosted app with an email-only Allow policy → AUD + team domain;
  - how to write the token file: `[IO.File]::WriteAllText(path, token)` (works in Windows PowerShell 5.1 and 7; `utf8NoBOM` is 7-only);
  - `board.ps1 up`;
  - verifying from the phone;
  - "run the board from one checkout";
  - Docker Desktop set to start at login;
  - Production is forced by compose.
- `QUICKSTART.md`: a short "Run the board in Docker (always on, reachable from your phone)" section pointing at WebBoard.md.
- README index: extend the `docs/plans/` row.
- Decisions: D20. Roadmap §7: the worker-in-Docker open item.
- memory-bank `techContext.md` (Local Execution, compose) and `systemPatterns.md` (Web API deployment), via update-memory-bank.

## Slices (one PR)

| # | Slice | Proof |
|---|---|---|
| 1 | Dockerfile + `.dockerignore` | `docker build` succeeds. Run with dummy Access env: `/healthz` = 200; `/` serves `index.html`; `/api/me` = 401 with no JWT and 401 with a forged `aiboard_dev` cookie; `/dev-login?key=x` sets no `aiboard_dev` cookie and returns no 302; `id -u` ≠ 0; the log has no "Dev login enabled" line. |
| 2 | `name:` + `docker-compose.board.yml` | With no `AIBOARD_*` set: `docker compose up -d postgres` and `run --rm migrate` still work. `config --quiet` passes for base + overlay with the variables set. `docker port aiboard-api` is empty. `docker inspect` shows `cloudflared` only on `edge`. |
| 3 | `scripts/board.ps1` | With a dummy `board.env` and a throwaway token file (trailing newline; written from Windows): `api` becomes healthy; `cloudflared` rejects the dummy token; `up` exits 1 with "Tunnel not connected". Tests for an unknown key, a lower-case `aspnetcore_environment` key, a BOM or UTF-16 token, a token directory, a missing file, and a foreign-project `aiboard-postgres` each give a clear refusal. No token bytes appear in any output. The uid 65532 read of the bind-mounted secret is proved by `cloudflared` reaching the auth step. |
| 4 | `start.ps1 -WorkerOnly` | The worker starts with no `aiboard-api` host process. `-Smoke` still passes unchanged. |
| 5 | CI job `board-image` | Builds the image and runs base + overlay with a dummy `board.env`, `api` only (no tunnel). Asserts the slice 1 checks plus no published ports. |
| 6 | Docs, D20, Roadmap §7, memory bank | — |

**Manual proof (owner, after the dashboard steps):**
1. `pwsh scripts/board.ps1 up` prints the URL and shows the tunnel connected.
2. On the phone, open `https://board.acelyxapps.com`: Cloudflare sign-in, then the board loads.
3. A card moved on another device shows within about 2 s (live push through the tunnel).
4. A different email is refused by Access.
5. Restart Docker Desktop: the board comes back by itself.
6. Let the Access session expire, then reload: you get Cloudflare's sign-in, with drafts kept.

## Risks

- **Agents can reach the API container.** Agent containers default to `NetworkMode=host`, and on Docker Desktop the host network can route to bridge IPs. Auth still applies (Access JWT, allowlist). The Phase 3 removal of host networking closes it.
- **Outbound internet from the API container** (for the JWKS). It runs our own code, not an agent; accepted.
- **The image UI can go stale** after a pull without `up`. `board.ps1 up` always passes `--build`, and the layer cache keeps it fast.
- **Two APIs at once** (Docker + host dev): both LISTEN; there is no port clash. Dev migrations via `start.ps1` while the Docker API runs are the same risk as today, now warned about in `-WorkerOnly`.
- **Artifact path mismatch:** a worker whose `Artifacts:Root` is set only in `.aiboard/appsettings.json` would give evidence 404s. `board.ps1` prints the mounted path, and the docs say to set `Artifacts__Root` for both.

## Decision to record

- **D20:** Board server components (Postgres, migrations, API + UI, tunnel) run only in Docker; nothing of the board server runs on the host. The worker moves into Docker with Phase 3/4 (no Docker socket; broker). Agents for specific projects may get host exceptions, each as its own decision. Development and tests keep the host API on loopback with dev-login. (D18/D19 are in PR #126.)

## Review amendments

Fable review, 2026-12-09 ("sound design, fix H1–H4 and M1 first"):

- **H1** `:?` guards break plain compose → the separate overlay file (§2).
- **H2** Postgres restart → in the base file (an overlay-only policy made alternating base and overlay `up` recreate the container); manual proof 5.
- **H3** project name → `name: task-board`, `-p`, foreign-label refusal; workflows baked into the image.
- **H4** migrate on every `up` → explicit stop → migrate → up; worker check; `-WorkerOnly` skips migrate.
- **M1** `/dev-login` proof → the cookie, 302 and forged-cookie checks.
- **M2** env name case → only the four keys, case-insensitive; `DOTNET_ENVIRONMENT` forced; no "Dev login enabled" log line.
- **M3** `config` prints values → `--quiet` only; no debug log level.
- **M4** tunnel proof → the "Registered tunnel connection" wait; restart count in `status`.
- **M5** healthcheck → exec-form bash probe; `AllowedHosts` derived.
- **M6** token encoding → BOM, NUL, size and file-type checks; the PowerShell 7 write command.
- **Low:**
  - L1 and L2 are now facts.
  - L3: `.dockerignore` list.
  - L5: manual proof 6.
  - L6: limits and digest pin.
  - L7: artifact path printed.
  - L9: note on D18/D19.
  - L10: memory bank.
  - L11: dropped `-Workflow` and `logs`.

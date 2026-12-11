# P3-1c: a real database password

Third PR of Phase 3 stage 1. D21 accepted "the default DB password" until this stage. Today every checkout, container and test uses `aiboard`/`aiboard`, written in git in about 20 places. Anything that can reach Postgres can sign in with it. That includes any process on the host, and any container on a network that reaches the host's published port.

## Outcome

- **One owner secret.** The password lives in one file: `%USERPROFILE%\.aiboard\db-password`, overridden by `AIBOARD_DB_PASSWORD_FILE`.
  - It holds one line: 32 random bytes, base64url, so `^[A-Za-z0-9_-]{43}$`.
  - It is never printed, logged, or passed as a process argument.
  - Nothing in git holds a usable password.
- **`scripts/db-password.ps1 ensure|rotate|status`** keeps the database and the file in step.
  - `ensure` (idempotent): if the file is missing, generate it. If the password in the file doesn't sign in over TCP, set it with `ALTER ROLE aiboard PASSWORD …` through `docker exec -i aiboard-postgres psql`, over the container's local socket. The SQL goes in on stdin, never as an argument.
  - `rotate`: generate a new value. Write it to a temp file, `ALTER ROLE`, then move the temp file into place. Print the restart steps for the board and the worker. Restart nothing.
  - `status`: whether the file exists and whether it signs in. Never the value.
  - The script refuses a container named `aiboard-postgres` that belongs to another compose project, as `board.ps1` does.
- **Callers:** `start.ps1` and `board.ps1 up` run `ensure` right after Postgres is healthy and before `migrate`. CI runs it too, so CI exercises the real path.
- **Every consumer reads the file. No connection string in git carries a password.**

| Consumer | How it gets the password |
|---|---|
| Worker and API on the host, tests (.NET) | New `DatabaseConnection.Resolve(IConfiguration)` in `TaskBoard.Board`. Order: a `Password` already in `Database:ConnectionString` (explicit wins; CI and overrides) → `Database:PasswordFile` → the default owner file if it exists → none (Npgsql's own `PGPASSWORD` / passfile rules then apply). All `NpgsqlDataSource.Create` / `NpgsqlConnection` sites and `InitRunner`, `PrerequisiteValidator`, `LiveHub`, and the test helpers go through it. |
| API container (BD1) | Connection string without a password, plus `Database__PasswordFile=/run/secrets/db_password` (compose secret). |
| `migrate` (Flyway) | Compose secret. Entrypoint `sh -c 'FLYWAY_PASSWORD="$(cat /run/secrets/db_password)" exec flyway …'`. No `-password` argument. |
| Grafana | Compose secret. The datasource uses `password: $__file{/run/secrets/db_password}`. |
| Postgres container | Keeps `POSTGRES_PASSWORD: aiboard`, which only seeds a brand-new volume. `ensure` replaces it at once. A comment says so. |
| Playwright e2e (`web/e2e/fixtures.ts`) | `TASKBOARD_TEST_PG_CONNECTION` if set, else a URL built with the password from the owner file. |

- **Compose secret source:** `${AIBOARD_DB_PASSWORD_FILE:-./.local-db/password}`. The repo-relative fallback (gitignored) keeps a bare `docker compose up -d postgres` parseable. The scripts set the variable to the owner file. Check in slice 0 whether compose only needs the file to exist when a service that uses it starts.
- **When the password is missing, the error says what to run.**
  - A .NET auth failure (`28P01`, `28000`) with no password resolved becomes: "No database password. Run `pwsh scripts/db-password.ps1 ensure`."
  - With a password resolved but wrong, the message says the file and the database disagree, and to run `ensure`. Neither message includes the value.
- **Agents never get it.**
  - The worker passes no environment to `docker run`.
  - The `AdditionalMounts` guard already refuses `.aiboard`.
  - The password registers with `SecretRedactor` when it is read, so the tripwire catches it in agent output and commits.
- Grafana's `admin`/`admin` login is out of scope. It is noted in Roadmap §7 as a follow-up.

## Facts (verified on `b20ee5f`)

- **Default password in source:**
  - `docker-compose.yml:10` (`POSTGRES_PASSWORD`), `:33` (Flyway `-password=aiboard`);
  - `docker-compose.board.yml:23`;
  - `grafana/provisioning/datasources/aiboard.yaml:16`;
  - `lambda/src/TaskBoard.Api/appsettings.json:5`, `lambda/src/TaskBoard.Worker/appsettings.json:12`, `.env.example:11`.
- **Default password in tests:**
  - the .NET helpers: `ApiTests.cs:48`, `DbBoardClientTests.cs:37`, `PgCardEventsTests.cs:34`, `PgCardSectionsTests.cs:37`, `TestDb.cs:10`, `CardClaimGuardTests.cs:41`, `OwnerDecisionTests.cs:38`, `PgBoardChangesTests.cs:33`, `StepLoopRunnerTests.cs:47`, `TypedCardDataProofTests.cs:119`;
  - Playwright: `web/e2e/fixtures.ts:15`.
- **Default password in docs:** `Readme.md:366`, `Agent.md:132`, `docs/WebBoard.md:158`. The `docs/plans/BD1-*` copy is history; leave it. `dist/` and `lambda/src/TaskBoard.Worker/publish/` are untracked build output.
- **Connection sites:**
  - API: `Program.cs:27-29`, `Live/LiveHub.cs:107,166`.
  - Worker: `Program.cs:387-416` (pooled and listener sources), `Processing/InitRunner.cs:95-111`, `Models/PrerequisiteValidator.cs:119`, `CliDefinitions.cs:34` (`--db-connection`).
- **Postgres auth:** the official image's `pg_hba` uses `scram-sha-256` for TCP and `trust` on the local socket. So `docker exec … psql -U aiboard` works without a password, and every TCP client needs one.
- **One database for everything:** one compose project and one `pgdata` for every checkout. The owner's local test runs use the same Postgres as the live board, so after `ensure`, local tests need the file. This is why the resolver's default-file step matters.

## Slices

| # | Slice | Proof |
|---|---|---|
| 0 | Spike, in a throwaway compose project with its own volume. Never touch `aiboard-postgres`. Check: does compose need the secret file only for services that use it? `$__file{}` in Grafana provisioning. The Flyway entrypoint with `FLYWAY_PASSWORD`. `ALTER ROLE` over the socket with SQL on stdin. | Notes in `spikes/p3-1c/results.md`. |
| 1 | `DatabaseConnection.Resolve` + `SecretRedactor` registration + the error mapping. Route every connection site and test helper through it. Remove the passwords from both `appsettings.json`. | Unit tests: precedence, missing file, bad file (BOM, empty, wrong format → clear error naming the path), explicit wins, value never in exception text. All DB tests green. |
| 2 | `scripts/db-password.ps1`. Compose changes (secret, Flyway entrypoint, Grafana, API overlay). `start.ps1`, `board.ps1`, CI. `.env.example`. | CI green on all jobs. The `board-image` job asserts the API container has no `Password=` in its env (`docker inspect`). Script test matrix in CI: fresh volume → `ensure` → a TCP sign-in with the default password fails and with the file succeeds; `rotate` → the old value fails and the new one works; `status` output does not contain the value. |
| 3 | Playwright fixtures and config. | `web-e2e` green. |
| 4 | Docs: Readme, QUICKSTART, Agent.md, WebBoard.md ("Database password" section: what, where, rotate, recover), DockerSandbox.md (agents never see it). Roadmap §7: close the item, add Grafana admin. Decisions: D22. Memory bank. | Review. `rg -n "Password=aiboard\|password: aiboard\|-password=aiboard\|aiboard:aiboard@" -g '!docs/plans/BD1-*'` returns only the Postgres seed line and the CI fixture that seeds a fresh volume, if any. |

## Rollout on the owner's machine (after merge, with the owner's OK)

1. Stop the host worker if one is running.
2. `pwsh scripts/db-password.ps1 ensure` creates the file and changes the live password. From that moment, the running API container fails new connections until step 3.
3. `pwsh scripts/board.ps1 up` rebuilds and recreates `aiboard-api` with the secret.
4. Check `board.acelyxapps.com`, then start the worker again.

Steps 2 and 3 touch the live board. I run them only when the owner says so. Recovery: `docker exec -i aiboard-postgres psql -U aiboard` over the socket always works, so a lost file can't lock the owner out. `ensure` with a new file resets the password.

## Risks

- **Live board outage between `ensure` and `board.ps1 up`.** About a minute; the rollout runs them back to back.
- **A hand-run `docker compose run --rm migrate` without the scripts** reads `./.local-db/password` and fails if it's missing. The error names the file; the docs say to use the scripts.
- **Anyone with Docker access can still reset the password over the socket.** Docker access is already root-equivalent; accepted.
- **The password is in the API container's file system at `/run/secrets`.** An API compromise already means DB access. Accepted.
- **Tests on the owner's machine share the live database.** Unchanged by this stage. Noted in Roadmap §7.

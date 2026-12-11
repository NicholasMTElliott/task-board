# P3-1c: a real database password

Third PR of Phase 3 stage 1. D21 accepted "the default DB password" until this stage. Today every checkout, container and test uses `aiboard`/`aiboard`, written in git in about 20 places. Anything that can reach Postgres can sign in with it. That includes any process on the host, and any container on a network that reaches the host's published port.

## Outcome

### The secret

- The password lives in one file: `%USERPROFILE%\.aiboard\db-password`, overridden by `AIBOARD_DB_PASSWORD_FILE`.
  - It holds 32 random bytes, base64url, matching `^[A-Za-z0-9_-]{43}$`.
  - It is written with `[IO.File]::WriteAllText`: no BOM, CR or newline.
  - On Linux the mode is 0644 inside a 0700 directory of its own, because compose file secrets are plain bind mounts and the containers run as other uids.
- It is never printed, logged, or passed as a process argument. Nothing in git holds a usable password.

### `scripts/db-password.ps1 ensure|rotate|status`

The script keeps the database and the file in step.

**Signing in (the only test the script trusts).** Inside the container, `pg_hba` trusts the local socket, `127.0.0.1` and `::1` (verified on the live database; only `host all all all scram-sha-256` needs a password). So a sign-in test must use the container's own non-loopback address:

```
docker exec -e PGPASSWORD aiboard-postgres sh -c 'psql -X -h "$(hostname -i)" -U aiboard -d aiboard -c "select 1"'
```

`-e PGPASSWORD` names the variable only; the value comes from the script's own environment and never appears as an argument.

**`ensure`** (idempotent):

| Database state | File | Action |
|---|---|---|
| Signs in with the file's password | present | Nothing. |
| The default `aiboard` still signs in (a brand-new or never-migrated volume) | present | Set the password from the file. |
| The default `aiboard` still signs in | missing | Create the file, then set the password from it. |
| Neither signs in | missing, or present but wrong | Exit 1: "The database password doesn't match `<path>`. If you lost the file, run `ensure -Reset`." |

**`ensure -Reset`, `rotate`:**
- Both refuse while `aiboard-api`, `aiboard-grafana` or a host `aiboard` worker runs. With `-Restart`, the script restarts the running containers itself after the change. It never restarts a host worker: that has to be stopped first.
- `rotate`: generate a new value, write it to a temp file, `ALTER ROLE`, then move the temp file into place.

**`status`:** whether the file exists and whether it signs in, never the value.

**Changing the password:**
- `docker exec -i aiboard-postgres psql -X -q -v ON_ERROR_STOP=1 -U aiboard -d aiboard` over the socket, with all psql output discarded.
- The SQL goes in on stdin: `SET log_min_error_statement = panic; SET log_statement = none; ALTER ROLE aiboard PASSWORD '…';`.
- Stdin is not a TTY, so there is no psql history. `pg_stat_statements` is not loaded.

**Guards:**
- Refuses an `aiboard-postgres` container that belongs to another compose project, as `board.ps1` does.
- Refuses a secret path that is a directory. Docker creates a folder at a missing bind source, so the same check as `board.ps1:120` applies.
- `.local-db/` is gitignored.

### Callers

- **`board.ps1 up`:** order build → stop api → postgres → **`ensure`** → migrate → up. That is the first slot after the API stops, so the API never runs against a changed password.
- **`start.ps1`:** postgres → `ensure` → migrate.
- **CI:** every job that starts Postgres (`ci.yml:29-30`, `:58-59`, `board-image` `:134-135`) runs postgres → `ensure` → migrate, and writes `AIBOARD_DB_PASSWORD_FILE` to `$GITHUB_ENV`.
  - `board-image` brings up Postgres, then runs `ensure` and migrate, then the API.
  - `TASKBOARD_TEST_PG_CONNECTION` is unset in CI, so there is no conflict.

### Consumers

No connection string in git carries a password.

| Consumer | How it gets the password |
|---|---|
| Worker and API on the host, .NET tests | New `DatabaseConnection.Resolve(IConfiguration, string? defaultPathOverride = null, Action<string>? onSecret = null) → (ConnectionString, Source)`, in `TaskBoard.Board`. **Source order:** a `Password` in `Database:ConnectionString` (`connection-string`) → `Database:PasswordFile` (`password-file`) → `AIBOARD_DB_PASSWORD_FILE` → the default owner file (`owner-file`) → `none`, where Npgsql's own `PGPASSWORD` and passfile rules apply. Every connection site goes through it (see Facts). **File checks:** a bad file (BOM, empty, CR/LF, wrong pattern, a directory) → a clear error naming the path, never the value. **`onSecret`:** only Worker `Program.cs` passes `SecretRedactor.Register` (`internal` in Worker; Api must not reference Worker). Once it registers, the tripwire is active for every run; its cost is the existing per-run scan. |
| Test helpers | One shared `TestDatabase.ConnectionString` per test project, which `TestDb.cs` and the other helpers call. It uses `TASKBOARD_TEST_PG_CONNECTION` if set, else `Resolve` with the real default path (the owner's DB is the only local DB). It registers no secret. `TestAssemblyInit.cs` keeps the Claude token path pointed away from `%USERPROFILE%\.aiboard`; the DB password is the one owner file tests may read, and this is stated there. |
| API container (BD1) | A connection string with no password, plus `Database__PasswordFile=/run/secrets/db_password` (compose secret). |
| `migrate` (Flyway) | Compose secret. `entrypoint: ["sh","-c","FLYWAY_PASSWORD=\"$(cat /run/secrets/db_password)\" exec flyway \"$@\"","--"]` keeps the `command:` list as arguments. No `-password`. |
| Grafana | Compose secret. Datasource `password: $__file{/run/secrets/db_password}` (checked in the spike). |
| Postgres container | Keeps `POSTGRES_PASSWORD: aiboard`, which only seeds a brand-new volume. `ensure` replaces it, and a comment says so. |
| Playwright e2e | `web/e2e/fixtures.ts` uses `TASKBOARD_TEST_PG_CONNECTION` if set, else `AIBOARD_DB_PASSWORD_FILE`, else the default path. The API it starts (`playwright.config.ts:45-57`) resolves the password itself through `Resolve`. |

### Compose secret source

The source is `${AIBOARD_DB_PASSWORD_FILE:-./.local-db/password}`. The repo-relative fallback keeps a bare `docker compose up -d postgres` parseable. Relative paths resolve from the first `-f` directory, and `board.ps1:159` passes `--project-directory`.

### Errors

Mapping happens only at the startup probes: `PrerequisiteValidator.cs:119`, `InitRunner.cs:111`, and an API startup probe. The individual query sites are not mapped.

| Condition | Message |
|---|---|
| Npgsql's client-side "No password has been provided" | "No database password. Run `pwsh scripts/db-password.ps1 ensure`." |
| `28P01` / `28000`, source `connection-string` | "Remove `Password=` from Database:ConnectionString; the password comes from `<path>`." |
| `28P01` / `28000`, source `password-file` / `owner-file` | "`<path>` and the database disagree. Run `pwsh scripts/db-password.ps1 status`." |
| `28P01` / `28000`, source `none` | "PGPASSWORD or a pgpass file supplied a wrong password." |

No message includes the value.

### Agents never get it

- The worker passes no environment to `docker run`.
- The `AdditionalMounts` guard refuses `.aiboard`. Extend it to also refuse the resolved password file's directory, when `AIBOARD_DB_PASSWORD_FILE` points elsewhere.
- The worker's `SecretRedactor` registration makes the tripwire catch the value in agent output and commits.

### Docs and out of scope

- `--db-connection` puts its value in process arguments. Docs say: never a password there.
- Grafana's `admin`/`admin` is out of scope; it goes in Roadmap §7.
- Tests on the owner's machine share the live database. Unchanged; it goes in Roadmap §7.

## Facts (verified on `b20ee5f`)

- **Default password in source:**
  - `docker-compose.yml:10` (seed), `:33` (Flyway);
  - `docker-compose.board.yml:23`;
  - `grafana/provisioning/datasources/aiboard.yaml:16`;
  - `lambda/src/TaskBoard.Api/appsettings.json:5`, `lambda/src/TaskBoard.Worker/appsettings.json:12`, `.env.example:11`.
- **Default password in tests:**
  - `ApiTests.cs:48,80`, `DbBoardClientTests.cs:37`, `PgCardEventsTests.cs:34`, `PgCardSectionsTests.cs:37`, `TestDb.cs:10`, `CardClaimGuardTests.cs:41`, `OwnerDecisionTests.cs:38`, `PgBoardChangesTests.cs:33`, `StepLoopRunnerTests.cs:47`, `TypedCardDataProofTests.cs:119`;
  - `web/e2e/fixtures.ts:15`.
- **Default password in docs:** `Readme.md:366`, `Agent.md:132`, `docs/WebBoard.md:158`. The `docs/plans/BD1-*` copy is history; leave it. `dist/` and `lambda/src/TaskBoard.Worker/publish/` are untracked build output.
- **Connection sites:**
  - API: `Program.cs:27-29`, `Live/LiveHub.cs:107,166`. LiveHub reads the password once.
  - Worker: `Program.cs:387-416`, `Processing/InitRunner.cs:95-111`, `Models/PrerequisiteValidator.cs:119`, `Clients/DatabaseOptions.cs`, `CliDefinitions.cs:34`.
  - `scripts/start.ps1:536` uses the socket; that's fine.
- **Postgres `pg_hba`** (live, read-only check): `trust` for `local`, `127.0.0.1/32` and `::1/128`; then `host all all all scram-sha-256`. Connections through the published host port arrive from the bridge gateway and use scram (the spike confirms on Docker Desktop).
- **One compose project and one `pgdata` for every checkout.** The owner's local tests use the live board's database.
- **CI:** `pwsh` is available on the runners, and no job sets a DB password env var.

## Slices

| # | Slice | Proof |
|---|---|---|
| 0 | Spike in a throwaway compose project (its own `-p`, volume and container names; never touch `aiboard-postgres`). | `spikes/p3-1c/results.md` |
| 1 | `DatabaseConnection.Resolve`, the startup error mapping, every connection site and test helper routed through it, the mount-guard extension, passwords removed from both `appsettings.json`. | Unit tests: source order, `AIBOARD_DB_PASSWORD_FILE`, bad files, explicit wins with its source, value never in exception text, `onSecret` called only when a file is read. All DB tests green. |
| 2 | `scripts/db-password.ps1`, the compose changes, `start.ps1`, `board.ps1`, CI, `.env.example`, `.gitignore`. | CI green. CI matrix: fresh volume → `ensure` → default fails and file works (from the runner through the published port, and the container-IP route); file deleted → `ensure` exits 1 and the DB is unchanged; `rotate` with a consumer running → refused; `rotate -Restart` → old fails, new works; `status` and every script output don't contain the value. `board-image`: no `Password=` in the API container env, and a `pg_stat_activity` row with `application_name LIKE 'aiboard-api-live-%'`. |
| 3 | Playwright fixtures. | `web-e2e` green. |
| 4 | Docs and memory bank. | Review, plus the search below. |

**Slice 0 checks:**
- Compose with the secret file missing, for services that don't use it.
- Secret readability by `$APP_UID`, Grafana (472) and the Flyway user, on Docker Desktop and on Linux.
- `$__file{}` in Grafana provisioning.
- The Flyway entrypoint.
- `ALTER ROLE` with the SQL on stdin and logging off.
- A failing `ALTER` leaves nothing in `docker logs`.
- A host connection through the published port uses scram.
- The compose edit does not make `up -d postgres` recreate the container.

**Slice 4 docs:**
- Readme, QUICKSTART, Agent.md.
- `WebBoard.md`: a "Database password" section covering what it is, where it lives, rotating it, recovering a lost file, and other checkouts.
- `DockerSandbox.md`: agents never see it.
- Roadmap §7: close the item; add Grafana admin and shared test DB.
- Decisions: D22. Memory bank.

**Slice 4 search:** this returns only the Postgres seed line, plus any CI line that tests the default against a fresh volume.

```
rg -n "Password=aiboard|password: aiboard|-password=aiboard|aiboard:aiboard@" -g '!docs/plans/BD1-*'
```

## Rollout on the owner's machine (after merge, with the owner's OK)

1. Stop the host worker if one runs.
2. `pwsh scripts/board.ps1 up`. It stops the API, runs `ensure` (which creates the file and changes the live password), migrates, and starts the API with the secret. The outage is the usual `board.ps1 up` window, because the image build runs before the API stops.
3. If `aiboard-grafana` runs: `board.ps1 up` leaves it running (its old datasource fails until it is recreated) and prints a hint. Recreate it with `docker compose -p task-board up -d grafana`. Compose now defaults the secret to the owner file (`${AIBOARD_DB_PASSWORD_FILE:-${USERPROFILE:-${HOME}}/.aiboard/db-password}`), so no variable is needed unless the file lives elsewhere; in that case set `AIBOARD_DB_PASSWORD_FILE` in that shell. A plain `docker restart` is not enough: the container was created without the secret.
4. Check `board.acelyxapps.com`, then start the worker again.

**Recovery:** `docker exec -i aiboard-postgres psql -U aiboard` over the socket always works. A lost file means `ensure -Reset`, never a lockout.

## Risks

- **Other checkouts.** Worktrees on older commits have `Password=aiboard` in tests and `migrate`, and fail after rollout. Rebase them, or set `TASKBOARD_TEST_PG_CONNECTION`.
- **A hand-run `docker compose run --rm migrate`** without the scripts reads `./.local-db/password` and fails if it's missing. The error names the file, and the docs say to use the scripts.
- **Docker access can reset the password over the socket.** Docker access is already root-equivalent. Accepted.
- **The password is in the API container at `/run/secrets`.** An API compromise already means DB access. Accepted.
- **The tripwire is always on in the worker now.** That's the existing per-run scan cost, already paid in token mode.

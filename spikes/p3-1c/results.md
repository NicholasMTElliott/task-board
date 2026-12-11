# P3-1c Slice 0 spike: results

Run: 2026-12-11, Docker Desktop (Windows, Docker Engine 29.10, Compose v5.8). Throwaway compose project `p31c-spike`: its own volume, container names `p31c-*`, host ports 55432 and 53000, a scratch secret file. The owner's stack was not touched. No value appears below.

The repo's `docker-compose.yml` (with the plan's secret edits) was used, plus a scratch override file that renames the containers and ports.

| Check | Result | Detail |
|---|---|---|
| Compose with the secret file missing, for services that don't use it | **PASS** | `up -d --wait postgres` is healthy with `./.local-db/password` absent. |
| The compose edit does not make `up -d postgres` recreate the container | **PASS** | Created from the pre-change compose file, then `up -d postgres` with the new one: same container id, same start time. |
| `pg_hba` | **PASS** | `trust` for `local`, `127.0.0.1/32`, `::1/128`; `host all all all scram-sha-256`. |
| Sign-in test via `hostname -i` | **PASS** | Default password signs in on a fresh volume; a wrong one gives `password authentication failed`; `-h 127.0.0.1` with a wrong password succeeds (trust), so loopback must not be used as the test. |
| A host connection through the published port uses scram | **PASS** | From a container to `host.docker.internal:55432`: the client address is the bridge gateway, the default password is refused after the change, the file's password works. No host `psql` exists on this machine; the .NET tests cover the Windows localhost route. |
| `ALTER ROLE` with the SQL on stdin and logging off | **PASS** | Exit 0. `docker logs` gained no line mentioning the value (checked by searching for it) and no `ALTER` text. |
| A failing `ALTER` leaves nothing in `docker logs` | **PASS** | Unknown role and a syntax error both log only the `ERROR:` line. No `STATEMENT:` line (so no value) because of `SET log_min_error_statement = panic`. |
| Flyway entrypoint | **PASS** | `entrypoint: ["sh","-c","FLYWAY_PASSWORD=\"$$(cat /run/secrets/db_password)\" exec flyway \"$$@\"","--"]` migrates all 40 migrations after the password was changed (the default no longer works). Flyway runs as root, so file mode is not an issue. |
| `$__file{}` in Grafana provisioning | **PASS** | `password: $__file{/run/secrets/db_password}`: the datasource health endpoint returns `Database Connection OK`. Grafana runs as uid 472. |
| Secret readability by the API uid, Grafana (472) and Flyway | **PARTIAL** | Docker Desktop shows the file as mode 0777 root-owned inside the container; Grafana (472) and Flyway read it. The API uid (`$APP_UID`) is the same bind-mount case and is proved by CI `board-image` on Linux, where the file is 0644 in a 0700 directory. Not reproducible on this machine. |

## Findings that change the plan

- **Missing secret source (differs).** With the file missing and a service that uses it, Docker Desktop silently creates a **directory** at the source path (seen at the repo-relative `.local-db/password` and at an explicit path). Flyway then fails with `The server requested SCRAM-based authentication, but the password is an empty string`, which does not name the file. So: the script refuses a directory at the path (as planned), `.local-db/` is gitignored, and the docs say the hand-run symptom is that empty-password message. The "error names the file" claim in the plan's Risks is dropped.
- `log_min_error_statement = panic` is what keeps a failing `ALTER` quiet; `log_statement = none` alone would not.
- Loopback inside the container is trusted, so the sign-in test has to use `hostname -i`. Confirmed as planned.

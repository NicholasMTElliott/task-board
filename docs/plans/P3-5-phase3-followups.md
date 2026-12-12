# P3-5: Phase 3 follow-ups (open items from Roadmap §7)

Status: plan, 2026-12-11 (overnight). Small, independent hardening items that need no owner decision, no GPU and no Codex quota. Each item is its own slice with its own tests.

## Bottom line

1. **Tests never touch the live database by default.**
   - The .NET helpers, Playwright fixtures and the Playwright-started API use the scratch database `aiboard_test` unless told otherwise.
   - Using the live `aiboard` database needs an explicit `TASKBOARD_TEST_ALLOW_LIVE_DB=1`.
   - A missing scratch database is a clear skip, or a failure under `AIBOARD_TEST_REQUIRE_DB=1`, naming `scripts/test-db.ps1`.
2. **Grafana gets a real admin password** from a secret file, created and rotated by a script. No more `admin`/`admin`. The image is pinned by digest.
3. **Step checks can run git.** The check container gets the same `.git` override, read-only base `.git` mount and git env as the agent containers.
4. **A target repo's tracked `.aiboard/appsettings.json` can't set security keys.** In that layer, keys under `DockerAgents`, `ModelGateway`, `ToolServices`, `Database`, `Artifacts`, `Harness`, `AgentExecutor`, `Unsafe`, `EgressProxy` and `CloudflareAccess` are refused at startup with a message naming the file. The user-level layer (`appsettings.user.json`) and the exe-dir layers keep them.

## 1. Scratch database by default

Facts:
- `TestDatabase` (`lambda/tests/TaskBoard.Worker.Tests/Helpers/TestDatabase.cs`, and its copy in `TaskBoard.Api.Tests`) uses `Database=aiboard` unless `TASKBOARD_TEST_PG_DATABASE` names a scratch database.
- `web/e2e/fixtures.ts` and `playwright.config.ts` do the same.
- `scripts/test-db.ps1 [-Name aiboard_test] [-Reset]` creates and migrates a scratch database in the live Postgres container.
- CI creates the compose Postgres with `aiboard` and runs migrate.

Change:
- **Database name:** default `aiboard_test`. `TASKBOARD_TEST_PG_DATABASE` still overrides it, with the same name rule. `TASKBOARD_TEST_ALLOW_LIVE_DB=1` selects `aiboard`. `TASKBOARD_TEST_PG_CONNECTION` still wins as a whole.
- **Missing database:** the DB test guard reports "database aiboard_test does not exist; run pwsh scripts/test-db.ps1" as a skip, or a failure under `AIBOARD_TEST_REQUIRE_DB=1`. A schema behind the newest migration gets the same message with `-Reset`. Check `flyway_schema_history` max version against the highest `db/migrations/V*.sql`. Cache the result per process.
- **Playwright:** same default and guard in `fixtures.ts` and `playwright.config.ts`, and the API they start gets the scratch connection string.
- **CI:** after `migrate`, run `pwsh scripts/test-db.ps1 -Name aiboard_test`. Jobs keep `AIBOARD_TEST_REQUIRE_DB=1`. `quickstart-smoke` and `board-image` are not test suites and keep the live name.
- **Docs:** QUICKSTART / WebBoard "Running the tests", memory bank techContext, and close the Roadmap §7 item.
- **Tests:**
  - helper unit tests for the name resolution (default, override, live opt-in, bad names);
  - one guard test with a non-existent name;
  - CI green.

## 2. Grafana password

Facts:
- `docker-compose.yml` has `grafana` (image `grafana/grafana:latest`, `GF_SECURITY_ADMIN_USER: admin`, `GF_SECURITY_ADMIN_PASSWORD: admin`, loopback ports, volume `grafana_data`), and its datasource reads the DB password via `$__file{}`.
- `board.ps1` and `db-password.ps1` treat Grafana as a tolerated consumer.
- Grafana stores the admin password in its own DB on first start. The env var only seeds a new volume.

Change:
- **Compose:**
  - `GF_SECURITY_ADMIN_PASSWORD__FILE=/run/secrets/grafana_admin`, with a compose secret `grafana_admin` (`${AIBOARD_GRAFANA_ADMIN_FILE:-${USERPROFILE:-${HOME}}/.aiboard/grafana-admin}`);
  - remove `GF_SECURITY_ADMIN_PASSWORD`;
  - pin the image by digest (record the pulled digest and the date);
  - `GF_USERS_ALLOW_SIGN_UP=false`, `GF_AUTH_ANONYMOUS_ENABLED=false`.
- **`scripts/grafana-password.ps1 ensure|rotate|status`**, modelled on `db-password.ps1`:
  - The file holds 32 base64url chars with no BOM or newline. The folder is created 0700 on Linux.
  - `ensure` creates the file if missing.
  - When the running container still accepts `admin`/`admin`, or the file was just created, `ensure` applies the file through `docker exec aiboard-grafana grafana cli admin reset-admin-password` (value on stdin or via `--password-from-stdin` if supported; check the CLI; never in argv if avoidable, never printed).
  - `rotate` writes a new file and applies it.
  - `status` names the file and says whether `admin`/`admin` still works (HTTP basic auth to `127.0.0.1:3000/api/user`, the result only).
  - It refuses a foreign compose project, and never prints a value.
- **Callers:** `start.ps1` calls `ensure` before starting Grafana, if it starts it. Check whether it does; otherwise document a manual `ensure`. `board.ps1` does not start Grafana; it prints a hint when `grafana-admin` is missing.
- **Docs:** WebBoard (Metrics / Grafana sign-in), memory bank techContext, and close the Roadmap §7 item.
- **Tests:**
  - `scripts/test-grafana-password.ps1` (CI): a throwaway Grafana container under its own compose project name, ensure → `admin`/`admin` refused → the file password works → rotate → old refused, new works.
  - Pester-style checks for the file rules.
- **Never run against the owner's `aiboard-grafana` in tests.** Applying it to the live Grafana is a morning step for the owner (`grafana-password.ps1 ensure`).

## 3. Git inside step checks

Facts:
- `StepCheckRunner` runs the check in a detached temp worktree:
  `docker run --rm --network none --cap-drop ALL --security-opt no-new-privileges --pids-limit 512 --entrypoint sh {CheckImage} -lc <check>`.
- The worktree's `.git` file points at a host path, so `git` fails in the container.
- The agent containers use `DockerMountBuilderBase`: the worktree at `/workspace`, the base `.git` read-only at `/repo/.git`, a `.git` file override, and `GIT_OPTIONAL_LOCKS=0` plus `safe.directory` via `GIT_CONFIG_*`.

Change:
- The check container reuses `DockerMountBuilderBase`'s workspace + git mounts and git env (refactor a shared helper if needed). Keep every existing check flag and `--network none`.
- No credentials, prompts or extra mounts. The override temp file is disposed afterwards.
- **Tests:**
  - a real-Docker test: a check `git rev-parse HEAD && git status --porcelain && git log -1 --format=%s` passes and prints the attempt commit;
  - a `git commit` in a check fails (read-only `.git`);
  - existing `StepLoopRunnerTests` stay green.
- **Docs:** WebBoard (step checks), and close the Roadmap §7 item.

## 4. Security keys in the tracked repo config

Facts:
- Worker config layers, lowest to highest:
  1. exe-dir `appsettings.json`, `.{Env}.json`, `appsettings.user.json`;
  2. `cwd/.aiboard/appsettings.json`, then `cwd/.aiboard/appsettings.user.json`;
  3. cwd `appsettings*.json` (skipped if cwd = exe dir);
  4. `--config`, env vars, CLI args.
- The tracked file is `cwd/.aiboard/appsettings.json`, which an agent could edit in a target repo.

Change:
- `ConfigLayerGuard`:
  - After building the configuration, load `cwd/.aiboard/appsettings.json` alone (when it exists and cwd ≠ the exe dir).
  - If it sets any key under the refused prefixes (case-insensitive, `__` and `:` both), startup fails: "`<path>` sets `<key>`. Security settings can't come from a repository's tracked config; move it to `.aiboard/appsettings.user.json` (untracked) or the worker's own appsettings."
  - Allowed in that file: `DbBoard:Project`, `DbBoard:ProjectName`, `WorkflowConfigPath`, polling and worktree settings. Write the allowlist out in code and refuse every other key with a warning or an error. Recommendation: error for the refused prefixes, warning for anything else unknown.
  - `InitRunner` writes only `DbBoard.Project` there today; keep that working.
- **Tests:** a temp cwd with a tracked file setting `DockerAgents:Claude:MemoryLimit` → startup error naming the file and key; `DbBoard:Project` only → fine; the same key in `appsettings.user.json` → fine.
- **Docs:** Agent.md (config layers), memory bank techContext (config layering line), and close the Roadmap §7 item.

## Slices and PRs (order per C18)

| PR | Slices | Proof |
|---|---|---|
| A | 4 config guard, then 3 git in step checks | startup tests (incl. init with a repo `Database` key); real-Docker check test with empty porcelain output |
| B | 1 scratch DB default, alone | helper tests; CI green on `aiboard_test` in `build-and-test` and `web-e2e`; a local run without env vars uses `aiboard_test` |
| C | 2 Grafana password | throwaway-Grafana script test in CI (three cases), run once on Windows |

## Review amendments (Fable plan review 2026-12-11, "sound with changes"; binding, they override the text above)

**Scratch DB (slice 1)**

- **C1. A missing scratch DB is not a silent pass.**
  - When Postgres is reachable but `aiboard_test` is missing or its schema version differs, DB tests FAIL with the `test-db.ps1` message, regardless of `AIBOARD_TEST_REQUIRE_DB`.
  - Only "Postgres unreachable" stays a quiet skip.
- **C2. One check for every probe site.**
  - Add `TestDatabase.EnsureUsable()` (exists + version, cached per process). Call it from every probe: `TestDb.TryOpenAsync`, `ApiFactory`/`FailIfRequired`, `LiveTestSupport`, and the inline probes in `StepEvidenceSourceTests`, `InboxRankDataTests`, `DependencyStateTests`, `DecisionRaceTests`, `WorkingCardTests`, `PgRunStoreCandidateUniqueIndexTests` (grep for more).
  - Link one shared file into Api.Tests instead of keeping a copy.
- **C3. Close the ways to the live DB.**
  - `TASKBOARD_TEST_PG_CONNECTION` naming database `aiboard` is refused without `TASKBOARD_TEST_ALLOW_LIVE_DB=1`. This applies to both .NET helpers and the `fixtures.ts` parser, URL form included.
  - Name rule `^aiboard_[a-z0-9_]{1,40}$`.
  - `ALLOW_LIVE_DB=1` together with `TASKBOARD_TEST_PG_DATABASE` throws.
  - `playwright.config.ts` ALWAYS sets `Database__ConnectionString`.
  - `start.ps1 -Smoke` stays on the live DB; that exception is stated in the docs.
- **C4. CI:** both `build-and-test` and `web-e2e` run `test-db.ps1 -Name aiboard_test` after migrate. `web-e2e` gets `AIBOARD_TEST_REQUIRE_DB=1`.
- **C5. The version check is `!=`, not "behind":** compare `max(version) WHERE success` with the newest migration file. Either way it gets the `-Reset` message.

**Grafana (slice 2)**

- **C6. A missing secret file must not fall back to admin/admin.**
  - `ensure` refuses a folder at the path, and always ends with a sign-in test using the file value.
  - Add an `up` verb: ensure the file, `docker compose -p task-board up -d grafana`, apply, verify. Point `board.ps1`'s existing Grafana hint at it.
  - Nothing else starts Grafana.
- **C7. Apply condition:** reset when the file value does not sign in.
- **C8. Value delivery.**
  - Use `grafana cli admin reset-admin-password --password-from-stdin` (verify it on the pinned image).
  - Write the exact bytes via `System.Diagnostics.Process` with redirected stdin. Never pipe a PowerShell string: it appends CRLF.
  - Assert an exact-value sign-in.
- **C9. Lockout.** At most one failing probe per invocation. `GF_SECURITY_DISABLE_BRUTE_FORCE_LOGIN_PROTECTION=true` is set in the test container only.
- **C10. Test container.**
  - Plain `docker run` with a random name, `-p 127.0.0.1::3000`, a temp secret file, a `com.docker.compose.project=<test>` label, and the image parsed from compose.
  - The script takes `-Container -Port -SecretPath -ComposeProject`.
  - Cases: (a) fresh volume with `__FILE` → the file works and `admin` is refused; (b) started on `admin`/`admin` → `ensure` resets; (c) rotate. Plus a folder-at-path refusal and no value in any output.
- **C11. Smaller points.**
  - The Linux file is 0644 (Grafana runs as uid 472).
  - Pin the digest the owner's `aiboard-grafana` already runs (`docker inspect`, read-only) or newer.
  - `GF_USERS_ALLOW_SIGN_UP` is already false.
  - No Pester tests.
  - The value is 43 base64url chars, like the other secrets.

**Git in step checks (slice 3)**

- **C12. Line endings.** The check worktree is created with `git -c core.autocrlf=false -c core.eol=lf worktree add --detach …`. The test asserts empty `git status --porcelain` output and runs once on Windows.
- **C13. Accepted, and stated in the docs:** the read-only base `.git` exposes remotes, branches and `refs/aiboard/*` to the check command; `--network none` leaves only the 8000-char output.
  - Extract a public static helper that returns the mounts plus the temp file.
  - An unparseable gitfile → `CheckResult("error")`.
  - Pass the git env vars with `-e`, and delete the temp file in the existing `finally`.
  - Update the `StepCheckRunnerTests` argument assertions.

**Config guard (slice 4)**

- **C14. Cover every repo-controlled config file.**
  - Stop loading layer 3 (cwd `appsettings.json` / `appsettings.{Env}.json` / `appsettings.user.json`) when cwd ≠ the exe dir. A .NET target repo's own `appsettings.json` belongs to that app, and refusing its keys would block the worker there.
  - Grep docs and tests for anything relying on layer 3, and report it.
  - The guard covers `cwd/.aiboard/appsettings.json` under exactly the conditions layer 2 loads it.
- **C15. Allowlist, error on anything else.**
  - The tracked `.aiboard/appsettings.json` may set only `DbBoard:Project`, `DbBoard:ProjectName`, `PollIntervalSeconds` and `GitTimeoutSeconds`. Any other key is a startup error naming the file and key.
  - `.aiboard/appsettings.user.json` (untracked by the canonical `.gitignore`) is not guarded.
  - Check whether `AIBOARD_*_FILE` names are read from config before the process environment. If so, they stay refused in the tracked file under the allowlist anyway.
- **C16. Placement:** right after the configuration is built, BEFORE the `Mode=init` branch, so `InitRunner` never connects with a repo-supplied connection string. Add a test.
- **C17. Residual, named in the Roadmap:** `cwd/.aiboard/workflow.json` (tracked) still chooses roles, tools, prompts and check commands. Out of scope.
- **C18. Order and PR split:** see the table above.

## Risks

- Slice 1 changes every developer's default. Someone with no `aiboard_test` gets skips. The skip message names the fix, and `start.ps1` could create it. Not in scope; noted in QUICKSTART.
- Slice 2 does not touch the owner's running Grafana until the owner runs `ensure`. Until then the Roadmap item says "built; apply with `grafana-password.ps1 ensure`".
- Slice 4 could break a repo that relies on tracked security keys today. None of the owner's repos do; check `C:\Users\Nicho\Documents\*\.aiboard\appsettings.json` (read-only, key names only) before merging and list any hits in the PR.

## As built, PR A (slices 4 and 3)

- **Slice 4.** `ConfigLayerGuard` (`Configuration/ConfigLayerGuard.cs`) runs in `Program.cs` right after the configuration is built and before `Mode=init`. Layer 3 (cwd `appsettings*.json`) is no longer loaded. Tests: `ConfigLayerGuardTests` (unit rows plus a real process run of `--mode init` with a tracked `Database` key: exit 1, file and key named, no connection attempt).
- **Slice 3.** `DockerCheckMounts.BuildAsync` (`Clients/DockerCheckMounts.cs`) reuses `DockerMountBuilderBase`'s workspace and git helpers and git env. The worktree is added with `-c core.autocrlf=false -c core.eol=lf` (`RunWorktreeGitAsync` always takes the per-repo gate; its race retry now skips leading `-c k=v` pairs when classifying a command, `GitWorkspaceManager.SplitConfigPrefix`, and `PrepareRetryAsync` keeps the prefix). Tests: `StepCheckGitTests` (real Docker, real sandbox image, repo with `core.autocrlf=true`).
- **Review fixes (Fable review of PR A).**
  - **H1.** `GitWorkspaceManager.StageWorkAsync` replaces `git add .` on every worker commit path (`CommitAsync`, which candidate and step-loop commits use, `CommitMergeAsync`, merge resolution in `MergeRunner`): `add -A`, then `rm --cached` of any new `.aiboard/` index entry (an exclude pathspec makes `git add` exit 1 when `.aiboard/` is ignored). Tracked `.aiboard/` files an agent modified or deleted are restored from the index first (`git checkout`; the index equals HEAD outside a merge) and a warning is logged naming the paths (the git layer has no run-event sink). Unmerged `.aiboard/` paths are staged explicitly so a merge-conflict resolution still completes. `ConfigLayerGuard.CheckUserFile` applies the allowlist to `.aiboard/appsettings.user.json` when `git ls-files --error-unmatch` says tracked or `git check-ignore` says not ignored; a git repo (a `.git` found in cwd or a parent) where git cannot answer fails closed; cwd outside a git repo leaves the file unguarded. Tests: `GitWorkspaceManagerStageTests`, `ConfigLayerGuardTests` (unit rows and a real startup run).
  - **M1, M2, L2, L3.** The autocrlf test now fails on a CR in the checkout; `StepCheckRunner.BuildArgs` and `WorktreeAddArgs` are pure and pinned by non-Docker tests (flags, three mounts and their read-only bits, four git env vars); the write test asserts a read-only filesystem error; the gitfile test is named for what it checks.
  - **L1.** `PrepareRetryAsync` takes the first non-option argument after `add` (`WorktreeAddPath`).
  - **L4, L5.** The host is built with the exe dir as content root, so cwd `appsettings*.json` are never parsed. Both guards run before the `.aiboard` files are loaded, so invalid JSON gives the guard's message.
  - **L6.** The check worktree is added with `worktree.useRelativePaths=false`.
  - **Residual.** A tracked `.aiboard/workflow.json` (C17) still chooses roles, tools and check commands once an owner merges a change. The worker no longer commits it.
- **C14 finding.** Nothing in code, tests or docs relied on layer 3 except `Agent.md`, `CliDefinitions` help text, the Program.cs comment and `techContext.md` (all updated). Older plan docs mention it historically.
- **C15 finding.** Key names in the owner's repos' `.aiboard/appsettings.json`: KvA, moo, moo-night, eve, frontier and weatherdelta still hold old `BoardProvider`/`GitHubProjects`/`AgentExecutor`/`DockerAgents` keys (several already removed and startup errors today); eve, frontier, moo and moo-night also set `WorkflowConfigPath`, which the allowlist now refuses.

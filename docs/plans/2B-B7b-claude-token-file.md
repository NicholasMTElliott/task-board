# Phase 2B, B7b: Claude token file (D13)

## Goal

Docker Claude agents authenticate with the long-lived setup token in `%USERPROFILE%\.aiboard\claude.env` instead of a per-run copy of the host `~/.claude` sign-in. The copied sign-in expires around 2026-12-11; the setup token lasts about a year.

Owner decision D13: the token reaches the container as the env var `CLAUDE_CODE_OAUTH_TOKEN`. The agent can read it, as it can read today's copied sign-in; network exfiltration is Phase 3's job (egress proxy). B7b makes sure the worker itself never prints, stores, commits, or pushes the token.

## Scope

In: `docker-claude-cli` (and the `claude-cli` alias when it routes to Docker).
Out (unchanged): host `claude-cli` (`--unsafe`), `docker-claude-qwen` (synthetic config, must never get the token), Codex, OpenCode, step-check containers (`--network none`, no credentials).

## Design

### 1. Token file (`Clients/ClaudeTokenFile.cs`, new)

- `DockerClaudeAgentOptions.TokenFile` (string?, default `null` = `{UserProfile}/.aiboard/claude.env`; `""` = off, force the host-login copy).
- Token mode = resolved path exists. File missing = today's staged `~/.claude` copy (unchanged), with an Info log naming the mode.
- `ClaudeTokenFile.Load(path) → (string Token)` or throws `CliInfrastructureException` (sealed today; use it directly, no subclass). Strict format:
  - UTF-8, ≤ 4 KB, optional BOM.
  - Blank lines and lines starting with `#` ignored. Exactly one other line, `CLAUDE_CODE_OAUTH_TOKEN=<value>`. Any other key (including `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_BASE_URL`) → refused.
  - Value: trailing `\r` stripped; no surrounding quotes; `^[A-Za-z0-9._-]{20,512}$`. No prefix check (the token format is Anthropic's to change).
  - Error messages name the path and the rule broken, never any content (not even a key name read from the file beyond the allowlisted one; an unknown key is reported as "line N has a key other than CLAUDE_CODE_OAUTH_TOKEN").
- **Per-run validation:** loaded at the start of every `DockerClaudeAgentExecutor.ExecuteAsync` (a rotated or broken file takes effect without a restart). Also checked once at startup where the executor is registered (`Program.cs`): invalid → startup error; valid → Info `Claude auth: token file {path}`; missing → Info `Claude auth: host login copy (~/.claude)`.
- A per-run failure throws `CliInfrastructureException` → `FailureReason.INFRASTRUCTURE` → card to Error with the message (path + rule).

### 2. Passing it to the container

- The token never appears on a command line or in `DockerMountContext.EnvironmentVariables` (those are logged and go on argv).
- `DockerClaudeMountBuilder.BuildAsync` in token mode:
  - Skips `AddCredentialMount` and the `~/.claude.json` staging (no host credentials in the container).
  - Writes a per-run env file `CLAUDE_CODE_OAUTH_TOKEN=<value>\n` (LF, one line) into a new per-run temp dir under `%LOCALAPPDATA%\aiboard\run-secrets\{random}` (per-user profile ACL), registered in the context's temp dirs so `DisposeAsync` deletes it. New `DockerMountContext.EnvFiles` list carries its path.
  - Stages a synthetic Claude config dir with onboarding done and **no credentials file** (reuse the onboarding part of `DockerClaudeQwenMountBuilder.StageClaudeConfigDirAsync`; extract a shared helper, the Qwen path keeps its dummy credentials). Mount it RW at the credential mount point so the CLI can write `session-env/`.
- `BuildDockerArgumentList`: `--env-file {path}` per `EnvFiles` entry, before the image name. Docker reads the value itself.
- Crash leftovers: at executor startup, delete `run-secrets` subdirs older than 1 hour.

### 3. Keeping the token out of everything the worker writes

Two layers.

**a. Redaction at the executor.** `SecretRedactor` (new, `Clients/SecretRedactor.cs`): process-wide set of registered secret strings; `Redact(string)` replaces each with `[REDACTED]`. `ClaudeTokenFile.Load` registers the token. `DockerClaudeAgentExecutor` redacts `stdout` and `stderr` immediately after `_runProcess` returns and in the exception/timeout paths (partial output), before any parsing or logging. That covers the agent result, detail, questions, `section_update`, conversation log, rate-limit and error messages, and the reproduction-info log.

**b. Tripwire on agent-written files.** After every agent invocation (the three places that already call `WorktreeLinks.ScrubAiboard` after an agent ran: `AgentRunner.ExecuteWithSessionAsync` finally, `CandidateExecutor` candidate run, `StepLoopRunner` post-agent), call `SecretTripwire.Scan(worktree)`, only when `SecretRedactor` holds a secret:
  - Files scanned: everything under `.aiboard/` (no link following; skip > 50 MB) plus tracked-modified and untracked non-ignored files from `git status --porcelain -z` (no link following; skip > 50 MB).
  - Byte search for the UTF-8 token.
  - Hit → throw `CliInfrastructureException` with message `The agent wrote the Claude token into {relative path}. The run was stopped; nothing was committed or pushed.` Its paths are relative; the content is never echoed.
  - Effect: the run fails before any commit, push, section write, update-file processing, evidence storage, or child-card creation. The step loop's `FailAttemptAsync` path / the agent run's ERROR path apply. The worktree is left in place for the owner to inspect (the file is local to the owner's machine; nothing left it).
  - Also delete the offending files? No: deleting hides evidence; the worktree is the owner's own disk. The Error message tells the owner where it is.

### 4. Docs

- `docs/DockerSandbox.md`: new section "Sign in with a setup token" (create, file format, what is refused, how to rotate, how to switch back with `TokenFile: ""`, what D13 accepts).
- `QUICKSTART.md` "Real agents": the token file is the recommended way; the host-login copy remains the fallback.
- `scripts/start.ps1`: the `docker-claude-cli` prerequisite accepts the token file as well as a host login, and prints which one the worker will use (path only).
- `docs/Roadmap.md` B7b → Done; `docs/Decisions.md` unchanged (D13 already recorded).
- Memory bank (`systemPatterns.md` Docker Claude + credential table; `techContext.md`) in the final memory-bank pass.

## Tests

- `ClaudeTokenFileTests`: valid file (with comments, blank lines, BOM, CRLF) → token; each refusal (missing line, two token lines, extra key, `ANTHROPIC_API_KEY`, quotes, bad characters, too short, > 4 KB, empty value) → exception whose message contains the path and contains neither the fixture token `sk-test-SECRET-0123456789abcdef` nor any other file content.
- `DockerClaudeMountBuilderTests`: token mode → one `EnvFiles` entry whose file holds exactly the one LF line; no host `~/.claude` or `.claude.json` mount; synthetic config dir has no credentials file; dispose deletes the env file. `TokenFile = ""` or missing file → today's mounts.
- `DockerClaudeAgentExecutorContractTests` (fake process runner): argv contains `--env-file` and never the token; a fake stdout/stderr containing the token → result detail, conversation log, questions, thrown messages and every captured log line contain `[REDACTED]`, never the token. Per-run validation: break the file between two runs → the second throws `CliInfrastructureException` naming the path.
- `SecretTripwireTests`: token in `.aiboard/updates/new-x.md`, in an untracked source file, in a tracked modified file → throws with the relative path; in an ignored file → no hit; symlink to a file containing the token → not followed; no registered secret → no scan.
- One integration test through `AgentRunner` with the stub executor writing the token into `.aiboard/commit.md`: card goes to Error, no commit on the branch, no `card_event`/`card_section`/`step_result` row contains the token.
- Qwen executor test: `docker-claude-qwen` args never contain `--env-file` even in token mode.

## Proof (real run)

With the owner's real token file:

1. Start the stack with `-Executor docker-claude-cli` on a throwaway project and repo, using a one-state proof workflow (one `agent_run` step on `claude-haiku-4-5-20251001`, `gitBehavior: discard`).
2. Move a card to that state; it completes. `docker inspect` of the run container (captured while running) shows no `~/.claude` bind mount and no `.claude.json` mount.
3. Leak check without printing the token: a script reads the token into a variable and prints only match counts for: worker and API logs, a `pg_dump` of the project's rows, the artifact store, the worktree. All counts 0.
4. Screenshot of the completed card.

## Risks

- `claude -p` might ask for onboarding without the host config. Mitigated by the synthetic config; spike 0.1 ran with none.
- A rotated token in a running container: each step is a fresh `docker run` (no session reuse is implemented), so the next step picks up the new file.
- Base64 or split encodings defeat the tripwire. Accepted: the tripwire catches accidental leaks; deliberate exfiltration is Phase 3.

## Decisions from the plan review (binding; they override anything above)

1. **Two exception types, neither a `CliInfrastructureException`, neither a role-fallback trigger:**
   - `ClaudeTokenUnavailableException` (file invalid at run time). Handled like `RateLimitException` at every catch site that handles that (`AgentRunner` rate-limit catch, `StepLoopRunner` requeue path, `CandidateExecutor`, `PollingRunner` backoff): the card stays in its column, the claim is released, an Error-level log names the path and rule, the poller backs off. It never sends a card to Error.
   - `SecretLeakException` (the token was found in something the worker would commit, store or push). The card goes to Error with the relative path. `AgentRunner`'s error path must NOT run its "commit partial work" step (`AgentRunner.cs` ~1343) for this exception.
   - Both are rethrown by the gate-check catch (`AgentRunner.cs` ~2131-2206, which otherwise swallows exceptions and proceeds) and by any other catch-all on an agent path that would continue. Both are excluded from role fallback (`ExecuteWithSessionAndRoleFallbackAsync`, evaluator loop).
2. **Commit guard is the backstop.** Every worker `git commit` checks staged content first: `GitWorkspaceManager.CommitAsync` (~1127), the merge-of-default commit (~503), `MergeRunner`'s resolver commit (~335), and any `CommitMergeAsync`. After staging: list staged paths with `git diff --cached --name-only -z --no-renames`, scan those worktree files (streamed, any size, no link following), plus the commit message. Hit → unstage nothing, throw `SecretLeakException`, no commit. Only active when a secret is registered.
3. **Post-agent scan in one helper** (`SecretTripwire.AfterAgent(worktree)`) called at every agent invocation site: `AgentRunner.ExecuteWithSessionAsync` (success path after the try; on the exception path do not replace the original exception, log the hit at Error and let the commit guard block), `CandidateExecutor` candidate run and evaluator, `StepLoopRunner` post-agent, `MergeRunner` resolver, `AgentRunner` merge-step resolver. File list: everything under `.aiboard/` plus `git status --porcelain=v1 -z --untracked-files=all --no-renames` (tracked-modified + untracked, not ignored). Streamed byte search, no size limit, no link following. File names are also checked.
4. **Redaction at the process boundary.** `ProcessRunner` redacts each stdout/stderr line in its data handlers before storing it, so every executor and every exception message built from partial output is clean. The executor-level pass stays (fake runners in tests bypass `ProcessRunner`).
5. **`SecretRedactor` stays process-wide static**: `ProcessRunner` is static and add-only registration is harmless across parallel tests as long as each test uses its own unique fixture token. Document this on the class.
6. **Fail closed in token mode:** a mount-build failure in `DockerClaudeAgentExecutor` (today a warning, then "without workspace mounts") throws in token mode. `ClaudeTokenFile.Load` runs outside that try.
7. **Startup validation only in agent and polling modes**, not metrics, diagnose, validation or init.
8. **Env file kept** (sound on Docker Desktop for Windows), with the 1-hour sweeper.
9. **Proof uses `docker inspect --format '{{json .Mounts}}'` only.** Plain `docker inspect` prints `Config.Env`, which holds the token. Nothing in the proof may print env.
10. **Tests added:** token in a tracked source file in a `commit_and_push` state (no commit on the branch, card in Error, no `card_event`/`card_section`/`step_result` row contains it); gate-check agent leaks → same; merge-resolver leak → no commit; token in a nested untracked directory; timeout with the token in partial stderr → exception message redacted; invalid token file at run time → card stays in its column, not Error. The `.aiboard/commit.md` test is replaced by the tracked-file test.
11. **Docs:** in token mode, host user-level Claude settings, `CLAUDE.md` and skills no longer reach the container.

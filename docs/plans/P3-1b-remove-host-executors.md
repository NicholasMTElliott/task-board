# P3-1b: remove the host executors

Second PR of Phase 3 stage 1 ([P3-1 plan](P3-1-agent-isolation.md) §4, owner decision 1, D21). After P3-1a every Docker agent is isolated, but `--unsafe` still lets a workflow run the Claude or Codex CLI directly on the host, with the owner's files and credentials. This PR deletes that path.

## Outcome

- No code path starts an agent CLI on the host. The worker runs agents only through the Docker executors, or the stub.
- **Two modes remain.**
  - `AgentExecutor` unset or `stub`: the stub runs every provider. This is today's default (`Program.cs:233`).
  - Any other accepted value (`docker-claude-cli`, `docker-codex`, `docker-claude-qwen`) is **Docker mode**. Docker is required (one fail-fast). All three Docker executors are registered, and `claude-cli` is an alias of `docker-claude-cli`.
  - The old "auto-detect" mode (any other `AgentExecutor` value) is gone.
- **`claude-cli` stays a valid provider name.** In Docker mode it always means the Docker Claude executor. Workflows need no edits, since roles default to `claude-cli`.
- **`codex` is refused** as a provider anywhere a provider is named, and as an `AgentExecutor` value. The message is "The host `codex` executor was removed (P3-1b). Use `docker-codex`."
- **`AgentExecutor=claude-cli`** means `docker-claude-cli`, with a warning to change the value.
- **`--unsafe`** (bare or `=value`) is refused by `ValidateKnownFlags` with "`--unsafe` was removed (P3-1b): host agents no longer exist. Agents run only in Docker."
- **The `Unsafe` config key:**
  - a truthy value (`true`, `1`, `yes`) is a startup error with the same message;
  - any other value is a warning to delete the key.
  - Config env vars are unprefixed, so an ambient `UNSAFE=…` variable reaches this check. The docs say so.
- **The `ClaudeCli` and `CodexCli` config sections are removed.**
  - Any key under them is a startup error naming P3-1b and the replacement section: `DockerAgents:Claude`, `DockerAgents:Codex`.
  - This is consistent with the legacy `Docker` section error (`StartupConfigValidator.cs:93-102`).
  - Nothing in `scripts/`, `.github/` or the compose files sets these keys.
- **The `--claude-path`, `--claude-max-turns`, `--claude-max-budget` and `--claude-timeout` flags are removed.** `ValidateKnownFlags` rejects them with a hint naming `DockerAgents:Claude:MaxBudgetUsd` / `TimeoutSeconds`.
- **A workflow provider with no registered executor is a startup error**, listing the missing providers. Today it fails per card at `AgentExecutorResolver.Resolve`, or the card is skipped silently at `CardSelector.cs:72`.

## Facts (verified on `89ebcb4`)

**Host-executor code:**
- Host executors: `Clients/ClaudeAgentExecutor.cs` and `Clients/CodexAgentExecutor.cs`.
- Options: `ClaudeCliLlmOptions`, `CodexCliLlmOptions`. Resolvers: `ClaudeCliResolver`, `CodexCliResolver`.
- Gate: `Configuration/UnsafeGate.cs`. Version check: `Validation/CliVersionStartupCheck.cs`, which probes host binaries only.
- `PrerequisiteValidator.DetectAvailableProvidersAsync` (`Models/PrerequisiteValidator.cs:18-28`) runs `claude --version` and `codex --version` on the host. Its error text at `:111` names both.

**Helpers the Docker executors take from `ClaudeAgentExecutor`:**
- `IsRateLimited`, `IsRateLimitedStdout` and `BuildUserPrompt`.
- `IsInfrastructureExitCode`, which covers {126, 127}. Callers OR it with `IsDockerExitCode`, which covers {125, 126, 127, 137}, at `DockerClaudeAgentExecutor.cs:218` and in the Qwen and Codex executors.
- No Docker executor injects `ClaudeCliLlmOptions` or `CodexCliLlmOptions`.

**`Program.cs` (the line numbers are on `89ebcb4`):**
- `AgentExecutor` defaults to `stub` (`:233`).
- Provider detection: `:254-291`. Executor map: `:367-403`. `claude-cli` is aliased only in `docker-claude-cli` mode (`:390`).
- Deprecation warning for other `AgentExecutor` values: `:548-560`.
- UnsafeGate call: `:603-625`. Host version checks: `:641-664`. Diagnostic dump: `:731-739`.

**Validation:**
- `StartupConfigValidator.KnownAgentExecutors` does two jobs. It lists the accepted `AgentExecutor` values, and it is the allowlist for fallback providers (`Models/WorkflowConfigValidator.cs:38-43`).
- Error 9c (`StartupConfigValidator.cs:115-121`) hard-codes the finding key `…:docker-opencode` and the text "move to `docker-claude-qwen`". `RemovedProviderMessage` is applied to `AgentExecutor` at `:75`.
- `WorkflowConfigValidator.AuditCodexSandboxDefaults` fires only for roles whose provider is `"codex"` (`IsCodexRole`, `:916-920`).

**Places that hard-code `"codex"`:**
- `Clients/AgentExecutorResolver.cs:26` (`ForSingleExecutor`).
- `Processing/AgentInitFileResolver.cs:32` (Codex → `AGENTS.md`).
- `Processing/CandidateExecutor.cs:528`.
- `Validation/DockerImageProbe.cs:19-25`, which also skips `claude-cli`.

**Provider string and records:**
- `WorkflowRole.Provider` and `StepResultRecord.Provider` default to `"claude-cli"`.
- Keep that default. The rerun cache hashes step config including the provider. `step_result.provider`, the `AgentIdentity` given-name hash and resource pools all key on the written string, which does not change.
- Side effect: old `--unsafe` host rows share the `claude-cli` bucket in `v_provider_role_metrics`.

**Kept and still used:**
- `CliVersionPolicy.KnownGood`, by the parser corpus tests and the `build-codex-sandbox.ps1` comments.
- `DockerCodexAgentExecutorLiveTests`.

**Shipped config and workflows:**
- `lambda/src/TaskBoard.Worker/appsettings.json` ships a `ClaudeCli` section.
- `.env.example:24-25` mentions the host CLIs.
- The only shipped workflow that names a provider is `workflow.steps.json`, and it uses `docker-claude-cli`.

## Changes

### 1. Code

1. **Move the shared helpers.** Behaviour stays the same.
   - `IsRateLimited(stderr)` and `IsRateLimitedStdout(stdout)` → `CliRateLimitDetector`, as `IsClaudeRateLimited` / `IsClaudeRateLimitedStdout`.
   - `BuildUserPrompt(promptContext, taskFilePath)` → `PromptBuilder`.
   - `IsInfrastructureExitCode`:
     - Where a caller already ORs it with `IsDockerExitCode`, drop it, because the Docker set is a superset.
     - Where it stands alone (check `DockerCodexAgentExecutor.cs:211`), keep the {126, 127} meaning by moving it next to `IsDockerExitCode` under a name that says which set it is.
     - Don't silently widen a check.
2. **Delete** `ClaudeAgentExecutor`, `CodexAgentExecutor`, `ClaudeCliLlmOptions`, `CodexCliLlmOptions`, `ClaudeCliResolver`, `CodexCliResolver`, `UnsafeGate` and `CliVersionStartupCheck`. Keep `CliVersionPolicy`.
3. **Executor map.**
   - Extract `AgentExecutorMap.Build(string mode, bool dockerAvailable) → IReadOnlyDictionary<string, Type>`, used by the `Program.cs` resolver lambda.
   - Stub mode maps every known provider to `StubAgentExecutor`.
   - Docker mode maps `docker-claude-cli` and `claude-cli` → `DockerClaudeAgentExecutor`, `docker-codex` → `DockerCodexAgentExecutor`, and `docker-claude-qwen` → `DockerClaudeQwenAgentExecutor`.
   - Docker unavailable in Docker mode is one fail-fast that names the mode.
4. **`Program.cs`:**
   - Remove `unsafeMode`, the UnsafeGate call, the "UNSAFE MODE ENABLED" warning, the host option registrations, the host version checks, the `ClaudeCli` diagnostic lines and the `:548-560` deprecation warning.
   - After the map is built, check that every provider `WorkflowConfig.GetAllReferencedProviders()` returns is in the map. Any that are missing are a startup error listing them.
5. **`PrerequisiteValidator`:** detection is the Docker probe only. Fix the error text.
6. **`StartupConfigValidator`:**
   - Split `KnownAgentExecutors` into:
     - `KnownProviders`: `stub`, `claude-cli`, `docker-claude-cli`, `docker-codex`, `docker-claude-qwen`. Used for role, candidate and fallback providers.
     - `AgentExecutorModes`: `stub`, `docker-claude-cli`, `docker-codex`, `docker-claude-qwen`, plus `claude-cli` accepted with a warning.
   - `AgentExecutor=codex` → error.
   - New findings for `Unsafe` (as in Outcome), `ClaudeCli:*` and `CodexCli:*`. Error 10 (`CodexCli:MaxBudgetUsd`) folds into the `CodexCli` finding.
   - Generalise the removed-provider check: one table of `{removed provider → replacement, stage}` holding `docker-opencode` (D16 → `docker-claude-qwen`) and `codex` (P3-1b → `docker-codex`).
   - Use the table for `AgentExecutor`, the workflow validator (role, candidate, slot, fallback, evaluator) and Error 9c (`ResourcePool:ProviderResources:{key}`). Each finding names the matched key and its own replacement.
7. **Hard-coded `"codex"` sites (M1):**
   - `AgentExecutorResolver.ForSingleExecutor`: drop `codex`.
   - `AgentInitFileResolver`: map `docker-codex` (and nothing for `codex`).
   - `CandidateExecutor.cs:528`: use `docker-codex`.
   - `DockerImageProbe`: map `claude-cli` → the Claude image, so validation probes it for default roles.
8. **`WorkflowConfigValidator`:** delete `AuditCodexSandboxDefaults`, `IsCodexRole` and their tests. `docker-codex` defaults to `Yolo=true` inside the container, so the warning does not apply.
9. **`ValidationRunner`:** the `claude-cli` alias case is no longer tied to `AgentExecutor=docker-claude-cli`. In Docker mode, `claude-cli` is always Docker Claude for the isolation and image checks.
10. **`CliDefinitions`:** drop `--unsafe` (including from `BareBooleanFlags`) and the four `--claude-*` flags from the map and from help (`:208-216`). Add their hints to `ValidateKnownFlags`, matching both the bare and the `=value` forms.
11. **Config files:** remove the `ClaudeCli` section from `appsettings.json`, and the host-CLI lines from `.env.example`.
12. **Stale crefs and comments:**
    - `AgentOutputParser.cs:7`, `AgentSchemas.cs:10,98`, `ProcessRunner.cs:8`, `PromptBuilder.cs:8`, `CliFailureHintDetector.cs:23`, `CodexOutputParser.cs:8`, `IAgentExecutorSession.cs:31`, `DockerCodexAgentOptions.cs:14,99`, `DockerClaudeAgentExecutor.cs:9,542`, `DockerCodexAgentExecutor.cs:431,469`.
    - The comment in `docker/codex-sandbox/Dockerfile`.
    - Point each one at the moved helper, or drop the reference.

### 2. Tests

**Coverage mapping.** For each row, before deleting the host test, port it or confirm an existing equivalent by test name. The PR description repeats this table with the outcome of each row.

| Host test (file:lines) | Behaviour | Destination |
|---|---|---|
| `ClaudeAgentExecutorTests.cs:551,597` (`RunProcessAsync_LargeStdin_…`, `…ProcessExitsBeforeStdinWrite…`) | `ProcessRunner` stdin handling, shared by every Docker executor | New `ProcessRunnerTests` |
| `ClaudeAgentExecutorTests.cs:658-785` (9 `IsRateLimited_*`, 9 `IsRateLimitedStdout_*`) | Claude rate-limit detection | `CliRateLimitDetectorTests` (with the moved helpers) |
| `CodexAgentExecutorTests.cs:434-536` (8 `ParseStreamOutput_*`) | Codex NDJSON parsing | Diff against `CodexOutputParserTests` (its header says it relies on these); port the gaps |
| `Clients/CodexAgentExecutorDiagnosticsTests.cs` (13 `ExecuteAsync_*`: agent_message fallback, fenced JSON, infra exit code still throws, hint in exception, stderr beyond 500 chars, …) | Codex result recovery and diagnostics | Named `DockerCodexAgentExecutorTests` counterpart each, or a port |
| `CodexAgentExecutorTests.cs:664-695` (4 `RateLimitPatterns` merge tests) | Operator rate-limit pattern override | `DockerCodexAgentExecutorTests` (only `:344` exists today) |
| `CodexAgentExecutorTests.cs:76-156` (6 sandbox-flag precedence tests) | `yolo` / `sandbox` / `fullAuto` → flags | `DockerCodexAgentExecutorTests` counterpart, or port |
| `CodexAgentExecutorSchemaCleanupTests` | Schema temp-file cleanup | `DockerCodexAgentExecutorSchemaCleanupTests` (confirm the same cases) |
| `Clients/ClaudeAgentExecutorContractTests`, `Clients/CodexAgentExecutorContractTests` | Shared contract | Docker subclasses of `AgentExecutorContractTests` stay |
| `ClaudeAgentExecutorLiveTests`, `CodexAgentExecutorLiveTests`, `UnsafeGateTests` | Host-only | Delete |

**Repoint:**
- `Clients/CodexParserCorpusTests.cs:40,61` constructs `CodexAgentExecutor` → `CodexOutputParser.Parse` + `AgentOutputParser.ParseResult`.
- Tests using `"codex"` as a provider string (`AgentInitFileResolverTests`, `CardSelectorTests`, `WorkflowConfigTests`, `PollingRunnerTests`, `AgentExecutorResolverTests`, `CandidateExecutor*Tests`, `AgentRunnerInitFileTests`, `AgentRunnerTests`, `WorkflowRoleTests`) → `docker-codex`, unless the test is about refusing `codex`.

**Update:**
- `CliDefinitionsTests`: the removed flags are rejected with their hints, bare and `=value` forms.
- `StartupConfigValidatorTests`:
  - `Unsafe` (truthy → error, false → warning);
  - `ClaudeCli:*`, `CodexCli:*`;
  - `AgentExecutor=codex` (error) and `=claude-cli` (warning);
  - Error 9c for `codex` and `docker-opencode` with the right replacement each.
- Workflow validator tests: `codex` refused in role, candidate, fallback and evaluator. A `claude-cli` fallback is still accepted.
- `ValidationRunnerEgressTests`: the alias case under `AgentExecutor=docker-codex`.
- `AgentRunnerIntegrationTests`, `AgentRunnerSecretLeakTests`, `AgentIsolationTests`, `EgressCheckTests`, `DockerClaudeMountBuilderTests`, `PromptContentTests`: wherever they construct or name the host executors.

**New:** `AgentExecutorMapTests`:
- stub mode → everything is stub;
- `docker-codex`, `docker-claude-qwen` and `docker-claude-cli` modes with Docker → `claude-cli` → `DockerClaudeAgentExecutor`, and no host type anywhere;
- Docker mode without Docker → fail-fast;
- the referenced-provider check lists the missing providers.

### 3. Docs

- `SECURITY.md`.
- `Agent.md`: diagram `:51-52`, `:487-506` (also fix the claim that unset means auto-detect), and the §7 provider table.
- `Readme.md`: tech stack row; in Safety Model, replace the `--unsafe` bullet with "Agents run only in Docker".
- `QUICKSTART.md`, if it mentions `--unsafe`.
- `docs/CodexSandbox.md`: the `codex` migration note becomes "removed".
- `docs/DockerSandbox.md`.
- `docs/CliVersionTesting.md`: the host live tests are gone; the Docker live test stays.
- `docs/Roadmap.md`: Phase 3 bullet 2 is done; update the §7 table row.
- `docs/plans/P3-1-agent-isolation.md` §4 → "Built in P3-1b, see plan".
- `docs/plans/P3-research-and-tool-services.md`: fix any present-tense `--unsafe` claim.
- Old stage plans (`2B-*`) are history; leave them. No new decision is needed, since D21 covers this.
- Memory bank:
  - `systemPatterns.md`:
    - Agent Executor Pattern, including the wrong "unset = auto-detect" claim at `:218`;
    - the `AgentExecutorResolver`, `ClaudeAgentExecutor`, `CodexAgentExecutor` and `ProcessRunnerDelegate` rows;
    - Claude CLI Subprocess Pattern "Windows invocation";
    - Codex defensive diagnostics, Rate Limiting, Role-Level Fallback;
    - `WorkflowConfigValidator.Audit`.
  - `techContext.md`: executor rows, the selection paragraph, the version-policy line and the Audit line.
  - `projectbrief.md`: status line.

## Slices and proof

| # | Slice | Proof |
|---|---|---|
| 1 | Move the helpers; the Docker executors compile against their new homes. Port the helper and `ProcessRunner` tests. | Build; Docker executor and helper tests green. |
| 2 | Delete the host executors, gate, resolvers, version check and options. `AgentExecutorMap`, the referenced-provider check, the `PrerequisiteValidator` change, the validator and CLI errors, the removed-provider table, the hard-coded `codex` sites, `appsettings.json`. | Build; new map, validator and CLI tests green. |
| 3 | Test cleanup and repointing per the mapping table. | Full `dotnet test` green with Postgres and Docker (`AIBOARD_TEST_REQUIRE_DB=1`, `AIBOARD_TEST_REQUIRE_DOCKER=1`). |
| 4 | Manual checks against the built worker. | Transcript in the PR. |
| 5 | Docs and memory bank. | Review. |

**Slice 4 checks:**
- `--unsafe` → error, exit 1.
- `Unsafe=true` env → error; `Unsafe=false` → warning.
- `ClaudeCli:TimeoutSeconds` in config → error.
- A workflow with a `codex` role → error.
- `AgentExecutor=docker-codex` with `workflow.classic.json` (default `claude-cli` roles) → starts, and `claude-cli` resolves to Docker Claude.
- `--mode validation` on `workflow.classic.json` under `AgentExecutor=docker-claude-cli` → the image is probed for `claude-cli`, and there are no host findings.
- `--mode agent` with the stub on a card.

**Slice 5 check:** this search returns only the removal messages, the P3-1 and P3-1b plans, and the names of the new refusal tests:

```
rg -n "\-\-unsafe|UnsafeGate|ClaudeAgentExecutor|CodexAgentExecutor|ClaudeCliLlmOptions|CodexCliLlmOptions" -g '!docs/plans/2B-*'
```

## Risks

- **A test is lost with a host test.** Mitigated by the mapping table.
- **An owner config with `ClaudeCli:*`, `CodexCli:*` or `Unsafe=true` stops starting.** Intended; the message names the replacement.
- **Ambient `UNSAFE` variable.** An unrelated variable named `UNSAFE` set to a truthy value blocks startup. This is documented, and the message names the key.
- **Behaviour change under `AgentExecutor=docker-codex` or `=docker-claude-qwen`.** Roles with the default provider (`claude-cli`) were refused there by UnsafeGate. Now they run Docker Claude, with the owner's Claude credentials (token mode or host-login copy), inside the hardened profile.
  - This is the point of the alias, and it is isolated, but it is new.
  - Mentioned in the PR and the slice 4 transcript.
- **Old modes.** `claude-cli` without Docker, or "auto-detect" with a non-Docker `AgentExecutor` value, previously ran the host CLI under `--unsafe`. Now it is a startup error. Intended.

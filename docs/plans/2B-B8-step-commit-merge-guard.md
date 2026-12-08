# Phase 2B, B8: Only reviewed step commits merge (D14)

## Problem

`StepLoopRunner` commits an attempt, pushes the card branch, and only then saves the commit SHA (`RecordAttemptResultAsync`, `StepLoopRunner.cs` "record the attempt"). If the worker dies between push and save:

1. The retry requeues the dead attempt (`RequeueAsync` marks it `failed`; its `commit_sha` is still null).
2. The new attempt's push sees a remote tip that is not in this card's attempt SHAs, refuses to push, and adds a CAUTION callout (`PushAsync`).
3. CAUTION does not block auto-accept, so the step is accepted. Later steps' pushes are refused the same way.
4. `MergeRunner` merges `origin/{workBranch}`: the dead attempt's commit, which nobody reviewed. The accepted steps never reach mainline.

Owner decision D14: save the attempt commit before pushing; a refused push blocks auto-accept; merge refuses unless the remote tip equals the last accepted step's commit.

## Design

### 1. Save before push (`StepLoopRunner`, `PgStepStore`)

- New `PgStepStore.RecordAttemptCommitAsync(attemptId, commitSha, attemptRef, ct)`: `UPDATE step_attempt SET commit_sha = $2, attempt_ref = $3 WHERE attempt_id = $1 AND status IN ('running','verifying')`; 0 rows → `InvalidOperationException` (the attempt was closed under us).
- Order after the commit: `update-ref` → `RecordAttemptCommitAsync` → `PushAsync` → numstat → `RecordAttemptResultAsync` (unchanged; writes the same SHA again).
- A requeued/failed attempt keeps its `commit_sha` (`CloseUnfinishedAsync` doesn't touch it), so the retry's `PushAsync` recognises the dead attempt's tip as the worker's own and force-pushes over it with the existing lease.

### 2. A push problem blocks auto-accept

- `PushAsync` problems become `BLOCKER` callouts instead of `CAUTION` (both "remote has commits the worker didn't make" and "push failed"). Text adds: "Accepting this step will not put it on the branch; merge will refuse until the branch matches."
- Auto-accept already requires no BLOCKER, so the step goes to Step Review. The owner can still accept by hand; the merge guard then catches it.
- No `origin` remote: unchanged (no push, no callout; local-only repos merge from the local branch, see 3).

### 3. Merge guard (`MergeRunner`)

- Applies only to cards with step data (`task_step` rows, non-stale). Classic-workflow cards: unchanged.
- After the fetch and default-branch detection, before the "already merged" check:
  - `expected` = `commit_sha` of the accepted attempt with the latest `decided_at_utc` among non-stale steps whose accepted attempt has a non-null `commit_sha`. None → no guard (no step changed files).
  - `actual` = `git rev-parse origin/{workBranch}` (or the local branch when there is no `origin`, matching what merge uses; check how `MergeNoFfAsync` is called and use the same ref).
  - `actual != expected` → no merge; `run` event + ERROR transition with: "Not merged: `{ref}` is at `{actual[..12]}`, but the last accepted step commit is `{expected[..12]}`. The branch has work nobody accepted, or is missing accepted work. Push `{expected[..12]}` to the branch or re-run the step, then approve again."
- New `PgStepStore.GetLastAcceptedCommitAsync(cardId, ct) → string?` (one query; there is no `IStepStore` interface, `PgStepStore` is sealed). `MergeRunner` takes an optional `PgStepStore?` constructor parameter (null = guard off, logged at Debug; DI always supplies it).

### 4. Docs

- `docs/WebBoard.md` step-loop section: push order, BLOCKER on push problems, merge guard.
- `docs/Roadmap.md`: add B8 row (D14) → Done.
- Memory bank in the final pass.

## Tests

- `StepLoopRunnerTests` (real DB + temp git with a bare `origin`):
  - Crash between push and save: simulate by pushing a commit to `origin/{branch}` and recording it on a requeued attempt via `RecordAttemptCommitAsync` + `RequeueAsync`; next pickup pushes over it (remote tip = new attempt commit), no BLOCKER.
  - Foreign remote tip (commit not recorded anywhere) → BLOCKER callout, not auto-accepted, card in Step Review.
  - Push failure (origin path made unwritable or a pre-receive hook rejecting) → BLOCKER, not auto-accepted.
  - `RecordAttemptCommitAsync` runs before the push (inspect: the attempt row has `commit_sha` when a pre-receive hook in the bare repo checks the DB... simpler: a fake `PushAsync` seam is not available; assert order by making push fail and checking `commit_sha` is saved anyway).
- `MergeRunnerTests` (real DB + temp git): tip == last accepted → merges; tip ahead with an unaccepted commit → Error with the message, default branch unchanged; tip behind (accepted commit not pushed) → Error; card without steps → merges as before.
- `PgStepStore` tests for `RecordAttemptCommitAsync` (closed attempt → throws) and `GetLastAcceptedCommitAsync` (stale steps ignored, null commits ignored, latest decision wins).

## Proof

Test output for the crash-between-push-and-save and merge-guard cases, plus the full suite with `AIBOARD_TEST_REQUIRE_DB=1`.

## Risks

- A card whose owner manually fixed the branch: the guard refuses until the branch matches an accepted commit. The message says how to fix it.
- Merge-conflict resolution creates a new merge commit in the merge worktree, not on the work branch, so the guard (which reads the work branch) is unaffected.

## Decisions from the plan review (binding; they override anything above)

1. **Expected tip** = commit of the accepted attempt of the highest-`seq` step that has one; if the card has steps but no accepted commit, the first step's first-attempt `base_sha`. The guard never switches off for a card with steps.
2. **Every attempt pushes the branch** (lease-pinned, same foreign-tip rule) when `origin` exists, including attempts that changed nothing (HEAD = base), so a rejected commit never stays on the remote. Only the attempt-ref push is skipped when nothing was committed.
3. **Branch push and attempt-ref push are caught separately.** Branch push refused (foreign tip) or failed → BLOCKER. Attempt-ref push failure → CAUTION (the branch is fine).
4. **Guard self-heals a stale-but-ours tip.** If `origin/{branch}` ≠ expected but `actual` is one of this card's recorded attempt/base SHAs and `expected` exists locally, push `expected` with `--force-with-lease=refs/heads/{b}:{actual}` and continue. Refuse (Error with the message) only for a foreign tip or a failed push.
5. **Merge the SHA, not the ref.** `MergeNoFfAsync` and the already-merged check use `expected`, so a push between check and merge cannot slip in. Retries re-run the guard.
6. **Unfinished steps block merge:** the guard refuses when the card has an unaccepted, non-stale step ("Step {label} is not accepted yet").
7. **Missing remote ref:** if `origin/{branch}` doesn't exist but the local branch does, check the merge receipt first (existing `FindVerifiedMergeReceiptAsync`), then refuse.
8. **No-origin:** delete the "local-only repos merge from the local branch" clause. Merge already requires `origin`; the guard is origin-only.
9. **Tests:** update `StepLoopRunnerTests` CAUTION assertion (~417) and `docs/WebBoard.md` (~141). Add: no-change attempt after a pushed rejected attempt (remote moves back to base; merge gets base); last-step push failure → accept → merge self-heals; foreign tip → Error and default branch unchanged; merged commit's second parent == expected; fix-round F-n commit is expected; Approved with an unaccepted step → Error; `RecordAttemptCommitAsync` on a requeued attempt throws. Drop the pre-receive-hook ordering test.

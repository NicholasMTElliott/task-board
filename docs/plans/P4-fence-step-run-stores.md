# P4-fence: step and run stores under the claim fence

Closes the local half of P4-5 amendment B1 ("Pre-existing gap, both transports"). No HTTP, no remote worker.

## The gap

`CardClaimGuard` sets a `ClaimFence` for the run, and the board client, card events, sections and questions already refuse writes once the claim is gone. The step store and run store did not: `PgStepStore.StartAttempt`, `RecordAttemptResult`, `RecordCheck`, `AddEvidence`, `Present`, `FailAttempt`, `Requeue` and the worker's auto-accept took bare attempt ids, and `PgRunStore` took bare run ids. A stale local worker (claim taken over, lease expired, or the owner moved the card) could still write attempt, evidence and run rows. Four step writes (`RecordAttemptResult`, `RecordCheck`, `AddEvidence`, `Present`) also had no status guard, so a decided attempt could be changed.

## The rule

When a `ClaimFence` is active, each write below runs in one transaction (`FencedScope`):

1. Lock the fenced card row with `CardLock.LockAsync`: same token, `claim_expires_utc > clock_timestamp()`, `claimed_column = column_name`. Else `ClaimLostException`, nothing written. Card row first, as everywhere else.
2. Check the chain from the id to the card: attempt, step, card. The card must be the fenced card, else `InvalidOperationException`.
3. Where it applies, the attempt must be the card's current attempt of a live (not stale) step and still `running` or `verifying`.
4. Write, commit.

With no fence (owner and API paths, store tests) nothing is locked or checked, as before. The status guards on the four writes apply either way.

Card ids are global, so card to project needs no extra check locally. Run lookups carry `project_id`; a run id of another project matches no row.

## What is fenced

| Store | Methods | Extra rule |
|---|---|---|
| `PgStepStore` | `StartAttemptAsync` | step belongs to the card, not stale, status `queued` |
| | `RecordAttemptCommitAsync`, `RecordAttemptResultAsync`, `RecordCheckAsync`, `AddEvidenceAsync`, `PresentAsync` | current attempt, `running\|verifying`; the UPDATE/INSERT also carries the status guard (0 rows throws `InvalidOperationException`) |
| | `FailAttemptAsync`, `RequeueAsync` | attempt belongs to the card; unfinished-only filter unchanged |
| | `AcceptAsync` / `RejectAsync` (`DecideAttemptAsync`) | under a fence the locked card must be the fenced card and the claim live; owner calls have no fence |
| | `ProposeContractAsync`, `AppendFixRoundAsync` | already fenced (unchanged) |
| `PgRunStore` | `CreateRunAsync`, `SaveStepResultAsync` (card id), `UpdateRunProgressAsync`, `CompleteRunAsync`, `UpdateRunEstimateAsync`, `UpdateRunSessionStartupMsAsync`, `UpdateCandidateEvaluationAsync`, `IncrementRateLimitEventsAsync`, `FlagWinnersRegressedForRunAsync`, `SetStateEntryShaAsync`, `UpdateStateEntryShaForCardStateAsync` | run's `card_id` (or the given card) must be the fenced card. A run id that does not exist in the project passes (its write changes no row). The two best-effort methods no longer swallow cancellation, so a lost claim is not hidden |

Reads, `SetApprovalModeAsync` and `SetContractStatusAsync` (owner side) are not fenced.

`StepLoopRunner` already treats `ClaimLostException` as a stop (no requeue, no fail). Its cleanup calls (`FailAttempt`, `Requeue`) now throw it from inside a catch when the claim is gone; that ends the run, which is the intended outcome.

## Not done here

- No `clientOpId` idempotency and no `/worker/v1` routes (P4-5 slice 4).
- Run-store writes for a run that no longer exists are not refused.

## Proofs

`StepRunStoreFenceTests` (real scratch DB):

- Stale worker (taken over, expired, owner-moved) cannot run each of commit, result, check, evidence, present, fail, requeue, accept, start-attempt, nor any run-store write; a before/after row snapshot is unchanged.
- The live holder runs a whole attempt and a whole run.
- An attempt, step or run of another card is refused with nothing written.
- A presented attempt is immutable (commit, result, check, evidence, present refused, with and without a fence); a non-queued step cannot start an attempt.
- No fence: unchanged behaviour.
- Existing `StepLoopRunnerTests`, `CardClaimGuardTests`, `OwnerDecisionTests`, `StepMergeGuardTests`, `KillWorkerProofTests` still pass.

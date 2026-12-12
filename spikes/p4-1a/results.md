# P4-1a slice 0: kill a worker mid-step (proof on today's mainline)

Date: 2026-12-12. Base: origin/mainline 1e9de85. Test: `lambda/tests/TaskBoard.Worker.Tests/Processing/KillWorkerProofTests.cs`.

## Verdict

**The Roadmap exit row "kill a worker mid-step and the job resumes" is met on today's code, for one host.** No product code changed.
A worker that is killed or frozen mid-step is replaced by the other worker when the 2-minute lease ends. The job finishes with
one accepted attempt, one commit per step and no writes from the dead or stale worker.

Two gaps showed up. Neither stops the job from resuming.

1. **Stub-mode workers have no container reaper.** `IContainerReaper` is registered only in Docker mode (`Program.cs`). In the process test
   A's check container (`aiboard-chk-*`, sleeping 600 s) was still running when B took over and when B finished. Docker mode is covered by
   the in-process real-Docker test below (the dead worker's container is gone before the new run body starts), but no test runs the
   whole worker in Docker mode (it needs the owner's egress proxy and model gateway).
2. **A dead `agent_run` leaves no trace.** The `agent_run` row is written when the run completes. After A was killed there were 0 rows for
   it; B's run is the only one (`agent_run rows: 1, never closed: 0`). Anything that wants to show "worker lost mid-run" (the P4-1a
   registry) cannot read it from `agent_run`.

## What the test does

Opt-in: `AIBOARD_TEST_KILL_PROOF=1` (header of the test file lists the rest: scratch DB `aiboard_p41`, Docker with
`aiboard-agent-sandbox:latest`, git, Windows for the suspend case).

Per scenario: two real `aiboard --mode polling` processes (built binary, stub agent) for one throwaway project on the scratch DB, one
temp repo with a bare `origin`, one shared worktree folder. B is started after A holds the card. The three scenarios run in parallel
inside one test (about 2.5 minutes in total, because the lease is fixed at 2 minutes).

| Scenario | Mid-step point | Fault |
|---|---|---|
| step-loop/kill | A's attempt is `verifying`: commit saved and pushed, check running in a real container | `Process.Kill(entireProcessTree)` |
| agent-run/kill | design `agent_run`: claim live, worktree created, image download (a loopback server that never answers) pending | same |
| step-loop/suspend | same as step-loop/kill | `NtSuspendProcess` on A, resumed after B finished |

A second test runs in process with real Docker and a 4 s lease: A claims and dies, a real container named like an agent run exists,
B's `CardClaimGuard` (with the real `DockerContainerReaper`) takes over.

## Assertions (all hold)

- B takes the card over within lease + idle wait + margin (152 s budget); B's log has `took over from <A's name>, whose lease ran out`.
- Step loop: B logs the unfinished attempt and re-queues it. Step 1 has attempt #1 `failed` (A's commit) and attempt #2 `accepted`;
  every step has exactly one accepted attempt. The card ends in `Tested` (the stub review adds one fix step, F-1, also accepted once).
- Git (read from the bare origin): `Step 1:` appears once on the card branch, no duplicate subjects, and A's attempt commit is not on the
  branch.
- Agent run: one `COMPLETE` `create_design` step result, one `design` section, card in `Designed`. The image server saw exactly 2
  requests (A's unanswered one and B's).
- Suspend: after A wakes it logs `the claim was lost; cancelling this run` and `run stopped because another worker took the card`.
  A snapshot of the card column, every attempt (id, number, status, commit, check status), origin branch tip, `card_event` count and
  `board_comment` count is identical before and after A wakes. B's result stands. A removes its own check container on cancel.
- Reaper (real Docker): the old container is gone in the run body (283 ms after the takeover began), takeover logged.

## Timings (seconds)

Kill (or suspend) came about 1 to 2 s after A's claim, so the last renewal was fresh. Resume time is therefore close to the lease,
the worst case. A kill just before a renewal (every 40 s) would resume 40 s sooner (about 80 s).

| Run | step-loop/kill: takeover / Tested | agent-run/kill: takeover / Designed | step-loop/suspend: takeover / Tested |
|---|---|---|---|
| 2 | 119.6 / 124.3 | 120.7 / 121.2 | 119.6 / 124.3 |
| 3 | 119.5 / 124.2 | 120.6 / 121.1 | 119.5 / 123.7 |
| 4 | 119.6 / 123.8 | 120.6 / 121.2 | 119.5 / 124.2 |

Times are from the kill. The step loop needs about 4.5 s after takeover (re-queue, new attempt with a real check container, then the review
round with a fix step). The design run needs about 0.5 s. Run 1 (before a test fix: the claim poll missed B's 1-second claim) gave the
same numbers for the two scenarios that finished (121.1 / 125.2). The three runs above are consecutive, all green.

## What this does not cover

- One host only. Cross-host reaping (W5) is not tested; it needs the registry.
- Stub agent. No real model call, no real agent container. The `agent_run` mid-point is before the executor starts, not inside it.
- Not tested: a kill between the git commit and the attempt-ref save, or inside the push. Those windows are narrow and are
  protected by the commit-before-push ordering (`RecordAttemptCommitAsync`), but this test does not hit them.
- Suspend uses `NtSuspendProcess` (Windows). A suspended Linux worker relies on the monotonic clock check in `ClaimLease`
  (W3's open question); `Stopwatch` kept counting while the process was frozen here, which is what made A cancel itself on wake.
- A DB outage during a run is not tested (that is the 1b lease-length question).
- Existing fake-Docker and fake-clock coverage of the same code: `CardClaimGuardTests` (takeover, stuck renewal, stale worker refused),
  `ContainerReaperTests`.

## Effect on the Phase 4 plan

- P4-1a can drop "make the kill case work": it already works. Its registry work stays, but a heartbeat is not needed for resume
  (W1 holds: the lease alone does it).
- The registry cannot rely on `agent_run` for lost runs (gap 2). A worker row with `claimed_worker_id` on the card is the source.
- Decide whether a stub-mode (or any non-Docker) worker needs a reaper for step-check containers. In Docker mode it has one.
- 1b (lease length) is the only lever on resume time: about 120 s today, about 60 s with a 60 s lease.
- The plan copy is on `plan/p3-6-slot-networks`, not mainline, so it is not edited here.

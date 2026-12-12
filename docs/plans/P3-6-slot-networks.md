# P3-6: agents can't reach each other (slot networks)

Status: plan, 2026-12-12 (overnight). It was rewritten after the Fable plan review ("sound with changes"; finding 1 adopted: a fixed slot pool instead of creating a network per run). Closes the D21 accepted risk "agents on `aiboard-agents` can reach each other".

## Bottom line

- `docker-compose.yml` declares 16 **slot networks**, `aiboard-slot-01` … `aiboard-slot-16`:
  - `internal: true`, `enable_ipv6: false`;
  - each has an explicit /28 subnet from a reserved range, so none comes from Docker's default address pool;
  - `egress-proxy`, `model-gw` and `tool-gw` are attached to every slot, with their service names, so compose gives the aliases and restores them when a service is recreated.
- The worker leases one free slot per agent `docker run`, using a host file lock, and runs the container on it instead of `aiboard-agents`.
  - One agent per slot at a time, so two agents never share a network.
  - No free slot = wait and retry, like a rate limit. That is the cap.
- `aiboard-agents` stays as the services' home network and for the checks. No agent container joins it any more.
- No network is created or removed at run time, and the live services are never connected or disconnected by the worker.

## Facts this plan relies on

- **Where agents start:** agent containers start only in the three Docker executors' `ExecuteAsync`. Candidates, evaluators, the gate, optional steps, the merge resolver and the step loop all go through them. `StepCheckRunner` and the perf-volume init use `--network none` and are unchanged.
- **The profile:** `AgentRunProfile.Build` adds `--network aiboard-agents --dns 192.0.2.1`. The dead upstream blocks outside names; Docker's embedded DNS (127.0.0.11) works on any user-defined network, internal ones included.
- **Bindings:** squid binds `http_port 3128` on all interfaces and both gateways bind `0.0.0.0:8080`, so they serve on every attached network. `HTTPS_PROXY`/`NO_PROXY` keep the same names.
- **Recreates:** compose attaches a recreated service to all its declared networks. `egress-proxy.ps1 up` recreates services on policy, secret or image changes.
- **Address pool:** a stock daemon has about 30 networks in its default pool, and this host already uses several. Explicit subnets avoid it.

## Spike notes (2026-12-12, owner's PC, read-only `docker network inspect`)

- **172.16.0.0/12 is nearly used up.** 172.17–172.30 are all taken: bridge, weatherdelta, llm-net, comfy-edit-chat, t2335z, ac7, tech-tree, local-llm, egress, agents, task-board default/edge, tools, reader-egress. Only 172.31/16 is left before Docker falls back to 192.168.x /20s. Creating a network per run would soon exhaust the pool; explicit slot subnets are required.
- **Also in use:** 10.89.7.0/24 (wordiddle-net) and 10.89.8.0/24 (h3mg-net).
- **Proposed slot range:** `10.213.0.0/24` as 16 × /28 (`10.213.0.0/28` … `10.213.0.240/28`). Each /28 has 14 usable addresses: the agent, three services and the gateway. Re-check the CI runner in slice 0.

## Design

1. **Compose.**
   - 16 networks `slot01`…`slot16` (`name: aiboard-slot-NN`, `internal: true`, `enable_ipv6: false`, `ipam.config[0].subnet` = a /28 from a reserved /24).
   - Pick the /24 in the spike, after listing every subnet in use on the host and on the CI runner, so it overlaps nothing.
   - The three services list all 16 slots.
   - `egress-proxy.ps1 up` creates them through compose, as it does today for `agents`, and refuses to continue if a slot name exists with a different subnet or without the `internal` flag.
   - Changing the slot count needs `egress-proxy.ps1 up`.
2. **`NetworkSlots`** (new, `Clients/NetworkSlots.cs`).
   - `LeaseAsync(ct)`: tries `%LOCALAPPDATA%\aiboard\net-slots\NN.lock`, opened with `FileShare.None` and `DeleteOnClose` off, in a random start order.
     - The OS releases the lock on a crash, and it works across several workers on one host.
     - Under the lock, one `docker network inspect aiboard-slot-NN --format "{{.Internal}} {{.EnableIPv6}} {{range .Containers}}{{.Name}} {{end}}"`:
       - it must be internal, IPv6 off, with only the three service containers attached (or fewer: model-gw/tool-gw may be absent);
       - an `aiboard-run|cdx|cq` container of THIS project left over → `docker rm -f` it, logged, then use the slot;
       - another project's or an unknown container → skip the slot.
     - All 16 busy → wait 5 s and retry, up to `DockerAgents:SlotWaitSeconds` (default 600), then `EgressUnavailableException` (the card stays).
   - The lease holds until the container is removed. It is released in an outer `finally`, AFTER `StopAndRemoveContainerAsync` on the timeout and cancel paths.
   - `AgentRunProfile.Build(…, network)` takes the slot name.
   - A test seam for the lock dir and the slot names.
3. **`EgressCheck`.**
   - Keep the `aiboard-agents` checks.
   - Add: the slot networks exist (one `docker network ls --filter name=aiboard-slot-` per run), and the proxy is attached to all of them. The model gateway and the tool gateway are checked only when that run needs them (by kind and by tools).
   - Its slot `inspect` result comes from the lease.
4. **Update every name:**
   - `CliFailureHintDetector` ("network aiboard-agents not found");
   - the `Program.cs` startup log lines;
   - the `StartupConfigValidator` messages;
   - `ValidationRunner`;
   - the test fixtures that `network connect` a throwaway gateway or proxy to `aiboard-agents`: `AgentIsolationTests` and the P3-4 `RedTeamTests`/`ToolStackTests`. Give those fixtures their own slot-like test networks; never lease the owner's slots in tests.
5. **Docs:** DockerSandbox (network section), systemPatterns (Agent isolation), techContext (egress proxy line), a D21 note, and close the Roadmap Phase 3 follow-up.

## Proof

New `AgentIsolationTests` row, on its own throwaway proxy, services and two test slots:
- Two agent containers run at once through the executors' real argument lists.
- **Raw TCP probes** (`bash /dev/tcp`, never curl: `HTTP_PROXY` would send curl to squid) from A to B's real IP (from `docker inspect`), B's container name and B's short id. All refuse or time out. The test tells "refused or timed out" apart from "the probe tool failed".
- **Positive control 1:** B's listener answers B on its own IP.
- **Positive control 2:** a third container on B's slot connects to B.
- A and B each reach the proxy and the model gateway by name.
- **Proxy relay:** A asks the proxy for `POST http://<B ip>:<port>/v1/messages` and `CONNECT <B ip>:443` → 403.
- After the runs, the lock files are free and the services' network lists equal the baseline.
- A run killed by a timeout releases its slot.
- 8 parallel leases from two processes never share a slot.

Unit tests: lease, busy slot, leftover reap, foreign container skipped, wait and timeout, release order.

`RedTeamTests` row 15 adds "another agent's container is unreachable", using the same raw TCP method.

## Slices

| # | Slice | Proof |
|---|---|---|
| 0 | Spike: list the subnets in use (host + CI); pick the /24; check compose with 16 slot networks on three services (up time, recreate keeps all attachments); `docker network inspect` time | `spikes/p3-6/spike.md` |
| 1 | Compose slots + `egress-proxy.ps1` checks | script test in CI (slots exist, internal, subnets) |
| 2 | `NetworkSlots` + profile + executors + EgressCheck + names | unit tests |
| 3 | Isolation rows + fixtures + docs | the new AgentIsolationTests row; RedTeam row 15 |

## Risks

- **tool-gw is on every slot,** reachable by any agent. That is the same as today (it is token-gated per run).
- **The file lock fails once workers run in containers** (Phase 4). Replace it with a Postgres advisory lock then.
- **More than 16 concurrent agent containers on one host wait.** The Claude concurrency cap is 2 by default, so 16 is ample.
- **The owner's live services gain 16 network attachments** at the next `egress-proxy.ps1 up`. It recreates the proxy and gateways, a short outage for agent runs, so run it while no agent containers are up.

## As built (2026-12-12)

Spike: `spikes/p3-6/spike.md` (10.213.0.0/24 free on the host; compose with 16 slots, recreate and isolation observed).

- **Compose and script.** `x-slots` anchor and 16 slot networks in `docker-compose.yml`; `egress-proxy`, `model-gw`, `tool-gw` list all of them. `egress-proxy.ps1` has `Test-SlotNetworks` (refuses a wrong existing slot, requires all 16 after compose), checks each service's attachments, and `status` prints the count. CI asserts internal, no IPv6, subnet, attachments and the `model-gw` alias for every slot; this is also where an overlapping runner subnet would show.
- **Worker.** `NetworkSlots`/`INetworkSlots` (`Clients/NetworkSlots.cs`), `AgentRunProfile.Build(…, network)`, the three executors lease around the whole run body, `EgressCheck(slotNames:)`, `DockerAgents:SlotWaitSeconds` (validated), renamed messages and log lines.
- **Tests.** `NetworkSlotsTests`, `EgressCheckSlotsTests`, compose lint, `AgentIsolationSlotTests` (two real agents, raw TCP probes, controls, proxy relay refusal, services' networks unchanged, executor lease released), `RedTeamTests` check 18, and the tool-stack fixtures now run agents on two test slots (`TestSlotNetworks`, 10.214.x.x, `aiboard-test-*`).

Review fixes (2026-12-12): `AgentRunProfile.Build` takes the network as a required argument; the executors refuse to run without `INetworkSlots` (test seam: `AgentRunProfile.AllowUnleasedForTests`, ctor `allowUnleased`; an argument list built without a lease names the nonexistent `aiboard-unleased`); `EgressCheck` requires `slotNames`; Docker-mode startup resolves `INetworkSlots`; egress policy version 3; `egress-proxy.ps1` refuses a needed recreate while agents run (`-Force` overrides), `reconfigure` recreates on missing slots, `status` checks gateway slots; lock folder write probe; CI asserts all three service aliases. L4 (a container created after its `docker run` was killed) is accepted: the next lessee of that slot removes the leftover under the lock.

Deviations: no `docker network ls` per run (the proxy being attached to all slots proves they exist); the two-process lease test is two `NetworkSlots` instances in one process; the red-team row is id 18 (15 was taken); the lease-held-during-stop assertion became "held while the container runs" because the Codex executor's stop cleanup does not go through the injected runner.

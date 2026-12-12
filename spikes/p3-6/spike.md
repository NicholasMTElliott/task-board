# P3-6 slice 0 spike: slot networks (2026-12-12)

Owner's PC, Docker 29.10.1. Read-only `docker network ls/inspect` plus a throwaway compose project `p36spike` (own container names, own networks `p36spike-slot-NN` on 10.214.0.0/24; removed afterwards). Nothing of the owner's live stack was touched.

## Subnets in use (host)

172.17 to 172.30 /16 are all taken (bridge, weatherdelta, llm-net, comfy-edit-chat, t2335z, ac7, tech-tree, local-llm, egress, agents, task-board default/edge, tools, reader-egress). Also 10.89.7.0/24 (wordiddle-net) and 10.89.8.0/24 (h3mg-net). WSL/Hyper-V adapters: 192.168.1.170, 172.19.208.1.

**10.213.0.0/24 is free on the host.** It is the slot range: 16 x /28, `10.213.0.0/28` to `10.213.0.240/28`.

CI runner: unknown. The `board-image`/`build-and-test` jobs run `scripts/egress-proxy.ps1 up`, which now creates the 16 slots through compose and fails when the range is taken, so the first CI run answers it.

## Compose with 16 slot networks on three services

- Merge key (`<<: *slots`) in a service's `networks:` mapping works; the service ends up on 16 slots plus its home network (17 networks).
- Each slot has the service-name alias next to the container name (`["p36spike-model","s-model"]`), so `model-gw`, `egress-proxy` and `tool-gw` resolve on every slot.
- `up -d` of three services on 17 networks: a few seconds. `down`: 11 s (removes 17 networks).
- `up -d --force-recreate s-model`: 6.3 s; the recreated container is again on all 17 networks, aliases intact. So a service recreate keeps the slot attachments.
- `docker network inspect <slot> --format ...`: 0.19 s.

## Isolation observed

Two plain containers on different slots (A on slot 01, B on slot 02):
- A resolves the service alias (`s-model` to 10.214.0.3) but not B's container name (empty answer).
- A's raw TCP connect to B's IP fails at once with "Network is unreachable" (a /28 on an internal network has no route to another slot's subnet).

## Decisions

- Slot count 16, subnet 10.213.0.0/24, as in the plan.
- Compose uses one YAML anchor for the 16 slot attachments (`x-slots`), shared by the three services.

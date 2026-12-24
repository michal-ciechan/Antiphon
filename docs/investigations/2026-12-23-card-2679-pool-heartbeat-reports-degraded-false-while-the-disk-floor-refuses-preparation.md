# CARD-2679 · Pool heartbeat reports degraded=false while the disk floor refuses preparation

**Confirmed on 2026-12-23. Keep open for Plan.** At `origin/master` `bea6d9125caaa53e53e1eae2f274ba345ad8acec`, lease admission checks disk space when any quarantine is open. The heartbeat reports only the count check. CARD-2440 introduced that summary in `b1962489d32a80012797a25ca3c41a211cccfd05`. CARD-2541 added the floor in `766366ec2e679b3f69209aa651cbedd4e6ee6619` and explicitly recorded the visibility gap (`docs/superpowers/plans/2026-12-20-card-2541-quarantine-auto-release-plan.md:264–265`). No superseding fix landed.

## Incident reconstruction

Debug `ceb2b013`, session `4cbe0b27-c52a-4781-a54b-bc933cd7b833`. Numbers below refer to `GET /api/sessions/{id}/transcript?since=0` sequences. Times are UTC.

| Time | Stored evidence |
|---|---|
| 07:39:19–07:49:08 | #61 records five consecutive `workspace_slot_pool_degraded` failures for `d7721f96` at server log lines 41440, 41468, 41602, 41750 and 42053. Each followed a disk warning by 264–573 ms in `/state/runner-logs/session-runner-20261223.log:21413,21438,21502,21568,21679` (#16, #28). All five show eight open directories. |
| 07:44:52 | Attempt four had 89,638,514,688 B free on a 968,012,517,376 B volume (#16). The floor was 96,801,251,737 B. The shortfall was **7,162,737,049 B**. |
| 07:47:16 | Between attempts four and five, #13–14 show server2 in `GET /api/session-runners` with `{"openQuarantines":8,"maxQuarantinedDirectories":100,"degraded":false}`. The eight open ledger rows sum to 226,172,184,504 B. |
| 07:58:06 | #66 shows 5/100, 131,669,401,636 B quarantined, 157,179,117,568 B free and the same false flag. The task leased at 07:57:57 and dispatched at 07:58:00. |

The runner warnings omit task IDs, so the pairing uses timestamps. The catalogue reads sample the stall and recovery. They cannot establish the exact payload of every heartbeat.

## Why the readings diverge

1. In `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs:186–201,281–300,310–316,404`, exact replay precedes admission. New leases check on entry and again under the reservation lock. Both `open > limit` and `open > 0 && free < max(20 GiB, total / 10)` refuse with the same code. At 8/100 only the second condition held. The server records a hold and backs off (`server/Application/Services/RemoteWorkspacePreparer.cs:337–368`).
2. Under `src/Antiphon.SessionRunner/`, `RunnerWorkspaceSlotLedger.cs:150–151,173–185,289–293` caches counts at startup and after successful writes. Disk changes alone leave this snapshot unchanged. `PhoneHomeCommandDispatcher.cs:176–184` and `PhoneHomeConnectionService.cs:501–510` send it separately from host stats. Ledger bytes are estimates taken at quarantine time, possibly partial or zero (`RunnerWorkspaceSlotPool.cs:1655–1675`, `WorkspaceSlotSeams.cs:341–363`).
3. The shared `WorkspaceSlotPoolSummary.Degraded` getter evaluates only `open > limit` (`src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:265–267,283–284`). The server deserializes that type and exposes the current eligible sample (`server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs:642–650`, `PhoneHomeRunnerDirectory.cs:995–1006`). A wire boolean alone cannot override the getter.
4. Under `server/Application/Services/`, the catalogue and pipeline pass it through (`SessionRunnerCatalogue.cs:143`, `AgentTaskPipelineStatusService.cs:243–245,271`). False suppresses the pool warning (`AttentionService.Alarms.cs:25–34`). The panel displays counts (`client/src/features/orchestrator/PipelineStagesPanel.tsx:74–81`). The cold-reset CLI also uses this flag for its exit status (`scripts/lib/Antiphon.Nightly/WorkspaceSlots.cs:276–296`).

The card mentions `/api/session-runners/server2/slots`. That route inventories seats only (`server/Application/Dtos/RunnerSlotDtos.cs:11–30`). Live reads found no pool field on either `/slots` or `/status`.

## Verification evidence

| Existing test file | What it establishes by inspection |
|---|---|
| `tests/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests.cs:33–36,320–400` | Count boundary, low disk with and without open rows, equality at the floor, replacement and replay. |
| `tests/Antiphon.Tests/Application/C2440WorkspacePoolVisibilityTests.cs:31–45,123–131,146–186` | Checks exactly three pool fields. A separate admission pool uses fake low disk and restores free space before the dispatcher sends. No heartbeat observes the refusal. |
| Same file, lines 206–264, 307–360 | Catalogue, pipeline, epoch expiry and attention use synthetic count-only samples. The card's below-floor reason and byte values have no witness here. |

**Activation.** At 10:18 UTC `/api/version` and server2 `/status` both reported `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`, with the same checks at `RunnerWorkspaceSlotPool.cs:281–300,403` and `PhoneHomeContracts.cs:264–267`. Both processes reference the contract (`src/Antiphon.SessionRunner/Antiphon.SessionRunner.csproj:41`, `server/Antiphon.Server.csproj:161`). Full visibility requires a server restart and staged server2 runner rollout once the release candidate includes the change. This report requires neither (`docs/orchestration-loop.md:433–452`, `docs/docker-stack.md:3–10`).

## Not done, noted

Report the existing disk refusal and recovery through the pool heartbeat and runner view with reason, free bytes, floor, recorded open-quarantine bytes and count, preserving admission policy.

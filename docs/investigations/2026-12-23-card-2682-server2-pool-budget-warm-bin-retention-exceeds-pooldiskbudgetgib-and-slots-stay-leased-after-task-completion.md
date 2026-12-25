# CARD-2682 · Server2 pool budget, warm bin retention and late slot release

**Confirmed on 2026-12-23.** All 14 server2 workspaces were occupied. After their tasks finished, pending desktop sync kept them leased. The server recorded 98.2% of the combined completion-to-release time before sync became Ready. With no Free slot, dispatch needed overflow. The 200 GiB budget applies only when creating overflow, so normal builds and warm reuse had already taken the pool far past it. Dispatch recovered as existing slots became Free, before the separate cleanup of `/tmp`.

All times are UTC on December 23. Line numbers use `origin/master` at `eaa2fd9feecd1dcdd0bcecc27ec62e414ebf68a1` unless marked otherwise. Recovery transcript #95 and `GET /api/session-runners/server2/status` at 18:59 identify runner `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`. The desktop's post-restart `GET /api/version` reported `ba296189a7474b67865caabbe439722dfc591226`. Its incident build is unverified. Both revisions and master retain the Pending gate, retry intervals and overflow calculation.

## What held the workspaces

I joined `/work/workspace-slots/ledger.json` settlements to `GET /api/agent-tasks/{id}` by full task ID, slot and generation. All 14 show `WorkspaceSlotLeased`, Succeeded on attempt 1, Stopped session, `progressEvidence.remoteSync` Pending with `runner_sync_lease_busy`, Ready debt with matching observed, source and confirmed SHA, and a `released` receipt. Times truncate to seconds. The last column uses unrounded `workspaceSlot.releasedAt − syncDebt.sourceReadyAt`. The receipt itself has no time.

| Task | Slot/gen | Leased | Completed | Session ended | Attempts | Ready | Release recorded | After Ready (s) |
|---|---|---|---|---|---:|---|---|---:|
| 696780dd | ws-32/4 | 14:17:34 | 14:50:58 | 14:51:20 | 4 | 15:01:11 | 15:01:27 | 15.7 |
| 551af22e | ws-29/22 | 13:56:58 | 14:42:04 | 14:42:41 | 6 | 15:04:15 | 15:04:36 | 20.9 |
| 3eb1d95a | ws-33/3 | 14:23:10 | 14:44:38 | 14:44:52 | 6 | 15:06:11 | 15:06:51 | 39.8 |
| 32f092e4 | ws-16/139 | 13:28:04 | 13:50:13 | 13:50:31 | 16 | 15:06:49 | 15:07:57 | 67.9 |
| 207159fd | ws-26/49 | 12:47:25 | 13:57:00 | 13:57:23 | 15 | 15:07:55 | 15:08:05 | 9.6 |
| 163cf89b | ws-34/1 | 14:34:38 | 14:51:20 | 14:51:35 | 5 | 15:07:21 | 15:08:13 | 51.9 |
| 24d78dda | ws-06/520 | 13:17:30 | 14:18:12 | 14:18:28 | 11 | 15:08:14 | 15:09:22 | 68.1 |
| e305c82b | ws-35/1 | 14:35:59 | 14:51:36 | 14:51:48 | 5 | 15:08:50 | 15:09:33 | 43.9 |
| 1f906c16 | ws-12/161 | 13:42:03 | 13:57:42 | 13:57:57 | 15 | 15:10:15 | 15:10:40 | 25.4 |
| e6d112fa | ws-25/71 | 13:53:28 | 14:12:53 | 14:13:22 | 12 | 15:09:16 | 15:10:47 | 90.5 |
| 5de78577 | ws-30/13 | 14:09:03 | 14:22:57 | 14:23:18 | 10 | 15:09:49 | 15:11:06 | 77.4 |
| af7e380c | ws-21/118 | 13:23:20 | 13:46:37 | 13:47:13 | 17 | 15:10:51 | 15:12:15 | 83.5 |
| 64f1d28a | ws-28/33 | 13:55:14 | 14:09:41 | 14:10:07 | 13 | 15:11:24 | 15:12:28 | 63.5 |
| 85c75390 | ws-31/10 | 14:35:14 | 14:49:45 | 14:50:12 | 7 | 15:16:43 | 15:17:40 | 56.6 |

Eleven had completed by the first refusal. From 14:51:49 until the first recovery at 15:01:11 all 14 sessions had ended and all 14 debts still awaited confirmation. Across the rows, 38,008.65 of 38,723.35 slot-seconds elapsed between completion and Ready.

### The 71 minutes on ws-26

- Task `207159fd-e5d8-4465-bb1a-9332787fa15d` completed at 13:57:00.076736 with a simultaneous pending-sync Warning. The observed tip equalled its base `95bba0b43df923f75d8920bf5df1f9eb0e8c66f5`, with `mirrorDirty=false` and `sourceDescends=true`. The latter distinguishes the failed worktree-settlement lease acquisition from an unfetched observation in `server/Application/Services/RemoteWorkspaceService.cs:1004-1008,1025-1043`. Six of the 14 source SHAs equalled their respective worktree bases.
- `/state/runner-logs/session-runner-20261223.log:38404` records `KillGeneration` with `outcome=killed` at 13:57:23.585 for session `02da2b28-4078-4362-b11f-5cd2d92d98eb`. The server recorded session end at 13:57:23.830830.
- Debt `6a3eafea-5035-4580-84d4-4f9cc3ffb7cf` reached `settlement_sync_ready` at 15:07:55.552663 after 15 attempts. That accounts for 70m55.476s. Release followed at 15:08:05.111413, **9.559s later**. Ledger settlement `server2 / ws-26 / 49` confirms release. Runner log line 41981 records a contemporaneous `WorkspaceSlotRelease` ending at 15:08:04.908 with 0 ms wait and 7,173 ms hold. That timing line lacks a task ID.

### Why completion did not free the directory

The server commits eligible Pending debt with settlement, due immediately with zero attempts (`server/Application/Services/SettlementSyncDebtPolicy.cs:33-41,122-131`, `AgentTaskReplyService.cs:1530-1560`). Pending debt vetoes release even after a session stops. The worker also checks terminal status, pending kills and live follow-ups. It clears the remote path on release and waits a minute between passes (`WorkspaceSlotReleaseService.cs:48-62,79-84,337-356,365-382`, `server/Infrastructure/Data/WorkspaceSlotReleaseStore.cs:103-119`). CARD-2451 excludes Held debt. CARD-2549 leaves this automatic test intact.

Recovery still compares the remote path even though it calls sync with a recorded SHA and `inspectMirror: false`. Each admitted recovery makes one lease attempt per acquisition point and skips waiter registration (`server/Application/Services/RemoteWorkspaceService.cs:604-622,740-746,1151-1160`). The sweep processes up to 32 due debts serially. It paces each claim before Git and increments attempts on admission. A cancellation can leave an already paced row outstanding (`SettlementSyncRecoveryService.cs:95-125,204-212,249-258,311-334,393`, `server/Infrastructure/Data/SettlementSyncRecoveryStore.cs:12-17,31-53`).

The first 14 gaps before attempt 15 require **1 + 2 + 4 + 11 × 5 = 62 minutes** even with an immediate first attempt. The remaining 8m55s includes scheduling and work whose individual durations are unknown. Across all rows the same calculation gives 528 minutes of minimum spacing. The hourly recheck applies to Held rows (`SettlementSyncRecoveryService.cs:140-158`).

## Evidence of contention and its limits

Three master lands overlapped the delay (`landRequest.startedAt` through terminal event). Other tasks' Held events name the lease owner and acquisition time (`server/Application/Services/DispatchHoldDetails.cs:50-53`).

| Land owner | Running UTC | Witness task and time | Observed lease acquired |
|---|---|---|---|
| 77629a52 | 13:37:19–14:05:43 | 1f906c16 at 13:39:03 | 13:37:18 |
| 14ef2083 | 14:06:39–14:31:58 | 163cf89b at 14:31:11 | 14:22:32 |
| 2de94dcb | 14:35:19–14:59:48 | 28aa9d5b at 14:57:18 and eaae8b67 at 14:58:13 | 14:56:28 |

The lease also changed hands. At 14:33:49 task 85c75390 named 1375148b for `worktree-settlement`. At 15:04:09 eaae8b67 named 551af22e for that purpose. Land verification releases the handle but a live verification window rejects ordinary sync acquisition without a compatible preflight (`server/Application/Services/AgentTaskLandService.cs:769-799`, `server/Infrastructure/Git/RepositoryMutationLease.cs:42-68,86`, `RepositoryVerificationWindows.cs:71-81`).

**Inference.** Successive lands and competing settlements plausibly kept retries from succeeding. These samples do not prove continuous ownership or identify the obstacle on each retry. The debt store overwrites the reason on each saved result. A per-attempt timeline would need contemporaneous lease and verification-window logs correlated to the debt.

**Recovery transcript** means task 894dc502, `GET /api/sessions/8d0d2d8c-8304-4e88-a15d-805dba22df95/transcript?since=0`, by sequence. Desktop excerpts in #65 include seat inventory timeouts at 14:39:30 and 15:05:30. The release query reads stored session state and kill intents independently of that inventory. Sequence #67 shows 60-second settlement sync sweep cancellations at 14:26:02, 14:28:32, 14:42:01, 14:52:58, 14:54:14 and 15:02:34 before ws-26 became Ready. They could delay recovery, but the logs identify only the sweep (`server/Application/Services/AgentTaskDispatcher.cs:450,2372-2379`). They cannot establish which debt was interrupted or how many seconds they added.

## How the pool stopped dispatch

The five subsequent task histories show **12 Held events on four tasks** with `workspace_slot_unavailable: disk_budget`. The first was at 14:50:12.386369 and the last at 15:06:45.919439, logged at 15:06:46 in transcript #104. The fifth task had a separate lease hold. Each reused the next generation of a released slot.

| Task | Disk holds | New lease | Leased UTC | Dispatched UTC |
|---|---:|---|---|---|
| 4e405814 | 4 | ws-32/5 | 15:01:56 | 15:03:58 |
| 28aa9d5b | 0 | ws-29/23 | 15:04:44 | 15:05:47 |
| a27cacdc | 3 | ws-33/4 | 15:07:04 | 15:07:10 |
| eaae8b67 | 1 | ws-16/140 | 15:08:07 | 15:08:11 |
| ba4766cb | 4 | ws-06/521 | 15:09:53 | 15:09:56 |

All five succeeded without a sync debt and recorded release 68–122 seconds after completion. The first dispatch resumed while other tasks were still being refused.

In `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs:79,281-299,313-338,370-375,404-414`, the target is capacity plus headroom (10 + 4). Free reuse and base creation bypass the overflow size test. With no Free slot at target, overflow requires both of the following.

- Available space at least `max(20 GiB, volume / 10) + 2 × 3 GiB`, here 96.15 GiB.
- Active directories including Free, plus open quarantines, plus 3 GiB at most 200 GiB. That leaves **197 GiB** for existing files.

Both overflow failures share `disk_budget`. A separate ordinary floor with open quarantines yields `workspace_slot_pool_degraded`. See deployed pool lines 281–299, 321–337 and 403–413, `PhoneHomeWorkspaceSlotSettings.cs:11-28`, `RunnerWorkspaceSlotLedger.cs:9-20` and `docs/docker-stack.md:1220-1228`.

Warm release retains ignored `bin`, `obj`, `node_modules` and client dist. Marking a slot Free leaves it in the measured pool. Scheduled resets require `ScheduledExecute`, observed false in #11 alongside the 200 GiB setting. See pool lines 801–838, 1250–1279 and 2527–2532, deployed lines 690 and 1154–1157, and `src/Antiphon.SessionRunner.Contracts/WorkspaceSlotContracts.cs:168-171,194-205`.

## Measured size and budget implications

Recovery #11 measured 111.92 GiB available on the shared 901.53 GiB volume at 15:15. Sequence #65 at 15:27 reported 339,819,889,740 logical bytes (**316.48 GiB**) and 301.80 GiB of allocated bin blocks. Of those, 114.93 GiB were created from 08:19 to 14:50 and survived the interval. Net growth is unknown. By 15:34 (#104), after task 894dc502 reclaimed 27.66 GiB from `/tmp` outside the pool, available space reached 140.74 GiB.

At 18:58:03–18:58:28 I walked all active and open paths from one ledger read, summing regular file lengths per entry and grouping by the first `bin`, `obj` or `node_modules` directory. The longest walk took 3.16s against the probe's 60s per root (`src/Antiphon.SessionRunner/WorkspaceSlotSeams.cs:337-363`). I counted 1,108,971 files, skipped 539 links and saw zero read errors. Available space moved from 115.19 to 115.88 GiB during the live scan.

| Ledger population | Logical bytes | GiB | bin GiB | obj GiB | node_modules GiB |
|---|---:|---:|---:|---:|---:|
| 14 active, all last reset warm | 326,449,164,400 | 304.03 | 289.69 | 4.14 | 5.60 |
| 2 open, ws-29-d2 and ws-12-d4 | 39,681,665,914 | 36.96 | 35.15 | 0.58 | 0.56 |
| Total | 366,130,830,314 | 340.99 | 324.84 | 4.72 | 6.16 |

- The Free slot ws-28-d3 still held 21.98 GiB under bin. Active bin accounted for 95.3% of active bytes. Debug alone held 272.31 GiB. Only ws-06-d14 also had Release, 16.74 GiB. Even excluding every active Release file leaves 324.24 GiB in the pool.
- The latest rehome and quarantine opening were at 07:32. The last new slot, ws-35, dates to 14:35:53. **249.26 GiB of active bin files alone** had birth, modification and inode change times all at or before 14:50:12. This surviving subset supports an over-budget pool at the first refusal. It cannot reconstruct the runner's exact count, path history, scan deadline or free space at each refusal. Either overflow check could emit the same code.
- At the two census sizes, the minimum whole-GiB budgets admitting one 3 GiB estimate were **320** and **344** respectively. The pool grew 24.50 GiB between scans. At 15:15 only 15.77 GiB of physical margin remained above the overflow minimum. A larger logical allowance does not reserve disk for builds or other users of the volume.
- At 200 GiB, one estimate and 36.96 GiB in quarantine leave 160.04 GiB for 14 roots, averaging 11.43 GiB each. Holding other contents constant leaves 145.70 GiB for active bin, **143.99 GiB below** the observed size. Reclaimable bytes on live slots are unknown.

## What the operator could see

Recovery #48 showed 2 open of 100 and `degraded=false` at 15:24. Sequence #104 showed a null pool after restart. The 18:59 server2 status and project pipeline omitted the field. Absence is unknown. The server records the bound on task Held events and logs the refusal (`server/Application/Services/RemoteWorkspacePreparer.cs:342-368`). The master heartbeat summary carries only quarantine counts and their comparison (`src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:265-284`). The catalogue passes it to the pipeline (`server/Application/Services/SessionRunnerCatalogue.cs:143`, `AgentTaskPipelineStatusService.cs:243-245,271`). CARD-2679's reviewed source `2bebef2f460a291d9b1d5ae8da94e2d1f8a3646b` adds free space and the ordinary floor there at lines 265–293. Neither version reports measured pool size versus budget or which overflow comparison failed.

## Not done, noted

Operator proposal for Plan — keep **200 GiB**, bound retained warm bin output against the pool budget at release, expose the failing overflow comparison and measured values in heartbeat and pipeline, and address Pending sync occupancy without losing recovery evidence.

# CARD-2696: Reuse a few worktrees on the desktop instead of one per task

Investigate task da4c5339, 2026-12-24, server2 runner mirror at master `ad3d2db134e56fc852d3485a0bb53d739b29a4b6`. The serving server was `ba296189a7474b67865caabbe439722dfc591226` (`GET /api/version`). Nothing was changed or deleted, and nothing was built or run.

Evidence used:
- `GET /api/session-runners`.
- `GET /api/agent-tasks?since=2026-11-20T00:00:00Z`: 4,291 rows, 4,198 of them with a `C:\Antiphon\worktrees\card-task-*` path. The raw JSON stays in the scratchpad and is not committed.
- One `GET /api/agent-tasks/{id}` for a server2 task created on 12-23.
- The code and documents cited below.

What I could not see: the desktop file system, desktop logs and the legacy-release tick rows. The preview route needs the operator token.

## Verdict

**Confirmed.** Reusable desktop worktrees are blocked by **missing server code plus one deliberate identity refusal**. No setting turns them on, and Windows itself is supported.

- **The identity refusal.** `WindowsSlotCheckout.DecideListed` returns `windows_runner_desktop` for runner id `desktop` even when that id is listed (`server/Application/Services/WindowsSlotCheckout.cs:47-49`; `docs/session-runtime-invariants.md:635`). Slots work for a *named* phone-home Windows runner (CARD-0824 S3), not for the built-in direct runner on :17204.
- **Direct tasks are never slot candidates.**
  - The dispatcher normalises the `desktop` alias to a null runner (`AgentTaskDispatcher.Admission.cs:235`).
  - `RemoteWorkspaceService.IsEligible` requires a non-null `RunnerId` (`RemoteWorkspaceService.cs:551-555`).
  - So `DelegationWorktreeService.CreateForTaskAsync` keeps creating `card-task-<id>` for every desktop task.
- **Half the product change has landed.** CARD-2140 (Review column) is the existing card for exactly this request. Its plan is `docs/superpowers/plans/2026-11-29-card-2140-desktop-direct-runner-slot-worktrees-plan.md`, recommending route A.
  - **S1, the runner transport, is on master:** `src/Antiphon.SessionRunner/DirectWorkspaceSlotRoutes.cs` (`DirectWorkspaceSlotHost`, `MapDirectWorkspaceSlots`) and `SessionRunnerHttpClient : IDirectWorkspaceSlotClient`. Commits run from `d8e988ba9d` to `36a34a47a5`, dated 2026-11-29/30.
  - **S2 (server admission and pinned baseline), S3 (settlement, late land, release by binding) and S4 (provisioning and runbook) are not built.** No Application-layer code calls `IDirectWorkspaceSlotClient`; the only reference is the DI registration at `server/Composition/AntiphonComposition.cs:640`.
- **The runner side is off by default.** `DirectWorkspaceSlots:Enabled=false` with an empty `Root` (`DirectWorkspaceSlotRoutes.cs:7-13, 128-141`). Live, the desktop runner advertises only `workspaceParkSourceModesV1` and no `workspaceSlotV1`; server2 advertises `workspaceSlotV1` at capacity 10.
- **Operator decisions on record.**
  - A-D-6 (2026-11-05): the desktop copies of *runner* tasks become ref-only, with no checkout.
  - S5-0 (2026-11-03) deferred slots for *desktop-run* tasks while they ran at 4 to 11 a day. Its reopen condition was "desktop registry above about 100", and 408 is far past it.
  - The 2026-11-29 operator request ("change the setting on desktop to be slot worktrees") became CARD-2140. That card records that it is not a setting.
  - The remaining decision is the CARD-2140 route (A recommended) and its activation. No operator decision is needed to *start* S2.

The second part is also confirmed: the 408 worktrees are the **48-hour floor times today's dispatch rate**, not a broken job.
- The desktop legacy release (CARD-0824 S4a / CARD-2672) is on and executing at the serving SHA.
- It only removes trees whose task finished at least 48 hours ago, and that floor is hard-coded (`WorktreeLegacyReleaseSettings.cs:67-68`).
- Desktop checkouts are now about 176 a day:
  - 140.7 runner copies, which ref-only would remove;
  - 35.3 desktop-run tasks, which build on the desktop.
- That leaves about 470 trees inside the floor at any moment. Pressure mode only speeds up the same eligible set.

## 1. What keeps reusable workspaces off the desktop

| Kind | Where | Status |
|---|---|---|
| Identity check (not a platform check) | `WindowsSlotCheckout.cs:47-49` refuses `desktop` | Deliberate (CARD-0824 S3, 11-19 plan) |
| Routing | `AgentTaskDispatcher.Admission.cs:235` (alias→null), `RemoteWorkspaceService.cs:551-555` | By design, direct tasks are not "remote" |
| Missing code | CARD-2140 S2 / S3 / S4 | Planned, not built |
| Runner setting | `DirectWorkspaceSlots:Enabled`, `Root` (desktop runner config) | Off by default; usable only after S2-S4 |
| Server settings | `Delegation:WindowsSlotRunnerIds` = [], `WindowsSlotRoles` = none | Apply only to named Windows runners, never to `desktop` |
| Operator decision | A-D-6 = ref-only for runner copies (11-05); slots for desktop-run tasks deferred (S5-0) | The deferral's reopen condition is now met |

## 2. Smallest safe first slice: two reusable desktop worktrees that keep bin/obj

This is CARD-2140 S2 and S3, scoped down. The runner pool, ledger and executor already exist for direct mode.
- **Scope.** Admit only `Investigate` (the plan's D-4 default) on the direct route, behind a new server setting that defaults off.
- **Pool size.** Run the direct pool at `TaskCapacity=2, Headroom=0, MaxOverflowSlots=0`. That is exactly two `ws-NN` trees, against the plan's four base slots. The settings are nested under `DirectWorkspaceSlots:Pool`; `RunnerWorkspaceSlotPool.Target` is capacity plus `max(0, Headroom)`.
- **Trade-off.** With headroom 0, a quarantined or lingering slot holds the queue instead of growing the pool.
- **Unchanged:** warm reset (bin/obj/node_modules kept, H-3/H-4), the CARD-2689 preservation check, and late land through the saved binding (plan D-3, D-7).

Cost from the plan: S2 135 min + S3 120 min + S4 100 min of Code, then Review and an rc. The S5 canary is 90 min of active handling. **About 1.5 to 2 pipeline days** to a first live slot.

**Disk.** A slot that built the full solution is 15 to 23 GB, per the card. Two slots plus a separate clone (255 MiB tracked today, 16,656 files) come to about **35 to 50 GB, bounded**. The direct pool's `PoolDiskBudgetGiB=32` and the 3 GiB slot estimate gate overflow only, because base creation bypasses that check (plan D-5). They are not a bound on two built slots.

### Code that can be shared, and what is Linux-only

| Area | Shared (portable) | Linux-only part | Windows equivalent today |
|---|---|---|---|
| Pool, ledger, executor, fence, nested repos | `RunnerWorkspaceSlotPool.cs` (2,940 lines), `RunnerWorkspaceSlotLedger.cs`, `RunnerWorkspaceSlotExecutor.cs`, `WorkspaceSlotFence.cs`, `WorkspaceSlotNestedRepositories.cs`, contracts in `Antiphon.SessionRunner.Contracts/WorkspaceSlotContracts.cs`, direct host `DirectWorkspaceSlotRoutes.cs` | n/a | Same code; direct mode already constructs the pool (`DirectWorkspaceSlotRoutes.cs:41-46`) |
| Holder probe | `IWorkspaceSlotProcessProbe` / `IWorkspaceHolderScan` (`WorkspaceSlotSeams.cs:22-56`) | `ProcWorkspaceSlotProcessProbe`: `/proc` plus the capability observer `/usr/local/lib/antiphon-workspace-holder-probe` (`WorkspaceSlotSeams.cs:83-130`) | `WindowsWorkspaceSlotProcessProbe`: process-cwd census plus Restart Manager `RmGetList` on at most 64 unopenable paths, query-only (`WindowsWorkspaceSlotProcessProbe.cs:1-35`). Chosen automatically (`RunnerWorkspaceSlotPool.cs:67-69`). Native witness `C0824WindowsSlotHolderTests.Rm_lock_defers_release` 1/1 (Custom 99c85c35) |
| Reset / clean / unlink | Keep-list policy `WorkspaceSlotResetPolicy` | `CheckOrCleanLinuxAsync`: status inventory, anchored no-follow unlink (`RunnerWorkspaceSlotPool.cs:1266-1280`) | `git clean` with `CleanArguments(cold)` (`:1268-1272`), plus `ClearRejectedIgnoredAsync` for nested bin/obj on a warm reset (`:910`) |
| Quarantine removal | Quarantine-in-place and re-home (H-2) | Protected removal (`:2101`) | **None:** returns `protected_removal_unsupported`, so a quarantined Windows slot stays on disk until an operator acts |
| Idle overflow retirement | Scheduled tick | `RetireIdleAsync` runs only on Linux (`:2571`) | **None** (moot with `MaxOverflowSlots=0`) |
| History-file read (CARD-2689) | Preservation check | `lstat` regular-file test (`:1540`) | Link test plus `File.Exists` (`:1540`) |
| Git fault seam | `Func<ProcessStartInfo, Process?>` starter plus `IInProcessGitStarter` (`RunnerWorkspaceService.cs:940-975`): portable | Many reset and fault witnesses are Linux-gated: Reset 2/45, Custody 2/40, Rehome 1/21, ProcessScan 3/3, NativeRehome 2/2 reference `NativeLinux` or `IsLinux` | Windows witnesses exist only for holders (4) and long paths (2) |
| Long paths | Slot git with `core.longpaths` | n/a | `C0824WindowsSlotLongPathTests` (2) |
| Disk probe | `PhysicalWorkspaceSlotDiskProbe` | n/a | `HeartbeatVolumeProbe` has a Windows branch (`WorkspaceSlotSeams.cs:343`) |

## 3. Desktop build times, from existing logs (no new runs)

| Build | Wall time | Source |
|---|---|---|
| Cold, `tests/Antiphon.Tests` closure (50 of 59 projects), `--no-restore`, desktop 4c/8t, maxcpucount 4 | **491 s (8 min 10 s)**, plus 11 s warm restore | `docs/investigations/2026-11-30-dev-loop-speed.md:42-52` |
| Warm, one-line server edit | **115 s** | same |
| Warm, one-line test edit | **231 s** (190 s without analysers) | same |
| Warm full `Antiphon.sln` (59 projects), land-verify generation, docs-only candidate | **524 s median** (454 to 757 s, n=24 decisions); code lands median verify 644 s | `docs/investigations/2026-11-20-land-phase-measurement.md:9-17` |
| Windows rc qualification prerequisite build (candidate checkout, likely cold) | **524.6 s** | `docs/investigations/2026-11-30-continuous-master-rc-impact-flow.md:36` |

Warm full-solution builds on the desktop are not much faster than cold ones today. Every wrapped Windows build is forced to `UseSharedCompilation=false`, `MSBUILDDISABLENODEREUSE=1` and no MSBuild server (`scripts/lib/BuildDriverEnvironment.cs:405-410`, cited in the dev-loop doc). A no-op warm floor on the desktop is **unmeasured**. The SHA-stamp doc says "Desktop floor UNKNOWN" (`2026-11-20-sha-stamp-recompiles.md:307`).

What a reusable slot saves per task:
- the 491 s cold build, replaced by a 115 to 231 s incremental build for a typical edit;
- the checkout of 16,656 files (10 to 40 s measured, S5-0 §1);
- 15 to 23 GB of new output per built task.

## 4. Scheduled clean-up today, and why it left 408

| Job | Covers the desktop? | State at the serving SHA |
|---|---|---|
| CARD-0459 `WorktreeResidue` (daily 10:00) | Inventory only | `Execute=false` (`server/appsettings.json`, `WorktreeResidue`) |
| CARD-1677 `RunnerWorktreeRetention` | **No:** runner mirrors on `Runners: ["server2"]` only; needs `workspaceRetentionV1`, which the desktop does not advertise | `Execute=false` (one-shot operator execute route) |
| CARD-0824 S4a / CARD-2672 `WorktreeLegacyRelease` (desktop `card-task-*`) | **Yes** | `Enabled=true`, `Execute=true`, `MinTerminalHours=48` (validator floor 48), every :15/:45. Budget 50, or 100 under desktop disk warning below 60 GiB (`DesktopLegacyReleasePolicyService.cs:146-154`). CARD-2672 and CARD-2639 are both ancestors of `ba296189a` |
| Build-output-only prune | **None exists** | `WorktreeCleanupSettings.DisposableIgnored` is used only inside guarded *whole-tree* removal |

The 408, reconstructed from the task table. Buckets are as of 2026-12-24 06:41Z (this task's dispatch time); rates are over 12-14 to 12-23.

| Class | Rate per day | Live | Finished under 24 h | Finished 24 to 48 h | Inside the 48 h floor |
|---|---:|---:|---:|---:|---:|
| Runner copies (server2 / server2-temp), a full checkout of about 0.25 GB each (12-10 census) | 140.7 | 4 | 229 | 173 | **406, about 100 GB** |
| Desktop-run tasks (345 of 353 `requiredPlatform=Windows`; 187 Custom, mostly rc cuts and Windows checkpoints) | 35.3 (Nov: 4 to 11) | 2 | 42 | 17 | **61, about 350 GB by difference** |

Notes on the table:
- **Runner copies still get a full checkout.** Ref-only is off: no task in the window has a ref-only path, and the sampled server2 task has `taskRefWorkspaceBindingId=null` and the event "Desktop worktree confirmed at the runner's pushed commit".
- **The count does not depend on held trees.** The table predicts about 470 trees inside the floor. The operator counted 408, which fits once landed trees removed by post-land cleanup and canceled tasks that never checked out are subtracted. No held-tree backlog is needed to explain the count.
- **Pressure mode cannot help.** It raises the per-tick budget for trees already 48 hours old (`:569-571`), while most of the bytes are younger than that.
- **The bytes are build output.** About 61 desktop-run trees account for about 350 GB. A tree is 0.25 GB of source or 15 to 23 GB once it has built the full solution.

### Smallest changes that keep C: above 60 GB, with sizes

C: was at 17 GB free, so at least 43 GB must come back and stay back.

| Option | Expected steady effect | Change size | Whose call |
|---|---|---|---|
| A. Turn on ref-only for runner copies: `Delegation:RefOnlyDesktop` `Enabled=true`, `RunnerIds=["server2","server2-temp"]`, role list. Code F1-F4 has landed; the settings are hot-reloadable (`RefOnlyDesktopSettings.cs`, `RefOnlyDesktopGate.cs`) | About **70 GB** back (140.7/day × 2 days × 0.25 GB). Also removes about 2.3 M desktop file creates and deletes a day. **Alone it is marginal against 60 GB.** | No code. A canary of about 1 to 2 h. CARD-0824 (11-14) keeps it off "until F1-F4 and acceptance pass"; acceptance is not evidenced | Orchestrator or operator activation |
| B. The card's interim: a 24 h build-output prune for finished desktop trees, deleting only `DisposableIgnored` content and keeping the source. It would reuse `WorktreeIgnoredContentClassifier` and the legacy job's existing holds (`Classify`, `:563-610`) | Removes the 24 to 48 h share of desktop-run output: **about 150 to 200 GB** at today's mix; more with a shorter age | New deletion path: TestDesign plus Code of about 3 to 4 h, plus Review. **About 1 pipeline day** | Plan, then the pipeline |
| C. Lower the 48 h whole-tree floor to 24 h | About **half of 450 GB** | One validator line plus a setting | **Operator:** 48 h is H-6's floor |
| D. CARD-2140 slots for desktop-run tasks | Desktop-run growth becomes **about 35 to 50 GB bounded** | Section 2: about 1.5 to 2 days plus rc | Pipeline; operator for activation |

On the numbers, **A plus B** keeps C: above 60 GB without changing the 48 h custody floor. **D** removes the cause for desktop-run tasks, and **A** removes it for runner copies.

## Remaining uncertainties

- **No fresh desktop inventory or latest tick rows.**
  - Not checked: whether any tree older than 48 h is still held (`retry_exhausted`, `report_missing`, `worktree_path_too_long`, the ten set-asides), and how the 448 GB splits by class.
  - Would resolve it: the operator preview (`POST /api/agent-tasks/worktree-residue/desktop-legacy-release/preview`) plus a read-only per-directory size census on the desktop.
- **Desktop-run bytes are a difference,** (448 − about 100) / 61, not a measurement.
- **The 0.25 GB per runner copy dates from 12-10.** The tracked tree is now 255 MiB, so it should be similar.
- **Other C: consumers are outside this card.** On 12-10: `C:\Antiphon\releases` 85.7 GB (rc checkouts and evidence) and land-verify generations 40.8 GB. CARD-2401 S4 expires abandoned land-verify builds; it is on master but not in the serving SHA.
- **Concurrency.** Peak concurrent desktop-run tasks between 12-14 and 12-23 was 5, against a catalogue capacity of 2. Why is unexplained (it may be standing or pinned tasks). A two-slot pool would hold the excess in the queue.
- **Unmeasured:** the desktop warm no-op floor and the Defender share of checkout and build.

## Not done, noted

Fix idea, not designed: activate ref-only after its canary (A), add the 24 h `DisposableIgnored`-only prune to the legacy job (B), and continue CARD-2140 S2-S4 for the two-slot pool (D).

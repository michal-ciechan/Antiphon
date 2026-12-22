# CARD-2639: desktop disk alarm and dispatch floor

Plan task 5d29813b, 2026-12-20. Base: `origin/master` at `31c2db190`. Verification is designed here
(see `## Verification design`), so the next stage is Code.

Simple scope (CARD-2590): the server already has a disk alarm and a dispatch hold for server2. It
leaves the desktop out on purpose. This card lets the desktop in, with the smallest changes that
make that safe. It adds no deletion of any kind.

## Repair on CARD-2290 (2026-12-22)

This amendment supersedes the historical design below where the two differ. The reviewed S1
was never on master. Carry the tests and design forward together. Keep the ledger's path and ID
limits, capture time, per-severity latches and broker settlement. A drive's latest fresh snapshot
alone determines its minimum free space. Never carry missing paths from earlier snapshots into it.
Use absolute floors for all three severities. Preserve the Linux percentage rules and retained holds.
After any attempted poll, a drive with no fresh reading has an open hold, one attention warning
and a log on transition. Before the first attempt it stays quiet. Desktop Worktree is the only
new admission gate. Shared and ReadOnly are the other current workspace modes.

Review 6005cd5c adds V-4 partial and missing-path recovery within five seconds, V-5 ReadOnly,
V-8 failed first poll, repeat and recovery, and V-10 end-to-end delivery. V-7 checks one Critical
observation before the ledger watermark can hide a duplicate. V-10 binds the shipped configuration,
poll, ledger identity, failed enqueue, provider restart and full digest at the isolated Slack recipient.
It also checks a second crossing during the same recipient's send window. Share one broker for
these transitions, one database template per assembly and one schema per scenario. Advance a fake
clock through all pressure changes. CP-4 through CP-7 cover the Final profile and matched path globs.
Their estimates are provisional pending the first Linux run. Inspect the TRX for every class.

## Recheck: the defect still exists on master

- `server/Application/Settings/WorkspaceDiskAlarmSettingsValidator.cs:25-29` still refuses a
  `desktop` entry in `WorkspaceDiskAlarm:Runners` ("D-11: the desktop's disks are not alarmed"). It
  also requires a Linux path that starts with `/`.
- `server/Application/Services/WorkspaceDiskPressure.cs:36-38` returns no reading for any desktop
  alias, even when one is configured.
- `server/appsettings.json:199-211` lists only `server2` and `server2-temp`.
- The dispatch hold `HoldKind.RunnerDisk` exists only in `RemoteHoldForAsync`
  (`server/Application/Services/AgentTaskDispatcher.cs:1525-1561`). That method returns at once when
  `task.RunnerId` is empty, and a desktop task always has an empty `RunnerId` by the time it gets
  there (`AgentTaskDispatcher.cs:842-847` rewrites the desktop aliases to null).
- No land since CARD-2269's read-only census (`62a5e1ca0`, server2 only) touches these files. CARD-2401
  (desktop worktree retention) and CARD-2641 (labelled build copies and rc checkouts) are Backlog and
  In Progress, with no code on master.
- The card is not operator-only. Only the one-off reclaim is operator or housekeeping work, and
  Custom 8268a7b2 has already done it: 74.2 GB freed, C: back to about 75 GB free.

## Root cause

1. **No alarm (symptom: C: hit 0 with no warning).** CARD-1677 D-11
   (`docs/superpowers/plans/2026-11-03-card-1677-runner-worktree-retention-plan.md:545-547`) keeps the
   desktop out of the disk alarm. The code enforces that at `WorkspaceDiskAlarmSettingsValidator.cs:26`
   and `WorkspaceDiskPressure.cs:37`. The desktop runner already samples C: (`hostStatsV1`). Live
   `GET :17204/host-stats` reports `C:\src\Antiphon\src\Antiphon.SessionRunner` and
   `C:\logs\antiphon\session-runner`, both at 75.9 GB free of 2.0 TB, and `HostStatsPollService`
   (`server/Application/Services/HostStatsPollService.cs:84-93`) polls and caches them under
   `desktop`. All three consumers read through `WorkspaceDiskPressure.ReadVolumes`: the attention row
   (`AttentionService.Alarms.cs:124-160`), the channel alert (`HostStatsPollService.cs:136-165`) and
   the dispatch hold. The desktop is dropped before any of them sees it.
2. **No dispatch floor (symptom: dispatch and `git worktree add` failed mid-write).** The only
   free-space hold is runner-bound (`AgentTaskDispatcher.cs:1527`, `:1560`). A desktop task skips it,
   so a desktop Worktree task created a worktree and built into a full disk.
3. **Growth sources (the reason the disk filled).** These belong to other cards, and nothing here
   deletes them:
   - finished-task worktrees are never retired on the desktop (CARD-2401);
   - labelled `bin-*` build copies (about 4.65 GB each) and rc `checkout-<run>` trees (about 22 GB
     each) are never retired (CARD-2641);
   - about 600 GB of personal data shares the 1.86 TB volume, which leaves a small margin.

## Ground truth

| The card assumes | The code does |
|---|---|
| "Add a free-space floor on the desktop runner" (a new mechanism). | The floor exists (`WorkspaceDiskAlarm:HoldFreeGiB` = 20, `WorkspaceDiskPressure.Reading.Hold`). It is fenced off for the desktop by D-11, and it is checked only for runner-bound tasks. |
| "Raise an attention or alert when C: falls below a threshold (for example 20 GB)." | The `WorkspaceDiskLow` attention row and the channel alerts (Warning, Error and recoverable Critical, routed to Telegram) already exist per runner. They need the desktop to be listed, and the validator forbids that today. |
| The desktop reports C: free space. | Yes, but under the runner's working directory and log path, not under a drive root. `ReadVolumes` matches the configured volume by exact path (`WorkspaceDiskPressure.cs:44`). |
| One threshold suits both hosts. | `UsedPercent` = 85 is global. The desktop is 96% used by personal data even when it has 75 GB free, so a percentage rule would raise a Warning on the desktop all the time. |
| "Apply desktop worktree, evidence and scratch retention, matching CARD-2269." | CARD-2269's automatic deletion was parked after two Review rounds raised 14 blockers. Only a read-only census for server2 landed. Desktop worktree retention is CARD-2401, and build-copy and rc-checkout retention is CARD-2641. |
| The disk filling only hurts desktop tasks. | It hurt a server2 task as well: the server runs on the desktop and writes `C:\Antiphon\worktrees\.antiphon\worktrees\*.json.tmp` (WorktreeManager metadata) for every dispatch (log 03:12:12Z, task 7c78c19e, Review on server2). |

## Decisions

- **D-1 Let the desktop into the existing alarm; do not build a second one.** Recommended: in
  `WorkspaceDiskAlarmSettingsValidator`, drop the D-11 refusal. A volume value may now be either an
  absolute Linux path (`/...`, matched exactly as today) or a Windows drive root (`X:\`). A key that
  is a desktop alias but not exactly `desktop` (for example `Desktop` or `local`) is refused, because
  the lookup is ordinal and such a key would silently alarm nothing. Add `"desktop": "C:\\"` to
  `server/appsettings.json`. Rejected: a separate desktop disk watcher that calls `DriveInfo` on the
  server. It would duplicate the thresholds, the alert routing and the attention row, and it would
  stop being right after the CARD-1744 server move.
- **D-2 Match a drive-root volume by drive letter, and keep one reading per volume.** Recommended:
  for a `X:\` volume, a reported disk counts when its path starts with the same letter followed by
  `:\` (letter compared case-insensitively, as a pure string test). The matching disks become one
  reading, the one with the lowest free bytes, with `Path` set to the configured root. That gives
  one attention row and one alert dedup key (`workspace-disk-low:desktop:C:\:<severity>`) for both
  C: paths. Do not use `Path.GetPathRoot`: on Linux it returns `""` for `C:\...`, and the tests run on
  server2. Rejected: adding `C:\` to the desktop runner's `HostStats:Volumes`. That needs a runner
  configuration change and restart, and it replaces the default cwd and log volumes unless they are
  listed again.
- **D-3 A drive-root volume uses the absolute floors only.** Recommended: for a `X:\` volume, skip the
  `UsedPercent` test. Warn below `WarnFreeGiB` (60), raise an Error below `MinFreeGiB` (40) and hold
  below `HoldFreeGiB` (20). Linux volumes keep the percentage test unchanged. Reason: the desktop
  volume is shared with personal data, so its used percentage says nothing about Antiphon growth.
  Rejected: per-runner threshold overrides. They add configuration surface and validator rules for
  one host.
- **D-4 Hold only desktop Worktree tasks.** Recommended: in `AgentTaskDispatcher`, next to the
  `RemoteHoldForAsync` call (`:1132`), hold a task with no runner binding and
  `Workspace == WorkspaceMode.Worktree` when `_diskPressure.Read("desktop", retainStaleHold: true)`
  is `{ Hold: true }`. It uses the same `HoldKind.RunnerDisk`, the same deduplicated held trace and
  the detail `runner_disk_low: desktop C:\ has <n> free bytes`. Shared and None desktop tasks are not
  held, so a housekeeping Custom can still be dispatched to free space. Rejected:
  - Holding every dispatch, server2 included, while the desktop is low. That would stop the whole
    fleet because of a personal download, and a server2 task writes only a small metadata file on
    the desktop. The alarm's Critical alert covers that residual risk.
  - Exempting by role. The workspace mode is what decides whether a large tree gets written.
- **D-5 Attention text for the desktop.** Recommended: when the runner is `desktop`, the row says
  "Worktree retention is manual on the desktop (CARD-2401)" in place of the server2 retention mode,
  which does not apply. `RunnerWorktreeRetentionService` keeps its own runner allow-list and
  capability gate, so listing the desktop in the alarm never starts a retention or emergency sweep
  there (`RunnerWorktreeRetentionService.cs:361`, `:430`, `:616` read pressure only for runners it
  already processes).
- **D-6 No automatic deletion in this card.** Reclaiming space stays a delegated, operator-authorized
  housekeeping action by exact literal path, under the 2026-11-20 rule. The safety list still
  applies: live worktrees, `.git`, databases, Docker volumes, `/state`, secrets and evidence are never
  touched. Growth sources go to their cards: worktrees to CARD-2401, `bin-*` copies and rc checkouts
  to CARD-2641, and the Docker vhdx compaction to the operator. Rejected: folding in CARD-2641's
  "delete own build outputs at settle". It is a separate deletion design and would need its own
  custody review (CARD-2269's parked round shows the cost).
- **D-7 The checkpoint tool gets no disk refusal here.** Once dispatch is held, no new desktop
  Worktree task starts building. A running task's checkpoint build still writes, and the Error and
  Critical alerts reach the operator first. Rejected: a second floor in `tools/Antiphon.Checkpoints`,
  which is a separate surface with its own tests.

## Risks

| Risk | Blocker class | Mitigation |
|---|---|---|
| A stale desktop sample keeps desktop Worktree tasks held after space is freed. | Availability | `retainStaleHold: true` matches server2 behaviour. A fresh sample (about 5 s poll) above 20 GiB releases the hold. If the desktop runner is down, desktop tasks cannot run anyway. The held trace names the reason, and the existing held-age escalation surfaces it. |
| The hold blocks the housekeeping that would free space. | Availability | D-4 exempts Shared and None workspaces. V-5 guards this. |
| A typo in the desktop key (`Desktop`) silently disables the alarm. | Availability | The validator refuses non-canonical desktop alias keys (V-9 cases). |
| Drive-root matching also catches an unrelated Linux path. | Data integrity (false hold) | Drive-root mode applies only to an `X:\` value. Linux values keep exact matching, and the existing `A_volume_that_only_shares_the_prefix_does_not_count` stays green. |
| Listing the desktop starts automatic deletion. | Custody | No code path deletes. The retention service keeps its own allow-list (D-5). A Review check: the diff contains no `Delete`, `Remove` or sweep call. |
| A permanent desktop Warning trains the operator to ignore it. | Availability | D-3 uses absolute floors on drive roots. V-3 proves that 96% used with 75 GiB free raises nothing. |

Authorization and secrets: none involved.

## Existing tests affected

- `tests/Antiphon.Tests/Application/C1677DiskAlarmTests.cs` (54 cases today) pins D-11:
  - `Unlisted_runner_raises_nothing`, lines 243-264: "desktop-listed-still-no-row".
  - `Settings_validator_refuses_unsafe_values`, lines 371-402: `desktop-listed` expects `false`.

  Code inverts these and adds validator cases:
  - `Unlisted_runner_raises_nothing` is renamed `Unlisted_runner_raises_nothing_and_listed_desktop_raises`.
    An unlisted desktop still raises nothing, a listed `desktop` raises one `workspace-disk-low:desktop`
    row, and a `Desktop` key raises nothing.
  - `desktop-listed` becomes `true`. `desktop-other-case` stays `false`.
  - New cases: `desktop-drive-root` (`C:\`, true), `drive-subpath` (`C:\Antiphon`, false) and
    `local-alias` (key `local`, false).

  The class becomes 57 cases.
- There are no migrations, public DTO or route changes, operation labels, remote script functions or
  statement budgets. The impacted-classes table (CARD-1782): none beyond the class above.

## Stage split

One slice, S1. The witness commit comes first (red), then the fix (green).

| Slice | Files | Tests |
|---|---|---|
| S1 | `server/Application/Settings/WorkspaceDiskAlarmSettingsValidator.cs` (D-1); `server/Application/Services/WorkspaceDiskPressure.cs` (D-2, D-3); `server/Application/Services/AgentTaskDispatcher.cs` (D-4, beside `:1132`); `server/Application/Services/AttentionService.Alarms.cs` (D-5 text); `server/appsettings.json` (`"desktop": "C:\\"`); `docs/docker-stack.md` disk-floor paragraph (about line 1385: the desktop is alarmed on C: with absolute floors, and only desktop Worktree tasks are held); `tests/Antiphon.Tests/TestHelpers/DispatchConcurrencyTestHost.cs` (an optional `WorkspaceDiskPressure`/`HostStatsCache` seam on `ConcurrencyDispatchWorld.DispatcherWith`) | New `tests/Antiphon.Tests/Application/C2639DesktopDiskFloorTests.cs`; amended `C1677DiskAlarmTests.cs` |

Estimate: about 90 minutes of authoring, plus the verification floor below.

## Verification design

Witness-first. Commit the new class and the amended C1677 cases before any production change, run
CP-1 red, then implement and run CP-1, CP-2 and CP-3 green. Lane: server2 (Linux). Leave out
`--platform` and `--runner`. The drive-root logic is pure string matching, so no Windows host is
needed.

### Witnesses (new class `C2639DesktopDiskFloorTests`, red on master unless marked guard)

| V | Method | Setup | Assertion | Red on master because |
|---|---|---|---|---|
| V-1 | `Desktop_drive_root_reads_both_C_paths_as_one_volume` | `Runners["desktop"]="C:\\"`. Desktop sample: `C:\src\Antiphon\src\Antiphon.SessionRunner` at 12 GiB free and `C:\logs\antiphon\session-runner` at 10 GiB free, of 1862 GiB. | `ReadVolumes("desktop")` has exactly one reading: `Path == "C:\\"`, `FreeBytes == 10 GiB`, `Hold`, `Emergency` and `Warn` all true. The attention row: one item, `ConditionKey == "workspace-disk-low:desktop"`, evidence `path=C:\`, text contains `manual on the desktop`. | The desktop alias returns `[]`. |
| V-2 | `Drive_root_match_is_letter_exact` (5 Arguments) | Volume `C:\` against paths `c:\x` (match), `C:\` (match), `D:\x` (none), `C:x` (none, drive-relative), `/c/x` (none). | Match or no reading, as listed. | The two match cases are red. The three none cases are guards (PC-2). |
| V-3 | `Drive_root_uses_absolute_floors_not_percent` | Desktop at 96% used: 75 GiB free gives no reading flagged. 50 GiB free gives Warn only. Control: server2 `/work` at 96% used gives Warn. | As stated. | The 50 GiB case is red (no reading). |
| V-4 | `Desktop_worktree_task_holds_below_floor_and_releases_on_recovery` | `ConcurrencyDispatchWorld` with pressure. Desktop sample 10 GiB free. One desktop `Worktree` Custom. Tick. Then a fresh sample at 30 GiB. Tick. | First tick: `Queued`, 0 launches, one held row whose detail contains `runner_disk_low: desktop C:\`. Second tick: `Dispatched`, 1 launch. | No desktop hold exists, so the task dispatches on the first tick. |
| V-5 | `Desktop_shared_task_is_not_held` (guard) | Same low sample. One desktop `Shared` Custom. | `Dispatched` on the first tick. | Green on master. PC-3 makes it red. |
| V-6 | `Server2_task_ignores_the_desktop_floor` (guard) | Low desktop sample. Healthy server2 `/work`. One `runnerId: server2` Worktree task. | Not held with `runner_disk_low: desktop`. It reaches the same state as with a healthy desktop. | Green on master. PC-4 makes it red. |
| V-7 | `Desktop_alert_publishes_once_per_volume` | `HostStatsPollService` harness as in `HostStatsPollServiceTests` (`:76`). Desktop listed. Two C: paths at 10 GiB. One tick. | Exactly one Critical `AlertRaise` with dedup key `workspace-disk-low:desktop:C:\:Critical`. | No alert. |

V-9 (the validator cases) lives in `C1677DiskAlarmTests.Settings_validator_refuses_unsafe_values`,
as listed under Existing tests affected. `desktop-listed` and `desktop-drive-root` are red on master.

### Regression controls (green before and after)

- `C1677DiskAlarmTests`: all 57 cases, including the Linux exact-match and prefix guards.
- `C2126PhoneHomeHostStatsTests` (3) and `HostStatsPollServiceTests` (16) cover the server2 hold read
  and the alert publisher that this change touches.

### Positive controls (method-scoped SourceLanding Mutation after Review)

| PC | Mutation | Filter | Must fail |
|---|---|---|---|
| PC-1 | Restore the desktop-alias early return in `ReadVolumes`. | `/*/*/C2639DesktopDiskFloorTests/Desktop_drive_root_reads_both_C_paths_as_one_volume` | V-1 |
| PC-2 | Match a drive root by `StartsWith(letter)`, dropping the `:\` check. | `/*/*/C2639DesktopDiskFloorTests/Drive_root_match_is_letter_exact` | the `C:x` case |
| PC-3 | Drop the `Workspace == Worktree` condition from the desktop hold. | `/*/*/C2639DesktopDiskFloorTests/Desktop_shared_task_is_not_held` | V-5 |
| PC-4 | Apply the desktop hold to runner-bound tasks too. | `/*/*/C2639DesktopDiskFloorTests/Server2_task_ignores_the_desktop_floor` | V-6 |
| PC-5 | Remove the per-volume collapse (one reading per matching path). | `/*/*/C2639DesktopDiskFloorTests/Desktop_alert_publishes_once_per_volume` | V-7 |
| PC-6 | Read retained paths for drive-root holds. | `/*/*/C2639DesktopDiskFloorTests/Desktop_worktree_task_holds_below_floor_and_releases_on_recovery` | V-4 missing one or both paths |
| PC-7 | Require a successful snapshot before warning. | `/*/*/C2639DesktopDiskFloorTests/Failed_first_poll_warns_once_until_the_desktop_drive_is_readable` | V-8 |
| PC-8 | Apply the Critical percentage threshold to drive roots. | `/*/*/C2639DesktopDiskFloorTests/Drive_root_uses_absolute_floors_not_percent` | V-3 healthy observation |
| PC-9 | Drop the pending desktop Critical on recovery before settlement. | `/*/*/C2639DesktopDiskFloorTests/Desktop_critical_alert_reaches_the_recipient_after_routing_recovers` | V-10 pending ID |
| PC-10 | Misroute the disk digest to a different conversation. | `/*/*/C2639DesktopDiskFloorTests/Desktop_critical_alert_reaches_the_recipient_after_routing_recovers` | V-10 destination |

Restore each mutation and run the same method green.

### Checkpoints

Lane: server2 (Linux). `--platform` is left out and there is no `--runner` pin. One build serves all
rows in the same project. Class names are unique: `git grep` finds one declaration each for
`C1677DiskAlarmTests`, `C2126PhoneHomeHostStatsTests` and `HostStatsPollServiceTests`, and
`C2639DesktopDiskFloorTests` is new. None has a suffix collision.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2639-tests/` | desktop-disk | `/*/*/C2639DesktopDiskFloorTests/*` | V-1, V-2 (5), V-3, V-4 (3), V-5 (2), V-6, V-7, V-8, V-10 | all 16, 0 failed/skipped | 16 | 8 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2639-tests/` | desktop-disk | `/*/*/C1677DiskAlarmTests/*` | V-9, regression | all 57, 0 failed/skipped | 57 | 6 |
| CP-3 | S1 | `tests/Antiphon.Tests -> bin-c2639-tests/` | desktop-disk | `/*/*/(C2126PhoneHomeHostStatsTests*)\|(HostStatsPollServiceTests*)/*` | regression | all 19, 0 failed/skipped | 19 | 6 |
| CP-4 | S1 | `tests/Antiphon.Tests -> bin-c2639-tests/` | desktop-disk | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ProcessSpawnLimitTests*)/*` | Final guards | all listed methods, 0 failed/skipped | 10 | 6 |
| CP-5 | S1 | `tests/Antiphon.Tests -> bin-c2639-tests/` | desktop-disk | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)\|(ExpectationDebtTests*)\|(LandReceiptScanCacheTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | Dispatcher composition and notification globs | all listed methods, 0 failed/skipped | 16 | 8 |
| CP-6 | S1 | `tests/Antiphon.Tests -> bin-c2639-tests/` | desktop-disk | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | Dispatcher budget | all listed methods, 0 failed/skipped | 1 | 4 |
| CP-7 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2639-invariants/` | desktop-invariants | `/*/*/(DelegationHarnessCensusTests*)\|(TestFixtureCleanupGuardTests*)/*` | Fixture and composition globs | all listed methods, 0 failed/skipped | 2 | 4 |

**Red runs.** At the witness commit run CP-1 and CP-2 together. At the port of the original
reviewed implementation run CP-1 for the two V-4 transitions and V-8 failure. Then run the full table.
At the first CP-1 run the desktop is unlisted. Expect 16 executed. These must fail on their named assertions: V-1, V-2's two match
cases, V-3, V-4, V-7, V-8 and V-10. V-2's three none cases, V-5 and V-6 pass. Zero tests or a build error is not
red. Run CP-2 red as well: `desktop-listed`, `desktop-drive-root` and the renamed desktop row
assertion fail. Commit and push the witnesses before the run.

## Performance budget

Apply `docs/testing-and-build.md#performance-standards`.

- **Phases.** Warm incremental build of `tests/Antiphon.Tests`: about 3-5 min. Each class runs over an
  isolated Postgres schema (`TestDbFixture.CreateIsolatedSchemaAsync` or `ConcurrencyDispatchWorld`).
  Schema setup is about 1-2 s per test.
- **Durations.**
  - CP-1: 16 cases, including one broker startup with the existing 120 s bound. The original
    11-case estimate was 30 s without transport. Measure the expanded selection in this repair.
  - CP-2: 57 cases, mostly sub-second validator cases, roughly 40 s.
  - CP-3: 19 cases, roughly 30 s.
  - A row's wall time is dominated by host start and schema creation.
- **Shared setup.** One build per project and commit. V-2's five cases are pure (no schema). V-4, V-5 and
  V-6 reuse one `ConcurrencyDispatchWorld` factory and do not boot the real `Program`.
- **Timeouts.** No test-level timeout changes. Row budgets (EstimatedMinutes 8/6/6) are about 2x the
  expected p95 including the build share. Code records the measured p95 per row and flags any row
  over 2x its estimate. No selection approaches the 30-minute Debug threshold.

## Waits for input

Not applicable: this card adds or changes no session that waits for input. The new dispatch hold is
a Queued-task admission hold, not a parked session. It releases automatically on the first fresh
desktop sample at or above `HoldFreeGiB` (20 GiB), and the host poll runs every 5 s. Parking stays
disabled, so no other automatic release deadline exists (CARD-1083).

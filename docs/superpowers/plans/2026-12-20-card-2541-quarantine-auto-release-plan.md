# CARD-2541 (with CARD-2624, CARD-2549, CARD-2531): more quarantines allowed, verified ones released automatically

Operator order 2026-12-20: "release the existing quarantines, make sure we allow a lot more quarantines, make sure
quarantines are automatically cleaned up by yourself/antiphon". This plan covers the smallest code change that does this.
KEEP IT SIMPLE (CARD-2590): the change reuses the existing automatic-recheck proof and adds no new re-check.

Base: `cea43182e0` (origin/master at plan time). Lane: **Linux** (server2 by the runner defaults; no `--runner`, no `--platform`).

## Outcome in one paragraph

S1 makes three changes. It raises the default open-quarantine limit from 4 to 100. It lets the existing automatic recheck
remove a quarantine without `ScheduledExecute`, behind a new switch `AutoReleaseVerifiedQuarantines` (default on). It
extends the recheck to reset quarantines opened under a new lessee (CARD-2624). S1 also refuses new leases when the disk
is low and a quarantine is open, because 100 open quarantines can fill server2's disk. A quarantine whose work is not
proven published is never removed automatically. The proof is unchanged: it is the one CARD-2061/2403/2440/2627 already
use, and the one a manual `Pushed` release uses. S2 (optional) adds the visible surface: one `awaitingOperator` field and
one log line. CARD-2549 is deferred, because releasing leased slots is not a quarantine problem.

## Ground truth (card says vs code at `cea43182e0` and live server2 ledger, read 2026-12-20 ~08:45Z)

| # | Card or brief assumes | Code or live state | Verdict |
|---|---|---|---|
| G-1 | More than 4 open quarantines degrade the pool (CARD-2403, 2440, 2626). | `PhoneHomeWorkspaceSlotSettings.MaxQuarantinedDirectories = 4` (`src/Antiphon.SessionRunner/PhoneHomeWorkspaceSlotSettings.cs:24`). `WorkspaceSlotPoolSummary.Degraded => OpenQuarantines > MaxQuarantinedDirectories` (`src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:253-256`). `LeaseAsync` refuses `workspace_slot_pool_degraded` (`RunnerWorkspaceSlotPool.cs:198-203`). | True |
| G-2 | The automatic recheck cannot remove anything on server2 because `ScheduledExecute` is off (CARD-2541 item 1, CARD-2626 item 4). | `CheckAndRemoveSettledQuarantineAsync` returns `scheduled_execution_disabled` (`:1804-1805`). The disposal callbacks check it again (`:1910`, `:2003`). Compose default is `false` (`docker-compose.server2-runner.yml:66`). Live ledger: 133 quarantine rows since 2026-11-16 and **zero** closed as `removed: automatic settled-task recheck`. | True |
| G-3 | CARD-2624: a reset quarantine opened under the new lessee is never rechecked (hypothesis). | **Confirmed.** `PickAsync` sets `TaskId` to the new lessee and `SettledRelease = false` (`:330-340`). A lease-time reset failure is quarantined as `filesystem/reset` (`:233-236`). `PrepareQuarantineAsync` saves `SettledLeaseGeneration` only when `slot.SettledRelease` is true (`:1506-1508`), so it stays null. The recheck filter (`:1754-1757`) admits unsettled rows only for `cold-reset` (`:1734`) and `custody/lingering` incomplete scan (`:1741`). The row is never selected. Live: `af8a1148abf1` (ws-04-d5) has this shape and was released by hand. **47 of 133** historical rows have it: `filesystem/reset`, unsettled, incomplete scan or clean refusal, no pid. | True, cause confirmed |
| G-4 | CARD-2627 recheck of abandoned incomplete-scan lingering rows. | On master (`d9f4097199`, `IsAbandonedIncompleteScan` `:1739-1744`). | Landed |
| G-5 | CARD-2546 and CARD-2628 (stuck Releasing/Leasing). | On master (`64ecf19aa8`, `708ae7ba21`, `eddc6a187e`). CARD-2628 is closed as fixed by CARD-2546. Neither is on production `rc/2026-12-17`. | Landed, not active |
| G-6 | CARD-2626 (failed-launch linger leaks). | S2/R2 commits are on origin/master (`99afded5d3`, `447f2ff88a`). The card is in Review. 16 historical rows are unsettled `custody/lingering` rows that name a pid. That is this leak class. | Landed on master |
| G-7 | Raising the limit is safe for disk. | **Not safe.** Re-homing after a quarantine creates a new directory, and only overflow creation checks disk (`DiskAllowsOverflow`, `:314`, `:385-394`). Live: a quarantined directory is median **5.95 GiB**, p90 20.7 GiB and max 42.7 GiB. `/work` has **452 GiB free of 902 GiB**. 100 × median is about 600 GiB. Until now the limit of 4 was the only disk bound. | Needs D-2 |
| G-8 | The limit can be set on server2 with settingOverridesV1 or compose env. | A runner override refuses the whole `PhoneHome` section (`SettingOverrideRules.RunnerBootstrapSections`, `src/Antiphon.SessionRunner.Contracts/SettingOverrideRules.cs:24-25`). `c590-remote.sh` forwards only `Enabled`, `ScheduledExecute` and `PoolDiskBudgetGiB` from `stack.env` into compose (`:954-1013`, `:1121-1146`). Today neither path reaches `MaxQuarantinedDirectories`. | Needs D-4 |
| G-9 | Part (c) surface needs a runner-to-server channel (CARD-2541 item 2). | On master since CARD-2440(c) (`b1962489d3` and the following commits): heartbeat `workspaceSlotPool {openQuarantines, maxQuarantinedDirectories, degraded}`, catalogue, pipeline and `WorkspaceSlotPoolDegraded` attention. Production `GET /api/session-runners` shows no `workspaceSlotPool` for server2 today, because the serving build lacks it. A per-row log line exists only for rows the recheck selects (`:1785-1787`). | Mostly landed. Gap: what each row waits on |
| G-10 | "At each pool check." | The executor calls `pool.MaintainAsync` at most every 15 minutes, on a slot operation (prepare-mirror, release, cold reset, quarantine release) (`RunnerWorkspaceSlotExecutor.cs:113-124`). That runs the recheck on 4 rows per pass, oldest check first (`:30`, `:1758`). Prepare-mirror runs maintenance **before** the lease, so a lease refused as degraded is preceded by a recheck. | Cadence exists |
| G-11 | CARD-2549: terminal tasks keep Leased slots. | `WorkspaceSlotReleaseService` releases a terminal task's slot unless a **Pending** sync debt holds it (CARD-2451 S2 `66604848f9`, `server/Application/Services/WorkspaceSlotReleaseService.cs:244-256`). It stops after `RefusalLimit` refusals with `ReleaseStuck` attention. Neither change is on the serving rc. Still no operator verb frees a Leased slot on a phone-home runner. Not re-measured live. | Separate mechanism |
| G-12 | "Release the existing quarantines." | Live open rows: **3**, all `custody/dirty`, none verifiable. `a604aa510765` (ws-23-d2, task c2493b8f): MERGE_HEAD, 176 staged paths. `8744c67e6104` (ws-01-d6, task 7dff9608): 133 staged paths, no MERGE_HEAD. `4ac44cfef70f` (ws-01-d7, task 8da38c42): MERGE_HEAD, 25 staged paths. All three branch tips equal their HEAD on origin. The staged index (merge resolutions) exists only in the directory. | Operator decision (D-6) |

## Decisions

- **D-1. Limit default 100, same setting.** Change the default of `PhoneHome:WorkspaceSlots:MaxQuarantinedDirectories` from 4 to
  100. The env name is `PhoneHome__WorkspaceSlots__MaxQuarantinedDirectories`. `Degraded` keeps `>` (101 open degrade). No
  contract change: the heartbeat already reports the runner's own limit, so the server, pipeline and attention follow it.
  *Rejected:* a new setting name (two knobs for one bound), and keeping 4 (the operator order).
  The runbook sentence "Do not raise MaxQuarantinedDirectories" (`docs/incident-runbook-server2-dispatch.md:166`) is replaced in S1.
- **D-2. Disk floor while quarantines are open (recommended, in S1).** After the count check, `LeaseAsync` also refuses
  `workspace_slot_pool_degraded` when **at least one quarantine is open** and the worktree volume's free bytes are below the
  existing overflow floor `max(20 GiB, 10% of total)`, the same expression `DiskAllowsOverflow` uses (factor it out once). It logs the
  free and floor bytes on the existing degraded warning line. This takes one `statfs` (`_disk.Volume`) and no `du`. Reason: G-7. Until now the
  count of 4 was the only disk bound, and 100 × 6 GiB is more than the free space. *Rejected:* summing the quarantined bytes against
  `PoolDiskBudgetGiB` on every lease (a `du` over up to 100 directories of many GiB on the lease path). *Rejected:* a lower
  default such as 25 (against the order). *Rejected:* a floor without the open-quarantine condition (a new refusal when
  no quarantine is open, which changes the `free_floor` overflow case). The case with no quarantine is pinned by guard G-1 below.
- **D-3. Decouple automatic quarantine removal from `ScheduledExecute` (recommended).** Add a new bool
  `PhoneHome:WorkspaceSlots:AutoReleaseVerifiedQuarantines`, default **true**. The quarantine recheck and its disposal callbacks
  read it in place of `ScheduledExecute`. When it is off, the outcome is `automatic: auto_release_disabled`. Implement it as one private
  `bool RemovalAuthorized(QuarantinedDirectoryRecord? quarantine) => quarantine is null ? Settings.ScheduledExecute : Settings.AutoReleaseVerifiedQuarantines;`
  used at `:1804`, `:1910` and `:2003`, so idle retirement (`quarantine is null`) still needs `ScheduledExecute`.
  The qualification fence (`_fence.Held()`) and the Linux-only rule stay as they are. This replaces CARD-2541 item 1, so
  nobody has to flip `ScheduledExecute` on server2. Weekly cold resets and idle retirement stay off there until a separate operator choice.
  *Rejected:* turning `ScheduledExecute` on for server2. It also starts weekly scheduled cold resets and idle retirement, needs a
  `stack.env` edit and a recreate, and is broader than the order. *Rejected:* removing the gate with no switch (no kill switch).
- **D-4. How server2 picks the values up: code defaults, nothing to configure (recommended for S1).** Both defaults (100, true) take
  effect when the server2 runner image is rebuilt from an rc that carries S1 and the named rollout phase recreates the runner. No
  `stack.env` edit is needed. To set a different value later (optional **S3**), add exactly these two keys as exceptions to
  `SettingOverrideRules.RunnerBootstrapSections`. They can then be set from the Settings page at scope `runner:server2`, apply at the runner's next restart
  and are listed in `pendingRestart`. *Rejected:* compose plus `c590-remote.sh` plumbing (about 8 edit sites per key in a 10k-line remote
  script under `RemoteScriptContractTests`/`DockerStackContractTests`, plus SSH and a named phase for each change).
- **D-5. Recheck selection: add one clause, nothing else.** A row is auto-recheckable when it is already selected today (settled
  `custody/lingering`, settled recheckable reset, cold-reset clean refusal, CARD-2627 abandoned incomplete scan), **or** it is an
  **unsettled `filesystem/reset` row with a task id whose error is an incomplete scan or a clean refusal and names no pid** (CARD-2624).
  An unsettled row already gets the unsettled-row proof: no lease stamp is required, and no branch is checked (`QuarantineBranch` returns null).
  HEAD must be on origin. Put the whole filter in one `internal static bool IsAutoRecheckable(QuarantinedDirectoryRecord)` so S2's count uses the
  same rule. Keep `QuarantineChecksPerPass = 4` and the 15 minute cadence.
  *Rejected for now:* unsettled `custody/lingering` rows that name a pid (16 historical, the CARD-2626 leak class). CARD-2627 pinned
  them as never rechecked (guard `Recovered_scan_naming_a_pid_is_never_rechecked`), and CARD-2626 stops the stream at its source.
  Revisit with S2 data. *Rejected:* `residue:` reset rows (4 historical) and every `custody/dirty` and `custody/unpushed` row. Those are the data-loss class.
- **D-6. The three live open rows (G-12): operator decision, recommended `AcceptLoss`.** They are unverified (staged merge results), so
  automatic release never touches them. Recommended: a desktop Custom, under the operator's 2026-12-20 order, first confirms each owner task is
  terminal and its branch tip is on origin (true at plan time). It then runs `scripts\antiphon.cmd workspace-slots release --runner server2 --dir-id <id>
  --disposition AcceptLoss --reason "CARD-2541 operator order 2026-12-20; staged merge index retained"`. `AcceptLoss` keeps the diff, the
  untracked list and the unpushed commits under `/work/retained/quarantine/<dirId>/` before removal (`RetainLoss`, `:2049-2063`). With 3 open
  against a limit of 4, nothing is blocked today, so this need not wait for S1. *Alternative:* leave them until S1 is live (100 limit).
- **D-7. CARD-2549 is deferred and not folded in.** It does not follow from (2). Leased slots of terminal tasks are released by the server's
  `WorkspaceSlotReleaseService`, not by the runner's quarantine recheck. Master already has the main fix (CARD-2451 S2, Pending-only)
  and the stuck-transition recovery (CARD-2546), and neither is active on server2. The missing piece is an operator verb that frees a
  Leased phone-home slot, which needs a new phone-home operation, a server route and its own custody proof. What to measure after the next rc activation:
  count server2 ledger slots in `Leased` whose task is terminal for more than 1 hour. If it is non-zero, plan CARD-2549 as its own card.
  CARD-2531: the slot part of (d)/(e) is covered on master by CARD-2451 S2. Its attention and ref-protection questions stay open.
- **D-8. Visible surface (S2, optional).** (a) Add one field `AwaitingOperator` (int) to `WorkspaceSlotPoolSummary`: open rows for which
  `IsAutoRecheckable` is false. It goes out in the heartbeat and is passed through unchanged by the catalogue and pipeline (JSON
  `awaitingOperator`). (b) Add one runner log line per maintenance pass, written only when the open set or a row's wait changed since the
  last line: `Workspace slot quarantines: {Open} open (limit {Max}), {Automatic} automatic, {Operator} awaiting operator: {Rows}`.
  Each row is `dirId slotId class/reason waits=automatic(<last outcome or pending>)|operator`, at most 20 rows. The per-row
  `Outcome` already records the latest automatic result. *Rejected:* a per-row list in the DTO (larger contract), and client changes
  (the TS type ignores an extra field; the pipeline warning stays the count).

## What automatic release requires (brief item 3, fail-closed)

All of the following, in this order. This is the existing path at `RunnerWorkspaceSlotPool.cs:1793-1873` and `:1947-2037`. S1 changes only
the switch it reads and the row filter:

1. The row is open and `IsAutoRecheckable` (D-5): an incomplete scan or clean refusal naming no pid, or a settled lingering row.
2. No active slot has the row's path. The workspace-use gate admits a quarantine removal for the path.
3. `AutoReleaseVerifiedQuarantines` is on, no qualification fence is held, and the OS is Linux.
4. Ownership: the slot id and directory-generation stamp, plus the lease stamp for a settled row. A direct store also checks the recorded directory identity.
5. A complete holder scan names no holder.
6. A fresh atomic origin fetch (15 s budget) succeeds. A failed fetch or a deleted ref gives no authority.
7. The recorded HEAD and the HEAD reflog are on origin (and the task branch for a settled row): "work published or content on the base".
8. No sequencer marker. A clean status with tracked-index verification. Nested repositories pass their own custody check.
9. Evidence is retained before deletion (`.antiphon/**/*.md`, checkpoint `report.json`, 256 MiB per task) under the runner's retained root.
10. No-follow inventory delete. Just before disposal it re-proves ownership and the final scan, and it records the durable `AutoRemovalStarted` intent with the registration proof.

Any failure leaves the row open with `Outcome = "automatic: <reason>"` and `LastAutoCheckAt`. Examples: `holders`, `holder_scan_incomplete`,
`origin_unavailable`, `unpushed_or_history_unknown`, `dirty_or_status_unknown`, `nested_*`, `identity`, `evidence_retention_failed`,
`auto_release_disabled`, `qualification_fence`. An exception maps to `git_unavailable` or `filesystem_unreadable`.
**Audit record:** the ledger row (`/work/workspace-slots/ledger.json`) gets `Disposition = "Pushed"`, `ClosedAt`, and `Outcome = "removed: automatic
settled-task recheck"`. The ledger attention gets `WorkspaceSlotCodes.QuarantineAutoReleased` with the dirId. The runner log line
`Workspace slot quarantine {DirId} slot {SlotId} task {TaskId} automatic recheck: removed`. The retained evidence is under the runner's retained
root. Rows that need an operator keep the existing `workspace-slots release` verb (`Pushed` / `AcceptLoss` / `Removed`).

## Slices

### S1: limit, decoupled switch, CARD-2624 clause, disk floor

Files:
- `src/Antiphon.SessionRunner/PhoneHomeWorkspaceSlotSettings.cs`: change `MaxQuarantinedDirectories` to 100. Add `AutoReleaseVerifiedQuarantines`
  (true), with a doc comment. **Red commit:** add the property with default `false` and no reader, and leave the limit at 4 (compile seam only).
- `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs`: `IsAutoRecheckable` (D-5) used by `RecheckSettledQuarantinesAsync`. `RemovalAuthorized` (D-3)
  at the three gate sites, with outcome `auto_release_disabled`. Disk floor in `LeaseAsync` (D-2) through a shared `FreeFloorBytes(total)` helper with
  `DiskAllowsOverflow`.
- `tests/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests.cs` (new, red commit).
- Existing tests changed in the green commit (listed under Verification).
- Docs: `docs/incident-runbook-server2-dispatch.md:166` (the limit is 100 and configurable; verified rows auto-release).
  `docs/docker-stack.md` near `:1197-1201` (one sentence: `AutoReleaseVerifiedQuarantines` default true, and automatic quarantine release no longer needs
  `ScheduledExecute`). `docs/ops-http.md:441` (the example limit is the runner's configured value, default 100).

### S2 (optional): surface

- `src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs`: `WorkspaceSlotPoolSummary(int OpenQuarantines, int MaxQuarantinedDirectories, int AwaitingOperator = 0)`.
- `src/Antiphon.SessionRunner/RunnerWorkspaceSlotLedger.cs`: `PoolSummary` counts `!IsAutoRecheckable`.
- `RunnerWorkspaceSlotPool.MaintainAsync`: the change-only summary log line (D-8b), and the same text on the degraded warning.
- Tests: two `Surface_*` witnesses in `C2541QuarantineAutoReleaseTests`, and the property-set pin in `C2440WorkspacePoolVisibilityTests.Check`.
- Docs: `docs/ops-http.md` "Runner workspace slots" paragraph.

### S3 (optional): operator knob on server2

`SettingOverrideRules`: allow exactly `PhoneHome:WorkspaceSlots:MaxQuarantinedDirectories` and `PhoneHome:WorkspaceSlots:AutoReleaseVerifiedQuarantines`
as runner overrides (restart-applied), plus a witness in the existing setting-override rule tests, plus `docs/settings-overrides.md` "Runner overrides".
Plan its checkpoint in its own TestDesign if it is taken up.

## Verification design (folded into this plan)

Witness-first. One new class, `C2541QuarantineAutoReleaseTests` (SessionRunner.Tests, `[Category("Integration")]`, assembly
`ParallelLimiter<ProcessSpawnLimit>`, `[Timeout(60_000)]` as C2627). It uses `C0824SlotScratch`, `FakeDisk`, `FakeTimeProvider`, and a path-keyed
scripted holder probe (as `C2616SettledSlotHolderTests.Trace.Table`): incomplete for the abandoned path until the test flips it to complete and empty.
Every witness asserts the custody facts (directory exists, planted bytes intact) **before** the line expected to go red, so the red is for the right reason.

| ID | Test method | Arrange → act | Green asserts | Red at S1-red (why) |
|---|---|---|---|---|
| W-1 | `Default_limit_admits_a_fifth_open_quarantine` | `Settings(s => s.MaxRehomesPerSlotPerDay = 10)`, five quarantines as V-51 (`CleanupInventoryFailure`), then `LeaseAsync(RequestB)` | lease succeeds; `new PhoneHomeWorkspaceSlotSettings().MaxQuarantinedDirectories == 100` | `PhoneHomeAdmissionException` `workspace_slot_pool_degraded` |
| W-2 | `Settled_verified_quarantine_auto_releases_without_scheduled_execution` | default settings (ScheduledExecute false). A settled release whose reset scan is exhausted gives `filesystem/reset` scan incomplete (as `C2403_SettledScanIncomplete…`). Scan made complete, +15 min, `MaintainAsync` | row closed, `Disposition == "Pushed"`, `Outcome == "removed: automatic settled-task recheck"`, directory gone, ledger attention `QuarantineAutoReleased` | open, `Outcome == "automatic: scheduled_execution_disabled"` |
| W-3 | `Reset_quarantine_opened_under_new_lessee_auto_releases` (CARD-2624) | `ScheduledExecute = true` (so the base red is about selection only). A leases and releases ws-01. B leases, the lease-time reset scan of ws-01's path is incomplete, so a `filesystem/reset` row with `TaskId == TaskB` and `SettledLeaseGeneration == null`, and B is Leased at the re-homed path. Scan made complete, +15 min, `MaintainAsync` | row closed `Pushed`, abandoned directory gone, B still `Leased` at its path with its directory present | `Outcome == null`, `LastAutoCheckAt == null` (never selected) |
| W-4 | `Unverified_new_lessee_reset_row_is_held` | as W-3, then plant `late.txt` in the abandoned directory before `MaintainAsync` | row open; `late.txt` bytes intact; then `Outcome == "automatic: dirty_or_status_unknown"` | `Outcome == null` (custody asserts pass first) |
| W-5 | `Switch_off_keeps_a_verified_quarantine` | `ScheduledExecute = true`, `AutoReleaseVerifiedQuarantines = false`, W-2 arrangement | row open, directory present, `Outcome == "automatic: auto_release_disabled"` | row auto-released (the seam switch is unread) |
| W-6 | `Low_disk_with_an_open_quarantine_refuses_lease` | default settings, one open quarantine, `Disk.Total = 1000 GiB`, `Disk.Free = 50 GiB` (below the 100 GiB floor), `LeaseAsync(RequestB)` | `workspace_slot_pool_degraded` | lease succeeds (1 open is under 4) |
| G-1 | `Low_disk_without_quarantine_still_leases` | default settings, no quarantine, same disk as W-6 | lease succeeds (reuses the Free slot) | green at both (guard: D-2 rejected variant) |
| G-2 | `Unsettled_reset_row_naming_a_pid_is_never_rechecked` | `ScheduledExecute = true`. A lease-time reset scan names `pid=4242` for the abandoned path, then complete and empty, +15 min, `MaintainAsync` | row open, `Error` contains `pid=4242`, `Outcome == null`, directory present | green at both (guard: D-5 pid exclusion) |

S2 witnesses (only if S2 is taken):

| ID | Test method | Green asserts | Red at S2-red |
|---|---|---|---|
| W-7 | `Surface_summary_counts_rows_awaiting_operator` | one auto-recheckable plus one `custody/dirty` open row: `pool.Ledger().PoolSummary(100).AwaitingOperator == 1` | seam property returns 0 |
| W-8 | `Surface_maintenance_logs_open_rows_once_per_change` | captured logger: exactly one summary line naming both dirIds with `waits=automatic(` and `waits=operator`, and no second line on an unchanged pass | no line |

### Existing tests affected (stated, none loosened)

S1 green commit:
- `C0824WorkspaceSlotRehomeTests.C0824_QuarantinedDirectoryBoundHoldsPool`: it relied on the default 4. It now sets `MaxQuarantinedDirectories = 4`
  explicitly. The V-51 bound semantics are unchanged. W-1 owns the new default.
- `C0824WorkspaceSlotResetTests.C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution` is renamed
  `C2403_ScanIncompleteQuarantineStaysOpenWhenAutoReleaseDisabled`. It sets `AutoReleaseVerifiedQuarantines = false` and also asserts
  `Outcome == "automatic: auto_release_disabled"`.
- `C0824WorkspaceSlotRehomeTests.C2126_Settled_quarantine_requires_execution_and_preserves_nested_repository`: the `execute` parameter now drives
  `AutoReleaseVerifiedQuarantines` (with `ScheduledExecute` left false), and the expected text becomes `automatic: auto_release_disabled`.
  The nested-repository preservation asserts are unchanged.
- `C2616SettledSlotHolderTests.Uncertain_holders_warn_and_stay_quarantined` (`:123`): `automatic: scheduled_execution_disabled` becomes `automatic: holders`.
  This is a stronger reason: with removal authorized, the row stays because holders remain.
- Checked and unaffected: `C0824WorkspaceSlotOverflowTests.C0824_DiskBudgetRefuses` (`free_floor` has no open quarantine; `pool_budget_with_quarantine`
  has 500 GiB free). `C2440WorkspacePoolVisibilityTests` (explicit limit 1, heartbeat only, no maintenance). Tests that already set `ScheduledExecute = true`.

S2 green commit: `C2440WorkspacePoolVisibilityTests.Check` property-set pin gains `awaitingOperator`. `C2503WorkspaceSlotsColdResetGateTests` reads
named properties only (additive field). No migration, no route, no operation label, no remote script function, no statement budget.
Impacted-classes lookup (CARD-1782, impact analysis only, rc runs the rows): S1 paths select only docs-reader rows
(`DockerStackContractTests`, `RemoteScriptContractTests` and the like, because of `docs/docker-stack.md`). S2 adds the `PhoneHomeContracts.cs` hub (owed
112, capped). Code does not run them under the 2026-11-30 rule.

### Checkpoints

Closed list on the **Linux lane**, no host pin, no `--platform`. Class names were checked at `cea43182e0`. `C2541QuarantineAutoReleaseTests` is new
and unique. `C0824WorkspaceSlotRehomeTests*`, `C2616SettledSlotHolderTests*`, `C2627AbandonedSlotScanTests*`, `C0824WorkspaceSlotResetTests*`
and `C0824WorkspaceSlotOverflowTests*` each match exactly one class. No other class name in the assembly starts with any of them.
In CP-4, method `C2403_*` exists only in Reset (8 methods, no `[Arguments]`, still 8 after the rename) and `C0824_DiskBudgetRefuses*` only in Overflow
(2 `[Arguments]` cases), so the cross-product adds nothing. Case counts at base: Rehome 21 methods / 36 cases, C2616 2, C2627 4 (no platform skips).
Run one run per committed slice group with `--expected-source-sha "$(git rev-parse HEAD)"`. Each Min supplies `--min-executed`. Require exact TRX
membership in `rows/CP-n/run.trx`. Timeouts, skips and zero executed tests are not red.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1-red | tests/Antiphon.SessionRunner.Tests -> bin-c2541-red/ | red | `/*/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests/*` | W-1..W-6, G-1, G-2 | 8 executed: 6 failed (W-1 degraded refusal, W-2 `scheduled_execution_disabled`, W-3 outcome null, W-4 outcome null, W-5 row closed, W-6 lease succeeded), G-1 and G-2 passed, 0 skipped | 8 | 8 |
| CP-2 | S1-green | tests/Antiphon.SessionRunner.Tests -> bin-c2541-green/ | green | `/*/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests/*` | W-1..W-6, G-1, G-2 | 8 passed, 0 failed or skipped | 8 | 8 |
| CP-3 | S1-green | tests/Antiphon.SessionRunner.Tests -> bin-c2541-green/ | green | `/*/Antiphon.SessionRunner.Tests/(C0824WorkspaceSlotRehomeTests*)\|(C2616SettledSlotHolderTests*)\|(C2627AbandonedSlotScanTests*)/*` | Regression and the edited existing tests (V-51 bound, C2126 switch cases, C2616 holders, CARD-2061/2440/2505 auto-release, CARD-2627 rows) | 42 passed (36 + 2 + 4), 0 failed or skipped | 42 | 6 |
| CP-4 | S1-green | tests/Antiphon.SessionRunner.Tests -> bin-c2541-green/ | green | `/*/Antiphon.SessionRunner.Tests/(C0824WorkspaceSlotResetTests*)\|(C0824WorkspaceSlotOverflowTests*)/(C2403_*)\|(C0824_DiskBudgetRefuses*)` | CARD-2403 scan and recheck rules including the renamed switch case; overflow disk floor unaffected by D-2 | 10 passed (8 + 2), 0 failed or skipped | 10 | 4 |
| CP-5 | S2-red | tests/Antiphon.SessionRunner.Tests -> bin-c2541-s2red/ | s2red | `/*/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests/Surface_*` | W-7, W-8 | 2 executed, 2 failed (W-7 count 0, W-8 no line) | 2 | 8 |
| CP-6 | S2-green | tests/Antiphon.SessionRunner.Tests -> bin-c2541-s2green/ | s2green | `/*/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests/*` | W-1..W-8, G-1, G-2 | 10 passed | 10 | 8 |
| CP-7 | S2-green | tests/Antiphon.Tests -> bin-c2541-s2server/ | s2green | `/*/Antiphon.Tests.Application/C2440WorkspacePoolVisibilityTests/*` | Heartbeat, catalogue and pipeline pass `awaitingOperator` through | 4 passed | 4 | 14 |

Commands (one run per group, wait until the exit is not 75):
`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2541-quarantine-auto-release-plan.md --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 8m --total-timeout 8m --hard-wall-timeout 21m --total-timeout-override-reason "CARD-2541 one row at twice comparable p95"`.
Then CP-2,CP-3,CP-4 in one run at the green commit with `--total-timeout 24m` (the CP-2 build is reused by CP-3/CP-4). S2: CP-5 alone, then CP-6,CP-7.
The server row CP-7 has its own `--row-timeout 30m`.

### Positive controls (post-land Mutation)

| PC | Mutation | Expected red |
|---|---|---|
| PC-1 | `MaxQuarantinedDirectories` default back to 4 | W-1 |
| PC-2 | `RemovalAuthorized` reads `ScheduledExecute` for quarantines | W-2 (`scheduled_execution_disabled`) |
| PC-3 | drop the CARD-2624 clause from `IsAutoRecheckable` | W-3 (outcome null) |
| PC-4 | let the CARD-2624 clause admit rows naming `pid=` | G-2 (outcome set or row closed) |
| PC-5 | `RemovalAuthorized` ignores `AutoReleaseVerifiedQuarantines` | W-5 |
| PC-6 | drop the D-2 floor | W-6 |
| PC-7 | D-2 floor without the open-quarantine condition | G-1 |
| PC-8 | skip `DirtAsync` in `CheckAndRemoveSettledQuarantineAsync` **and** in `DisposeScheduledWorktreeAsync` | W-4 (row closed, `late.txt` gone) |

Keep each PC method-scoped (`/*/*/C2541QuarantineAutoReleaseTests/<ExactMethod>`).

## Performance budget

Per [performance standards](../../testing-and-build.md#performance-standards). The exact rows are new (n=0), so these comparable rows are the proxies:

| Batch per SHA | Measured proxy | Expected wall (excluding admission) |
|---|---|---|
| SessionRunner Integration, one class row (CP-1, CP-2, CP-5, CP-6) | CARD-2616 plan: n=18 Linux rows, load 6.57–38.83, median 65 s, **p95 242 s** (build/driver 233/19 s). Per case: `C2403_*` p95 1.41–1.72 s (CARD-1722, n=5/n=10 Linux) | about 90 s: 60 s build, 6 s discovery, 8 cases × 2–4 s (W-2..W-5 each add one recheck with a local fetch), 2 s teardown, about 14 s driver. Row timeout 8 min ≈ 2 × 242 s |
| CP-3 on the CP-2 build (42 cases) | CARD-2440 plan sized Rehome (then 33+3) together with C1722 (147) at 12 min. Rehome cases are Git-scratch cases at ≤ 3 s p95 | about 3 min: 42 × ≤ 3 s plus 20 s driver and discovery. Row timeout 6 min |
| CP-4 on the CP-2 build (10 cases) | `C2403_*` p95 ≤ 1.72 s; overflow cases similar | about 45 s. Row timeout 4 min |
| CP-7 Antiphon.Tests, one class (4 cases) | CARD-2570 proxy via CARD-2440 plan: server Integration rows build **729 s**, driver 163 s, 865 s paired | about 14 min, mostly build (12 min build, 2 min driver and cases). Row timeout 30 min |

Shared setup: one `C0824SlotScratch` per case (bare origin and clone, local Git only). The injected `FakeTimeProvider` gives the 15 minute recheck
advance, so there are no real waits. The holder probe is scripted (no real `/usr/local/lib` probe). `FakeDisk` gives the floor. No AppHost, Docker,
database, provider or production runner. Phases to record per row: build, discovery, per-case, teardown. S1 total: two isolated builds and about 6 min
of execution, plus slot admission. Nothing comes near the 30 min Debug threshold.

Runtime cost in production: the recheck still runs at most every 15 minutes, on a slot operation, for at most 4 rows. Each row is bounded by one 15 s
origin fetch and two 5 s probe budgets, so the worst case added before a lease is about 4 × 30 s. That is unchanged from today; only more rows now
qualify. D-2 adds one `statfs` per lease.

## Risks (blocker class first)

- **Data loss (main risk).** S1 turns on automatic removal on server2 for the first time. Mitigation: the removal proof is unchanged and is the
  same as a manual `Pushed` release (list above). The new D-5 clause admits only rows naming no pid, and they get the unsettled-row proof
  (HEAD on origin, clean, nested custody, complete empty scan). W-4 and G-2 are the boundary witnesses, and PC-4 and PC-8 prove they bite.
  `custody/dirty` and `custody/unpushed` rows are never selected. Kill switch: `AutoReleaseVerifiedQuarantines=false` (env today, S3 for the UI).
- **Disk exhaustion (availability).** It comes from the higher limit (G-7). Mitigation: D-2 floor, W-6 and G-1. Residual: a lease that reuses a
  Free slot while no quarantine is open is not bounded by D-2. That is unchanged from today.
- **Silent degradation by disk.** A D-2 refusal uses the existing `workspace_slot_pool_degraded` code, but the server's `Degraded` is computed from the counts,
  so attention will not show a disk-only refusal. Mitigation: the runner warning line names free and floor bytes, and S2's log line adds context. Accepted (KEEP IT SIMPLE).
- **Activation.** Nothing changes live until an rc carrying S1 is published (human-only) and the server2 runner is recreated through the named
  rollout phase. Server2-temp follows its own recreate. Check after activation: new ledger rows close with `removed: automatic settled-task
  recheck`, and `GET /api/session-runners` shows `maxQuarantinedDirectories: 100`.
- Security, authorization, secrets: none. There is no new route and no credential. S3 widens runner overrides by two named, non-bootstrap keys only.

## Out of scope

CARD-2549 operator verb and terminal-lease measurement (D-7). CARD-2531 attention and ref-protection items. CARD-2541 item 3 (the server2-temp cold-reset
exception needs the server log). CARD-2541 item 6 (SourceLanding PCs for CARD-2440). Unsettled pid-naming lingering rows (D-5). The probe's transient exit 1
(CARD-2623). The rc port (human-only).

## Checklist: sessions waiting for input

Not applicable. No session that waits for input is added or changed.

# CARD-2627 plan: an incomplete holder scan must not leave an abandoned preparation directory in custody/lingering

Task 4cfc95b3 (Plan, tier High). Base `0f028ec621ceb411994d2d29212be1da41869dc0` (origin/master at plan time, fast-forwarded from `3cf04fa825`).
Lane: **Linux** (the slot pool is Linux/server2 only; the fixtures run `/bin/sh` and real Git).
`GET /api/runner-defaults` and `GET /api/session-runners` both timed out (HTTP 000 after 30 s) at 04:5xZ on 2026-12-20,
during the same server outage that returned 502 from 03:59Z to 04:39Z. So this plan uses defaults: omit `--runner` and `--platform`.
Verification is folded into this plan (`## Verification design`). Keep it simple (CARD-2590): one runner file, one new test class, one runbook line.

## Recheck: is the defect still present on master?

Yes. The last change to `RunnerWorkspaceSlotPool.cs` on master is CARD-2546 (`708ae7ba21`, 2026-12-19 03:53Z). It added failure
isolation to `RecoverTransitionAsync` but did not change how the settlement classifies a scan. CARD-2616 (`0b5d33708d`) added only
warnings. No commit after the two incidents (21:31Z and 22:10Z on 2026-12-19) touches the scan or the recheck filter.
CARD-2623 (the probe's transient exit 1) is still in Backlog.

## Root cause (file:line at `0f028ec621`)

1. **The interrupted lease is left in `Leasing`.** `LeaseAsync` picks a Free slot. `PickAsync` then journals `Leasing` with the
   task id, preparation id and `LeaseGeneration++` (`src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs:326-341`) before any
   checkout. The `"leasing"` cut is at `:212`. When the preparation request is cancelled or retried at that point, the directory is
   still detached at the published sha with nothing in it. That matches both incidents: HEAD detached on 836bb95c / a093d6c6, empty
   status, empty stash.
2. **The next preparation for the same task recovers it with no deferral.** `RunnerWorkspaceSlotExecutor.PrepareMirrorAsync`
   (`src/Antiphon.SessionRunner/RunnerWorkspaceSlotExecutor.cs:45-50`) calls `RecoverForMirrorAsync` (`RunnerWorkspaceSlotPool.cs:2404-2415`).
   That calls `RecoverTransitionAsync`, and a non-Rehoming slot settles with `SettleAsync(slot.Id, allowDefer: false)` (`:2431`).
   Startup `RecoverAsync` takes the same path (`:2463-2471`).
3. **One incomplete scan becomes custody/lingering.** `SettleAsync` runs one `ScanHolders` (`:606`). On `!scan.Complete` with
   `allowDefer: false`, `quarantine` is true at once (`:611`) and the directory is quarantined as `custody`/`lingering` (`:625-628`),
   with detail `scan incomplete; budgetMs=5000 exit=1 timedOut=false stderr=` (`HolderDetail`, `:1052-1066`). The bounded
   re-scan that CARD-2403 added (`ScanResetHolders`, `:1025-1038`, `ResetIncompleteScanRetries = 2` at `:31`) is used only by
   the reset and free checks, never by this first holder scan.
4. **No recheck can reach the row.** The slot never got a settled release, so `SettledLeaseGeneration` is null (`:1502-1504`).
   `RecheckSettledQuarantinesAsync` admits a row only if `SettledLeaseGeneration > 0 && TaskId.HasValue` and the row is lingering or
   `IsSettledRecheckableReset`, or if it is a cold-reset clean refusal (`:1740-1745`). An unsettled `custody/lingering` row matches none
   of these, so it stays open until an operator releases it. On server2 the recheck would also stop at
   `scheduled_execution_disabled` (`:1791`). That gate belongs to CARD-2626 item (4) and stays out of scope (D-5).
5. **The rows feed each other.** More than `MaxQuarantinedDirectories` (4) open rows make `LeaseAsync` refuse `workspace_slot_pool_degraded`
   (`:198-204`). That refusal is what made f80cff58 retry, and its own recovery opened the second row.

## Ground truth: card premise vs code

| # | Card assumes | Code at `0f028ec621` | Consequence |
|---|---|---|---|
| G-1 | The holder probe exits 1 with no output, meaning "scan incomplete" | `ProcWorkspaceSlotProcessProbe` maps any non-zero exit to `Complete=false` with an observation (witness `C2403_ProbeCapturesExitAndStderr`) | Confirmed. The probe cause is CARD-2623's, not this card's |
| G-2 | The runner gives up the directory when a preparation is refused or retried | Not by the refusal itself: `PoolDegraded` is thrown before `PickAsync` (`:198-204`), so it creates no slot row. The directory is abandoned by the **next** preparation's `RecoverForMirrorAsync` settling an interrupted `Leasing` row with `allowDefer: false` (`:2431`) | Same effect, more precise trigger. The witness drives the interrupted lease and then the recovery |
| G-3 | The quarantine keeps the live owner's id | `TaskId = slot.TaskId` (`:1501`), and `PickAsync` stamped the live task (`:328`) | Confirmed |
| G-4 | The CARD-2403 recheck accepts only filesystem/reset rows | `IsSettledRecheckableReset` (`:1719-1722`) is `filesystem`/`reset` only, and the filter also needs `SettledLeaseGeneration > 0` (`:1740-1741`) | Confirmed. Reclassifying the row as filesystem/reset would **not** be enough: the row is unsettled (D-2) |
| G-5 | The lingering recheck needs a settled lease generation | Yes (`:1740`) | Confirmed |
| G-6 | Wanted (2): the proof needs no active slot at the path, owner leased elsewhere, a complete empty later scan, clean status and stash, HEAD on origin | `CheckAndRemoveSettledQuarantineAsync` already proves, for unsettled rows (CARD-2440 cold-reset precedent): `active_slot` (`:1782-1784`), the removal gate, ownership without a lease stamp (`:1810`), a complete empty scan (`:1818-1820`), fetch then `UnpushedAsync` on HEAD, reflog and recorded head with **no branch** for unsettled rows (`QuarantineBranch`, `:1735-1736`), markers and `DirtAsync`, then `DisposeScheduledWorktreeAsync`, which repeats dirt, unpushed and nested-repository custody (CARD-2440 `requireLease` null branch) | The proof exists. Only the admission filter changes (D-3). "Stash clean": `refs/stash` is shared with the primary repository, not per worktree, so it is not directory custody, and the existing Pushed proof does not check it either |
| G-7 | Seen twice on 2026-12-19 | Matches step 1: Leasing was cut before checkout, HEAD was still at the Free slot's published sha | Witness W-1/W-2 reproduce this state |

## Decisions

- **D-1 (recommended: bounded re-scan on the no-defer path only).** In `SettleAsync`, use
  `allowDefer ? ScanHolders(slot.Path, ct) : ScanResetHolders(slot.Path, ct, new StrongBox<int>(ResetIncompleteScanRetries))`.
  That is the same two extra attempts CARD-2403 already uses, and a named holder still returns at once. A transient race with an
  exiting process (CARD-2623's diagnosis) clears on the next probe run. Rejected: re-scan on every settle. The deferred path already
  retries minutes apart (`LingerRetries`), and changing it would alter the probe call counts in the CARD-0824/2616 deferral witnesses
  for no gain. Rejected: a timed sleep between attempts. It would put real waits under the executor's mutation gate and into tests.
  Revisit only if CARD-2623 shows back-to-back retries still fail.
- **D-2 (recommended: keep the classification as custody/lingering).** The card offers "classify it as filesystem/reset" as an
  alternative. It would not reach the CARD-2403 recheck anyway, because that filter requires a settled lease generation (G-4). It would
  also relabel a possible holder problem as a filesystem one. Keep the true class and admit the row in the recheck instead (D-3).
- **D-3 (recommended: admit unsettled "abandoned incomplete scan" lingering rows in the existing recheck).** Add
  `IsAbandonedIncompleteScan(entry)`: `custody`/`lingering`, `SettledLeaseGeneration is null`, `TaskId.HasValue`,
  `Error` contains `scan incomplete` and **not** `pid=`. Add it as one more `||` arm of the `RecheckSettledQuarantinesAsync` filter.
  Removal authority stays exactly the existing unsettled-row proof (G-6). A row that ever named a pid never qualifies.
  Rejected: also requiring "the owner's lease points at a different path". The owner may have moved to another runner, settled, or
  have no lease at all. Those are no safer or less safe for this directory. The authority is the directory's own custody plus
  "no active slot at this path", which already holds because the slot re-homed to `-dK+1`. Rejected: a new recheck routine. It would
  duplicate the CARD-2403/2440 proof.
- **D-4 (default: no branch in the unpushed check).** Unsettled rows keep `QuarantineBranch = null`. The recorded branch is the
  **live** owner's branch, which it is still advancing in its new slot. Checking that tip would hold the row while the owner works,
  and it is not this directory's custody. HEAD, the HEAD reflog and the recorded head cover every commit made in this directory.
- **D-5 (default: do not touch the `ScheduledExecute` gate).** On server2, D-3 rows stop at `automatic: scheduled_execution_disabled`
  until CARD-2626 item (4) is decided. D-1 is the part that prevents the incident on server2 today. D-3 heals rows wherever scheduled
  execution is on and heals server2 once CARD-2626 decides.
- **D-6 (default: reuse the existing outcome text and attention code).** The removal closes as `Pushed` with
  `AutomaticQuarantineReason` and `QuarantineAutoReleased`, as CARD-2440 does for unsettled cold-reset rows. No DTO, route or
  operation label changes.
- **D-7 (default: new test class).** `tests/Antiphon.SessionRunner.Tests/C2627AbandonedSlotScanTests.cs`, following the CARD-2546
  precedent (`C2546WorkspaceSlotRecoveryTests`: `[Category("Integration")]`, `[ParallelLimiter<ProcessSpawnLimit>]`,
  `[Timeout(60_000)]` Git floor, `C0824SlotScratch`). It carries its own small scripted `IWorkspaceHolderScan` fake. Adding the
  methods to `C0824WorkspaceSlotResetTests` instead would need five-sample budget rows in `C1722GitTimeoutBudgetTests`
  (`Budget_table_covers_every_git_method`, `:201-240`). The new class is not on that census list.

## Slices (one Code task)

### S1: red (test only)

New file `tests/Antiphon.SessionRunner.Tests/C2627AbandonedSlotScanTests.cs`, with `using static C0824SlotScratch`. The private fake
`AbandonedScan : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan` has a `Queue<HolderScan>` of scripted results and a settable
`Default` (initially complete and empty). It counts `Scans` and `UnlinkScans`. `ScanForUnlink` returns complete and empty.
The shared setup is the interrupted lease:

```
using var scratch = Create();
var scans = new AbandonedScan();
var pool = scratch.Pool(settings, processes: scans);
var a = await pool.LeaseAsync(scratch.RequestA(), ct);
await Release(pool, a, TaskA);                                   // ws-01 Free, detached at the published sha
pool.PhaseCut = cut => { if (cut == "leasing") throw new InvalidOperationException("cut"); };
await Should.ThrowAsync<InvalidOperationException>(() => pool.LeaseAsync(scratch.RequestB(), ct));
pool.PhaseCut = null;
pool.Ledger().Slot("ws-01")!.State.ShouldBe(WorkspaceSlotStates.Leasing);   // TaskId == TaskB (live owner)
var abandoned = pool.Ledger().Slot("ws-01")!.Path;
```

Incomplete result: `new HolderScan(false, [], new HolderScanObservation(5000, 1, false, ""))`, the incident's exact shape.

| V | Method | Arrange / act | Assert (red point at base) |
|---|---|---|---|
| W-1 | `Recovered_interrupted_lease_survives_one_incomplete_scan` | Default settings. Queue **one** incomplete result, then `RecoverForMirrorAsync(TaskB, ct)` | No open quarantine (**red at base: 1 open custody/lingering row**). `ws-01` Free at `abandoned`. `scans.Scans >= 2`. `UnlinkScans == 0` |
| W-2 | `Abandoned_incomplete_scan_row_is_rechecked_while_owner_is_live` | `ScheduledExecute = true`. `Default` = incomplete. `RecoverForMirrorAsync(TaskB)` opens one custody/lingering row with `SettledLeaseGeneration == null`, `TaskId == TaskB`, error contains `scan incomplete` and no `pid=`. Then `Default` = complete. The owner goes on: `b = LeaseAsync(RequestB)` with a fresh preparation, so `b.Path != abandoned`. `Clock.Advance(15 min)`, `MaintainAsync` | Row closed, `Disposition == "Pushed"`, `Directory.Exists(abandoned)` false (**red at base: row open, outcome null**). `b`'s slot still `Leased` to TaskB and `b.Path` exists. `UnlinkScans == 0` |
| W-3 | `Abandoned_row_with_dirt_stays_open` | As W-2, then plant `Plant(abandoned, "late.txt", "x")` before the advance and `MaintainAsync` | Row open, `Outcome == "automatic: dirty_or_status_unknown"`, file present (**red at base: outcome null, never reached**) |
| R-1 | `Recovered_scan_naming_a_pid_is_never_rechecked` | `ScheduledExecute = true`. Queue `new HolderScan(false, [new WorkspaceSlotHolder(4242, "claude", "cwd")])`. Recover, then `Default` = complete, advance 15 min, `MaintainAsync` | Row open, error contains `pid=4242`, `Outcome` null, directory present. Guard: green at base and after. A mutant that drops the `pid=` exclusion or the D-1 named-holder short-circuit turns it red |

W-1 is the card's wanted item (3). W-2/W-3 cover wanted item (2) and its custody boundary. R-1 keeps the existing "a named holder is a
real holder" rule.

Commit `CARD-2627 S1 red: ...` and push, then run CP-1.

### S2: green (product)

`src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs` only:

1. `:606`: `var scan = allowDefer ? ScanHolders(slot.Path, ct) : ScanResetHolders(slot.Path, ct, new(ResetIncompleteScanRetries));` (D-1).
   Each incomplete attempt already logs `WarnIncompleteResetScan` with the probe observation.
2. Beside `IsSettledRecheckableReset` (`:1716-1722`), add a CARD-2627 comment and `IsAbandonedIncompleteScan(QuarantinedDirectoryRecord entry)` (D-3).
3. `:1740-1745`: add `|| IsAbandonedIncompleteScan(entry)` to the filter. `CheckAndRemoveSettledQuarantineAsync` is unchanged: its
   `settled = false` branch already serves unsettled rows (G-6).

`docs/incident-runbook-server2-dispatch.md:182`: after "Those entries do not close themselves.", add one sentence. A custody/lingering row
whose only detail is `scan incomplete` (no `pid=`) and that has no settled lease generation is rechecked automatically when scheduled
execution is on (CARD-2627). On server2 that waits for CARD-2626.

Commit `CARD-2627 S2: ...` and push, then run CP-2 and CP-3 (same build, one run).

## Verification design

Witness-first: CP-1 must be red at the S1 SHA on W-1, W-2 and W-3, each at its named assertion, with R-1 green. Setup failures,
timeouts, skips or zero tests do not count as red.

### Checkpoints

Closed list on the **Linux lane**, no host pin, no `--platform`. Class names were checked at `0f028ec621`. `C2627AbandonedSlotScanTests`
is new and unique. `C0824WorkspaceSlotResetTests*` and `C0824WorkspaceSlotCustodyTests*` match exactly one class each, and the
method operands `C2403_*` and `C0824_CrashAtEachPhaseRecoversNeverDirty*` occur only in their own class (8 + 1 methods, 3
`[Arguments]` cases on the latter). Run one run per committed slice group with `--expected-source-sha "$(git rev-parse HEAD)"`.
Each Min supplies `--min-executed`. Require exact TRX membership in `rows/CP-n/run.trx`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1-red | tests/Antiphon.SessionRunner.Tests -> bin-c2627-red/ | red | `/*/Antiphon.SessionRunner.Tests/C2627AbandonedSlotScanTests/*` | W-1, W-2, W-3, R-1 | 4 executed: 3 failed (W-1 open-quarantine count, W-2 row still open, W-3 outcome null), R-1 passed, 0 skipped | 4 | 8 |
| CP-2 | S2-green | tests/Antiphon.SessionRunner.Tests -> bin-c2627-green/ | green | `/*/Antiphon.SessionRunner.Tests/C2627AbandonedSlotScanTests/*` | W-1, W-2, W-3, R-1 | 4 passed, 0 failed or skipped | 4 | 8 |
| CP-3 | S2-green | tests/Antiphon.SessionRunner.Tests -> bin-c2627-green/ | green | `/*/Antiphon.SessionRunner.Tests/(C0824WorkspaceSlotResetTests*)\|(C0824WorkspaceSlotCustodyTests*)/(C2403_*)\|(C0824_CrashAtEachPhaseRecoversNeverDirty*)` | Regression: CARD-2403 scan and recheck rules, crash recovery through `RecoverAsync` | 11 passed (8 `C2403_*` + 3 crash cases), 0 failed or skipped | 11 | 4 |

Commands:
`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2627-abandoned-slot-scan-incomplete-plan.md --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 8m --total-timeout 8m --hard-wall-timeout 21m --total-timeout-override-reason "CARD-2627 one row at twice comparable p95"`.
At S2 run `--rows CP-2,CP-3 --row-timeout 8m --total-timeout 12m --hard-wall-timeout 25m`, with the same reason.
Exit 75 means `scripts/antiphon checkpoints wait --run <id>` until terminal. Exit 4 means the row was not run (slot timeout). Never run it unleased.

### Existing tests affected

None changed. Impacted classes (CARD-1782 table form):

| Class | Why it is touched | Expected |
|---|---|---|
| `C0824WorkspaceSlotResetTests` (`C2403_*`) | Shares the scan and recheck code. Its scripted settle scan is armed complete, so D-1 adds no probe call | Unchanged, CP-3 |
| `C0824WorkspaceSlotCustodyTests.C0824_CrashAtEachPhaseRecoversNeverDirty` | `RecoverAsync` takes the D-1 path with complete scans | Unchanged, CP-3 |
| `C0824WindowsSlotHolderTests`, `C0824WorkspaceSlotServerTests` (Windows probe) | Use always-incomplete or toggled probes. A no-defer settle now makes up to 3 probe calls with the same outcome | Not run (land-quicker rule). Outcome is identical by construction |
| `C1722GitTimeoutBudgetTests.Budget_table_covers_every_git_method` | The census lists classes. The new class is not on it (D-7) | Unchanged |

No migrations, public DTOs, routes, operation labels, remote script functions or statement budgets change.

## Performance budget

Per [performance standards](../../testing-and-build.md#performance-standards). No exact rows exist yet (n=0 at this base), so these
proxies are measured:

| Batch per SHA | Measured proxy | Expected wall (excluding admission) |
|---|---|---|
| SessionRunner Integration, one class row (CP-1, CP-2) | CARD-2616 plan: n=18 Linux rows, load 6.57–38.83, median 65 s, **p95 242 s** (build/driver 233/19 s). Per case: `C2403_*` p95 1.41–1.72 s and Leasing crash recovery p95 1.454 s (CARD-1722, n=5 and n=10 Linux) | ~90 s: 60 s build, 6 s discovery, 4 cases × ~2–4 s (W-2/W-3 add one recheck with a local fetch), 2 s teardown, ~14 s driver. Row timeout 8 min ≈ 2 × 242 s |
| CP-3 on the CP-2 build | 11 cases × p95 ≤ 1.72 s ≈ 19 s, plus 20 s driver and discovery | ~45 s. Row timeout 4 min |

Shared setup: one `C0824SlotScratch` per case (bare origin and clone, local Git only), injected `FakeTimeProvider` for the 15 min
recheck advance (no real waits), scripted probe (no real `/usr/local/lib` probe). The class keeps the 60 s CARD-1722 Git floor
(`[Timeout(60_000)]`), which is more than 2 × the expected per-case p95. Assembly-local `ParallelLimiter<ProcessSpawnLimit>`.
No AppHost, Docker, database, provider or production runner. Phases to record in the row: build, discovery, per-case, teardown.
Total: two isolated builds, about 3½ min of execution, plus slot admission (45 min broker bound). Nothing here comes near the 30 min Debug threshold.

## Risks (blocker class)

- **Custody (main risk): D-3 adds an automatic removal path while the owner task is live.** Mitigation: removal needs every existing
  unsettled-row proof: no active slot at the path, the workspace-use removal gate, ownership stamp, a complete empty scan, a fresh origin fetch,
  HEAD/reflog/recorded head on origin, no markers, clean status with tracked-index verification, nested-repository custody, and the
  no-follow inventory delete. A row that ever named a pid is excluded. W-3 and R-1 are the boundary witnesses.
- **Availability: D-1 can add up to 2 × 5 s probe budget to a no-defer settle when the probe keeps timing out.** It is bounded and only on
  recovery paths. A transient race clears faster than a manual release (22:24Z vs 21:31Z).
- **Availability (residual, out of scope): on server2 the D-3 recheck stays inert until CARD-2626 decides `ScheduledExecute`.**
  D-1 prevents the incident's transient case there. A persistent probe failure would still open rows that need an operator on server2.
- Data integrity, authorization, secrets: none. No ledger schema change, no new route, no credentials.

## Out of scope

The human-only rc port of CARD-2584/CARD-2618. CARD-2623's probe fix (which proc read fails, logging pid and errno). CARD-2626's
`ScheduledExecute` decision and Review scratch output. No session that waits for input is added or changed, so the parking checklist
does not apply.

## Stage split

One Code task: S1 red, then S2 green. The verification design above is complete, so Code can run it directly.

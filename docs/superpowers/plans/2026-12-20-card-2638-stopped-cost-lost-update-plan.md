# CARD-2638 plan: a walk save must not overwrite a stopped reviewer call's cost on the run total

Card: CARD-2638 "Refresh lost update overwrites the review run cost total". Stage: Plan, folded Verification design (the brief asks for a closed checkpoint table). Base: `origin/master` `cea43182e0`. Lane: Linux (server2 is the global runner default; no `--runner`, no `--platform`).

## Recheck: is the defect still present on master?

Yes. None of the 2026-12-20 lands named in the brief (CARD-2537, 2619, 2631, 2635, 2630, 2626, 2627) touches `ReviewWalk`, `ReviewWalkStore`, `ReviewServiceStore.AddStoppedUsageAsync` or the walk's cost writers. The only later lands on these files are CARD-2309 group A (`5fe5a9b5e2`, executor claim fence) and CARD-2316 C2 (`d2579c4191`, reserved launch and retirement billing). Both keep the shape: the walk adds usage to its tracked `walk.Run.CostUsd`, and EF writes that in-memory absolute value at the next save. The save takes the run write lock, but only after the walk read the run, so the value it writes can be stale.

## Root cause (file:line at `cea43182e0`)

1. A push or recheck Refresh commits the new iteration, wakes the executor and then stops the superseded reviewers: `server/Application/Review/ReviewService.cs:1147` (`executor.Wake()`), `:1149` (`StopReviewersAsync`).
2. The stop adds each stopped call's cost with an atomic increment under the run lock: `server/Infrastructure/Data/ReviewServiceStore.cs:119-121` (`run.CostUsd = run.CostUsd + cost`), called from `ReviewService.cs:1192-1195`.
3. The woken walk loaded `ReviewRun` tracked when its scope started (`ReviewWorkflowExecutor.cs:391`). It adds usage in memory: `server/Application/Review/Execution/ReviewReviewSteps.cs:2332` (reviewer fan-out items) and `server/Application/Review/ReviewWorkflowExecutor.cs:588` (decision and completion steps).
4. It then saves through `ReviewWalk.SaveReviewerIfCurrentAsync` (`server/Application/Review/Execution/ReviewWalk.cs:203-214`) or `ReviewWalk.SaveIfOpenAsync` (`:222-237`). Both take `LockRunWriteAsync` and then call `Work.SaveAsync` (`:211`, `:234`). EF writes `UPDATE "ReviewRuns" SET "CostUsd" = @inMemory`. That value is the run's cost as loaded plus the walk's own usage. Any increment that committed between the load and the lock is overwritten.

`ReviewRun.CostUsd` has no concurrency token (`AppDbContext`), so EF never notices. The manual fix check is already safe: it reloads the run under the lock before `run.CostUsd +=` (`ReviewService.FixCheck.cs:70-79`).

## Ground truth: card premise vs code

| Card says | Code at `cea43182e0` | Verdict |
|---|---|---|
| Wake at `ReviewService.cs:1147`, stop at `:1149` | Same lines | Holds |
| Atomic increment at `ReviewServiceStore.cs:119-121` | Same lines, `ExecuteUpdate` with `run.CostUsd + cost` | Holds |
| Walk `+=` at `ReviewReviewSteps.cs:2332` | Same line | Holds |
| Executor `+=` at `ReviewWorkflowExecutor.cs:569` | Now `:588` (CARD-2309 A2 moved it by 19 lines) | Holds, line moved |
| The stale walk total overwrites the increment | The walk save writes the tracked absolute value under a lock it takes after loading (`ReviewWalk.cs:205-211`, `:224-234`) | Holds |
| Recheck Refresh has the same shape | The `trigger == "recheck"` path runs the same block (`ReviewService.cs:1080-1150`) | Holds |
| C279 tests assert `>=` and hide the loss | `ReviewEndToEndApiTests.SupersededUsage.cs:60`, `:64` | Holds |
| (not stated) Close path | `ReviewService.cs:1602` stops reviewers after a close. A closed run discards walk saves (`ReviewWalk.cs:228-232`), so a close cannot lose the increment. That is why V-8 retires through a close (`ReviewEndToEndApiTests.ReviewerReceipts.cs:33-34`) | Not affected |

## Decisions

- **D-1 (recommended A). How the walk writes the run total.**
  - A, recommended: under the run lock, just before each walk save, rebase the walk's pending cost onto the stored total. The pending cost is EF's current minus original value. The helper reads the stored `CostUsd`, then sets original to stored and current to stored plus pending. Callers and the `+=` sites stay as they are. The lock serialises this with `StopReviewersAsync`, which takes the same lock (`ReviewService.cs:1192`).
  - Rejected B: make `CostUsd` a concurrency token and retry on `DbUpdateConcurrencyException`. Every walk save would need a retry path. That is a larger change for the same result.
  - Rejected C: derive the run total from the sum of its executions at each save. This changes GitHub #214's stored total semantics, adds an aggregate per save, and needs a wider proof.
  - Rejected D: reload the whole run under the lock, as the fix check does. That discards the walk's other in-memory run changes, such as `Status`, `Stage` and `UpdatedAt`.
  - Rejected E: route walk usage through `ExecuteUpdate` increments. Every `+=` site would need a pending field, and a discarded save would need its own reset logic.
- **D-2 (recommended).** Add the helper as `Task RebaseRunCostAsync(ReviewRun run, CancellationToken ct)` on `IReviewWalkStore` (`server/Application/Interfaces/IReviewWalkStore.cs`), implemented in `ReviewWalkStore` (`server/Infrastructure/Data/ReviewWalkStore.cs`) with `db.Entry(run).Property(r => r.CostUsd)` and one `AsNoTracking` scalar read. Application stays EF-free, as `docs/architecture-principles.md` requires.
  - When pending is zero, refresh the in-memory value to the stored one and leave the property unmodified (`IsModified = false`).
  - When the run is not tracked by this context, do nothing.
- **D-3 (recommended).** Call it in both saves, after `EnsureClaimHeldAsync` and the status or current check, immediately before `Work.SaveAsync`. That is `ReviewWalk.cs` between `:208-210` and `:211`, and between `:227-232` and `:234`. Do not call it on the discard or not-current paths. No other save writes `Run.CostUsd`:
  - the executor's `FailRunAsync` and `SupersededAsync` use fresh scopes and never set it;
  - the fix check already reloads the run.
- **D-4 (recommended: leave unchanged).** The C279 end-to-end tests keep `>=`. An exact assertion there would go red only when the interleave happens to occur, which is timing-dependent. The store witness W-1 reproduces the interleave deterministically. Tightening C279 is a possible follow-up, not this card.
- **D-5 (recommended).** Leave the fix check unchanged. It already reloads under the lock.

## Slices (one Code task)

### S1: red (tests and a compiling stub)

- `IReviewWalkStore.RebaseRunCostAsync` added, with a doc comment.
- `ReviewWalkStore.RebaseRunCostAsync` stub returns `Task.CompletedTask` (no-op).
- Test fakes gain the member (compile only):
  - `ReviewWalkUnitTests.FakeStore` records `rebase <runId>`;
  - `ReviewShippedRangeSelectionTests`' store throws `NotSupportedException`, like its other unused members.
  - The `DispatchProxy` stores throw on any unknown member. They never reach a walk save, because none of them supports `LockRunWriteAsync` except `ReviewWorkflowExecutorUnitTests`, which uses it only for `FailRunAsync`. They need no edit.
- New tests in `tests/Antiphon.Server.Persistence.Tests/Infrastructure/Phase9ReviewWalkStoreTests.cs`:
  - W-1 `C2638_a_walk_save_adds_its_cost_to_a_stopped_call_cost_committed_after_it_read_the_run`. Seed a Running run with `CostUsd = 0.010m` and one Agent execution. Context A loads the run tracked. Context B, in its own transaction, takes `ReviewWalkStore.LockRunWriteAsync(dbB, …)` and runs `new ReviewServiceStore(dbB).AddStoppedUsageAsync(run, execution, usage{CostUsd = 0.00125m, InputTokens = 100}, captureOutbox: false)`, then commits. Context A does `run.CostUsd += 0.020m`, begins a transaction, locks, calls `RebaseRunCostAsync`, saves and commits.
    - Decisive assertion: the stored run `CostUsd` is `0.03125m` (red with the stub: `0.030m`).
    - Then: the tracked `run.CostUsd` equals the stored value, and the execution's stored `CostUsd` is `0.00125m`.
  - W-2 `C2638_a_walk_save_with_no_cost_of_its_own_keeps_the_stopped_call_cost`. The same interleave, but context A changes only `UpdatedAt`.
    - Stored `CostUsd` is `0.01125m`. That is green with the stub too: EF writes only modified columns, and this guards the zero-pending branch.
    - Then the tracked `run.CostUsd` is `0.01125m`. That is red with the stub (`0.010m`) and the decisive assertion.
- `tests/Antiphon.Server.Review.Tests/Review/ReviewWalkUnitTests.cs`, W-3: the expected call sequences gain `rebase <runId>` immediately before `save`:
  - `An_open_run_is_saved_under_its_lock_and_a_closed_one_is_discarded`: the open half only;
  - `A_reviewer_is_saved_in_its_own_transaction_only_while_its_iteration_is_current`: the current half only;
  - `C2309_a_walk_that_lost_its_claim_discards_its_changes_and_throws(open|reviewer)`: the held-claim half only.
  - The discard, not-current and claim-lost sequences stay without `rebase`, which proves it is not called there.
- Commit: `CARD-2638 S1 red: stale walk total witnesses (W-1, W-2) and rebase-before-save sequence (W-3) with a no-op stub`. Run CP-1 and CP-2.

### S2: green (product)

- `ReviewWalkStore.RebaseRunCostAsync` implemented per D-2.
- `ReviewWalk.SaveReviewerIfCurrentAsync` and `SaveIfOpenAsync` call `await Store.RebaseRunCostAsync(Run, ct)` per D-3, with a one-line comment citing CARD-2638.
- `docs/session-runtime-invariants.md` needs no change: this is review accounting, not session runtime.
- Commit: `CARD-2638 S2 green: a walk save adds its pending cost to the stored run total under the run lock`. Run CP-3 and CP-4.

## Verification design

Witness-first. W-1 reproduces the card's interleave deterministically: a tracked run is loaded, a stop increment commits, and then the walk saves under the lock. W-2 guards the zero-pending branch. W-3 proves that both real walk saves call the rebase under the lock and before the save, and never on a discard. Together W-1 and W-3 cover the store semantics and the wiring. The end-to-end push race is timing-dependent and is not a checkpoint (D-4).

| Witness | Layer | Red at S1 (stub) | Green at S2 |
|---|---|---|---|
| W-1 | Postgres, isolated schema, two contexts | Stored `0.030m` vs expected `0.03125m` | Passes |
| W-2 | Same | Tracked `0.010m` vs expected `0.01125m`; stored assertion already green | Passes |
| W-3 (4 cases) | Unit, in-memory fakes | Sequences lack `rebase <id>` | Passes |
| R-1 | The existing 4 `Phase9ReviewWalkStoreTests` and `A_new_execution_is_added_through_the_store_and_joins_the_run` | Green | Green |

### Checkpoints

Closed list on the **Linux lane**, no host pin, no `--platform`. Class names were checked at `cea43182e0`:
- `Phase9ReviewWalkStoreTests` and `ReviewWalkUnitTests` are each one class, and the filters name them exactly, so there is no suffix collision;
- `C2638_*` occurs only in the new methods.

Run one run per committed slice group with `--expected-source-sha "$(git rev-parse HEAD)"`. Each Min supplies `--min-executed`. Require exact TRX membership in `rows/CP-n/run.trx`. Red rows run in their own run, so the green receipt validates on its own.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1-red | tests/Antiphon.Server.Persistence.Tests -> bin-c2638-red-persist/ | red | `/*/*/Phase9ReviewWalkStoreTests/(C2638_*)` | W-1, W-2 | 2 executed, 2 failed (W-1 stored total, W-2 tracked value), 0 skipped | 2 | 4 |
| CP-2 | S1-red | tests/Antiphon.Server.Review.Tests -> bin-c2638-red-review/ | red | `/*/*/ReviewWalkUnitTests/*` | W-3, R-1 | 5 executed: 4 failed (open, reviewer, C2309 open, C2309 reviewer), 1 passed (`A_new_execution_*`), 0 skipped | 5 | 6 |
| CP-3 | S2-green | tests/Antiphon.Server.Persistence.Tests -> bin-c2638-green-persist/ | green | `/*/*/Phase9ReviewWalkStoreTests/*` | W-1, W-2, R-1 | 6 passed (4 existing + 2 new), 0 failed or skipped | 6 | 4 |
| CP-4 | S2-green | tests/Antiphon.Server.Review.Tests -> bin-c2638-green-review/ | green | `/*/*/ReviewWalkUnitTests/*` | W-3, R-1 | 5 passed, 0 failed or skipped | 5 | 6 |

Commands:
- At S1: `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2638-stopped-cost-lost-update-plan.md --rows CP-1,CP-2 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 10m --total-timeout 15m --hard-wall-timeout 30m --total-timeout-override-reason "CARD-2638 two rows at twice measured p95"`.
- At S2: the same command with `--rows CP-3,CP-4`.
- Exit 75 means `scripts/antiphon checkpoints wait --run <id>` until terminal. Exit 4 means the row was not run (slot timeout). Never run it unleased.

### Existing tests affected

Migrations: none. Public DTOs and routes: none. Operation labels: none. Remote script functions: none. Statement budgets: none. No statement-budget test covers walk saves (searched `StatementBudget`/`CommandCount`/`QueryCounter` over `tests/`). Impacted classes (CARD-1782 table form):

| Class | Why it is touched | Expected |
|---|---|---|
| `ReviewWalkUnitTests` (3 methods, 4 cases) | Exact call-sequence assertions gain `rebase <id>` before `save` (W-3) | Changed, CP-2 red, CP-4 green |
| `ReviewShippedRangeSelectionTests` | Its `IReviewWalkStore` fake must implement the new member (throws, never called) | Compile only; not run (land-quicker rule) |
| `ReviewContextPlanTests`, `ReviewPackSizeTests`, `ReviewReviewerRowsTests`, `ReviewThreadVerdictTests`, `ReviewWorkflowExecutorUnitTests` | `DispatchProxy` walk stores; none reaches a walk save | Unchanged; not run |
| `ReviewBotRoundLimitGateHoldTests`, `ReviewCallCapWorkflowTests`, `ReviewCliFailureWorkflowTests`, `ReviewEndToEndApiTests` (C279, C2316) | Real EF walk saves now run one extra scalar read under the lock; outcomes unchanged | Unchanged; not run (rc qualification covers them) |
| `DerivedImpactIndexInvariantTests` | `Phase9ReviewWalkStoreTests` gains a reference to `ReviewServiceStore` | Index regenerated by the land protocol (`rebase-onto`); not a row |

## Performance budget

Per [performance standards](../../testing-and-build.md#performance-standards). There are no exact rows at this base. The measured proxies are from the CARD-2309 plan's basis: server2, `30147c63ca`, 2026-12-19, one sample each, loaded at load average 40-58 on 24 cores.

| Batch per SHA | Measured proxy | Expected wall (excluding slot admission) |
|---|---|---|
| Persistence.Tests row with build (CP-1, CP-3) | Build 1m29s, run 12 s, 139 s wall; a `Phase9*` `--no-build` row was 64 s wall | ~2.5 min: 90 s build, ~10 s host and discovery, the new pg tests ~2-4 s each (one `TestDbFixture.CreateIsolatedSchemaAsync` per test), ~10 s for the 4 existing. Row timeout 10 min, more than 2 × 139 s |
| Review.Tests row with build (CP-2, CP-4) | Build 3m20s, first row 281 s wall, `--no-build` rows 29-30 s | ~4.7 min, dominated by the build; 5 unit cases take milliseconds. Row timeout 10 min ≈ 2 × 281 s |

- Total: four isolated builds, two per slice group, about 7-8 min per group plus slot admission. No row approaches the 30 min Debug threshold.
- Phases to record: build, host start and discovery, per-test body, teardown. Build and slot wait are reported separately.
- Shared setup: the assembly-level Postgres `TestDbFixture` exists already, with one isolated schema per W-1 and W-2 test and two `AppDbContext`s on it. No new container, snapshot or clone.
- Child processes per test: zero in setup, product code and teardown, on Windows and Linux alike. No git, CLI or pty-host.
- Clock: no product deadline is exercised. The interleave is ordered by awaits, not by timing, so no fake clock is needed.
- Timeouts: no new test timeout attribute. Row timeouts are as above, about 2 × measured p95 from the one-sample proxy. TestDesign is folded in, so the Code task records the actual row walls in its report.

## Risks (blocker class)

- **Data integrity (the defect class).** Review run cost totals only; no security, authorization or custody exposure.
  - The fix keeps every write under the existing run write lock.
  - The lock is `FOR NO KEY UPDATE` on the run row (`ReviewWalkStore.cs:25-26`). It serialises the rebase read with `StopReviewersAsync` (`ReviewService.cs:1192`) and with other walks.
- R-1: if a future walk save path skips the lock, the rebase reads an unlocked value. W-3 pins the order in both existing saves. The helper's doc comment states the lock precondition.
- R-2: double counting. Pending is EF's current minus original value, and EF resets the original at each successful save. So each walk increment is applied once. A discarded save (`Work.Discard`) drops the change, as before.
- R-3 (unchanged behaviour, note): a superseded walk whose `SaveReviewerIfCurrentAsync` returned false keeps its unsaved tracked changes. The fix changes no rule about which rows a walk saves. Before, a later save would have written stale + delta. Now it writes stored + delta. Either way the delta is included.
- Availability: one extra scalar `SELECT` per walk save, under a lock the save already holds. That is negligible next to the save itself.

## Out of scope

- Tightening the C279 `>=` assertions (D-4).
- Closing CARD-2316's "both totals" half. The orchestrator does that after this lands, as the card asks.
- CARD-2318 S2 (a different shape, per the card).

## Stage split

One Code task, two slices (S1 red, S2 green). Small diff: about 15 product lines over three files, plus tests in two test files.

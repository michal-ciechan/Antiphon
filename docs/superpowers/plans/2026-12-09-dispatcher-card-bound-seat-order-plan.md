# CARD-2121 — Older card-bound rows claim a freed host seat first

A full admission pass still sorts every sibling-inspected card-bound Worktree row after every row that has not been marked attempted. A newer card-less row therefore takes the next freed runner seat. Change that full-pass order so only a card-bound inspection-gate row with no retained result sorts last. Source checked against `3e309545f3d332a69e986adc21e48a98eb844896`. Investigate `c82f55b5` (Succeeded) is the evidence; it wrote no repo file.

## Ground truth

| What the defect assumes | What the source does |
|---|---|
| The full pass sorts inspected card-bound rows last. | `DispatchQueuedAsync` is `RunAdmissionPassAsync(null)` (`AgentTaskDispatcher.cs:414`). `DispatchCoreAsync` loads the queue `orderby CreatedAt` only (`:579`) and, when `ready` is null, sorts `Attempted == true` last (`:722-724`). `OrderBy` is stable, so CreatedAt remains the order inside each group. There is no `ThenBy Id` on that pass. |
| Card-less rows never become attempted. | The inspection gate is Worktree, `CardId` set, no worktree path, no repair source, no source-landing operation (`:1087-1091`). Other rows skip it. |
| The attempted mark outlives the result. | `TryEnqueue` records it (`CardSiblingInspectionQueue.cs:71`) and keeps it (`:53`, `:72-73`). `Reconcile` removes it only when the row leaves the queue (`:55-59`). `Invalidate` (`:82`) drops the result and leaves the mark. A later enqueue refreshes the timestamp, including after `RetainedResultMaxAge` (10 minutes, `SiblingInspectionResults.cs:18`). |
| The freed seat is the runner occupancy check. | A retained or missing result is handled in the gate, which returns before `RemoteHoldForAsync`. The runner seat is `occupied >= capacity` at `:1579-1586`. The local cap at `:884-900` runs before the gate and does not apply to a runner-bound row. |
| Fairness is a different question from the seat. | `C1349_InspectionQueueRecovers` argument `fairness` (`DispatcherSiblingInspectionSchedulingTests.cs:374-386`) asserts the newest unattempted row is enqueued while 32 held results are consumed. A hold result is invalidated and returned (`AgentTaskDispatcher.cs:1117-1130`). That visit does not call `TryEnqueue`. |
| Ready-waiter passes are not this bug. | When `ready` is not null the loop keeps snapshot order (`:724`). `C1457_partial_ready_pass_preserves_unrelated_inspections` depends on that. |

## Decisions

- **D-1. Demote only a gate row that has no retained result.** In the `ready is null` branch only, replace the `Attempted` sort with:

  `OrderBy(demote).ThenBy(CreatedAt).ThenBy(Id)`

  `demote` is true only when the queue is registered, the row matches the gate at `:1087-1091`, and `HasRetainedResult(task.Id)` is false. False sorts first. Every other row, including a gate row whose result is still retained, stays on CreatedAt then Id, so an older ready card-bound row reaches `:1579` before a newer card-less row. Demoted rows use the same CreatedAt then Id key among themselves. Rejected: clearing `Attempted` when a result is cached. The mark would still be a second source of truth, and the 32-marker trim could still change order. Rejected: demoting every `CardId` row. Shared, ReadOnly, repair, and source-landing rows never receive a result, so they would stay last for as long as they were queued. Rejected: sorting inside the ready-waiter pass.

- **D-2. Read the retained result without consuming it.** Add `SiblingInspectionResults.HasRetainedResult(Guid)` and forward it from `CardSiblingInspectionQueue`. Under the same lock as `Peek`, return true only when the entry is completed, not cancelled, has a non-null result, and its age is strictly under `RetainedResultMaxAge`. Do not evict, cancel, or compare intent. `Peek` remains the only authority that admits the row, and it still evicts a mismatched, skipped, cancelled, or expired entry when the row is visited. A mismatched entry can therefore sort with the ready rows for one pass and then fail `Peek` without taking the seat. Rejected: calling `Peek` from the sort. Rejected: building `CardSiblingInspectionIntent` in the sort. `ConfiguredDefaultAsync` reads the store per row, and the loop already does that when the row is visited.

- **D-3. Leave the local cap where it is.** Runner-bound rows, which are the observed defect, reach the gate before the seat check, so a demoted row is still enqueued on that pass. The local cap at `:884` returns before the gate. A demoted local gate row is inspected on a pass only when local occupancy is still below the cap at its visit. A pass whose last local seat is taken by an earlier ready row does not enqueue it. That delay lasts until a later pass still has a free local seat when the demoted row is reached. This slice does not move the gate above the local cap, the scope lease, model holds, the root budget, or the repair hold. Rejected: hoisting the gate. That would start inspections for rows those earlier holds currently skip.

- **D-4. Keep the fairness admission.** Do not sort a missing result first. On the fairness pass the 32 held results are still retained, so those rows are not demoted. The unattempted row is demoted and visited last. The held visits invalidate and return. The unattempted row then enqueues. `Attempted` on that newest id becomes true, outstanding is 1, and in-flight is 1. The next pass requeues the invalidated holds up to the in-flight cap.

## Slices

| Slice | Files and scope |
|---|---|
| S1 | `AgentTaskDispatcher.DispatchCoreAsync` sort only, plus the predicate. `SiblingInspectionResults` and `CardSiblingInspectionQueue` gain the non-consuming read. Tests land in `DispatcherSiblingInspectionSchedulingTests` (new partial file allowed). No other caller starts using the read. |

**Existing tests affected.** The new seat witness and the new fairness control below. `C1349_InspectionQueueRecovers` stays as it is, including the assertion at line 379. `C1457` stays on snapshot order. No migration, public DTO, route, operation label, or remote script function. The queue query text is unchanged, so statement budgets do not move. `server/Application/Services/AgentTaskDispatcher.cs` is also on the `land-notification` glob in [tests/impacted-classes.json](../../../tests/impacted-classes.json). Ordinary Code scope is the two new methods. Merge and rc qualification use that table for the wider set. [Impacted class guidance](../../testing-and-build.md#impacted-classes-card-1782)

This stays inside the dispatcher and the in-memory inspection store. The store still has no claim or launch authority. No layer or project-reference change.

## Starvation

Card-less rows wait only for older rows that are not demoted: older card-less rows, and older gate rows that still have a retained result. A result-less gate row sorts after all of them, so it cannot take the seat ahead of a card-less row. A hold or error result sorts by CreatedAt and then returns before `:1579`, so it does not consume the seat. A go result is eligible for at most `RetainedResultMaxAge` (10 minutes) and leaves the queue when the claim commits. After expiry the row demotes until a new result is retained. A newer gate row does not jump an older card-less row.

Inspection throughput on the runner path is the same pass: the gate runs before the seat check, and the loop does not stop when the host is full. Admission stays bounded by `InFlightCapacity` 32, the inspection channel of 32, and the two workers. The local residual is D-3.

## Marker cap

`TryEnqueue` still stores the timestamp and, when the dictionary exceeds 32, removes the oldest id (`CardSiblingInspectionQueue.cs:71-73`). The full-pass sort no longer reads that dictionary. Dropping the oldest mark cannot promote a result-less row or demote a row that still has a result. A row that re-enqueues after expiry refreshes its mark and stays demoted until a result is retained. The fairness control's newest id is the one just written, so the trim removes a different id and `Attempted` on the newest id stays true. Seat order and the 32-mark dictionary are independent after S1. Enqueue admission remains the channel and the in-flight cap.

## Restart

Server only. `AgentTaskDispatcher` runs in the server process. Runner and client binaries do not contain this sort. Plan and the test runs need no restart. A master land does not restart the server. The running server keeps the old order until that server process is restarted. No setting change.

Catalogue and runner-defaults reads on 2026-12-09 both returned HTTP 200. The configured global default was not accepting new work. Another catalogue entry was eligible and accepting. These checkpoints run in the assigned worktree through the checkpoint tool. Omit `--runner` and `--platform`. Do not pin a host. The lane is portable server Integration.

No new session waits for input.

## Performance budget

One `tests/Antiphon.Tests` build per green row, native output redirected only by the checkpoint `bin-c2121-seat/` path. The class is `Integration` and `Slow`, with the assembly-local `ProcessSpawnLimit`. This is not a Unit shard. Downstream land-notification classes are the rc/Merge impacted-classes set, not this row. No mutant run.

| Phase | Provisional allowance |
|---|---|
| Slot admission | Separate from execution. November build-slot census p90 was 421 s. The row takes its own slot. Exit 4 means the row did not run. |
| Build | About 9 minutes. November Linux census of `Antiphon.Tests` builds: median 507 s, p90 784 s, mixed load, 105 builds. Not a p95 of this row. |
| Startup and data | About 60 s. The shared PostgreSQL template is once per run. Each test clones one isolated schema. One scratch repository per fixture. No AppHost and no live runner. |
| Body | Seat witness: one real inspection, two `DispatchQueuedAsync` passes, one admission. Control: the existing 32-inspection drain. The in-test note records a Windows maximum of 23.4 s and a 48 s absolute cap. Linux duration for that drain is unmeasured. Provisional body for both methods together: 3 minutes. |
| Teardown | Schema and repository disposal, inside the body envelope. |

No measured p95 exists for these methods. The 15-minute `EstimatedMinutes` is a provisional sample gap for this card, chosen so the importer's `max(15, 3 × estimate)` row deadline is 45 minutes, above twice the 12-minute build-plus-body envelope. Do not add sampling runs in Code. The red witness uses the same envelope and a separate `bin-c2121-seat-red/` output, with `--row-timeout 20m`. Record SHA, platform, and phase times in the ignored checkpoint receipt, TRX, and phase journal. Mark missing phases unknown. An observed execution over 30 minutes goes to Debug with that receipt. [Performance standards](../../testing-and-build.md#performance-standards)

## Verification design

Commit the two tests before the production edit. On that commit, run the seat method only. The required red failure is the contest assertion: after the seat is freed, the newer card-less row is admitted and the older card-bound row is still queued. A build failure, a fixture exception, or zero executed tests is not that red. The control method must already pass on that commit. Commit the production edit after the red receipt, then run the green row below. Refresh the edited source timestamp before the green build so the row does not reuse the red DLL.

`OlderCardBoundRow_ClaimsFreedHostSeat_BeforeNewerCardlessRow` calls `DispatchQueuedAsync`, not `TickAsync`. Use `SiblingInspectionFixture` so the result is a real completed inspection. Register a runner directory whose declared capacity is 1, and do not add a host-budget row, so the effective cap is that declared capacity. Occupy it with one `Running` session on that runner. The older row is a gate task (`NewTask`) with an earlier `CreatedAt`, `Attempted` true, and `Peek` non-null with no hold, before the freeing pass. The newer row is Worktree, `CardId` null, same runner, `CreatedAt` at least one second later. The full pass admits nobody while the session is running. Mark the session `Exited` so `CountRunnerOccupancyAsync` drops it, then call `DispatchQueuedAsync` again. Before adding the card-less row, the same method admits the card-bound row alone on a free seat and records that outcome (Dispatched, or Queued with the claim committed and remote prep in flight — whichever this provider already does). Restore the occupant, add the card-less row, and assert that same outcome on the older row only. The card-less row stays Queued, with no session and not the prep owner. That contest assertion is the red witness.

`UnattemptedInspection_IsEnqueued_AheadOfHeldRequeues` is the fairness control. Reproduce only the `fairness` branch of `C1349_InspectionQueueRecovers`: 33 card-bound rows, a pending land so results are holds, the blocked wave, the drain, `HoldNextWave`, one pass. Assert the newest id is `Attempted`, outstanding is 1, and in-flight is 1. Leave the existing parameterized method unchanged. The method-segment filter cannot select one argument of that method, so the control is its own method. It passes before and after S1.

No mutation run is commissioned.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2121-seat/` | portable-server-seat-order | `/*/Antiphon.Tests.Application/DispatcherSiblingInspectionSchedulingTests/(OlderCardBoundRow_ClaimsFreedHostSeat_BeforeNewerCardlessRow*)\|(UnattemptedInspection_IsEnqueued_AheadOfHeldRequeues*)` | V-1, V-2 | both methods, 0 failed/skipped | 2 | 15 |

The red witness is not a green row. Its filter is `/*/Antiphon.Tests.Application/DispatcherSiblingInspectionSchedulingTests/OlderCardBoundRow_ClaimsFreedHostSeat_BeforeNewerCardlessRow`, `--min-executed 1`, output `bin-c2121-seat-red/`. Neither method name is a prefix of another test. The class name has no suffix collision.

# Why missed: C1307 row-cancel tests read the runner's checkpoint binding

CARD-2731. On server2, `C1307CliCancellationTests.Main_interrupt_reaches_command_and_unsubscribes` and
`Direct_row_cancel_reaches_slot_and_driver` hit their 2-minute hang guard every time. The row never reached the fake
slot client or driver. Both tests build a `CheckpointApp.Runtime` without an `EnvironmentLookup`, so they read the
process environment. A server2 pool delegate carries `ANTIPHON_CHECKPOINT_WORKTREE=<its mirror>` and
`ANTIPHON_CHECKPOINT_HOLD_GIB`, which `AgentTaskDispatcher` sets. With those set, `TaskStorageAdmission` refuses the
test's temp repository before the slot probe (`checkpoint_wrong_worktree assigned=/work/worktrees/ws-25-d9
selected=/tmp/...`, exit 2). The tests waited on a barrier the row would never reach. The product is correct: a real
row in the assigned mirror, cancelled with SIGINT, exits 130, ends its processes and releases its lease. A real
`stop` exits 130 with `supported-stop` and ends the executor and row processes. Its lease is reclaimed by the broker's
90 s renew grace.

## Introducing commit/card

introducing commit/card: afed346847008bce96a49078d9f6a4c556f43949 (CARD-2269 S1). The card suspected
936a8d126bc68c272d675ca5612a54bfcdc47083 because that commit edited the test file, but its only change there was
removing `KeepOutputs = true` from `NewRun`, which neither failing test uses. Its RunScheduler and CheckpointApp diff
removes confinement and cleanup steps, not the lease release or stop path.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- CARD-2269 S1 Review: could not be read from server2 in this task (the card CLI timed out). The S1 commit changed
  `CheckpointAppTests`, `RowVerbTests` and `DelegateBundleLaunchTests`, and those are the classes its checkpoint rows
  name. `C1307CliCancellationTests` was not in the selection.

## Outside the selection

why the failing test was outside that selection (lane/category/path):

- Selection: the derived impact index has no edge from `tools/Antiphon.Checkpoints/Execution/RowCommand.cs` or
  `TaskStorageAdmission.cs` to C1307. The class reaches them only through `Program.RunAsync`, and no
  impacted-classes row named it.
- Lane: Linux rc cuts and nightly runs are not pool delegates, so the binding is absent and the tests pass there.
  Windows desktop delegates have no remote mirror binding either. Only a server2 delegate that selects C1307 sees the
  refusal, so the first such delegate after CARD-2269 landed found it.
- Category: Unit, path `tests/Antiphon.Tests/Checkpoints/C1307CliCancellationTests.cs` (built in
  `tests/Antiphon.Tests.Checkpoints`).

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`tools/Antiphon.Checkpoints/Execution/{RowCommand,TaskStorageAdmission}.cs` -> `/*/*/C1307CliCancellationTests/*`

This entry was added as the `checkpoint-row-admission` kind. A change to row admission now selects C1307 in Code and
Review, and on server2 those tasks run with the binding set. The fix also makes the tests hermetic: the unbound cases
pass `EnvironmentLookup = _ => null`. `Direct_row_cancel_reaches_slot_and_driver` runs each phase again under an
explicit runner binding for its own repository, so every lane exercises the bound admission path. A row that ends
before its barrier now fails at once with its exit code and output instead of at the hang guard.

## Exemption

none

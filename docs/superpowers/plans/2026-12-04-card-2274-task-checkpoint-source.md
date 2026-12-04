# CARD-2274 task checkpoint source proof

S1 changes the checkpoint tool and its CLI launchers. Default task rows bind to
HEAD using Git's tracked checks. Strict source inventory and optional detached
execution remain available to release tooling. Explicit cleanup uses the existing
current-process output ledger.

## Verification design

- V-1 exercises the default row in a real Git fixture with ignored and untracked
  inputs, counts source-inventory reads, verifies the receipt, and checks that
  hidden index flags and tracked edits prevent commit binding. The nested-root
  repair exercises a flagged sibling through the row entry point and checks the
  recorded worktree root.
- V-2 exercises the deprecated alias with a valid MSBuild `CallTarget` and checks
  the explicit strict modes through the existing inventory and detached cases.
- V-3 exercises output retention and explicit cleanup with pre-existing native
  and foreign outputs. It also checks receipt and cleanup custody contracts.
- V-4 checks that the rc prerequisite proof and repository guards still hold.
- V-5 qualifies a complete Merge case roster with explicit strict source
  evidence and checks that head mode, absent mode and a missing case are refused.
- R-1 runs the tool itself from the assigned worktree with committed HEAD as the
  expected commit, inspects the fresh TRX per class and retains the original
  receipt lines. It also runs the live-lane catalog and digest checks,
  evidence-diff against the full task base, and merge-tree against fetched master.

All selections are class-bounded. No assembly-wide or Unit-lane run is needed.
The Linux evidence covers the new portable Git and MSBuild paths. Existing
Windows-specific custody cases retain their native placement. The estimated
serial cost is 25 minutes across three project builds. No positive-control pack
was commissioned in this slice.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Tests.Checkpoints -> bin-c2274-v2-tool/ | checkpoint | `/*/*/(CheckpointCleanSourceTests*)\|(CheckpointSourceStateTests*)\|(OutputCleanupTests*)\|(CheckpointLargeStampTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)\|(RowVerbTests*)\|(CheckpointShapeConflictTests*)\|(CheckpointTrackedBaselineTests*)/*` | V-1, V-2, V-3 | all listed, 0 failed | 9 | 12 | true |
| CP-2 | S1 | tests/Antiphon.Tests.Invariants -> bin-c2274-v2-inv/ | contracts | `/*/*/(CheckpointToolProjectContractTests*)\|(TestFixtureCleanupGuardTests*)/*` | V-3, V-4 | all listed, 0 failed | 2 | 3 | true |
| CP-3 | S1 | tests/Antiphon.Tests -> bin-c2274-v2-server/ | guards | `/*/*/(HostCleanupCheckpointReceiptTests*)\|(NightlyPrerequisiteTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(ProcessSpawnLimitTests*)\|(TestLaneCategoryGuardTests*)\|(MergeHighRadiusSubsetTests*)/*` | V-3, V-4, V-5 | all listed, 0 failed | 8 | 10 | true |

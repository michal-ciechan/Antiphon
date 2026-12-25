# CARD-2451: a Held settlement sync debt keeps a finished task's workspace slot - checkpoints

Code task 1ed35f35. No separate plan was written; this file is the closed checkpoint list and the record of what the fix does.

## Change

- `WorkspaceSlotReleaseService.EligibleAsync` refused every terminal task with a Pending or Held settlement sync debt (CARD-0824 D-10). A debt Held `settlement_sync_episode_changed` never leaves Held: `SettlementSyncRecoveryService` only restamps it hourly and never fast-forwards it. On server2 five finished tasks (four Canceled, one Succeeded) kept their slots leased from Nov 18-23 and the pool overflowed into the disk budget check.
- The store now returns each open (Pending or Held) debt's state and reason (`IWorkspaceSlotReleaseStore.ListOpenDebtsAsync`, replacing `HasPendingDebtAsync`), and `WorkspaceSlotReleaseService.DebtHoldsSlot` decides. Pending still holds the slot: its sync compares `RemoteWorktreePath`, which a release clears. Every other Held reason still holds it, `settlement_sync_attempts_exhausted` included (it is re-observed and can become Ready). Only Held `settlement_sync_episode_changed` does not.
- The runner's release still quarantines a slot with unpushed commits or dirt. The debt row, its attention warning and ref protection are unchanged.
- `docs/session-runtime-invariants.md` (Runner workspace slots) says so.

Not changed (card items left for a decision): (a) an operator route to settle or abandon a Held debt, (b) auto-abandoning Held debt after N hours, (c) an alert for a Leased slot of a terminal task. Held reasons other than `settlement_sync_episode_changed` (dirty, diverged, tip not reported, branch not pushed, refusals) also never recover and still hold the slot.

### Checkpoints

One isolated build and one exact filter per row. CP-2, CP-3 and CP-4 reuse CP-1: same project, same After group. `Min` is the TUnit executed count.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2451-tests/` | eligibility | `/*/*/WorkspaceSlotReleaseEligibilityTests/*` | V-1, R-1 | 0 failed | 10 | 15 | false |
| CP-2 | S1 | CP-1 | slot-release | `/*/*/(C0824WorkspaceSlotServerTests*)\|(C0824WorkspaceSlotRoleGateTests*)\|(C1656RecordReleaseHardeningTests*)\|(C1960QuarantineReleaseRouteTests*)/*` | R-2 | 0 failed | 39 | 8 | false |
| CP-3 | S1 | CP-1 | guards-docs | `/*/*/(BootStallDocumentationTests*)\|(C1729LayeringGuardTests*)\|(RcBridgeProbePlatformTests*)\|(RunnerBranchContractDocumentationTests*)\|(SessionRunnerAbsenceEvidenceDocumentationTests*)\|(StandingBootDocumentationTests*)\|(TestLaneCategoryGuardTests*)/*` | R-3 | Combined with CP-3-receiptscan, 0 failed | 12 | 5 | false |
| CP-3-receiptscan | S1 | `tests/Antiphon.Server.ReceiptScan.Tests -> bin-c2451-receiptscan-cp-3/` | guards-docs-receiptscan | `/*/*/ReceiptScanDestinationTests*/*` | R-3 | Run all selected receipt scan cases. Apply the combined expectation in CP-3. | 34 | 5 | false |
| CP-4 | S1 | CP-1 | dispatch-recovery | `/*/*/DelegationDispatchRecoveryBoundaryTests/*` | R-3 | 0 failed | 65 | 15 | false |
| CP-5 | S1 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2451-persist/` | store | `/*/*/(Phase9WorkspaceSlotReleaseStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | V-2, R-3 | 0 failed | 14 | 10 | false |
| CP-6 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2451-inv/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-3 | 0 failed | 1 | 5 | false |

- V-1: `WorkspaceSlotReleaseEligibilityTests.C2451_HeldEpisodeChangedDebtDoesNotHoldTheSlot`: a Succeeded and a Canceled task whose only open debt is Held `settlement_sync_episode_changed` are eligible; beside that row a Pending `runner_sync_lease_busy`, a Held `settlement_sync_attempts_exhausted` or a Held `runner_sync_dirty` debt still refuses (the exemption is per row, not per task).
- V-2: `Phase9WorkspaceSlotReleaseStoreTests` (Postgres): `ListOpenDebtsAsync` returns the Pending and Held rows with their reasons and not the Ready row.
- R-1: `RefusesToReleaseWhileCustodyIsHeld` (5 cases, its Held row has the default `runner_sync_lease_busy` reason) stays refused.
- R-2: the slot release integration classes stay green.
- R-3: the `tests/impacted-classes.json` rows whose globs match this diff (`scripts/antiphon impacted-classes --range 86cd723521..HEAD`): `layering-guard`, `persistence-model-checks`, `test-fixture-cleanup`, `test-lane-category`, plus the classes its filter names.

Red before the fix: commit 0924691a2005532855850c2ca42abab93aaee704 (test only), row CP-1-red: executed=10 passed=8 failed=2 (the two eligible cases; the three controls and the five R-1 cases pass).

Mutation (pending, method-scoped):
- PC-1: make `DebtHoldsSlot` return true for every Held row (drop the reason check); V-1 `(succeeded, null, True)` and `(canceled, null, True)` go red.
- PC-2: make `DebtHoldsSlot` ignore every Held row; V-1 `(canceled, Held:settlement_sync_attempts_exhausted, False)` and `(succeeded, Held:runner_sync_dirty, False)` go red.
- PC-3: make `DebtHoldsSlot` ignore Pending; V-1 `(succeeded, Pending:runner_sync_lease_busy, False)` and R-1 `sync-debt-pending` go red.
- PC-4: make `EligibleAsync` read only the first open debt; V-1 control rows go red when the episode-changed row is first.
- PC-5: drop `Pending` or `Held` from the store's state filter, or project a constant reason; V-2 goes red.

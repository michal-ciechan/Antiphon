# CARD-2868 Session reconciliation lock lifetime

Code de67a476 starts at `a0ca8421f5e81c98164b79ea69c631da81439b4c`. The brief supplies acceptance. There is no separate test design or PC list.

## Verification

- V-1 overlaps reconciliation of a low live ID and a high ended ID with the stall store's ordered PostgreSQL read. Require a real 40P01 before repair. After repair, both finish, both corrections persist, and reservations are in ascending order with a separate non-key write transaction per session.
- V-2 measures a competing writer during a refresh. Hold the reply for 12 seconds on a confirmed PostgreSQL lock wait. After repair the writer finishes before the reply. Record lock request through commit as an upper bound.
- V-3 changes a session before the lock. An ended, replaced, stopping, moved or deleted row must win over the refresh. Check both an absent and an exited reply and the absence of a false exit event.
- R-1 covers failed-save cleanup (CARD-2866), locked evidence reconciliation, legacy alerts, cancellation, owner partitions and ordinary live, missing and terminal outcomes.
- R-2 checks exact statement counts for the affected discovery paths, including no reservation or reload for a listed healthy session or a launch inside grace. Run all arguments of the budget method together.
- R-3 checks the policy, mechanical, platform and layering batch, matched impact globs, analyzer build, evidence diff and merge tree. No OS decision changes.

## Performance budget

One assembly PostgreSQL fixture, one isolated clone per concurrent case, one or two session rows. Use the existing in-process runner and PostgreSQL blocking information. No process starts per new case. Only a confirmed blocked writer pays the 12-second delay. Use the existing 30-second lock-probe deadline. No measured p95 for this selection. Estimates for CARD-2868 are provisional for one red and one green group, including up to ten minutes for the main build. Reuse each project's native build in the group and keep TRX and slot/build times in the checkpoint run directory. Use analyzers on green.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | before | `/*/*/SessionReconciliationExitEvidenceTests/C2868_*` | V-1, V-2, V-3, R-1 | before fix | 8 | 10 |
| CP-2 | red | CP-1 | budgets-before | `/*/*/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-2 | before fix | 14 | 5 |
| CP-3 | green | tests/Antiphon.Tests | reconciliation | `/*/*/(SessionReconciliationExitEvidenceTests*)\|(SessionReconciliationServiceTests*)\|(SessionReconciliationPolicyTests*)/*` | V-1, V-2, V-3, R-1 | pass | 17 | 10 |
| CP-4 | green | CP-3 | budgets | `/*/*/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-2 | pass | 14 | 5 |
| CP-5 | green | CP-3 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-3 | pass | 9 | 5 |
| CP-6 | green | tests/Antiphon.Tests.Invariants | fixtures | `/*/*/TestFixtureCleanupGuardTests/*` | R-3 | pass | 1 | 3 |
| CP-7 | green | tests/Antiphon.Server.PhoneHome.Tests | owner | `/*/*/PhoneHomeReconciliationTests/*` | R-1 | pass | 5 | 5 |

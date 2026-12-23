# CARD-1033 S3 Final supplement

The [frozen S3 manifest](2026-10-12-card-1033-test-design.md#checkpoints) owns CP-5 and CP-6.
Those two rows appear verbatim here to share the verified build in the Final run.
Run CP-5, CP-6, CP-51 through CP-56 and CP-59 through CP-65. CP-57 and CP-58
retain the earlier red subsets covered by CP-6 and CP-56. CP-61 through CP-64
also supply the red-first selection for Review abc5fc42.

Recovery uses only the original charged visit. Pre-S3 queued publication rows keep
their null admission time. An interrupted admission can regain only its own request
link. Missing or ambiguous evidence leaves the request held. Each scheduled request
counts once regardless of the endpoint result. Initial and replayed mirror sends
own one PostgreSQL session lock per endpoint until outcome persistence. No transaction
spans network I/O. A disconnected sender loses ownership and the runner journal
remains responsible for replay of the exact command after a lost reply.
The compiled test classification, contract, layering and process checks share a project.
The changed store and domain paths select the model pair. No migration is generated.
The land recipient path selects the temp family registry. The fixture guard is server-free.
The costs are provisional until comparable task runs provide a p95 under CARD-1404.
All times include build and exclude slot waits. Reuse the worktree build and shared database templates.
No whole assembly, extra service or deployed runner is required.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-5 | S3 | `tests/Antiphon.Tests -> bin-c1033-05/` | portable-entry-policy | `/*/*/CardWorktreeCleanupRecoveryTests/(C1033_DirectAndRecoveryGatesHold*)\|(C1033_PreviewDoesNotMutate*)\|(C1033_UnknownOwnershipStaysHeld*)` | V-1 | all 3 listed methods, 3 results; 0 failed/skipped | 3 | 6 | true |
| CP-6 | S3 | `tests/Antiphon.Tests -> bin-c1033-06/` | portable-admission | `/*/*/CardWorktreeCleanupRecoveryTests/(C1017_ActionBudgetIsShared*)\|(C1033_ScopeAndDedupAreExact*)\|(C1033_AdmissionPrecedesIo*)\|(C1033_ClaimsDoNotHoldDbAcrossIo*)\|(C1033_DiscoveryRemainsOpen*)` | V-2 | all 5 listed methods, 5 results; 0 failed/skipped | 5 | 10 | true |
| CP-51 | S3 | `tests/Antiphon.Tests -> bin-c1033-51/` | policy | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ProcessSpawnLimitTests*)/*` | R-5 and Final guards | 10 named classes | 10 | 6 | true |
| CP-52 | S3 | `tests/Antiphon.Server.Persistence.Tests -> bin-c1033-52/` | model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | persistence-model-checks | 2 named classes | 2 | 3 | true |
| CP-53 | S3 | `tests/Antiphon.SessionRunner.Tests -> bin-c1033-53/` | temp-registry | `/*/*/C1677TempFamilyRegistryTests/*` | temp-family-registry | 3 methods | 3 | 3 | true |
| CP-54 | S3 | `tests/Antiphon.Tests.Invariants -> bin-c1033-54/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | test-fixture-cleanup | 1 method | 1 | 2 | true |
| CP-55 | S3 | `tests/Antiphon.Tests -> bin-c1033-55/` | recovery | `/*/*/CardWorktreeCleanupRecoveryTests/(C1017_ExecuteFalseCannotDelete*)\|(C1017_HistoricalCutoffCannotDelete*)\|(C1017_SettlingFloorCannotDelete*)\|(C1033_ShippedJsonNullPassesStartup*)\|(C1033_CutoffGrammarWithholdsDestruction*)\|(C1033_TimeOnlyCutoffAdmitsNothing*)` | V-1 remaining class | 6 methods | 6 | 5 | true |
| CP-56 | S3 | `tests/Antiphon.Tests -> bin-c1033-56/` | review-repairs | `/*/*/CardWorktreeCleanupRecoveryTests/C1033_Repair*` | V-1/V-2 Review 4538e513 | 7 methods, 10 results | 10 | 10 | true |
| CP-57 | Red | `tests/Antiphon.Tests -> bin-c1033-57/` | red-crash | `/*/*/CardWorktreeCleanupRecoveryTests/(C1033_AdmissionPrecedesIo*)\|(C1033_ClaimsDoNotHoldDbAcrossIo*)` | Red subset of CP-6, use CP-6 for Final | 2 methods | 2 | 5 | true |
| CP-58 | Red | `tests/Antiphon.Tests -> bin-c1033-58/` | red-direct | `/*/*/CardWorktreeCleanupRecoveryTests/C1033_RepairRunBoundEntry` | Red subset of CP-56 after fixture correction | 1 method | 1 | 4 | true |
| CP-59 | S3 | `tests/Antiphon.Tests -> bin-c1033-59/` | request-admission | `/*/*/CardWorktreeCleanupRecoveryTests/C1033_UnadmittedPublicationCannotStrandTask` | V-2 request insertion without a debit | 1 method | 1 | 4 | true |
| CP-60 | S3 | `tests/Antiphon.Tests -> bin-c1033-60/` | admitted-request | `/*/*/WorktreeResidueRecoveryTests/C459_RunIntentPrecedesEnqueue` | R-4 only existing run-bound request fixture caller | 1 method | 1 | 3 | true |
| CP-61 | S3 | `tests/Antiphon.Tests -> bin-c1033-61/` | upgrade | `/*/*/CardWorktreeCleanupRecoveryTests/C1033_HistoricalPending*` | V-1 original authority and restart | 1 method, 3 shapes | 3 | 5 | true |
| CP-62 | S3 | `tests/Antiphon.Tests -> bin-c1033-62/` | publication | `/*/*/CardWorktreeCleanupRecoveryTests/(C1033_BusyPublicationAfterIntent*)\|(C1033_FastPartialPublication*)` | V-2 durable retry cap, queue and recipient | 2 methods | 2 | 4 | true |
| CP-63 | S3 | `tests/Antiphon.Tests -> bin-c1033-63/` | mirror | `/*/*/CardWorktreeCleanupRecoveryTests/(C1033_MirrorAfterIntent*)\|(C1033_MirrorDuringSend*)` | V-2 settled replay and overlapping sends | 2 methods, 3 results | 3 | 5 | true |
| CP-64 | S3 | `tests/Antiphon.Server.Persistence.Tests -> bin-c1033-64/` | retry-store | `/*/*/Phase9WorktreeResidueSweepStoreTests/*` | V-2 retry count and persistence | 2 methods | 2 | 3 | true |
| CP-65 | S3 | `tests/Antiphon.Tests -> bin-c1033-65/` | mirror-receipt | `/*/*/CardWorktreeMirrorReceiptUnitTests/*` | V-2 replay store contract | 1 method | 1 | 1 | true |

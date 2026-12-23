# CARD-1033 S3 Final supplement

The [frozen S3 manifest](2026-10-12-card-1033-test-design.md#checkpoints) owns CP-5 and CP-6.
Only the class under test and these required Final and path-triggered checks are in this slice.
The compiled test classification, contract, layering and process checks share a project.
The changed store and domain paths select the model pair. No migration is generated.
The land recipient path selects the temp family registry. The fixture guard is server-free.
The costs are provisional until comparable task runs provide a p95 under CARD-1404.
All times include build and exclude slot waits. Reuse the worktree build and shared database templates.
No whole assembly, extra service or deployed runner is required.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-51 | S3 | `tests/Antiphon.Tests -> bin-c1033-51/` | policy | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ProcessSpawnLimitTests*)/*` | R-5 and Final guards | 10 named classes | 10 | 6 | true |
| CP-52 | S3 | `tests/Antiphon.Server.Persistence.Tests -> bin-c1033-52/` | model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | persistence-model-checks | 2 named classes | 2 | 3 | true |
| CP-53 | S3 | `tests/Antiphon.SessionRunner.Tests -> bin-c1033-53/` | temp-registry | `/*/*/C1677TempFamilyRegistryTests/*` | temp-family-registry | 3 methods | 3 | 3 | true |
| CP-54 | S3 | `tests/Antiphon.Tests.Invariants -> bin-c1033-54/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | test-fixture-cleanup | 1 method | 1 | 2 | true |

# CARD-0668 Linux child identity

Use the checkpoint reader for the boot ID and start tick. Both the server and the recovery command reference SessionRunner.Contracts. Without the shared reader and observation rule, each would need its own parsing and legacy policy. Store the same opaque generation in the existing journal, verification marker and landing bigint fields. Linux uses the high nibble 8 and the low 60 bits of the first little-endian word of SHA-256 over the 16 .NET GUID bytes and little-endian Int64 kernel start tick. A collision can mistake reuse for a match. It cannot turn a match into reuse. Older recovery rejects negative values. Use the updated server and command together. A live Linux PID with legacy UTC ticks remains unknown even if those ticks match. An absent PID remains recoverable with explicit descendant confirmation. Keep UTC ticks for Windows and for local ordering of a process tree within one reader.

## Verification design

- V-1 reproduces confirmed deletion with a 17-tick offset in a schema 1 journal. Run C668_ConfirmedRecoveryRetainsLiveLegacyJournal alone on the test commit, then in CP-1. Check the refusal, retained bytes and inspector state.
- V-2 checks both readers on the current PID, changing just boot or start, and checks an absent PID. The killed-worker case uses the worker's original bytes after restart. Exercise the real checkpoint and runner readers.
- R-1 checks command classification, leases, verification windows, alarms, fast exits, owned process ordering and cancellation.
- R-2 checks landing recovery, source advancement, persisted witnesses and unknown identity holds.
- R-3 checks all eight matching impact globs, regenerated index, policy, mechanical contract, platform guidance and layering. CP-2 is the requested parallel repository invariant row. Its discovery and mapping checks cover an open set of invariant classes in Antiphon.Tests.
- Native Windows owes RepositoryLeaseWindowsBoundaryTests, LandVerificationWindowNativeTests and the Windows paths of CP-1. No mutation controls specified.

## Performance budget

The first Linux build and regression ran in about five minutes including 42 seconds of admission. Allow six minutes for the main build and journal host, five for concurrent invariants, one to four per other row including discovery and teardown. The provisional sum is 28 minutes before overlap and broker waits. Collect the CARD-0668 foreground sample under .antiphon/checkpoints, retaining TRX and phase timings. No p95 estimate or timeout changes. Share one main build and existing isolated database schemas. The new cases use the test PID and at most one temporary journal, zero CLI starts on either OS, no sleeps or timed deadlines. The existing crash worker already owns the process limiter and independent Git child. Its additional reads start no processes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | tests/Antiphon.Tests | journal | `/*/*/(RepositoryChildRecoveryTests*)\|(RepositoryChildJournalInspectorTests*)\|(RepositoryMutationLeaseTests*)\|(RepositoryMutationLeaseDescribeTests*)\|(RepositoryMutationLeaseOwnerTests*)\|(LandVerificationWindowTests*)\|(RunnerAlarmCoordinatorTests*)/*` | V-1, V-2, R-1 | all listed, 0 failed | 55 | 6 |
| CP-2 | S1 | CP-1 | invariants | `/*/*.Invariants/*/*` | R-3 | all listed, 0 failed | 300 | 5 |
| CP-3 | S1 | CP-1 | processes | `/*/*/(LandingGitTests*)\|(OwnedProcessTreeTests*)\|(ServerGitProcessTests*)\|(ProcessSpawnLimitTests*)/*` | R-1 | all listed, 0 failed | 48 | 3 |
| CP-4 | S1 | CP-1 | recovery | `/*/*/(AgentTaskLandRecoveryTests*)\|(LandRecoveryWitnessUnitTests*)\|(RepairSourceRecoveryLandingTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(LandRecoveryCheckoutTests*)\|(LandRecoveryIgnoredNestedRepositoryTests*)\|(LandRecoveryIgnoredObstructionTests*)/*` | R-2 | all listed, 0 failed | 30 | 4 |
| CP-5 | S1 | CP-1 | policy | `/*/*/(DerivedImpactIndexTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-3 | all listed, 0 failed | 24 | 2 |
| CP-6 | S1 | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/(RepositoryMutationLeaseInvariantTests*)\|(RepositoryChildRecoveryCommandInvariantTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-3 | all listed, 0 failed | 3 | 1 |
| CP-7 | S1 | tests/Antiphon.Tests.Scripts | recovery-command | `/*/*/RepositoryChildRecoveryCommandTests/*` | R-1 | all listed, 0 failed | 14 | 1 |
| CP-8 | S1 | tests/Antiphon.Server.Git.Tests | git | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-1 | all listed, 0 failed | 2 | 1 |
| CP-9 | S1 | tests/Antiphon.Server.LandProtocol.Tests | protocol | `/*/*/(AgentTaskLandApprovalRecoveryTests*)\|(AgentTaskLandSourcePersistenceTests*)/*` | R-2 | all listed, 0 failed | 10 | 1 |
| CP-10 | S1 | tests/Antiphon.Server.Persistence.Tests | stored-witness | `/*/*/Phase9LandRecoveryWitnessStoreTests/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-11 | S1 | tests/Antiphon.Tests.Checkpoints | proc | `/*/*/ProcStatVanishedReadTests/*` | V-2 | all listed, 0 failed | 5 | 1 |
| CP-12 | S1 | tests/Antiphon.SessionRunner.Tests | shared-reader | `/*/*/(C1677TempFamilyRegistryTests*)\|(Card1619LinuxStopIntentTests*)/*` | V-2, R-3 | all listed, 0 failed | 6 | 2 |

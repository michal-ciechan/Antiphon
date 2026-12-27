# CARD-2766 platform skip verification

Code task 23539199 used CP-1 through CP-11 on Linux. The round 1 repair adds
RowRedirectTests to CP-1 and the receipt contract to CP-12.
Reuse each build within a run. Estimates exclude
the slot queue. The extra linked test projects share one solution-filter build
and use a focused portable smoke per project.

- CP-1 drives the real receipt validator with recorded Linux, Windows and unknown
  hosts. RowRunner uses its injected platform for both hosts. Missing tools,
  a marker for the current host and zero executions must fail. Split rows use
  the same minimum in execution, merge and receipt validation.
- CP-12 covers rostered skips with a passing control and refuses zero executions.
- CP-4 and CP-5 cover the raw skip limits, roster closure, release verdict,
  platform guidance, layering and other repository invariants.
- CP-6 keeps the complete 125-case floor. Other-host skips reduce the required
  executions and remain skips in the result.
- On native Windows, check that the Linux gate and attribute both leave
  ` [requires:linux]` in the TRX, including the C2061 and DelegateWatch cases.
  Run the Windows placement filters and native fixture audits separately.
  A Linux skip leaves its Windows test pending.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | tests/Antiphon.Tests.Checkpoints | C2766-1 | `/*/*/(C2446RetainedPackTrxTests*)\|(CheckpointOrFilterTests*)\|(RowRunnerTests*)\|(RowRedirectTests*)\|(TrxReportTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointReceiptStallBudgetTests*)\|(ProjectReportTests*)/*` | CARD-2766 | pass | 126 | 4 |
| CP-2 | S1 | tests/Antiphon.Tests.Checkpoints.Contracts | C2766-2 | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)\|(CheckpointRecoveryWindowsTests*)/*` | CARD-2766 | pass | 60 | 12 |
| CP-3 | S1 | tests/Antiphon.Tests.Scripts | C2766-3 | `/*/*/(DelegateWatchScriptTests*)\|(DesktopAppHostProcessLifetimeTests*)/*` | CARD-2766 | pass | 10 | 5 |
| CP-4 | S1 | tests/Antiphon.Tests.Invariants | C2766-4 | `/*/*.Invariants/*/*` | CARD-2766 | pass | 79 | 6 |
| CP-5 | S1 | tests/Antiphon.Tests | C2766-5 | `/*/*.Invariants/*/*` | CARD-2766 | pass | 50 | 8 |
| CP-6 | S1 | CP-5 | C2766-6 | `/*/*/(C0824WorkspaceSlotServerTests*)\|(SessionMessageQueueGrokPtyIntegrationTests*)\|(SessionMessageQueuePtyIntegrationTests*)\|(AgentTaskLandPublicationTests*)\|(ScriptHarnessWindowsOwnershipTests*)/*` | CARD-2766 | pass | 125 | 14 |
| CP-7 | S1 | CP-5 | C2766-7 | `/*/*/(HostCleanupCheckpointReceiptTests*)\|(WindowsUnitPlatformAdmissionTests*)\|(NativeLinuxPolicyExecutionTests*)\|(ExpectedPlatformSkipRosterTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(ProcessSpawnLimitTests*)/*` | CARD-2766 | pass | 45 | 5 |
| CP-8 | S1 | CP-5 | C2766-8 | `/*/*/C1008PlatformContractTests/(C1050_Guard*)\|(C1050_Remote*)\|(C1050_Rolling*)\|(C1050_Audit*)` | CARD-2766 | pass | 4 | 2 |
| CP-9 | S1 | tests/Antiphon.Agents.Pty.Tests | C2766-9 | `/*/*/(ProcessSpawnLimitTests*)\|(NativeLinuxPolicyWitnessTests*)/*` | CARD-2766 | pass | 4 | 3 |
| CP-10 | S1 | tests/Antiphon.SessionRunner.Tests | C2766-10 | `/*/*/(ProcessSpawnLimitTests*)\|(NativeLinuxPolicyWitnessTests*)\|(C0824WindowsSlotHolderTests*)/*` | CARD-2766 | pass | 5 | 4 |
| CP-11 | S1 | tests/Antiphon.Tests.AssemblyCensus | C2766-11 | `/*/*/(CheckpointLaneCensusTests*)\|(CheckpointAssemblyGuardTests*)\|(RepositoryInvariantRosterTests*)/*` | CARD-2766 | pass | 5 | 6 |
| CP-12 | S1 | CP-5 | C2766-12 | `/*/*/RunCheckpointSourceScriptTests/*` | CARD-2766 | pass | 27 | 3 |

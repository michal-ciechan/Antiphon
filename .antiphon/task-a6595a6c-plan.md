# CARD-2937 checkpoint history verification

The direct Code brief supplies the scope. CP-1 ran RunStateStoreTests before
and after the writer change. CP-2 includes that whole class at the final
source and verifies the five Windows skip markers after the first assembly
receipt was refused. Run it with analyzers. Use serial batches of at most
12 rows. CP-2 exercises every checkpoint logic class because any combination
of scheduler, recovery and receipt paths can publish shared state. Budget
three minutes after slot admission based on the first 124 s of charged
execution with the build and both rows. Estimate the remaining Linux rows
provisionally at one to six minutes per row, with the existing separate
45 minute admission bound and derived execution limits. No new timeout.
Keep native build output within each project group. Record TRX, build
and phase timings under the run ID. See the CARD-2937 section in
docs/test-performance-standards.md for fixture isolation and cost.

V-1 checks all 423 publications, the pack limit, changed fields, legacy
prefixes, append failure and full terminal state. V-2 checks receipt
validation with the source SHA, the unchanged test evidence refusal and
platform-qualified skips. R-1 covers publication, custody and impacted
callers. R-2 covers the policy, mechanical, platform and layering checks
and every repository invariant filter. Classes already inside the whole
assembly or an invariant namespace are counted there. No assigned PCs.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-2 | all | tests/Antiphon.Tests.Checkpoints | group-CP-2 | `/*/*/*/*` | V-1 V-2 R-1 | all listed, 0 failed | 953 | 3 |
| CP-3 | all | tests/Antiphon.Tests.Checkpoints.Contracts | group-CP-3 | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(HeldPipeProcessContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | R-1 | all listed, 0 failed | 25 | 4 |
| CP-4 | all | tests/Antiphon.HostCleanup.Tests | group-CP-4 | `/*/*/(HostCleanupCheckpointReceiptTests*)/*` | R-1 | all listed, 0 failed | 1 | 2 |
| CP-5 | all | tests/Antiphon.Tests.Invariants | group-CP-5 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 3 |
| CP-6 | all | tests/Antiphon.Tests | group-CP-6 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 6 |
| CP-7 | all | tests/Antiphon.Tests | group-CP-7 | `/*/*/(ProcessSpawnLimitTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)/*` | R-1 R-2 | all listed, 0 failed | 4 | 2 |
| CP-8 | all | tests/Antiphon.Tests.AssemblyCensus | group-CP-8 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 6 |
| CP-9 | all | tests/Antiphon.Tests.Release | group-CP-9 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 3 |
| CP-10 | all | tests/Antiphon.Tests.Release | group-CP-10 | `/*/*/(C2607ImpactReleaseTests*)\|(IncrementalSelectionSoundnessTests*)\|(QualificationRestartTests*)\|(RcImpactSelectionTests*)\|(RcInputManifestTests*)\|(RcInputOwnersMapTests*)\|(RcProjectSelectionTests*)\|(ReleaseImageProofTests*)\|(ReleaseImpactEnvelopeTests*)\|(ReleasePublishTests*)/*` | R-1 | all listed, 0 failed | 10 | 4 |
| CP-11 | all | tests/Antiphon.Tests.Scripts | group-CP-11 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 2 |
| CP-12 | all | tests/Antiphon.Tests.Scripts | group-CP-12 | `/*/*/(DerivedImpactIndexTests*)\|(ImpactedClassesCensusTests*)\|(ImpactedClassesSelectorTests*)\|(RebaseOntoTests*)\|(SolutionImpactTests*)/*` | R-1 | all listed, 0 failed | 5 | 4 |
| CP-13 | all | tests/Antiphon.Server.LandPublication.Tests | group-CP-13 | `/*/*/(AgentTaskLandPublicationTests*)\|(LandIndexCustodyTests*)/*` | R-1 | all listed, 0 failed | 2 | 3 |
| CP-14 | all | tests/Antiphon.Server.TaskCommits.Tests | group-CP-14 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-15 | all | tests/Antiphon.Server.TaskCommits.Tests | group-CP-15 | `/*/*/(LandConflictResolverSpawnTests*)\|(LandGeneratedArtifactTests*)/*` | R-1 | all listed, 0 failed | 2 | 2 |
| CP-16 | all | tests/Antiphon.Server.TaskReply.Tests | group-CP-16 | `/*/*/(AgentTaskReplyIntegrationTests*)\|(SiblingToolReportBoundaryTests*)/*` | R-1 | all listed, 0 failed | 2 | 3 |
| CP-17 | all | tests/Antiphon.SessionRunner.Tests | group-CP-17 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-18 | all | tests/Antiphon.SessionRunner.Tests | group-CP-18 | `/*/*/(ProcessSpawnLimitTests*)/*` | R-1 | all listed, 0 failed | 1 | 2 |
| CP-19 | all | tests/Antiphon.Agents.Pty.Tests | group-CP-19 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-20 | all | tests/Antiphon.Agents.Pty.Tests | group-CP-20 | `/*/*/(ProcessSpawnLimitTests*)/*` | R-1 | all listed, 0 failed | 1 | 2 |
| CP-21 | all | tests/Antiphon.E2E | group-CP-21 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-22 | all | tests/Antiphon.GitInProcess.Tests | group-CP-22 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-23 | all | tests/Antiphon.MarkdownPdf.Tests | group-CP-23 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-24 | all | tests/Antiphon.Messaging.Tests | group-CP-24 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-25 | all | tests/Antiphon.PtyHost.Tests | group-CP-25 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-26 | all | tests/Antiphon.Resilience.Tests | group-CP-26 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-27 | all | tests/Antiphon.Server.DesktopLegacyRelease.Tests | group-CP-27 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-28 | all | tests/Antiphon.Server.Git.Tests | group-CP-28 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-29 | all | tests/Antiphon.Server.PhoneHome.Tests | group-CP-29 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-30 | all | tests/Antiphon.Server.RunnerSettlement.Tests | group-CP-30 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-31 | all | tests/Antiphon.Server.WorktreeCleanup.Tests | group-CP-31 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-32 | all | tests/Antiphon.ServerStack.Tests | group-CP-32 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-33 | all | tests/Antiphon.TestHarness.Tests | group-CP-33 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |
| CP-34 | all | tests/Antiphon.Tests.Tui | group-CP-34 | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 1 | 1 |

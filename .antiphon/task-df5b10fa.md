# CARD-2206 · Final Code verification

The server records a completed release startup and checks the database before cutover. Major 1 admits all existing releases. The original Code task and landing owner is `df5b10fa-69a3-4a92-a06d-eaa1c2a80333` on `feat/card-task-df5b10fa` in `/work/worktrees/ws-25-d10`. The task base is `617ce8341e6609f20393e9275a92197bceb09fbb`. The brief is `.antiphon/inbox/d6edef41-010e-409f-a898-1fc6f44ecaea.md` with CARD-2206 on the Antiphon board. There was no separate landed verification plan, numbered V/R list, manual deployment or PC list. There were no specified PC controls or variants and no red/restore/green cycles. No unbound candidate was created. SourceLanding Mutation remains pending for the caller. Restart scope is the server. No land, deployment or restart took place.

## Behavior and evidence

- `server/Program.cs` supplies the build once. `server/Infrastructure/Data/DatabaseRelease.cs` uses the shared release gate parser and ordering. The embedded root `version.json` supplies the major. Keep its existing single-key publisher contract. The current floor is null. Set MinimumVersion to the required final tag when changing major and release note. This follows the existing baseline constant. It does not parse prose at startup.
- `Dockerfile` accepts optional RELEASE_TAG with SOURCE_REVISION. Use the exact tag associated with that SHA. A direct publish can set InformationalVersion to the tag plus a '+' and SHA. The existing SHA-only rollout remains unversioned. No guessing a version from git and no deploy driver change. The checks did not build or deploy a tagged image. CP-4 exercised the parser directly, passed parsed releases to real hosts, injected a future floor, and booted default checkout wiring unchanged. CP-25 checked the release grammar. CP-33 covered the release authority pin for the parser now shared by the nightly library and persistence. Docker build inputs resolved with no missing files.
- `LegacyMigrationChain.EnsureBaselineRecorded` checks an installation under its existing PostgreSQL history lock, including already-baselined databases. A missing table or row counts as major 0. A fresh database without migration history still takes the existing fresh/legacy path. A stored tag below the floor refuses before any cutover, migration or seed, naming the release to run first. Dates, sequence and rc order are numeric. Unrecognized stored text cannot establish a future minimum. Unversioned, legacy or mismatched-major builds take no release action. Major 1 does no stamp read. The existing incomplete legacy history refusal still applies.
- After seed and startup conversions, one PostgreSQL upsert writes the current tag at the true key, including on rollback. A failed write logs a warning. The boolean primary key defines the application's single true key, with no external writer supported. A failed stamp may require rerunning that release before a future upgrade. CP-4 covers previous, equal, older, absent, rc, later and rollback inputs, unchanged pending migration/history and missing seed marker on refusal, checkout preservation, a rejected SQL write, warning and live health.
- `20261226111427_AddDatabaseReleaseStamp` expands the schema with an empty table. CP-5 verifies migration scripts and models, previous schema to target, empty reversal, and protection of a populated table and history. Down locks before checking occupancy and refuses with PostgreSQL 55000 when populated. For ordinary rollback keep the expanded schema. CP-18 includes the persistence models and CP-11 the API contracts.
- Boot tests use the isolated clone's CreateDbContext so setup and observations always use its connection. The disposable context stays separate from the real boot hosts. The generated index changed with this refinement. CP-34 through CP-38 cover the resulting additional selection. CP-4 and CP-6 run against this revised fixture and index.
- No OS-specific product branch changed. Windows still owes SessionMessageQueueGrokPtyIntegrationTests and SessionMessageQueuePtyIntegrationTests from windowsFilters, plus the named platform skips below. Broad Unit stays with nightly/rc. The 25-reader index cap leaves 954 owed on DatabaseReleaseModel.cs and 825 on TestDbFixture.cs for release selection. Counts overlap. No full assembly or uncapped exception.

## Red history and costs

CP-1 initially failed 11 of 23. Two refusal cases observed an already-seeded admin and were inconclusive until CP-3 replaced that marker with the startup-only template group. Both then failed for the intended reason, startup continued. CP-2 failed for missing storage. The early no-op scaffold was replaced. CP-5 first failed on full migration SQL generation, then on a new populated Down case requiring the EF exception wrapper. The final assertion checks both the wrapper and PostgreSQL code, message and persisted state. CP-6 first failed LiveLaneFingerprintInvariantTests.Stable_checkout_inputs. Moving the shared source outside the tooling directory fixed that dependency and its explicit release authority pin preserves coverage.

CP-25 failed LiveLaneProjectIsolationTests.Live_tests_are_one_project_without_tooling (170/171). Read-only Git comparison found identical test, manifest and live project blobs at the base and 80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f. The project already referenced the repository analyzer since ec92e5aebf218bf41cfe363975b17aa57ee65f3c. No second checkout or base execution was authorized. The guard now requires the specific additional reference exactly once as an analyzer with ReferenceOutputAssembly=false and still checks the full dependency list. The same row passed 171/171.

R1 requires an Orchestrator Debug follow-up for run `20261226-112235-73fc` on Debian 12 with 24 cores, load 15.84/22.01/26.66. Wall time was 1839.751s with 221.181s admission only and 1618.570s execution. CP-7 used 753.754s and CP-8 used 339.873s. Split later batches and retained green rows. The separate E2E contract class had a conservative unmeasured cost of 2400s and ran in 86.292s. No slot bypass, intentional load wait, timeout change, repeated flake proof or broad rerun. No sub-delegation by Code.

### R11

1. The new cases start zero per-case CLI processes in their test logic. Direct checks call compiled code. Boot cases start seven in-process WebApplicationFactory instances across five isolated cases. Migration cases use the EF provider. The shared PostgreSQL fixture owns its container lifecycle. No per-case shell, git, CLI, cleanup launcher or operator runner. No Windows measurement or prior design budget was supplied.
2. Assembly fixtures share the PostgreSQL template and model setup. Each startup case needs its own disposable clone. The upgrade and rollback case requires three successive hosts against the same clone. Each migration case needs a predecessor clone because the test changes schema and history.
3. State is created directly, using one stamp insert, one rejecting constraint or one pending migration where needed. No history replay through a CLI.
4. One true-key row suffices. History and one startup-only group distinguish actual changes. No generated data sets.
5. No sleeps, polling intervals or clock-dependent decisions added. Host creation, SQL completion and health responses are the signals.
6. Assertions observe real state, numeric precedence, refusal diagnostics, warning and availability. They do not pin command text.
7. No added git or hash queries at startup. The compatibility check uses the existing lock once. Missing storage must be distinguished before selecting its row. Reads across a host restart verify a different observable state.
8. The code uses indexed key lookup and a single upsert. No nested collection or tree walks were added.
9. Only the ordered upgrade/rollback sequence depends on the preceding boot. The existing startup gate and global host state require isolation. Independent migration clones can run together.
10. The assembly-local strict ProcessSpawnLimit applies to real web hosts. Direct tests and EF migration cases add no such serialization.
11. Shared rows reuse one native build per project and source within a run. Rebuilds followed changed source or a failed row. Split projects have separate outputs, assembly census also builds its declared dependencies. No private output paths.
12. The per-row TRX audit below joins method identities to outcomes, checks named operands, counts expanded parameters and separates skipped cases. Timings are wall seconds at the indicated level. Unavailable inner startup, Docker, clone and process subphases are unknown. Per-case TRX and captured phase details stay in the ignored checkpoint directories.

### Additional commands

The checkpoint runner leased each build and test itself. Other drivers used build-slot. The EF scaffold used the pinned tool (slot=granted waited=0s held=171s) and the older designer was slimmed. The two graph checks requested refresh (waited=0s,75s). The initial refresh waited=0s. Repair against the full task base refused outside-batch after 71s of admission. Using the previous generated tip 4208c390b0178fe549293f89fccab1ca50934583 for that repair waited=56s and passed with 181 records and unchanged pins. Index generation waited=0s, then 132s, 0s and 0s for parser, guard and clone updates. The required client/dist build for E2E waited=0s held=123s. These extra commands all received a slot. The release parser and authority cases are targeted checks for the extracted parser. No other test driver.

### Receipt boundaries

The 35 ordinary rows all have fresh TRX, matched source and end fingerprints, committed SHAs and unedited CHECKPOINT lines with sourceState=clean and buildSource=verified. In addition, checkpoints validate accepted 23 rows (1,150 executed cases) including all 12 invariant rows, CP-4, CP-5 and CP-25. These are the stand-alone green reports 20261226-121316-9c8a, 20261226-122616-69df, 20261226-122940-1004 and 20261226-124855-6e84 plus rows CP-4,CP-6,CP-35,CP-36,CP-37,CP-38 on 20261226-123551-c964.

The other 12 rows (1,734 passes and seven skips) are ordinary results only. CP-7, CP-8, CP-15 through CP-22 and CP-33 are green rows in reports containing a different failing row. The land validator refuses mixed reports with `report_failed` even when selecting a green row (confirmed with CP-7). CP-34 passed 125 and skipped three child-only methods in the parent. Their parent cases checked the isolated workers. The full clone report returned `skip_identity_unlisted` because these are outside the Windows placement roster. CP-8's four skips are Windows-only. No assertions or placement lists were relaxed and no green rows were replayed for a landing certificate. This is ordinary head-mode Code evidence. Review must use its own receipts.

The current code tip has 933 passes and three child-probe skips in two runs. The other results belong to the named earlier slices. The extra commits after the last production change are generated records, test changes and this report. No runtime evidence directory or generated payload is committed.

## Final scope

Last code commit `357e068a9d4cf5742c1e9710039bf95b420d181a`. Count the last result of each ordinary row once. 2884 passed, 0 failed, 7 skipped, including 818 passes across 12 invariant projects. The nine main-assembly guard classes totaled 85 expanded results (TestClassificationPolicyTests 45, TestClassificationGuardTests 1, SlowTestRegistryMergeTests 5, SlowTestTripwireTests 2, NativeLinuxPolicyWitnessTests 3, TestLaneCategoryGuardTests 7, MechanicalPcContractTests 11, TaskPlatformGuidanceTests 5, C1729LayeringGuardTests 6). These are the measured counts. CP-1 through CP-3 are red witnesses only. Successful individual rows from mixed batches keep their original commit. Prior red reports remain red. No single all-green pack is claimed for the branch tip.

Resolved kinds were contracts, layering-guard, migrations, nightly-live-lane, persistence-model-checks, spawn-limit-rosters, test-fixture-cleanup, test-lane-category, timing-labels. The brief admits classes under 120 seconds. Unpriced classes and mandatory hand selections were retained. Only higher-priced derived classes were excluded from the portable impact selection. Their recorded costs were AgentSessionCancelledTurnTests (181s), AgentTaskDispatchBaseGuardTests (497s), AgentTaskLandRequestTests (361s), AgentTaskPipelineStatusTests (730s), AgentTaskReplyIntegrationTests (562s), ChannelOutboundIsolatedTests (900s), ChannelOutboundRecoveryTests (201s), ChannelOutboundUnifiedTransportTests (1277s), DelegationDispatchRecoveryBoundaryTests (3505s), DispatchBaseNotificationTests (336s), LandGraphEvaluationTests (826s), LandNonCodeSkipTests (2088s), LaunchEnvLayersIntegrationTests (147s), OutputDistillationDeliveryTests (328s), TestSelectionDependencyTests (202s), TestSelectionTests (248s).

The platform skips (CP-8) and parent-host skips (CP-34) were CP-8 AmServiceDeployReadinessTests.ResolvesGitToolsWithoutUsrBinOnPathAsync, CP-8 AmServiceDeployReadinessTests.RefusesWhenNoCompleteGitInstallationExistsAsync, CP-8 AmServiceDeployReadinessTests.ResolvesGitToolsPastIncompleteInstallationAsync, CP-8 TestSelectionExecutionTests.C1313_ExactExpandedExecution, CP-34 TestDbFixtureLazyInitializationTests.Child_mixed_consumers_initialize_once, CP-34 TestDbFixtureLazyInitializationTests.Child_post_start_fault_is_terminal, CP-34 TestDbFixtureLazyInitializationTests.Child_db_free_selection_touches_no_database.

## Branch history and exact footprint

```text
2b8f7deb14a158e7ba8bcd318799599f56617b40 test: expose missing database release guard, startup stamps and storage (red CARD-2206)
4ceed194c0aa24ce8ee3b82d899924795cff492a test: observe the startup-only template group since baseline already seeds admin (red)
586d14bc09939d60b0131aee67f0fc2873199036 feat: map the singleton database release stamp for EF scaffolding (migration pending)
2f7db534f71b7dbbe6aeec42ddb768ad460270af feat: expand the database with release stamp storage and preserve it on rollback
f996aba45cc2ca82a6ed489a140d8ff16700b933 feat: enforce the database release floor before cutover and stamp completed conversions
61ff2513679b974f179670ce37d33d6e04fff173 chore: refresh land-graph records for the landing batch
4208c390b0178fe549293f89fccab1ca50934583 chore: regenerate derived impact index for database release startup
c833e804c52442ff85e23904109ecdca6e95b6b8 fix: generate downgrade SQL and refuse data loss only on a populated release stamp
72c2839999f7616074d1c10ad9bc5f95aaf4d970 fix: share release parsing outside nightly tooling and retain its release authority pin
474bd240ac00e93642329e1dc0e36da804d1bda3 chore: refresh land-graph records for the landing batch
80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f test: require the EF wrapper, PostgreSQL refusal code and stamp diagnostic on downgrade
6302131838d2d59390a75f4da66295071da74ade test: pin the live lane's required analyzer as build-only after CP-25 exposed the stale list
9001f0e89269396ba82e8aea8ee724c44e6f5836 test: open the boot probe context directly on the isolated database clone
357e068a9d4cf5742c1e9710039bf95b420d181a chore: regenerate the impact index for the isolated release probe

Dockerfile                                         |     5 +-
 docs/database-migrations.md                        |     8 +
 docs/release-gates.md                              |    23 +-
 .../lib/Antiphon.Nightly/Antiphon.Nightly.csproj   |     1 +
 scripts/lib/Antiphon.Nightly/ReleaseAuthority.cs   |     8 +-
 scripts/lib/Antiphon.Nightly/ReleaseGateTags.cs    |    82 +-
 scripts/lib/ReleaseGateTag.cs                      |    90 +
 .../LandVerificationBuildGraph.evaluation.txt      |     2 +-
 .../LandVerificationBuildGraph.manifest.txt        |     2 +-
 server/Infrastructure/Data/DatabaseRelease.cs      |    70 +
 server/Infrastructure/Data/DatabaseReleaseModel.cs |    15 +
 server/Infrastructure/Data/LegacyMigrationChain.cs |     3 +-
 ...0261226000438_HostLoadPendingEvents.Designer.cs | 19687 +-----------------
 ...61226111427_AddDatabaseReleaseStamp.Designer.cs | 19726 +++++++++++++++++++
 .../20261226111427_AddDatabaseReleaseStamp.cs      |    43 +
 server/Migrations/AppDbContextModelSnapshot.cs     |    14 +
 server/Program.cs                                  |     7 +-
 .../Antiphon.Server.Persistence.csproj             |     2 +
 .../DatabaseReleaseMigrationTests.cs               |    55 +
 .../Scripts/LiveLaneProjectIsolationTests.cs       |    12 +-
 .../Infrastructure/DatabaseReleaseBootTests.cs     |   131 +
 .../Infrastructure/DatabaseReleaseTests.cs         |    60 +
 tests/Antiphon.Tests/TestHelpers/TestDbFixture.cs  |     2 +
 tests/Antiphon.Tests/slow-tests-allowlist.txt      |     3 +
 tests/derived-impact-index.json                    |  2685 ++-
 25 files changed, 22114 insertions(+), 20622 deletions(-)
```

## TRX audit

The selection manifests live under `.antiphon/c2206/` in the assigned checkout. Each run retains its resolved manifest and result files under the run ID below. For each executed row, matched class and method identifiers have nonzero results. The only skipped methods are identified above. No unintended class-prefix matches were found.

- CP-4 at 20261226-123551-c964 ran 23 in 8 methods. DatabaseReleaseBootTests 5, DatabaseReleaseTests 18.
- CP-5 at 20261226-121316-9c8a ran 34 in 26 methods. AddReviewRunExecutorClaimMigrationTests 2, BaselineEquivalenceTests 6, DatabaseReleaseMigrationTests 2, HostLoadPendingEventsMigrationTests 1, LegacyMigrationChainTests 11, MigrationTargetModelTests 2, MigrationWindowGuardTests 3, RestrictCapabilityScopeDeleteMigrationTests 2, WholeMigrationHistoryTests 5.
- CP-6 at 20261226-123551-c964 ran 347 in 264 methods. AreaMapContractTests 6, AwayDigestSendInvariantTests 1, BootStallDocumentationTests 5, BuildOutputNestingTests 18, C0824TransportLimiterTests 10, C1514LandingSplitBudgetTests 5, C1729LayeringGuardTests 6, ChannelOutboundContractTests 2, CheckpointManifestDocumentationTests 10, CodexRootExecContractInvariantTests 2, D2AdvisoryDocumentationTests 7, DerivedImpactIndexInvariantTests 3, EfLambdaClockGuardTests 3, ExpectationWatchdogJobInvariantTests 1, ExpectedDurationSyncTests 7, ExpectedPlatformSkipRosterInvariantTests 10, GrokRunnerImageContractTests 26, IncrementalSelectionSoundnessInvariantTests 2, InstructionFileStampInvariantTests 1, JqRunnerImageContractInvariantTests 1, LandDeliveryWaitRoutingTests 4, LandNonCodeSkipInvariantTests 1, LiveLaneExecutableInvariantTests 4, LiveLaneFingerprintInvariantTests 1, LiveLaneGateScanInvariantTests 2, LiveLaneInventoryInvariantTests 3, LiveLaneIsolationInvariantTests 2, MechanicalPcContractTests 11, NativeLinuxPolicyWitnessMutationTests 12, NativeLinuxPolicyWitnessTests 3, NativeWindowsFixtureGateTests 5, OrchestratorBundleOwnershipTests 11, PhoneHomeCompletedCardTransportInvariantTests 1, PlanCheckpointClassSelectionGuardTests 4, PostLandMutationContractTests 30, PostLandRetrospectiveContractTests 4, PostgresSnapshotInvariantTests 2, ProviderEndpointDocumentationTests 3, RcCoverageAdmissionTests 1, RcRosterRepairTests 3, RegisterPostgresSnapshotInvariantTests 1, RepositoryAnalyzerTableGuardTests 2, RetiredTempContainerHostInvariantTests 1, RollingProductionMountInvariantTests 2, RunnerBranchContractDocumentationTests 11, RunnerDefaultGuidanceTests 4, ScopedVerificationInstructionTests 17, ScriptModelSpawnLaneTests 36, SequentialOverrideWordingTests 4, Server2PostgresComposeInvariantTests 11, SessionRunnerAbsenceEvidenceDocumentationTests 1, SiblingInspectionDeadlineWitnessTests 1, StandingBootDocumentationTests 3, TaskPlatformGuidanceTests 5, TestClassificationGuardTests 1, TestDbFixtureLazyInitializationInvariantTests 1, TestLaneCategoryGuardTests 7, VolumeRetirementPublicationInvariantTests 1, WindowsUnitPlatformAdmissionInvariantTests 5.
- CP-7 at 20261226-112235-73fc ran 954 in 663 methods. AgentBundleAttachmentTests 24, C2607ImpactReleaseTests 7, CapacityAdmissionLifecycleTests 36, ChannelOutboundDeliveryTests 36, DeployAmServiceTests 71, DerivedImpactIndexTests 26, DockerStackContractTests 132, GitIgnorePreviewTests 11, HangfireLeaseDocumentationTests 2, HangfirePostgreSqlStorageTests 24, ImpactedClassesCensusTests 9, ImpactedClassesSelectorTests 76, IncrementalSelectionSoundnessTests 8, LandConflictResolverSpawnTests 8, LandGeneratedArtifactTests 38, LandGraphLandRefreshTests 19, LiveLaneRunnerTests 7, NightlyCoreGoldenTests 30, OutputDistillationApplyRaceTests 28, ProcessSpawnLimitTests 90, RcInputOwnersMapTests 34, ReleaseImpactEnvelopeTests 19, ReleaseImpactEvaluationTests 5, ReleaseImpactRuntimeTests 4, ScopeResolverAreaTests 10, ServerDockerInputsTests 39, ServerImagePushCredentialTests 34, SiblingToolReportBoundaryTests 26, SlowTestTripwireTests 2, SourceRevisionStampContractTests 18, TestClassificationPolicyTests 45, TestDbFixtureLifecycleTests 36.
- CP-8 at 20261226-112235-73fc ran 321 in 251 methods. AgentSessionRuntimeTests 64, AgentTaskLandNotificationRecoveryTests 49, AmServiceDeployReadinessTests 4, ChannelBridgeTests 44, ChannelOutboundUnifiedPathTests 8, DelegationCapabilityTests 34, DurableRunnerSpillReceiptTests 11, ExpectationSnapshotTests 7, LegacyCheckNotePublicationTests 17, RunnerDefaultMigrationTests 5, SlowTestRegistryMergeTests 5, SpecialistExecutionIdentityTests 48, TaskPlatformDispatchTests 12, TestSelectionCatalogTests 3, TestSelectionExecutionTests 2, WorktreeDefaultCallerTests 8.
- CP-9 at 20261226-122940-1004 ran 1 in 1 methods. ProcessSpawnLimitTests 1.
- CP-10 at 20261226-122940-1004 ran 16 in 16 methods. ConPtyEnvironmentIsolationGuardTests 6, LiveClaudeEvidenceWiringInvariantTests 3, LiveClaudeExecutableWiringInvariantTests 1, LiveClaudeInventoryTests 1, NativeLinuxPolicyWitnessTests 3, ProcessSpawnLimitInvariantTests 1, TestClassificationGuardTests 1.
- CP-11 at 20261226-122940-1004 ran 8 in 8 methods. ContractSnapshotTests 8.
- CP-12 at 20261226-122940-1004 ran 2 in 2 methods. AntiphonAppFixtureHostPathInvariantTests 1, TestClassificationGuardTests 1.
- CP-13 at 20261226-122940-1004 ran 2 in 2 methods. InboxConversationMigrationTests 2.
- CP-14 at 20261226-122940-1004 ran 3 in 3 methods. PublishWorkflowSanityTests 2, TestClassificationGuardTests 1.
- CP-15 at 20261226-121517-e99e ran 3 in 3 methods. AgentTuiSecretMigrationPolicyTests 3.
- CP-16 at 20261226-121517-e99e ran 9 in 6 methods. CardThreadEndpointTests 9.
- CP-17 at 20261226-121517-e99e ran 99 in 62 methods. DataRetentionServiceTests 99.
- CP-18 at 20261226-121517-e99e ran 36 in 25 methods. AppDbContextModelTests 22, ReviewLearnMergedAtMigrationTests 1, ReviewOutboxSchemaTests 7, ReviewTriggerCoverageStoreTests 1, ReviewTriggerStoreTests 3, SessionTranscriptSummaryMigrationInvariantTests 2.
- CP-19 at 20261226-121517-e99e ran 18 in 13 methods. PhoneHomeTaskDispatchProjectionTests 18.
- CP-20 at 20261226-121517-e99e ran 50 in 15 methods. ReviewEvalCaseFormatTests 11, ReviewFileClassifierTests 39.
- CP-21 at 20261226-121517-e99e ran 101 in 58 methods. ReviewDeckSlideTests 63, ReviewSignInApiTests 38.
- CP-22 at 20261226-121517-e99e ran 17 in 17 methods. RunnerSlotEndpointTests 10, SeatOccupancySamplerPostgresTests 7.
- CP-23 at 20261226-122940-1004 ran 10 in 10 methods. CustodyNamespaceBootstrapTests 8, ProcessSpawnLimitTests 2.
- CP-24 at 20261226-122940-1004 ran 95 in 12 methods. C0824WorkspaceSlotTimeoutBudgetTests 85, NativeLinuxPolicyWitnessTests 3, PtyHostDeploymentGuardTests 3, TestClassificationGuardTests 1, WindowsShellGuardAuditTests 3.
- CP-25 at 20261226-122616-69df ran 171 in 106 methods. Card2687HotfixCheckTests 9, CliLauncherTests 48, LiveLaneProjectIsolationTests 3, QualificationRestartTests 51, RcInputManifestTests 6, RcProjectSelectionTests 14, RebaseOntoTests 11, ReleaseGateLibraryTests 22, SolutionImpactTests 7.
- CP-26 at 20261226-124855-6e84 ran 3 in 3 methods. GitInProcessAssemblyTests 3.
- CP-27 at 20261226-124855-6e84 ran 1 in 1 methods. FakeBrowserSolutionInvariantTests 1.
- CP-28 at 20261226-124855-6e84 ran 4 in 4 methods. NativeLinuxPolicyWitnessTests 3, TestClassificationGuardTests 1.
- CP-29 at 20261226-124855-6e84 ran 2 in 2 methods. ResilienceAssemblyTests 2.
- CP-30 at 20261226-124855-6e84 ran 3 in 3 methods. ServerGitAssemblyTests 3.
- CP-31 at 20261226-124855-6e84 ran 15 in 13 methods. CensusAssembliesTests 2, CheckpointAssemblyGuardTests 5, CheckpointLaneCensusTests 3, HistoricalCheckpointCaseSelectionTests 1, LiveClaudeCoreRosterTests 1, RepositoryInvariantRosterTests 3.
- CP-32 at 20261226-124855-6e84 ran 327 in 226 methods. AdditiveMigrationRuleWitnessTests 8, AgentContextContractTests 10, AntiphonTestsProjectReferenceGuardTests 7, AppHostBrokerSourceGuardTests 2, BlockedTaskParkProjectionTests 2, BootstrapCheckInvariantTests 1, Card1451PlanFoldTests 4, CardFilePrivacyDocumentationTests 1, CardFileRepositoryTryKillTests 1, CheckpointRepeatDocumentationTests 1, CheckpointTaskScriptInvariantTests 1, CheckpointToolProjectContractTests 11, CodexRunnerBoundaryGuardTests 5, CommitOnSettleDocumentationTests 2, CustodyHelperContractTests 11, CustomBuildOutputGuardTests 38, DelegationAllowedRootsFileTests 1, DelegationHarnessCensusTests 7, DirectoryBuildRspTests 2, DispatchBaseWarningRosterTests 11, DistillerCommandInvariantTests 1, DockerDeliveryObservationInvariantTests 1, DockerStackDocumentationTests 22, DotnetToolManifestContractTests 2, E2EArtifactPathGuardTests 6, E2ECopyOwnedPtyHostAppHostContractTests 1, EvidencePolicyWorkflowTests 4, ExpectedPlatformSkipClosureTests 1, Grok47RoutingNameCensusTests 1, HerdrRunnerBoundaryGuardTests 5, HostedPumpCancellationGuardTests 1, KeepSixCommandInvariantTests 1, KeepSixDocumentationTests 3, LandGraphAuditProjectInstanceTests 1, LinkedTestHelperClosureTests 3, LinuxOnlyExpectedSkipClosureTests 1, MergeArtifactGuardTests 2, MidTurnInterruptDocumentationTests 1, OrchestratorInstructionsGuidanceTests 6, OsWitnessCheckInvariantTests 1, PackageVersionPinContractTests 2, PerTaskFinalUnitLaneWitnessTests 1, PipelineDefinitionDocumentationTests 1, PipelineHandoffRouteDocumentationTests 4, PlanCoverageBindingInvariantTests 3, PostgresConnectionPolicyGuardTests 1, PostgresPoolConfigurationTests 1, PostgresSnapshotJobInvariantTests 1, ProcessSpawnTimeoutPolicyTests 2, ProviderEndpointProjectionInvariantTests 2, PtyHostReaperInvariantTests 1, PublishedRoutingDocumentationTests 9, RcProjectCategoryCatalogTests 1, ReleaseBranchModelDocumentationTests 5, RepairSourceDocumentationTests 3, RepositoryAnalyzerWiringGuardTests 11, RepositoryChildRecoveryCommandInvariantTests 1, RepositoryMutationLeaseInvariantTests 1, ReviewTestQualityChecklistWitnessTests 4, RunnerDrainScriptInvariantTests 1, RunnerPushCredentialDocsTests 1, RunnerReadSourcePinTests 1, RunnerSlotsCommandInvariantTests 1, SeedSmokeTargetingPackContractTests 4, SelectorLineEndingAttributeTests 1, Server2PostgresDeployInvariantTests 1, ServerRepositoryMirrorsInvariantTests 1, SessionRunnerGrokLineEndingContractTests 1, ShellFixtureLineEndingContractTests 2, StableBuildOutputDocumentationTests 42, StagedHelperGuardTests 6, StandingPipelinePolicyDocumentationTests 12, TestDataPruneCommandInvariantTests 1, TestFixtureCleanupGuardTests 1, TestProjectSolutionMembershipTests 3, TrackedPathCaseCollisionInvariantTests 2, WatchedTestRunInvariantTests 1, WhyMissedWriteUpContractTests 1.
- CP-33 at 20261226-120436-9e66 ran 1 in 1 methods. ReleaseGatePublicationAuthorityTests 1.
- CP-34 at 20261226-123551-c964 ran 125 in 94 methods. AgentTaskPoolTests 76, CardFilePrivacyPersistenceTests 2, DispatchHoldVisibilityTests 31, TestDbFixtureLazyInitializationTests 14, TestTimingOperationLabelTests 2.
- CP-35 at 20261226-123551-c964 ran 49 in 34 methods. ChannelInboundRecoveryTests 49.
- CP-36 at 20261226-123551-c964 ran 16 in 16 methods. PhoneHomeStrandedQueueTests 16.
- CP-37 at 20261226-123551-c964 ran 3 in 3 methods. PostgresStartupSafetyTests 3.
- CP-38 at 20261226-123551-c964 ran 15 in 5 methods. ProjectReadinessCollationTests 15.

### New cases

```text
CP-4 No_release_for_this_source_major_means_no_gate_or_stamp(v1·20260229·0) 00:00:00.0161949 Passed
CP-4 First_major_preserves_the_release_and_admits_unstamped_installations(v1·20261225·0+0123456789abcdef0123456789abcdef01234567, v1·20261225·0) 00:00:00.0577605 Passed
CP-4 No_release_for_this_source_major_means_no_gate_or_stamp(v2·20261225·0) 00:00:00.0483205 Passed
CP-4 Older_release_names_the_exact_step_to_run_first(v2026·10·15·1) 00:00:00.0158656 Passed
CP-4 Minimum_or_newer_including_rollback_is_admitted(v3·20270312·0) 00:00:00.0161751 Passed
CP-4 No_release_for_this_source_major_means_no_gate_or_stamp(unknown) 00:00:00.0164530 Passed
CP-4 No_release_for_this_source_major_means_no_gate_or_stamp(v1·20261225) 00:00:00.0158479 Passed
CP-4 Older_release_names_the_exact_step_to_run_first(v1·20270310·9) 00:00:00.0160635 Passed
CP-4 Minimum_or_newer_including_rollback_is_admitted(v1·20270311·0) 00:00:00.0161167 Passed
CP-4 Older_release_names_the_exact_step_to_run_first(null) 00:00:00.0159829 Passed
CP-4 First_major_preserves_the_release_and_admits_unstamped_installations(1·20261225·1-rc·3+unknown, v1·20261225·1-rc·3) 00:00:00.0575737 Passed
CP-4 No_release_for_this_source_major_means_no_gate_or_stamp(1·0·0+unknown) 00:00:00.0162123 Passed
CP-4 Minimum_or_newer_including_rollback_is_admitted(v1·20270310·10) 00:00:00.0159174 Passed
CP-4 Minimum_or_newer_including_rollback_is_admitted(v1·20270310·11) 00:00:00.0158558 Passed
CP-4 Minimum_or_newer_including_rollback_is_admitted(v2·20260101·0) 00:00:00.0159475 Passed
CP-4 Older_release_names_the_exact_step_to_run_first(v1·20270310·10-rc·2) 00:00:00.0163499 Passed
CP-4 Older_release_names_the_exact_step_to_run_first(v1·20270309·100) 00:00:00.0158915 Passed
CP-4 No_release_for_this_source_major_means_no_gate_or_stamp(1·0·0+0123456789abcdef0123456789abcdef01234567) 00:00:00.0163990 Passed
CP-4 Rejected_stamp_warns_but_server_still_serves 00:00:18.0253284 Passed
CP-4 Too_old_or_pre_stamp_installation_stops_before_migration_and_seed(False) 00:00:00.6411740 Passed
CP-4 Last_previous_release_upgrades_and_rollback_restamps_the_same_row 00:00:20.8668775 Passed
CP-4 Too_old_or_pre_stamp_installation_stops_before_migration_and_seed(True) 00:00:00.3800753 Passed
CP-4 Default_checkout_boot_leaves_the_release_alone 00:00:10.1946785 Passed
CP-5 Downgrade_preserves_a_recorded_release_and_history 00:00:29.6124200 Passed
CP-5 Migration_provides_storage_without_claiming_a_release_has_started 00:00:29.9106942 Passed
```

## Original checkpoint lines

All runs used committed HEAD via `scripts/antiphon checkpoints run --plan <manifest> --expected-source-sha <full SHA>`. Each original source and row line below is from its run report. Native build admission precedes row admission.

### 20261226-105942-926f

```text
Build tests/Antiphon.Tests slot=granted waited=41s
Build tests/Antiphon.Migrations.Tests slot=granted waited=27s
run: 20261226-105942-926f   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-105942-926f/manifest.resolved.yaml
commit: 2b8f7deb14a158e7ba8bcd318799599f56617b40  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 2b8f7deb14a158e7ba8bcd318799599f56617b40 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=2b8f7deb14a158e7ba8bcd318799599f56617b40 build=ok filter=/*/*/(DatabaseReleaseTests*)|(DatabaseReleaseBootTests*)/* executed=23 passed=12 failed=11 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-105942-926f/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=2b8f7deb14a158e7ba8bcd318799599f56617b40 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=59.010s wall=59.021s
PHASES CP-1 slotWait=41s build=300.82319s startup=18.8631635s testsWall=33.9531085s teardown=3.2020691s hostWall=56.0183409s
CHECKPOINT CP-2 commit=2b8f7deb14a158e7ba8bcd318799599f56617b40 build=ok filter=/*/*/DatabaseReleaseMigrationTests/* executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-105942-926f/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=2b8f7deb14a158e7ba8bcd318799599f56617b40 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=0s executed=31.224s wall=31.227s
PHASES CP-2 slotWait=27s build=21.3082603s startup=2.301501s testsWall=22.933565s teardown=2.0529203s hostWall=27.2879865s
BUDGET wall=427.644s execution=386.557s admissionOnly=41.087s
wall: 7m07s  sequential-equivalent: 1m30s  builds: 2  max-concurrent-builds: 1  rows: 0 green 2 red 0 skipped
verdict: RED exit=1
```

### 20261226-110725-3fbc

```text
Build tests/Antiphon.Tests slot=granted waited=5s
run: 20261226-110725-3fbc   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-110725-3fbc/manifest.resolved.yaml
commit: 4ceed194c0aa24ce8ee3b82d899924795cff492a  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 4ceed194c0aa24ce8ee3b82d899924795cff492a state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-3 commit=4ceed194c0aa24ce8ee3b82d899924795cff492a build=ok filter=/*/*/DatabaseReleaseBootTests/Too_old_or_pre_stamp_installation_stops_before_migration_and_seed executed=2 passed=0 failed=2 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-110725-3fbc/rows/CP-3/run.trx slot=granted waited=0s dirty=0 source=4ceed194c0aa24ce8ee3b82d899924795cff492a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-3 waited=0s executed=50.764s wall=50.774s
PHASES CP-3 slotWait=5s build=160.5885156s startup=21.1215582s testsWall=22.2005126s teardown=3.2001749s hostWall=46.5222448s
BUDGET wall=221.966s execution=216.956s admissionOnly=5.010s
wall: 3m42s  sequential-equivalent: 0m50s  builds: 1  max-concurrent-builds: 1  rows: 0 green 1 red 0 skipped
verdict: RED exit=1
```

### 20261226-112235-73fc

```text
Build tests/Antiphon.Tests slot=granted waited=0s
Build tests/Antiphon.Migrations.Tests slot=granted waited=52s
run: 20261226-112235-73fc   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-112235-73fc/manifest.resolved.yaml
commit: 4208c390b0178fe549293f89fccab1ca50934583  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 4208c390b0178fe549293f89fccab1ca50934583 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-5 commit=4208c390b0178fe549293f89fccab1ca50934583 build=ok filter=/*/*/(AddReviewRunExecutorClaimMigrationTests*)|(BaselineEquivalenceTests*)|(DatabaseReleaseMigrationTests*)|(HostLoadPendingEventsMigrationTests*)|(LegacyMigrationChainTests*)|(MigrationTargetModelTests*)|(MigrationWindowGuardTests*)|(RestrictCapabilityScopeDeleteMigrationTests*)|(WholeMigrationHistoryTests*)/* executed=33 passed=32 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-112235-73fc/rows/CP-5/run.trx slot=granted waited=0s dirty=0 source=4208c390b0178fe549293f89fccab1ca50934583 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=0s executed=66.409s wall=66.411s
PHASES CP-5 slotWait=52s build=22.7760361s startup=2.2274945s testsWall=56.4027391s teardown=3.3228493s hostWall=61.9530826s
CHECKPOINT CP-4 commit=4208c390b0178fe549293f89fccab1ca50934583 build=ok filter=/*/*/(DatabaseReleaseBootTests*)|(DatabaseReleaseTests*)/* executed=23 passed=23 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-112235-73fc/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=4208c390b0178fe549293f89fccab1ca50934583 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=0s executed=142.839s wall=142.855s
PHASES CP-4 slotWait=0s build=275.4296031s startup=50.9153706s testsWall=78.5024275s teardown=8.140283s hostWall=137.5580802s
CHECKPOINT CP-6 commit=4208c390b0178fe549293f89fccab1ca50934583 build=reused filter=/*/*.Invariants/*/* executed=347 passed=346 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-112235-73fc/rows/CP-6/run.trx slot=granted waited=71s dirty=0 source=4208c390b0178fe549293f89fccab1ca50934583 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=71s executed=102.082s wall=173.202s
PHASES CP-6 slotWait=71s build=0s startup=18.7261707s testsWall=77.0801526s teardown=1.7875911s hostWall=97.5939144s
CHECKPOINT CP-7 commit=4208c390b0178fe549293f89fccab1ca50934583 build=reused filter=/*/*/(AgentBundleAttachmentTests*)|(C2607ImpactReleaseTests*)|(CapacityAdmissionLifecycleTests*)|(ChannelOutboundDeliveryTests*)|(DeployAmServiceTests*)|(DerivedImpactIndexTests*)|(DockerStackContractTests*)|(GitIgnorePreviewTests*)|(HangfireLeaseDocumentationTests*)|(HangfirePostgreSqlStorageTests*)|(ImpactedClassesCensusTests*)|(ImpactedClassesSelectorTests*)|(IncrementalSelectionSoundnessTests*)|(LandConflictResolverSpawnTests*)|(LandGeneratedArtifactTests*)|(LandGraphLandRefreshTests*)|(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)|(OutputDistillationApplyRaceTests*)|(ProcessSpawnLimitTests*)|(RcInputOwnersMapTests*)|(ReleaseImpactEnvelopeTests*)|(ReleaseImpactEvaluationTests*)|(ReleaseImpactRuntimeTests*)|(ScopeResolverAreaTests*)|(ServerDockerInputsTests*)|(ServerImagePushCredentialTests*)|(SiblingToolReportBoundaryTests*)|(SourceRevisionStampContractTests*)|(TestDbFixtureLifecycleTests*)|(TestClassificationPolicyTests*)|(SlowTestTripwireTests*)/* executed=954 passed=954 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-112235-73fc/rows/CP-7/run.trx slot=granted waited=0s dirty=0 source=4208c390b0178fe549293f89fccab1ca50934583 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-7 waited=0s executed=753.754s wall=753.759s
PHASES CP-7 slotWait=0s build=0s startup=35.7436769s testsWall=702.8093311s teardown=8.2297576s hostWall=746.7827655s
CHECKPOINT CP-8 commit=4208c390b0178fe549293f89fccab1ca50934583 build=reused filter=/*/*/(AgentSessionRuntimeTests*)|(AgentTaskLandNotificationRecoveryTests*)|(AmServiceDeployReadinessTests*)|(ChannelBridgeTests*)|(ChannelOutboundUnifiedPathTests*)|(DelegationCapabilityTests*)|(DurableRunnerSpillReceiptTests*)|(ExpectationSnapshotTests*)|(LegacyCheckNotePublicationTests*)|(RunnerDefaultMigrationTests*)|(SlowTestRegistryMergeTests*)|(SpecialistExecutionIdentityTests*)|(TaskPlatformDispatchTests*)|(TestSelectionCatalogTests*)|(TestSelectionExecutionTests*)|(WorktreeDefaultCallerTests*)/* executed=321 passed=321 failed=0 skipped=4 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-112235-73fc/rows/CP-8/run.trx slot=granted waited=150s dirty=0 source=4208c390b0178fe549293f89fccab1ca50934583 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-8 waited=150s executed=339.873s wall=489.947s
PHASES CP-8 slotWait=150s build=0s startup=25.3033532s testsWall=303.7243422s teardown=6.8766004s hostWall=335.9042959s
BUDGET wall=1839.751s execution=1618.570s admissionOnly=221.181s
wall: 30m39s  sequential-equivalent: 27m06s  builds: 2  max-concurrent-builds: 1  rows: 3 green 2 red 0 skipped
verdict: RED exit=1
```

### 20261226-120436-9e66

```text
Build tests/Antiphon.Tests slot=granted waited=59s
Build tests/Antiphon.Migrations.Tests slot=granted waited=54s
run: 20261226-120436-9e66   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-120436-9e66/manifest.resolved.yaml
commit: 474bd240ac00e93642329e1dc0e36da804d1bda3  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 474bd240ac00e93642329e1dc0e36da804d1bda3 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-4 commit=474bd240ac00e93642329e1dc0e36da804d1bda3 build=ok filter=/*/*/(DatabaseReleaseBootTests*)|(DatabaseReleaseTests*)/* executed=23 passed=23 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-120436-9e66/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=474bd240ac00e93642329e1dc0e36da804d1bda3 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=0s executed=92.098s wall=92.152s
PHASES CP-4 slotWait=59s build=195.1709322s startup=32.7890995s testsWall=48.0119907s teardown=3.9892919s hostWall=84.7903819s
CHECKPOINT CP-5 commit=474bd240ac00e93642329e1dc0e36da804d1bda3 build=ok filter=/*/*/(AddReviewRunExecutorClaimMigrationTests*)|(BaselineEquivalenceTests*)|(DatabaseReleaseMigrationTests*)|(HostLoadPendingEventsMigrationTests*)|(LegacyMigrationChainTests*)|(MigrationTargetModelTests*)|(MigrationWindowGuardTests*)|(RestrictCapabilityScopeDeleteMigrationTests*)|(WholeMigrationHistoryTests*)/* executed=34 passed=33 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-120436-9e66/rows/CP-5/run.trx slot=granted waited=0s dirty=0 source=474bd240ac00e93642329e1dc0e36da804d1bda3 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=0s executed=53.981s wall=53.983s
PHASES CP-5 slotWait=54s build=15.6397417s startup=2.8089622s testsWall=44.1586509s teardown=2.5767875s hostWall=49.5444004s
CHECKPOINT CP-6 commit=474bd240ac00e93642329e1dc0e36da804d1bda3 build=reused filter=/*/*.Invariants/*/* executed=347 passed=347 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-120436-9e66/rows/CP-6/run.trx slot=granted waited=5s dirty=0 source=474bd240ac00e93642329e1dc0e36da804d1bda3 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=5s executed=63.091s wall=68.097s
PHASES CP-6 slotWait=5s build=0s startup=10.9789507s testsWall=46.694282s teardown=1.0597524s hostWall=58.732985s
CHECKPOINT CP-33 commit=474bd240ac00e93642329e1dc0e36da804d1bda3 build=reused filter=/*/*/ReleaseGatePublicationAuthorityTests/C599A_ExecutionLedgerJoins executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-120436-9e66/rows/CP-33/run.trx slot=granted waited=5s dirty=0 source=474bd240ac00e93642329e1dc0e36da804d1bda3 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-33 waited=5s executed=28.291s wall=33.305s
PHASES CP-33 slotWait=5s build=0s startup=14.0468537s testsWall=6.3958929s teardown=1.7204391s hostWall=22.1631859s
BUDGET wall=490.772s execution=421.709s admissionOnly=69.063s
wall: 8m10s  sequential-equivalent: 4m07s  builds: 2  max-concurrent-builds: 1  rows: 3 green 1 red 0 skipped
verdict: RED exit=1
```

### 20261226-121316-9c8a

```text
Build tests/Antiphon.Migrations.Tests slot=granted waited=2s
run: 20261226-121316-9c8a   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121316-9c8a/manifest.resolved.yaml
commit: 80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-5 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/(AddReviewRunExecutorClaimMigrationTests*)|(BaselineEquivalenceTests*)|(DatabaseReleaseMigrationTests*)|(HostLoadPendingEventsMigrationTests*)|(LegacyMigrationChainTests*)|(MigrationTargetModelTests*)|(MigrationWindowGuardTests*)|(RestrictCapabilityScopeDeleteMigrationTests*)|(WholeMigrationHistoryTests*)/* executed=34 passed=34 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121316-9c8a/rows/CP-5/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=0s executed=61.727s wall=61.735s
PHASES CP-5 slotWait=2s build=23.4837165s startup=2.3536675s testsWall=51.6104048s teardown=3.4564986s hostWall=57.4205708s
BUDGET wall=93.300s execution=91.291s admissionOnly=2.009s
wall: 1m33s  sequential-equivalent: 1m01s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
verdict: GREEN exit=0
```

### 20261226-121517-e99e

```text
Build tests/Antiphon.Server.AgentTui.Tests slot=granted waited=7s
Build tests/Antiphon.Server.Cards.Tests slot=granted waited=13s
Build tests/Antiphon.Server.DataRetention.Tests slot=granted waited=14s
Build tests/Antiphon.Server.Persistence.Tests slot=granted waited=13s
Build tests/Antiphon.Server.PhoneHome.Tests slot=granted waited=49s
Build tests/Antiphon.Server.Review.Tests slot=granted waited=55s
Build tests/Antiphon.Server.ReviewWeb.Tests slot=granted waited=16s
Build tests/Antiphon.Server.RunnerCapacity.Tests slot=granted waited=8s
Build tests/Antiphon.Tests.Scripts slot=granted waited=39s
run: 20261226-121517-e99e   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/manifest.resolved.yaml
commit: 80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-15 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/AgentTuiSecretMigrationPolicyTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-15/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-15 waited=0s executed=7.815s wall=7.832s
PHASES CP-15 slotWait=7s build=27.467982s startup=2.4942661s testsWall=0.1825109s teardown=0.4229973s hostWall=3.0997743s
CHECKPOINT CP-16 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/CardThreadEndpointTests/* executed=9 passed=9 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-16/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-16 waited=0s executed=46.760s wall=46.799s
PHASES CP-16 slotWait=13s build=20.8141726s startup=31.0186912s testsWall=5.5905416s teardown=5.8930704s hostWall=42.5023031s
CHECKPOINT CP-17 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/DataRetentionServiceTests/* executed=99 passed=99 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-17/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-17 waited=0s executed=80.422s wall=80.424s
PHASES CP-17 slotWait=14s build=18.625265s startup=12.5404223s testsWall=44.3038053s teardown=12.3128581s hostWall=69.1570857s
CHECKPOINT CP-18 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/(AppDbContextModelTests*)|(ReviewLearnMergedAtMigrationTests*)|(ReviewOutboxSchemaTests*)|(ReviewTriggerCoverageStoreTests*)|(ReviewTriggerStoreTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)/* executed=36 passed=36 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-18/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-18 waited=0s executed=48.389s wall=48.392s
PHASES CP-18 slotWait=13s build=18.0344495s startup=14.5150736s testsWall=17.3777362s teardown=9.45196s hostWall=41.3447698s
CHECKPOINT CP-19 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/PhoneHomeTaskDispatchProjectionTests/* executed=18 passed=18 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-19/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-19 waited=0s executed=54.428s wall=54.434s
PHASES CP-19 slotWait=49s build=37.6195962s startup=16.9906263s testsWall=22.0932525s teardown=9.5397889s hostWall=48.6236677s
CHECKPOINT CP-20 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/(ReviewEvalCaseFormatTests*)|(ReviewFileClassifierTests*)/* executed=50 passed=50 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-20/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-20 waited=0s executed=15.046s wall=15.050s
PHASES CP-20 slotWait=55s build=35.5301126s startup=7.5509719s testsWall=0.6872992s teardown=0.6168052s hostWall=8.8550765s
CHECKPOINT CP-22 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/(RunnerSlotEndpointTests*)|(SeatOccupancySamplerPostgresTests*)/* executed=17 passed=17 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-22/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-22 waited=0s executed=38.955s wall=38.957s
PHASES CP-22 slotWait=8s build=31.1999363s startup=14.3419695s testsWall=11.6451106s teardown=8.3559511s hostWall=34.3430312s
CHECKPOINT CP-25 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/(Card2687HotfixCheckTests*)|(QualificationRestartTests*)|(RcInputManifestTests*)|(RcProjectSelectionTests*)|(RebaseOntoTests*)|(SolutionImpactTests*)|(ReleaseGateLibraryTests*)|(CliLauncherTests*)|(LiveLaneProjectIsolationTests*)/* executed=171 passed=170 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-25/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-25 waited=0s executed=19.904s wall=19.906s
PHASES CP-25 slotWait=39s build=18.5236709s startup=2.7957114s testsWall=13.1411604s teardown=0.4690231s hostWall=16.405895s
CHECKPOINT CP-21 commit=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f build=ok filter=/*/*/(ReviewDeckSlideTests*)|(ReviewSignInApiTests*)/* executed=101 passed=101 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-121517-e99e/rows/CP-21/run.trx slot=granted waited=0s dirty=0 source=80ab0fdbe16f3c3ef632421b5b0ab59d189b9d4f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-21 waited=0s executed=165.869s wall=165.885s
PHASES CP-21 slotWait=16s build=53.739505s startup=27.233159s testsWall=123.874815s teardown=8.4944261s hostWall=159.6024001s
BUDGET wall=563.079s execution=548.921s admissionOnly=14.159s
wall: 9m23s  sequential-equivalent: 7m57s  builds: 9  max-concurrent-builds: 1  rows: 8 green 1 red 0 skipped
verdict: RED exit=1
```

### 20261226-122616-69df

```text
Build tests/Antiphon.Tests.Scripts slot=granted waited=0s
run: 20261226-122616-69df   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122616-69df/manifest.resolved.yaml
commit: 6302131838d2d59390a75f4da66295071da74ade  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 6302131838d2d59390a75f4da66295071da74ade state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-25 commit=6302131838d2d59390a75f4da66295071da74ade build=ok filter=/*/*/(Card2687HotfixCheckTests*)|(QualificationRestartTests*)|(RcInputManifestTests*)|(RcProjectSelectionTests*)|(RebaseOntoTests*)|(SolutionImpactTests*)|(ReleaseGateLibraryTests*)|(CliLauncherTests*)|(LiveLaneProjectIsolationTests*)/* executed=171 passed=171 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122616-69df/rows/CP-25/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-25 waited=0s executed=18.318s wall=18.329s
PHASES CP-25 slotWait=0s build=17.1077715s startup=3.0332739s testsWall=10.6901179s teardown=0.3115379s hostWall=14.034929s
BUDGET wall=39.669s execution=39.669s admissionOnly=0.000s
wall: 0m39s  sequential-equivalent: 0m18s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
verdict: GREEN exit=0
```

### 20261226-122940-1004

```text
Build tests/Antiphon.Agents.Pty.Tests slot=granted waited=0s
Build tests/Antiphon.E2E slot=granted waited=0s
Build tests/Antiphon.Messaging.Tests slot=granted waited=0s
Build tests/Antiphon.SessionRunner.Tests slot=granted waited=0s
run: 20261226-122940-1004   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/manifest.resolved.yaml
commit: 6302131838d2d59390a75f4da66295071da74ade  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 6302131838d2d59390a75f4da66295071da74ade state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-9 commit=6302131838d2d59390a75f4da66295071da74ade build=ok filter=/*/*/ProcessSpawnLimitTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/rows/CP-9/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-9 waited=0s executed=5.457s wall=5.478s
PHASES CP-9 slotWait=0s build=32.6595879s startup=1.831991s testsWall=0.0071121s teardown=0.2466122s hostWall=2.0857149s
CHECKPOINT CP-10 commit=6302131838d2d59390a75f4da66295071da74ade build=reused filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/rows/CP-10/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-10 waited=0s executed=24.463s wall=24.467s
PHASES CP-10 slotWait=0s build=0s startup=2.8433346s testsWall=15.4741156s teardown=0.3625519s hostWall=18.6800018s
CHECKPOINT CP-12 commit=6302131838d2d59390a75f4da66295071da74ade build=reused filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/rows/CP-12/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-12 waited=0s executed=15.100s wall=15.155s
PHASES CP-12 slotWait=0s build=23.4727679s startup=3.9113494s testsWall=0.4246891s teardown=0.6356728s hostWall=4.9717109s
CHECKPOINT CP-13 commit=6302131838d2d59390a75f4da66295071da74ade build=ok filter=/*/*/InboxConversationMigrationTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/rows/CP-13/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-13 waited=0s executed=14.736s wall=14.741s
PHASES CP-13 slotWait=0s build=18.4323472s startup=1.9414357s testsWall=8.7149176s teardown=0.3174561s hostWall=10.9738094s
CHECKPOINT CP-14 commit=6302131838d2d59390a75f4da66295071da74ade build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/rows/CP-14/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-14 waited=0s executed=7.169s wall=7.171s
PHASES CP-14 slotWait=0s build=0s startup=2.618554s testsWall=0.1108807s teardown=0.5155113s hostWall=3.2449457s
CHECKPOINT CP-23 commit=6302131838d2d59390a75f4da66295071da74ade build=ok filter=/*/*/(CustodyNamespaceBootstrapTests*)|(ProcessSpawnLimitTests*)/* executed=10 passed=10 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/rows/CP-23/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-23 waited=0s executed=10.551s wall=10.556s
PHASES CP-23 slotWait=0s build=37.6820408s startup=3.3799645s testsWall=2.1623985s teardown=0.6344077s hostWall=6.1767705s
CHECKPOINT CP-24 commit=6302131838d2d59390a75f4da66295071da74ade build=reused filter=/*/*.Invariants/*/* executed=95 passed=95 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/rows/CP-24/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-24 waited=0s executed=9.862s wall=9.867s
PHASES CP-24 slotWait=0s build=0s startup=3.1841679s testsWall=1.2342967s teardown=0.5820825s hostWall=5.0005469s
CHECKPOINT CP-11 commit=6302131838d2d59390a75f4da66295071da74ade build=ok filter=/*/*/ContractSnapshotTests/* executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-122940-1004/rows/CP-11/run.trx slot=granted waited=0s dirty=0 source=6302131838d2d59390a75f4da66295071da74ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-11 waited=0s executed=86.292s wall=86.349s
PHASES CP-11 slotWait=0s build=0s startup=3.9197544s testsWall=72.0307768s teardown=1.8219876s hostWall=77.7725187s
BUDGET wall=241.506s execution=241.505s admissionOnly=0.001s
wall: 4m01s  sequential-equivalent: 2m53s  builds: 4  max-concurrent-builds: 1  rows: 8 green 0 red 0 skipped
verdict: GREEN exit=0
```

### 20261226-123551-c964

```text
Build tests/Antiphon.Tests slot=granted waited=0s
Build tests/Antiphon.Server.Channels.Tests slot=granted waited=0s
Build tests/Antiphon.Server.PhoneHome.Tests slot=granted waited=0s
Build tests/Antiphon.Server.Hosting.Tests slot=granted waited=8s
Build tests/Antiphon.Server.Projects.Tests slot=granted waited=0s
run: 20261226-123551-c964   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-123551-c964/manifest.resolved.yaml
commit: 357e068a9d4cf5742c1e9710039bf95b420d181a  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 357e068a9d4cf5742c1e9710039bf95b420d181a state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-4 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*/(DatabaseReleaseBootTests*)|(DatabaseReleaseTests*)/* executed=23 passed=23 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-123551-c964/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=0s executed=104.569s wall=104.593s
PHASES CP-4 slotWait=0s build=156.3298629s startup=33.5646252s testsWall=50.136913s teardown=9.9446934s hostWall=93.6462314s
CHECKPOINT CP-6 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=reused filter=/*/*.Invariants/*/* executed=347 passed=347 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-123551-c964/rows/CP-6/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=0s executed=68.280s wall=68.283s
PHASES CP-6 slotWait=0s build=0s startup=9.1905185s testsWall=54.8023546s teardown=1.3024679s hostWall=65.2953408s
CHECKPOINT CP-34 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=reused filter=/*/*/(AgentTaskPoolTests*)|(CardFilePrivacyPersistenceTests*)|(DispatchHoldVisibilityTests*)|(TestDbFixtureLazyInitializationTests*)|(TestTimingOperationLabelTests*)/* executed=125 passed=125 failed=0 skipped=3 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-123551-c964/rows/CP-34/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-34 waited=0s executed=247.600s wall=247.603s
PHASES CP-34 slotWait=0s build=0s startup=24.8285708s testsWall=209.3809355s teardown=9.9519769s hostWall=244.1614833s
CHECKPOINT CP-36 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*/PhoneHomeStrandedQueueTests/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-123551-c964/rows/CP-36/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-36 waited=0s executed=63.185s wall=63.189s
PHASES CP-36 slotWait=0s build=17.4201s startup=12.5661093s testsWall=28.56954s teardown=14.8281083s hostWall=55.9637575s
CHECKPOINT CP-37 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*/PostgresStartupSafetyTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-123551-c964/rows/CP-37/run.trx slot=granted waited=3s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-37 waited=3s executed=57.808s wall=60.818s
PHASES CP-37 slotWait=11s build=20.6177707s startup=14.3506151s testsWall=29.1481877s teardown=10.0211065s hostWall=53.5199093s
CHECKPOINT CP-35 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*/ChannelInboundRecoveryTests/* executed=49 passed=49 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-123551-c964/rows/CP-35/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-35 waited=0s executed=131.871s wall=131.876s
PHASES CP-35 slotWait=0s build=40.8107948s startup=11.5862229s testsWall=110.7803939s teardown=3.9395167s hostWall=126.3061336s
CHECKPOINT CP-38 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*/ProjectReadinessCollationTests/* executed=15 passed=15 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-123551-c964/rows/CP-38/run.trx slot=granted waited=8s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-38 waited=8s executed=40.939s wall=48.953s
PHASES CP-38 slotWait=8s build=25.1161138s startup=22.3194261s testsWall=7.6997368s teardown=6.740973s hostWall=36.760136s
BUDGET wall=769.641s execution=769.480s admissionOnly=0.161s
wall: 12m49s  sequential-equivalent: 12m05s  builds: 5  max-concurrent-builds: 1  rows: 7 green 0 red 0 skipped
verdict: GREEN exit=0
```

### 20261226-124855-6e84

```text
Build tests/Antiphon.GitInProcess.Tests slot=granted waited=0s
Build tests/Antiphon.MarkdownPdf.Tests slot=granted waited=0s
Build tests/Antiphon.PtyHost.Tests slot=granted waited=2s
Build tests/Antiphon.Resilience.Tests slot=granted waited=0s
Build tests/Antiphon.Server.Git.Tests slot=granted waited=0s
Build tests/Antiphon.Tests.AssemblyCensus slot=granted waited=0s
Build tests/Antiphon.Tests.Invariants slot=granted waited=0s
run: 20261226-124855-6e84   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-124855-6e84/manifest.resolved.yaml
commit: 357e068a9d4cf5742c1e9710039bf95b420d181a  branch: feat/card-task-df5b10fa  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 357e068a9d4cf5742c1e9710039bf95b420d181a state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-27 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*.Invariants/*/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-124855-6e84/rows/CP-27/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-27 waited=0s executed=5.695s wall=5.699s
PHASES CP-27 slotWait=0s build=11.9092074s startup=2.4115487s testsWall=0.0215445s teardown=0.2675187s hostWall=2.7006117s
CHECKPOINT CP-26 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-124855-6e84/rows/CP-26/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-26 waited=0s executed=27.592s wall=27.600s
PHASES CP-26 slotWait=0s build=22.0695262s startup=2.5069458s testsWall=17.3102604s teardown=0.4100274s hostWall=20.2272337s
CHECKPOINT CP-28 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*.Invariants/*/* executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-124855-6e84/rows/CP-28/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-28 waited=0s executed=7.232s wall=7.234s
PHASES CP-28 slotWait=2s build=18.2694071s startup=2.7105082s testsWall=0.3274352s teardown=0.4613166s hostWall=3.4992598s
CHECKPOINT CP-29 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-124855-6e84/rows/CP-29/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-29 waited=0s executed=26.652s wall=26.655s
PHASES CP-29 slotWait=0s build=21.0124527s startup=3.8167292s testsWall=14.9549223s teardown=0.5528323s hostWall=19.3244838s
CHECKPOINT CP-30 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-124855-6e84/rows/CP-30/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-30 waited=0s executed=16.279s wall=16.348s
PHASES CP-30 slotWait=0s build=14.8433494s startup=4.1822364s testsWall=3.0815062s teardown=0.3911853s hostWall=7.6549272s
CHECKPOINT CP-31 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*.Invariants/*/* executed=15 passed=15 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-124855-6e84/rows/CP-31/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-31 waited=0s executed=37.993s wall=37.997s
PHASES CP-31 slotWait=0s build=41.7456436s startup=2.8602066s testsWall=28.1710933s teardown=0.5881809s hostWall=31.6194805s
CHECKPOINT CP-32 commit=357e068a9d4cf5742c1e9710039bf95b420d181a build=ok filter=/*/*.Invariants/*/* executed=327 passed=327 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-124855-6e84/rows/CP-32/run.trx slot=granted waited=0s dirty=0 source=357e068a9d4cf5742c1e9710039bf95b420d181a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-32 waited=0s executed=46.466s wall=46.469s
PHASES CP-32 slotWait=0s build=10.9790616s startup=3.550405s testsWall=38.8354738s teardown=1.0558112s hostWall=43.4416899s
BUDGET wall=216.240s execution=216.240s admissionOnly=0.000s
wall: 3m36s  sequential-equivalent: 2m48s  builds: 7  max-concurrent-builds: 1  rows: 7 green 0 red 0 skipped
verdict: GREEN exit=0
```

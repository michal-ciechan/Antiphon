# CARD-2860 dependency verification

V-1 compares the full solution direct and transitive NuGet advisories before and after. V-2 checks the telemetry endpoints, exporter defaults, trace propagation and YAML readers. V-3 requires one analyzer-enabled solution build and a review of release notes, repository queries and image inputs. R-1 is the named policy, mechanical, platform and layering guard batch. R-2 is the diff-selected impacted-classes coverage. Native-only rows stay pending for the native host. There are zero designed positive controls. The baseline NuGet audit is the red witness.

A reference change can reach most test assemblies through their shared libraries. The rows cover direct behavior and matching impact rules. Review API, migration and checkpoint process suites are the expensive selections. Existing fixtures retain their current subprocess and database use. One checkpoint build per owning project shares native output. The whole Unit lane stays with rc and nightly.

## Performance budget

The first serial CP-6 through CP-28 run took 52 minutes 17 seconds on Linux
(`20261230-155501-7bb2` at `48ffab2d4c5119b6e649908b438cd0b4a49938a5`).
The longest test row was CP-27 at about eight minutes. The combined run
needs a performance follow-up under R1. The estimates remain provisional.
Keep the existing deadlines and limit slot admission to 19 minutes.
The run's report records build and host times, with case durations in each TRX.

The package changes invalidated the build graph on CP-12 and CP-27.
The guarded refresh updates the manifest and evaluation record. Their diff
adds CP-29 to R-2. It reads the committed tree with one git call and checks the
selector, count and digest against the embedded and on-disk manifest.
Run the three rows serially in the repair group, sharing native build outputs.

## Review repair

CP-40 through CP-45 isolate the production reads on the replay before the fix.
They must expose the library failure. The final class rows include the same cases
and must pass. Count every collection and scalar, including the root and expanded
aliases. Accept 101 and 128, reject 129 through Antiphon's validation path, and
keep the last active workflow on a failed reload. Preserve stricter caller limits.

For V-1 and V-3, exercise the actual AppHost resource model before and after
alignment. Stop at host construction, before the supervisor or any listener starts.
Check the resolved YamlDotNet assembly against the server pin. No desktop launch.

### Final scope after Review 1

Keep the first 29 rows, with the two moved CP-23 classes in CP-3 and CP-30.
CP-31 through CP-39, CP-46 and CP-47 add direct callers, the selected review
and team home classes, the three process limiter rosters and the adjacent
persistence model check. The migration project pin selects all 18 downgrade
and model classes even though no migration changed. The graph and index
guards read the final records. CP-50 through CP-71 use the repository
invariant selector. Its tracked-source rules and compiled assembly censuses
span projects whose coverage cannot be inferred from a package name.
The invariant namespace rows include the checkpoint lane census, fixture
cleanup and evidence workflow checks. Verify the named classes in their TRX.

Run serially by owning project, sharing each build within a group. Allow
roughly 15 to 25 minutes per group on a warm host. The full selection exceeds
30 minutes and needs an R1 Debug follow-up from the orchestrator. Retain
the measured row, host and build times. Import the plan and set the slot
wait to 19 minutes. Keep each time limit and the per-case assertions intact.
For V-1 compare all 193 project graphs with NuGetAuditMode=all. For V-3
build the solution once with analyzers enabled and check the release notes
and shipped outputs. The depth-only rows have a separate pre-fix and
post-fix run. The class rows exercise their cases again at Final.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Final | tests/Antiphon.GitInProcess.Tests | dependencies | `/*/*/(GitInProcessAssemblyTests*)\|(InProcessGitCommandsTests*)\|(LibGit2VsGitDifferentialTests*)\|(LibGit2VsGitJunctionTests*)\|(LibGit2VsGitWorkingTreeVerdictTests*)\|(LibGit2VsGitWorktreeListTests*)/*` | R-2 | All selected classes | 6 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | Final | tests/Antiphon.Herdr.Tests | dependencies | `/*/*/FakeHerdrServerListenerTests/*` | V-2, R-1 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | Final | tests/Antiphon.HostCleanup.Tests | dependencies | `/*/*/(HostCleanupCheckpointExtractionTests*)\|(HostCleanupCheckpointReceiptTests*)/*` | R-2 | All selected classes | 2 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | Final | tests/Antiphon.MarkdownPdf.Tests | dependencies | `/*/*/FakeBrowserSolutionInvariantTests/*` | R-2 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | Final | tests/Antiphon.Messaging.Tests | dependencies | `/*/*/(EfInboxReceiptStoreTests*)\|(InboxConversationMigrationTests*)/*` | V-2, R-1, R-2 | All selected classes | 2 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | Final | tests/Antiphon.Migrations.Tests | dependencies | `/*/*/(BaselineEquivalenceTests*)\|(DatabaseReleaseMigrationTests*)\|(HostLoadPendingEventsMigrationTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(WholeMigrationHistoryTests*)/*` | R-2 | All selected classes | 7 | 14 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | Final | tests/Antiphon.Observability.Tests | dependencies | `/*/*/(LiveStartupIntegrationTests*)\|(LiveTimingTests*)\|(StartupEndpointTests*)/*` | V-2, R-1 | All selected classes | 3 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | Final | tests/Antiphon.Resilience.Tests | dependencies | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceAssemblyTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | R-2 | All selected classes | 8 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | Final | tests/Antiphon.Server.AgentInstructions.Tests | dependencies | `/*/*/SlashCommandParserTests/*` | V-2, R-1 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | Final | tests/Antiphon.Server.AgentTui.Tests | dependencies | `/*/*/AgentTuiSecretMigrationPolicyTests/*` | R-2 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-11 | Final | tests/Antiphon.Server.Cards.Tests | dependencies | `/*/*/CommandScheduleTests/*` | V-2, R-1 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-12 | Final | tests/Antiphon.Server.LandProtocol.Tests | dependencies | `/*/*/(LandNonCodeSkipTests*)\|(LandingGitBatchingTests*)/*` | R-2 | All selected classes | 2 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-13 | Final | tests/Antiphon.Server.Persistence.Tests | dependencies | `/*/*/(AppDbContextModelTests*)\|(Phase9AgentTaskLandStoreTests*)\|(ReviewLearnMergedAtMigrationTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)/*` | R-2 | All selected classes | 6 | 14 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-14 | Final | tests/Antiphon.Server.Review.Tests | dependencies | `/*/*/(ReviewCodeOwnersTests*)\|(ReviewFileClassifierTests*)\|(ReviewGuardTests*)\|(ReviewLayerBundleTests*)\|(ReviewLayerDriftTests*)\|(ReviewLearnEvalTests*)\|(ReviewPolicyLayeringTests*)\|(ReviewPromptPatchTests*)\|(ReviewSimpleChangeTests*)\|(ReviewSummaryLayoutTests*)\|(ReviewTraceOtlpExporterTests*)\|(ReviewTracePropagationTests*)\|(ReviewWorkflowOverlayReMergeTests*)\|(ReviewWorkflowOverlayTests*)\|(SafeYamlTests*)/*` | V-2, R-1, R-2 | All selected classes | 15 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-15 | Final | tests/Antiphon.Server.ReviewWeb.Tests | dependencies | `/*/*/(GitHubCodeHostTests*)\|(OidcActivationModeTests*)\|(ReviewCheckParserTests*)\|(ReviewCodeOwnersResolveTests*)\|(ReviewEvalsTests*)\|(ReviewOidcSignInApiTests*)\|(ReviewTraceExportApiTests*)\|(ReviewWorkflowApiTests*)/*` | V-2, R-1 | All selected classes | 8 | 14 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-16 | Final | tests/Antiphon.Server.RunnerCapacity.Tests | dependencies | `/*/*/(DirectRepoCommandHostsTests*)\|(RunnerDefaultMigrationTests*)/*` | V-2, R-1, R-2 | All selected classes | 2 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-17 | Final | tests/Antiphon.Server.Sessions.Tests | dependencies | `/*/*/StaleWorkingTranscriptWatchdogTests/*` | R-2 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-18 | Final | tests/Antiphon.Server.StackContracts.Tests | dependencies | `/*/*/DockerDeliveryBarrierTests/*` | V-2, R-1 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-19 | Final | tests/Antiphon.Server.TeamHome.Tests | dependencies | `/*/*/(ConfigGuideExamplesTests*)\|(FlowUnitTests*)\|(ScreensApiTests*)\|(ScreensUnitTests*)/*` | V-2, R-1 | All selected classes | 4 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-20 | Final | tests/Antiphon.Server.TrackerSync.Tests | dependencies | `/*/*/(IssueTrackerConfigParserTests*)\|(WorkflowDefinitionLoaderTests*)\|(WorkflowEngineParsingTests*)\|(WorkflowTrackerActivationTests*)/*` | V-2, R-1 | All selected classes | 4 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-21 | Final | tests/Antiphon.ServerStack.Tests | dependencies | `/*/*/ServerDockerInputsTests/*` | R-2 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-22 | Final | tests/Antiphon.TestHarness.Tests | dependencies | `/*/*/TestTraceSummaryTests/*` | V-2, R-1 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-23 | Final | tests/Antiphon.Tests | dependencies | `/*/*/(C1729LayeringGuardTests*)\|(MechanicalPcContractTests*)\|(NativeLinuxPolicyWitnessTests*)\|(ObservabilityCompositionTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TaskPlatformGuidanceTests*)\|(TestClassificationGuardTests*)\|(TestClassificationPolicyTests*)\|(TestDbFixtureLifecycleTests*)\|(TestLaneCategoryGuardTests*)/*` | V-2, R-1, R-2 | All selected classes | 11 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-24 | Final | tests/Antiphon.Tests.Checkpoints | dependencies | `/*/*/(BuildLabelTests*)\|(CheckpointManifestTests*)\|(CheckpointReceiptSafetyTests*)/*` | V-2, R-1, R-2 | All selected classes | 3 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-25 | Final | tests/Antiphon.Tests.Checkpoints.Contracts | dependencies | `/*/*/(C1981LeaseTempDriverTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointColdBuildTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointLargeStampTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(DetachedLauncherTests*)\|(HeldPipeProcessContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(TempRootSweepAnchoredDeleteTests*)/*` | R-2 | All selected classes | 20 | 14 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-26 | Final | tests/Antiphon.Tests.Invariants | dependencies | `/*/*/(AdditiveMigrationRuleWitnessTests*)\|(AntiphonTestsProjectReferenceGuardTests*)\|(CheckpointToolProjectContractTests*)\|(CustomBuildOutputGuardTests*)\|(DotnetToolManifestContractTests*)\|(E2ECopyOwnedPtyHostAppHostContractTests*)\|(LandGraphAuditProjectInstanceTests*)\|(LinkedTestHelperClosureTests*)\|(PackageVersionPinContractTests*)\|(PlanCoverageBindingInvariantTests*)\|(RepositoryAnalyzerWiringGuardTests*)\|(StagedHelperGuardTests*)\|(TestProjectSolutionMembershipTests*)/*` | V-2, R-1, R-2 | All selected classes | 13 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-27 | Final | tests/Antiphon.Tests.Release | dependencies | `/*/*/(C2607ImpactReleaseTests*)\|(IncrementalSelectionSoundnessInvariantTests*)\|(LandGraphEvaluationTests*)\|(LandGraphLandRefreshTests*)\|(QualificationRestartTests*)\|(RcImpactSelectionTests*)\|(RcInputOwnersMapTests*)\|(RcManifestIntegrationTests*)\|(ReleaseImpactEvaluationTests*)\|(ReleaseImpactRuntimeTests*)\|(ReleasePublishTests*)/*` | R-2 | All selected classes | 11 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-28 | Final | tests/Antiphon.Tests.Scripts | dependencies | `/*/*/(CheckpointToolCommandTests*)\|(DerivedImpactIndexTests*)\|(ImpactedClassesCensusTests*)\|(ImpactedClassesSelectorTests*)\|(NightlyDiscoveryParserTests*)\|(NightlyPolicyTests*)\|(NightlyPrerequisiteTests*)\|(ReleaseGateE2EEvidenceTests*)\|(ReleaseGatePlatformTests*)\|(ReleaseGatePolicyTests*)\|(RepoCommandsFileTests*)\|(TestSelectionCatalogTests*)/*` | V-2, R-1, R-2 | All selected classes | 12 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-29 | Final | tests/Antiphon.Tests | graph | `/*/*/LandNonCodeSkipInvariantTests/*` | R-2 | LandNonCodeSkipInvariantTests | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-30 | Final | tests/Antiphon.Server.Git.Tests | dependencies | `/*/*/ServerGitProcessTests/*` | R-2 | ServerGitProcessTests | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-40 | Red | tests/Antiphon.Server.Review.Tests | depth | `/*/*/(SafeYamlTests*)\|(ReviewSummaryLayoutTests*)/C2860_*` | V-2 | Depth boundary | 4 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-41 | Red | tests/Antiphon.Server.TrackerSync.Tests | depth | `/*/*/WorkflowDefinitionLoaderTests/C2860_*` | V-2 | Depth boundary | 3 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-42 | Red | tests/Antiphon.Server.TeamHome.Tests | depth | `/*/*/(ScreensUnitTests*)\|(FlowUnitTests*)/C2860_*` | V-2 | Depth boundary | 2 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-43 | Red | tests/Antiphon.Tests.Scripts | depth | `/*/*/RepoCommandsFileTests/C2860_*` | V-2 | Depth boundary | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-44 | Red | tests/Antiphon.Server.ReviewWeb.Tests | depth | `/*/*/ReviewEvalsTests/C2860_*` | V-2 | Depth boundary | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-45 | Red | tests/Antiphon.Tests.Checkpoints | depth | `/*/*/CheckpointManifestTests/C2860_*` | V-2 | Depth boundary | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-31 | Final | tests/Antiphon.Server.Review.Tests | dependencies | `/*/*/(ApiReviewAgentRunnerTests*)\|(ReviewCallCapTests*)\|(ReviewCategoriseSamplingTests*)\|(ReviewCliProfileTests*)\|(ReviewCommandAdmissionTests*)\|(ReviewCommandNodeTests*)\|(ReviewContextPlanTests*)\|(ReviewDeckEvalTests*)\|(ReviewEvalCaseFormatTests*)\|(ReviewEvalCaseSnapshotTests*)\|(ReviewEvalImportTests*)\|(ReviewEvalPinnedHeadTests*)\|(ReviewExtensionTests*)\|(ReviewFileConventionsTests*)\|(ReviewFixVerifierTests*)\|(ReviewLayerCandidateEvalTests*)\|(ReviewLayerReMergeTests*)\|(ReviewModelPricingTests*)\|(ReviewPolicyBundleEditTests*)\|(ReviewPolicyPathLabelTests*)\|(ReviewReplyIntentEvalTests*)\|(ReviewReplyJudgeTests*)\|(ReviewRiskTierTests*)\|(ReviewShippedChangesTests*)\|(ReviewTraceExportTests*)\|(ReviewTriggerAuthorTests*)\|(ReviewTriggerOwnerPositionTests*)\|(ReviewTriggerResolverTests*)\|(ReviewTriggerSizeGuardTests*)\|(ReviewTriggerSpendBudgetTests*)\|(ReviewVerifyUnitsTests*)\|(ReviewWorkflowValidatorTests*)/*` | V-2, R-2 | All selected classes | 32 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-32 | Final | tests/Antiphon.Server.ReviewWeb.Tests | dependencies | `/*/*/(C2272HistoricalLocalEvalTests*)\|(OidcActivationBoundaryTests*)\|(OidcSignInCoreTests*)\|(ReviewActivationEvalTests*)\|(ReviewCallCapWorkflowTests*)\|(ReviewEndToEndApiTests*)\|(ReviewEvalVariantTests*)\|(ReviewPackComparisonTests*)\|(ReviewRepoLockTests*)\|(ReviewTriggerPolicyApiTests*)/*` | V-2, R-2 | All selected classes | 10 | 14 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-33 | Final | tests/Antiphon.Server.Workflows.Tests | dependencies | `/*/*/(WorkflowEngineTests*)\|(WorkflowEngineUnitTests*)/*` | V-2 | All selected classes | 2 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-34 | Final | tests/Antiphon.Server.TeamHome.Tests | dependencies | `/*/*/(AfterMergeUnitTests*)\|(FlowApiTests*)\|(ScenarioScoresUnitTests*)/*` | V-2, R-2 | All selected classes | 3 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-35 | Final | tests/Antiphon.Tests.Scripts | dependencies | `/*/*/(LiveLaneCommissionTests*)\|(LiveLaneRunnerTests*)\|(NightlyVerificationContractTests*)\|(NightlyWatchdogCoreTests*)/*` | V-2 | All selected classes | 4 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-36 | Final | tests/Antiphon.Tests.Checkpoints | dependencies | `/*/*/(C1217ConditionalSkipContractTests*)\|(CheckpointAdmissionContractTests*)\|(CheckpointAnalyzerDefaultTests*)\|(CheckpointCallerBudgetTests*)\|(CheckpointImportTests*)\|(CheckpointRepeatConfigurationTests*)\|(RowRedirectTests*)/*` | V-2 | All selected classes | 7 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-37 | Final | tests/Antiphon.ServerStack.Tests | dependencies | `/*/*/Server2PostgresComposeTests/*` | V-2 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-38 | Final | tests/Antiphon.SessionRunner.Tests | dependencies | `/*/*/(DirectRepoCommandRoutesTests*)\|(ProcessSpawnLimitTests*)\|(RunnerRepoCommandsTests*)/*` | V-2, R-2 | All selected classes | 3 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-39 | Final | tests/Antiphon.Agents.Pty.Tests | dependencies | `/*/*/ProcessSpawnLimitTests/*` | R-2 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-46 | Final | tests/Antiphon.Tests | dependencies | `/*/*/(ProcessSpawnLimitTests*)\|(SourceRevisionStampContractTests*)/*` | R-2 | All selected classes | 2 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-47 | Final | tests/Antiphon.Server.Persistence.Tests | dependencies | `/*/*/SessionTranscriptSummaryMigrationInvariantTests/*` | R-2 | All selected classes | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-50 | Final | tests/Antiphon.Agents.Pty.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-51 | Final | tests/Antiphon.E2E | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-52 | Final | tests/Antiphon.GitInProcess.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-53 | Final | tests/Antiphon.MarkdownPdf.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-54 | Final | tests/Antiphon.Messaging.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-55 | Final | tests/Antiphon.PtyHost.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-56 | Final | tests/Antiphon.Resilience.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-57 | Final | tests/Antiphon.Server.DesktopLegacyRelease.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-58 | Final | tests/Antiphon.Server.Git.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-59 | Final | tests/Antiphon.Server.PhoneHome.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-60 | Final | tests/Antiphon.Server.RunnerSettlement.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-61 | Final | tests/Antiphon.Server.TaskCommits.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-62 | Final | tests/Antiphon.Server.WorktreeCleanup.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-63 | Final | tests/Antiphon.ServerStack.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-64 | Final | tests/Antiphon.SessionRunner.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-65 | Final | tests/Antiphon.TestHarness.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-66 | Final | tests/Antiphon.Tests.AssemblyCensus | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-67 | Final | tests/Antiphon.Tests.Invariants | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-68 | Final | tests/Antiphon.Tests.Release | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-69 | Final | tests/Antiphon.Tests.Scripts | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-70 | Final | tests/Antiphon.Tests.Tui | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-71 | Final | tests/Antiphon.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Repository invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |

### Native Windows
- tests/Antiphon.Tests.Checkpoints.Contracts `/*/*/(CheckpointFixtureGitEnvironmentTests*)|(CheckpointLargeStampTests*)|(CheckpointRecoveryFixtureTests*)|(CheckpointRecoveryWindowsTests*)|(CheckpointRepeatHostTests*)|(CheckpointShadowCustodyTests*)|(CheckpointStatePublicationTests*)|(CheckpointStepDeadlineProcessContractTests*)|(CheckpointTempLifecycleTests*)|(CheckpointWindowsAnchoredDeleteTests*)|(CheckpointWindowsAnchoredPathDeleteWitnessTests*)|(RerunFilterHostTests*)|(TimeoutProcessContractTests*)/*`

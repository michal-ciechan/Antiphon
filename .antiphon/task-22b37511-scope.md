# CARD-2206 repair verification scope

Review 9fefb850 identified a seven-case release credit regression and a lockout
after an interrupted installation. CP-41 and CP-42 record the starting state at
d4592c461bd174b8c99efeba6d21c57d6357eda6. CP-43 and CP-44 record the new
regressions at 572818e30309b420ca46db811e23bc464488b820. Those red manifests
are separate. Run the rows below at the pushed repair tip.

CP-4 exercises the release floor, startup, refusal, warning and restart. CP-5
checks empty history through tip, interrupted installation, model equivalence
and safe downgrade. CP-7 and CP-48 split the original 954-case CP-7 across two filters.
Together with CP-40 and CP-47 they cover the authority, promotion and publishing
classes, including the two C599 note checks. CP-6 and the other Invariants
namespace filters use the repository selector. The remaining groups cover the
other release projects, guards, and portable impact selections. Review the
Windows-only cases separately. Counts below are floors. Check every class
against fresh TRX, including parameter expansions and platform skips.

Estimates are provisional on Linux, based on earlier CP timings and the
duration roster. Split the work by group and reuse each project build within
the group. The PostgreSQL template is shared. Only a real empty database can
exercise the interval before the first migration. The restart test needs two
successive hosts on the same clone. No live release, deployment or Mutation
is part of this run.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-4 | tip | `tests/Antiphon.Tests` | startup | `/*/*/(DatabaseReleaseBootTests*)\|(DatabaseReleaseTests*)/*` | CARD-2206 | all selected cases, no failures | 25 | 2 |
| CP-5 | tip | `tests/Antiphon.Migrations.Tests` | startup | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(DatabaseReleaseMigrationTests*)\|(HostLoadPendingEventsMigrationTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | CARD-2206 | all selected cases, no failures | 35 | 2 |
| CP-6 | tip | `tests/Antiphon.Tests` | startup | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 347 | 3 |
| CP-40 | tip | `tests/Antiphon.Tests` | startup | `/*/*/(ReleaseAuthorityTests*)\|(ReleaseCandidateGitTests*)\|(ReleaseCandidateTests*)\|(ReleaseCutTests*)\|(ReleaseImpactScriptTests*)\|(ReleasePromoteTests*)\|(ReleasePublishTests*)\|(ReleaseSelectionAttemptTests*)\|(ReleaseSelectionHopSeedTests*)\|(ReleaseStatusTests*)\|(ReleaseTagAllocatorTests*)/*` | CARD-2206 | all selected cases, no failures | 70 | 5 |
| CP-47 | tip | `tests/Antiphon.Tests` | startup | `/*/*/(ReleaseGateActivationTests*)\|(ReleaseGateAuthorityContractTests*)\|(ReleaseGateE2EEvidenceTests*)\|(ReleaseGateFollowupTests*)\|(ReleaseGatePlatformTests*)\|(ReleaseGatePolicyTests*)\|(ReleaseGatePublicationAuthorityTests*)\|(ReleaseGateRegistrationTests*)\|(ReleaseGateRunTests*)\|(ReleaseGateStatusTests*)/*` | CARD-2206 | all 62 portable methods pass and C599_CloneOwnership requires Windows | 62 | 5 |
| CP-7 | tip | `tests/Antiphon.Tests` | credit | `/*/*/(AgentBundleAttachmentTests*)\|(C2607ImpactReleaseTests*)\|(CapacityAdmissionLifecycleTests*)\|(ChannelOutboundDeliveryTests*)\|(DeployAmServiceTests*)\|(DerivedImpactIndexTests*)\|(DockerStackContractTests*)\|(GitIgnorePreviewTests*)\|(HangfireLeaseDocumentationTests*)\|(HangfirePostgreSqlStorageTests*)\|(ImpactedClassesCensusTests*)\|(ImpactedClassesSelectorTests*)\|(IncrementalSelectionSoundnessTests*)\|(LandConflictResolverSpawnTests*)\|(LandGeneratedArtifactTests*)\|(LandGraphLandRefreshTests*)/*` | CARD-2206 | all selected cases, no failures | 527 | 7 |
| CP-48 | tip | `tests/Antiphon.Tests` | credit | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(OutputDistillationApplyRaceTests*)\|(ProcessSpawnLimitTests*)\|(RcInputOwnersMapTests*)\|(ReleaseImpactEnvelopeTests*)\|(ReleaseImpactEvaluationTests*)\|(ReleaseImpactRuntimeTests*)\|(ScopeResolverAreaTests*)\|(ServerDockerInputsTests*)\|(ServerImagePushCredentialTests*)\|(SiblingToolReportBoundaryTests*)\|(SourceRevisionStampContractTests*)\|(TestDbFixtureLifecycleTests*)\|(TestClassificationPolicyTests*)\|(SlowTestTripwireTests*)/*` | CARD-2206 | all selected cases, no failures | 427 | 7 |
| CP-8 | tip | `tests/Antiphon.Tests` | credit | `/*/*/(AgentSessionRuntimeTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(AmServiceDeployReadinessTests*)\|(ChannelBridgeTests*)\|(ChannelOutboundUnifiedPathTests*)\|(DelegationCapabilityTests*)\|(DurableRunnerSpillReceiptTests*)\|(ExpectationSnapshotTests*)\|(LegacyCheckNotePublicationTests*)\|(RunnerDefaultMigrationTests*)\|(SlowTestRegistryMergeTests*)\|(SpecialistExecutionIdentityTests*)\|(TaskPlatformDispatchTests*)\|(TestSelectionCatalogTests*)\|(TestSelectionExecutionTests*)\|(WorktreeDefaultCallerTests*)/*` | CARD-2206 | all selected cases, no failures | 321 | 6 |
| CP-34 | tip | `tests/Antiphon.Tests` | credit | `/*/*/(AgentTaskPoolTests*)\|(CardFilePrivacyPersistenceTests*)\|(DispatchHoldVisibilityTests*)\|(TestDbFixtureLazyInitializationTests*)\|(TestTimingOperationLabelTests*)/*` | CARD-2206 | all selected cases, no failures | 125 | 4 |
| CP-25 | tip | `tests/Antiphon.Tests.Scripts` | scripts | `/*/*/(Card2687HotfixCheckTests*)\|(QualificationRestartTests*)\|(RcInputManifestTests*)\|(RcProjectSelectionTests*)\|(RebaseOntoTests*)\|(SolutionImpactTests*)\|(ReleaseGateLibraryTests*)\|(CliLauncherTests*)\|(LiveLaneProjectIsolationTests*)\|(ReleaseImpactProjectTests*)\|(ReleaseImpactRelationTests*)\|(NightlyRunParityTests*)/*` | CARD-2206 | all selected cases, no failures | 171 | 4 |
| CP-45 | tip | `tests/Antiphon.E2E` | frontend | `/*/*/(ReleaseGateIsolationTests*)\|(ReleaseGateReportDeliveryTests*)/*` | CARD-2206 | all selected cases, no failures | 5 | 10 |
| CP-11 | tip | `tests/Antiphon.E2E` | frontend | `/*/*/ContractSnapshotTests/*` | CARD-2206 | all selected cases, no failures | 8 | 2 |
| CP-10 | tip | `tests/Antiphon.Agents.Pty.Tests` | agents | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 16 | 1 |
| CP-12 | tip | `tests/Antiphon.E2E` | frontend | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 2 | 1 |
| CP-26 | tip | `tests/Antiphon.GitInProcess.Tests` | guards | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 3 | 1 |
| CP-27 | tip | `tests/Antiphon.MarkdownPdf.Tests` | guards | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 1 | 1 |
| CP-14 | tip | `tests/Antiphon.Messaging.Tests` | agents | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 3 | 1 |
| CP-28 | tip | `tests/Antiphon.PtyHost.Tests` | guards | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 4 | 1 |
| CP-29 | tip | `tests/Antiphon.Resilience.Tests` | guards | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 2 | 1 |
| CP-30 | tip | `tests/Antiphon.Server.Git.Tests` | guards | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 3 | 1 |
| CP-24 | tip | `tests/Antiphon.SessionRunner.Tests` | agents | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 95 | 1 |
| CP-31 | tip | `tests/Antiphon.Tests.AssemblyCensus` | guards | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 15 | 5 |
| CP-32 | tip | `tests/Antiphon.Tests.Invariants` | guards | `/*/*.Invariants/*/*` | CARD-2206 | all selected cases, no failures | 327 | 1 |
| CP-9 | tip | `tests/Antiphon.Agents.Pty.Tests` | agents | `/*/*/(ProcessSpawnLimitTests*)/*` | CARD-2206 | all selected cases, no failures | 1 | 2 |
| CP-13 | tip | `tests/Antiphon.Messaging.Tests` | agents | `/*/*/(InboxConversationMigrationTests*)/*` | CARD-2206 | all selected cases, no failures | 2 | 2 |
| CP-15 | tip | `tests/Antiphon.Server.AgentTui.Tests` | storage | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | CARD-2206 | all selected cases, no failures | 3 | 2 |
| CP-16 | tip | `tests/Antiphon.Server.Cards.Tests` | storage | `/*/*/(CardThreadEndpointTests*)/*` | CARD-2206 | all selected cases, no failures | 9 | 2 |
| CP-35 | tip | `tests/Antiphon.Server.Channels.Tests` | services | `/*/*/(ChannelInboundRecoveryTests*)/*` | CARD-2206 | all selected cases, no failures | 49 | 2 |
| CP-17 | tip | `tests/Antiphon.Server.DataRetention.Tests` | storage | `/*/*/(DataRetentionServiceTests*)/*` | CARD-2206 | all selected cases, no failures | 99 | 2 |
| CP-37 | tip | `tests/Antiphon.Server.Hosting.Tests` | services | `/*/*/(PostgresStartupSafetyTests*)/*` | CARD-2206 | all selected cases, no failures | 3 | 2 |
| CP-18 | tip | `tests/Antiphon.Server.Persistence.Tests` | storage | `/*/*/(AppDbContextModelTests*)\|(ReviewLearnMergedAtMigrationTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | CARD-2206 | all selected cases, no failures | 36 | 2 |
| CP-19 | tip | `tests/Antiphon.Server.PhoneHome.Tests` | storage | `/*/*/(PhoneHomeStrandedQueueTests*)\|(PhoneHomeTaskDispatchProjectionTests*)/*` | CARD-2206 | all selected cases, no failures | 18 | 2 |
| CP-38 | tip | `tests/Antiphon.Server.Projects.Tests` | services | `/*/*/(ProjectReadinessCollationTests*)/*` | CARD-2206 | all selected cases, no failures | 15 | 2 |
| CP-20 | tip | `tests/Antiphon.Server.Review.Tests` | services | `/*/*/(ReviewEvalCaseFormatTests*)\|(ReviewFileClassifierTests*)/*` | CARD-2206 | all selected cases, no failures | 50 | 2 |
| CP-21 | tip | `tests/Antiphon.Server.ReviewWeb.Tests` | services | `/*/*/(ReviewDeckSlideTests*)\|(ReviewSignInApiTests*)/*` | CARD-2206 | all selected cases, no failures | 101 | 2 |
| CP-22 | tip | `tests/Antiphon.Server.RunnerCapacity.Tests` | services | `/*/*/(RunnerSlotEndpointTests*)\|(SeatOccupancySamplerPostgresTests*)/*` | CARD-2206 | all selected cases, no failures | 17 | 2 |
| CP-23 | tip | `tests/Antiphon.SessionRunner.Tests` | agents | `/*/*/(CustodyNamespaceBootstrapTests*)\|(ProcessSpawnLimitTests*)/*` | CARD-2206 | all selected cases, no failures | 10 | 2 |
| CP-50 | tip | `tests/Antiphon.Tests` | impact0 | `/*/*/(AgentSessionCancelledTurnTests*)\|(AgentTaskLandRequestTests*)/*` | CARD-2206 | all selected cases, no failures | 2 | 9 |
| CP-51 | tip | `tests/Antiphon.Tests` | impact0 | `/*/*/(AgentTaskReplyIntegrationTests*)\|(ChannelOutboundRecoveryTests*)/*` | CARD-2206 | all selected cases, no failures | 2 | 12 |
| CP-52 | tip | `tests/Antiphon.Tests` | impact1 | `/*/*/(DispatchBaseNotificationTests*)\|(TestSelectionTests*)/*` | CARD-2206 | all selected cases, no failures | 2 | 10 |
| CP-53 | tip | `tests/Antiphon.Tests` | impact1 | `/*/*/(ChangeAwareReleaseTests*)/*` | CARD-2206 | all selected cases, no failures | 1 | 9 |
| CP-54 | tip | `tests/Antiphon.Tests` | impact2 | `/*/*/(ChannelOutboundUnifiedTransportTests*)/*` | CARD-2206 | all selected cases, no failures | 1 | 12 |
| CP-55 | tip | `tests/Antiphon.Tests` | impact2 | `/*/*/(DelegationDispatchRecoveryBoundaryTests*)/*` | CARD-2206 | all selected cases, no failures | 1 | 12 |
| CP-46 | tip | `tests/Antiphon.Tests` | scripts | `/*/*/(AntiphonCliLauncherTests*)\|(C1733AllocatorFixtureTests*)\|(LiveLaneCensusTests*)\|(NightlyScriptsTests*)\|(QualificationTimingCaptureTests*)\|(RcFailedFirstExecutionTests*)\|(RcRunEvidenceTests*)\|(RcStoppedRunSeedTests*)\|(TimeoutAuditTests*)/*` | CARD-2206 | all selected cases, no failures | 9 | 6 |

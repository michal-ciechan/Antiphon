# CARD-0670 desktop retirement for reported non-Code tasks

Code task `ccd918e5` at `faa0283402ca184daa57c5c022acfff0b7b8c0f8`. The card and the December 26 operator decision supply the requirements.

Use the existing desktop release job, its preview, durable cursors, system filing, guarded removal and contention-aware lease. For the new policy require a stored report, use the runner window with a 12-hour minimum, cap inspections at ten per tick and keep the local branch and origin. Account for live continuations including queued tasks without a worktree. Remember the branch decision across retries. Keep manual and publication cleanup separate. Outside writes to owned folders are unsupported and risk loss.

## Verification

- V-1 covers the exact retention boundary, a longer configured runner window, preview, dry tick, a finished Review and branch preservation.
- V-2 covers separate holds for live status, missing report, session, slot, age, Code ownership and an open follow-up, including a link created after selection. Completing the continuation permits retirement.
- V-3 covers a restart after a durable removal result and before terminal save. Require one attempt, a completed receipt, absent checkout and registration and unchanged local and remote tips.
- V-4 checks the batch cap and a single reason log for each unchanged dirty or unpublished folder across due sweeps.
- R-1 covers desktop settings, policy, switch, guarded removal, ownership, evidence, pacing, contention, residue and recovery callers. First run the red rows on test-only commits. Run the whole new class in CP-2 after implementation. CP-1b corrects a logger setup error in CP-1. CP-1c isolates a callback that re-entered the fixture interceptor in CP-1b.
- R-2 covers the impact selection, persistence, policy, mechanical, platform, layering and discovery guards. The parallel Antiphon.Tests invariant row follows all classes in its Invariants namespaces, an open set checking tracked paths and compiled discovery. Inspect fresh TRX and receipt provenance. Run the index and graph tools, evidence-diff and the analyzer build. Native Windows acceptance includes C0824DesktopLegacyReleaseNativeTests and the portable release and retirement classes. Preview instructions are in the orchestration guide. Use fixture repositories only.
- The brief supplied zero PC IDs. [Unbound candidates](../mutations/2026-12-27-card-0670-candidate.md) await SourceLanding Mutation.

## Cost

Use the existing Git template and disposable schema per case. GitProcessSpawnLimit bounds fixture-only Git children to two through four. LibGit2Sharp seeds commits and pushes. A fake clock drives deadlines. The batch test uses eleven empty directories, the minimum overflow. Reuse one world for the independent holds and a successful control. Expect 3 to 50 Git calls per case including fixture work, roughly 9 to 150 Windows processes at 0.6 seconds each. The initial Linux build took 379 seconds. Allow eight minutes for a cold main build, a minute per host and eight minutes for the invariant row. Group nearby Git cases and share the main build across the green rows. Use the brief's 3600-second checkpoint deadline and retain all existing case timeouts.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | baseline | `/*/*/ReportedWorktreeReleaseTests/*` | V-1, V-2, V-3, V-4 | before fix | 5 | 9 |
| CP-1b | red-log | tests/Antiphon.Tests | logging | `/*/*/ReportedWorktreeReleaseTests/*` | V-1, V-2, V-3, V-4 | before fix | 6 | 6 |
| CP-1c | red-late | tests/Antiphon.Tests | continuation | `/*/*/ReportedWorktreeReleaseTests/Continuation_queued_after_filing_blocks_the_guarded_removal` | V-2 | late continuation loses checkout | 1 | 5 |
| CP-2 | green | tests/Antiphon.Tests | reported | `/*/*/(DesktopLegacyReleasePolicyUnitTests*)\|(ReportedWorktreeReleaseTests*)\|(RetirementLeaseTests*)\|(TaskWorktreeRetirementPolicyTests*)/*` | V-1, V-2, V-3, V-4, R-1 | pass | 12 | 9 |
| CP-3 | green | CP-2 | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 300 | 8 |
| CP-4 | green | CP-2 | desktop | `/*/*/(C0824DesktopLegacyReleasePolicyTests*)\|(C0824DesktopLegacyReleaseSettingsTests*)\|(C0824DesktopLegacyReleaseSwitchTests*)/*` | R-1 | pass | 140 | 11 |
| CP-5 | green | CP-2 | removal | `/*/*/(CompletedCardWorktreeRemovalTests*)\|(LandingRemovalPolicyControlTests*)\|(TaskWorktreeRetirementTests*)\|(WorktreeResidueCandidateRowTests*)\|(WorktreeResidueRecoveryTests*)\|(WorktreeResidueRegistrationTests*)\|(WorktreeResidueSweepTests*)\|(WorktreeRetirementRaceTests*)\|(SettledWorktreeRemovalTests*)\|(WorktreeRemovalAuthorityTests*)/*` | R-1 | pass | 50 | 7 |
| CP-6 | green | CP-2 | workspace | `/*/*/(C0824RefOnlyBoundaryTests*)\|(C0824RefOnlyCleanupTests*)\|(C1708ReflogSalvageTests*)\|(C2244WorktreeRootResolutionTests*)\|(C2531HeldSyncDebtTests*)\|(C2696BuildOutputPruneTests*)\|(CardWorktreeMirrorCleanupTests*)\|(DelegationWorktreeTests*)\|(WorktreeBaseSelectionTests*)/*` | R-1 | pass | 28 | 7 |
| CP-7 | green | CP-2 | runner | `/*/*/(C1677RetentionServerTests*)\|(C1677TempSweepServerTests*)\|(RunnerWorktreeRetentionServiceUnitTests*)/*` | R-2 | pass | 12 | 4 |
| CP-8 | green | CP-2 | guards | `/*/*/(AdmissionClass53RetryTests*)\|(AgentAttachHerdrTests*)\|(AgentBundleAttachmentTests*)\|(HangfirePostgreSqlStorageTests*)\|(HangfireStorageSelectionTests*)\|(InstructionBundleTests*)\|(InstructionFileStampTests*)\|(LandGeneratedArtifactTests*)\|(LiveLaneIsolationTests*)\|(MergeHighRadiusSubsetTests*)\|(ProcessSpawnLimitTests*)\|(ReleaseImpactRuntimeTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-2 | pass | 30 | 6 |
| CP-9 | green | tests/Antiphon.Server.Persistence.Tests | affected-9 | `/*/*/(AppDbContextModelTests*)\|(Phase9DesktopLegacyReleaseStoreTests*)\|(Phase9TaskWorktreeRetirementStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-2 | pass | 4 | 3 |
| CP-10 | green | tests/Antiphon.Server.Settings.Tests | affected-10 | `/*/*/(C1677RetentionSettingsTests*)/*` | R-2 | pass | 1 | 3 |
| CP-11 | green | tests/Antiphon.SessionRunner.Tests | affected-11 | `/*/*/(ProcessSpawnLimitTests*)/*` | R-2 | pass | 1 | 3 |
| CP-12 | green | tests/Antiphon.Tests.AssemblyCensus | affected-12 | `/*/*/(CheckpointLaneCensusTests*)/*` | R-2 | pass | 1 | 6 |
| CP-13 | green | tests/Antiphon.Tests.Invariants | affected-13 | `/*/*/(AgentContextContractTests*)\|(BlockedTaskParkProjectionTests*)\|(DockerStackDocumentationTests*)\|(OrchestratorInstructionsGuidanceTests*)\|(PerTaskFinalUnitLaneWitnessTests*)\|(PostgresPoolConfigurationTests*)\|(PublishedRoutingDocumentationTests*)\|(ReviewTestQualityChecklistWitnessTests*)\|(StableBuildOutputDocumentationTests*)\|(StandingPipelinePolicyDocumentationTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2 | pass | 11 | 3 |
| CP-14 | green | tests/Antiphon.Agents.Pty.Tests | affected-14 | `/*/*/(ProcessSpawnLimitTests*)/*` | R-2 | pass | 1 | 3 |
| CP-15 | green | CP-2 | settlement | `/*/*/(AgentTaskLandPublicationTests*)\|(AgentTaskReplyIntegrationTests*)\|(ChannelOutboundRecoveryTests*)\|(ChannelOutboundUnifiedPathTests*)\|(ChannelOutboundUnifiedTransportTests*)\|(LandConflictResolverSpawnTests*)/*` | R-2 | pass | 40 | 10 |
| CP-16 | green | CP-2 | index | `/*/*/(C2607ImpactReleaseTests*)\|(ImpactedClassesCensusTests*)\|(IncrementalSelectionSoundnessTests*)\|(RcImpactSelectionTests*)\|(RcInputOwnersMapTests*)\|(ReleaseImpactEnvelopeTests*)\|(ReleasePublishTests*)\|(SiblingToolReportBoundaryTests*)/*` | R-2 | pass | 8 | 6 |
| CP-17 | green | tests/Antiphon.Tests.Scripts | selection | `/*/*/(QualificationRestartTests*)\|(RcInputManifestTests*)\|(RcProjectSelectionTests*)\|(RebaseOntoTests*)\|(SolutionImpactTests*)/*` | R-2 | pass | 5 | 3 |

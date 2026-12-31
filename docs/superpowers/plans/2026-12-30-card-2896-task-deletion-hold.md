# CARD-2896 temporary task deletion hold

Code owner `05911771-0b88-459a-ae0c-9de437cb3b40`. Base `014bc45b9d1b771c03c6ca994b470504d3fabef6`.
Keep the existing nonpositive guard shared by preview and prune. Set the type and shipped
windows to zero until deletion protects live dependencies. A positive override still carries
the deletion risk. Warn once on hosted startup. The writer repair remains separate.

## Verification design

- V-1 checks the type, shipped server and example defaults. Inspect Compose, AppHost and client settings for overrides.
- V-2 exercises the real sweep, preview and direct prune on a 200-day-old task. An expired quota observation still goes. Enabling deletion makes that same task eligible.
- V-3 checks the CARD-2896 startup warning count for zero and a positive override.
- R-1 runs the task retention classes and the named impact readers, including the regenerated index readers.
- R-2 checks contract snapshots, the committed index, server and source invariants, policy, mechanical contract, platform guidance and layering. Inspect TRX and analyzer-enabled build provenance. Run evidence-diff and merge-tree.

CP-1 on the pre-fix commit expects five assertion failures and a quiet zero case. Repeat it
on the fix alongside CP-2 using one analyzer-enabled build. CP-3 and CP-5 cover the server
and source invariant namespaces including the matched layering and cleanup rows. These
guards scan the tracked checkout, whose size is unbounded. The retention test project has
no separate invariant namespace. CP-4 adds the remaining policy and impact classes.
Use serial rows with TUNIT_DISABLE_JSON_REPORT=true. Estimates include warm project builds.
See [R11](../../test-performance-standards.md#card-2896-task-deletion-hold) and the
[pending controls](../mutations/2026-12-30-card-2896-task-deletion-hold.md).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-1 | hold | tests/Antiphon.Server.DataRetention.Tests | hold | `/*/*/(DataRetentionPolicyTests*)\|(DataRetentionServiceTests*)/C2896_*` | V-1, V-2, V-3 | All named tests pass | 6 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | hold | CP-1 | retention | `/*/*/(C394DuplicateQueueRowRetentionTests*)\|(ChannelOutboundRetentionTests*)\|(CompletionNoteRetentionTests*)\|(DataRetentionPolicyTests*)\|(DataRetentionServiceTests*)/*` | V-1, V-2, V-3, R-1 | All named tests pass | 6 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | hold | tests/Antiphon.Tests | server-invariants | `/*/*.Invariants/*/*` | R-1, R-2 | All named tests pass | 8 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | hold | CP-3 | policy-and-callers | `/*/*/(AgentTaskReplyIntegrationTests*)\|(BlockedReplyReportRetentionTests*)\|(CallerWakeTests*)\|(HangfirePostgreSqlStorageTests*)\|(HangfireStorageSelectionTests*)\|(LiveLaneIsolationTests*)\|(SiblingToolReportBoundaryTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)/*` | R-1, R-2 | All named tests pass | 10 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | hold | tests/Antiphon.Tests.Invariants | source-invariants | `/*/*.Invariants/*/*` | R-1, R-2 | All named tests pass | 4 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | hold | tests/Antiphon.E2E | snapshots | `/*/*/ContractSnapshotTests/*` | R-2 | All named tests pass | 1 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | hold | tests/Antiphon.Server.Channels.Tests | channels | `/*/*/(ChannelInboundRecoveryTests*)/*` | R-1 | All named tests pass | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | hold | tests/Antiphon.Server.ContextCompaction.Tests | contextcompaction | `/*/*/(CheckCompactionRecoveryPersistenceTests*)/*` | R-1 | All named tests pass | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | hold | tests/Antiphon.Server.LandDelivery.Tests | landdelivery | `/*/*/(AgentTaskLandReceiptTests*)/*` | R-1 | All named tests pass | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | hold | tests/Antiphon.Server.LandPublication.Tests | landpublication | `/*/*/(AgentTaskLandPublicationTests*)\|(LandIndexCustodyTests*)/*` | R-1 | All named tests pass | 2 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-11 | hold | tests/Antiphon.Server.PostLandMutation.Tests | postlandmutation | `/*/*/(PostLandMutationDeliveryTests*)/*` | R-1 | All named tests pass | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-12 | hold | tests/Antiphon.Server.Quotas.Tests | quotas | `/*/*/(SubscriptionUsageMonitorTests*)/*` | R-1 | All named tests pass | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-13 | hold | tests/Antiphon.Server.Sessions.Tests | sessions | `/*/*/(SessionRuntimeActionDeferralTests*)\|(SessionRuntimeActionRecoveryTests*)\|(SessionRuntimeActionTests*)\|(SessionStateWarmupTests*)/*` | R-1 | All named tests pass | 4 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-14 | hold | tests/Antiphon.Server.Settings.Tests | settings | `/*/*/(AgentRegistrySettingsTests*)/*` | R-1 | All named tests pass | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-15 | hold | tests/Antiphon.Server.StandingSessions.Tests | standingsessions | `/*/*/(StandingResumeReceiptReadinessTests*)/*` | R-1 | All named tests pass | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-16 | hold | tests/Antiphon.Server.TaskCommits.Tests | taskcommits | `/*/*/(LandConflictResolverSpawnTests*)\|(LandGeneratedArtifactTests*)/*` | R-1 | All named tests pass | 2 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-17 | hold | tests/Antiphon.Server.WorktreeCleanup.Tests | worktreecleanup | `/*/*/(WorktreeResidueCandidateRowTests*)/*` | R-1 | All named tests pass | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-18 | hold | tests/Antiphon.Tests.Release | release | `/*/*/(C2607ImpactReleaseTests*)\|(IncrementalSelectionSoundnessInvariantTests*)\|(IncrementalSelectionSoundnessTests*)\|(QualificationRestartTests*)\|(RcImpactSelectionTests*)\|(RcInputManifestTests*)\|(RcInputOwnersMapTests*)\|(RcProjectSelectionTests*)\|(ReleaseImageProofTests*)\|(ReleaseImpactEnvelopeTests*)\|(ReleaseImpactRuntimeTests*)\|(ReleasePublishTests*)/*` | R-1 | All named tests pass | 12 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-19 | hold | tests/Antiphon.Tests.Scripts | scripts | `/*/*/(DerivedImpactIndexTests*)\|(ImpactedClassesCensusTests*)\|(ImpactedClassesSelectorTests*)\|(RebaseOntoTests*)\|(SolutionImpactTests*)/*` | R-1 | All named tests pass | 5 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |

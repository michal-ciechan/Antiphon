# CARD-0635 reviewed recovery from a detached checkout

Use the existing explicit reviewed recovery admission after the exact pushed commit and Review have been established. A detached owner checkout may supply that commit if its live registration, HEAD and direct branch tip agree, the branch is free, no sequencer is active and status proves clean. Leave HEAD and files alone. Ordinary schema-3 publication uses refs. Cleanup, identity-only reset checks and unrelated callers keep their existing branch requirement. Outside writes to an owned workspace are unsupported and could invalidate the observation.

A Failed or Blocked Code owner can already use reviewed recovery. Clarify how to reuse valid evidence in the existing refusal. Preserve the status, exact source binding and all approval rules.

## Performance budget

Use the shared Git tree template and migrated schema template, a private copy per case and the existing Git limiter. One feature commit, one local push, libgit2 checkout and direct fixture state suffice. Estimate 5–15 Git calls for refusals and up to 50 for publication, including setup. Allow 15–45 and 150 Windows processes respectively at 0.6 seconds per start. Expect under 10 seconds each warm on Linux. No sleeps or new deadlines. The message check reuses the request test.

Provisional CARD-0635 estimates pending the red and green samples, with no measured p95 or timeout change. Allow six minutes for a cold main build based on CARD-1963, 30 seconds per host for startup and teardown and about 20 minutes for Final excluding slot waits. Record build, slot, row and TRX times under `.antiphon/checkpoints/`. Shared builds use the default output. Regenerate the impact index with its leased driver and reconcile the selection with the final range.

The first Final took 27m42s including 4m18s of admission-only waits. CP-3 and CP-4 each spent about 10m20s executing in parallel. The validator refused CP-3 because the locked HEAD argument was missing from the Windows-only roster. Register exactly one existing skip. Requalify the same rows on that commit, then run the additional affected roster consumers separately (about six minutes, with warm builds). Keep the original timeouts and retain the first result.

## Verification design

- V-1 uses the real service, linked worktree, local bare remote and Failed owner to prove publication of the reviewed SHA without changing the detached checkout. Guarded cleanup must preserve it.
- V-2 checks that Failed and Blocked Code refusals name reusable Review evidence and the recovery command. Other statuses and roles retain their existing rules.
- R-1 checks a different HEAD, both local tips behind, branch elsewhere, symbolic branch, dirty tree, rebase and a second holder. Check the refusal and preservation of the checkout and refs. Keep the negative Review cases in the request class.
- R-2 covers publication, recovery, Git and repair refusal callers. R-3 covers the selected impact rows, index, policy, mechanical, platform and layering guards. The parallel Antiphon.Tests invariant row covers the open set of repository discovery, classification and source contracts across all its Invariants classes. Budget six minutes. No full assembly or Unit lane.
- R-4 validates the receipt against the committed roster. Inspect the six portable C688 arguments and the single Windows sharing-denial skip. CP-2 covers the expected platform skip invariant and C1210 roster closure. CP-11 through CP-14 cover the additional impact selections, with Pty separate from Antiphon.Tests.
- Run CP-1 first on the test commit and again with all rows on the fix. The brief supplied zero PC IDs. [Unbound candidates](../mutations/2026-12-27-card-0635-candidate.md) await SourceLanding Mutation.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | tests/Antiphon.Tests | reviewed | `/*/*/(AgentTaskLandAdoptionTests*)\|(AgentTaskLandRequestTests*)/*` | V-1, V-2, R-1 | all listed, 0 failed after fix | 39 | 8 |
| CP-2 | S1 | CP-1 | invariants | `/*/*.Invariants/*/*` | R-3 | all listed, 0 failed | 300 | 6 |
| CP-3 | S1 | CP-1 | landing | `/*/*/(AgentTaskLandPublicationTests*)\|(AgentTaskLandRecoveryTests*)\|(RepairSourceLandRefusalTests*)/*` | R-2 | all listed, 0 failed | 39 | 4 |
| CP-4 | S1 | CP-1 | affected | `/*/*/(AdvisoryChangePolicyTests*)\|(AgentTaskLandBoundaryControlledTests*)\|(AgentTaskWorktreeBaseCreateTests*)\|(AgentTaskWorktreeBaseResolverTests*)\|(AgentTaskWorktreeBaseSyncDebtTests*)\|(C0824RefOnlyBoundaryTests*)\|(C0824RefOnlyIdentityTests*)\|(C0824RefOnlyLandingTests*)\|(CardReviewServiceIntegrationTests*)\|(DefaultRunnerPinTests*)\|(DelegationWorktreeTests*)\|(DispatchBaseNotificationTests*)\|(DispatchSiblingInspectionTests*)\|(GatedCommitServiceTests*)\|(RemoteWorkspacePreparationUnitTests*)\|(RemoteWorktreeMirrorTests*)\|(RepositoryChildJournalInspectorTests*)\|(RepositoryChildRecoveryTests*)\|(RepositoryFenceObserverTests*)\|(RepositoryMutationLeaseOwnerTests*)\|(RepositoryMutationLeaseTests*)\|(ReviewEvidenceSettlementTests*)\|(RunnerAlarmCoordinatorTests*)\|(RunnerAlarmHostedServiceTests*)\|(RunnerAlarmWiringTests*)\|(ServerGitProcessTests*)\|(StartRefAvailabilityTests*)\|(TaskProgressGitTests*)\|(VerificationRoundDeliveryTests*)\|(VerificationRoundDispatchTests*)\|(WorktreeBaseSelectionTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-3 | all listed, 0 failed | 35 | 6 |
| CP-5 | S1 | tests/Antiphon.Server.Git.Tests | git | `/*/*/(GitIndexLockTests*)\|(LandingGitProcessSavingTests*)\|(LandingSourceOptionalLockTests*)\|(ServerGitAssemblyTests*)/*` | R-3 | all listed, 0 failed | 4 | 2 |
| CP-6 | S1 | tests/Antiphon.Server.LandProtocol.Tests | protocol | `/*/*/(AgentTaskLandSourceResolverUnitTests*)/*` | R-3 | all listed, 0 failed | 1 | 2 |
| CP-7 | S1 | tests/Antiphon.Server.CardFiles.Tests | cards | `/*/*/(CardFileBoardLookupTests*)/*` | R-3 | all listed, 0 failed | 1 | 2 |
| CP-8 | S1 | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)/*` | R-3 | all listed, 0 failed | 1 | 2 |
| CP-9 | S1 | CP-1 | landing-git | `/*/*/(LandingGitTests*)\|(LandingGitBatchingTests*)\|(LandingGitProfileTests*)\|(ControlledLandingGitTests*)/*` | R-2 | all listed, 0 failed | 68 | 2 |
| CP-10 | S1 | CP-1 | approvals | `/*/*/(InterimVerificationLandGitTests*)\|(InterimVerificationLandGuardTests*)\|(LandApprovalUnitTests*)\|(LandingSourceFreshnessTests*)/*` | R-3 | all listed, 0 failed | 4 | 2 |
| CP-11 | S2 | tests/Antiphon.Tests | roster | `/*/*/(C2070HostIndependentPathMatchTests*)\|(ProcessSpawnLimitTests*)\|(RcBridgeProbePlatformTests*)\|(RunCheckpointSourceScriptTests*)\|(SessionRunnerRuntimeTests*)\|(TestSelectionExecutionTests*)\|(VolumeRetirementContentTests*)\|(VolumeRetirementWrapperTests*)\|(WindowsUnitPlatformAdmissionTests*)\|(ZombieCensusPlatformTests*)/*` | R-4 | all listed, 0 failed | 10 | 5 |
| CP-12 | S2 | tests/Antiphon.Server.CardFiles.Tests | privacy | `/*/*/(CardFilePrivacyGitTests*)\|(CardFilePrivacyPathTests*)/*` | R-4 | all listed, 0 failed | 2 | 2 |
| CP-13 | S2 | tests/Antiphon.SessionRunner.Tests | runner-limit | `/*/*/ProcessSpawnLimitTests/*` | R-4 | all listed, 0 failed | 1 | 2 |
| CP-14 | S2 | tests/Antiphon.Agents.Pty.Tests | pty-limit | `/*/*/ProcessSpawnLimitTests/*` | R-4 | all listed, 0 failed | 1 | 2 |

# CARD-2858 owned child completion

Base `78cface3b582e1ac51b5928e41a4357b2c01faa2`. The repository mutation lease must be available again once the exact child and its owned output holders are joined. Keep the durable fence when the join cannot be proven. Outside writes to owned paths are unsupported.

## Owned child audit

- `AgentTaskLandService.RunProcessAsync` serves both the ordinary landing verifier and the index-regeneration observer. Give both observers the process handle and let the journal record a completed root when the host has already reaped its start identity. Index payload admission still requires a recorded start identity.
- `WorktreeManager.RunGitAsync` already uses the journal's fast-exit path. CARD-1852 moved stream waits into its Linux cleanup path. Windows previously cancelled the reads and acknowledged the root's exit without joining the surviving pipe holder. Use the same join as `LandingGit` and defer worktree rollback when that join is unconfirmed.
- `LandingGit.ExecuteProcessAsync` and `RunGitInputBytesAsync` already handle fast exit and preserve custody across a pending drain. The shared cancellation path uses actual EOF or the existing proof that no owned holder survives. The ref-only provisioner, remote workspace and source resolver use these Git entry points.
- `CardFileRepository.RunGitInputAsync` waits for output inside its guarded block and does not sample start time before ownership. Its process gate handles an unjournaled child. Worktree discovery, diagnostic and maintenance launchers do not supply repository-child journal custody.

## Verification

- V-1 lets a real verifier child exit before the observer reads its start time. Preserve both the passing result and the nonzero build verdict, then acquire the next mutation lease.
- V-2 and V-3 let the Git root exit while its hook still holds redirected output, then cancel the caller or expire the Git budget. Assert the original cancellation or timeout verdict and the journal outcome.
- V-4 verifies that a live or unconfirmed holder preserves the journal.
- R-1 runs the named landing, worktree, Git and journal callers. R-2 runs affected-file and repository guard selections. R-3 verifies the analyzer-on build, source evidence and merge-tree.
- The [candidate positive controls](../mutations/2026-12-30-card-2858-owned-child-join-candidates.md) remain pending for SourceLanding Mutation.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Server.LandProtocol.Tests | verifier-red | `/*/*/AgentTaskLandVerifierTests/Already_exited_build_child_keeps_its_result_and_releases_the_fence*` | V-1 | Both cases fail with owned_child_exit_unconfirmed at the pre-fix verifier. | 2 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red | tests/Antiphon.Server.Git.Tests | worktree-base | `/*/*/WorktreeManagerFilterChildTests/Finished_git_root_joins_its_pipe_holder_on_cancel_or_timeout*` | V-2 V-3 | Linux already joins the marked holder. Windows must keep the fence if the holder survives. | 2 | 8 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | final | tests/Antiphon.Server.LandProtocol.Tests | verifier | `/*/*/(AgentTaskLandVerifierTests*)\|(AgentTaskLandSourceFreshnessRealGitTests*)\|(AgentTaskLandApprovalRequestTests*)\|(AgentTaskLandRequestTests*)\|(LandBuildTargetTests*)\|(LandVerificationBuildSlotTests*)\|(LandVerificationFailureTests*)\|(LandVerificationLeaseWindowTests*)\|(LandVerificationWindowTests*)\|(LandVerifyFolderReleaseTests*)\|(LandWarmArtifactsTests*)/*` | V-1 R-1 | each named class, including both fast exits | 11 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | final | tests/Antiphon.Server.Git.Tests | worktree-git | `/*/*/(WorktreeManagerFilterChildTests*)\|(WorktreeManagerGitIntegrationTests*)\|(WorktreeManagerSafetyTests*)\|(WorktreeManagerStartRefLocalOnlyTests*)\|(WorktreeManagerTests*)\|(LandingGitTests*)\|(LandingGitProfileTests*)\|(LandingGitProcessSavingTests*)\|(LandingSourceOptionalLockTests*)\|(LinuxOwnedGitProcessTests*)\|(LandWorkspaceTests*)\|(OwnedProcessTreeTests*)\|(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | V-2 through V-4 R-1 R-2 | each named class, including both pipe-holder cases and the unconfirmed variant | 14 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | final | tests/Antiphon.Server.WorktreeCleanup.Tests | journal-recovery | `/*/*/(RepositoryChildAdmissionTests*)\|(RepositoryChildJournalInspectorTests*)\|(RepositoryChildRecoveryTests*)\|(RepositoryMutationLeaseTests*)\|(RepositoryMutationLeaseOwnerTests*)\|(UnclaimedWorktreeCreationTests*)\|(WorktreeRemovalAuthorityTests*)\|(WorktreeResidueSweepTests*)/*` | R-1 R-2 | each named class, including the existing fast journal and Git witnesses | 8 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | final | tests/Antiphon.Server.LandPublication.Tests | index-custody | `/*/*/(LandIndexCustodyTests*)\|(AgentTaskLandStageOutcomeTests*)/*` | R-1 | both classes, including the index deadline, payload gate and restart recovery | 2 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | final | tests/Antiphon.Server.TaskCommits.Tests | worktree-callers | `/*/*/(DelegationWorktreeTests*)\|(LandGeneratedArtifactTests*)\|(LandMergeWriterTests*)/*` | R-1 | each named class | 3 | 8 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | final | tests/Antiphon.Server.LandCleanup.Tests | landing-cleanup | `/*/*/(AgentTaskLandRemoteSourceRetentionDTests*)\|(AgentTaskLandHalfResetTests*)/*` | R-1 | both classes | 2 | 8 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | final | tests/Antiphon.Tests.Invariants | repository-invariants | `/*/*.Invariants/*/*` | R-2 | file and metadata invariants, including fixture cleanup | 2 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | final | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ServerGitProcessTests*)\|(GitWorkspaceRepositoryProbeTests*)/*` | R-2 | each named policy, layering and Git guard | 10 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-11 | final | tests/Antiphon.SessionRunner.Tests | temp-registry | `/*/*/C1677TempFamilyRegistryTests/*` | R-2 | temp-family impact row | 1 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-12 | final | tests/Antiphon.Server.DispatchBase.Tests | worktree-admission | `/*/*/(AgentTaskDispatchBaseGuardTests*)\|(DispatchPreparationTests*)/*` | R-1 | direct worktree creation callers | 2 | 8 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-13 | final | tests/Antiphon.GitInProcess.Tests | git-paths | `/*/*/InProcessGitCommandsTests/*` | R-1 | real Git and in-process paths for worktree operations | 1 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-14 | final | tests/Antiphon.Server.PostLandMutation.Tests | post-land | `/*/*/PostLandMutationWorktreeTests/*` | R-1 | worktree creation and disposal callers | 1 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-15 | final | CP-3 | batch-git | `/*/*/LandingGitBatchingTests/*` | R-1 | update-ref stdin caller | 1 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-16 | windows | CP-4 | native-worktree | `/*/*/(RepositoryLeaseWindowsBoundaryTests*)\|(WorktreeManagerFilterChildTests*)/*` | V-2 V-3 V-4 R-2 | both native classes; count the two pipe-holder cases in fresh TRX | 2 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-17 | windows | CP-3 | native-verifier | `/*/*/(LandVerificationWindowNativeTests*)\|(AgentTaskLandVerifierTests*)/*` | V-1 V-4 | native handle and live pipe-holder witnesses | 2 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-18 | windows | CP-6 | native-index | `/*/*/LandIndexCustodyTests/*` | R-1 | native index launcher, custody and cleanup | 1 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |

The Linux Final run uses CP-3 through CP-15. The native Windows filters stay pending for the caller. Run the final analyzer build once under the host build slot, using native output for the two changed test projects and their references. Run `scripts/antiphon evidence-diff --base 78cface3b582e1ac51b5928e41a4357b2c01faa2` and report merge-tree against the fetched master. See the [R11 costs](../../test-performance-standards.md#card-2858-owned-child-join).

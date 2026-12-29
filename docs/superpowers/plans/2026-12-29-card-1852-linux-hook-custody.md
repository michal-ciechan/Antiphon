# CARD-1852 Linux Git hook cancellation

The Linux repair follows CARD-2023 at 8d0ff3fa8a8e3db85cc5ce5539b6b6b080a8ff00. The Code brief narrows the earlier CARD-1850 containment design to cancellation of Git commands. Keep the existing launch, inherited child lock and normal exit contract. The operation owns its journal and paths. Outside writes can invalidate the proof and are unsupported.

## Verification

- V-1 cancels a real commit after the intermediate hook process exits. Check a closed writer, a pipe holder and a SIGTERM-ignoring orphan before rescue. Check an unreadable survivor keeps a locked record through preview and execute and that the last child exit releases the lock.
- V-2 cancels a card commit and worktree add in real hooks. Both use the same ownership decision.
- V-3 withholds signals from a different user, reused PID, changed marker, unrelated process and shared helpers. A marked private control must die in the same sweep.
- V-4 keeps C1076 timeout, batch cancellation, outside holder, stranger, normal exit and job boundaries distinct.
- R-1 covers the Git start sites, card-file cleanup and repository lease. R-2 covers the policy, classification, mechanical, layering, platform and matched impact rows. R-3 checks the generated index, OS declarations, evidence history and merge preview.
- Review c39262df adds CP-10 on two CPUs. The transport buffers a real push and releases it after cancellation. The remote ref must stay absent until an independent replay creates it. Check a cleared environment, a queued gate entrant, a partial scan, 150 simultaneous Git roots and both hook-launched and unrelated agents. The caller supplement uses the class owners at the task SHA across test projects.
- Windows owes the native Git job and lease cancellation cases and the Windows-only lease boundary. Linux skips cannot supply native credit.

## Performance budget

The real hook cases need one isolated repository and one short-lived hook tree each. Readiness is the publication of the exec'd orphan PID. Keep the existing Git and strict process lanes. Use one build per project per source group. The red group selects CP-1 and CP-2. Final uses the whole changed classes in CP-3, which include both red selections, plus the regression rows with analyzers enabled. Check per-case durations in the run's TRX and queue, build and execution times in report.json. The provisional 10 s readiness and 30 s test bounds include setup, cancellation and independent rescue. Revisit with the next rc sample under CARD-1404. The existing timeout witness took 13.38 s on Linux in the December 28 census.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Server.Git.Tests | hooks | `/*/*/LinuxOwnedGitProcessTests/(Cancelled_git_joins_the_double_forked_hook*)\|(Shared_helpers_survive_cancellation*)\|(A_readable_exact_marker_cannot_authorize_a_foreign_user*)` | V-1 V-2 V-3 | 10 cases, red before fix | 10 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red | CP-1 | release | `/*/*/LandingGitTests/(C1076_BudgetKillsTheDetachedPipeHolderAndClearsTheJournal*)\|(C1076_UpdateRefsCancellationJoinsTheDetachedStdoutHolder*)\|(C1076_CancellationJoinsTheOwnedPipeHolderOutsideTheTree*)` | V-4 | 3 cases, red before fix | 3 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | final | tests/Antiphon.Server.Git.Tests | custody | `/*/*/(LinuxOwnedGitProcessTests*)\|(LandingGitTests*)\|(WorktreeManagerFilterChildTests*)\|(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | V-1 through V-4, R-1 including the red CP-1 and CP-2 methods | all five classes | 20 | 7 | false | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | final | tests/Antiphon.Tests.Invariants | admission | `/*/*/(CardFileRepositoryTryKillTests*)\|(RcCoverageAdmissionTests*)\|(RepositoryMutationLeaseInvariantTests*)\|(TestFixtureCleanupGuardTests*)\|(TestProjectSolutionMembershipTests*)/*` | R-1 R-2 | all five classes | 5 | 5 | false | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | final | tests/Antiphon.Tests.Scripts | nightly | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(DerivedImpactIndexTests*)/*` | R-2 R-3 | all three classes | 3 | 7 | false | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | final | tests/Antiphon.Server.CardFiles.Tests | cards | `/*/*/CardFileGitFailureAcceptanceTests/*` | R-1 hook and retry | all cases | 4 | 4 | false | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | final | tests/Antiphon.Server.WorktreeCleanup.Tests | lease | `/*/*/RepositoryMutationLeaseTests/*` | R-1 cancellation and lease exclusion | all cases | 1 | 6 | false | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | final | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ServerGitProcessTests*)/*` | R-1 R-2 | all ten classes | 10 | 10 | false | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | final | CP-5 | linux-census | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | R-2 Linux exclusions | both methods and matching roster case | 3 | 3 | false | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | repair-red | tests/Antiphon.Server.Git.Tests | repair | `/*/*/LinuxOwnedGitProcessTests/(Cancelled_push_cannot_send_its_buffered_pack*)\|(Cancellation_distinguishes_foreground_children_from_agents*)\|(Card_gate_waits_for_the_cancelled_root*)\|(Interrupted_census_signals_members_already_found*)\|(Concurrent_cancellation_stops_all_git_roots*)` | Review c39262df D-1 through D-3 | 7 cases, red before repair, rerun by CP-3 | 7 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |

The execution groups are independently bounded. CP-1 and CP-2 use the pre-fix filters above. CP-3 reruns every failed case and adds cancellation during the post-exit drain, two Git subcommand forms, a direct unmarked child and a PID replacement during the last marker read. Cross-check each method and argument against TRX. Run the [unbound positive controls](../mutations/2026-12-29-card-1852-linux-hook-custody-candidates.md) only in caller-commissioned SourceLanding Mutation.

OwnedChildMarker owns cancellation for both LandingGit entry points, WorktreeManager and CardFileRepository. Without it each caller would have to stop the original tree and then find private orphans. The first Linux operation uses the original Process handle to kill the live tree, including foreground transports and unmarked children. The bounded sweep signals verified orphans during enumeration. Only this second step exempts shared helpers. A detached SSH master leads its own session. The kernel name identifies ssh-agent before the protected environment read. The card-file gate covers root exit and the journalled callers retain uncertain records for inherited-lock recovery.

The orphan sweep trusts a cooperative environment and retains the narrow Linux check-to-signal race. A process that has already detached and discarded its marker cannot be located by this rule. A cancellation cannot recall data the remote already accepted. Successful commands retain their normal EOF contract. The Windows job remains separate. CARD-2023's verifier and index launch SDK processes outside these Git paths and keep their private SDK and journal protocol.

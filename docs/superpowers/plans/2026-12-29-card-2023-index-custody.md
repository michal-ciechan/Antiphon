# CARD-2023 landing index regeneration

The Code brief and FT-5 review A-4 define the scope at `a358ccede01b5d4208f592b50d8f8984900935c8`. Both regeneration paths meet in AgentTaskLandingProtocol. Reuse the verifier's process and journal boundary. A payload must wait for durable identity. Recovery under landing.lock must distinguish a live generation from a reused PID. Keep the existing probe, slot and build deadlines, the no-SDK decision and the one-run driver. A writer replacing the landing's own paths during use is unsupported.

## Verification

- V-1 kills only the crash worker during the driver. Require the committed operation, journal, driver and child before startup recovery, then no owned tree, temp or admission fence.
- V-2 cancels a live build. V-3 advances the 180 second deadline on the same fixture. Each must join both processes, remove the journal and release the slot. Caller cancellation propagates and the deadline returns timeout.
- V-4 observes the journal at payload entry and the shared private Linux TMPDIR through probe, build and driver. The folder disappears on completion. Windows retains the inherited environment.
- V-5 confronts startup recovery with a live unrelated process and a stale start identity.
- V-6 observes the private SDK settings in all three index commands and in a real verifier process through the same launcher. The payload reports the actual environment inherited by the child.
- R-1 preserves the real and scripted artifact outcomes and the affected verifier callers. R-2 covers the named guards, all invariants in `Antiphon.Tests.Invariants`, the non-code manifest and the changed-file impact globs. R-3 inventories persistent SDK processes, checks OS witnesses, evidence-diff and merge-tree. R-4 runs the lease contract on Linux with the detached fixture child past exec at disposal.
- Pending SourceLanding controls are PC-1, bypass the startup tree stop in Restart_joins_the_interrupted_driver_tree, PC-2a/b, leave descendants on cancel or timeout in Stop_joins_the_recorded_build_tree, PC-3, omit the lease in Probe_build_and_driver_share_a_private_lease, PC-4, trust PID alone in Restart_spares_a_reused_pid. Only use a fixture-owned process for PC-4.
- The [unbound controls](../mutations/2026-12-29-card-2023-index-custody-candidates.md) include PC-5a–d for the SDK settings and PC-6 for the ordinary verifier launcher.

One crash case needs the real landing world, the shared PostgreSQL template and an isolated schema. The other five cases need only private Git fixtures. The test payload replaces SDK work at the process boundary. File events signal readiness and the product deadline advances in process. ProcessSpawnLimit serializes the owned trees. Allow one native build per project per source group and inspect durations and expanded cases in fresh TRX. Run CP-1 on red and again with all rows and analyzers on for Final. Windows owes CP-1 and `/*/*/LandVerificationWindowNativeTests/*` in `tests/Antiphon.Server.LandProtocol.Tests` on the exact candidate. CP-9 is Linux-only.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.LandPublication.Tests | custody | `/*/*/LandIndexCustodyTests/*` | V-1 through V-6 | 6 executed, 0 failed | 6 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | all | tests/Antiphon.Server.TaskCommits.Tests | artifacts | `/*/*/LandGeneratedArtifactTests/*` | R-1 | all cases, 0 failed | 1 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | all | tests/Antiphon.Tests | policy | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | all listed, 0 failed | 9 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | all | tests/Antiphon.Tests.Invariants | fixtures | `/*/*.Invariants/*/*` | R-2 repository invariants including index and fixture cleanup | all admitted, 0 failed | 2 | 9 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | all | CP-3 | git-process | `/*/*/ServerGitProcessTests/*` | R-2 | all cases, 0 failed | 1 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | all | tests/Antiphon.Server.Git.Tests | git-assembly | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-2 | both classes, 0 failed | 2 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | all | tests/Antiphon.ServerStack.Tests | build-inputs | `/*/*/ServerDockerInputsTests/*` | R-2 | all cases, 0 failed | 1 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | all | tests/Antiphon.Server.LandProtocol.Tests | verifier | `/*/*/(AgentTaskLandVerifierTests*)\|(AgentTaskLandSourceFreshnessRealGitTests*)\|(LandVerificationBuildSlotTests*)\|(LandVerificationLeaseWindowTests*)\|(LandVerificationWindowTests*)\|(LandVerifyFolderReleaseTests*)\|(LandWarmArtifactsTests*)\|(LandNonCodeSkipTests*)/*` | R-1 verifier and non-code callers | all named, 0 failed | 8 | 18 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | all | tests/Antiphon.Tests.Checkpoints.Contracts | lease-fixture | `/*/*/C1981LeaseTempDriverTests/*` | R-4 detached Linux fixture and lease contract | all cases, 0 failed | 7 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | all | tests/Antiphon.Server.WorktreeCleanup.Tests | recovery | `/*/*/(RepositoryChildRecoveryTests*)\|(RepositoryChildJournalInspectorTests*)\|(RepositoryMutationLeaseTests*)/*` | R-1 recorded process and lease recovery callers | all named, 0 failed | 3 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-11 | all | CP-1 | publication | `/*/*/AgentTaskLandStageOutcomeTests/*` | R-1 real verifier stage outcome | all cases, 0 failed | 1 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-12 | all | CP-2 | merge-worker | `/*/*/DelegationWorktreeTests/*` | R-1 worktree verification caller | all cases, 0 failed | 1 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-13 | all | CP-3 | main-callers | `/*/*/(AgentTaskWorktreeContinuityTests*)\|(SourceRevisionStampContractTests*)\|(LandNonCodeSkipInvariantTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(ProcessSpawnLimitTests*)/*` | R-1 real verification callers and R-2 guards | all named, 0 failed | 5 | 15 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-14 | all | tests/Antiphon.Server.LandCleanup.Tests | retention | `/*/*/AgentTaskLandRemoteSourceRetentionDTests/*` | R-1 real verifier failure at land | all cases, 0 failed | 1 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-15 | all | tests/Antiphon.E2E | verifier-wiring | `/*/*/LandDeliveryFixtureProbeTests/*` | R-1 verifier through host factory | all cases, 0 failed | 1 | 8 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-16 | all | tests/Antiphon.SessionRunner.Tests | temp-registry | `/*/*/(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | R-2 verifier temp-family and impacted spawn-limit roster | both classes, 0 failed | 2 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-17 | all | tests/Antiphon.Tests.AssemblyCensus | census | `/*/*/CheckpointLaneCensusTests/*` | R-2 impacted spawn-limit roster | all cases, 0 failed | 1 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-18 | all | tests/Antiphon.Tests.Scripts | index | `/*/*/DerivedImpactIndexTests/*` | R-2 generated index contract | all cases, 0 failed | 1 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-19 | all | CP-7 | compiler-policy | `/*/*/LinuxSharedCompilerPolicyTests/*` | R-3 caller opt-out contract | all cases, 0 failed | 1 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-20 | all | tests/Antiphon.Agents.Pty.Tests | pty-spawn | `/*/*/ProcessSpawnLimitTests/*` | R-2 impacted spawn-limit roster | all cases, 0 failed | 1 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |

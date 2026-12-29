# CARD-2023 landing index regeneration

The Code brief and FT-5 review A-4 define the scope at `a358ccede01b5d4208f592b50d8f8984900935c8`. Both regeneration paths meet in AgentTaskLandingProtocol. Reuse the verifier's process and journal boundary. A payload must wait for durable identity. Recovery under landing.lock must distinguish a live generation from a reused PID. Keep the existing probe, slot and build deadlines, the no-SDK decision and the one-run driver. A writer replacing the landing's own paths during use is unsupported.

## Verification

- V-1 kills only the crash worker during the driver. Require the committed operation, journal, driver and child before startup recovery, then no owned tree, temp or admission fence.
- V-2 cancels a live build. V-3 advances the 180 second deadline on the same fixture. Each must join both processes, remove the journal and release the slot. Caller cancellation propagates and the deadline returns timeout.
- V-4 observes the journal at payload entry and the shared private Linux TMPDIR through probe, build and driver. The folder disappears on completion. Windows retains the inherited environment.
- V-5 confronts startup recovery with a live unrelated process and a stale start identity.
- R-1 preserves the real and scripted artifact outcomes. R-2 covers the named guards and changed-file impact globs. R-3 inventories other process starts, checks OS witnesses, evidence-diff and merge-tree.
- Pending SourceLanding controls are PC-1, bypass the startup tree stop in Restart_joins_the_interrupted_driver_tree, PC-2a/b, leave descendants on cancel or timeout in Stop_joins_the_recorded_build_tree, PC-3, omit the lease in Probe_build_and_driver_share_a_private_lease, PC-4, trust PID alone in Restart_spares_a_reused_pid. Only use a fixture-owned process for PC-4.

One crash case needs the real landing world, the shared PostgreSQL template and an isolated schema. The other four cases need only private Git fixtures. The test payload replaces SDK work at the process boundary. File events signal readiness and the product deadline advances in process. ProcessSpawnLimit serializes the owned trees. Allow one native build per project per source group and inspect durations and expanded cases in fresh TRX. Run CP-1 on red and again with all rows and analyzers on for Final. Windows owes CP-1 on the exact candidate.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.LandPublication.Tests | custody | `/*/*/LandIndexCustodyTests/*` | V-1 through V-5 | 5 executed, 0 failed | 5 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | all | tests/Antiphon.Server.TaskCommits.Tests | artifacts | `/*/*/LandGeneratedArtifactTests/*` | R-1 | all cases, 0 failed | 1 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | all | tests/Antiphon.Tests | policy | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | all listed, 0 failed | 9 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | all | tests/Antiphon.Tests.Invariants | fixtures | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | 1 executed, 0 failed | 1 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | all | CP-3 | git-process | `/*/*/ServerGitProcessTests/*` | R-2 | all cases, 0 failed | 1 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | all | tests/Antiphon.Server.Git.Tests | git-assembly | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-2 | both classes, 0 failed | 2 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | all | tests/Antiphon.ServerStack.Tests | build-inputs | `/*/*/ServerDockerInputsTests/*` | R-2 | all cases, 0 failed | 1 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |

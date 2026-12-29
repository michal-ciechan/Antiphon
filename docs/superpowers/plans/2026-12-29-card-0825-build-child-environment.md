# CARD-0825 Build and test child environment

The Code brief supplies the plan and test design. At the checkpoint driver and build-slot child launch boundaries, remove inherited production settings before applying explicit child overrides. The PowerShell launcher delegates to the same checkpoint row verb. Preserve the launcher process's slot and checkpoint state and the child toolchain environment. Restart none.

## Verification design

- V-1. At the checkpoint driver, observe the actual build and test start environments from a polluted parent. The build sees no production settings. The test start keeps an explicit loopback URL and both starts keep PATH. The parent remains polluted until the fixture restores it.
- V-2. Through build-slot's real child launcher, run the staged echo executable with a polluted parent and a scripted lease. Observe absent production keys, an explicit replacement and the lease marker in the child, plus lease release.
- V-3. Run the PowerShell front door and direct row verb with a harmless dotnet shim. Observe the environment inside the shim and require it to exit before any real build. Verify unchanged argument forwarding through CheckpointLauncherTests. Use the committed slice SHA for both manual probes.
- V-4. Preserve the configured report-server origin and operator token-file path for the built-in rc qualification controller. Inspect the real build-slot launch environment built from the production controller request.
- R-1. Run ProcessDriverTests, BuildSlotScriptTests and CheckpointLauncherTests, plus all explicit impact kinds matching the full diff. CP-7 through CP-10 replay the original Final builds using the row verb and `--no-build`. CP-11 through CP-14 build the remaining projects.
- R-2. Run the nine Final guard classes in CP-6. Check the live runner's environment names and audit the CLI dependencies on scrubbed names. Run evidence-diff against the full task base and merge-tree against fetched master.

## Performance budget

V-1 uses two scripted handles and no children. V-2 starts one staged console child through the existing assembly-local process limiter and uses a fake broker. Neither starts a real service or compiles a fixture. The V-3 front doors need two tool chains, one with an additional PowerShell launcher, and one PowerShell shim child each. Reuse the cached CLI and checkpoint tool. Budget around 0.6 seconds per process start on Windows, plus tool work. The red slice selects two methods and the Final slice builds each selected project once with analyzers on. No full assembly is in scope.

V-4 inspects the production start environment in process. CP-12 selects just the checkpoint lane census. Its build can compile the 21 test projects declared by the census assembly. Budget 15 minutes for that build and selected class, plus slot wait.

## Positive controls

PC-1 removes the checkpoint scrub call and runs the exact V-1 method. PC-2 removes the build-slot scrub call and runs the exact V-2 method. PC-3 removes the qualification controller's explicit report settings and runs the exact V-4 method. All await method-scoped SourceLanding Mutation. See the [unbound candidates](../mutations/2026-12-29-card-0825-candidates.md).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Red | tests/Antiphon.Tests.Checkpoints | driver-red | `/*/*/ProcessDriverTests/C0825_checkpoint_children_strip_inherited_runner_configuration` | V-1 | Fails on inherited key presence | 1 | 3 |
| CP-2 | Red | tests/Antiphon.Tests.Scripts | slot-red | `/*/*/BuildSlotScriptTests/C0825_wrapped_child_strips_inherited_runner_configuration` | V-2 | Fails on inherited key presence | 1 | 4 |
| CP-3 | Final | tests/Antiphon.Tests.Checkpoints | driver | `/*/*/ProcessDriverTests/*` | V-1, R-1 | ProcessDriverTests | 4 | 3 |
| CP-4 | Final | tests/Antiphon.Tests.Scripts | script | `/*/*/(BuildSlotScriptTests*)\|(CheckpointLauncherTests*)/*` | V-2, V-3, R-1 | Both classes | 2 | 4 |
| CP-5 | Final | tests/Antiphon.Tests.Checkpoints.Contracts | contracts | `/*/*/(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointTrackedBaselineBuildContractTests*)/*` | R-1 | All six classes | 6 | 8 |
| CP-6 | Final | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | All nine classes | 9 | 6 |
| CP-7 | Final | CP-3 | receipt-impact | `/*/*/CheckpointReceiptSafetyTests/*` | R-1 | CheckpointReceiptSafetyTests | 1 | 2 |
| CP-8 | Final | CP-5 | process-impact | `/*/*/(C1981LeaseTempDriverTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointLargeStampTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(DetachedLauncherTests*)\|(HeldPipeProcessContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(TempRootSweepAnchoredDeleteTests*)/*` | R-1 | All 19 classes | 19 | 8 |
| CP-9 | Final | CP-4 | nightly-impact | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-1 | Both classes | 2 | 3 |
| CP-10 | Final | CP-6 | guard-impact | `/*/*/(HostCleanupCheckpointReceiptTests*)\|(ProcessSpawnLimitTests*)/*` | R-1 | Both classes | 2 | 3 |
| CP-11 | Qualification | tests/Antiphon.Tests.Invariants | invariant-impact | `/*/*/(CheckpointToolProjectContractTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-1, R-2 | Both classes | 2 | 4 |
| CP-12 | Qualification | tests/Antiphon.Tests.AssemblyCensus | census-impact | `/*/*/CheckpointLaneCensusTests/*` | R-1 | CheckpointLaneCensusTests | 3 | 15 |
| CP-13 | Qualification | tests/Antiphon.Agents.Pty.Tests | pty-impact | `/*/*/ProcessSpawnLimitTests/*` | R-1 | ProcessSpawnLimitTests | 1 | 4 |
| CP-14 | Qualification | tests/Antiphon.SessionRunner.Tests | runner-impact | `/*/*/ProcessSpawnLimitTests/*` | R-1 | ProcessSpawnLimitTests | 1 | 4 |
| CP-15 | QualificationRed | tests/Antiphon.Tests.Release | qualification-red | `/*/*/QualificationSupervisorTests/Launch_runs_build_slot_then_nightly_run_and_exits_with_its_code` | V-4 | Fails on missing explicit report origin | 1 | 4 |
| CP-16 | Qualification | tests/Antiphon.Tests.Release | qualification | `/*/*/QualificationSupervisorTests/*` | V-4 | QualificationSupervisorTests | 1 | 4 |

Native Windows follow-up runs the same CP-3 and CP-4 filters and the V-3 PowerShell probe. V-2 exercises the portable Process.Start path on each OS. The inherited filter has no OS branch. Windows build-slot phase ownership uses the same start environment before handing it to its native environment block.

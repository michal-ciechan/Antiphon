# CARD-2275 delegate watch round 2 verification

## Verification design

- V-1. A terminal child remains owed after watch rejects a second ID. Verify the complete caller `UserPrompt` when a busy parent becomes idle, with the original enqueue and after a failed enqueue recovered by the scanner.
- V-2. A reported handoff and classification belong to their report-producing attempt and settlement. A failed retry reports `next=unknown`. Keep the existing remote-sync attempt binding for pushed SHAs.
- V-3. An open FIFO at the ID or state path fails within the watch deadline on Linux. The test keeps the FIFO writer open until it observes the command return or detects the regression.
- V-4. Preserve all-ID admission, first sight, flushed events, persisted state, and exit modes.
- R-1. Require an authenticated watch read and preserve the explicit report receipt endpoint. The integration fixture uses the registered endpoint mapper and the real PostgreSQL outbox, queue and caller transcript.
- R-2. Document the watch projection and verify the API and handoff route documentation.
- R-3. Verify the named repository invariants for test classification and fixture cleanup, checkpoint and live-lane selection, deployment-platform guidance, the mechanical contract and layering.
- R-4. Run the explicit impacted-class rows for contracts, Git entry points, the nightly live-lane and process-spawn limiter rosters. Fixture and lane impact rows also cover their repository invariants.
- R-5. Validate the source receipts, evidence history, merge tree, OS witness declaration and live-lane inputs.

The invariant is that watching is a status observation, while caller acknowledgment requires a report read or confirmed transcript delivery. All affected checks are bounded to named classes. The Linux budget is eight minutes for the server build and delivery, two for the scripts row, and sixteen for the remaining named rows and builds before slot waits. Shared PostgreSQL setup uses the existing template and isolated databases. No full assembly is selected.

The Linux witness uses the production `DelegateCli.Run` path and the real filesystem with `mkfifo`. The Windows regular-file path is covered by the portable watch cases when run on Windows. Native Windows startup verification remains a release obligation for the changed CLI library. The round 1 subject is `f6dfd9d4768d770b0197b9251d6a06adc6e34538`. The full task base is `794325b4ad295c2ebfcf4be057ede6d1dbf91a0b`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2275-final-cli/` | watch | `/*/*/DelegateWatchScriptTests/*` | V-2, V-3, V-4 | All watch cases on Linux | 18 | 2 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2275-final-server/` | delivery | `/*/*/DelegateWatchDeliveryTests/*` | V-1, V-2, R-1 | Busy, recovery and failed-retry cases | 3 | 8 |
| CP-3 | S1 | `tests/Antiphon.Tests -> bin-c2275-final-server/` | route-docs | `/*/*/ReviewEngineRouteDocumentationTests/*` | R-2 | API route-map checks | 1 | 3 |
| CP-4 | S1 | `tests/Antiphon.Tests -> bin-c2275-final-server/` | guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-3 | Each named class | 12 | 6 |
| CP-5 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2275-final-inv/` | portable-guards | `/*/*/(TestFixtureCleanupGuardTests*)\|(PipelineHandoffRouteDocumentationTests*)/*` | R-2, R-3 | Both named classes | 2 | 2 |
| CP-6 | S1 | `tests/Antiphon.Tests -> bin-c2275-final-server/` | impact | `/*/*/(ServerGitProcessTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-4 | All three classes | 3 | 4 |
| CP-7 | S1 | `tests/Antiphon.Server.Git.Tests -> bin-c2275-final-git/` | git-impact | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-4 | Both named classes | 2 | 2 |
| CP-8 | S1 | `tests/Antiphon.E2E -> bin-c2275-final-contract/` | contract-impact | `/*/*/ContractSnapshotTests/*` | R-4 | Six server API snapshots | 6 | 4 |
| CP-9 | S1 | `tests/Antiphon.Tests -> bin-c2275-final-server/` | platform-skip | `/*/*/ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy` | R-3 | The roster resolves the Linux witness by method | 1 | 2 |
| CP-10 | S1 | `tests/Antiphon.Tests -> bin-c2275-final-server/` | spawn-limiter | `/*/Antiphon.Tests/ProcessSpawnLimitTests/*` | R-4 | Server test spawn roster | 1 | 2 |
| CP-11 | S1 | `tests/Antiphon.Agents.Pty.Tests -> bin-c2275-final-pty/` | pty-spawn-limiter | `/*/Antiphon.Agents.Pty.Tests/ProcessSpawnLimitTests/*` | R-4 | Pty test spawn limit | 1 | 2 |
| CP-12 | S1 | `tests/Antiphon.SessionRunner.Tests -> bin-c2275-final-runner/` | runner-spawn-limiter | `/*/Antiphon.SessionRunner.Tests/ProcessSpawnLimitTests/*` | R-4 | Session runner test spawn roster | 2 | 2 |

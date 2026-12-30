# CARD-2888 point 1 — Build slots and host load history

Original Code owner `69c86f7d` on `4c2f6cad3cac300eaaa44d09e1a0b83adca90b47`.
Continuation `15eebb08` replays the content on `4db2552b61b1b24bb22e17c99c2aea83c265fa0f`.

The shared broker uses its existing `BuildSlotsOnly` configuration. Keep seven days
of bounded, read-only observations. Reads never sweep or influence admission.

- **V-1/R-1** Use the real routes and fake time. Prove one request across busy polls,
  idempotent grants, waits, releases, expiry and bounded loss.
- **V-2/R-2** Exercise the compiled CLI on loopback. Check GET, CSV escaping,
  UTC minute alignment and blanks. Inspect the table with the same inputs.
- **V-3/R-3** Check native Linux load and the first CPU delta. Verify Compose and
  the rollout script match `4db2552b61` byte for byte. Disk activity is out of scope.
- **V-4/R-4** Capture real broker logs for legacy labels and real wrapper output.
  HTTP 400 must produce one invalid event, exit 2 and no child.
- **PC-1** Count each poll as a request. The lifecycle sequence must fail.
- **PC-2** Join the preceding minute. The CSV metrics and blanks must fail.
- **PC-3** Retired with the disk counter by the round-two repair brief.

Run rows serially. Verify CP-6 through CP-8 include
`C2103_broker_and_custody_telemetry_gaps_are_explicit`,
`C1616_admission_timeout_publishes_readable_nonexecuted_receipt` and
`ShadowProjectionCannotChangeAdmission`. Build `Antiphon.sln` once with analyzers on.
The second repair red selection narrows CP-1 through CP-5 to the changed witnesses
and broker classes. CP-15 retains both Docker failures from Review 621dbd53.

## Performance budget

Use project groups to share builds. See the CARD-2888 Code entry in
[test performance standards](../../test-performance-standards.md) for fixture costs.
Keep phase, admission and TRX durations under the run ID. Estimates remain provisional.
Review measured 10m for CP-9 and 11m56s for CP-15. Split the stack rows from the
other projects and retain existing deadlines. The earlier 31m54s run needs timing Debug.
Run 20261230-203823-87d7 reached the 15-minute limit on both combined fixture
rows. CP-21 and CP-25 through CP-28 partition the original CP-21. CP-22 and
CP-29 through CP-35 partition CP-22. Keep the 15-minute cap on every part.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-1 | red and final | `tests/Antiphon.SessionRunner.Tests` | runner-history | `/*/*/BuildSlotHistoryTests/*` | V-1, R-1, V-3, R-3 | Green after fix | 7 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red and final | `tests/Antiphon.OperatorCli.Tests` | operator-history | `/*/*/BuildSlotHistoryCommandTests/*` | V-2, R-2 | Green after fix | 2 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | final | `tests/Antiphon.SessionRunner.Tests` | runner-history | `/*/*/(BuildSlotBrokerTests*)\|(BuildSlotEndpointTests*)\|(BuildSlotEndToEndTests*)\|(BuildSlotMaxHoldTests*)\|(BuildSlotMetricsTests*)\|(BuildSlotSettingsTests*)\|(C1514HostLoadAuthorityTests*)\|(HostStatsProbeParseTests*)\|(ProcessSpawnLimitTests*)/*` | V-4, R-4, admission and adjacent authority | Green | 8 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | final | `tests/Antiphon.Tests.Scripts` | scripts-history | `/*/*/(BuildSlotScriptTests*)\|(LinuxTestsRunTests*)\|(CliEntryTests*)\|(CliLauncherTests*)/*` | Real broker callers and CLI wrapper | Green | 2 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | final | `tests/Antiphon.Tests` | main-history | `/*/*/(DockerStackContractTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(ProcessSpawnLimitTests*)/*` | Compose and policy guards | Green | 12 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | final | `tests/Antiphon.Tests.Checkpoints` | checkpoint-history | `/*/*/RunSchedulerTests/*` | Broker-backed scheduler | Green | 34 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | final | `tests/Antiphon.Tests.Checkpoints` | checkpoint-history | `/*/*/CheckpointAdmissionContractTests/*` | Broker-backed admission timeout | Green | 6 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | final | `tests/Antiphon.Server.HostLoad.Tests` | server-history | `/*/*/C1514HostLoadApiTests/*` | Server consumer of the broker | Green | 4 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/RemoteScriptContractTests/*` | runner-compose-remote-scripts impact row | Green | 1 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | final | `tests/Antiphon.Tests.Invariants` | index-history | `/*/*/(DerivedImpactIndexInvariantTests*)\|(TestFixtureCleanupGuardTests*)/*` | Generated index | Green | 3 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-11 | final | `tests/Antiphon.OperatorCli.Tests` | operator-history | `/*/*/OperatorCliIsolationTests/*` | Bound the CLI fixture to local resources | Green | 4 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-12 | final | `tests/Antiphon.Tests.AssemblyCensus` | census-history | `/*/*/CheckpointLaneCensusTests/*` | spawn-limit-rosters impact row | Green | 1 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-13 | final | `tests/Antiphon.Agents.Pty.Tests` | pty-history | `/*/*/ProcessSpawnLimitTests/*` | spawn-limit-rosters impact row | Green | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-14 | final | `tests/Antiphon.Tests.Checkpoints` | checkpoint-history | `/*/*/(CheckpointSlotContractTests*)\|(CheckpointSlotExecutorTests*)/*` | Checkpoint broker transport and executor | Green | 2 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-15 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/(RollingVolumeRecycleDockerTests*)\|(RetiredTempContainerDockerTests*)/*` | Main and temp recycle with the deployed broker profile | Green | 6 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-16 | final | `tests/Antiphon.Tests.Scripts` | scripts-history | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | nightly-live-lane impact row | Green | 2 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-17 | final | `tests/Antiphon.Tests.Scripts` | scripts-history | `/*/*/ServerTestsCommandTests/*` | Server test command slot requests | Green | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-18 | final | `tests/Antiphon.E2E` | client-page | `/*/*/ClientPageTests/*` | Client page slot requests | Green | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-19 | final | `tests/Antiphon.Tests` | main-history | `/*/*/WindowsUnitPlatformAdmissionInvariantTests/(C1210_Roster_closure_matches_source_gates*)` | native-linux-gate-roster impact row | Green | 1 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-20 | final | `tests/Antiphon.Tests.Scripts` | scripts-history | `/*/*/(BuildSlotLauncherTests*)\|(LinuxBuildSlotPhaseTests*)\|(C0824BranchDeletionRecycleAuditTests*)\|(Server2RollingDeployTests*)\|(Server2RollingDriverTests*)\|(Server2RollingStubTests*)/*` | Launcher, phase, recycle audit and rollout wrapper | Green | 6 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-21 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/(C1008HostFixtureSetupInsertionTests*)\|(C1008PlatformContractTests*)\|(RetiredTempContainerHostInvariantTests*)\|(RetiredTempContainerScriptTests*)\|(RollingProductionMountInvariantTests*)\|(RollingProductionMountTests*)\|(RollingVolumeRecycleCensusChurnTests*)\|(Server2RollingWitnessTests*)\|(ServerStackScriptLaneTests*)/*` | Rollout and recycle contracts | Green | 9 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-22 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/VolumeRetirementContentTests/*` | Retirement content | Green | 51 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-23 | final | `tests/Antiphon.Tests` | main-history | `/*/*/(HostJqPrerequisiteScriptTests*)/*` | Host preflight fixture | Green | 1 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-24 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/(VolumeRetirementDockerTests*)/*` | Shared real Docker fixture | Green | 1 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-25 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/C1364BoundLandWaitProofTests/*` | Bound land wait | Green | 9 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-26 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/RollingVolumeRecycleScriptTests/*` | Recycle scripts | Green | 35 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-27 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/RetiredTempContainerHostTests/C994_*` | Retired temp host | Green | 19 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-28 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/RetiredTempContainerHostTests/(C1609_*)\|(C1105_*)` | Host image generations | Green | 3 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-29 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/(VolumeRetirementApplyGateTests*)\|(VolumeRetirementWrapperTests*)/*` | Apply and wrapper | Green | 22 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-30 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/VolumeRetirementReceiptTests/(Preview_*)\|(Receipt_*)\|(Proof_*)\|(Volume_*)\|(Freshness_*)\|(Legacy_*)` | Receipt binding | Green | 6 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-31 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/VolumeRetirementReceiptTests/(Manual_*)\|(Changed_*)\|(Every_*)` | Manual and live checks | Green | 4 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-32 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/VolumeRetirementReceiptTests/Journal_intents_and_partial_resume_are_exact` | Journal cuts | Green | 1 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-33 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/VolumeRetirementReceiptTests/(Journal_intents_and_partial_resume_are_exact_*)\|(Lock_*)\|(Ready_*)` | Journal resume and publication | Green | 4 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-34 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/VolumeRetirementReceiptTests/(Large_*)\|(Late_*)\|(Failed_*)\|(One_*)\|(Control_*)` | Control and effect fences | Green | 5 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-35 | final | `tests/Antiphon.ServerStack.Tests` | stack-history | `/*/*/VolumeRetirementReceiptTests/(Sigkill_*)\|(Resume_*)\|(Missing_*)\|(C2614_*)\|(C2783_*)` | Crash and resume receipts | Green | 10 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |

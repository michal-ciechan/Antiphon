# CARD-2888 point 1 — Build slots and host load history

Original Code owner `69c86f7d` on `4c2f6cad3cac300eaaa44d09e1a0b83adca90b47`.
Continuation `15eebb08` replays the content on `4db2552b61b1b24bb22e17c99c2aea83c265fa0f`.

Observe admission transitions on the shared broker and sample the physical host once a minute.
History must report exactly one logical request across polls, the actual grant and release or reap,
and the elapsed queue or hold time. Reads must not sweep or influence admission. The CLI joins
events and host readings only within the same UTC minute and leaves missing values blank.
Bound both streams. Use the configured broker address and the device backing the configured work
mount. Cover the native disk counter choice and nullable first delta.

- **V-1/R-1** Drive the real broker endpoints with a fake clock. Assert busy polls, idempotent
  acquire, wait, explicit release, and the bounded time window.
- **V-2/R-2** Run the compiled CLI against the loopback history route. Assert the GET, CSV escaping,
  alignment and blanks. Inspect the human table using the same input.
- **V-3/R-3** Witness native load and disk sampling on Linux, and check omitted disk configuration.
- **PC-1** Count each poll as a request. Expect the lifecycle sequence assertion to reject it.
- **PC-2** Attach the preceding minute to an event. Expect the CSV metric/blank assertions to reject it.
- **PC-3** Read the sector counter in place of the I/O milliseconds column. Expect the disk-counter witness to reject it.

The first Final guard run used checkpoint owner redirection. Its CP-5.tests receipt covers CP-5 below, and its CP-5.tests.checkpoints receipt covers CP-14. CP-6 and CP-7 were redirected to the now explicit Checkpoints project.

The continuation runs the full caller classes in CP-6 through CP-8. Check their TRX for
`C2103_broker_and_custody_telemetry_gaps_are_explicit`,
`C1616_admission_timeout_publishes_readable_nonexecuted_receipt` and
`ShadowProjectionCannotChangeAdmission`, respectively. Run serially, then build
`Antiphon.sln` incrementally with analyzers enabled.

For the round-one repairs, first run CP-1 and CP-2 plus the affected methods in CP-4
(`Command_arguments_never_become_the_default_slot_label` and `The_endpoint_and_the_request_name_the_host_and_the_holder`),
CP-9 (`C1008_Recycle_exact_default_volumes`) and CP-15 (`C1008_Real_docker_comparison`).
The full rows below include these witnesses after repair. CP-17 and CP-18 cover
the server test command and the E2E client page that also call the slot wrapper.
The shared broker uses the host-reported device without mounting the runner's work volume.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-1 | red and final | `tests/Antiphon.SessionRunner.Tests` | runner-history | `/*/*/BuildSlotHistoryTests/*` | V-1, R-1, V-3, R-3 | Green after fix | 7 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red and final | `tests/Antiphon.OperatorCli.Tests` | operator-history | `/*/*/BuildSlotHistoryCommandTests/*` | V-2, R-2 | Green after fix | 2 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | final | `tests/Antiphon.SessionRunner.Tests` | runner-history | `/*/*/(BuildSlotBrokerTests*)\|(BuildSlotEndpointTests*)\|(BuildSlotEndToEndTests*)\|(BuildSlotMaxHoldTests*)\|(BuildSlotMetricsTests*)\|(BuildSlotSettingsTests*)\|(C1514HostLoadAuthorityTests*)\|(HostStatsProbeParseTests*)\|(ProcessSpawnLimitTests*)/*` | Admission and adjacent authority | Green | 8 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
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

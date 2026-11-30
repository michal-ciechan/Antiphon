# CARD-2137 host stats round 1 repair

The host stats slice starts at `03aaf82ef955d2f7aa83258e467a7373a0e0a0af`
and remains stacked on `9be73b47326397232efc6661276979439f5f1291`.
Review round 1 is `f78021f7-4655-4457-8ec8-f7fd3425ca75`.

## Verification design

Run these rows serially on native Windows from a clean detached checkout of the
published source, with `UseAppHost=true` for the history crash probes. Give each row
a fresh checkout and output folder, a `45m` deadline, and a build slot. Validate
each receipt against the source SHA with `--require-windows-host`. Keep the raw
TRX and the build and row receipts in the task evidence root. The Windows
parallel-test limit is four. Linux uses its platform-default apphost setting.

CP-2 preserves the original 114 behavior results, nine results from
`PlanCheckpointClassSelectionGuardTests` and `PlanCoverageBindingInvariantTests`,
and the 57 results from the six test-policy classes. It adds the desktop-memory
class and the new witness expansions. The separately reproduced six violations
in the inherited `TestFixtureCleanupGuardTests` are recorded in Review round 1.
CP-3 selects exactly the five saturation variants.

For the positive controls, select one witness method at a time. Skip the desktop
refresh, admit on a missing refresh, leave the snapshot eligible on malformed
JSON, serve a withdrawn snapshot during a skip, omit the epoch comparison at
apply, and advance the history cursor before a durable sample commit. Restore
the product source after each control and rerun its method. The scheduled
history witness drives the producer's per-runner tick and the real ingest
consumer with a gated database insert, using one isolated schema and the
fixture's durable runner spool.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-1 | all | `tests/Antiphon.Tests -> bin-card2137-witness/` | repair-witnesses | `/*/*/*/(Cold_dispatch_requires_fresh_memory_after_runner_recovers_during_backoff*)\|(Malformed_periodic_reply_withdraws_eligibility_through_explicit_timeout*)\|(Superseded_connection_cannot_apply_a_completed_poll*)\|(Scheduled_history_replays_refused_page_from_the_committed_cursor*)` | Round 1 findings 1 through 4 | 6 executed, 0 failed | 6 | 13 | true | `TUNIT_MAX_PARALLEL_TESTS=4` |
| CP-2 | all | `tests/Antiphon.Tests -> bin-card2137-classes/` | behavior-and-guards | `/*/*/(HostStatsPollServiceTests*)\|(HostStatsCacheTests*)\|(SessionRunnerHttpClientHostStatsTests*)\|(DesktopCapabilitiesSnapshotTests*)\|(DesktopLaunchMemoryAdmissionTests*)\|(PhoneHomeDirectoryTests*)\|(PhoneHomeConnectionTests*)\|(TaskPlatformDispatchTests*)\|(DispatcherAdmissionSchedulingTests*)\|(SessionRuntimeActionDiscoveryTests*)\|(C1514HostLoadApiTests*)\|(C1514HostLoadHistoryTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(PlanCoverageBindingInvariantTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)/*` | Host stats, dispatch, history, both plan guards and the six-class union | 194 executed, 0 failed | 194 | 15 | true | `TUNIT_MAX_PARALLEL_TESTS=4` |
| CP-3 | all | `tests/Antiphon.Tests -> bin-card2137-saturation/` | action-saturation | `/*/*/SessionRuntimeActionTests/C1259_saturation_keeps_ingestion_live_and_recovers_overflow` | Saturation, overflow and action discovery | 5 executed, 0 failed | 5 | 14 | true | `TUNIT_MAX_PARALLEL_TESTS=4` |

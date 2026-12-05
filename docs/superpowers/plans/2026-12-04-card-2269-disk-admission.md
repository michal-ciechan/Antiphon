# CARD-2269 S1 disk admission and alerts

The server defers new delegate work when a known work or temp filesystem is below 30 GiB.
The task-create path returns a conflict before insertion. The dispatcher keeps existing work queued
on the selected runner and retries after a valid observation for the same path. A broker refusal
halts build startup with exit 10. An existing lease can still be recovered, renewed or released.
Zero disables the corresponding absolute floor. The server sends disk threshold alerts through
the existing alert service. Worktree retention and its emergency budget keep their existing inputs.

Runner host stats advertise admission paths additively. Older runners use the server's configured
volume mapping. The server retains the last valid low reading for each applicable path, and the
build-slot broker reads live filesystem space just before admission. The shared host-stats probe uses its existing volume stat operation for both disk admission and sampling. The shared broker samples its
overlay filesystem, which backs both runner work and temp volumes on this deployment.

## Verification

| ID | Ordinary acceptance |
|---|---|
| V-1 | Low temp volume holds a queued task before mirror. Recovery reaches dispatch. Create returns the exact conflict reason before storage and accepts a recovered runner whose unrelated state volume is low. |
| V-2 | Real loopback lease route refuses at 25 GiB and grants at 30 GiB. Floor zero permits the same low sample. |
| V-3 | Drive the poller at 15% and 8%, while remaining low, and through independent recovery and recrossing. Validate both severities and distinct incident IDs with the absolute floor disabled. |
| V-4 | Definitive 409 reaches the checkpoint client, wrapper and server build gate without an unleased fallback. The run exit aggregator preserves exit 10. |
| V-5 | Run the registered production probe against an existing temp filesystem. A deliberately high configured floor must reject the real HTTP request with the configured runner identity and zero leases. |
| R-1 | Existing runner slot, host stats capability, and temp-family registry contracts. |
| R-2 | Existing worktree attention, pending disk alert intake, dispatch projection and build wrapper classes. |
| R-3 | Checkpoint receipt, terminal and cleanup evidence contracts. |
| R-4 | Test lane classification, cleanup, checkpoint class ownership, live lane inventory, mechanical and layering invariants. |
| R-5 | Dispatcher ref-only composition, statement budget and nightly live-lane impact rows. |
| R-6 | Land notification and receipt rows selected by the dispatcher path. |
| R-7 | Client contract fixture prerequisite and the public contract snapshots. |
| R-8 | Read the deployed build SHA and read-only host telemetry. Check task-range evidence policy, OS branch inventory, and merge tree with current master. |

The red witnesses use the production entry points with scripted telemetry or HTTP. Each assertion
must fail for the missing behavior on the test-only commit, then pass in the full class selection.
The per-project build is reused for all its rows. There is no unbounded assembly selection.
The dominant producer is the Antiphon.Tests build, approximately five minutes on the working
host before slot wait. The other producers and contract prerequisite are forecast at two to
seven minutes each. The selectors are listed below so any extra execution has a named purpose.

V-5 exercises the runner's production registration and the configured path the broker reads.
Its name and result must appear in the TRX. The new disk-only read uses the same portable
volume stat operation on both platforms. The platform-specific CPU and memory probes keep
their existing selection and behavior.

SourceLanding Mutation owns the candidate controls in
[the candidate pack](../mutations/2026-12-04-card-2269-disk-admission-candidate.md).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-runner/` | runner | `/*/*/(BuildSlotEndpointTests*)\|(HostStatsProbeParseTests*)\|(RunnerCapabilitiesTests*)\|(C1677TempFamilyRegistryTests*)/*` | V-2, V-5, R-1 | every selected class or method, zero failures | 10 | 4 | true |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2269-server/` | direct | `/*/*/(PhoneHomeTaskDispatchProjectionTests*)\|(PhoneHomeTaskCreateTests*)\|(HostStatsPollServiceTests*)\|(C1677DiskAlarmTests*)\|(BuildSlotScriptTests*)\|(LandVerificationBuildSlotTests*)/*` | V-1, V-3, V-4, R-2 | every selected class or method, zero failures | 45 | 9 | true |
| CP-3 | S1 | `tests/Antiphon.Tests.Checkpoints -> bin-c2269-checkpoint/` | checkpoint-clients | `/*/*/(BuildSlotClientTests*)\|(ExitCodeTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)/*` | V-4, R-3 | every selected class or method, zero failures | 20 | 5 | true |
| CP-4 | S1 | `CP-2` | guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ProcessSpawnLimitTests*)/*` | R-4 | every selected class or method, zero failures | 25 | 5 | true |
| CP-5 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2269-invariants/` | tracked-file-guards | `/*/*/(TestFixtureCleanupGuardTests*)\|(DelegationHarnessCensusTests*)/*` | R-4, R-5 | every selected class or method, zero failures | 2 | 3 | true |
| CP-6 | S1 | `CP-2` | impact-runner-and-tool | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(HostCleanupCheckpointReceiptTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-3, R-5 | every selected class or method, zero failures | 6 | 7 | true |
| CP-7 | S1 | `CP-2` | impact-land-notification | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-6 | every selected class or method, zero failures | 4 | 6 | true |
| CP-8 | S1 | `CP-2` | impact-land-recovery | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)/*` | R-6 | every selected class or method, zero failures | 4 | 6 | true |
| CP-9 | S1 | `CP-2` | impact-land-receipts | `/*/*/(AgentTaskLandReceiptWatermarkTests*)\|(ExpectationDebtTests*)\|(LandReceiptScanCacheTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | R-6 | every selected class or method, zero failures | 5 | 6 | true |
| CP-10 | S1 | `CP-2` | impact-dispatch-budget | `/*/*/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-5 | every selected class or method, zero failures | 1 | 4 | true |
| CP-11 | S1 | `n/a` | client-assets | `npm --prefix client run build` | R-7 | exit 0 | n/a | 3 | true |
| CP-12 | S1 | `tests/Antiphon.E2E -> bin-c2269-contract/` | public-contract | `/*/*/ContractSnapshotTests/*` | R-7 | every selected class or method, zero failures | 5 | 7 | true |
| CP-13 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-runner-repair/` | runner-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-4 | every selected class, zero failures | 1 | 2 | true |
| CP-14 | S2 | `tests/Antiphon.Agents.Pty.Tests -> bin-c2269-spawn-pty/` | pty-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-4 | every selected class, zero failures | 1 | 4 | true |
| CP-15 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2269-cleanup-repair/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-4 | every selected class, zero failures | 1 | 3 | true |
| CP-16 | S2 | `CP-13` | runner | `/*/*/(BuildSlotEndpointTests*)\|(HostStatsProbeParseTests*)\|(RunnerCapabilitiesTests*)\|(C1677TempFamilyRegistryTests*)/*` | V-2, V-5, R-1 | every selected class, zero failures | 10 | 4 | true |
| CP-17 | S2 | `tests/Antiphon.Tests -> bin-c2269-guard-repair/` | guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ProcessSpawnLimitTests*)/*` | R-4 | rerun first-group red row and verify failures against the pinned task base | 25 | 5 | true |
| CP-18 | S2 | `CP-17` | impact-runner-and-tool | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(HostCleanupCheckpointReceiptTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-3, R-5 | rerun first-group red row and verify failures against the pinned task base | 6 | 7 | true |

S2 reruns the lease-holder witness after registering the scripted holder generation. It also
runs the runner and pty copies of the spawn-limit class selected by the impact table. The
cleanup guard rereads the repaired fixture. CP-17 and CP-18 reproduce the first-group red
guards with `--baseline 9187b163ad460880cb72ba5b93b95f4c77e39376` for attribution.

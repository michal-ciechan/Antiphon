# CARD-2269 round-three restart recovery

The repair starts at the reviewed tip `39b46697abd83f8c230dbf34b9bafe0614a687c8`
from Review `555e707f`. The full task base is `9187b163ad460880cb72ba5b93b95f4c77e39376`.
The [original verification](2026-12-04-card-2269-disk-admission.md) and
[round-two verification](2026-12-05-card-2269-availability-repair.md) retain their historical outcomes.

| ID | Acceptance |
|---|---|
| V-14 | An interrupted disk-deferred one-shot recovers the same fire on either side of task creation. The fire links exactly one task after a new sweep and worker start. |
| V-15 | The same warm process can continue task A at 25 GiB. The dispatcher reassigns it to task B. The same launch environment then yields a disk refusal for B's first build at 25 GiB. |
| V-16 | An explicit failure of the first desktop probe leaves admission open and raises one outage warning through repeated failed polls. |
| V-17 | Two pending Critical crossings survive a restart after the volume recovers. Each original ID and payload is accepted once. |
| V-18 | Dispatch and build admission permit a 25 GiB sample by default, with a 2 GiB emergency floor and the 15% and 8% alerts active. The 30 GiB configuration still holds eligible fresh work and preserves live delivery and completion below the soft floor. |
| R-10 | Exercise the complete affected classes and the named repository invariants. |
| R-11 | Read version, runner catalogue, defaults and host telemetry. Verify task-range evidence policy, merge compatibility and OS branch inventory. |
| R-12 | Preserve the captured launch hold in a delayed alert when an enabled floor held fresh launches. Recheck the runner-refusal and paging cases that failed in the combined selection. |

Every filter names whole classes or exact witness methods. There is no full
assembly or full Unit selection. The main test build is budgeted at nine minutes
before slot wait. PostgreSQL tests share the assembly's fixture and use its
isolated clones. The runner and checkpoint-client builds are budgeted at four
minutes each. The tracked-file and persistence producers are budgeted at six
minutes combined. The real-volume endpoint uses the production host-stats
registration on Linux. Native Windows startup and disk coverage remain a native
qualification obligation.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-12 | Witnesses | `tests/Antiphon.Tests -> bin-c2269-r3-witness/` | restart-red | `/*/*/(AgentTaskPoolTests*)\|(HostStatsPollServiceTests*)\|(ScheduleCardActionTests*)/(A_warm_handoff_cannot_inherit_the_previous_tasks_build_disk_admission*)\|(A_first_desktop_probe_failure_raises_one_warning_from_an_empty_cache*)\|(Pending_critical_crossings_replay_their_original_ids_after_restart_and_recovery*)\|(a_disk_retry_recovers_across_restart_on_either_side_of_task_creation*)` | V-14–V-17 | each method fails its guarded assertion | 5 | 9 | true |
| CP-13 | RoundThree | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-r3-final-runner/` | runner | `/*/*/(BuildSlotEndpointTests*)\|(BuildSlotBrokerTests*)\|(BuildSlotSettingsTests*)\|(HostStatsProbeParseTests*)\|(RunnerCapabilitiesTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | V-2, V-5, V-9, V-18, R-1, R-9, R-10 | all selected classes pass | 13 | 4 | true |
| CP-14 | RoundThree | `tests/Antiphon.Tests -> bin-c2269-r3-final-server/` | server | `/*/*/(AgentTaskPoolTests*)\|(AlertRoutingTests*)\|(AttentionServiceTests*)\|(BuildSlotScriptTests*)\|(C1677DiskAlarmTests*)\|(DelegateScriptRunnerSwitchTests*)\|(HostStatsCacheTests*)\|(HostStatsPollServiceTests*)\|(HostStatsPollCancellationTests*)\|(LandVerificationBuildSlotTests*)\|(PhoneHomeTaskCreateTests*)\|(PhoneHomeTaskDispatchProjectionTests*)\|(ScheduleCardActionTests*)\|(SchedulePolicyTests*)\|(ScheduleSweepTests*)/*` | V-1, V-3, V-4, V-9–V-18, R-2, R-9, R-10 | all selected classes pass | 60 | 11 | true |
| CP-15 | RoundThree | `CP-14` | guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ProcessSpawnLimitTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)/*` | R-4, R-10 | all selected classes pass | 7 | 3 | true |
| CP-16 | RoundThree | `tests/Antiphon.Tests.Invariants -> bin-c2269-r3-invariants/` | fixture-cleanup | `/*/*/(TestFixtureCleanupGuardTests*)\|(DelegationHarnessCensusTests*)\|(CheckpointToolProjectContractTests*)/*` | R-4, R-5, R-10 | all selected classes pass | 2 | 3 | true |
| CP-17 | RoundThree | `tests/Antiphon.Server.Persistence.Tests -> bin-c2269-r3-persistence/` | schedule-store | `/*/*/(Phase9ScheduleStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | V-14, R-10 | all selected classes pass | 3 | 3 | true |
| CP-18 | RoundThree | `tests/Antiphon.Tests.Checkpoints -> bin-c2269-r3-clients/` | checkpoint-clients | `/*/*/(BuildSlotClientTests*)\|(ExitCodeTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)/*` | V-4, V-15, R-3, R-10 | all selected classes pass | 20 | 4 | true |
| CP-19 | RoundThree | `CP-14` | shared-class-contracts | `/*/*/(AgentTaskMidTurnRefineTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(PhoneHomeOutageMentionTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionQueueAbandonTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(HostCleanupCheckpointReceiptTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-3, R-5, R-10 | all selected classes pass | 12 | 7 | true |
| CP-20 | RoundThree | `n/a` | client-assets | `npm --prefix client run build` | R-7 | exit 0 | n/a | 3 | true |
| CP-21 | RoundThree | `tests/Antiphon.E2E -> bin-c2269-r3-contract/` | public-contract | `/*/*/ContractSnapshotTests/*` | R-7 | all selected methods pass | 5 | 7 | true |
| CP-22 | RoundThree | `tests/Antiphon.Agents.Pty.Tests -> bin-c2269-r3-pty/` | pty-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-4 | all selected methods pass | 1 | 4 | true |
| CP-23 | AlertDetail | `tests/Antiphon.Tests -> bin-c2269-r3-alert-final/` | durable-alert-detail | `/*/*/(AlertRoutingTests*)\|(HostStatsPollServiceTests*)/*` | V-3, V-11, V-13, V-16–V-18, R-2, R-12 | both classes pass | 20 | 10 | true |
| CP-24 | AlertDetail | `CP-23` | exact-rechecks | `/*/*/(PhoneHomeTaskDispatchProjectionTests*)\|(SessionQueueAbandonTests*)/(Refused_runner_task_leaves_no_pushed_branch_or_mirror*)\|(Current_unconfirmed_listings_are_bounded_and_every_row_is_reachable*)` | R-12 | all three cases pass | 3 | 2 | true |
| CP-25 | AlertFixture | `tests/Antiphon.Tests -> bin-c2269-r3-alert-fixture/` | alert-threshold-fixture | `/*/*/AlertRoutingTests/*` | V-17, R-12 | the complete class passes with a Warning sample before the Critical crossing | 5 | 9 | true |

The [unbound candidate controls](../mutations/2026-12-04-card-2269-disk-admission-candidate.md)
remain pending for SourceLanding Mutation.

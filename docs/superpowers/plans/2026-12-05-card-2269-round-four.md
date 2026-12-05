# CARD-2269 round-four disk alert and task ownership repair

Review 22bd0be3 examined `effb32857d60bd06ba26546530972b49d3d80fc3`.
The previous [round-three plan](2026-12-05-card-2269-round-three.md) records the
original slice base and historical verification. This round exercises the four
CARD-2290 findings against the reviewed tip.

## Verification design

| ID | Acceptance |
|---|---|
| V-19 | A server with unwritable runner logs retains crossings with their original IDs across restart and recovery, without minting another ID on a repeated sample. Each tick attempts at most 16 pending deliveries and rotates failures. |
| V-20 | A disk-deferred fire reconciles by fire ID. Transient create errors remain eligible for recovery. A definitive missing target terminates the same one-shot and releases any later occurrence of a recurring schedule. |
| V-21 | The manifest starter pins task B after a dispatcher warm handoff even with slots off and the process still carrying A's ID. |
| V-22 | The same standing assignment obtains two leases with its session token, including a continuation below the soft floor. A new assignment on that session faces the new-work check. |
| R-13 | Run the affected classes, the runner's build-slot endpoint contract, and the disk-alert recipient witness. |
| R-14 | Verify the named repository invariants and the path-matched checkpoint receipt, process-spawn, classification and fixture-cleanup classes. |
| R-15 | Inspect both Compose state mounts and the changed platform paths. Check the branch's evidence policy and merge compatibility. |

The isolated server build is budgeted at nine minutes plus slot wait per
source group, with one shared PostgreSQL fixture and isolated test stores.
The endpoint, checkpoint-client, fixture-guard and Pty project budgets are four,
five, three and three minutes.
The named repository invariants run from the same server build and cost up to
three additional minutes. Every selection is bounded by named methods or
classes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-26 | Witnesses | `tests/Antiphon.Tests -> bin-c2269-r4-witness2/` | four-findings-red | `/*/*/(AgentTaskPoolTests*)\|(HostStatsPollServiceTests*)\|(ScheduleCardActionTests*)/(A_warm_handoff_cannot_inherit_the_previous_tasks_build_disk_admission*)\|(Pending_critical_crossings_replay_their_original_ids_after_restart_and_recovery*)\|(A_failed_disk_alert_backlog_is_replayed_in_bounded_rotating_batches*)\|(A_definitive_create_failure_completes_the_disk_retry_and_stops_the_sweep*)` | V-19–V-22 | each witness fails its guarded assertion | 6 | 9 | true |
| CP-27 | Repair | `tests/Antiphon.Tests -> bin-c2269-r4-certified-server/` | affected-server | `/*/*/(AgentTaskPoolTests*)\|(HostStatsPollServiceTests*)\|(ScheduleCardActionTests*)/*` | V-19–V-22, R-13 | all selected classes pass | 6 | 9 | true |
| CP-28 | Repair | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-r4-certified-runner/` | build-slot-endpoint | `/*/*/BuildSlotEndpointTests/*` | V-22, R-13 | all endpoint cases pass | 1 | 4 | true |
| CP-29 | Repair | `CP-27` | named-invariants | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(ProcessSpawnLimitTests*)/*` | R-14 | all named invariant classes pass | 5 | 3 | true |
| CP-30 | Repair | `tests/Antiphon.Tests.Invariants -> bin-c2269-r4-certified-invariants/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-14 | fixture cleanup invariant passes | 1 | 3 | true |
| CP-31 | Repair | `tests/Antiphon.Tests.Checkpoints -> bin-c2269-r4-certified-checkpoints/` | checkpoint-ownership-and-receipts | `/*/*/(CheckpointTaskOwnershipTests*)\|(BuildSlotClientTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)/*` | V-21, R-13, R-14 | all selected classes pass | 4 | 5 | true |
| CP-32 | Repair | `CP-27` | recipient | `/*/*/AlertRoutingTests/C2126_Critical_disk_observation_reaches_recipient_after_intake_recovers` | V-19, R-13 | recipient receives the alert after intake recovers | 1 | 2 | true |
| CP-33 | Repair | `CP-27` | host-cleanup-receipt | `/*/*/HostCleanupCheckpointReceiptTests/*` | R-14 | the receipt class passes | 1 | 1 | true |
| CP-34 | Repair | `CP-28` | runner-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-14 | the runner spawn limiter roster passes | 1 | 1 | true |
| CP-35 | Repair | `tests/Antiphon.Agents.Pty.Tests -> bin-c2269-r4-certified-pty/` | pty-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-14 | the Pty spawn limiter roster passes | 1 | 3 | true |

The [candidate controls](../mutations/2026-12-04-card-2269-disk-admission-candidate.md)
remain pending for SourceLanding Mutation.

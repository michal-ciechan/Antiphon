# CARD-2291 warm task handoff repair

The round 2 predecessor is `38f8f0a73bf85a31113c3573d87811b4f12f9985`. The
[original checkpoint plan](2026-12-05-card-2291-checkpoint-owner.md) records
historical selections from the full baseline `62fa24cd8898b04ed0d1c05c9e1895a82d16fea5`.

| ID | Acceptance |
|---|---|
| V-1 | A busy pinned worker keeps B queued. After A settles, the same session accepts exactly one complete B brief for the current attempt and generation, including recovery from an enqueue failure. B pins its assignment with A's launch environment and slots off. |
| V-2 | A timeout, HTTP 5xx or connection reset during lookup is retried within the owner budget. |
| V-3 | Expiry, denial or no task assignment returns owner-unverified (10) without starting work. Starter and executor receipts retain the distinct result. |
| V-4 | Verified terminal ownership returns owner-ended (7). A real retry rotates the task credential and the detached row cancels and releases its lease on revocation, returning owner-replaced (11). |
| V-5 | A forged launch ID or credential provides no task authority. |
| V-6 | Session credentials get the defined not-applicable response and preserve launch-time behavior. Manifest leases use the pinned task ID. Tokens stay in transport headers. |
| R-1 | Verify receipt publication and the host cleanup receipt reader. |
| R-2 | Verify the named category, cleanup, class selection and live-lane inventory guards. |
| R-3 | Verify the three-field assignment contract, delegation-only authorization, source evidence and clean merge simulation. Live route acceptance follows server activation. |

Group-110 round 8b retired `starter_pins_only_the_authoritative_assignment` and `executor_reports_unverified_admission_without_running_a_row`: the admission and pinned-attempt rules are now `TaskOwnerGuardTests` (with `HttpTaskOwnerReaderTests` for the HTTP shape), and executor admission is `an_owner_lost_at_entry_or_admission_runs_no_row` in `CheckpointTaskOwnershipTests`. CP-21 now selects none of them; its Min describes the historical run.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-21 | Witnesses | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-r2-red-tool/` | owner-red | `/*/*/CheckpointTaskOwnershipTests/(starter_pins_only_the_authoritative_assignment*)\|(executor_reports_unverified_admission_without_running_a_row*)` | V-3 | unverified returns the terminal exit before repair | 1 | 5 | true |
| CP-22 | Witnesses | `tests/Antiphon.Tests -> bin-c2291-r2-red-server/` | pool-red | `/*/*/AgentTaskPoolTests/(a_checkpoint_starter_uses_the_new_task_after_a_warm_handoff*)\|(requeue_revokes_a_running_checkpoint_and_releases_its_slot*)` | V-1, V-4 | missing recipient receipt and surviving revoked work | 2 | 9 | true |
| CP-23 | Repair | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-r2-green-tool/` | ownership | `/*/*/(CheckpointTaskOwnershipTests*)\|(BuildSlotClientTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointAdmissionBudgetTests*)\|(RunSchedulerTests*)/*` | V-2–V-6, R-1 | all selected classes pass | 6 | 5 | true |
| CP-24 | Repair | `tests/Antiphon.Tests -> bin-c2291-r2-green-server/` | assignment-and-pool | `/*/*/(AgentTaskAssignmentEndpointTests*)\|(AgentTaskPoolTests*)/*` | V-1, V-4–V-6, R-3 | routed assignment and warm recipient pass | 2 | 9 | true |
| CP-25 | Repair | `CP-24` | server-guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ProcessSpawnLimitTests*)/*` | R-1, R-2 | all six classes pass | 6 | 3 | true |
| CP-26 | Repair | `tests/Antiphon.Tests.Invariants -> bin-c2291-r2-fixture/` | fixture-guard | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | fixture cleanup guard passes | 1 | 3 | true |
| CP-27 | Repair | `tests/Antiphon.Agents.Pty.Tests -> bin-c2291-r2-pty/` | pty-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Pty process-spawn roster passes | 1 | 3 | true |
| CP-28 | Repair | `tests/Antiphon.SessionRunner.Tests -> bin-c2291-r2-runner/` | runner-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-2 | SessionRunner process-spawn roster passes | 1 | 3 | true |
| CP-29 | Repair | `tests/Antiphon.Server.Core.Tests -> bin-c2291-r2-byoa/` | assignment-scope | `/*/*/ByoaScopeTests/Resolve_keeps_keys_secrets_and_settings_out_of_reach_whatever_the_scopes*` | R-3 | BYOA route refusal passes | 1 | 3 | true |
| CP-23.r2 | ReceiptRepair | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-r2-final-tool/` | ownership | `/*/*/(CheckpointTaskOwnershipTests*)\|(BuildSlotClientTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointAdmissionBudgetTests*)\|(RunSchedulerTests*)/*` | V-2–V-6, R-1 | all selected classes pass | 6 | 5 | true |
| CP-24.r2 | ReceiptRepair | `tests/Antiphon.Tests -> bin-c2291-r2-final-server/` | assignment-and-pool | `/*/*/(AgentTaskAssignmentEndpointTests*)\|(AgentTaskPoolTests*)/*` | V-1, V-4–V-6, R-3 | routed assignment and warm recipient pass | 2 | 9 | true |
| CP-25.r2 | ReceiptRepair | `tests/Antiphon.Tests -> bin-c2291-r2-final-server/` | server-guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ProcessSpawnLimitTests*)/*` | R-1, R-2 | all six classes pass | 6 | 3 | true |
| CP-30 | ReceiptRepair | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-r2-final-tool/` | slot-and-interrupt-receipts | `/*/*/(CheckpointSlotExecutorTests*)\|(C1307CliCancellationTests*)/*` | V-3, V-4, R-1 | slot admission and terminal interrupt classes pass | 2 | 3 | true |
| CP-24.r3 | SlotFixtureRepair | `tests/Antiphon.Tests -> bin-c2291-r2-slot-fixture/` | assignment-and-pool | `/*/*/(AgentTaskAssignmentEndpointTests*)\|(AgentTaskPoolTests*)/*` | V-1, V-4–V-6, R-3 | routed assignment and warm recipient pass | 2 | 9 | true |
| CP-31 | ExitStatusWitnesses | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-exit-red/` | exit-status-red | `/*/*/CheckpointTaskOwnershipTests/(executor_reports_unverified_admission_without_running_a_row*)\|(report_merge_preserves_revocation_after_the_last_green_row*)` | V-3, V-4, R-1 | admission and merge assertions fail on the predecessor | 6 | 5 | true |
| CP-32 | ExitStatusRepair | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-exit-green/` | exit-status-and-receipts | `/*/*/(ReportMergerTests*)\|(ExitCodeTests*)\|(CheckpointTaskOwnershipTests*)\|(BuildSlotClientTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointSlotExecutorTests*)\|(C1307CliCancellationTests*)\|(CheckpointAdmissionBudgetTests*)\|(RunSchedulerTests*)/*` | V-2–V-6, R-1 | ownership and report contracts pass | 10 | 5 | true |
| CP-33 | ExitStatusRepair | `tests/Antiphon.Tests -> bin-c2291-exit-server/` | exit-status-server-guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ProcessSpawnLimitTests*)/*` | R-1, R-2 | all selected classes pass | 4 | 9 | true |
| CP-34 | ExitStatusRepair | `tests/Antiphon.Tests.Invariants -> bin-c2291-exit-invariants/` | exit-status-fixture-guard | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | fixture cleanup guard passes | 1 | 3 | true |
| CP-35 | ExitStatusRepair | `tests/Antiphon.E2E -> bin-c2291-exit-contract/` | endpoint-contract-impact | `/*/*/ContractSnapshotTests/*` | R-3 | HTTP snapshots pass | 1 | 5 | true |
| CP-36 | ExitStatusRepair | `tests/Antiphon.Agents.Pty.Tests -> bin-c2291-exit-pty/` | pty-spawn-impact | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Pty spawn roster passes | 1 | 3 | true |
| CP-37 | ExitStatusRepair | `tests/Antiphon.SessionRunner.Tests -> bin-c2291-exit-runner/` | runner-spawn-impact | `/*/*/ProcessSpawnLimitTests/*` | R-2 | runner spawn roster passes | 1 | 3 | true |

The scoped rows share one build per project per commit. The pool witness uses an
isolated PostgreSQL schema, the production dispatcher and queue, and the existing
fake adapter that writes the submitted UserPrompt into the transcript. The
revocation witness holds a driver and a slot until the observer sees the requeued
credential refused by the assignment service. The test synchronizes at observable
boundaries. Neither witness changes an OS-specific path.

Round 3 uses CP-31 through CP-37. Earlier rows retain their prior committed
groups and Review evidence. The invariant is that the executor's receipt
distinguishes admission refusal from revocation, and merge preserves terminal
ownership even when every selected row passed. The selections are bounded to
named classes and methods. The provisional green budget is 28 minutes including
one build per project and excluding slot wait. The added witnesses use
fixture-owned directories and in-process drivers.

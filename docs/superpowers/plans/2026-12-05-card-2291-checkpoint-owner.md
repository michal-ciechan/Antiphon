# CARD-2291 manifest checkpoint ownership

The source baseline is `62fa24cd8898b04ed0d1c05c9e1895a82d16fea5`. The
manifest starter must pin the assignment that the server resolves from the
session and credential. The detached executor must retain that pin through
task handoffs and slot admission. Slot enablement is independent of owner admission.

The client reads `GET /api/agent-tasks/current-assignment` with its delegation
credential. The read binds the task and attempt in one response. The executor
compares later responses with that same pair. The handoff fixture calls the
production endpoint after a real dispatcher handoff, and HTTP tests exercise its
registration in GitHub sign-in mode. A server activation is required for the
deployed route. The earlier client-only receipts retain their original source.

| ID | Acceptance |
|---|---|
| V-1 | After a real warm handoff, the session still carries A's launch ID and credential, A is terminal and startup pins B with slots off. |
| V-2 | A timeout, 5xx response or connection reset during assignment lookup retries within the owner budget and subsequent success pins the returned task. |
| V-3 | A silent lookup expires with an assignment-specific owner-unverified message for a warm or standing session and launches nothing. |
| V-4 | A verified terminal owner without a successor returns exit 7 owner-ended. |
| V-5 | A forged launch ID cannot authorize another task. A denied lookup launches nothing, and a verified assignment pins its own ID. |
| V-6 | A standing session with a verified assignment can start without a launch ID. Executor liveness uses the pinned ID, and tokens stay in transport headers. |
| R-1 | Check checkpoint receipt and terminal receipt behavior, including the host cleanup receipt reader. |
| R-2 | Check lane categorization, fixture cleanup, plan selections and process-spawn limiters. |
| R-3 | Inspect the assignment and liveness wire contract, absence of launch-ID authority, source evidence policy and clean merge simulation. |

Group-110 round 8b retired `starter_pins_only_the_authoritative_assignment`: its nine admission cases are now `TaskOwnerGuardTests` (`admission_*`, on the real guard with a scripted owner reader) and the starter wiring tests `a_refused_start_reports_the_owner_reason_and_creates_no_run` and `an_admitted_start_pins_the_guard_identity_in_the_request` in `CheckpointTaskOwnershipTests`. CP-1 now selects none of them; its Min of 10 describes the historical run.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Witnesses | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-red-tool/` | assignment-red | `/*/*/CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment*` | V-2–V-6 | guarded assertions red on the predecessor | 10 | 5 | true |
| CP-2 | Witnesses | `tests/Antiphon.Tests -> bin-c2291-red-server/` | handoff-red | `/*/*/AgentTaskPoolTests/a_checkpoint_starter_uses_the_new_task_after_a_warm_handoff` | V-1 | starter reports owner-ended on the predecessor | 1 | 9 | true |
| CP-3 | Repair | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-green-tool/` | assignment-and-receipts | `/*/*/(CheckpointTaskOwnershipTests*)\|(BuildSlotClientTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)/*` | V-2–V-6, R-1 | all selected classes pass | 10 | 5 | true |
| CP-4 | Repair | `tests/Antiphon.Tests -> bin-c2291-green-server/` | warm-pool | `/*/*/AgentTaskPoolTests/*` | V-1 | warm pool class passes | 1 | 9 | true |
| CP-5 | Repair | `CP-4` | cleanup-receipts | `/*/*/HostCleanupCheckpointReceiptTests/*` | R-1 | receipt class passes | 1 | 2 | true |
| CP-6 | Repair | `CP-4` | checkout-guards | `/*/*/(PlanCheckpointClassSelectionGuardTests*)\|(ProcessSpawnLimitTests*)\|(TestLaneCategoryGuardTests*)/*` | R-2 | all three guard classes pass | 3 | 3 | true |
| CP-7 | Repair | `tests/Antiphon.Tests.Invariants -> bin-c2291-green-invariants/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | fixture cleanup guard passes | 1 | 3 | true |
| CP-8 | Repair | `tests/Antiphon.SessionRunner.Tests -> bin-c2291-green-runner/` | runner-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-2 | runner spawn limiter roster passes | 1 | 3 | true |
| CP-9 | Repair | `tests/Antiphon.Agents.Pty.Tests -> bin-c2291-green-pty/` | pty-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Pty spawn limiter roster passes | 1 | 3 | true |
| CP-4.r2 | FixtureRepair | `tests/Antiphon.Tests -> bin-c2291-green-server-r2/` | warm-pool-retry | `/*/*/AgentTaskPoolTests/*` | V-1 | rerun CP-4 with the checkpoint assembly staged | 1 | 9 | true |
| CP-10 | EndpointWitnesses | `tests/Antiphon.Tests -> bin-c2291-endpoint-red/` | endpoint-red | `/*/*/AgentTaskAssignmentEndpointTests/*` | V-1, V-4–V-6 | guarded endpoint assertions fail on the predecessor | 6 | 9 | true |
| CP-11 | EndpointWitnesses | `tests/Antiphon.Server.Core.Tests -> bin-c2291-scope-red/` | scope-red | `/*/*/ByoaScopeTests/Resolve_keeps_keys_secrets_and_settings_out_of_reach_whatever_the_scopes*` | R-3 | new delegation-only route rule fails on the predecessor | 1 | 3 | true |
| CP-12 | EndpointRepair | `tests/Antiphon.Tests -> bin-c2291-endpoint-green/` | endpoint-and-handoff | `/*/*/(AgentTaskAssignmentEndpointTests*)\|(AgentTaskPoolTests*)\|(ByoaGuideTests*)/*` | V-1–V-6, R-3 | routed endpoint, handoffs and scope registry pass | 8 | 9 | true |
| CP-13 | EndpointRepair | `tests/Antiphon.Tests.Checkpoints -> bin-c2291-wire-green/` | client-and-receipts | `/*/*/(CheckpointTaskOwnershipTests*)\|(BuildSlotClientTests*)\|(CheckpointReceiptSafetyTests*)\|(CheckpointTerminalReceiptTests*)/*` | V-2–V-6, R-1 | all selected classes pass | 10 | 5 | true |
| CP-14 | EndpointRepair | `tests/Antiphon.Server.Core.Tests -> bin-c2291-scope-green/` | scope-guard | `/*/*/ByoaScopeTests/*` | R-3 | explicit BYOA refusal and scope guard pass | 1 | 3 | true |
| CP-15 | EndpointRepair | `tests/Antiphon.E2E -> bin-c2291-contract-green/` | route-contracts | `/*/*/ContractSnapshotTests/*` | R-3 | existing HTTP contract snapshots pass | 1 | 5 | true |
| CP-16 | EndpointRepair | `CP-12` | cleanup-receipts | `/*/*/HostCleanupCheckpointReceiptTests/*` | R-1 | receipt class passes | 1 | 2 | true |
| CP-17 | EndpointRepair | `CP-12` | checkout-guards | `/*/*/(PlanCheckpointClassSelectionGuardTests*)\|(ProcessSpawnLimitTests*)\|(TestLaneCategoryGuardTests*)/*` | R-2 | all three guard classes pass | 3 | 3 | true |
| CP-18 | EndpointRepair | `tests/Antiphon.Tests.Invariants -> bin-c2291-fixture-green/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | fixture cleanup guard passes | 1 | 3 | true |
| CP-19 | EndpointRepair | `tests/Antiphon.SessionRunner.Tests -> bin-c2291-runner-green/` | runner-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-2 | runner spawn limiter roster passes | 1 | 3 | true |
| CP-20 | EndpointRepair | `tests/Antiphon.Agents.Pty.Tests -> bin-c2291-pty-green/` | pty-spawn-roster | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Pty spawn limiter roster passes | 1 | 3 | true |

## Performance budget

Each selection is bounded by the classes or methods in the table. The provisional
costs include up to nine minutes for the shared server build per source group and
five for the checkpoint build. The handoff uses the existing shared migrated
PostgreSQL fixture, and the assignment matrix uses fixture-owned paths and a
synthetic HTTP transport. The matrix advances a test clock for retries.
Keep broker wait separate from wall time and retain fresh TRX, the checkpoint
report and per-test phase evidence under the default results root. CARD-2291's
red and green receipts supply the first measurements.

# CARD-2186 S1 bounded scheduled admission

Fresh-lineage round 2. Source starts at `31ba0ac96fdd369f9397361bf9d1d008f8752b7b`. The full S1 base is `b4becd6835d95625b9b7273ef34123506da539b0`. Review `b84106d6` verified the earlier [lock order and checkpoints](2026-12-07-card-2186-scheduled-admission-lock-order.md). Review `279dba42` identified the failures in the separate retry attempt.

Set a transaction-local PostgreSQL `lock_timeout` of 2 seconds before requesting the optional card-row lock, the `RoutingPins` share lock and the task-creation advisory lock, in that order. PostgreSQL applies this timeout to each lock wait. The ordinary task and conversion paths keep their existing transaction behavior. Production uses a 120-second command deadline and a connection lock timeout of zero.

The scheduler records `Refused/admission_busy` for SQLSTATE `55P03` or `40P01` when the scheduled insertion transaction completed rollback before commit started. An exception after commit starts retains `Failed` because a task may exist. The fire detail supplies the operator guidance in both `schedule get` and attention. A recurring schedule next fires at its previously computed due time.

Known limitation until S2: a one-shot occurrence that meets >2 s lock contention on RoutingPins is refused, not retried.

## Verification design

- V-1. A second PostgreSQL connection holds conflicting locks on the card row, RoutingPins and the creation advisory key in separate cases. Each automatic recurring fire observes `55P03`, completes in under 10 seconds as `Refused/admission_busy` with zero tasks, and surfaces in attention. The next due occurrence creates exactly one task after release.
- V-2. Inject `40P01` in the insertion transaction and after a real commit. The first fire refuses with zero tasks. The second records `Failed` while the committed task remains present.
- V-3. Release two real due claims together after both pass preview. With one slot available, exactly one fire delegates and one refuses with `concurrency_limit`. The winner's fire links to the only task.
- V-4. A one-shot automatic refusal consumes its due time. The CLI's schedule detail and attention identify the transient refusal and say it is safe to fire again. The next sweep has no due claim. A manual fire after release creates one task.
- V-5. Retain all 52 cases from the earlier CP-2, including the conversion deadlock, routing pins, prompt delivery, and regular admission controls. Cover the named schedule sweep, caps, endpoints, outbound conversion and routing-pin integrations.
- R-1. Run the policy, mechanical, platform and layering invariants and the impacted fixture, lane, API contract and persistence-model classes.
- R-2. Inspect the CLI rendering of the schedule fire detail, check OS witness inventory, run evidence-diff from the full S1 base, and require a clean merge-tree against fresh master.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
| --- | --- | --- | --- | --- | --- | --- | ---: | ---: |
| CP-1 | Witness commit | `tests/Antiphon.Tests -> bin-c2186-busy-red/` | admission-before-fix | `/*/Antiphon.Tests.Application/ScheduleCardActionTests/(scheduled_admission_times_out_on_a_held_lock_and_admits_the_next_occurrence*)\|(scheduled_admission_refuses_a_confirmed_deadlock_rollback*)\|(scheduled_admission_reports_failure_after_commit_started*)\|(concurrent_scheduled_fires_compete_for_the_last_slot*)\|(one_shot_admission_busy_is_visible_and_can_be_fired_manually*)` | V-1–V-4 | Four held-lock cases and the injected pre-commit deadlock fail. The cap and post-commit controls pass. | 7 | 12 |
| CP-2 | Fix | `tests/Antiphon.Tests -> bin-c2186-busy-green/` | scheduled admission | `/*/Antiphon.Tests.Application/ScheduleCardActionTests/*` | V-1–V-5 | All 59 cases pass | 59 | 13 |
| CP-3 | Fix | CP-2 | named integrations | `/*/Antiphon.Tests.Application/(ScheduleSweepTests*)\|(AgentTaskConcurrencyLimitTests*)\|(ScheduleEndpointsTests*)\|(OutboundConversionTaskTests*)\|(RoutingPinServiceTests*)\|(RoutingPinCreateTests*)\|(RoutingPinCandidateCreateTests*)/*` | V-5 | All seven classes execute and pass | 97 | 4 |
| CP-4 | Fix | CP-2 | named invariants | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-1 | All nine classes execute and pass | 78 | 3 |
| CP-5 | Fix | `tests/Antiphon.Tests.Invariants -> bin-c2186-busy-fixture/` | fixture cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-1 | Class executes and passes | 1 | 3 |
| CP-6 | Fix | `tests/Antiphon.Server.Persistence.Tests -> bin-c2186-busy-persistence/` | impacted model checks | `/*/Antiphon.Tests.Migrations/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-1 | Both classes execute and pass | 12 | 4 |
| CP-7 | Fix | `tests/Antiphon.E2E -> bin-c2186-busy-contract/` | impacted API contract | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-1 | Class executes and passes | 6 | 12 |

## Performance budget

Use the shared PostgreSQL template and clone it per case. Each held-lock witness has an 8-second cancellation token and a 10-second elapsed assertion. Both concurrent fires share a 10-second deadline. The earlier cold build was 7m17s, and the concurrent conversion witness took 9.02s with its fixture. Row estimates remain provisional. Use single-row checkpoints with the earlier 20m limit, committed source SHA and fresh per-project output. Reuse CP-2's sealed build for CP-3 and CP-4. The production assignment lookup returns HTTP 422 for the plan launcher. Retain TRX, receipts and time data under `.antiphon/checkpoints/7d105a78/`.

The named repository invariants cover policy classification and cost selection, mechanical contracts, placement guidance, layering, lane categories and fixture lifetime. Nightly and rc own the full Unit lane, derived class rosters and whole-assembly execution. SourceLanding Mutation owns deliberate controls. This plan binds zero PC IDs.

## Deferred: S2

Review `279dba42` found six blockers in the memory-only retry design. An old request might launch after a disable, delete or edit. The connection's default wait might exhaust the command deadline with no retryable SQLSTATE. Shutdown could strand a consumed one-shot claim. Serial backoff could push other schedules past their grace windows. History pruning could displace a waiting claim and its open-task link. A ScheduleChanged publish failure could erase the acknowledged task link by completing the fire again as Failed.

S2 must recover both inherited crash windows, after claim commit before dispatch and after task commit before recording `CreatedTaskId`. A durable retry starts from the fire identity, checks the current schedule revision and honors edits, resumes after shutdown, permits other schedules to proceed, and preserves the claim and open-task link through pruning.

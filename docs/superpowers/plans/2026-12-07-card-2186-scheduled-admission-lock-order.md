# CARD-2186 S1 scheduled admission lock order

Round-three base `d36303dacc2af229a7c0b84a1a89ba137c57a3f3`. Full S1 evidence base `b4becd6835d95625b9b7273ef34123506da539b0`. Review `a8665f31` identifies the availability defect.

The insertion transaction takes `RoutingPins` before the creation advisory gate whenever it needs both. The scheduled pin read and task insert share that transaction. PostgreSQL `SHARE` excludes writers even when the applicable pin would be the first row of its kind. The helper runs after the optional card lock so the card-delete cascade keeps its card-before-pins order.

| Path | Acquisition order |
| --- | --- |
| Scheduled Delegate fire | The early pin check is read-only. The insertion transaction takes the optional card row, then `RoutingPins` `SHARE`, then `antiphon.delegation.max-open-tasks`. It reads pins and inserts under those locks. This round moves the `SHARE` acquisition. |
| Outbound conversion | The enclosing transaction fences the delivery lease. Ordinary Custom routing can clear an expired pin, retaining `ROW EXCLUSIVE` on `RoutingPins`, before the creation gate. Task and delivery link commit together. |
| API and delegated creation, review gateway, pipeline handoff and SourceLanding admission | Ordinary routing resolves pins and saves any expiry before opening the insertion transaction. Card or handoff locks and the create gate follow. The handoff fallback uses the same create key. Specialists and live follow-ups skip the ordinary gate. |
| Dispatch-concurrency initialization and edits | Creation advisory key, then the separate parallel key. The settings transaction accesses dispatch-concurrency rows. |
| Dispatch, reroute, retry, and resume | Routing can lazily clear expired pins. The dispatcher claim uses its own parallel advisory key. These paths do not acquire the creation key. |
| Pin API, role-policy reads, and card deletion | Upsert, clear, and lazy expiry take pin write locks. The card delete takes the card lock before its pin cascade. The schedule save and PATCH policy checks read pins without writing them. These paths do not acquire the creation key. |

## Verification design

- V-1. The production conversion runner expires a Custom pin under a real PostgreSQL transaction. The command interceptor proves `ROW EXCLUSIVE` on `RoutingPins` and pauses the conversion before the advisory lock. A Plan fire reaches its `SHARE` request and releases the conversion. Both task IDs must be committed exactly once, the fire must be `Delegated`, and the linked outbound delivery must be `Converting` with no fallback outcome. The pre-fix witness must record PostgreSQL deadlock `40P01`.
- V-2. The scheduled class retains the four `routing_pin_applies` refusal cases, the concurrent pin commit, save and PATCH, and the retry witness observing exactly one complete `UserPrompt`.
- V-3. The scheduled class retains the cap, allowlist, pure-disable, exhausted-chain and manual Human pin controls. The named integration selection covers the ordinary create gate, schedule endpoints, real outbound worker and pin resolution.
- R-1. The two round-three `impacted-classes.json` matches cover test lane categorization and fixture cleanup. The schedule fixture uses a cloned database and its existing scratch-directory lifetime.
- R-2. Check OS branch declarations, the full S1 history with `evidence-diff`, and merge-tree against freshly fetched master. The existing Windows path comparison is outside the changed code path. The SQL change uses the same PostgreSQL behavior on every runner OS.
- V-4. Review `b84106d6` found that a confirmed rollback during scheduled admission consumed the occurrence. At repair base `31ba0ac96fdd369f9397361bf9d1d008f8752b7b`, prove the lock-release, lock-exhaustion, intervening pin and deadlock cases fail with the old fire behavior. An acknowledged rollback of the owned task insertion transaction before commit starts allows a fresh admission attempt after 2, 10 or 30 seconds. The worker keeps the same claimed fire. After four failed attempts, the completed fire and ScheduleMisfired attention carry `admission_busy`. The one-shot has no further occurrence. An injected lost acknowledgment after task commit must still produce one task and one Failed fire without a task link, with no retry.

S2 owns uncertain commit reconciliation and both crash windows, after claim commit before enqueue and after task commit before writing `CreatedTaskId`. SourceLanding Mutation owns positive controls. This plan binds zero PC IDs.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
| --- | --- | --- | --- | --- | --- | --- | --- | ---: | ---: |
| CP-1 | Historical test-only commit `a5ab3fa8a8` | `tests/Antiphon.Tests -> bin-c2186-r3-red/` | deadlock-witness | `/*/Antiphon.Tests.Application/ScheduleCardActionTests/scheduled_delegate_and_outbound_conversion_both_commit_when_an_expired_pin_is_cleared` | V-1 | 1 fails with 40P01 recorded on the failed fire | 1 | 12 |
| CP-2 | Retry repair | `tests/Antiphon.Tests -> bin-c2186-retry-green-v2/` | schedule-admission | `/*/Antiphon.Tests.Application/ScheduleCardActionTests/*` | V-1–V-4 | 57 pass | 57 | 13 |
| CP-3 | Retry repair | CP-2 | named-integration | `/*/Antiphon.Tests.Application/(AgentTaskConcurrencyLimitTests*)\|(ScheduleEndpointsTests*)\|(OutboundConversionTaskTests*)\|(RoutingPinServiceTests*)\|(RoutingPinCreateTests*)\|(RoutingPinCandidateCreateTests*)/*` | V-3 | All six named classes run and pass | 79 | 4 |
| CP-4 | Repair | CP-2 | lane-category | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | R-1 | 2 pass | 2 | 2 |
| CP-5 | Retry repair | `tests/Antiphon.Tests.Invariants -> bin-c2186-retry-fixture/` | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-1 | 1 passes | 1 | 3 |
| CP-6 | Retry test-only commit | `tests/Antiphon.Tests -> bin-c2186-retry-red/` | admission-retry-witnesses | `/*/Antiphon.Tests.Application/ScheduleCardActionTests/scheduled_admission_*` | V-4 | 4 assertion failures on old behavior and 1 lost-ack pass | 5 | 12 |
| CP-7 | Retry repair | CP-2 | schedule-sweep | `/*/Antiphon.Tests.Application/ScheduleSweepTests/*` | V-4 | ScheduleSweepTests passes | 18 | 3 |

## Performance budget

Previous runs put the main cold build near seven minutes. CP-1 observed 7m17s in MSBuild, and the new method took 9.02s including its fixture. The coordinated operations have a 10s cancellation budget after setup. The 20m cold row limit also covers restore, source sealing, host startup and teardown. Estimates are provisional, with no p95 claim. Reuse the CP-2 build for the two main-project replays and take a separate slot per row. Capture fresh TRX and phase data under `.antiphon/checkpoints/1d3ac443/`. Use direct checkpoint rows because the serving API rejects assignment lookup for the plan launcher.

Review `b84106d6` confirmed the historical CP-1 failure, the corrected deadlock witness in three fresh hosts, and the 52-case CP-2 result before the retry repair. Keep those receipts under their original tested SHAs. The retry proof uses a 100 ms local PostgreSQL lock timeout and a controlled application clock. Its two-connection cases share the schedule fixture and use a 10-second cancellation budget after setup. Store fresh repair receipts under `.antiphon/checkpoints/b328b5d2/`.

The scheduled and named integration classes provide the bounded ordinary coverage. The wider Unit lane, derived rosters, and full-assembly testing belong to nightly and rc qualification.

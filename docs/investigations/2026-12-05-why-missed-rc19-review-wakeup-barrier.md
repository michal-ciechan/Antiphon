# Why missed the rc19 Review wakeup barrier timeout

Windows qualification run `23a2b2e5` at `eff591c5fa28f1561d9a0383c4f2bbb42595a447` failed `e2e-ordinary-all-split-8` in `C488_ReviewDeliveryCrashMatrix_Batch3(queue-committed-before-wakeup)`. The supplied stack ends in the 180-second wait for the barrier file. The test had yet to kill the child or start recovery. The Windows TRX and fixture evidence were unavailable on server2, so the cause of the missing barrier remains unclassified.

## Introducing commit/card

The introducing defect commit is unknown. CARD-0494 commit `3b0b67c4a297ecbdabd85599a964597c194ac2e3` introduced the held-child crash case. The enqueue path publishes the barrier after the keyed queue insert and note link commit, before the producer's wakeup. The existing-key reconcile path saves the same durable link and reaches `queue-existing-key` instead. For example, a scan can relink a committed queue row while the creating reconcile is still saving the note. This can leave a valid link with no expected barrier, and the reported timeout alone cannot establish that the relink occurred.

The notification scanner sleeps five seconds between passes. Completion recovery sweeps at boot and then schedules its normal 15-minute backstop. The fixture's 180-second barrier wait polls the local file with no progress renewal. Its deadline has no dependency on the restarted child's recovery cadence. Host CPU load is a possible contributor and has no accompanying phase evidence for this case.

## Approving reviews

The approving review for the unclassified rc19 failure and its selection could not be established. The [prior split-8 investigation](2026-11-25-why-missed-e2e-split-8-review-delivery-crash-matrix.md) records a Linux wakeup-suppression checkpoint and Windows coverage owed for a failure at the later receipt wait. That witness does not cover a missing pre-kill barrier.

## Outside the selection

The crash case is in the `OptIn` `AgentTaskLandDeliveryE2ETests` class and requires native FakeGrok and Windows ConPTY. The other Batch3 argument is `queue-inserted-before-outbox-link`, which parks immediately after insertion while the queue lock is held. Its pass covers a different boundary, although both arguments use the same fixture. The Linux probe runs the timeout path without a browser, native runner or database and checks that the message preserves the timeout and includes the observed marker state without file contents.

## Cheapest pre-land check

- `tests/Antiphon.E2E/Fixtures/LandDeliveryFixture.Review.cs` → `/*/*/LandDeliveryFixtureProbeTests/Missing_review_wakeup_barrier_reports_pre_crash_state` on Linux.
- `tests/Antiphon.E2E/Fixtures/LandDeliveryFixture*.cs` or `tests/Antiphon.E2E/Fixtures/LandDeliveryOptions.cs` → `/*/*/AgentTaskLandDeliveryE2ETests/C488_ReviewDeliveryCrashMatrix_Batch3` on Windows qualification.

On a repeat, retain the timeout message and its named evidence directory. A working Review with no completion note calls for the child settlement and native transcript evidence. A settled Review with a missing or unlinked queue row calls for enqueue state, attempts, error code and next attempt. A linked row with a relink observation distinguishes the existing-key path. A barrier present at diagnostic time puts the marker close to the deadline. If the case reaches the barrier, the native gate still requires the unattempted Pending row before the kill and exactly one transcript-confirmed receipt on that row after restart.

## Exemption

None established. The prior split-8 wakeup race timed out at the post-restart receipt wait.

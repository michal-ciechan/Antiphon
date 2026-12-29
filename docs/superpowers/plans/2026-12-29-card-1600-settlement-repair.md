# CARD-1600 settlement lock repair after Review 24d0db54

Repair base `b623d83db5bf40e8ac7a52e638b0251f3d9494f4`. The [original plan](2026-12-29-evidence-and-capacity-lock-order.md)
owns the earlier red and Final groups. Run its Final rows and this repair's Final rows together
with analyzers enabled. Do not change the CARD-1214 implementation or rerun its historical red.

V-5 covers Check start, census reset and restricted pickup against the actual deferred reply-store save.
Use both PostgreSQL detector orders. A rollback leaves the competitor eligible. A committed
settlement must survive a stale start, reset or pickup. V-6 overlaps new wall adoption with
the fenced session holder taking the provider. Probe two different task IDs on supersede with NOWAIT.
V-7 injects a failed reset save after a successful retire, then repeats apply in a new scope
with no live client. Require a single retire, one incident, terminal rows and a consumed ticket.
R-5 checks the dispatcher note and the fetched CARD-2857 pool path by inspection and runs
the affected service and glob selections. R-1 through R-4 retain the original checks.

## Performance budget

Reuse the shared PostgreSQL template and bounded lock probe. Each case owns a clone, a task
and session (two pairs for the sort probe), in-process adapters and no CLI. The prior five
lock arguments cost 19.4s in the test body. Allow provisionally a minute for ten with cold
fixture costs separate. No timeout changes. Compare the first repair runs and the next rc
under CARD-1404. The repair and existing Final rows using the same project share a build.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---|---|---|
| CP-15 | repair-red | tests/Antiphon.Tests | overlap | `/*/*/SettlementLockOrderTests/*` | V-5, V-6, V-7 | Eight deadlocks, sort and retry failures | 10 | 9 | |
| CP-16 | final | tests/Antiphon.Tests | repair | `/*/*/(SettlementLockOrderTests*)\|(RunnerRetireServiceUnitTests*)\|(GitHubReviewPickupAdmissionTests*)/*` | V-5, V-6, V-7, R-5 | All pass | 12 | 5 | |

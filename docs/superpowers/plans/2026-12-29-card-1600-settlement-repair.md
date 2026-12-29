# CARD-1600 settlement lock repair after Review 24d0db54

Repair base `b623d83db5bf40e8ac7a52e638b0251f3d9494f4`. The [original plan](2026-12-29-evidence-and-capacity-lock-order.md)
owns the earlier red and Final groups. The combined Final table there includes CP-16 through CP-26. Run it in project groups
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

## Review 0f0498b7

Base `35793d94b4999d43a3aa703b12fb99535d7b82fc`. V-8 overlaps a child's real
completion enqueue with reset of its runner, including its parent. Pause reset
on the first session until the note waits for the task stamp. Exercise both
detector orders. Require the queue row, matching stamp and reset to commit.
Probe both reserved tasks and the fenced session with KEY SHARE NOWAIT.
V-9 checks that the acknowledged save error reports the original operation ID
and expiry. Break the state read before retirement and on a disconnected retry.
Require one retire and one successful apply. R-6 inspects the branch's new
reservations and the error mapping. Use CP-27 for red, then the combined Final
rows including CP-16 and CP-28. Allow 30 seconds of test body for five red
arguments using the shared template, existing polling bound and no CLI starts.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---|---|---|
| CP-15 | repair-red | tests/Antiphon.Tests | overlap | `/*/*/SettlementLockOrderTests/*` | V-5, V-6, V-7 | Eight deadlocks, sort and retry failures | 10 | 9 | |
| CP-27 | strength-red | tests/Antiphon.Tests | reset | `/*/*/SettlementLockOrderTests/(Reset_preserves_the_child_completion_note*)\|(Supersede_locks_both_task_ids_in_order*)\|(Failed_reset_read_leaves_the_preview_usable*)\|(Acknowledged_reset_retries_only_the_database_work*)` | V-8, V-9 | Two deadlocks, KEY SHARE refusal, lost ticket and unmapped error | 5 | 9 | |

# Why missed: the died-AppHost restart witness read its own launch pid as stale

`AppHostRestartTests.An_apphost_that_died_with_nothing_on_17202_ends_the_wait_at_once` failed in
rc/2026-12-23 attempt 13, Linux run 20261224-144043-e431 (pin `66d8be764b1712847543e94032723c8d3cf53ef2`).

restart-apphost tells this launch's pid file from the previous one by its write time
(`AppHostRestart.LaunchedPid`: equal to the stamp read before `schtasks /Run` means stale). The test's
setup writes `apphost.pid` and the fake launch rewrites it a few milliseconds later. Linux ext4 stamps
writes from the kernel's coarse clock, which moves in 4 ms ticks on server2 (two writes in one tick get
equal nanosecond stamps). When both writes landed in one tick the launch pid was never seen, the fast
"died" branch was skipped and the fake-clock wait ran its 60 s no-progress window
("AppHost did not come up within 60s"), still exit 1. Product, real ports, processes and the lock are
not involved: every platform call is the AppHostWorld fake, and a real listener on 17202 changes nothing.

Rate at the pin on server2 (load 25-30): 3 of 10 whole-project runs at `--maximum-parallel-tests 8`
(2 of 4 without a 17202 listener, 1 of 6 with one); 0 of 40 class-only runs (a cold class run leaves
more than a tick between the writes). Fixed: 0 of 6 whole-project runs.

## Introducing commit/card

introducing commit/card: b9b7aad1ddc6392b850f0520f8a8f6793131b38f (unit 31 of the remaining-ps1-to-csharp plan)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- not established from the checkout; the class was in every selection that touched AppHostRestart.

## Outside the selection

why the failing test was outside that selection (lane/category/path): it was not outside it. Unit lane,
`Unit` category, `tests/Antiphon.Tests.Scripts`. Class-scoped runs almost never hit the shared tick; only
warm whole-project runs did.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`scripts/lib/Antiphon.Nightly/AppHostRestart.cs` -> `/*/*/AppHostRestartTests/*`

The entry alone would not have caught it. The check that does is in the fixture: a test that rewrites a
file the product compares by write time sets that time explicitly, as
`AppHostRestartTaskHandoffTests.A_task_failure_with_a_live_fresh_apphost_keeps_waiting` already did.

## Exemption

none

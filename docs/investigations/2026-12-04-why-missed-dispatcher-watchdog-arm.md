# Why the rc.19 dispatcher watchdog timeout was missed

## Introducing commit and card

CARD-1519 introduced the independent admission and maintenance loops and the fixture's
two-tick setup in `339a851f82a2342d2ed54e5ddaaaab4b75c440d5`. The fixture could start
with one observed poll, reuse that count after the first tick, and count
short diagnostic timers as polls. If maintenance had yet to register its next
delay, the second virtual tick could pass before it had a timer to release.
`ArmSweepAsync` would then wait 10 real seconds for the sentinel's transcript
catch-up signal while virtual time stood still.

Git reports identical dispatcher, hosted loop, fixture, and scheduling class files at
rc.16 `70943277ed84e4fa5304ba0636aa6185e44905e3` and rc.19
`eff591c5fa28f1561d9a0383c4f2bbb42595a447`. The queue delivery target change runs
in the typing path. The sentinel stops at the watchdog's catch-up hook before
that path. The fixture uses its own service registrations. The hosted service
starts its two loops directly.

## Approving reviews

CARD-1519 Final Review `072cf35e-b63d-43df-bef8-7a406c41c6df` recorded Full
scope and ran CP-2 (3/3) and CP-4 (4/4) at
`5b4ecc581849df5dc5511d5ea82b8ef1774d5ba7`. CP-2 selected the three
`DispatcherAdmissionSchedulingTests` methods, including the shutdown test.
CP-4 selected four executions in `DispatcherSiblingInspectionSchedulingTests`.
The ordinary successful interleaving let the two-tick setup pass. [CARD-1519 checkpoint selections](../superpowers/plans/2026-10-22-card-1519-admission-delay-plan.md#checkpoint-execution-and-cost)

## Outside the selection

The CARD-1729 Final Reviews cited in the repair brief selected their direct
persistence tests. The existing shutdown test is in the `Integration` and
`Slow` categories under `tests/Antiphon.Tests/Application`. The rc.19 Windows
qualification run `23a2b2e5` reached it in group 79 and timed out before the
shutdown assertions.

The pinned Linux class passed 3/3. A probe called the pinned fixture's
`ArmSweepAsync` 20 times per shutdown mode in each condition, with one shared
PostgreSQL container per condition. The elapsed times include the sentinel
save. The loaded probe shared its two CPU cores with one busy worker per
core. These are local samples and the percentiles use nearest rank.

| Condition | Arms | Timeouts | Min | Median | p95 | Max |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Ordinary | 40 | 0 | 20.3 ms | 54.3 ms | 89.6 ms | 294.0 ms |
| CPU contended | 40 | 0 | 19.0 ms | 32.3 ms | 60.8 ms | 470.8 ms |

A controlled probe held the previous watchdog read after its query had run.
The fixture advanced its clock before maintenance rearmed. The catch-up
signal was still absent when arming timed out at 10.44 seconds. The next
five-second virtual tick reached the sentinel. This reproduces the lost-tick
mechanism on the pinned fixture. The original Windows interleaving is
unavailable from the retained evidence.

## Cheapest pre-land check

Candidate CARD-1782 selector for the direct scheduling class when its fixture changes.

`tests/Antiphon.Tests/TestHelpers/DispatcherAdmissionFixture.cs` →
`/*/Antiphon.Tests.Application/DispatcherAdmissionSchedulingTests/*`

The shutdown case now requires that the first maintenance tick reaches the
sentinel. The same start sequence serves the admission-while-maintenance-waits
and repeated-wake tests. The fixture seeds the sentinel, observes both initial
timers, and advances the clock once.

## Exemption

None.

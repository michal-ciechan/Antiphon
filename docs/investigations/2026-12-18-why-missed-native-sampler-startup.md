# Why missed the Windows sampler startup timeout

In Windows qualification `13a85b7c`, `session-runner-ordinary-all-profile-19`
failed after 33.383 s on `e7cbb2c1af0741ceab7842c8b387db7c9b4a6b85`.
Only one of four runners reported readiness. The 20 s wait for the listening
address expired before the overhead measurement began.

## Introducing commit/card

CARD-1514 introduced the 20 s wait in `4d0105ea13c0149dac1b9f8f7e4a6b2c69f0f9e2`.
`7e336b6af6fb87bf06fd2eae67760726da68b6b3` kept it while changing the test
from sequential starts to four concurrent starts.

## Approving reviews

- Review `a28cac94` (Interim, round 3) ran CP-7 on Linux. The seven cases
  included `Linux_SamplerOverheadStaysWithinBudget` and excluded Windows CP-8.
- Integration Review `c7a30141` (Clean, scope label absent in its report)
  ran CP-1, CP-2, CP-3, CP-7 and CP-M1 on Linux. Its report explicitly
  deferred Windows CP-8. Both reviews preceded the concurrent-start change.
  I found no review receipt for that later commit.

## Outside the selection

The Windows method in `C1514HostLoadNativeOverheadTests` is Integration and
Slow. Linux skips it. Even Windows runs `10c0fae6` and `691dca88` passed in
112.825 and 113.474 s with all startups under 2.5 s. The isolated Windows
method took 113.817 s on the failing pin. Limiting just its four child
runners to a shared 1% of the host CPU for up to 35 s reproduced the same
readiness timeout in 20.414 s. The original TRX cannot establish precisely
what delayed the three missing children.

## Cheapest pre-land check

`tests/Antiphon.SessionRunner.Tests/C1514HostLoadNativeOverheadTests.cs` -> `/*/*/C1514HostLoadNativeOverheadTests/*`

On Windows, isolate the method and constrain startup as above when changing
runner concurrency. Compare startup times and budgets in the next three
Windows qualification TRXs under CARD-1514. The 5 s minimum is provisional
at twice the 2.491 s maximum from four starts in `691dca88`. The 60 s
combined startup ceiling leaves the existing 230 s watchdog room for
20 s warmup, 120 s measurement, two 1 s settles, 3 s HTTP and two 10 s exits.

## Exemption

None. The [previous sampler failure](2026-11-10-why-missed-sr%20profile16%20C1514%20sampler%20overhead.md)
concerned the CPU clock during measurement.

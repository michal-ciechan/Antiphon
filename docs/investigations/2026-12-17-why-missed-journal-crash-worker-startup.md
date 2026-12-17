# Why missed for the first-save journal crash worker

Windows qualification run `13a85b7c`, group 119, reported `TaskCanceledException` at
30.2 seconds on pin `e7cbb2c1af0741ceab7842c8b387db7c9b4a6b85`. The original Windows
TRX was unavailable from server2. An exact-filter checkpoint at the pin reproduced
five cancellations in the worker readiness poll, with serial elapsed times of
30.447, 30.233, 30.173, 30.237 and 30.167 seconds. The timeout censors the completion
times. The checkpoint repeat build also expands discovery in the child, so this
sample shows sensitivity to extra discovery work and cannot size a Windows deadline.

## Introducing commit and card

CARD-0452 commit `ecf9ea460ef3934033fcae2f2530c63a0ebc9a9f` introduced the
first-save crash witness. Its 30-second readiness budget starts before the child
discovers `Antiphon.Tests` and reaches the assembly hook that dispatches the worker.
The fixture can therefore time out before observing the journal's pre-replace barrier.

## Approving reviews

The available CARD-0452 plan specifies the crash witness. The approving review and
its executed selection could not be verified from the available records. A later
Windows qualification recorded a 24.6-second pass for this method.
[Run 231f573c group 117](2026-11-09-run-231f573c-repository-mutation-lease-windows-failure.md#neighbouring-tests-in-the-chunk)

## Selection gap

The method is in the `Integration` and `Slow` categories in
`tests/Antiphon.Tests/Infrastructure/RepositoryChildRecoveryTests.cs`. A Unit
selection excludes it. A normal pass can miss how much discovery cost falls inside
the fixture's readiness deadline on a loaded qualification host.

## Cheapest pre-land check

Map `tests/Antiphon.Tests/TestHelpers/RepositoryJournalCrashWorker.cs` and
`tests/Antiphon.Tests/Infrastructure/RepositoryChildRecoveryTests.cs` to
`/*/*/RepositoryChildRecoveryTests/*`. To investigate startup time, narrow that
selection to `C452_R3_FirstSaveCrashLeavesNoAdmissionFence` and retain per-case
Windows timing from qualification.

## Exemption

None. The group-117 write-up above describes a constructor reflection failure in a
different worker.

# Why missed the restart scan idle timeout

## Introducing commit/card

Commit `e7ee195056e029db520bf1e44e0115611f723d47` introduced the fixed eight-second
wall cap for the CARD-0716 restart test. It landed from Custom task `fdc0ad84`,
commit `c9282d04a4755060130a334df70551321283b8a9`. The previous three-second queue
budget had expired under load. The replacement doubled a 3.589s maximum and rounded
up. `LoadTimeoutWait` starts the supplied wall timer verbatim. The unadvanced
queue clock prevents only the inner timeout.

## Approving reviews

The retained Custom report hands off directly to Merge. No approving Full or
Interim Review or corresponding selection was identified. The author ran the
reattach method ten times under eight CPU burners and the two-method
`PhoneHomeRestartResumeTests` class. All passed.

## Outside the selection

The Integration method in
`tests/Antiphon.Tests/Application/PhoneHomeRestartResumeTests.cs` was covered.
The earlier runs missed the contention that makes the resume outlast eight
seconds. In Linux run `20261222-020625-d6c9` on
`8c4df9bedbc485830e44d2f3047fd0f350afadb2`, 397 of 398 tests in
`CP-merge-subset-tests` passed. The method took 34.886s, with 47 test intervals
still overlapping 30s after it began. That TRX has no separate idle duration.

Debug `6a974e77` ran one leased test host at a time on Linux. To isolate CPU
contention, the host and one busy loop shared CPU 17, with the host at nice +7
and `DOTNET_PROCESSOR_COUNT=4`. The loop started after the harness creation
span ended. Both isolated runs failed at the original pin (24.054s and 22.803s).
The class reproduced once in two runs (17.450s pass and 21.117s failure).
The three failures had pool hits below 1ms and resume spans of 9.040s, 9.172s
and 8.515s. Teardown had already begun when these spans ended.

At `79fd38f104ac6bf5757f9b6a45ed66bf1ca785c5`, the instrumented single and class
runs measured 3.344s and 2.631s for the scan, 8.007s and 8.005s until timeout,
and 8.408s and 8.257s in the overlapping resume. The queue registers the task
before the scan returns and awaits pending tasks under a snapshot taken with
the queue lock. There is no transient idle event to miss. Fixture creation
finishes before the timer starts.

The provisional test budget uses twice the observed roughly three-to-one
resume-to-scan ratio, bounded between 8s and 20s. The ceiling rounds up twice
the longest observed resume. These small, teardown-affected samples do not
establish a p95. For CARD-1404, collect the next 20 loaded
`restart scan idle` spans with their `scanMs` and `wallCapMs` tags and compare
the completed wait p95 with the cap. The generic timer and product are unchanged.

## Cheapest pre-land check

`tests/Antiphon.Tests/TestHelpers/LoadTimeoutBounds.cs` -> `/*/*/LoadTimeoutBoundWitnessTests/*`

The fake clock exercises a resume that finishes after eight seconds and a
missing completion at the upper bound without CPU burners or an actual timeout.

## Exemption

None.

# Why the landing boundary test missed a PostgreSQL login stall

Windows rc run `8d38f36d`, group `antiphon/ordinary-all-group-12`, failed three
`C448_V10_EachAcknowledgedBoundaryRechecksSource` cases in 26–27 seconds at
`7501a3243271c5f54ef7e415ed87eef1f628a957`. The reported stream read timeout
fits a stalled connection open. The original Windows connection trace was
unavailable to Debug d6852a20, so the cause of the host stall remains unknown.

Each case owns a database clone. At the two metadata boundaries the protocol
has committed and released the task lock, but EF still has the connection checked out in
`TransactionCommittedAsync`. The writer opens another connection to read
`AgentTasks` by ID. In the advance case refusal settlement holds the task lock.
The journal uses a fresh scope to read `WorktreeCleanupAttempts` by operation
and request. Neither read needs a row held by the other connection.

## Reproduction and repair

Ten Linux runs at the pin with eight parallel tests passed 1,020 cases. The
900 boundary cases took 1.80 s median and 13.17 s p95. A diagnostic listener
recorded the two backend IDs, the first transaction's state and the absence
of blockers in the three clones. It then delayed just those second logins
with PostgreSQL startup option `-c post_auth_delay=31` after all 119 clones
had started. During cloning the setting alone produced shorter delays.

All three failed in `NpgsqlConnector.Open` 15.02–15.05 s after the listener
released the opens, before EF sent either query. EF's elapsed duration
includes the time spent waiting for the other clones. The other 99 passed.
The same failure sites and exception chain appeared as on Windows.

Only the boundary matrix opts into a 45 s connection timeout, allowing a
30 s startup stall plus the usual 15 s open budget. The 30 s command timeout,
single attempt, separate contexts and assertions stay intact. The open budget
is provisional for CARD-1514. Check the next Windows group for
`[db-failure] connection-open` versus `[db-failure] command` before revisiting it.

## Introducing commit/card

No product regression was identified. The controlled test dates to
`c98dc9fc72c8571691a83753a9b0bc49eee72e35` (CARD-0475).

## Approving reviews

No introducing change was established, so there is no attributable Full or
Interim Review or associated test selection.

## Outside the selection

The Integration class in `tests/Antiphon.Tests/Application` passed even when
selected directly under load. Ordinary selection does not delay database
logins during the post-commit callback or terminal settlement.

## Cheapest pre-land check

`tests/Antiphon.Tests.Support/TestHelpers/LandingProtocolHarness.cs` →
`/*/*/AgentTaskLandBoundaryControlledTests/*` in `Antiphon.Tests`.

## Exemption

None. [Profile 413](2026-11-18-why-missed-profile-413.md) investigated an
unconfirmed first connection failure during seeding.

# Why the phone-home absence test could fail before its locked read

## Introducing commit/card

CARD-1153 commit `6d6c82f6c5bf6db9a99fa50ff0445d2a35efc1aa` moved the store-change
case to the remote fixture introduced in `1fca4d6ec5c9e0ce2252c5a4ebdfd20ebfd28411`.
The routed client used system time for the five-second exchange even with a test
clock on the connection. The fixture shifted the runner's epoch but kept real time
running. The test, fixture and absence exchange were unchanged between cuts 7 and 8.

## Approving reviews

The [S4 repair](../superpowers/plans/2026-10-09-card-1153-s4-monotonic-age-repair.md)
identifies Final Review `a9d35067` and its finding about certificate age under lock.
The checkout does not establish the approving review's scope or executed filter.

## Outside the selection

The [S4 design](../superpowers/plans/2026-10-08-card-1153-test-design.md) selected
the Integration method with all three arguments in CP-20 at parallelism 1. The
[store mutation](../superpowers/plans/2026-10-08-card-1153-s4-code-evidence.md)
exercised revalidation after preparation. Neither required a delayed prepare reply.
The assertion discarded the refusal reason.

In Debug `d47bcfdf`, the method passed serially and the class passed at parallelism 8.
Holding the real prepare reply for six seconds failed only the remote case with
`absence_evidence_deadline` at `f91b86fe46ce39d004c3684437010feaf029ddc6`.
The same delay passed at `86b2f2d9dbc5039887418d5bf739b8aba654c633` with the
client and runner sharing a fake clock. The cut's console and archive were absent
from the reused mirror, so its precise refusal remains unconfirmed.

## Cheapest pre-land check

`server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs` ->
`/*/*/DelegationDispatchRecoveryBoundaryTests/C1153_Final_certificate_is_revalidated_under_lock`

The fixture now uses a fixed epoch far from system time. A client that switches back
to system time issues a stale request, exposing the mismatch without a sleep.

## Exemption

None.

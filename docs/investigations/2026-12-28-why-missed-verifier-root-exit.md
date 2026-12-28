# Why a held journal admitted preflight after verifier exit

Windows release run `8d38f36d`, group `antiphon/ordinary-all-group-80`, failed at
`7501a3243271c5f54ef7e415ed87eef1f628a957`. A scoped fetch could change the
shared repository while a verifier descendant still had an output pipe open.
The execution lock and verification window continued to exclude ordinary lands.

## Introducing commit/card

CARD-2799 and CARD-2784 S1 landed as `a7278bda0bcafb882a8ede32cbaa2d4f5b94b9e2`
from `ad638401a5036c1f2d5dffed7f62b9e07718d188`. In `FirstFencingAsync`,
`ObserveAsync` replaced the process identity check. A held journal lock answers
true even when only the owner draining output remains. Recovery needs that
answer to retain the journal. The CARD-1379 preflight exception also needs
positive evidence that the recorded verifier root is still running.

## Approving reviews

I found no approving Full review in the card's task records. Review
`d2199bf5-a607-44f2-98d1-78bde608d237` reported **Found**, round 1, ordinary
scope **Interim**, on `9375841e44e5140826d8cb57ba6b542e1c60b060`. It ran the
[S1 plan](../superpowers/plans/2026-12-27-container-recovery.md#checkpoints)
CP-2 through CP-7 on Linux, extra journal callers CP-11 through CP-15,
guidance and layering guards and the invariants project. CP-2 selected
`LandVerificationWindowTests*` alongside the journal, recovery, fence and
lease classes. The two failures were in `AgentTaskLandHalfResetTests`.

Debug `6901e44f` reran the repaired recovery command, half-reset, retention,
lease, recovery and invariant classes on Linux. Merge `22a4b09d` published
the batch at `65bdf5ec24112d3d9f7af4a47dd0cd868603c218`. The CARD-2799
closure deferred Windows coverage to the release run.

## Outside the selection

The Windows-only Integration case in
`tests/Antiphon.Tests/Infrastructure/LandVerificationWindowNativeTests.cs`
was assigned to S2 with CP-9. The S1 filter missed that class. The portable
test checked the live child and the completed join, skipping the interval
between root exit and journal removal. The native case already awaited
`WaitForExitAsync` and proved the descendant was alive with verification
incomplete before it attempted the fetch.

## Cheapest pre-land check

`server/Infrastructure/Git/RepositoryChildJournal.cs` → `/*/*/LandVerificationWindowTests/*`

The existing portable test now withholds the observer's join notification,
waits for the real root to exit and repeats the same fetch. This uses the
same child and adds one preflight, with no sleep. It reproduced the erroneous
`OwnedLease` on Linux at `ca258f57e199332c4817467d48e8d5421bafab92`.
Keep the Windows case for real stdout and stderr inheritance.

## Exemption

None.

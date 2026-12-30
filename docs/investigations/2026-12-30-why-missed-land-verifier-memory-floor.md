# Why the Windows Land receipt wait expired under memory pressure

## Introducing commit and card

The two pins share this dependency. CARD-0589 introduced the runner's 6,144 MB
floor in `dd74d8762bc3425e02ffdb8801a322d394364adb` and verifier slot admission
in `bb7eebd7fd9e7c70f99fc5456343c1d3b20a6b6e`. The C467 fixture starts its own
runner, whose Windows probe still reads the desktop's available physical memory.
Commit `1470340559889c2985ea722173181ea25c51b47c` bounded the fixture's
verification heartbeats at 300 seconds.

In Windows run `0f06bca6`, group `e2e-ordinary-all-split-1`, the runner returned
24 HTTP 409s from 13:59:04 to 14:04:49 UTC. The gate logged `memory_floor` at
position one each minute. All 70 independent desktop samples during the wait
were below the floor (4,737–5,677 MB available). The last heartbeat at 290.3 s
left 66 Git and 30 verifier records. The 60 s quiet deadline expired before
any build or push. Only the LandAged warning reached the caller.

## Approving reviews

No new approval introduced the pressure. The historical CARD-0589 Review
`3b42ea58` reported Full on `28151cecc9ea92a1dfa9d475e4df9d72e1d5d85c`.
It ran CP-2 through CP-9, including CP-5 (56/60, four boundary failures).
It returned to Code after a conflict, so this does not establish final approval.
No approving review for the fixture budget was identified.

## Outside the selection

The Windows OptIn case in `tests/Antiphon.E2E/AgentTaskLandDeliveryE2ETests.cs`
was outside the broker and verifier checkpoints. Run `7f2a7313` exercised the
same landed case with a zero-second slot wait and a 6.1 s verification.
The already-present case bypasses verification. Only the Land fixture now sets
the child runner's memory floor to zero. Lease admission, CPU limits and the
receipt deadline stay in place.

## Cheapest pre-land check

`tests/Antiphon.E2E/Fixtures/IsolatedSessionRunner.cs` → `/*/*/AgentTaskLandDeliveryE2ETests/C467_V29_RealOutcomeProducerMatrix_Batch1`
on Windows. A normal run alone cannot force low memory. A high inherited test
runner floor can exercise the child override without exhausting the machine.

## Exemption

None. The reported Batch2 residue-cleanup failure shares this cause.

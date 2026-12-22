# Why the C599 fixture outgrew its ledger window

## Introducing commit/card

The [project split, step 5o](../superpowers/plans/2026-12-15-smaller-builds-project-split.md#step-5o--channel-ingress-and-agent-messaging)
added Channels in `8835ac74635e8771a375740ecb63651fdbd794d1`. This raised the
CARD-0599 fixture from 77 to 79 native chunks. The fixture in
`1742d403ffccaef5fb87eaee6c8a311227cbf913` advanced a single clock by one minute
per chunk from 08:31 UTC. Chunk 79 ended at 09:50:30, after the 09:50 ledger end.
Distillation added two more chunks in `2998af29f3e269d48cde02582ea316469f8e3279`.

## Approving reviews

The commit and plan identify no approving Review. None of the 88 Review outcomes
from 2026-12-20 00:00 through 2026-12-22 14:43 UTC identified the Channels
commit or split. Review scope and executed Review filters remain unverified.
Step 5o records two passes of 151 cases in `Antiphon.Server.Channels.Tests`
with checkpoint filter `/*/*/*/*`.

## Outside the selection

The Integration class `tests/Antiphon.Tests/Scripts/ReleaseGateAuthorityContractTests.cs`
stayed in the original assembly. Comparing discovery counts across assemblies
could not exercise publication against the expanded policy.

Windows Impact run `23091e6c`, group 125, failed the publication row of
`C599B_AllChunks`. The Linux class run at the same pin
`48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff` reproduced the row and reported
`chunk-timestamps` for `server-channels-002`, `server-distillation-001` and
`server-distillation-002`. Starting each suite on the same synthetic timeline
keeps its two or three sequential chunks within the original run window.

## Cheapest pre-land check

`tests/test-execution-policy.json` or `tests/Antiphon.Tests/Scripts/ReleaseGateFixture.cs`
-> `/*/Antiphon.Tests.Scripts/ReleaseGateAuthorityContractTests/*` in `Antiphon.Tests`.
The live-policy method is `C599B_AllChunks`.

## Exemption

None.

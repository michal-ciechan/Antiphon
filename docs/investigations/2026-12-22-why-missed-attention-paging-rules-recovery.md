# Why missed — rules recovery during attention paging

Windows Impact run `23091e6c` at `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`
passed 65 of 66 cases in `server-hosting-all`. The attention walk returned
1,004 IDs for 1,003 distinct messages. Both arguments passed alone on Linux
at that pin.

## Introducing commit/card

CARD-1943 commit `66133c5e9c3ed94daa1985ddb5e3862d33d2f42e` added the
page walk and the generation-change case to the same HTTP fixture.
`ecf8d7af5ffb25a4824d908fb3ef00da172cbb1d` split the two listing cases.
`9265201dec8382bab9139589c380d2e669e89036` moved the class into Hosting.

## Approving reviews

Final Review `484dd12d-e80d-4b7f-b099-511b47724f72` (Full, round 1, clean)
ran the whole `SessionQueueAbandonTests` class in `Antiphon.Tests` on the
combined tree (22/22) and again with five guard classes on the reviewed tip
(75/75). The review record at `a0dc5a3e136cbb5cf101052ae4d6a3712b23e97b`
lists CP-2, CP-3, CP-4, CP-6 and CP-8 through CP-12. It records
`reviewedSourceClean=false` for those build-slot runs.

## Outside the selection

Both Integration cases were selected. Their execution order, random session
IDs and the five-second recovery tick determined whether they interfered.
`NotInParallel("MessageQueue")` serializes tests while the shared host keeps
running. The generation-change case leaves a running Grok session with a
new generation and no matching launch row. The recovery worker creates that
row and sends it. During confirmation it qualifies for the global parked feed.

Linux diagnostic `5a2ebaa2ae13b0d7de4cf9848563cb1625594e4e` placed the bulk
session last, exercised the generation change after page one and waited for
the real worker's input on the fake adapter. Sequence 2 in the earlier session
was a Sent rules row with a null verdict. Offset 100 then included the last
ID of page one again. The distinct count passed and the original total failed
at 1,004. The queue case passed.

[CARD-1943](2026-11-15-why-missed-card-1943.md) specifies live offsets.
Removing the periodic worker only in `AbandonWebAppFactory` leaves explicit
reconciliation in the tests and keeps the input to the walk stable. The
diagnostic schedule and wait are removed. All paging assertions remain.

## Cheapest pre-land check

`tests/Antiphon.Server.Hosting.Tests/Api/SessionQueueAbandonTests.cs` -> `/*/*/(SessionQueueAbandonTests*)/*`

`scripts/antiphon impacted-classes --path tests/Antiphon.Server.Hosting.Tests/Api/SessionQueueAbandonTests.cs --json`
already selects that filter in `tests/Antiphon.Server.Hosting.Tests`.

## Exemption

None. The earlier CARD-1943 note covers missing paging coverage.

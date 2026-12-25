# Why missed: S1 replay required an off-branch commit

Windows qualification run `13a85b7c`, group 136, failed
`DerivedImpactIndexTests.s1_replay_matches_declaration_and_index_edges` at
`e7cbb2c1af0741ceab7842c8b387db7c9b4a6b85`. The selector returned exit 2
when Git could not resolve replay row 12's range.

## Introducing commit and card

CARD-1820 introduced the historical replay in
`44e2ccdf4271cb980243088df8cd2540c816c1aa`. Row 12 named
`1d3c34ff062f6cebcffa60110baaa8dc09e3b4b4`. The shared runner mirror
has the object, but neither the rc pin nor master has it in its history.
An isolated object store populated from the rc pin reproduced the
missing revision.

## Approving review and selection

Full Review `dfefd8e0-ee3d-4095-960b-da6237834b44` approved
`cb931f0890126ee1327eb2fc9fe29103e3667fe4`. Its CP-1 filter
`/*/*/(DerivedImpactIndexTests*)|(ImpactedClassesSelectorTests*)/*`
passed 64 tests on Linux. The Review describes the replay method in its
results. [Recorded Review selection](2026-11-10-why-missed-post-land-raw-string-census-g131.md#approving-reviews)

## Coverage gap

CP-1 included the Unit class containing the test. It ran with the
historical objects available. The missing condition was a release
checkout whose history omitted the task-branch commit.

## Cheapest pre-land check

`tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs` or
`tests/fixtures/s1-impact-replay.json` →
`/*/*/DerivedImpactIndexTests/s1_replay_matches_declaration_and_index_edges`.
The fixture builds its own ranges and reuses the checked-out selector inputs.

## Exemption

None.

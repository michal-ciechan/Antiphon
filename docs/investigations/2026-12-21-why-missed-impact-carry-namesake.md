# The restart fixture treated namesakes as identical

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`fd3238c1dd355e046d2e70a608ee0e824470e4e1` (CARD-2607) required an exact class set for a restarted chunk to inherit a pass.

## Approving reviews

`ec01e3c4` ran Full on server2 and returned Found. [CP-1 and CP-2](../superpowers/plans/2026-12-18-card-2607-impact-publication-plan.md) ran C2607ImpactReleaseTests and RcImpactSelectionTests. No later approval was verified.

## Outside the selection

`antiphon-scripts-all` failed in QualificationRestartTests in the separate scripts test project. Its renamed group also changed the namespace. The fixture now proves both outcomes. A different id with the original full class can carry. A namesake in another namespace must run.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/RcImpactSelection.cs` → `/*/*/QualificationRestartTests/*`

## Exemption

None.

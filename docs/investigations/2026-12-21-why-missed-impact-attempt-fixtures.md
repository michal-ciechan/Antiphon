# The selected build fixtures did not bind their Impact inputs

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`fd3238c1dd355e046d2e70a608ee0e824470e4e1` (CARD-2607) bound Impact scope and selection bytes to the launch attempt.

## Approving reviews

`ec01e3c4` ran Full on server2 and returned Found. [CP-1 and CP-2](../superpowers/plans/2026-12-18-card-2607-impact-publication-plan.md) selected C2607ImpactReleaseTests and RcImpactSelectionTests. CP-3 through CP-6 exercised classification, lanes, golden outputs, cleanup and evidence. A later approving review could not be established.

## Outside the selection

`antiphon-ordinary-all-group-118` and `antiphon-ordinary-all-group-132` covered four cases using the older NightlyTestsRunTests fixture. The attempt refused before the intended build or missing-root check. Supply the retained selection and its digest in the shared fixture and use an actual class selection to leave the second suite unselected. Keep the client step and preparation-root assertions.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/ReleaseSelectionAttempt.cs` → `/*/*/(SourceRevisionStampContractTests*)|(NightlyPrerequisiteTests*)/*`

## Exemption

None.

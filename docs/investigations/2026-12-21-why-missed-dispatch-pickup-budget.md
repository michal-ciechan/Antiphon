# First pickup tick reached an absent tracker service

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`4f782ccb91f0d10169858a7d01ab80c41ed36d29` added a first-tick GitHub pickup before tracker sync.

## Approving reviews

`3091b243` approved Full on server2. [Pickup admission CP-3 and CP-4](../superpowers/plans/2026-12-17-card-0000-github-review-issue-pickup-plan.md) ran GitHubReviewPickupAdmissionTests, five cases each.

## Outside the selection

`antiphon-ordinary-all-group-107` lost both Unit budget checks at the first tick. Their deliberately absent tracker service was protected from tracker sync but was still due for pickup. The harness now marks that independent clock as just attempted and keeps the dispatch assertions.

## Cheapest pre-land check

`server/Application/Services/OrchestratorService.cs` → `/*/*/OrchestratorDispatchBudgetTests/*`

## Exemption

None.

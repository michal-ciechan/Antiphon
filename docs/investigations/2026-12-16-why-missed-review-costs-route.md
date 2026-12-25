# Why the review cost route failed the documentation check

In run `691dca88`, group 99, the feature API table used the allowed values in the path where the server registers `{view}`. The route test compares method and path literally. It checks the feature table before the operator guide, where three paths also included query strings.

## Introducing commit/card

- `bab3d07f043f14a20f795305761292df39efbd05` (GitHub #276) added the cost route and both tables' view lists.
- `28c9658605e68f1c532e571e138a730a234b793d` (GitHub #274) added query strings to the context map GET and DELETE paths in the operator guide.

## Approving reviews

Neither commit identifies an approving review. Its scope and actual test selection could not be verified from the checkout.

## Outside the selection

The managed Integration class in `tests/Antiphon.Tests/Application/ReviewEngineRouteDocumentationTests.cs` compares the registered endpoints with rendered Markdown. Neither change touched that class. At the RC pin, `scripts/antiphon impacted-classes --path docs/features/012-review-engine/api.md,docs/ops-http.md,server/Api/Endpoints/ReviewCostEndpoints.cs,server/Api/Endpoints/ReviewContextMapEndpoints.cs --json` omitted it.

## Cheapest pre-land check

- `docs/features/012-review-engine/api.md` → `/*/*/ReviewEngineRouteDocumentationTests/*`
- `docs/ops-http.md` → `/*/*/ReviewEngineRouteDocumentationTests/*`

## Exemption

None. The [activation route case](2026-12-14-why-missed-review-eval-activation-route.md) lacked a method/path row. Here the rows existed but used example URLs or value lists in the path column.

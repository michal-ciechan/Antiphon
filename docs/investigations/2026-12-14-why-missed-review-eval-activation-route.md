# Why missed: review eval activation route

rc29 qualification run daa6eec6 failed `ReviewEngineRouteDocumentationTests.Api_maps_match_the_registered_review_engine_routes`. `GET /api/review-evals/activation` is registered and listed in `docs/antiphon-api.md`. The feature API's main route table does not list it. The grant table row is one combined cell, which that test skips.

## Introducing commit/card

introducing commit/card: 8457b1e98ac70ed875796ab6013204f38c8e9e6c (CARD-2183)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- The commit message names no review task. The desktop triage file is not on this runner, so the approving review's scope and selection were not verified here.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Linux, Unit, `tests/Antiphon.Tests/Application/ReviewEngineRouteDocumentationTests.cs`

The introducing commit edits `ReviewActivationEvalTests` and adds the route to the grant table in `docs/features/012-review-engine/api.md` plus a parseable row in `docs/antiphon-api.md`. The route-documentation class reads the main method/path table in both documents. That class is not in the activation-eval test file the commit changes.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`docs/features/012-review-engine/api.md` -> `/*/*/ReviewEngineRouteDocumentationTests/*`

## Exemption

none

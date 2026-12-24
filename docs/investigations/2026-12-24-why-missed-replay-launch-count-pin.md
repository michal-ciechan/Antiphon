# Why missed: the failed-first replay's pinned launch count

rc qualification run 0c6601c5 (candidate rc-2026-12-23-66d8be764b17), Impact group 121:
`RcFailedFirstPlannerTests.GlobalReplayPriority`, row `FF GlobalReplayPriority.replay`: `nodes=19012 chunks=145`, pinned
at 151. Linux reproduces it. The same pin sat in `RcFailureHistoryTests.EvidenceUnion` (Antiphon.Tests.Scripts), red at the
pin on Linux and not yet run in 0c6601c5; it is fixed in the same change.

The replay plans the frozen 19,012-node listing (scripts/fixtures/nightly/c1410-antiphon-listing.txt) under the live Windows
rc exclusions. With the policy and cost files of 0effef4d04 (the last 151) the count is still 145, so the planner moved it,
not the policy. Both rows now check the rule through `FailedFirstDispatchCases.ReplayLaunchesKeptNodesOnce`: every node the
exclusions keep is launched exactly once and no excluded node is launched. C1514LandingSplitBudgetTests keeps the one pinned
launch count.

## Introducing commit/card

introducing commit/card: 7202672e93039dd70601c1565520f72f81e50172 (perf(nightly): launch a partly excluded class's
surviving methods together; no card)

It joins a partly excluded class's surviving one-method launches into one method-group launch (-6 here). Its message
records the C1410 repin (155 to 149) but not the two copies of the 151 pin.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- no Antiphon Review record in the tree; the commit's own verification ran NightlyTestsPlanTests, NightlyCoreGoldenTests,
  ReleaseGatePlatformTests, C1514LandingSplitBudgetTests, RcImpactSelectionTests and other planner readers (122 tests).

## Outside the selection

why the failing test was outside that selection (lane/category/path): Integration category,
tests/Antiphon.Tests/Scripts/RcFailedFirstPlannerTests.cs and tests/Antiphon.Tests.Scripts/Scripts/RcFailureHistoryTests.cs.
They reach the planner through `FailedFirstDispatchCases.Replay` rather than by name, so a search for the C1410 count or the
planner class does not find them; `git grep c1410-antiphon-listing -- tests` does.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/LaunchPlanner.cs` -> `/*/*/(RcFailedFirstPlannerTests*)|(RcFailureHistoryTests*)/(GlobalReplayPriority*)|(EvidenceUnion*)`

## Exemption

none

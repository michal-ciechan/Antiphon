# Why the rc24 source-pin failure was missed

## Introducing commit/card

GitHub #182, commit `7bc7bca72d0b0c14f217ad2f1fe430d1231469c6`, registered the vendored `grill-with-ui` source with `ReviewSourceWatcher`. The `ReviewEndToEndApiTests` host inherited the registration. Its scripted code host had comparisons for `prompts-a` and `prompts-b`. When the watcher also checked `grill-with-ui`, the fake returned `Not Found`, which the watcher reported as `error`.

## Approving reviews

The introducing commit lists `CardGrillUpstreamWatchTests` among its checks. I found no approving Review record or executed selection for that commit in the scoped task records. The commit's list identifies the feature's intended coverage.

## Outside the selection

`ReviewEndToEndApiTests.A_moved_source_is_accepted_or_rejected_and_the_decisions_are_kept` belongs to the ordinary Integration lane in `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.SourcePins.cs`. The dedicated card-grill watch test scripts the new upstream in its own service collection. The older HTTP fixture inherits the production provider and exposes the extra row to its assertion that every source reports `moved`. Windows rc24 group 123 and the exact Linux method at the rc24 pin both reproduced the mismatch.

## Cheapest pre-land check

`server/Application/Review/ReviewSourceWatcher*.cs` -> `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/*`

## Exemption

None.

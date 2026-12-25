# Why missed: post-land owner result read on Windows

One committed note per new rc-chunk cause. The Windows release run e9008ad2 group 114
failed `Two_processes_publish_exactly_one_owner` while reading `right.result`.
Owner: [why-missed write-up](../orchestration-loop.md#why-missed-write-up-card-1781).

## Introducing commit/card

introducing commit/card: `565d2239a26144b748cd846aa14954b679b23959` (the two-process witness after CARD-1784)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- `8b13571f`, scope Full, selection `/*/*/PostLandEarlyWarningTests/Two_processes_publish_exactly_one_owner` and `/*/*/PostLandEarlyWarningTests/*` on `8b077d0fee254d9b8b6e5f57be2f5dbd3727e05d` (Linux). That tip has the same `File.ReadAllTextAsync(rightResult)` call. Windows was not executed (advisory A-2).

## Outside the selection

why the failing test was outside that selection (lane/category/path): it was inside the selection. The method is Unit. Linux `flock` maps every share other than `FileShare.None` to one shared lock, so a `FileShare.Read` read does not throw while a writer that shares read still has the file. The Windows run is the first place that open can fail.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`tests/Antiphon.Tests/Scripts/PostLandEarlyWarningTests.cs` -> `/*/*/PostLandEarlyWarningTests/Result_read_rejects_an_exclusive_holder_and_shares_a_writer`

The writer arm of that method is the Windows check. The 24-trial method remains the exactly-one-owner witness.

## Exemption

none. The earlier lock note is a different cause: two publishers of an absent `lock.json`. [Earlier lock note](2026-11-22-why-missed-post-land-lock-test-flake.md).

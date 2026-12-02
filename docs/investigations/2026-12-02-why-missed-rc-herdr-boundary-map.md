# Why the RC boundary map missed Herdr

## Introducing commit/card

Herdr/Codex extraction slice 6, `7106184af8544d484e56d03d347b078ce87e379a`, added `Herdr` to the `Host` and `Application` edges in `tests/Antiphon.Tests/Layering/layers.txt` and declared its dependencies on `Core` and `Persistence`. The RC boundary reader still accepted seven server layers. On Windows restart run `c9402bd1` at `1732062b9db6cf33b3421e1e7ea5115f6fb3d4b2`, chunk `antiphon-ordinary-all-group-127` failed `TwoBoundariesNeverShare` and `UnassignedStaysAlone` with `boundary-map: unknown destination`. The commit record identifies the extraction slice without a specific card for it.

## Approving reviews

The introducing commit is on the candidate's first-parent history. Its message records a successful catalog, policy and live-lane digest check. The available record gives no approving Review ID, scope or executed class filter for this slice.

## Outside the selection

`RcBoundaryChunkIdTests` is an ordinary `antiphon` Unit class under `tests/Antiphon.Tests/Scripts/` that reads the architecture map directly. The catalog and digest checks exercise project registration and input identity. The same map also feeds the RC reader's separate layer validation. At the repair tip, `scripts/antiphon impacted-classes --path tests/Antiphon.Tests/Layering/layers.txt --json` returned no classes or tree-node filter. The exact class reproduced both failures on Linux before the fix.

## Cheapest pre-land check

`tests/Antiphon.Tests/Layering/layers.txt` → `/*/Antiphon.Tests.Scripts/RcBoundaryChunkIdTests/*` in `Antiphon.Tests`.

## Exemption

None.

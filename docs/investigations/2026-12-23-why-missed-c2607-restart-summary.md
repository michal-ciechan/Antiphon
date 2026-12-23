# Why the Impact restart fixture dispatched 51 chunks

## Introducing commit/card

CARD-2301 commit `fd2b140ee86eef87a07fb6d08d56091b2bc14ad6` made
`ChunkEvidenceResolver` withhold pass credit when an existing summary
lacks a terminal outcome or its completion time disagrees with the run
end. The CARD-2607 fixture wrote neither `outcome` nor `completedAt`.
The resolver could still identify the failure in F, but could no longer
carry K or the 44 other unaffected passes.

## Approving reviews

Final/Full Review `7c71d40e` approved the merged repair
`f1e12cd37ce07e7543bd0c958b75d2c44c895acd`. Its two checkpoints ran
`QualificationRestartTests` (50 passed) and `TestLaneCategoryGuardTests`
(2 passed).

## Outside the selection

The portable Integration test in
`tests/Antiphon.Tests/Scripts/C2607ImpactReleaseTests.cs` feeds its own
summary through the restart planner and then executes the selection.
Neither reviewed class exercises this summary writer.

Linux Debug `9e4e47b3` passed the method at
`2e7567156d716e2cc3ecdde26feecfdfcccbb853`, which lacked the resolver.
At `2a799bef58352d3980296b25bbca85f85482a80f` the fixture was identical.
Windows and a Linux .NET 9.0.23 replay under WSL2 both failed the
unchanged assertion at line 191 with the same 51 starts in order instead
of six. Both used `ANTIPHON_RC_BUILD_MODE=selected`.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/ChunkEvidenceResolver.cs` →
`/*/Antiphon.Tests.Scripts/C2607ImpactReleaseTests/*`

## Exemption

None. The [earlier build mode failure](2026-12-22-why-missed-c2607-inherited-build-mode.md)
stopped before dispatch.

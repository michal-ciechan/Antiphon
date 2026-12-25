# Why missed: ResumesPromptSequence left the absent-launch column census

On master `5eb5f2d32bdc6034f46466580b2415d13a967825`, `DelegationDispatchRecoveryBoundaryTests`
fails in its CARD-2737 class warm-up: `C1153_Certificate_age_is_monotonic("fresh")` sees
`step.Fired` 0 instead of 1. The same 8 cases fail together, class alone, on the assertion
(54s), not on the 90s row timeout. Batch 17 (`449250b4a7`) is the first master commit that
contains the new column. `978e6c9e085fcc73bc2bf6dbf7e5e3742422a938` does not.

## Introducing commit/card

introducing commit/card: ef5cdfb392249327bd425f660ad58e4a78abf3ea (CARD-2694). It adds
`SessionQueuedMessage.ResumesPromptSequence` and does not add the name to
`AbsentLaunchPolicy.MessageColumns` or the never-attempted predicate. Landed in merge
1c5296f5f8 (batch 17, `449250b4a7`).

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- The merge message for 1c5296f5f8 names no review task and no filter. The batch 17 merge
  report did not run `DelegationDispatchRecoveryBoundaryTests`. Git history of
  `feat/card-task-5f7b6870` has no review-selection commit.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Integration,
`tests/Antiphon.Tests/Application/DelegationDispatchRecoveryBoundaryTests`. The column census
that fails in one reflection compare is `AbsentLaunchPolicyTests.C1149_Queue_columns_are_accounted_for`
in `tests/Antiphon.Server.Boot.Tests`. `tests/derived-impact-index.json` already lists both
classes for `server/Domain/Entities/SessionQueuedMessage.cs`. The batch did not run them.
CARD-2737 slice 2 and CARD-2738 do not touch this census. `rc/2026-12-23` at
`4cc0a91cf320b7b677d77c533fafc8270ecf9273` has neither the column nor the warm-up hook.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`server/Domain/Entities/SessionQueuedMessage.cs` -> `/*/*/AbsentLaunchPolicyTests/C1149_Queue_columns_are_accounted_for`

## Exemption

none

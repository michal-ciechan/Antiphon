# Why the temp family registry missed the session ANSI producer move

## Introducing commit/card

Herdr/Codex extraction slice 7, `2f16fae88da0050bf5b4158de31426139ac20b85`,
moved `RunnerSession` out of `SessionRunnerRuntime.cs` into
`SessionRunnerRuntime.RunnerSession.cs`. The `session-ansi` row in
`RunnerTempSweep.RegisteredFamilies` still named the old file. The producer expression
`$"{_sessionId:N}.ansi.log"` and the sweeper's `<32 lowercase hex>.ansi.log` match
survived the move.

On Windows restart run `29c42b61` at `a62c131c663e7b15d6bbdcc757e367a4a557247e`,
chunk `session-runner-ordinary-all-group-3` failed
`C1677TempFamilyRegistryTests.Every_family_producer_still_contains_its_prefix`.
The exact class reproduced it on server2 at master
`3d97cf42f2dd1e823f9b1febf950956daecf19ab` with 2 passed, 1 failed and 0 skipped.

## Approving reviews

The introducing commit is on the candidate's first-parent history and records a new
`HerdrRunnerBoundaryGuardTests` class. The available records give no approving
Review ID, scope or executed class filter for this slice.

## Outside the selection

The source pin is an ordinary Integration test in
`tests/Antiphon.SessionRunner.Tests/C1677TempFamilyRegistryTests.cs`.
Replaying the introducing commit's diff through the ordinary impacted-class selector
at the pre-fix master tip omitted this class. Neither runtime path matched the
explicit `temp-family-registry` row, and the derived edge for the old file placed
the class beyond the ordinary per-path cap.

## Cheapest pre-land check

The `temp-family-registry` row now maps
`src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs` to
`/*/*/C1677TempFamilyRegistryTests/*`. A future move changes the mapped producer
file and selects the registry guard.

## Exemption

None.

# Why the nightly source revision stamp contract failed in rc sixteen

Windows qualification run `3c54c928` at `70943277ed84e4fa5304ba0636aa6185e44905e3`
failed `Checkpoint_nightly_and_land_builds_are_unstamped` in
`antiphon-ordinary-all-group-113`. The test required an inline solution name in the
nightly build's argument list. The build now resolves that argument from the
prerequisite plan or its default solution name. The nightly and land build arguments
both omit `SourceRevisionId`, so `Directory.Build.props` supplies `unknown`.

## Introducing commit

`f50e290dd292f64b845bdd0b646bb1371525725f` introduced the selected rc prerequisite
build mode and replaced the inline solution name in the full-build branch. The
[plan](../superpowers/plans/2026-12-03-card-0000-rc-invariant-incremental-build-plan.md)
records that the dispatch had no board card.

## Review and merge

Final Review `f260ee1d` requested changes after 4/4 passes at the introducing
commit for CP-1, `/*/Antiphon.Tests.Scripts/NightlyPrerequisiteTests/*`.
Round 2 Review `1b358431` also requested changes after 7/7 passes. Merge
`dfca42aa` landed the opt-in change with the open findings recorded on CARD-2271.

## Outside the selection

`SourceRevisionStampContractTests` is an ordinary Unit class in
`tests/Antiphon.Tests/Infrastructure`. CP-1 exercised the nightly prerequisite
Integration class. The stamp test's dependency on the spelling of the nightly
argument list fell outside that selector. The stale assertion also fails on Linux.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/NightlyTests.cs` ->
`/*/Antiphon.Tests.Infrastructure/SourceRevisionStampContractTests/*`

The repaired class records build arguments from the production nightly and land
entry points instead of inspecting their C# source text.

## Exemption

None. This is the first note for this cause.

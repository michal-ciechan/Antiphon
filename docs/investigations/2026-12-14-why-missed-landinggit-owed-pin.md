# Why missed: LandingGit owed pin

rc29 qualification run daa6eec6 failed `DerivedImpactIndexTests.capped_real_paths_keep_the_specific_class`. The committed index owes 52 classes for `server/Infrastructure/Git/LandingGit.cs`. The test still pinned 51. The `first=` list is unchanged.

## Introducing commit/card

introducing commit/card: 2ef202948c06eef48e7e2ded51a0f81c49affa4f (CARD-2338)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- The commit message names no review task. The desktop triage file is not on this runner, so the approving review's scope and selection were not verified here.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Linux, Unit, `tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs`

The regen commit changes only `tests/derived-impact-index.json`. Against its parent, the LandingGit owed list gains `ReviewLayerReviewerCountTests` and nothing else (owed 51 to 52, classes 76 to 77). A review of the index diff does not execute `capped_real_paths_keep_the_specific_class`, which is the pin.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`tests/derived-impact-index.json` -> `/*/*/DerivedImpactIndexTests/capped_real_paths_keep_the_specific_class`

## Exemption

none

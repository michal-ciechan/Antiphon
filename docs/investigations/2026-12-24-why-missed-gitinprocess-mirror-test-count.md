# Why missed: GitInProcess mirror pinned an exact test count

Release cut attempt 14 on Linux (task 4ac5b3dd, pin `4210448a0b40b7bd2d7dea95743c499176372a92`), row
`CP-invariants-antiphon.gitinprocess.tests`: `GitInProcessAssemblyTests.Mirror_holds_the_gitinprocess_tests` expected
`CountTestAttributes(mirror)` to be 83, and it was 84 (`tests/Antiphon.GitInProcess.Tests/Invariants/GitInProcessAssemblyTests.cs`
line 65). The test reads source text, so it fails the same way on every platform.

## Introducing commit/card

introducing commit/card: e8cf8d797363377c1d1089fb6f2046e0bf8dd5ab (CARD-2711 item 4). It added
`InProcessGitCommandsTests`' sixth `[Test]` (the delegate branch listing). It reached master in the reviewed land 1653d8953a
(subject 39adf4bc1d). The mirror's count still said 5 for that class.

The count protects one thing: no test leaves the mirror for `Antiphon.Tests`. An added test does not break that. The fix
(task 464c5149) makes the total a floor (`ShouldBeGreaterThanOrEqualTo`) and raises the class's term to 6.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- 76ae3d58, scope Full (named in the land commit 1653d8953a). The exact selection was not retrieved. Under the
  land-quicker rule it runs the changed classes only: `InProcessGitCommandsTests`.

## Outside the selection

why the failing test was outside that selection (lane/category/path): RepositoryInvariant lane, categories
`RepositoryInvariant` and `Unit`, `tests/Antiphon.GitInProcess.Tests/Invariants/GitInProcessAssemblyTests.cs`. The guard
counts the files of its whole project. Adding a test to any of those classes changes the count without touching the guard.
The changed-class selection never selects it.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`tests/Antiphon.GitInProcess.Tests/**/*.cs` -> `/*/Antiphon.GitInProcess.Tests.Invariants/GitInProcessAssemblyTests/*`

The floor removes the need for this check for added tests. Two sibling mirrors still pin exact counts:
`ResilienceAssemblyTests` (`59 + 2`) and `ServerGitAssemblyTests` (`MovedMethodNames.Length + 1`). The same entry shape
applies to them until they become floors.

## Exemption

none. A related cause, a replay launch count pinned as an exact number, is
[2026-12-24-why-missed-replay-launch-count-pin.md](2026-12-24-why-missed-replay-launch-count-pin.md).

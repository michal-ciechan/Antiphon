# Why missed: files.changed CRLF expectation

rc29 qualification run daa6eec6 failed `ReviewStateTemplateTests.files_changed_lists_the_selection_language` on Windows. `files.changed()` joins with `\n`. The expected value is a C# raw string, so a CRLF checkout makes the expected text CRLF. This Linux checkout is LF and the same method passed.

## Introducing commit/card

introducing commit/card: 0b3ac90e86ed825ad5cd6abb3392da61b4994aed (CARD-2226)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- The commit message names no review task. The desktop triage file is not on this runner, so the approving review's scope and selection were not verified here. The commit author is the server2 runner.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Windows, Unit, `tests/Antiphon.Tests/Review/ReviewStateTemplateTests.cs`

The repository stores the file as LF (`text=auto`). A Linux run of the class compares LF to LF and passes. The Windows qualification checkout is the lane that compiles the raw string as CRLF.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`tests/Antiphon.Tests/Review/ReviewStateTemplateTests.cs` -> `/*/*/ReviewStateTemplateTests/*`

The class filter catches this only on a CRLF checkout. A Linux run of the same filter stays green.

## Exemption

none

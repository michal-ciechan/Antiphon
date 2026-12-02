# Why-missed: the shell audit missed the Herdr test move

## Introducing commit/card

Herdr/Codex extraction slice 1, `b5f8717dfa0cc131f0b5ea083d729bb7de46d7a3`, moved the five source files unchanged from `Antiphon.SessionRunner.Tests` to `Antiphon.Herdr.Tests`. The CARD-1652 audit still read the original project and reported seven stale entries in Windows rc attempt `8a50af3a`.

## Approving reviews

The introducing commit records test-list parity (2,622 before, 1,921 plus 704 after) and selection-catalog verification. The available record gives no approving Review ID, scope, or exact test execution filter.

## Outside the selection

`WindowsShellGuardAuditTests` stayed in the runner's `RepositoryInvariant` lane while its source inputs moved to the manual Herdr suite. Test-list parity and selection-catalog verification do not execute the runner invariant's source assertions.

## Cheapest pre-land check

`tests/Antiphon.Herdr.Tests/**/*.cs` -> `/*/*/WindowsShellGuardAuditTests/*` in `Antiphon.SessionRunner.Tests`.

## Exemption

None.

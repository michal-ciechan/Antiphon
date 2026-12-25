# Why missed: S15 parity compared a list ordered by a masked random name

Impact run f97c799e (rc/2026-12-23 attempt 15, pin `6b8fcd0f48d5866b084e93deb6539fef304314ee`), group 120:
`NightlyTestsParityTests.CSharp_runs_match_the_recorded_entry_on_the_C487_scenarios`, case `S15 parity stopped-seed`,
`prior-failures.json differs at 1503`. The recording lists `groups-executed.journal\<H32>\metadata.json` before
`groups-executed.journal\current.json`; the run listed `current.json` first. The same test passed in Impact run 0c6601c5.

## Cause

`StoppedSeedFiles` sorts the seed's evidence rows by the real full path (`ByName`: `OrdinalIgnoreCase`, then `Ordinal`).
The journal generation folder is `Guid.NewGuid().ToString("n")` (`TestPhaseJournal`). The test masks it as `<H32>` only
after that sort, so the recorded order holds only when the generation sorts before `current.json`. Upper-cased, every
digit and `A`-`C` sort before `C`, and a `c` generation's second character (a hex digit) sorts before `U`. Only a
generation starting `d`, `e` or `f` sorts after: 3 runs in 16 (18.75%). The product order is correct and deterministic for
real paths; the fault is the test's comparison. The fix (task 02ac147d) sorts path-row lists that name `<H32>` by their
masked path on both sides before comparing, nested JSON strings included. The product is unchanged.

## Introducing commit/card

introducing commit/card: fb1a65d237be61d437d4335f441306df1fa62a5d ("Align Windows C487 parity with CARD-2301 chunk
evidence", 2026-12-23). It re-recorded `stopped-seed.json` with the journal files in the seed's evidence. The earlier
recording (1c04c58788, S17) had no journal rows, so the list held no masked name.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran: not retrieved. The commit says
"Windows verification follows on this commit": one Windows run, which passes 13 times in 16.

## Outside the selection

why the failing test was outside that selection (lane/category/path): it was inside it on Windows. The test skips on
every other platform (the recordings are the Windows entry's), so Linux Code and Review runs report it skipped, and one
passing Windows run cannot show an 18.75% failure. Run 0c6601c5 passed the same way.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`scripts/fixtures/nightly/tests-regression/*.json` -> `/*/*/NightlyTestsParityTests/*`

That selects the class but runs on Linux only the portable cases. The portable witness
`Stopped_seed_evidence_matches_whatever_the_journal_generation` now writes the recorded seed as the product would for
generations on each side of `current.json`, so this weakness is caught on Linux. A re-recording that adds another list
ordered by a masked name still needs the rule: mask, then sort, on both sides.

## Same weakness elsewhere

No other recording under `scripts/fixtures/nightly/tests-regression/` holds a list where a masked name sits among
siblings; every other `<H32>` is a single value or a whole file name (file names compare as a set). The capture tests
that mask random folders (`RetireRunnerVolumesCaptureTests`, `C590BridgeCaptureTests`) already sort their file lists after
masking. The other 32-hex masks (`PostgresSnapshotTests`, `Server2RollingCaptures`) mask values in call order, not sorted
lists.

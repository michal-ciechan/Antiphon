# Why four checkpoint size tests failed together

Windows qualification 30a inherited `ANTIPHON_EVIDENCE_MAX_FILE_MIB=128`.
The four fixtures rely on the default 25 MiB cap. Their 26–30 MiB files
became admissible before the expected refusal.

## Introducing commit/card

CARD-2126 made the file cap configurable in
`db317a0ce3c6e8984494e39adeffcdff94f7760e`. Its size witnesses came from
`32e2ffa702eed90451db4d2eb12e16df565fffa0` (guard),
`13b4967d7219730c60b6a8aa4418112d6d4538b6` (compact receipt) and
`aae66dbf37b3438479294d2bb427cb52732acc70` (row attachment).
CARD-2191 added the build-log folder case in
`063d9aa579fec72496b6478bce70a736aad626d6`. The 30a launch supplied the override.

## Approving reviews

The original retention task `ac678e37` reports a 30 MiB rejection.
Review `2921d4a1` recorded ordinary scope None. It preceded the compact
receipt and attachment witnesses. I could not verify an approving scope
for that retention merge or CARD-2191. Later Interim Review `1e4a8261`
ran the entire Checkpoints project (926 passed, 6 skipped) and Contracts
(252 passed, 37 skipped) for the December 29 repairs. Its report contains
no run with an inherited 128 MiB cap.

## Outside the selection

Both Unit classes in `tests/Antiphon.Tests/Checkpoints/` build into
`Antiphon.Tests.Checkpoints`. Running the classes in a default shell misses
the override. The overridden run failed four of 47. Clearing the file limit
once at test assembly startup isolates both the host and child processes.
All 47 passed with the variable set to 128 in the parent and with it unset.

## Cheapest pre-land check

`tools/Antiphon.Checkpoints/Evidence/EvidenceContentPolicy.cs` →
`/*/*/CheckpointEvidenceContentTests/*` and `/*/*/RowRunnerTests/*`,
setting the variable to 128 in the launching shell.

## Exemption

None.

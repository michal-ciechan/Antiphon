# Linux rc/2026-12-28 pin c evidence

Pin `7501a3243271c5f54ef7e415ed87eef1f628a957` (`refs/heads/rc-pin28c-ready`). Comparison base `746d22b4e9ce137f221df0728e0d6b0e5e4abde9`. Lane: native Linux. No carry.

Main run `20261228-073642-82fd` exit 0, wall 21m36s, 8 green rows. Other run `20261228-075836-d26c` exit 0, wall 66m01s, 40 green rows. Totals from `rows.tsv.txt`: executed 2901, passed 2901, failed 0, skipped 4. Both groups validated `CHECKPOINT SOURCE VALID` (main 16 lines, other 80 lines, `VALIDATE_GROUP` fail=0). Missing UIDs: 0.

`checksums.sha256.txt` lists 431 content files. Its own SHA-256 is `0649c80b77f6bdb24b31fb77c69bd14f26bf390d7e4c8b8ddadb25a5eb6334de`. This index is not in that list.

## Layout

- `selection/` selector JSON, plan, invariant inventory, discovery counts, contracts host record
- `runs/main/` and `runs/other/` original reports, consoles, TRX, TUnit HTML, project reports
- `builds/<isolated-id>/build.log` warm build logs
- `discovery/<project>/` nodes.json, list logs, driver logs, diagnostics renamed from `.diag` to `.txt`
- `timing/` unedited CHECKPOINT lines, load averages, supervisor end
- `groups/` runner logs, metas, validation transcripts
- `prep/` solution build log and import log
- `rows.tsv.txt` the 48-row count table

## Left out

- No raw `.diag`. The largest renamed diagnostic is `discovery/Antiphon.Tests/log_261228072329495.txt` at 22476981 bytes, under the 25 MiB cap.
- Per-row `phase/` directories and stamp result directories (non-evidence types).
- `pack-main` and `pack-other` in the scratch directory. They are copies of the reports and TRX. `validate --verify-pack` passed against them. The originals are under `runs/`.
- Launcher shell scripts.

## Secrets

Scanned every archived file for private-key blocks and live token shapes. The only matches are the committed fixture literals in `tests/Antiphon.Tests/Application/DiagnosticsRedactorTests.cs`: `xoxb-test-fixture-token`, `xoxp-test-fixture-token`, and `ghp_testfixturetoken00000`. They appear in the Antiphon.Tests discovery list and diagnostic because that class is compiled into the discovery. No redaction. No live credential.

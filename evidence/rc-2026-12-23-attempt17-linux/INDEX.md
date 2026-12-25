# rc/2026-12-23 attempt 17, Linux portable cut (task a654f1d4)

Pin ac430b2136b95d525827fead9a718a3127a83e21 (rc/2026-12-23), base 48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff, native server2 Linux.
Plan: feat/card-task-a654f1d4-plan, plan commit 545a0b01faa89ea27d09e3289fda0e69a88b5739 (revision 2; tip 2234d4805a89d1ffa424603f21046bee4cfcf14c). Revision 1 4cc7b964e3df2c707913ce3f3b870e8250908da0 is superseded (ExpectedPlatformSkipRosterTests minimum 5 -> 3).
61 rows: main 21, other 40, 24 projects. rows.tsv SHA-256 e5abbd4587835e347b69032f4de8ee667eb28d9b6f232ba16c3abbbc2812eedf; manifest-rows.tsv SHA-256 cca808a04262e10b6ad4ffcf3dae7c2e722cf77892311b8496b58df91e9fef85; expected skips 69, SHA-256 5081e08209b58a44949438b01883b0baa86ff645a6e31c45ec63826a487f07dd.

Verdict: RED. Main run 20261225-142300-2089 RED (CP-merge-subset-tests 1227/1229); other run 20261225-150530-aac2 GREEN 40/40, all 40 receipts valid; rerun 20261225-152929-a60a of CP-merge-subset-tests alone GREEN 1229/1229, valid. The 20 green main rows have no valid receipt (failed report, reason report_failed).

- FAILURES.md: verbatim console blocks, TRX records with stacks, counters, report row entry, CHECKPOINT lines of the failing row.
- rows-table.md: all 61 rows with run, state, counts, wall seconds and validation.
- selection/: plan, imported manifest cut.yaml + sha256, import log, merge-subset.json, rows/manifest TSVs (.txt), group id lists, manifest-vs-table comparison.
- runs/<runId>/: original report.json, report.md, projects/*/report.json, rows/*/console.log, run.trx, failures.md, phase, test HTML reports, build-logs/<bin-id>.build.log.txt (moved from builds/<bin-id>/build.log). Runs: 20261225-140317-1338 (merge preflight), 20261225-142300-2089 (main), 20261225-150530-aac2 (other), 20261225-152929-a60a (rerun).
- discovery/: per-project build/list/parse logs, discovery.json, diag (.txt), hashes; main/other inventories (required UIDs) and class case lists. Antiphon.Tests raw diag (27 MiB) omitted, its SHA-256 in discovery/Antiphon.Tests/diag-omitted.txt.
- logs/: preflight, group logs (CHECKPOINT / CHECKPOINT-TIMING / HEARTBEAT), per-minute load (load-*.tsv, load-summary.txt), validation TSVs, client build and Chromium install logs, group start/end stamps.

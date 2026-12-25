# CARD-2368 Linux admission evidence: rc/2026-12-23 attempt 17

- Pin: ac430b2136b95d525827fead9a718a3127a83e21 (strict source, state=clean, buildSource=verified)
- Host: server2, Debian GNU/Linux 12 (bookworm), 24 cores, TUNIT_MAX_PARALLEL_TESTS=8; produced by task 8d8de65c
- Load (1/5/15 min): 74.28/43.93/34.49 at start (14:00Z), 18.22/27.31/32.33 between packs (14:16Z), 21.54/25.94/30.87 at end of the second pack (14:19Z); up to six other tasks running beside it
- Stage: copy `linux/` to `candidates\<candidate>\linux` on the desktop, unchanged. `linux-SHA256SUMS` lists every file under `linux/` (paths relative to `linux/`)

| Path | Content |
| --- | --- |
| linux/holder.json | probe /usr/local/lib/antiphon-workspace-holder-probe sha256 69e24871a00d1070b67ad408d755e13a8964e2cc785bc25b75aad59e43919a90 |
| linux/Antiphon.Tests/discovery.json | 4 cases |
| linux/Antiphon.Tests/20261225-140340-a643/ | pack GREEN, 4 rows 4/4 passed, wall 12m38s (build 504 s) |
| linux/Antiphon.SessionRunner.Tests/discovery.json | 87 cases (48 Reset + 36 Rehome + 3) |
| linux/Antiphon.SessionRunner.Tests/20261225-141633-9dbf/ | pack GREEN, 4 rows 87/87 passed, wall 3m07s (build 53 s) |

Rows: Antiphon.Tests CP-1..CP-4 1/1 each (wall 59.1 s, 111.0 s, 55.7 s, 75.1 s). SessionRunner CP-1 84/84 (116.1 s), CP-2..CP-4 1/1 each (12.5 s, 63.0 s, 52.0 s); slot waits included.
Both packs: `checkpoints validate --verify-pack` CHECKPOINT SOURCE VALID (original and staged copies). The TRX cases equal discovery.json in both projects. No reruns.
Companion() in scripts/lib/Antiphon.Nightly/RcImpactCredit.cs at the pin matches both plan row tables unchanged.

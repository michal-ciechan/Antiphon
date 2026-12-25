# CARD-2368 Linux admission evidence: rc/2026-12-23 attempt 16

- Pin: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 (strict source, state=clean, buildSource=verified)
- Host: server2, Debian GNU/Linux 12 (bookworm), 24 cores, TUNIT_MAX_PARALLEL_TESTS=8; produced by task 0a90bae1
- Load (1/5/15 min): 42.34/32.59/33.01 at start (11:03Z), 29.29/33.22/34.90 between packs (11:15Z), 65.95/48.39/40.09 at end (11:21Z); up to six other tasks running beside it
- Stage: copy `linux/` to `candidates\<candidate>\linux` on the desktop, unchanged. `linux-SHA256SUMS` lists every file under `linux/` (paths relative to `linux/`)

| Path | Content |
| --- | --- |
| linux/holder.json | probe /usr/local/lib/antiphon-workspace-holder-probe sha256 69e24871a00d1070b67ad408d755e13a8964e2cc785bc25b75aad59e43919a90 |
| linux/Antiphon.Tests/discovery.json | 4 cases |
| linux/Antiphon.Tests/20261225-110710-f1c2/ | pack GREEN, 4 rows 4/4 passed, wall 7m48s (build 335 s) |
| linux/Antiphon.SessionRunner.Tests/discovery.json | 87 cases (48 Reset + 36 Rehome + 3) |
| linux/Antiphon.SessionRunner.Tests/20261225-111526-a1c5/ | pack GREEN, 4 rows 87/87 passed, wall 5m19s (build 84 s) |

Rows: Antiphon.Tests CP-1..CP-4 1/1 each (wall 48.7 s, 36.4 s, 30.5 s, 78.2 s). SessionRunner CP-1 84/84 (55.4 s), CP-2..CP-4 1/1 each (106.3 s, 123.1 s, 94.5 s, slot waits included).
Both packs: `checkpoints validate --verify-pack` CHECKPOINT SOURCE VALID (original and staged copies). The TRX cases equal discovery.json in both projects. No reruns.

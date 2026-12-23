# CARD-2289 — Close the remaining watch-qual follow failure reporting gaps

**Confirmed open on 2026-12-23.** At `93e2e745aed1ba5e036fe4f31998ed21f9182329` (assigned base and fetched `origin/master`), `watch-qual` rejects `--follow`. The legacy watcher missed all five failed chunks in eight controlled cases. Its exit 0 means the watch ended. The rc run's own evidence and final exit remain authoritative.

## What landed

Antiphon CARD-2289 revisions 1–3 record the Dec 5 blockers, Dec 6 decision to park the work and Dec 23 investigation dispatch. Board searches including archives for `watch-qual`, `qualification-watch` and `CARD-2289` found no replacement. CARD-2275 delivered `delegate watch` (`e5cb4f2bf6b1e1397befe12f4ee086b8495e5a89`). CARD-2301 changed restart evidence handling (`de0148c95cbedaa60bf29b194e7f3ec8cbe575d7`). Both are ancestors of master. Neither changed the qualification watcher. CARD-1606 concerned heartbeat CPU and CARD-1592 remains in Backlog.

## Reproduction and verification rows

Linux, build slot `7e99db2d-f3fa-4901-8599-6fa50c54bb5a`, CLI build `9c996cd66acf6b51b5ff61d6`. Each isolated fixture used `NightlyDispatch.WriteSchedule` (run `run2289`, attempt `"1"`), a fresh heartbeat and separate state. I ran the compiled `NightlyChunkRunner.Run` with `DelegateLauncher` simulating child files and exits, then `NightlyRunSummary.Write` with the returned row in a minimal summary. Source paths below are relative to `scripts/lib/Antiphon.Nightly/` unless qualified.

```text
$ scripts/antiphon watch-qual --log-dir <logs> --state-file <state> --heartbeat <beat> --timing-root <timing> --follow --until any-failure
usage: antiphon-scripts watch-qual: unknown flag --follow
follow exit=2
```

| Simulated child | Suite result | Timing `why` | Native `.chunk-attempt.json` outcome |
|---|---|---|---|
| Client JSON, exit 0 / 1 | pass / FAIL | both `no-trx:client` | absent |
| Client missing JSON, exit 1 | FAIL | `missing-client-json` | absent |
| Rostered all-skip, exit 0 / 2 / 8 | pass / FAIL / pass | empty | passed / failed / passed |
| Same skip without roster, exit 8 | FAIL | empty | failed |
| Stale all-skip, exit 2 | FAIL, `stale-timestamp` | empty | failed, empty TRX digest |

I ran `watch-qual --log-dir <logs> --state-file <state> --heartbeat <beat> --min-file-age-seconds 0 --once` before and after each summary. All eight first polls printed only `watch-qual window ended; re-arm`. All eight second polls printed only `RUN-ENDED summary.json present in <logs>`. All returned 0. Three further polls isolated the signals.

* Changing just the passing client summary's `selection.attempt` from 1 to 2 still gave `RUN-ENDED`, exit 0. This is a legacy observation exit, with no claim of qualification success.
* After the stale poll recorded the TRX path, replacing its contents with one failed result gave no failure on re-arm. Fresh state on the identical replacement printed `FAILURES antiphon-all.trx: 1 failed :: Example 1`.

## Why the results differ

* `scripts/lib/Antiphon.Scripts/WatchQualCommand.cs:18-23` uses `WatchQual.cs:37-45,75-88` with only the `--once` switch. `NightlyArgs.cs:59-67` rejects unknown flags. `WatchQual.cs:143-164,182-184,205-225` filters failed TRX rows, remembers full paths and stops on summary existence without reading its contents. `tests/Antiphon.Tests/Scripts/WatchQualTests.cs:283-315` explicitly covers re-arm and exit 0 even for a failure beside `{}`.
* For a client that exits normally with JSON, `NightlyChunkRunner.cs:619-625,824-856` records the exit in the suite row but uses the same timing reason for success and failure. `QualificationTiming.cs:140-171` omits exit, run and attempt. The existing `tests/Antiphon.Tests/Scripts/Nightly/NightlyChunkRunnerTests.cs:500-535` covers missing JSON and passing JSON.
* All four fresh native fixtures used identical TRX bytes, one `NotExecuted` row with matching diagnostics. Only approved exit 8 set `processExitTolerated`. Exit 2 failed even with the roster. The stale file predated run start by four minutes and failed freshness before row parsing (`ChunkVerdict.cs:195-220,269-279`, related fixtures in `tests/Antiphon.Tests/Scripts/RcRunEvidenceTests.cs:622-662`). CARD-2301's native-only marker recorded run, attempt and failure with an empty digest for unchanged bytes (`NightlyChunkRunner.cs:443-447,877-883`, `ChunkAttempt.cs:64-76,100-124`).
* Dispatch carries run and attempt (`NightlyDispatch.cs:68-86`). Selection stores a number (`ReleaseSelectionAttempt.cs:192-196`). Impact also stamps a top-level string and incremental receipts stamp suite rows (`NightlyTests.cs:167-169,611,810-845`, `NightlyChunkRunner.cs:857-869`). A tests summary precedes wrapper settlement and report exit (`NightlyRun.cs:574-605,640-663`). The supervisor copies state by run ID and writes a bare exit integer (`QualificationSupervisor.cs:256-280,739-742`). Those signals alone cannot prove the final exit for a specific attempt.

## Parked evidence and limits

These reviewed tips are all outside master's ancestry. Stored reports are retrievable with `scripts/antiphon delegate status <id>`.

| Review and tip | Recorded mechanism at that tip |
|---|---|
| `aa2ca273` · `df8c7cc5682360733d6639e66535be2fcfa3b8e4` | `WatchQualRunFiles.cs:231-254,264-288` inferred command completion from timing and relied on exit tolerance for legacy skips without matching selection or row attempts. |
| `de6a0c5c` · `18366944d9b7b26b941e765e2811a381d244346d` | Client fixed on this branch. Stale exit 2 left `--until any-failure` waiting (`NightlyChunkRunner.cs:835,848-851`). Only skip approval checked all attempts. `--until completed` accepted attempt 2 for dispatch 1 and returned success (`WatchQualRunFiles.cs:268-303,372-383,480-487`, `WatchQualFollow.cs:223-226`). |
| `65154fda` · `0ffb0d74960435773ca9371ed79d46ed25dbc92e` | Despite 81/81 cases, Review held the expanded change for competing identity publication, starter accepting another child’s identity, persistent identity refusing restart and settlement outside a refused lease (`QualificationSupervisor.cs:68,549,584-605,688-701`, `NightlyTests.cs:316-325`, `NightlyRun.cs:561-585`). |

Master retains starter preflight and first-readable identity handling (`QualificationSupervisor.cs:519-526,557-586,660`). I did not replay concurrent supervisors, real Vitest, a live rc run or Windows startup. Historical review counts give no current follow-mode or mutation proof. No server restart or runner rollout is needed for this report or a checkout-local CLI change (`docs/testing-and-build.md:1604-1616`).

## Not done, noted

Plan the card's reader-only `--follow` slice on current master, reporting `UNVERIFIED` for terminal evidence that cannot establish the run, attempt and outcome, preserving legacy `--once` and leaving supervisor, writer and restart behavior untouched.

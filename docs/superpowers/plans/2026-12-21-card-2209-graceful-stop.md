# CARD-2209 graceful shutdown on a loaded AppHost

The desktop took 4–6 seconds to answer `/health` during rc a4f7e6f8 (Debug 567621e6).
Use twice the observed high end for the single shutdown POST, including its response body.
This is a proxy for acceptance latency. Record the actual request phase on each restart
so the next loaded restart can supply a direct measurement. Never issue an extra shutdown
to collect a sample. Keep the PID wait (default 20 seconds) and launch budgets independent.

## Performance budget

Use the existing isolated AppHostWorld and fake clock. The two changed cases start
zero children on either OS and add no real waits. Allow seconds for the existing loopback
cases and minutes for compilation. Row estimates below are provisional, including builds.
Keep existing test and checkpoint deadlines. Retain build, admission and TRX timings
from the red and green runs for CARD-2209. No new infrastructure or shared state.

## Verification design

- V-1. A six-second reply permits a two-second PID exit even with a three-second drain limit.
  Check one request, elapsed request time, successful exit before cleanup and normal launch.
- V-2. A reply beyond twelve seconds in stop-only mode records the timeout and budget,
  forces cleanup without a PID wait and does not retry. Keep existing drain-expiry,
  refusal, skip, lock and real HTTP classification coverage.
- R-1. The matched AppHost, nightly and test category rows cover endpoint acceptance,
  restart recovery, nightly contracts and classification. R-2 covers fixture cleanup.
  Run only the direct class red, then the closed list green. No source mutations in Code.
- No OS-selected branch changes. The startup-path Windows probe and restore rehearsal
  apply to the exact rc candidate under [release gates](../../release-gates.md#startup-path-rc-picks).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2209-restart/` | restart | `/*/*/AppHostRestartTests/*` | V-1, V-2 | all listed, 0 failed | 32 | 2 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2209-impact/` | impact | `/*/*/(OperatorShutdownEndpointTests*)\|(PhoneHomeRestartResumeTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(TestLaneCategoryGuardTests*)/*` | R-1 | all listed, 0 failed | 44 | 5 |
| CP-3 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2209-cleanup/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | all listed, 0 failed | 1 | 1 |

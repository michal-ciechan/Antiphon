# CARD-0531: Antiphon.SessionRunner.Tests leaks a PtyHost that blocks isolated OutputPath cleanup

Investigate stage, task ea6e01fb, 2026-12-24. Tree: `origin/master` read at this branch's base
(`5bd99cf939`). Evidence only. No product or test code changed.

## Verdict

**Root cause confirmed by reconstruction, partly fixed on master.** The 2026-09-14 leak came from
three facts together. Fact 1 is fixed. Facts 2 and 3 are still on master, so the card is **not
satisfied**.

1. **The sweep did not cover the c514 roots (fixed).** The CARD-0514 tests were added on 2026-09-14:
   `87129e804c` at 03:37 and `fb5e7c62c0` (the c514 prefixes) at 04:51. The card's leaked hosts
   started at 08:46 and 09:18. Until `1484cc1f11^`, the CARD-0206 `[After(Assembly)]` sweep matched a
   hard-coded list of only seven prefixes
   (`PtyHostLeakSweep.cs:178` at that revision: `cpu-watchdog-tests|…|0180-dto`). Hosts under
   `antiphon-c514-*` roots were never swept. Hang task d268c50c fixed this:
   `412a7bc4ac` (2026-11-12) builds the regex from `TestSessionLogRoot.KnownPrefixes`, and
   `tests/Antiphon.SessionRunner.Tests/PtyHostLeakSweep.cs:255-259` (c514-gen/seq/gate/dest are in
   `KnownPrefixes`, lines 17-27).
2. **The c514 tests tear down unsafely (still open).** `RemoteControlConditionalInputTests.cs:43,62,101,127`
   ends each real-host case with a bare `runtime.KillAsync(...)` as the last statement, outside any
   `finally`. If an assertion fails first, the host and its interactive shell child keep running.
   `await using runtime` does not help, because dispose deliberately detaches and never kills
   (`src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs:2072-2073`). The host lingers
   only after its child exits (`PtyHostLingerHours = 0.02`, line 141). A live `cmd.exe` child means it
   lingers forever. On 2026-09-14 these tests were failing and being repaired (`461b6c49d7`,
   `ee5b1bcc39`, same day), so they matched the leak path. Hang d268c50c replaced this exact pattern
   in c649 and C502 with `TestSessionTeardown.KillAndAwaitHostExitAsync` in a `finally` plus
   `AssertHostGoneAsync` (`412a7bc4ac`, `8f321c55e7`). It did not touch the c514 class.
3. **A non-custody host inherits the launcher's working directory (still open).**
   `src/Antiphon.PtyHost.Client/PtyHostLauncher.cs:84` sets
   `WorkingDirectory = custodyStoreRoot is null ? "" : shadowDir`. Test runtimes run without custody,
   so the detached host's current directory is the test process's current directory. On Windows a
   process's current directory cannot be deleted, so `rm` and `Remove-Item` both fail with "used by
   another process". That is the card's symptom on `bin-c514b` and `bin-r6e`. The host exe itself
   runs from the shadow copy `<root>/pty-hosts/bin/<stamp>/`, not from the OutputPath.

### Stored evidence for fact 3

On server2 today, all 6 live production `Antiphon.PtyHost` processes report `cwd=/app`, the
runner's own directory. Their exe is `/tmp/antiphon-pty-hosts/bin/20261221-104401-5148cd02/`. So a
non-custody host takes its launcher's current directory, not its exe's directory.

## Residual gap on master (what the card still asks)

The card asks for the host to be reliably killed "whether normally or via a killed test run".

- **Normal run, test passes:** `KillAsync` ends the child, and the assembly sweep kills the lingering
  host (Windows). Covered.
- **Normal run, c514 assertion fails:** the host and its shell keep running until the assembly sweep,
  which is Windows-only (`PtyHostLeakSweep.cs:171`). On Linux nothing kills it. Partly covered.
- **Killed test run** (harness timeout, slot kill, Ctrl-C): `[After(Assembly)]` never runs. The host
  keeps the test process's current directory for as long as its child lives. The next
  SessionRunner.Tests run on that machine sweeps it only if the host has no live child or is more
  than 30 minutes old (`PtyHostLeakSweep.cs:187-189`). Until then the OutputPath stays undeletable on
  Windows. Not covered.
- Other real-host fixtures also use roots outside `TestSessionLogRoot`, for example
  `HerdrPaneDisposalFixture.cs:13` (`antiphon-c461-`), `GrokRulesHttpAcceptanceTests.cs:133,187`, and
  `SessionRunnerCpuTests.cs:384`. The sweep never reaches those roots. Whether each one starts a real
  pty-host was not checked here.

## Uncertainties

- The original PIDs 7768 and 30964 (desktop, 2026-09-14) cannot be inspected now. No CARD-0514
  review report (task 6e26cd13) is stored under `docs/`. That the leaked hosts sat under `c514-*`
  roots is inferred from timing and the class's teardown, not from their command lines.
- The test process's current directory depends on how the run was started. `dotnet run --project`
  has no `RunWorkingDirectory` in `Antiphon.SessionRunner.Tests.csproj`. A held `bin-*` folder means
  the run's current directory was the output folder, as in checkpoint rows (field note: test host
  cwd = dll dir). A run started elsewhere would hold that directory instead.
- Not reproduced on Windows, because this lane runs on server2 (Linux). Linux does not lock a
  process's current directory, so the delete symptom is Windows-only. The leaked process is not.

## Restart / rollout

- A change confined to the test class (fact 2) needs no restart and no runner rollout.
- A change to `PtyHostLauncher` (fact 3) changes production host launch. It would need a
  session-runner restart on the desktop (`scripts/antiphon restart-session-runner`) and a server2
  runner rollout before running hosts pick it up. Hosts that are already running keep their old
  current directory.

## Not done, noted

- Fix idea: move the four c514 cases to the d268c50c teardown
  (`CaptureHost` + `KillAndAwaitHostExitAsync` in `finally` + `AssertHostGoneAsync`; test-only). If
  killed runs must also stop holding the OutputPath, set the non-custody host's working directory to
  `shadowDir` too (product change, needs rollout).
- Verification rows for that fix: one TUnit row
  `/*/*/RemoteControlConditionalInputTests/*` (4 tests), with a red witness that fails an assertion
  before teardown and checks the host is gone. For the launcher option, add one
  `PtyHostLauncherTests` row asserting the non-custody host's current directory is the shadow
  directory.

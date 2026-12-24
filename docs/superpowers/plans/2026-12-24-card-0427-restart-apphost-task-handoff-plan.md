# CARD-0427 | restart-apphost relaunches through the "Antiphon AppHost" task

Antiphon board, 2026-12-24. Base `afa7e44468a9731e99a761de04790380ed544d4b` (the Investigate commit) holds the
[investigation](../../investigations/2026-12-24-card-0427-restart-apphost-scheduled-task-handoff.md). Plan only: no product
code, no restart, no scheduled-task change in this stage.

**Goal.** `scripts\antiphon.cmd restart-apphost` run from an agent session leaves the AppHost running after that session's
kill-on-close Job closes. The confirmed cause is that the relaunch (`platform.StartCli(["dev-aspire", ...])`) runs inside the
caller's Job, and that Job forbids breakaway. The fix: after the teardown, start the existing `Antiphon AppHost` scheduled task
instead of starting dev-aspire. Keep the wait and the version-SHA check. Refuse with exit 3, before anything is stopped, when the
task cannot do the launch.

## Ground truth

| Card / brief assumes | What the code at the base does | Consequence |
|---|---|---|
| restart launches dev-aspire from the caller | `AppHostRestart.cs:366-375` calls `platform.StartCli(["dev-aspire", (--no-build), (--allow-worktree)])`. `AppHostOs.StartCli` uses `CreateProcessW` with no `CREATE_BREAKAWAY_FROM_JOB` flag (`QualificationHost.cs:502-504`). | The only relaunch site. S2 replaces it. |
| Breakaway could be added | Agent Jobs set KILL_ON_JOB_CLOSE and do not set BREAKAWAY_OK (`ModernConPtyConnection.cs:738-750`). `Win32ProcessSpawner.cs:23-34` already handles the ACCESS_DENIED that results. | Needs a broker outside the Job. The broker is Task Scheduler. |
| A new task-only `dev-aspire --direct` and `task-apphost-start.ps1` are needed | `Antiphon AppHost` runs `autostart-apphost` (`AutostartInstall.cs:23`). That command exits 0 if 17202 is already listening. Otherwise it waits for Docker and Postgres and runs dev-aspire `--no-browser` in its own process (`AppHostAutostart.cs:84-167`). It exits 0 once `/health` answers 200 and 1 if Docker or health does not come up within 180 s. | No new launcher or task action. The task action is fixed, so restart cannot pass flags through it. |
| Starting a task from code needs new plumbing | `RunnerRestartOs.cs:216-223` runs `schtasks.exe /Run /TN <task>` and fails on a non-zero exit. `IAppHostPlatform.Run(file, args, timeoutSec)` already runs a bounded command (`AppHostPlatform.cs:289-314`). | Start with `platform.Run("schtasks.exe", ["/Run","/TN",AppHost.LogonTaskName], 30)` and end with `/End`. No new start member. |
| The task state can be read | `IAppHostPlatform.Task(name)` returns Enabled, Disabled, Missing or Unknown. `TaskRunning(name)` returns Running, or null when it cannot be read (`AppHostPlatform.cs:126-130, 582-650`). Neither returns the last run time or the last result. | One new read, `TaskRun(name)`, gives Running, LastRunUtc and LastResult so the restart can tell when the task ended (D-6). |
| Maintenance leaves the task disabled | The CARD-1744 end state is: marker present, `Antiphon AppHost` disabled, watchdog disabled (`apphost-runbook.md:371`). Today restart never reads the task, so it would relaunch even in maintenance. | A disabled task is refused before any stop (D-2). Rollback R-1 must enable the task before it restarts (S3). |
| Launch activity follows the task | `AppHostDeadLaunch.Activity` already returns Present while the task is Running (`AppHostCommon.cs:469-471`). The watchdog skips while it is Running (`AppHostWatchdog.cs:12`). | The dead-launch proof and the watchdog need no change. |
| dev-aspire honours the restart lock | dev-aspire takes and removes only `apphost.launch.lock`. It never reads `apphost.restart.lock` (`DevAspire.cs:10-12`). | A dev-aspire started by the task is not blocked by the restart's own lock. |
| Callers of restart | The CLI (`AppHostCommands.cs:46-52`), the watchdog (`AppHostWatchdog.CaptureRestart`, with default options) and deploy-local (`DeployLocal.cs:126-135, 165`, which can forward `--no-build`/`--allow-worktree`). | All three get the handoff. `deploy-local --no-build` becomes a refused restart, so the verdict is `refused` (D-3). |
| Fakes | `AppHostWorld` (`tests/Antiphon.Tests/Scripts/AppHostWorld.cs`, linked into `Antiphon.Tests.Scripts`) is the only implementer of `IAppHostPlatform` besides `AppHostOs`. It reports any task it does not know as Missing. | S1 adds `TaskRun`, registers `Antiphon AppHost` as Enabled by default, and simulates `schtasks /Run` and `/End`. |

## Decisions

- **D-1 Hand off to the existing task with `schtasks /Run`.** Reason: the task already owns a dev-aspire launch outside any
  caller's Job, it is the CARD-1744 maintenance switch, and `RunnerRestartOs` is prior art. Rejected: `CREATE_BREAKAWAY_FROM_JOB`
  (ACCESS_DENIED without BREAKAWAY_OK). Rejected: registering a one-shot task per restart, as was done by hand on 2026-12-23. It needs
  registration rights, leaves task litter, and bypasses a disabled `Antiphon AppHost`. Rejected: `dev-aspire --direct` plus
  `task-apphost-start.ps1` (they duplicate `autostart-apphost`). Rejected: the COM `IRegisteredTask.Run` (more interop for the
  same effect).
- **D-2 Admission before any lock or stop (restart only, not `--stop-only`).** Read `platform.Task(AppHost.LogonTaskName)` and
  `platform.TaskRun(...)` once, right after the phone-home refusal. Exit 3 with `Nothing was killed.` and no lock written when the
  task is Missing, Disabled or Unknown (Task Scheduler unreadable, or off Windows), or when it is Running (a launch is already
  in flight, and `/Run` would be ignored). Rejected: falling back to `StartCli` when the task is missing (it silently brings back
  the Job bug and bypasses maintenance). Rejected: enabling the task automatically (bypasses maintenance).
- **D-3 `--no-build` without `--stop-only` is refused with exit 3.** Reason: the task's action is fixed. Silently ignoring the
  flag gives a full restore and npm run that the caller asked to skip. Rejected: ignore and document. Rejected: a task argument
  (that would change the scheduled task, which is out of scope). The option and the Usage string stay, so a stop-only
  `--no-build` still parses. `deploy-local --no-build` now ends `DEPLOY VERDICT: refused`. Its code is unchanged.
- **D-4 `--allow-worktree` without `--stop-only` is refused with exit 3.** Reason: the task launches only the checkout it was
  registered from. Run from a linked worktree, a restart would kill the canonical stack and relaunch a different source, then fail
  the SHA check. Stop-only from a linked worktree stays allowed. Rejected: passing the flag through (not possible).
- **D-5 Task-end failure detection.** Let `before` be the `TaskRun` read taken at admission. The task has ended when a fresh read
  shows `Running == false`, `LastRunUtc != before.LastRunUtc` and a `LastResult`. A non-zero result before the backend is
  healthy ends the wait with exit 1 and removes the lock, but only when no fresh launched AppHost is Alive. The fresh AppHost is
  `LaunchedPid` with the stale pid stamp. Reason: `autostart-apphost` exits 1 after its own 180 s health timeout, while a slow
  build can still be coming up, and releasing the lock then would invite a watchdog teardown over a live launch (CARD-0075). With
  a live fresh AppHost the ordinary wait continues: it ends in success, exit 5, or a no-progress timeout that keeps the lock.
  Rejected: dropping the launcher check (every task failure would become a 150 s no-progress exit that keeps the lock for 15
  minutes). Rejected: "seen Running once" (misses a failure that finishes inside the 3 s poll). Rejected: comparing against
  the clock (LastRunTime has a resolution of one second and is local time; inequality with the admission read needs neither).
- **D-6 One new platform read.** Add `public sealed record AppHostTaskRun(bool? Running, DateTime? LastRunUtc, int? LastResult)`
  and `AppHostTaskRun TaskRun(string name)` on `IAppHostPlatform`. `AppHostOs` reads them through the existing COM path:
  `AppHostTasks.Find`, then `State == 4`, `LastRunTime.ToUniversalTime()` and `LastTaskResult`. A missing task gives
  `(false, null, null)`; an unreadable one, or off Windows, gives all nulls. Rejected: parsing `schtasks /Query` (the text depends
  on the locale). Rejected: adding fields to `AppHostTaskInfo` (it would change record equality for every current caller).
- **D-7 The task adapter is the restart's `IAppHostChild`.** A private class in `AppHostRestart`: `HasExited` and `ExitCode`
  as in D-5, `Pid` 0 (unused), and `Stop()` is `platform.Run("schtasks.exe", ["/End","/TN",name], 30)` with its result ignored.
  The existing build-failed and dead-launch branches keep calling `child.Stop()`. Set `state.KeepLock = true` only after `/Run`
  succeeds.
- **D-8 `/Run` failure.** A non-zero exit or a timeout from `schtasks /Run` gives exit 1 and removes the lock. The message says
  the AppHost is stopped, gives the first line of the schtasks output, and points at `Start-ScheduledTask -TaskName 'Antiphon AppHost'`
  after the cause is fixed.
- **D-9 Progress and messages.** `logs/autostart-apphost.log` replaces the two `apphost-launcher-<tag>.out/.err` files in the
  progress snapshot and in the failure hints. The relaunch line becomes `  starting scheduled task 'Antiphon AppHost'...`. The
  task-failure line becomes `AppHost task 'Antiphon AppHost' ended with result <n> before health was confirmed; removing this
  restart's lock.` Exit codes and lock semantics are otherwise unchanged.
- **D-10 Every caller behaves the same.** No check of Job membership, console or caller type. A human console restart also goes
  through the task. Visible differences for a human: no browser opens (the task passes `--no-browser`); the AppHost gets the task's
  logon environment and run level, not the console's; dev-aspire's output goes to `logs/autostart-apphost.log`. Rejected: hand off
  only when inside a Job (two paths, and the console path would keep the maintenance bypass).
- **D-11 Scope.** Unchanged: the watchdog, autostart-apphost, dev-aspire, install-autostart, deploy-local code and every
  scheduled task. Docs change in S3.

## Exit paths and the restart lock

| Path | Exit | Lock |
|---|---|---|
| Worktree guard, phone-home, D-2 task admission, D-3/D-4 flag refusals, `--what-if` without stop-only | 3 | never written |
| Launch lock held / restart lock held | 3 | not taken (unchanged) |
| SHA admission refusals inside `Restart` (before any stop) | 3 | taken, released in `finally` (unchanged) |
| `--stop-only` done | 0 | released (unchanged) |
| `schtasks /Run` failed or timed out (D-8) | 1 | released (`KeepLock` still false) |
| Exception after teardown (IOException etc.) | 1 | released unless `/Run` had succeeded (then kept: launch may be in flight) |
| Build failed in `apphost.log` | 1 | released, task ended (unchanged) |
| Task ended non-zero before health, no live fresh AppHost (D-5) | 1 | released |
| Fresh AppHost dead and nothing on 17202 | 1 | released, task ended (unchanged) |
| No progress / hard cap, client not 200, health lost | 1 | kept (unchanged) |
| DCP dependency timeout | 4 | kept (unchanged) |
| Healthy, SHA mismatch or checkout moved | 5 | kept (unchanged) |
| Healthy, SHA match, client 200 | 0 | released (unchanged) |

`held.Release(state.KeepLock)` in `Run`'s `finally` stays the single release point.

## Slices and witnesses

### S1. Seam, fake and failing witnesses (commit red)

- `scripts/lib/Antiphon.Nightly/AppHostPlatform.cs`: add the `AppHostTaskRun` record and `IAppHostPlatform.TaskRun`. Implement
  `AppHostOs.TaskRun` plus `AppHostTasks.LastRun(name)` (D-6). Nothing calls it yet.
- `tests/Antiphon.Tests/Scripts/AppHostWorld.cs`: the constructor registers `Tasks[AppHost.LogonTaskName] = ("Enabled", "State=Ready")`.
  Add `TaskRun(name)`, returning settable `LogonTaskLastRunUtc` / `LogonTaskLastResult` with `LogonTaskRunning`. In `Run`,
  simulate `schtasks.exe /Run /TN <name>`: record it, return `TaskStartResult` (default exit 0), and on success set
  `LogonTaskLastRunUtc = UtcNow`, `LogonTaskRunning = ChildExit == null`, `LogonTaskLastResult = ChildExit ?? 0x41301`, then invoke
  `OnLaunch`. Record `/End` as `task-end`. Existing tests never call schtasks, so they are unaffected at S1.
- New `tests/Antiphon.Tests.Scripts/Scripts/AppHostRestartTaskHandoffTests.cs` (`[Category("Unit")]`, namespace
  `Antiphon.Tests.Scripts`), the 12 witnesses V-1 and R-1..R-11 below. All 12 are red at S1 because the product still calls `StartCli`.

### S2. The handoff (commit green)

- `scripts/lib/Antiphon.Nightly/AppHostRestart.cs`: D-2/D-3/D-4 admission, `/Run` in place of `StartCli` (D-1, D-8), the task
  adapter (D-5, D-7), progress files and messages (D-9). Update the file comment (relaunch, exit 1/3 meanings).
- `tests/Antiphon.Tests.Scripts/Scripts/AppHostRestartTests.cs`: re-point launch assertions (`launch dev-aspire` / `CliStarts`
  to the `schtasks.exe /Run` record; `child-stop` to `task-end`; the launcher-exit text to the D-9 task text). Delete
  `The_launch_passes_no_build_and_allow_worktree_and_rotates_the_log`, which R-6/R-7 replace, and keep its log-rotation
  assertions by moving them into V-1.
- `tests/Antiphon.Tests/Scripts/DeployLocalTests.cs`: the in-process restart case drops `"--no-build"` and asserts the task start
  instead of `CliStarts == ["dev-aspire","--no-build"]`.

### S3. Docs (runbook caveat and rollback order)

- `docs/apphost-runbook.md`: replace "Checkout limitation (CARD-0381)" (lines 111-123) with "Task handoff (CARD-0427)". The new
  paragraph says that restart tears down, then starts `Antiphon AppHost` (`schtasks /Run`), so the AppHost is owned by Task
  Scheduler for any caller, agent session included. It refuses with exit 3, nothing killed, when the task is missing, disabled,
  unreadable or running, and on `--no-build`/`--allow-worktree` without `--stop-only`. dev-aspire output is in
  `logs/autostart-apphost.log`. Keep the Job Object rule paragraph. Update exit rows 1 and 3, the restart-lock row (task ended
  non-zero instead of launcher exited non-zero), "What was measured" item 1, and the CARD-1744 maintenance section: rollback needs
  the task enabled before the restart.
- `docs/docker-stack.md` Rollback R-1: re-add the secret, **enable the logon task `Antiphon AppHost`**, run `restart-apphost`, then
  `set-apphost-maintenance --clear`. Keep the literal `R-1` and the existing pins.
- `docs/bootstrap.md:724` gotcha: "it spawns `dev-aspire` detached" becomes "it starts the `Antiphon AppHost` scheduled task", and
  "a nonzero launcher exit" becomes "the task ending non-zero".

## Existing tests affected

Impacted-classes lookup (CARD-1782), `scripts/antiphon impacted-classes --path <the S1-S3 files>` at the base: kinds
`apphost-graceful-stop, nightly-live-lane, test-fixture-cleanup, test-lane-category`. The lookup is for impact analysis only. Under
the 2026-11-30 rule the rows below are what Code runs, and rc qualification covers the rest.

| Class | Project | Change |
|---|---|---|
| `AppHostRestartTests` | Antiphon.Tests.Scripts | Re-pointed in S2. One method deleted (36 to 35 results). |
| `AppHostCommonTests` | Antiphon.Tests.Scripts | None expected: C6 and T5 restart through the world's default Enabled task. Run as regression. |
| `DeployLocalTests` | Antiphon.Tests | One case edited in S2. |
| `AppHostWorktreeGuardTests` | Antiphon.Tests | None: the linked-worktree refusal comes before D-2/D-3. Run as the ordering regression. |
| `DockerStackDocumentationTests` | Antiphon.Tests.Invariants | None: pins `R-1` and the CARD-1744 section words, which S3 keeps. |
| `AntiphonCliLauncherTests` | Antiphon.Tests | None: it parses options only, and Usage is unchanged. Not run. |

No migration, public DTO or route, operation label, remote script function or statement budget is touched.

## Known issues

- **K-1** An operator who disables or deletes the task between admission and `/Run` gets exit 1 with the stack stopped and the
  lock released. That is an outside writer, so it is not re-checked (CARD-2590). schtasks refuses a disabled task, so this still
  cannot bypass maintenance.
- **K-2** A task registered from another checkout launches that checkout. The SHA check then exits 5. It is not checked at
  admission; `install-autostart` registers from the canonical checkout.
- **K-3** Environment and run level come from the task, not the caller (D-10). A variable set only in the caller's shell, for
  example `ANTIPHON_SKIP_DEV_POSTGRES`, no longer reaches the AppHost.
- **K-4** A Docker wait longer than 150 s logs no progress, so the restart exits 1 and keeps the lock (launch in flight). That is correct.
- **K-5** The task's settings say restart on failure, twice, 5 minutes apart. Whether a non-zero exit of `autostart-apphost` triggers
  that is unverified. If it does, autostart does nothing while 17202 listens. CP-M records `Get-ScheduledTaskInfo` once.
- **K-6** If the teardown leaves 17202 occupied, autostart does nothing and exits 0, and the old server answers. A same-SHA old
  server would then read as success. dev-aspire had the same gap (the second AppHost failed to bind). Not new.
- **K-7** That `run-apphost` survives `autostart-apphost` exiting inside the task rests on the logon path working in production.
  CP-M is the proof.
- **K-8** The desktop task may be disabled now (investigation uncertainty). After activation, restart then refuses with exit 3
  until the operator enables it (see Activation).

## Performance budget

Measured on server2 (Linux, shared load, 6 of 10 seats occupied) at base `afa7e44468`. Builds go through the build slot in
native outputs.

- **Selection.** CP-1: three classes in `Antiphon.Tests.Scripts`. CP-2: two classes in `Antiphon.Tests`. CP-3: one class in
  `Antiphon.Tests.Invariants`. No downstream projects.
- **Measured.** `Antiphon.Tests.Scripts` build 61 s. `AppHostRestartTests` 36 results, 7.4 s test duration, 14.6 s wall.
  `AppHostCommonTests` 16 results, 3.9 s, 8.6 s wall. Both together 52 results, 5.4 s, 9 s wall. `Antiphon.Tests.Invariants` build
  18 s; `DockerStackDocumentationTests` 22 results, 2.0 s, 6 s wall. `Antiphon.Tests` build 1512 s held in the slot (cold native output, alongside another
  worker's `Antiphon.Tests` build); `DeployLocalTests` + `AppHostWorktreeGuardTests` 33 results, 13.5 s test duration, 79 s
  wall. Sample: one or two runs each. Treat it as provisional;
  Code records the CP receipts' durations.
- **Phases.** There is no container, database, migration or host startup. `AppHostWorld` is a temp directory per test with a fake
  clock (`world.Clock`, `world.Host().Sleep` advances it), so every product deadline (`--timeout-sec`, `--max-wait-sec`, the 3 s
  poll, the graceful-exit wait) runs on fake time. Host speed cannot decide a verdict. The new tests keep `--timeout-sec` at 60 or
  less, which is fake seconds.
- **Process starts per test.** Zero in the new class: schtasks, health and git are all fakes. Existing exceptions are unchanged:
  `AppHostWorktreeGuardTests` runs real git (about 6 starts per test), and the CARD-0716 loopback rows open sockets.
- **Setup sharing.** No expensive setup; one world per test, disposed.
- **Artifacts.** Checkpoint receipts under the run's ignored `.antiphon/` output.
- **Timeouts.** CP-1 row 3 min: build 61 s plus run about 15 s ≈ 76 s, doubled to 152 s, rounded up. CP-2 row 55 min: 1512 s + 79 s ≈ 26.5 min, doubled to 53 min, rounded up. The `Antiphon.Tests` compile dominates it. It
  stays under 30 min, but if a run goes past 30 min, file a Debug task with the receipt timings (test-performance-standards). CP-3 row 2 min: 18 s + 6 s, doubled, rounded up to the tool's minute. No test-level `[Timeout]` added. No
  selection approaches 30 minutes.

## Verification design

The test-design stage is folded into this plan, which carries the checkpoints and positive controls.

### Proves it works now

- **V-1** `Relaunch_starts_the_apphost_task_and_never_the_cli`: default world, `--timeout-sec 8`. Exit 0. The trace holds
  `run schtasks.exe /Run /TN Antiphon AppHost` exactly once and `CliStarts` is empty. The output contains `starting scheduled task 'Antiphon AppHost'`.
  The restart lock is removed, and `apphost.log` rotated to `.1`/`.2` (moved from the deleted passthrough test). The graceful stop
  and stop-tree come before the `/Run` record in the trace.

### Guards the regression

| Guard | Witness | Assertion |
|---|---|---|
| G-1 missing task refused | R-1 `Missing_task_refuses_before_any_stop` (`world.Tasks.Remove(LogonTaskName)`) | exit 3; text names the task and `install-autostart --apphost-only`; `Nothing was killed.`; counts of `graceful`, `stop-tree`, `stop-id`, `schtasks` are 0; no `apphost.restart.lock` |
| G-2 disabled task refused (maintenance) | R-2 `Disabled_task_refuses_before_any_stop` | as R-1, text names disabled and CARD-1744 |
| G-2b watchdog cannot bypass | R-3 `Watchdog_restart_with_a_disabled_task_refuses` (`AppHostWatchdog.CaptureRestart`) | ExitCode 3; no `graceful`/`stop-tree`/`schtasks` |
| G-3 unreadable task refused | R-4 `Unreadable_task_refuses_before_any_stop` (state `Unknown`) | as R-1 |
| G-4 running task refused | R-5 `Running_task_refuses_before_any_stop` (`LogonTaskRunning = true`) | as R-1, text says a launch is in flight |
| G-5 `--no-build` refused | R-6 `No_build_without_stop_only_refuses` | exit 3, nothing stopped, no lock; then `--stop-only --no-build` on a fresh world exits 0 with the stop recorded and no `schtasks` |
| G-6 `--allow-worktree` refused | R-7 `Allow_worktree_without_stop_only_refuses` | exit 3, nothing stopped, no lock |
| G-7 relaunch goes through the task | V-1 | above |
| G-8 `/Run` failure | R-8 `A_task_start_failure_is_exit_1_with_the_lock_removed` (`TaskStartResult` exit 1, output `ERROR: The task is disabled.`) | exit 1; text says the AppHost is stopped and quotes the schtasks line; lock removed; `CliStarts` empty |
| G-9 task ended non-zero | R-9 `A_task_that_ends_nonzero_before_health_ends_the_wait_and_removes_the_lock` (`OnLaunch = null`, `ChildExit = 7`) | exit 1 before the 60 s window (fake clock advanced < 60 s); D-9 text with 7; lock removed |
| G-10 a stale last result is not this launch | R-10 `A_previous_task_result_is_not_this_launchs_failure` (pre-set `LogonTaskLastResult = 1`, `LogonTaskLastRunUtc = UtcNow - 1h`; the `/Run` hook leaves both unchanged and `LogonTaskRunning = false` on the first two reads, then sets them as on a normal start) | exit 0 |
| G-11 task failure with a live fresh AppHost keeps waiting | R-11 `A_task_failure_with_a_live_fresh_apphost_keeps_waiting` (`OnLaunch` writes a fresh `apphost.pid` 6001 into `AlwaysAlive` and sets `ChildExit = 1`; health turns 200 after two polls via `Http`) | exit 0; no D-9 failure text |

### Positive controls

Each control is one mutation of S2's `AppHostRestart.cs`, run red with the exact method filter and then restored. The Mutation
stage (SourceLanding) executes them. Code runs the S1 red and the S2 green only.

| PC | Mutation | Expected red |
|---|---|---|
| PC-1 | Treat Missing as admissible | R-1 (exit not 3 / `graceful` recorded) |
| PC-2 | Drop Disabled from the refusal | R-2 and R-3 |
| PC-3 | Treat Unknown as admissible | R-4 |
| PC-4 | Skip the Running check | R-5 |
| PC-5 | Remove the `--no-build` refusal | R-6 |
| PC-6 | Remove the `--allow-worktree` refusal | R-7 |
| PC-7 | Restore `platform.StartCli(devArguments, ...)` in place of `/Run` | V-1 |
| PC-8 | Ignore the `/Run` exit code | R-8 |
| PC-9 | Pass `null` as the child (no task-end check) | R-9 (no-progress, lock kept) |
| PC-10 | Drop the `LastRunUtc != before.LastRunUtc` term | R-10 (exit 1) |
| PC-11 | Drop the live-fresh-AppHost term | R-11 (exit 1) |

PC-2 is one mutation with two witnesses, R-2 and R-3. Each is method-scoped in its own red run:
`/*/*/AppHostRestartTaskHandoffTests/<Method>`.

### Inspection (Review)

- `AppHostRestart` has no remaining `StartCli` call (`grep -n StartCli scripts/lib/Antiphon.Nightly/AppHostRestart.cs` is empty).
- The admission is read once, before `TakeRestart` and before `Restarting Antiphon AppHost...`. There is no recheck later (CARD-2590).
- `KeepLock = true` is set only after a successful `/Run`.
- No reading of Job, console or environment that would split the human path from the agent path (D-10).

### Out of scope

The real Job escape, Task Scheduler semantics (K-5, K-7) and the desktop task's current state cannot be shown on server2. CP-M
covers them.

### Cost

CP-1 about 76 s, CP-2 about 27 min (build-bound), CP-3 about 24 s per run with warm builds. Code runs CP-1 at S1 (red) and S2 (green),
CP-2 at S2, and CP-3 at S3. Floor: four row runs, about 30 min plus slot wait. PCs: 11 method-scoped red runs on
one reused build in the Mutation stage, about 15 s each plus one 61 s build per mutation (CARD-1627: one lease per build).

### Checkpoints

Lane: **Any**, with no runner or platform pin. Every test is a fake-world unit test (`GET /api/runner-defaults` revision 2 has
global default `server2`; `GET /api/session-runners` lists eligible `desktop` (windows) and `server2` (linux)). The filters
were checked for suffix collisions: exactly one class each matches `AppHostRestartTaskHandoffTests*`, `AppHostRestartTests*`,
`AppHostCommonTests*`, `DeployLocalTests*`, `AppHostWorktreeGuardTests*` and `DockerStackDocumentationTests*`.

totalTimeoutMinutes: 60
totalTimeoutOverrideReason: CARD-0427 three rows at about twice their measured server2 cost, rounded up.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests.Scripts -> bin-c0427-scripts/` | restart-handoff | `/*/Antiphon.Tests.Scripts/(AppHostRestartTaskHandoffTests*)\|(AppHostRestartTests*)\|(AppHostCommonTests*)/*` | V-1, R-1..R-11, existing restart, Review 1452516d A-1 | 64 executed, 0 failed | 64 | 3 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c0427-tests/` | restart-callers | `/*/Antiphon.Tests.Scripts/(DeployLocalTests*)\|(AppHostWorktreeGuardTests*)/*` | deploy-local restart, linked-worktree ordering | 33 executed, 0 failed | 33 | 27 |
| CP-3 | S3 | `tests/Antiphon.Tests.Invariants -> bin-c0427-inv/` | runbook-docs | `/*/Antiphon.Tests.Invariants/DockerStackDocumentationTests/*` | S3 docs keep the pins | 22 executed, 0 failed | 22 | 2 |

Review round 1 repair (1452516d): CP-1 gains `A_still_running_result_is_not_an_end` (A-1, 64). CP-2 stays 33: `No_build_or_a_linked_allow_worktree_refuses_before_postgres_the_restart_or_the_verification` (D-1) replaces `Allow_worktree_warns_then_restarts_verifies_and_compares_in_that_order`, whose behaviour D-1 forbids.

Review round 2 repair (3c93bc81 D-3): `Running_task_refuses_before_any_stop` (CP-1, still 64) now asserts the running-task stop guidance: LastRunTime more than 30 minutes old (at least twice the autostart waits, 300 + 120 + 180 s), both logs quiet, no launch lock and no `/health`.

S1 red evidence: run CP-1's build and filter at the committed S1 SHA. The expected result is 64 executed (12 new plus 36 plus 16)
and exactly the 12 new methods failed on their assertions. A build error or zero tests is not red. Then run the table at the
committed S2 SHA, and CP-3 at S3. Validate the import once:

```sh
plan=docs/superpowers/plans/2026-12-24-card-0427-restart-apphost-task-handoff-plan.md
scripts/antiphon build-slot --label c0427-import -- scripts/antiphon checkpoints import --plan "$plan" --out .antiphon/card0427-plan-import.yaml
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1,CP-2 --expected-source-sha "$(git rev-parse HEAD)" \
  --row-timeout 55m --total-timeout 60m --total-timeout-override-reason "CARD-0427 Antiphon.Tests compile at twice measured server2 cost"
scripts/antiphon checkpoints run --plan "$plan" --rows CP-3 --expected-source-sha "$(git rev-parse HEAD)" \
  --row-timeout 2m --total-timeout 2m
```

### CP-M: manual desktop proof (not a checkpoint row)

This runs on the desktop, done by the operator or the orchestrator after activation. It is the only real proof that the
AppHost escapes the Job.

1. `Get-ScheduledTask -TaskName 'Antiphon AppHost'`: State Ready (not Disabled, not Running). If it is Disabled, stop and ask the
   operator (K-8). Do not enable it as part of this proof.
2. From a desktop agent session: `scripts\antiphon.cmd restart-apphost --expected-server-sha <canonical HEAD>`. Expect exit 0 and the
   line `starting scheduled task 'Antiphon AppHost'`.
3. End that agent session so its Job closes.
4. From an independent shell, at least 60 s later: `GET http://localhost:17202/health` returns 200; `GET /api/version` returns the
   SHA from step 2; `Get-Process -Id (Get-Content logs\apphost.pid)` is alive; `Get-ScheduledTaskInfo 'Antiphon AppHost'` shows
   `LastTaskResult` 0 and record `LastRunTime` (K-5).
5. Record the four observations on the card.

### Operator guide and activation

- No server restart, no runner rollout, no scheduled-task change. The change lives in the scripts CLI, which the launcher rebuilds
  when its sources change. It takes effect once the canonical desktop checkout contains it, which means once it reaches the
  `rc/YYYY-MM-DD` line that checkout tracks. A master-only land does not activate it.
- Before relying on it, the operator checks the desktop task state. Until the CARD-1744 window ends, `Antiphon AppHost` should be
  Enabled (the logon autostart). If it is Disabled, every restart refuses with exit 3 and stops nothing until the operator enables
  it. After the window, Disabled is the intended end state, and the R-1 rollback enables it first (S3).
- Interim, until activation (from the investigation, untested): run `restart-apphost --stop-only`, then
  `schtasks /Run /TN "Antiphon AppHost"`, then check `GET /api/version`.

### Existing tests affected

See the section above. Migrations, DTOs, routes, operation labels, remote scripts and statement budgets: none.

## Merge-tree

`git merge-tree --write-tree origin/master HEAD` after `git fetch origin master`: clean (tree `d50ace423e0512e0b8e83ccb054960e55fa5fbd3`,
origin/master `b1b0d2d947f5006727776157d2ccbca6593024d6`, plan commit `caa114dbe4dde1ae7bd0b2763e81d41bba2e36e2`). No file the slices touch changed
on master between the base and that tip. The import (`checkpoints import`, 3 rows) succeeded. Two warnings: CP-2's derived row
timeout is 81 minutes, which the CLI `--row-timeout 55m` replaces, and the explicit 60-minute total is below the derived 74. The
manifest carries `totalTimeoutOverrideReason` for that.


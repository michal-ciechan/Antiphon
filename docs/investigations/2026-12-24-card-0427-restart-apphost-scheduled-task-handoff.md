# CARD-0427: restart-apphost does not hand the launch to Task Scheduler

Date: 2026-12-24. Tree: `origin/master` 6fc25c5871d84524b15da030b1d74b79d4d5a86b. Investigate only; no product code changed.

## Verdict

**Not fixed. No landed card supersedes it.** The gap the card describes is still there, although the code it names has
moved. The PowerShell scripts are now thin launchers over the C# `antiphon-scripts` CLI (unit 31 of
`docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md`). The launch still inherits the caller's Job Object. That
matches the 2026-12-23 incident: the orchestrator had to restart AppHost by hand through a one-shot Scheduled Task.

## Mechanism (from the code on this tree)

1. `scripts/restart-apphost.ps1` only forwards its arguments to `AppHostRestart` (`scripts/restart-apphost.ps1:45`).
2. After the teardown, `AppHostRestart` relaunches with `platform.StartCli(["dev-aspire", ...])`
   (`scripts/lib/Antiphon.Nightly/AppHostRestart.cs:366-375`).
3. `AppHostOs.StartCli` calls `QualificationOs.Start` (`scripts/lib/Antiphon.Nightly/AppHostPlatform.cs:253-259`), which
   calls `CreateProcessW` with flags `0x10 | 0x400 | 0x80000`. Those are CREATE_NEW_CONSOLE, CREATE_UNICODE_ENVIRONMENT and
   EXTENDED_STARTUPINFO_PRESENT. CREATE_BREAKAWAY_FROM_JOB (0x01000000) is not among them
   (`scripts/lib/Antiphon.Nightly/QualificationHost.cs:502-504`). A new console does not take the child out of the
   caller's Job.
4. `DevAspire` then starts the long-lived `run-apphost` wrapper through the same `StartCli`
   (`scripts/lib/Antiphon.Nightly/DevAspire.cs:297`), so the AppHost lands in the same Job.
5. Agent shells run inside Jobs with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE and without JOB_OBJECT_LIMIT_BREAKAWAY_OK
   (`src/Antiphon.Agents.Pty/ModernConPtyConnection.cs:738-750`, assigned at `:257`; `src/Antiphon.Agents.Pty/WindowsJobObject.cs:51-55`).
   When the agent's Job closes, the restarted AppHost dies with it. This is the runbook's measured failure 1
   (`docs/apphost-runbook.md:375-377`).
6. Adding CREATE_BREAKAWAY_FROM_JOB would not work on its own. Without BREAKAWAY_OK, `CreateProcess` returns
   ERROR_ACCESS_DENIED; `src/Antiphon.PtyHost/Win32ProcessSpawner.cs:23-34` already handles exactly that case. The only way
   out is a broker outside the Job, and Task Scheduler is the one the repo already uses.

Prior art in the repo:
- `RunnerRestartOs` already restarts the runner's logon task with `schtasks.exe /Run /TN <task>`
  (`scripts/lib/Antiphon.Nightly/RunnerRestartOs.cs:216-223`).
- The "Antiphon AppHost" logon task already runs `autostart-apphost`
  (`scripts/lib/Antiphon.Nightly/AutostartInstall.cs:23`). That command waits for Docker. It does nothing if 17202 is
  already listening. Otherwise it runs `dev-aspire --no-browser` in its own process and exits once `/health` answers.
  That is already a dev-aspire launch owned by the task, so the card's proposed `dev-aspire --direct` and
  `scripts/task-apphost-start.ps1` are not needed.
- The watchdog already skips while that task is Running (`scripts/lib/Antiphon.Nightly/AppHostWatchdog.cs:12`).

## Smallest correct fix (for Plan; not implemented)

Only `AppHostRestart`'s relaunch step changes.
- Before any kill or graceful stop, read the state of the `Antiphon AppHost` task (`IAppHostPlatform` already exposes
  task state). If the task is Missing or Disabled, refuse with exit 3 and kill nothing. Disabled is the CARD-1744
  maintenance end state.
- After the teardown, start that task (`schtasks /Run`, as `RunnerRestartOs` does) instead of `StartCli(dev-aspire)`. Keep
  the current wait: launch log, pid file, URL file, `/health`, SHA check with exit 5. In place of the child process, the
  launcher-failure check uses the task: it is no longer Running and its last result is non-zero.
- `--no-build` and `--allow-worktree` are not passed through, because the task's action is fixed. Restart already refuses
  linked worktrees. `--no-build` either becomes a refusal or is documented as ignored under the handoff. Plan decides.
- Then rewrite the "Checkout limitation (CARD-0381)" paragraph (`docs/apphost-runbook.md:111-123`) to describe the
  handoff.

## Verification rows (proposed)

| Row | What | Where |
|---|---|---|
| CP-1 | A new `AppHostWorld`-based class in `tests/Antiphon.Tests/Scripts/`. Restart starts the `Antiphon AppHost` task and never calls `StartCli(dev-aspire)`. If the task is Missing or Disabled, restart exits 3 with no GracefulStop or StopTree recorded. If the task fails to start, restart exits 1 and the restart lock is released. Red at the base, green after the fix. | server2, one exact class filter |
| CP-2 | The existing `AppHostWorktreeGuardTests` and `DevAspireTests` still pass. They cover the refusal and lock behaviour this change sits next to. | server2 |
| CP-3 (manual, Windows) | Run `scripts\antiphon.cmd restart-apphost` from an agent session. End that session, then confirm `/health` and `/api/version` still answer and `logs/apphost.pid` is alive. This is the only real proof of escaping the Job. | desktop, operator or orchestrator |

## Activation

No server restart and no runner rollout. The change is in the scripts CLI, and the launcher rebuilds that CLI when its
sources change (`docs/apphost-runbook.md` "Scheduled Tasks"). The fix takes effect once the canonical desktop checkout
contains it, which means it has to reach the `rc/YYYY-MM-DD` line that checkout tracks. Applying it needs no AppHost
restart. CP-3 performs one restart deliberately.

## Remaining uncertainties

- From server2 I could not check whether the desktop's `Antiphon AppHost` task is enabled right now, or what principal
  and logon type it runs under. I also could not tell why the orchestrator registered a one-shot task on 2026-12-23
  instead of starting this one. One possible reason is that the task is disabled.
- The claim that the task's own Job does not kill `run-apphost` when `autostart-apphost` exits is supported only by the
  logon path having worked in production. I did not re-measure it here.
- CARD-1744 is still InProgress (`docs/docker-stack.md:1762`). After its window, restart-apphost becomes only the
  rollback path, and the task is disabled by design. Under that design the exit-3 refusal is the correct behaviour.

## Not done, noted

- A possible interim manual path, untested: `restart-apphost --stop-only` (it only kills, so running it inside the
  agent's Job is fine), then `schtasks /Run /TN "Antiphon AppHost"`, then check `GET /api/version`. It works only if the
  task is enabled.

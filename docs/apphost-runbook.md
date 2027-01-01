# Canonical local restart

Run commands from the main checkout. For a new machine, complete the
[bootstrap prerequisites and task registration](bootstrap.md#machine-steps)
first. Establish port/process ownership before stopping anything.

| Port | Service |
|---|---|
| 17280 | Postgres (`antiphon-postgres`), always-on Docker, outside Aspire |
| 17202 | API |
| 17203 | Client, built bundle by default |
| 17204 | Session-runner, separate daemon |
| 17205 | Aspire dashboard |

## First start and AppHost restart

First start, with nothing listening on 17202 and no launch already in flight:

```powershell
Start-ScheduledTask -TaskName 'Antiphon AppHost'
```

The registered action runs `scripts/autostart-apphost.ps1` under the hidden
PowerShell host, preserving its inherited PATH. The command waits for Docker
and Postgres, then runs `dev-aspire --no-browser` in its own process. Task Scheduler starts it
outside the shell that requested the start. If the task is missing, register it
with `scripts\antiphon.cmd install-autostart --apphost-only` under an account
permitted to register tasks; do not improvise a tool-session launch.

For the usual case, where AppHost may already be running:

Orchestrators may perform this restart without human confirmation under [the operational autonomy policy](orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout).

```powershell
scripts\restart-apphost.ps1
scripts\restart-apphost.ps1 -ExpectedServerSha <full-intended-head>
```

This is the canonical teardown: it stops the AppHost tree and its API, client,
dashboard and other owned resources, then relaunches and waits for API health,
a matching `GET /api/version` SHA (CARD-0495), and HTTP 200 from the client root.
Default expected SHA is
source-root HEAD, never the caller's cwd. SHA equality is committed-build provenance, not dirty-file attestation.
Postgres, the runner on 17204, and live detached pty-host / herdr sessions survive.
The relaunch runs the `Antiphon AppHost` task (see the task handoff below), so the
AppHost inherits the task's logon PATH, not the caller's. On Windows, Aspire
resolves an absolute `node.exe` from that PATH and starts
`client/scripts/serve.mjs` with it. AppHost logs the inherited PATH length and
reports a missing Node executable during startup (CARD-2379).
Never run a second bare `dev-aspire`: the old process can keep the ports and
the new code never goes live. Linked worktrees refuse by default (exit 3);
return to the main checkout. `--no-build` and `--allow-worktree` are accepted
only with `--stop-only` (CARD-0427): the task's action is fixed and it launches
the checkout it was registered from. `--allow-worktree --stop-only` lets a linked
worktree stop the shared stack for an explicit test. `deploy-local` refuses
`--no-build`, and `--allow-worktree` from a linked worktree, with exit 3.

`--stop-only` uses that same graceful stop, the same AppHost port free, and the
same locks (`logs/apphost.restart.lock` and `logs/apphost.launch.lock`). It then
exits before `dev-aspire` and releases the restart lock, because no launch
child is left behind. Exit 3 stays a refusal and kills nothing. `--stop-only
--what-if` prints the stop and does not POST, take the restart lock, or launch.
Postgres on 17280 and the session runner on 17204 stay up. The cutover script
is the caller. The cutover is done (note of 2026-11-26): the CARD-1407 window ran on
2026-11-18 and the desktop database was removed on 2026-11-24
([teardown](investigations/2026-11-24-desktop-postgres-teardown.md)). Its scripts
(`scripts/cutover-postgres-server2.ps1`, `scripts/test-cutover-postgres-server2.ps1` and
`scripts/postgres-cutover-monitor.ps1`) are kept as PowerShell for reference only; do not run them.
The rest of this paragraph records how the window worked. Start that window with
`pwsh -File scripts/cutover-postgres-server2.ps1`. Default `-WhatIf`
changes nothing and ends with one `CONFIRM TOKEN <8 hex>` line.
`-Execute -ConfirmWindow -ConfirmToken <that token>` is the real window. If
`logs/apphost.down-on-purpose` already exists, the window refuses before it
enters maintenance; the operator clears that marker first. An enter that wrote the
marker and then failed names the marker and leaves it in place, and exit 2 means it
already existed (CARD-1417). A failed `keep-six -ClearHold` at window exit prints a
RECOVERY line naming the agent. `-TailnetPort` (default 5432) is the listener the
phase 0 probe connects to. The window gate is a challenge token, not a command-line scan
(CARD-1417, Review d6b441d2): run the preview with the `-Repository` you will execute against,
read its `CONFIRM TOKEN` line (first 8 hex characters of SHA-256 over the machine name, the UTC
date, the script file's own SHA-256 and the resolved `-Repository`), and pass it back as
`-ConfirmToken`. `-Execute` proceeds only when the bound `-ConfirmWindow` switch is set and the
token equals today's or yesterday's UTC token for the same `-Repository`; a window may cross
midnight. Nothing reads the process command line, so an abbreviation, a parameter value, a
Unicode dash, a wrapper, an in-process call or a `-Command` start cannot open the window without
the preview's token; every gate refusal exits 2 and prints the token again. `-Confirm` and
`-Conf` are ambiguous between `-ConfirmWindow` and `-ConfirmToken` and never bind. An ordinary
restart remains the command above.

Before that force-kill, and only after the restart lock is held and SHA admission
has passed, the script POSTs `http://localhost:17202/api/operator/shutdown` with
the operator token (`ANTIPHON_OPERATOR_TOKEN_FILE`, otherwise
`%LOCALAPPDATA%\Antiphon\operator-token`). The single request has **12 seconds**
to receive the HTTP 202 and its body, twice the longest `/health` response observed
on the loaded desktop (4–6 seconds, CARD-2209). The shutdown client does not
follow redirects. A redirect triggers the same forced cleanup as other HTTP errors.
The `shutdown-accept` entry in `LIVE_TIMING` captures the request duration in
milliseconds and its outcome before the PID wait. The restart writes the shutdown
report after tree and port cleanup. It waits up to 250 ms for the whole report
and stops using that output stream if the write fails or stalls.
After acceptance, `-GracefulStopTimeoutSec` gives the returned server PID a
separate exit wait (default 20 seconds). A forced stop reports either the
request failure and acceptance budget or the PID still alive after the exit wait.
`-SkipGracefulStop` goes straight to the kill. If an older server answers 404,
the script reports `unsupported` and forces the stop. Exit codes and both locks
are unchanged. Neither wait counts against `TimeoutSec`. The token is never printed.

**Job Object rule:** do not launch AppHost as a child of an agent tool job or
nested shell inside a kill-on-close Windows Job Object. Closing that job can kill
an apparently healthy stack. A new window is not proof of independent ownership.
Never use `-NoNewWindow`; `wt new-tab` also failed with `0x80070002` for titles
containing spaces in the recorded incident.

**Task handoff (CARD-0427):** `restart-apphost` tears down, then starts the
`Antiphon AppHost` scheduled task (`schtasks /Run /TN "Antiphon AppHost"`) instead of
starting `dev-aspire` itself. The task's `autostart-apphost` action runs
`dev-aspire --no-browser`, which starts the long-lived `run-apphost` wrapper (its pid is
`logs/apphost.pid`). The AppHost is therefore owned by Task Scheduler for any caller,
an agent session's kill-on-close Job included, and the restart keeps its health wait and
version-SHA check. dev-aspire's output is in `logs/autostart-apphost.log`. Before any lock
or stop, the restart refuses with exit 3 (`Nothing was killed.`) when the task is
missing (register it with `install-autostart --apphost-only`), disabled (maintenance,
which a restart never bypasses), unreadable or already running, and on `--no-build` or
`--allow-worktree` without `--stop-only` (the task's action is fixed). `--stop-only`
needs no task. A human console restart goes through the task too: no browser opens, and
the AppHost gets the task's logon environment, not the console's.

When the restart refuses because the task is already running, wait for that launch and check
`http://localhost:17202/health`. Stopping the task kills a launch still coming up (CARD-0075).
Stop it only when all of these hold: `Get-ScheduledTaskInfo -TaskName 'Antiphon AppHost'`
shows its LastRunTime is more than 30 minutes old (autostart's own Docker, Postgres and health
waits total 10 minutes, longer under load); `logs\apphost.log` and
`logs\autostart-apphost.log` have both stopped growing; no `logs\apphost.launch.lock` is held;
and `/health` does not answer. Then `Stop-ScheduledTask -TaskName 'Antiphon AppHost'` and
re-run `restart-apphost`.

## Restart only the runner

```powershell
scripts\antiphon.cmd restart-session-runner
```

The soft default stops the runner service; its live supervisor (the `run-daemon` command
behind the `scripts/run-daemon.ps1` launcher) rebuilds the `--build-project-dir` project and
launches the built executable. Never substitute
`dotnet run`: its Job Object can capture detached pty-hosts and kill them on
restart. Detached sessions are re-adopted from
`<SessionLogPath>/pty-hosts/manifests` and herdr sidecars. API, client, dashboard
and Postgres stay up.

Use `--hard` for a planned supervisor refresh. It checks the listener's path,
parent chain, start times and checkout-specific CLI command even if
`logs/session-runner.supervisor.pid` is missing. This file holds the PowerShell
launcher's PID. The supervisor restores a missing record on relaunch and checks
every 30 seconds while the service runs.

The refresh sets the desired state to `stopped` and stops only the verified
runner. Its wrapper and supervisor exit normally. The command waits for both
the **Antiphon Session Runner** task to be Ready and any verified AppHost
launcher to exit before restoring `running` and starting the task. Dashboard
Restart can leave an AppHost launcher even when the task owns the listener.
A successful hard restart reports the new supervising `dotnet` process
in `supervisor.pid`, `supervisor.startTimeUtc` and `supervisor.priority` in the
result JSON. Check for `Normal` when activating CARD-2895.

If ownership cannot be established, the command refuses before changing state.
If the task stays Running or a healthy listener lacks a verified replacement
supervisor, the command exits 1. Inspect the task action, checkout and PID
ownership first. If the runner was stopped and the launchers have exited,
retry `--hard` once the task is Ready. If supervision remains, in an approved
maintenance window run `Set-Content -Encoding Ascii logs\session-runner.state stopped`
from the canonical checkout. Stop only the verified runner process, never
its tree. Wait for all runner launchers to exit, remove only confirmed
stale PID files and retry `--hard` once the task is Ready.
For a confirmed stale registration, use the runner-only registration procedure
in an approved maintenance window from the canonical checkout. Registration
ends the old task and checks development Compose. A Ready task can leave a
runner for the hard restart to stop. Preserve detached sessions throughout.

```powershell
scripts\antiphon.cmd install-autostart --no-apphost
scripts\antiphon.cmd restart-session-runner --hard
scripts\antiphon.cmd check-daemon-build
```

The first desktop runner restart after SHA stamp activation must use
`scripts\antiphon.cmd restart-session-runner --hard`.
A soft restart can keep the old supervisor's build command and produce an
unstamped runner. After the restart, run `scripts\antiphon.cmd check-daemon-build` and
verify the full runner `build.commitSha` from `/capabilities` equals the checkout HEAD.

Switching that runner between the direct mode and `desktop-win` is this kind of
refresh. The `run-daemon` supervisor starts the service with `UseShellExecute`
false, so a soft restart keeps the supervisor's environment and does not
re-read `C:\Antiphon\runner\phone-home.json`. The file write, the `--hard`
restart, and the rollback order are the
[G1-G3 runbook amendment](superpowers/plans/2026-11-18-card-1744-runbook-g1-g3-amendment.md).
S4 (`e1b42f895`, in serving rc `bd34a7ff6da9`) makes
the `autostart-session-runner` command (the logon task's action since unit 61; tasks
registered earlier and the phase-1 clone start its launcher `scripts/autostart-session-runner.ps1`) check that path at
supervisor startup.
If present, it reads and validates the config for phone-home on 17204. If
absent, the default launch is direct on 17204. An unreadable or invalid config
is refused. The explicit `-PhoneHomeConfigPath` selects the phase-1 file on
the side clone and permits its configured port 17214.
`--kill-sessions` stops live sessions as part of the restart. An orchestrator
may use it, or any other restart, rollout or retire path that stops live
sessions, only for a session older than 24 hours that is idle: no Working turn,
no live Blocked question awaiting an answer inside that window, and no
unpublished work (published, or nothing to publish). A session younger than 24
hours, one with unpublished or dirty work, or one mid-turn, still needs the
operator. `POST http://localhost:17204/sessions/kill-all` kills sessions without
being a runner restart and follows the same rule. Neither belongs in routine
restart recovery. Never use `-AllowWorktree`. The stops `RecycleUnpublishedWork`,
`RecycleWorktreeDirty` and `RecycleGitAuditUnknown` are unchanged.

The health observation budget defaults to 180 seconds. Runner exit 2 means the
wait expired, not that startup stopped; continue with
`scripts\antiphon.cmd restart-session-runner --wait-only --timeout-sec 180`.
See [runner restart observation](bootstrap.md#runner-restart-observation-card-0420)
for result JSON, logs and exit codes; these differ from AppHost's table below.

## Desktop direct workspace slots (CARD-2140)

Reusable `ws-NN` checkouts for tasks on the desktop's direct runner (17204). Off by default on both halves: the runner
advertises `workspaceSlotV1` only with a valid `C:\Antiphon\direct-slots.json`, and the server admits a task only with
`Delegation:DesktopWorkspaceSlotsEnabled` true. Prerequisite: the serving rc contains CARD-2140 S1-S4 (check
`/api/version` and `:17204/capabilities` against the rc tip), and no native qualification holds the desktop. The desktop
AppHost must be the serving server ([topology A](docker-stack.md)): the slot routes answer only loopback calls on 17204,
and a phone-home runner never gets these settings, so none of this applies after the CARD-1744 cutover. `C:\Antiphon\slots`
is also the CARD-0824 named-Windows-runner slot root: while a phone-home runner runs on this desktop (the phase-1
`desktop-win` on 17214), keep direct slots off (**Switch off** below), so two runners never lease under one root.

**One place.** The runner supervisor reads `C:\Antiphon\direct-slots.json` before every launch of the runner (logon
autostart, AppHost `run-daemon`, soft or `--hard` restart) and checks it: `enabled`, `root` (a provisioned slot root
with its own clone and `workspace-store-id`), `secretPath` (the transport secret file) and optional
`operatorTokenPath` (default: the same `%LOCALAPPDATA%\Antiphon\operator-token` the server and CLI use). Valid, it
passes `DirectWorkspaceSlots__Enabled=true`, `DirectWorkspaceSlots__Root`, `SessionRunner__WorkspaceSlotSecretPath`
and `Operator__TokenPath`. Absent, disabled or wrong, it passes `DirectWorkspaceSlots__Enabled=false` and the runner
starts without slots. Either way the supervisor writes one `Direct workspace slots on: ...` or
`Direct workspace slots off: <reason>` line to `logs\session-runner.log` before the launch: trust only that line and
`/capabilities`. The file is capped at 64 KiB and the store id at 1 KiB; a root or credential
path off a fixed local drive is `off`, and so is anything that fails while reading (`settings-unreadable (<type>)`).
Paths are printed, secrets and tokens never. A phone-home runner never receives these settings.

**Provision** (canonical checkout, `C:\src\Antiphon`):

```powershell
scripts\antiphon.cmd desktop-slot-provision --root C:\Antiphon\slots --direct-runner            # preview
git clone https://github.com/michal-ciechan/Antiphon C:\Antiphon\slots\repos\antiphon            # if the preview printed it
scripts\antiphon.cmd desktop-slot-provision --root C:\Antiphon\slots --direct-runner --execute  # dirs, core.longpaths, store id, secret, settings (enabled false)
dotnet user-secrets set "SessionRunner:WorkspaceSlotSecretPath" "$env:LOCALAPPDATA\Antiphon\workspace-slot-secret" --id antiphon-server
scripts\antiphon.cmd restart-apphost                                                             # the server reads the secret path at startup
```

Each `--direct-runner` file is written only when absent; a rerun prints `unchanged:`. If the server already names a
transport secret for desktop repo commands (GitHub #256), pass that file as `--secret-path` instead.

**Switch on.** Runner first, then admission. The first switch-on after the S4 rc is serving needs one `--hard`
restart: the file is read by the `run-daemon` supervisor, and a soft restart keeps the old supervisor, which predates S4
and passes no slot settings. `--hard` also stops the supervisor and restarts it with the runner through the **Antiphon
Session Runner** Scheduled Task. It ends no session: live sessions keep running in their detached pty-hosts and the new
runner re-adopts them, as a soft restart does; only `--kill-sessions` stops sessions (idle, older than 24 hours). Later
switches (on or off) need only the soft restart. Every Claude session the restarted runner adopts stops receiving
Antiphon's messages (delegate reports, check notes, nudges) until it is stopped and started (CARD-2693): after this
restart, recover those seats with [section 7 of the standing-agent recovery runbook](incident-runbook-standing-agent-recovery.md#7-adopted-sessions).
Run from `C:\src\Antiphon`:

```powershell
(Get-Content C:\Antiphon\direct-slots.json -Raw) -replace '"enabled": false', '"enabled": true' | Set-Content C:\Antiphon\direct-slots.json -NoNewline
scripts\antiphon.cmd restart-session-runner --hard             # once after the S4 rc deploy; later: without --hard
Select-String -Path logs\session-runner.log -Pattern 'Direct workspace slots (on|off):' | Select-Object -Last 1   # must be: Direct workspace slots on: root=C:\Antiphon\slots ...
$c = curl.exe -s http://localhost:17204/capabilities | ConvertFrom-Json
$c.features -contains 'workspaceSlotV1'; $c.workspaceStoreId  # True and the store id in C:\Antiphon\slots\workspace-store-id
scripts\antiphon.cmd workspace-slots list --runner desktop     # answers with the store and no open quarantine
dotnet user-secrets set "Delegation:DesktopWorkspaceSlotsEnabled" "true" --id antiphon-server   # read live
```

Slots are on only when both hold: the latest log line says `on` and `/capabilities` lists `workspaceSlotV1` with the
store id. `off: <reason>` in the log line names the wrong value (`clone-missing`, `store-id-missing`, `secret-missing`, ...);
fix it and restart the runner again. A runner that logs `Direct workspace slot transport secret refused` found the file
but not owner-private: recreate it with `desktop-slot-provision` (delete the old file first).

**Canary.** One Worktree task on the desktop, then a second one after it settles:

```powershell
scripts\antiphon.cmd delegate create --role Investigate --runner desktop --platform Windows --worktree --title "[canary] CARD-2140 desktop slot 1" --goal "Read docs/apphost-runbook.md and report its first heading; commit nothing."
scripts\antiphon.cmd delegate watch <id> --heartbeat-minutes 2
scripts\antiphon.cmd workspace-slots list --runner desktop     # ws-01 Leased to the task, generation g
```

Check: the task's events show `WorkspaceSlotLeased`, its session cwd is `C:\Antiphon\slots\worktrees\ws-NN`, the
transcript shows the prompt, and after it settles the release is stamped (`list` shows the slot `Free`). Run the same
command with `slot 2` in the title: it leases the same `ws-NN` at a greater generation.

Then a Code canary that pushes a commit, a reuse of its slot, and a late land of its branch:

```powershell
scripts\antiphon.cmd delegate create --role Code --runner desktop --platform Windows --worktree --title "[canary] CARD-2140 desktop slot code" --goal "Create docs/investigations/2026-12-25-card-2140-slot-canary.md with the one line 'CARD-2140 desktop slot canary', commit it, push your branch and change nothing else."
scripts\antiphon.cmd delegate watch <code-id> --heartbeat-minutes 2
scripts\antiphon.cmd delegate status <code-id>                # Succeeded; note its branch and the pushed commit
scripts\antiphon.cmd workspace-slots list --runner desktop     # its slot Free again (release stamped)
scripts\antiphon.cmd delegate create --role Investigate --runner desktop --platform Windows --worktree --title "[canary] CARD-2140 desktop slot reuse" --goal "Read docs/apphost-runbook.md and report its first heading; commit nothing."
scripts\antiphon.cmd workspace-slots list --runner desktop     # the same ws-NN Leased at a greater generation
$sha = (git ls-remote origin refs/heads/<code-branch>).Split()[0]
scripts\antiphon.cmd delegate land <code-id> --expected-source-sha $sha
```

Check: the Code task's commit is on `origin/<code-branch>` before its slot is released, the land settles `Landed` with
the canary file on `origin/master` although its slot now belongs to the reuse task, and the reuse task's checkout is not
touched by the land (the land reads the branch in the canonical repository, never the slot). Delete the canary file afterwards with an
ordinary docs change.

**Switch off.** `dotnet user-secrets set "Delegation:DesktopWorkspaceSlotsEnabled" "false" --id antiphon-server` stops
new slot tasks at once; admitted tasks keep their slots and the release pass keeps releasing. To stop the runner side
too, wait until `workspace-slots list --runner desktop` shows no `Leased` slot, set `"enabled": false` in
`C:\Antiphon\direct-slots.json` and run `scripts\antiphon.cmd restart-session-runner`. That restart also strands every
Claude session it adopts (CARD-2693): recover those seats again with
[section 7 of the standing-agent recovery runbook](incident-runbook-standing-agent-recovery.md#7-adopted-sessions).
Keep `C:\Antiphon\slots` (clone, ledger, quarantines) for evidence.

**A stuck slot.** Read it first: `scripts\antiphon.cmd workspace-slots inspect --runner desktop --slot ws-01`.

- A task warning `workspace_slot_release_stuck` names the slot, task and generation. Record it:
  `scripts\antiphon.cmd workspace-slots record --runner desktop --slot ws-01 --task-id <guid> --generation <n> --reason "why"`.
  Rerun the same command until `runnerRelease=` is `released`, `already_free` or `quarantined: ...`; `not_held` means
  the slot already moved on, and `unknown (...)` or `deferred` means ask again.
- `workspace_slot_quarantined` (unpushed work): the runner kept the directory. Publish or rescue the work from the path in
  the warning, then `scripts\antiphon.cmd workspace-slots release --runner desktop --dir-id <12hex> --disposition Pushed --reason "why"`.
  `AcceptLoss` keeps the diff under the retained folder; `Removed` is only for a fixed blocker.
- A slot to rebuild from scratch: `scripts\antiphon.cmd workspace-slots cold-reset --runner desktop --slot ws-01 --reason "why"`
  (a leased slot only records it; it runs inside that slot's release). `--slot` takes exactly one slot.
- `workspace_slot_runner_operator_mismatch`: the runner's `operatorTokenPath` names a different token than the server's;
  drop the key (both then use the default file) and restart the runner.

## Verify health and the code actually loaded

Use `scripts\antiphon.cmd deploy-local --report` to compare the checkout's EF
migrations with production without restarting AppHost. Deploy-local, the two
reapers, `pg-qps`, and `measure-session-state-cache` use the
`antiphon-server2` SSH Docker context. They match the endpoint in the desktop
account's AppHost `ConnectionStrings:DefaultConnection` user secret to the
running PostgreSQL container's published address and port, then read through
the verified container's local PostgreSQL socket.

For an explicit local or test container in the current Docker context, use
`--pg-container` with `deploy-local`, `reap-zombie-agents` or
`reap-orphaned-pty-hosts`, `--container` with `pg-qps`, or `--postgres-container`
with `measure-session-state-cache`.

```powershell
scripts\antiphon.cmd verify-dev-stack --skip-browser
Invoke-WebRequest 'http://localhost:17202/health'
git rev-parse HEAD
(Invoke-RestMethod 'http://localhost:17204/capabilities').build.commitSha
scripts\antiphon.cmd check-daemon-build
scripts\antiphon.cmd client-mode --status
```

**AppHost restart does not pick up session-runner source.** Its stale-daemon check
prints `session-runner is stale for N source change(s)` and the relevant commits.
Until a runner restart, `/capabilities` can still report the previous build SHA.
CARD-0360 demonstrated this: the merge and new AppHost were present, but channel
transport-error reporting needed both server and runner updated. Health alone
does not prove that feature is live.

Restart builds the main checkout's files; it does not fetch or pull. After an
out-of-band push to `origin/master`, update the main checkout with
`git pull --rebase` before restarting, and verify the intended server code loaded
with feature/build evidence. A runner SHA can legitimately predate unrelated
commits; `check-daemon-build` compares its project source closure.

Port 17203 serves `vite preview` plus `vite build --watch`. The watcher polls, so
it rebuilds after Git-driven changes too, but a watcher rebuild keeps the build SHA
from its own start (CARD-0379). When the check matters, run
`scripts\antiphon.cmd client-mode --rebuild` before checking the browser. Use
`scripts\antiphon.cmd client-mode --mode dev` when HMR is required.

## AppHost locks and exits

| Exit | Meaning | Operator action |
|---|---|---|
| 0 | Dashboard found (the `logs/apphost-dashboard-url.txt` that `dev-aspire` writes, or an HTTP answer on 17205), API `/health` returned 200, and `/api/version` SHA equals the intended source-root HEAD | Record the printed SHA; probe the required capability/feature (`land-v2` for landing). |
| 1 | `schtasks /Run` failed (the AppHost is stopped; fix the cause, then `Start-ScheduledTask -TaskName 'Antiphon AppHost'`); build failed; the `Antiphon AppHost` task ended non-zero while no fresh AppHost was alive, or this launch's AppHost exited with nothing on 17202 (both end the wait at once); or the health wait ran out: no launch progress for `-TimeoutSec` (default 150 seconds) or the `-MaxWaitSec` hard cap (default 600 seconds) was reached. The output names the limit that ended the wait and the last progress signal with its age. | Read logs (earlier launches are kept as `logs/apphost.log.1` to `.10`); after a timeout the child may still be launching. Do not immediately rerun. |
| 3 | Refused on worktree guard, the task admission (`Antiphon AppHost` missing, disabled, unreadable or running; `--no-build` or `--allow-worktree` without `--stop-only`), SHA admission (`--expected-server-sha` malformed or not equal to HEAD, or HEAD unreadable), or active launch/restart lock. Nothing is killed. S4 (`e1b42f895`) also makes `restart-apphost` and `dev-aspire` emit `REFUSED: phone-home-config-present` while `C:\Antiphon\runner\phone-home.json` exists. `--stop-only` stays allowed. | Inspect ownership and both locks. Update the canonical checkout if the expected SHA is wrong, or wait for the existing launch. While Linux is the writer, leave the phase-2 file in place and stop. For an approved rollback, follow the [phase-2 rollback sequence](superpowers/plans/2026-11-18-card-1744-runbook-g1-g3-amendment.md#phase-2-rollback-in-front-of-r-2-and-r-3) and wait for the Linux project to stop and `pg_stat_activity` to show no production-compose client before retrying AppHost. |
| 4 | Aspire DCP dependency-check timeout | Inspect Docker and lock/log evidence before retrying; podman text does not establish a missing runtime. |
| 5 | Server build unverified: health succeeded but `/api/version` SHA mismatched, was unavailable/malformed, or the checkout moved during observation. Restart lock retained; launched child left running. | Inspect the printed expected/observed SHAs, source root, `logs/apphost.restart.lock` and `logs/apphost.log`. Do not treat the stack as the intended build. Fix the checkout if needed, then restart with `-ExpectedServerSha <full-intended-head>`. |

| Lock | Lifetime |
|---|---|
| `logs/apphost.restart.lock` | Held through restart. Exit 0 and detected build failure remove it. Exit 1 also removes this restart's stamp when `schtasks /Run` failed or, before backend health was confirmed, the task ended non-zero or this launch's AppHost exited with nothing listening on 17202; a no-progress or hard-cap timeout, exit 4, and exit 5 (unverified server build) retain it. |
| `logs/apphost.launch.lock` | Written by `dev-aspire` during launch and removed on script exit, including a successful dashboard start. |

A present lock with a stamp younger than 15 minutes is active by default **even
if its holder PID is gone**: the child may still be launching (CARD-0310). The
only early restart-lock exception is the [two-fire dead-launch proof](#dead-launch-recovery-and-outage-evidence-card-1527).
Unknown age remains active; a known age of at least 15 minutes is ignored by the
ordinary age check. This window starts at the stamp, not at the holder's exit.

The health wait is a no-progress window, not a fixed budget (CARD-1680). Growth of
`apphost.log` or the launcher's captured output, the dashboard URL file appearing
or the dashboard first answering on 17205,
any change in whether server port 17202 is listening (opening or closing), or a
non-200 `/health` answer restarts the `-TimeoutSec` window, up to `-MaxWaitSec`
from launch (never below `-TimeoutSec`). Once `/health` answers 200 no further
progress is credited: the `/api/version` SHA check has the rest of the current
window, then exits 5. `apphost.pid` names this launch's AppHost only after
`dev-aspire` rewrites it; a pid file left from before the launch never counts.
`dev-aspire` stops looking for the dashboard URL 90 seconds after launch, build
included, so a cold build leaves no URL file; the restart then finds the dashboard
by asking 17205 itself (CARD-1806). Each restart rotates `apphost.log` to `apphost.log.1` to `.10` instead of emptying
it; if a move fails, rotation stops and `apphost.log` is emptied in place, so the
previous launch's log can be missing.

The script's `If the holder is genuinely gone, delete ...` and `delete it to
force a retry` hints describe a manual override, not a sufficient safety check.
Holder death alone does not establish that its launch children are gone. Inspect
both locks, launcher output, owned processes/listeners and health; prefer the
guarded dead-launch admission below or ordinary lock expiry. Do not delete a
fresh lock merely because its holder exited. CARD-1533 tracks rewording the hints.

### Stale restart lock (GitHub #188)

`scripts/antiphon apphost-restart-lock` reads `logs/apphost.restart.lock` and prints what it is with
the evidence (holder PID and state, stamp and age, launch lock, server port 17202, launcher
activity): `absent`; `expired` (15 minutes or older: restart-apphost already ignores it); `held`;
or `stale`: a readable lock whose holder process no longer exists (Dead, never Unknown), with no
launch lock, 17202 refusing connections and no launch present (launcher activity not Present).
Only `--clear` deletes it, and only a stale or expired lock: it inspects again, requires the same
line, opens the file exclusively (a live holder's stream refuses) and deletes it. It kills nothing;
exit 0 reported or cleared, 3 `--clear` refused. `recover-always-on --clear-stale-restart-lock`
runs the same check and clear before recovering the AlwaysOn Herdr seats
([herdr-sessions.md](herdr-sessions.md#recovery-after-a-server-outage-github-188)). Unlike the
two-fire dead-launch proof, this is an explicit operator decision; an Unknown launcher activity is
reported, not a refusal.

```powershell
Get-Content logs\apphost.restart.lock, logs\apphost.launch.lock -ErrorAction SilentlyContinue
Get-Content logs\apphost.log -Tail 40
Get-Content logs\watchdog-apphost.log -Tail 40
docker ps
```

The podman wording can be captured probe stderr when DCP times out during racing
restarts. Establish the actual Docker/process state; do not install another
runtime or raise the dependency timeout based on that text alone.

## Post-land server activation (CARD-0495)

A land confirms publication, not that this machine is running the new server.
After any terminal card move or close, including one made through the UI/API or a
tracker, verify deployment as an operator step. The card move and task settlement
can succeed while the running service remains stale. Use the updated canonical
checkout's intended landed commit (`HEAD` or `origin/master`), never a remote
worktree's HEAD, to compare with `GET /api/version` and probe the changed feature.
For runner or fake-gateway changes, run
`scripts\antiphon.cmd check-daemon-build` from that canonical checkout, restart
or redeploy only the affected service when indicated, and recheck its reported
build. When that service is the standing server2 runner, the redeploy is the staged
rolling rollout; keep dispatching under
[continuous dispatch](docker-stack.md#continuous-dispatch-during-rollout).
A failed or unavailable probe leaves activation unverified; it does not
undo the card move.
Before relying on newly landed server behavior:

1. Record the landing receipt's verified commit (post-rebase identity).
2. Confirm the canonical checkout contains it (`git pull --rebase` in
   `C:\src\Antiphon` after out-of-band publication).
3. From an independent operator shell in the canonical checkout, run
   `scripts\antiphon.cmd restart-apphost --expected-server-sha <full-intended-head>`.
4. Require exit 0 and a fresh `GET /api/version` showing that exact SHA and
   `capabilities` containing `land-v2`. Probe the required feature directly when
   the checkout has tracked edits. `restart-apphost` also prints a NOTE when
   `.git/index.lock` is present (and again after its process-tree kill if a lock
   appeared during the kill). That NOTE does not refuse the restart. Do not
   `Remove-Item` the lock while a `git` process older than it is still running;
   after confirming none, `Remove-Item '<path>'` as printed. `verify-dev-stack`
   reports an `Git index lock` row (`OK absent` / `OK fresh` / `FAIL stale`)
   without changing its exit code. The watchdog writes one `WARN` per fire while
   a stale lock is present.
5. Record desired and observed full SHAs in the deployment report.

`scripts/antiphon delegate land` GETs `/api/version` first (5s bound, `ANTIPHON_VERSION_PROBE_TIMEOUT_SEC`
seam) and POSTs only `/api/agent-tasks/{id}/land/v2`. Missing `land-v2`, a
malformed/unknown SHA, or a probe failure is exit 1 with zero land POSTs. A
404/405 on `/land/v2` is not retried against `/land`.

First install of this card: land Code with the still-installed pre-CARD-0495 CLI
against a verified CARD-0488-capable server, then perform the activation restart
above before using the new CLI. Do not restore silent fallback if the server is
rolled back.

## Scheduled Tasks and deliberate downtime

- `scripts\antiphon.cmd install-autostart` deletes and re-registers tasks and terminates a running
  instance. Use `--apphost-only` to refresh AppHost-side tasks without killing a
  healthy runner supervisor. A task that was disabled is re-registered disabled
  (unit 61), so a refresh never re-enables the maintenance end state below.
- Each task's action runs its command through the hidden host:
  `<pwsh> -NoProfile -NonInteractive -WindowStyle Hidden -Command "& '<checkout>\scripts\antiphon.cmd' <command> ...; if ($null -eq $LASTEXITCODE) { exit 9 }; exit $LASTEXITCODE"`:
  the command's exit code is the task's, 9 when the entry is missing. Tasks registered before unit 61 still start the kept
  launchers by path; the re-registration runbook is in the N3 row of
  `docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md`.
- Prefer `%LOCALAPPDATA%\Microsoft\WindowsApps\pwsh.exe` for task actions;
  version-pinned MSIX paths disappear on PowerShell updates. Keep daemon and
  auto-start scripts ASCII-only for Windows PowerShell 5.1 fallback.
- **Antiphon AppHost Watchdog** runs every two minutes, delayed 15 minutes after
  logon. Each fire runs `scripts/watchdog-apphost.ps1` from the registering
  checkout. That launcher starts the cached CLI, which rebuilds when its sources
  change. The watchdog probes API `/health`, the client root and
  `https://antiphon.desktop.codeperf.net/api/version`. Public ingress is healthy
  when the API returns HTTP 200 and a JSON version SHA. A failure limited to
  public ingress generates a warning and leaves the healthy AppHost running.
  `verify-dev-stack` checks public ingress in Aspire mode. Recovery honours
  the launch locks, the 15-minute cooldown and the flap cap. Exit 3 leaves the
  restart budget unchanged.
- Apply checkout changes before restarting AppHost to activate the new client
  launch. AppHost logon and watchdog tasks pointing at their PowerShell
  launchers pick up CLI changes the next time they run. If either task points
  at `antiphon.cmd`, refresh the actions with `install-autostart --apphost-only`
  while both tasks are idle.
- To suppress recovery for deliberate downtime, run
  `scripts\antiphon.cmd set-apphost-maintenance` before stopping the stack.
  This records intent and disables the watchdog; it does not stop AppHost itself.
  Do not start the AppHost task while downtime is intended. `--clear` restores
  watchdog operation. Directly disabling **Antiphon AppHost Watchdog** also stops
  recovery, but the state observer reports it as unintentional. Postgres stays up.

## Maintenance is the end state after topology B (CARD-1744)

Once the CARD-1744 window has completed, maintenance on the desktop is the end state: marker present (`logs/apphost.down-on-purpose`), the logon task `Antiphon AppHost` stays disabled, and the `Antiphon AppHost Watchdog` stays disabled by design. `scripts\antiphon.cmd set-apphost-maintenance --enter-if-absent` (the cutover runs its launcher, `scripts/set-apphost-maintenance.ps1 -EnterIfAbsent`) is what records that marker and disables the watchdog. The state observer reports that maintenance on purpose. `scripts/restart-apphost.ps1` is the rollback path back to the desktop server, not the production restart. Because the restart relaunches through `Antiphon AppHost` and refuses a disabled task (CARD-0427), the rollback enables that logon task before it restarts ([R-1](docker-stack.md#production-server-on-the-server2-host-card-1744)). Clearing the marker while the Linux server is the writer would let the watchdog start a second server. Until the window, the deliberate-downtime steps above are unchanged: enter maintenance only for a stop you intend to leave. The operating detail is [Production server on the server2 host (CARD-1744)](docker-stack.md#production-server-on-the-server2-host-card-1744).

## What was measured when doing this wrong

1. AppHost launched inside an agent Job Object was healthy, then vanished when
   the tool job ended: the restart now hands the launch to the `Antiphon AppHost`
   scheduled task (task handoff above).
2. A second `dev-aspire` left the old process holding ports: the merge did not
   become live. Use the canonical restart command.
3. An AppHost-only bounce left the runner on its pre-merge SHA (CARD-0360): soft
   restart the runner too when its source changed.
4. Retrying after exit 1 or 4 killed a DCP still starting; the log blamed podman:
   inspect locks, launch logs and `docker ps` before another teardown.
5. Re-registering tasks while the runner was up killed its supervisor, leaving
   an unsupervised daemon: refresh AppHost tasks with `install-autostart --apphost-only`.

## Dead-launch recovery and outage evidence (CARD-1527)

The watchdog now observes API health before launch locks, cooldown, Docker and flap
admission. A fresh restart stamp remains protected by default for its full
15-minute age window. Earlier recovery requires the same readable, non-future
restart-lock identity (PID and raw UTC stamp) on two distinct fires at most five
minutes apart, holder state `Dead`, launcher activity `Absent` from a completed
process/listener/task census, connection-refused health, and no active launch
lock. Multiple probes within one fire cannot advance the count. A failed
condition resets the proof and recovery skips while the lock remains fresh.
A replacement stamp starts a new identity and observation window; a gap over
five minutes also restarts the count.

A running logon task, live detached encoded wrapper, unreadable census, healthy
response or health timeout cannot establish this proof. Unattributed DCP/dashboard
processes conservatively veto early reclamation. `Slow` health (client up, health
timeout) is not restart-worthy (CARD-0310). The runner on 17204 is outside the
census and teardown. Watchdog recovery still requires three down rounds and the
normal Docker, cooldown and flap checks.

Restart admission rechecks health, activity and the exact stamp while it holds an
exclusive write handle on that existing restart file; it writes its own stamp
through that handle instead of deleting and recreating the file. A competing
holder or replacement refuses. Ordinary 15-minute admission remains the fallback.
Before backend health is confirmed, a nonzero launcher exit, or this launch's
AppHost exiting with nothing listening on 17202, ends the wait at once: the script
removes this restart's own stamp, prints both captured paths
(`logs/apphost-launcher-<id>.out` and `.err`) and exits 1. A no-progress or
hard-cap timeout retains the stamp while the launcher is still running, exited 0
or has an unreadable exit code. Restart exit codes remain 0, 1, 3, 4 and 5 as
listed above.

Outage state is written atomically in `logs/apphost-watchdog.state`. Overlapping
fires serialize on `logs/apphost-watchdog.fire.lock`. At the first observation of
at least 180 seconds of API downtime, one pending down event is recorded; health
recovery after an alerted outage records one recovery event. Pending events are
retried in order with the same event ID.
Successful sends are also retained in `logs/apphost-outage-events.jsonl` for later
attention import. No automatic attention importer is added by this script change.
Maintenance clears outage/proof state and suppresses recovery/notifications;
ProbeOnly never sends.

The operator-selected transport consists of three independent sinks behind
Send-AppHostOutageEvent. Windows writes an Application Event Log entry using source
`Antiphon-Watchdog`: Warning after three minutes down, Information on recovery.
The source is created lazily. Source access/creation/write failure is best effort
and cannot fail the watchdog or suppress the other sinks. The attempt is persisted
before writing, preventing repeated entries after process loss; a crash between
that intent and the write can omit that local entry.

`logs/apphost-down.alert` contains JSON with `downSinceUtc`, `minutesDown` and
`lastRestartAttemptUtc` (null when no attempt is recorded). It refreshes on each
fire after the threshold and after a restart attempt, and is removed on recovery
or intentional maintenance. It follows current health, so a delayed down webhook
cannot recreate a recovered marker. Marker write failure leaves other sinks working.

The webhook is optional and reads only `ANTIPHON_WATCHDOG_ALERT_WEBHOOK` from the
scheduled task's environment. With no configured URL, no HTTP request or pending
webhook is created. With a URL, it posts one down event and one recovery event,
with a five-second bound and stable `Idempotency-Key`. Failed delivery stays queued;
recovery's local signals proceed even while the earlier webhook retries. The
receiver must deduplicate that key across ambiguous HTTP completions. Only HTTPS
URLs are accepted; redirects are refused to prevent an HTTP downgrade. Invalid
configuration leaves webhook intent queued without suppressing the local sinks.
The URL and response body are never logged. No endpoint is built into source.
The earlier proposed `ANTIPHON_APPHOST_ALERT_WEBHOOK` name is not consumed.

Native Windows CIM/Task Scheduler/5.1 capture and Event Log source/entry qualification,
plus the missing watchdog-state-observer registration audit, remain owed to the
Windows operational owner. This change does not register a task or restart any host.

## Failed startup-path pick

For the [rc native probe/restart rehearsal](release-gates.md#startup-path-rc-picks),
retain failed receipts and logs, mark the pick unactivated, and commission Debug.
If the failure is attributable to the pick, recover by new history in a separately
assigned recovery task based on the current rc tip with explicit publication
authority, never by editing the running product checkout:

```powershell
git revert --no-edit <exact-bad-pick-sha>
```

For a multi-commit bundle enumerate exact commits newest first. For a merge,
review the parent and select the mainline explicitly. Never blindly revert a
range containing intervening work. Review and publish the revert through the
normal fast-forward to the named rc ref; if it moved, stop for ordinary
integration. Never reset shared source, force-push, move rc backward or mutate a
release tag. For an infrastructure-only failure retain its evidence and use the
existing Debug/recovery path; do not revert unrelated code because of a timeout.

Advance the canonical checkout, repeat the absent-opt-out native probe and
restore rehearsal, then use the canonical restart from an independent owning
shell. Honor both locks, exit refusals and the Job Object caveat above. Confirm
health and `/api/version` at the new revert SHA and retain both failed and
recovered receipts. The source compensation command alone does not restore
service. Persistent opt-out is not ordinary recovery; CARD-1525 separately owns
cleanup of its temporary USER setting after the repaired source and restarts.

To activate one reviewed server fix on the running build instead of the advanced rc, follow
[one-fix server hotfix](release-gates.md#one-fix-server-hotfix-from-the-running-sha-card-2687). It uses this
canonical restart and the rollback above; tagging, publishing and promoting stay human-only.

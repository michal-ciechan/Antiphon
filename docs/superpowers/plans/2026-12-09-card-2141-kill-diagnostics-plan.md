# CARD-2141 plan: log the killer before the setsid group kill, and log pty-host SIGTERM

Plan task 9a3eef3c, 2026-12-09, Linux runner, base `origin/master` `1088d7c73dad6af042ad409560f5d27faae3c29f`.
This is a diagnostic plan. It does not change which pid, process group, or tree any kill addresses.
Investigate `fdcb78d1` (read-only, nothing committed) closed the explanation that checkpoint cleanup killed pty-host pid 4234 and left that death unproven. No `CARD-2141` text and no pty-host `PosixSignalRegistration` exist on this base. The only `PosixSignalRegistration` sites are `src/Antiphon.NightlyWatchdog/Program.cs:89`, `scripts/lib/Antiphon.Scripts/BuildSlotCommands.cs:86`, and `scripts/lib/Antiphon.CliLauncher/CliGate.cs:165`.

## Summary

Two logs, and nothing else that changes a signal.

1. Immediately before `Kill(-process.Id, 9)` in `scripts/lib/CheckpointProcessRunner.cs`, write one parent-stderr line naming the killer pid, killer ppid, target pid, observed target pgrp, signal 9, and a fixed reason. The `kill` arguments stay `-process.Id` and `9`.
2. On Linux, register `PosixSignal.SIGTERM` in the pty-host the way `Console.CancelKeyPress` already handles SIGINT: log signal, pid, ppid, and pgrp through `HostLog`, then cancel the same shutdown token so `PtyHostServer` still writes `Host exiting` and the process returns 0.

Other kill sites stay out of scope. The pid-reuse window on the unconditional `kill(-pid)` stays as it is.

Complexity: **S**. Code is two production edits, one unlisted test verb beside `smoke-detach`, one new test method, one new test class, one rc exclusion record, and the two pins that record forces.

## Decisions

- **D-1. Diagnostic only.** The Linux `finally` keeps `Kill(-process.Id, 9)` (`CheckpointProcessRunner.cs:612`). Rejected: killing the sampled pgrp, killing only direct children, or skipping the kill when the child has already exited. The investigation keeps this group kill so a git descendant cannot hold the pipe open.
- **D-2. One parent-stderr line, at the kill, not at the `setsid` rewrite.** At `:584` the child does not exist yet, so that line cannot name a target pid or pgrp. The parenthetical in the brief identifies which kill this is (the one that follows the `setsid` start). Rejected: a second line at the rewrite, a `Trace` listener (a recurrence would not capture it), and putting the line on the child's captured stderr or into `Result`.
- **D-3. Sample the child's pgrp after `Start`, and print that sample in the `finally`.** `WaitForExit` has already reaped the direct child on the success path, so a `/proc` or `getpgid` read in the `finally` is usually `ESRCH`. The sample is not a new kill target (D-1). The first successful read returns immediately. A retry is capped at 200 ms and runs only while the observed pgrp is still the parent's. Rejected: sleeping on every Linux command, and failing the command when the sample is missing.
- **D-4. Linux SIGTERM uses `PosixSignalRegistration`, `context.Cancel = true`, then the existing shutdown token.** The line goes through `HostLog.Info` (`HostLog.cs:11`, the same writer as `PtyHostServer.cs:76`). SIGINT's `CancelKeyPress` handler is unchanged. Windows does not register SIGTERM, so console-close behaviour stays as it is. Rejected: `Environment.Exit`, logging from a SIGKILL handler (the victim cannot run one), and registering SIGTERM on Windows.
- **D-5. The other kill sites stay out of scope.** They match a child pid or a .NET parent-pid tree, not a process group equal to an unrelated pid. Logging them does not name the killer of host 4234, and `LeaseHolder` / `BuildSlot` sit next to CARD-2370's slot work. Rejected: a one-line log at every `Kill(entireProcessTree: true)`.
- **D-6. The group-log witness is a session-leader child of the test, not `setsid()` inside the TUnit process.** The child is `setsid` plus `dotnet exec` of the checkpoint tool, verb `smoke-group-log`, the same shape as `DetachedLauncherTests`. Default util-linux `setsid` (2.38.1 on this runner) execs in place when it is not already a group leader; the probe must not pass `-f` / `--fork`. Rejected: calling `setsid()` on the test worker (it would move every test in that process), and booting a second `Antiphon.Tests.Checkpoints` host.
- **D-7. The new Linux-only class gets one class-level rc exclusion, then both pins are resealed from the tools.** A `[NativeLinuxOnly]` class with no row fails `marker-without-row`. `Card1619LinuxHostExitTests` already has a class-level windows exclusion (`tests/test-execution-policy.json` suite `pty-host`), so the new method on that class adds no row. Rejected: skipping the exclusion, hand-writing `policyHash` or `Pinned`, and running the impacted-classes roster as Code scope.
- **D-8. No session that waits for input is added or changed.** The parking question (CARD-1083) does not apply.

## Ground truth

| # | What the card / investigation says | What the code does at `1088d7c73` | What the plan does |
|---|---|---|---|
| GT-1 | Host pid 4234 died with Codex pid 4577 from an unlogged fatal signal. OOM and a runner restart are already ruled out. | `PtyHostServer.RunAsync` writes `Host exiting: {reason}` only after the accept loop ends (`PtyHostServer.cs:76`). `Program.cs:32-37` handles only `CancelKeyPress`. SIGTERM and SIGKILL never reach that line. | Log SIGTERM before the same cancel. SIGKILL stays unloggable by the victim. |
| GT-2 | `setsid` then `Kill(-process.Id, 9)` is SIGKILL to the process group whose id equals the direct child's pid. On util-linux 2.38.1, `setsid sleep` has pid = pgid = sid, and `kill(-child)` leaves the parent alive. | `CheckpointProcessRunner.cs:584-588` rewrites the Linux start to `setsid` plus the original executable. `:612` always runs `Kill(-process.Id, 9)` in `finally`. There is no start-time check and no log. | Keep both lines. Log before the kill. |
| GT-3 | The production host is a session leader (`PosixProcessSpawner.BecomeSessionLeaderOrExit`, `:57-72`) and is the ancestor of its own checkpoint row, so this kill does not address host 4234. | Confirmed. Detach does not `closefrom`; the comment at `PosixProcessSpawner.cs:24-26` leaves the System.Native signal pipe open. | The SIGTERM handler depends on that pipe. This plan does not change detach. |
| GT-4 | A pid-reuse window remains after the child is reaped: `kill(-pid)` addresses whatever process group now has that id. Host 4234 was outside that window (alive since 17:31). | No start-time check before `:612`. | Out of scope. The log records the ids that were used. |
| GT-5 | The child-exit line `signal {n}` is already in the host log. | `HostSession.cs:588` logs `Child exited (code {exitCode}, signal {exitSignal}, ...)`. `Card1619LinuxHostExitTests` asserts `signal {signal}` (`:107`). | The new line says `signal=SIGTERM`, never `signal 15`, so the existing assertion still sees only the child-exit line. |
| GT-6 | Tree-kills do not signal a process group. | `Process.Kill(entireProcessTree: true)` at `ProcessDriver.cs:44` and `:303` (methods at `:39` and `:293`), `RunScheduler.cs:126`, `LeaseHolder.cs:71` and `:87`, `ProcessControl.cs:15` (after a start-time match), `GitSnapshot.cs:139`, `HostSnapshot.cs:66`, `WindowsJobProcessHandle.cs:75` and `:110`, `BuildSlot.cs:587` (method `:582`, returns when the child has exited). | Out of scope (D-5). |
| GT-7 | The phase worker SIGKILLs direct child pids. | `LinuxBuildSlotProcessOwner.cs:125-137` reads `/proc/thread-self/children` and `Kill(pid, 9)` at `:136`. The worker is under the agent. | Out of scope (D-5). |
| GT-8 | `Card1619LinuxHostExitTests.Live_SIGTERM_matches_manifest` sends signal 15 to the **child**, then expects the child-exit line. A SIGTERM to the **host** is untested. The host dies with no `Host exiting` line. | Four `[Test]` methods, none parameterized (`Card1619LinuxHostExitTests.cs:20-26`). Class-level `[NativeLinuxOnly]`. Suite `pty-host` already excludes the class on Windows. | Add one method that signals the host pid after connect. |
| GT-9 | A session-leader parent is already alive after a `setsid` child finishes. There is no log line to assert. | No test reads a `checkpoint-kill` line. `DetachedLauncherTests` already starts `setsid dotnet <tool dll>` (`DetachedLauncherTests.cs:28`). | New class asserts the parent exit and the new line. |
| GT-10 | In-flight Code on CARD-2133, CARD-2149, CARD-2152, CARD-2370, and CARD-1891 was expected not to overlap. | Board read 2026-12-09: all five are **Backlog** (2133, 2149, 2152, and 2370 at revisions 0; 1891 at revision 1). None names a Code branch on these files. CARD-2133's dependency branch is Family channel delivery. CARD-1891 is `scripts/lib/Antiphon.Nightly/RcAdmission.cs`. CARD-2370 is root-owned reflog quarantine of Linux slots. | This plan does not edit channel paste, review dispatch, `RcAdmission.cs`, or slot reset. D-5 keeps `LeaseHolder` and `BuildSlot` untouched. |

`CheckpointProcessRunner.cs` is one source compiled twice: `src/Antiphon.HostCleanup/Antiphon.HostCleanup.csproj:8` and `scripts/lib/Antiphon.Scripts/Antiphon.Scripts.csproj:19`. Edit the source once. The file is still written without nullable annotations (`string`, not `string?`).

This is not a structural change. The log stays in the two owners that already perform the action (`docs/architecture-principles.md`, locality of change). No new shared seam, so no deletion test.

## Log lines

ASCII, one line, invariant decimal integers, no argv, no executable name, no environment, no pipe name, no session id.

Parent stderr, written with `Console.Error.WriteLine` inside a try that cannot skip the kill:

```text
checkpoint-kill killerPid=<pid> killerPpid=<ppid> targetPid=<pid> targetPgrp=<pgrp-or-unknown> signal=9 reason=setsid-child-group
```

`killerPid` is `Environment.ProcessId`. `killerPpid` is `getppid()`. `targetPid` is `process.Id` (the value passed, negated, to `kill`). `targetPgrp` is the cached `getpgid(process.Id)`, or the token `unknown` when no sample succeeded. `signal` is the constant `9`. `reason` is the constant `setsid-child-group`.

Host log, `HostLog.Info`, so the file line is the existing `{timestamp} [INF] ` prefix plus:

```text
Host signal: signal=SIGTERM pid=<pid> ppid=<ppid> pgrp=<pgrp>
```

`pid` / `ppid` / `pgrp` are `getpid()` / `getppid()` / `getpgrp()` of the host. Add those libc imports as private imports beside `PosixProcessSpawner`'s existing `setsid` import, exposed only by one internal helper. The runner gets its own `getppid` / `getpgid` imports next to `Kill` (`CheckpointProcessRunner.cs:626`). Do not share a type across the two assemblies.

## Slices

### S1 — red witnesses and the exclusion pin

Commit the failing tests before the production edit.

- `tests/Antiphon.PtyHost.Tests/Card1619LinuxHostExitTests.cs`: add `Live_host_SIGTERM_logs_pid_ppid_and_pgrp`. Launch with the existing `PtyHostLauncher.LaunchDetachedAsync`, connect (so `RunAsync` has entered and the handler, once it exists, is armed), read `/proc/<hostPid>/status` PPid and the pgrp from `/proc/<hostPid>/stat` (field after the last `) `, same split as `StartTicks` at `:127-130`), then `kill(hostPid, 15)` — the process, not the group. The log must contain one `[INF]` line with `signal=SIGTERM`, `pid=<hostPid>`, `ppid=<that PPid>`, and `pgrp=<that pgrp>`. `Host exiting` must appear after it. The host process exits 0 within 5 seconds. Red today: the default SIGTERM disposition kills the host (no `Host exiting`, no `Host signal` line, exit not 0). Do not change the four existing methods. Do not send the signal before connect.
- `tests/Antiphon.Tests/Checkpoints/CheckpointProcessRunnerSetsidGroupLogTests.cs`: new class, suite `checkpoints` because `tests/Antiphon.Tests.Checkpoints` compiles `../Antiphon.Tests/Checkpoints/**/*.cs` and `tests/Antiphon.Tests` removes that folder. `[NativeLinuxOnly("CARD-2141 session-leader parent and setsid group-kill log require Linux setsid, getpgid, and /proc")]`, `[Category("Unit")]`, `[ParallelLimiter<CheckpointToolSpawnLimit>]`, subclass `CheckpointTestBase`, one `[Test]` with `[Timeout(60_000)]` (the sibling process-group bound, not a widened hang timeout). The test starts `setsid` without `-f` on `dotnet "<Antiphon.Checkpoints.dll>" smoke-group-log "<marker>"`, registers that child, and waits. The marker, written only after `CheckpointProcessRunner.Run` returns, carries `alive`, the probe pid, the child's printed pgrp, and the captured stderr line. Assert exit 0, `killerPid` equal to the probe pid, `killerPpid` equal to the test pid, `targetPgrp` equal to the pgrp the child printed, `targetPgrp` not equal to the probe pid, `signal=9`, `reason=setsid-child-group`, and the line does not contain `/bin/sh` or `sleep`. The verb lands in this same slice so the failure is that assertion: stderr has no `checkpoint-kill` line. An unknown-verb crash is not the red.
- `tools/Antiphon.Checkpoints/Program.cs`: add unlisted `smoke-group-log` next to `smoke-detach` (`:89`). Do not add it to the help text (`:72`). Do not add it to the `work` verb set (`:16-17`), so it stays off the console-cancel subscription the way `smoke-detach` does. Leave `C1307CliCancellationTests` unchanged; its helper list is a sample, not a closed registry. The verb, on Linux: require `getpid()==getpgid(0)==getsid(0)` or return 3; redirect `Console.Error` around one `CheckpointProcessRunner.Run` of `/bin/sh -c 'ps -o pgid= -p $$; sleep 0.3'`; write the marker; return 0. On a non-Linux call, return 0 without asserting.
- `tests/test-execution-policy.json`: one class-level record on profile `rc`, suite `checkpoints`, class `CheckpointProcessRunnerSetsidGroupLogTests`, `platform` `windows`, owner `CARD-2141`, reason starting `Linux-only by construction:` and ending with the case remaining required on Linux. Place it beside the other `checkpoints` suite rows (the `DetachedLauncherTests` record near `:931` is the neighbour).
- Reseal, do not hand-write hashes. `scripts/antiphon live-lane-emit-policy-hash --policy-root .` prints `policyHash`; write that into the policy file. `scripts/antiphon live-lane-input-digest` prints the digest; write it into `LiveLaneInputDigest.Pinned` (`scripts/lib/Antiphon.LiveLane/LiveLaneInputDigest.cs:175`) and add one comment sentence naming CARD-2141. `scripts/antiphon live-lane-input-digest --check` must exit 0 before the commit. Run each of these through `scripts/antiphon build-slot --label <what> -- <command>`.

Authoring commands that build are build-slot leases. The red class runs, one filter each, are the failing-test evidence and are not extra checkpoint rows. Report them as `red-before CP-1` and `red-before CP-2` with counts. `Live_host_SIGTERM_logs_pid_ppid_and_pgrp` fails; the other four `Card1619LinuxHostExitTests` methods stay green. The new group-log method fails.

### S2 — the two logs

- `src/Antiphon.PtyHost/Program.cs`: after the shutdown token and the existing `CancelKeyPress` handler, on Linux only, `PosixSignalRegistration.Create(PosixSignal.SIGTERM, ...)`. In the callback set `context.Cancel = true`, write the host line, then `shutdown.Cancel()`. Do not throw out of the callback. Registration failure is logged with `log.Error` and does not take the host down; the new test then stays red, which is the right signal.
- `scripts/lib/CheckpointProcessRunner.cs`: in `RunCoreAsync`, after a successful `Start` on Linux, sample pgrp (D-3). In the `finally`, on Linux, write the stderr line, then the existing `Kill(-process.Id, 9)`. A failure to sample or to write still reaches the kill.

After the production edit, run `scripts/antiphon regenerate-derived-impact-index` once through a build slot. If `tests/derived-impact-index.json` changes, commit that generated file in S2. A second run must report unchanged. Do not hand-merge the index.

S2's class runs are the green checkpoint rows below. Commit S2 before the first checkpoint row so head mode sees a clean tip.

## Existing tests and the impacted-classes table

Migrations, public DTOs, HTTP routes, operation labels, remote script functions (`scripts/c590-remote.sh`, `scripts/*.sh`), and statement budgets: **none**. `CheckpointProcessRunner.cs` is not one of those paths.

`scripts/antiphon impacted-classes --path` at this base, for the paths S1 and S2 edit (`CheckpointProcessRunner.cs`, `src/Antiphon.PtyHost/Program.cs`, `tools/Antiphon.Checkpoints/Program.cs`, `Card1619LinuxHostExitTests.cs`, `tests/test-execution-policy.json`), returns kinds `checkpoint-tool`, `linux-only-policy`, `nightly-live-lane`, `pty-host-fixture`, `solution-test-project-membership`, and `test-fixture-cleanup`. The 2026-11-30 standing rule says Code, Review, and Merge do not run those rows; rc qualification covers them. They are not checkpoint rows here.

Two facts Code must not report as passed:

- `windowsFilters` names `Card1277PtyHostFixtureTests` because `src/Antiphon.PtyHost/**` matches `pty-host-fixture`. That class is Windows-required. This card's witness is Linux.
- `tests/test-execution-policy.json` is capped (`owed` includes eight further classes, first `ReleasePublishTests`). Changing the policy file is why D-7 reseals the pins instead of running that roster.

## Verification design

Lane: **Linux**. These rows are `[NativeLinuxOnly]`. A Windows run that only skips is not a pass. Do not pass `--platform` or `--runner` on the dispatch; the rows name the lane.

| Id | Behaviour | Class | Red before S2 | Green after S2 |
|---|---|---|---|---|
| V-1 | A pty-host sent SIGTERM writes one host-log line naming SIGTERM, its pid, its ppid, and its pgrp, then takes the managed shutdown (Host exiting, process exit 0). | `Card1619LinuxHostExitTests` | The new method fails. The other four methods pass. | 5 executed, 0 failed, 0 skipped. |
| V-2 | A session-leader parent is alive after `CheckpointProcessRunner` finishes a `setsid` child, and the new line names that child's pgrp rather than the parent pid. | `CheckpointProcessRunnerSetsidGroupLogTests` | The one method fails (no verb / no line). | 1 executed, 0 failed, 0 skipped. |

Roster check: `Card1619LinuxHostExitTests` is the only class of that name (`Card1619StopIntentTests`, `Card1619ExitWireTests`, `Card1619LinuxStopIntentTests`, `Card1619RunnerExitTests`, `Card1619UnixExitTests`, and `Card1619WindowsExitTests` are different segments). The new class name is unused. Filters are exact class segments, not a `(Checkpoint*)` or `(Card1619*)` prefix. No operand needs a trailing-star OR, so no pipe escapes.

Coverage the rows do not claim: SIGKILL of the host (still silent), the pid-reuse window (D-1, out of scope), and every tree-kill site (D-5).

### Checkpoints

Closed list. One build and one filter per row. Output directories avoid the substrings `ref` and `runtimes`. `Min` is executed TUnit results. The four methods already on `Card1619LinuxHostExitTests` plus `Live_host_SIGTERM_logs_pid_ppid_and_pgrp` are five results; none is an `[Arguments]` row.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S2 | `tests/Antiphon.PtyHost.Tests -> bin-c2141-pty/` | host-sigterm | `/*/*/Card1619LinuxHostExitTests/*` | V-1 | all 5 methods, 0 failed, 0 skipped | 5 | 8 | true |
| CP-2 | S2 | `tests/Antiphon.Tests.Checkpoints -> bin-c2141-group/` | setsid-group-log | `/*/*/CheckpointProcessRunnerSetsidGroupLogTests/*` | V-2 | the one method, 0 failed, 0 skipped | 1 | 8 | true |
| CP-3 | all | n/a | policy-pin | `scripts/antiphon live-lane-input-digest --check` | D-7 | exit 0 | n/a | 1 | false |
| CP-4 | all | n/a | impact-index | `scripts/antiphon regenerate-derived-impact-index` | S2 index | exit 0 and the run reports unchanged | n/a | 2 | false |

Ordinary Code floor is the sum of `EstimatedMinutes`: 19. Head mode, `--expected-source-sha` of the committed tip. The red-before runs in S1 use the same two class filters and are reported with that reason; they are not fifth and sixth rows.

## Performance budget

No measured p95 exists for these two classes on this runner. The estimates are provisional ceilings, not a sample. Neither row is expected to pass 30 minutes. A row that does is a Debug task with its timing evidence; do not quiet it by raising `[Timeout]`.

- **Selection.** CP-1 is the whole `Card1619LinuxHostExitTests` class (five methods) in `tests/Antiphon.PtyHost.Tests`. CP-2 is the one new method in `tests/Antiphon.Tests.Checkpoints`. No category batch, no downstream project graph beyond what those two project builds already compile. CP-3 and CP-4 are commands, not tests.
- **Durations.** CP-1's body is five detached host launches. Each existing method waits on the order of a 10-second connect and 5-second exit polls; the new method is the same shape. The provisional 8 minutes includes a cold `PtyHost.Tests` build plus slot wait. CP-2's body is one `setsid` plus one `dotnet exec` of the already-built checkpoint tool and a 0.3-second child; the provisional 8 minutes includes a cold `Antiphon.Tests.Checkpoints` build. Command rows are 1 and 2 minutes.
- **Phases.** No container, migration, snapshot, or external service. Per test: temp directory, process start, assert, delete. Build and slot wait stay on the checkpoint line, separate from the test body. The 200 ms pgrp retry is a cap, not added latency when the first `getpgid` succeeds.
- **Setup.** No once-per-assembly fixture. Isolation is a fresh temp directory and a fresh host or probe process per test. `[Timeout(60_000)]` on the new group-log method matches `CheckpointFixtureProcessTests` and `SafeDeleteProcessBoundaryTests`. That is about twice a body that should finish well under 30 seconds once the tool is built. It is not a measured 2x p95; Code records the wall time on the checkpoint line and does not treat the importer's `max(15, 3 * EstimatedMinutes)` row timeout as an R5 budget.
- **Recording.** The checkpoint receipt (`report.json` / `run.trx`) is the record. No external-call span.

## Risks

- The unconditional `kill(-process.Id, 9)` can still address a recycled process-group id after the child is reaped. This plan does not close that window. The new line is what a recurrence names.
- SIGKILL of the host still produces no line. Only SIGTERM becomes visible.
- Every Linux command through `CheckpointProcessRunner` gains one stderr line on the **parent**. The child's captured stdout and stderr are unchanged. The line has no argv.
- A SIGTERM that arrives after the start log and before the registration (session construction) still dies silently. The witness connects first, which is inside `RunAsync`, after registration. Detach must keep the System.Native signal pipe; this plan does not change `BecomeSessionLeaderOrExit`.
- `context.Cancel` must be true. Leaving it false lets the runtime terminate the process before `Host exiting` is written, which would look like today's bug.
- Resealing `policyHash` or `Pinned` by hand, or skipping it, fails the live-lane pin and the policy census later. CP-3 is the check. The owed impacted-classes roster is rc scope, not a claim of green.

## Activation

- The pty-host change is in the host binary. Hosts already running keep the old image until the session runner is restarted and respawns them. This plan does not restart anything. A master land is not activation.
- `CheckpointProcessRunner` is loaded by the next HostCleanup or checkpoint-tool process. No service restart.

## Cost

Provisional Code floor 19 minutes of checkpoint rows, plus authoring of the two slices. No row over 30 minutes is planned.

// CARD-0011, CARD-0075, CARD-0273, CARD-0310, CARD-0716, CARD-1527, CARD-1533, CARD-1680, CARD-1806: kill and restart the
// whole desktop Aspire stack (AppHost, server, client, dashboard), then wait for it to come back healthy with the intended
// build loaded (unit 31 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md; it replaced the body of
// scripts/restart-apphost.ps1, which stays a thin launcher because scripts/cutover-postgres-server2.ps1 starts it by path and
// the desktop-win-phase1-secrets command tells the operator to; the deploy-local command runs it in process since unit 49). The
// CLI runs it as
//
//   antiphon-scripts restart-apphost [--timeout-sec 150] [--max-wait-sec 600] [--lock-max-age-minutes 15]
//     [--expected-server-sha <sha>] [--graceful-stop-timeout-sec 20] [--skip-graceful-stop]
//     [--stop-only [--no-build] [--allow-worktree] [--what-if]]
//
// dev-aspire launches a new AppHost but does not stop an old one, so this command tears down first and then starts the
// "Antiphon AppHost" scheduled task (schtasks /Run; CARD-0427), whose autostart-apphost action runs dev-aspire outside the
// caller's process tree: a relaunch started by this process would die with an agent session's kill-on-close Job. CARD-2907:
// a supplied build runner, on a relaunch, builds the AppHost before the old server stops and writes the HEAD to
// logs/apphost.prebuild. A failed build kills nothing. --stop-only does not build. Before any
// lock or stop it refuses (exit 3) a task that is missing, disabled (CARD-1744 maintenance), unreadable or already running,
// and --no-build or --allow-worktree without --stop-only (the task's action is fixed). The session runner on 17204 is preserved
// (it survives AppHost restarts; the new AppHost adopts it). It is the only actor that kills: it takes
// logs/apphost.restart.lock for the whole run and refuses (exit 3, nothing killed) while that lock or logs/apphost.launch.lock
// is held (CARD-0075). A no-progress timeout (exit 1) or a DCP timeout (exit 4)
// leaves the restart lock on disk for LockMaxAgeMinutes, because the task's launch may still be coming up (CARD-0310);
// exit 0, a failed task start, a failed build, a task that ended non-zero and a dead launch remove it.
//
// Exit codes: 0 restarted, dashboard up, /health 200 and /api/version naming the intended HEAD (also --stop-only finished);
// 1 failed (schtasks /Run failed, build failed, the task ended non-zero or the AppHost exited, no progress for --timeout-sec,
// or --max-wait-sec reached); 3 refused (a linked or unverifiable worktree, a phone-home configuration, the task admission,
// --no-build or --allow-worktree or --what-if without --stop-only, SHA admission, a launch or restart in flight; nothing was
// killed); 4 Aspire's DCP dependency check timed out; 5 server build unverified (health
// succeeded but /api/version did not name the intended SHA; the lock is kept and the child left running). Usage 2.
//
// Every observation of the machine is IAppHostPlatform's; the clock, the sleep and git are the host's. Plain C#: no
// PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Antiphon.Nightly
{
    /// <summary>The restart-apphost command's options (restart-apphost.ps1's parameters in kebab case).</summary>
    public sealed class AppHostRestartOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "restart-apphost [--timeout-sec 150] [--max-wait-sec 600] [--lock-max-age-minutes 15] [--expected-server-sha <sha>] "
            + "[--graceful-stop-timeout-sec 20] [--skip-graceful-stop] [--stop-only [--no-build] [--allow-worktree] [--what-if]]";

        private static readonly string[] Valued = { "--timeout-sec", "--max-wait-sec", "--lock-max-age-minutes", "--expected-server-sha", "--graceful-stop-timeout-sec" };
        private static readonly string[] Switches = { "--no-build", "--allow-worktree", "--skip-graceful-stop", "--stop-only", "--what-if" };

        /// <summary>Accepted only with StopOnly (CARD-0427: the task's action is fixed); without it the restart refuses.</summary>
        public bool NoBuild { get; init; }

        /// <summary>The no-progress window of the health wait, in seconds (CARD-1680).</summary>
        public int TimeoutSec { get; init; } = 150;

        /// <summary>The hard cap of the whole health wait (never below TimeoutSec).</summary>
        public int MaxWaitSec { get; init; } = 600;

        /// <summary>A lock older than this is ignored.</summary>
        public int LockMaxAgeMinutes { get; init; } = AppHost.LockMaxAgeMinutes;

        /// <summary>Allow a linked worktree to stop the shared local stack (StopOnly only; CARD-0427: without it the restart refuses).</summary>
        public bool AllowWorktree { get; init; }

        /// <summary>The full SHA that must equal the checkout's HEAD; empty: that HEAD.</summary>
        public string ExpectedServerSha { get; init; } = "";

        /// <summary>Seconds to wait for the server pid after a 202 from POST /api/operator/shutdown.</summary>
        public int GracefulStopTimeoutSec { get; init; } = 20;

        /// <summary>Skip the graceful POST and go straight to the force-kill.</summary>
        public bool SkipGracefulStop { get; init; }

        /// <summary>Stop and free the AppHost ports, then exit before dev-aspire (Postgres and 17204 untouched).</summary>
        public bool StopOnly { get; init; }

        /// <summary>With StopOnly: print the stop and change nothing. Without it: refuse.</summary>
        public bool WhatIf { get; init; }

        /// <summary>The checkout whose stack restarts (its logs, its AppHost and HEAD).</summary>
        public string RepoRoot { get; init; } = "";

        /// <summary>The flags after the command name; the checkout comes from the CLI.</summary>
        public static AppHostRestartOptions Parse(IReadOnlyList<string> arguments, string repoRoot)
        {
            var flags = NightlyArgs.Parse(arguments, Valued, Switches);
            return new AppHostRestartOptions
            {
                NoBuild = flags.Switch("--no-build"),
                TimeoutSec = flags.Int("--timeout-sec", 150),
                MaxWaitSec = flags.Int("--max-wait-sec", 600),
                LockMaxAgeMinutes = flags.Int("--lock-max-age-minutes", AppHost.LockMaxAgeMinutes),
                AllowWorktree = flags.Switch("--allow-worktree"),
                ExpectedServerSha = flags.Value("--expected-server-sha", "") ?? "",
                GracefulStopTimeoutSec = flags.Int("--graceful-stop-timeout-sec", 20),
                SkipGracefulStop = flags.Switch("--skip-graceful-stop"),
                StopOnly = flags.Switch("--stop-only"),
                WhatIf = flags.Switch("--what-if"),
                RepoRoot = repoRoot ?? "",
            };
        }
    }

    /// <summary>The desktop AppHost restart (restart-apphost.ps1's body).</summary>
    public static class AppHostRestart
    {
        // CARD-2209: /health took 4-6s on the loaded desktop. Allow twice the high end for the shutdown response.
        private const int ShutdownAcceptTimeoutSec = 12;

        private static readonly Regex Url = new Regex("^https?://", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>Restarts the stack; the exit code (see the file comment). An unexpected failure is one ERROR line and exit 1.</summary>
        /// <param name="build">When set, and this is a relaunch, the AppHost is built before the old server stops (CARD-2907). Null keeps the previous order.</param>
        public static int Run(AppHostRestartOptions options, NightlyHost host, IAppHostPlatform platform, BuildSlotRunner build = null)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var files = platform.Files;
            var root = options.RepoRoot;
            var restartBegan = host.UtcNow;
            AppHostTaskRun taskBefore = null;
            void Say(string line) => host.Out.WriteLine(line);

            var worktree = AppHostWorktree.Classify(host, files, root);
            if (!worktree.Verified || (!worktree.IsMainWorktree && !options.AllowWorktree))
            {
                foreach (var line in worktree.GuardMessage(false)) Say(line);
                return 3;
            }
            if (!worktree.IsMainWorktree) foreach (var line in worktree.GuardMessage(true)) Say(line);

            if (!options.StopOnly)
            {
                var refusal = WindowsPhoneHome.LaunchRefusal(files.File.Exists(platform.PhoneHomeConfigPath), platform.PhoneHomeConfigPath);
                if (refusal != null)
                {
                    Say(refusal);
                    return 3;
                }
                var admission = TaskAdmission(options, platform, out taskBefore);
                if (admission != null)
                {
                    Say(admission);
                    Say("  Nothing was killed.");
                    return 3;
                }
            }

            var logDir = AppHost.LogDir(files, root);
            var pidFile = files.Path.Combine(logDir, "apphost.pid");
            var urlFile = files.Path.Combine(logDir, "apphost-dashboard-url.txt");
            var logFile = files.Path.Combine(logDir, "apphost.log");
            var launchLock = files.Path.Combine(logDir, "apphost.launch.lock");
            var restartLock = files.Path.Combine(logDir, "apphost.restart.lock");
            var watchdogLog = files.Path.Combine(logDir, "watchdog-apphost.log");
            var portList = string.Join(",", AppHost.OwnedPorts.Select(port => port.ToString(CultureInfo.InvariantCulture)));

            if (options.WhatIf && !options.StopOnly)
            {
                Say("REFUSED: --what-if is only valid with --stop-only. A restart was not started.");
                Say("  Nothing was killed.");
                return 3;
            }
            if (options.StopOnly && options.WhatIf)
            {
                string launch = null, restart = null;
                if (files.Directory.Exists(logDir))
                {
                    launch = AppHostLocks.Active(platform, launchLock, options.LockMaxAgeMinutes, "launch lock", host.UtcNow);
                    restart = AppHostLocks.Active(platform, restartLock, options.LockMaxAgeMinutes, "restart lock", host.UtcNow);
                }
                if (launch != null || restart != null)
                {
                    Say("REFUSED: a launch or restart is in flight - " + (launch ?? restart));
                    Say("  Nothing was killed.");
                    return 3;
                }
                Say("STOP-ONLY WHATIF: would POST /api/operator/shutdown, free AppHost ports, and exit before dev-aspire.");
                Say("  ports: " + portList);
                Say("  preserving session-runner port " + AppHost.SessionRunnerPort.ToString(CultureInfo.InvariantCulture) + " and antiphon-postgres.");
                Say("  Nothing was stopped. Nothing was launched.");
                return 0;
            }

            Say("Restarting Antiphon AppHost...");
            // Refuse before any kill when anything else is launching or restarting: a refusal leaves the stack as it was.
            files.Directory.CreateDirectory(logDir);
            var launchInFlight = AppHostLocks.Active(platform, launchLock, options.LockMaxAgeMinutes, "launch lock", host.UtcNow);
            if (launchInFlight != null)
            {
                Say("REFUSED: a launch is in flight - " + launchInFlight);
                Say("  dev-aspire is still bringing the stack up. Killing it now would time out its");
                Say("  DCP dependency check (CARD-0075). Wait for it, then re-run if it did not come up.");
                Say("  Nothing was killed.");
                return 3;
            }

            var held = AppHostLocks.TakeRestart(platform, host, restartLock, root, options.LockMaxAgeMinutes);
            if (!held.Acquired)
            {
                Say("REFUSED: another restart is in flight - " + held.Reason);
                Say("  A second teardown over the top of the first is exactly what times out the DCP");
                Say("  dependency check (CARD-0075). Wait for it to finish, then check http://localhost:17202/health.");
                Say("  Nothing was killed. A dead holder is not a reason to delete " + restartLock + ".");
                Say("  Inspect both locks, launcher output, owned processes, listeners and health.");
                Say("  Early recovery needs the same lock identity on two watchdog fires within five minutes,");
                Say("  holder state Dead, launcher activity Absent, connection-refused health, and no launch lock.");
                Say("  Otherwise wait for LockMaxAgeMinutes. Unknown, live, slow, or replacement evidence does not qualify.");
                return 3;
            }

            // CARD-0310: keep the stamp on disk after this run when the spawned launch may still be launching; cleared on a
            // healthy exit 0 and on a failed build or dead launch (which also stop the child).
            var state = new RestartState { Output = host.Out };
            try
            {
                return Restart(options, host, platform, state, new RestartPaths(root, logDir, pidFile, urlFile, logFile, launchLock, restartLock, watchdogLog), restartBegan, taskBefore, build);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidOperationException || e is System.ComponentModel.Win32Exception
                || e is PlatformNotSupportedException || e is ArgumentException)
            {
                if (state.Output != TextWriter.Null || !ReferenceEquals(host.Error, host.Out))
                    host.Error.WriteLine("ERROR: restart-apphost failed: " + e.Message);
                return 1;
            }
            finally
            {
                held.Release(state.KeepLock);
            }
        }

        // CARD-0427 D-2..D-4: one read of the logon task, before any lock or stop; the refusal line, or null to go ahead.
        private static string TaskAdmission(AppHostRestartOptions options, IAppHostPlatform platform, out AppHostTaskRun before)
        {
            before = null;
            const string task = "'" + AppHost.LogonTaskName + "'";
            if (options.NoBuild)
                return "REFUSED: --no-build is only valid with --stop-only: the relaunch runs scheduled task " + task + ", whose action is fixed (CARD-0427).";
            if (options.AllowWorktree)
                return "REFUSED: --allow-worktree is only valid with --stop-only: scheduled task " + task + " launches the checkout it was registered from (CARD-0427).";
            var info = platform.Task(AppHost.LogonTaskName);
            if (info.State == "Missing")
                return "REFUSED: scheduled task " + task + " is not registered; the relaunch needs it. Register it with scripts\\antiphon.cmd install-autostart --apphost-only.";
            if (info.State == "Disabled")
                return "REFUSED: scheduled task " + task + " is disabled (AppHost maintenance, CARD-1744); restart-apphost never bypasses it. Enable the task first if the AppHost should run.";
            if (info.State != "Enabled")
                return "REFUSED: scheduled task " + task + " could not be read: " + info.Detail;
            before = platform.TaskRun(AppHost.LogonTaskName);
            if (before.Running == true)
                return "REFUSED: scheduled task " + task + " is running: a launch is already in flight. Wait for it, then check http://localhost:17202/health."
                    + " Stopping it kills a launch still coming up (CARD-0075). Stop it only when all of these hold: Get-ScheduledTaskInfo -TaskName " + task
                    + " shows its LastRunTime is more than 30 minutes old (autostart's own Docker, Postgres and health waits total 10 minutes, longer under load);"
                    + " logs\\apphost.log and logs\\autostart-apphost.log have both stopped growing; no logs\\apphost.launch.lock is held;"
                    + " and http://localhost:17202/health does not answer. Then Stop-ScheduledTask -TaskName " + task + " and re-run restart-apphost.";
            if (before.Running == null)
                return "REFUSED: scheduled task " + task + " could not be read: its run state is unknown.";
            return null;
        }

        // CARD-0427 D-5/D-7: the started task as the wait's child. It has ended when a fresh read shows it not running, a last
        // run other than the admission read's, and a result; a non-zero end counts only while no fresh AppHost (this launch's
        // pid file) is alive, since autostart-apphost gives up on health after 180 s while a slow launch may still come up.
        // ExitCode is the result the last HasExited read saw. Stop ends the task.
        private sealed class TaskLaunch(IAppHostPlatform platform, AppHostTaskRun before, Func<bool> freshAlive) : IAppHostChild
        {
            private const int StillRunning = 0x41301;
            private int? _result;

            public int Pid => 0;

            public bool HasExited
            {
                get
                {
                    var now = platform.TaskRun(AppHost.LogonTaskName);
                    // Review 1452516d A-1: a read as the task starts can show it Ready with result 0x41301 (SCHED_S_TASK_RUNNING).
                    var ended = now.Running == false && now.LastRunUtc != before.LastRunUtc && now.LastResult.HasValue && now.LastResult != StillRunning;
                    _result = ended ? now.LastResult : null;
                    return ended && (now.LastResult == 0 || !freshAlive());
                }
            }

            public int? ExitCode => _result;

            public void Stop() => platform.Run("schtasks.exe", new[] { "/End", "/TN", AppHost.LogonTaskName }, 30);
        }

        private sealed class RestartState
        {
            public bool KeepLock;
            public volatile TextWriter Output;

            // A synchronous console write cannot be cancelled. Give the shutdown report one bounded
            // attempt after cleanup, and never queue later writes behind a stuck Console.Out lock.
            public void ReportShutdown(List<string> lines)
            {
                if (lines.Count == 0) return;
                var writer = new Thread(() =>
                {
                    try
                    {
                        foreach (var line in lines) Output.WriteLine(line);
                    }
                    catch (Exception) { Output = TextWriter.Null; }
                }) { IsBackground = true, Name = "restart-shutdown-report" };
                writer.Start();
                if (!writer.Join(TimeSpan.FromMilliseconds(250))) Output = TextWriter.Null;
            }
        }

        private sealed record RestartPaths(string Root, string LogDir, string PidFile, string UrlFile, string LogFile, string LaunchLock,
            string RestartLock, string WatchdogLog);

        private static int Restart(AppHostRestartOptions options, NightlyHost host, IAppHostPlatform platform, RestartState state, RestartPaths paths, DateTime restartBegan,
            AppHostTaskRun taskBefore, BuildSlotRunner build)
        {
            var files = platform.Files;
            void Say(string line) => state.Output.WriteLine(line);
            var root = paths.Root;
            var expectedGiven = !string.IsNullOrWhiteSpace(options.ExpectedServerSha);

            var sourceHead = AppHostProbes.SourceHead(host, root);
            if (sourceHead == null)
            {
                Say("REFUSED: could not read a full HEAD SHA from source root " + root);
                if (expectedGiven) Say("  supplied --expected-server-sha: " + options.ExpectedServerSha);
                Say("  Update the canonical checkout, then re-run.");
                Say("  Nothing was killed.");
                return 3;
            }
            var expectedSha = sourceHead;
            if (expectedGiven)
            {
                if (!AppHostProbes.IsSha(options.ExpectedServerSha))
                {
                    Say("REFUSED: --expected-server-sha is not a full 40- or 64-character SHA: " + options.ExpectedServerSha);
                    Say("  source root: " + root);
                    Say("  HEAD: " + sourceHead);
                    Say("  Update the canonical checkout, then re-run.");
                    Say("  Nothing was killed.");
                    return 3;
                }
                if (!string.Equals(options.ExpectedServerSha.ToLowerInvariant(), sourceHead, StringComparison.Ordinal))
                {
                    Say("REFUSED: --expected-server-sha " + options.ExpectedServerSha + " does not match source-root HEAD " + sourceHead);
                    Say("  source root: " + root);
                    Say("  Update the canonical checkout, then re-run.");
                    Say("  Nothing was killed.");
                    return 3;
                }
                expectedSha = options.ExpectedServerSha.ToLowerInvariant();
            }
            if (AppHostProbes.TrackedEdits(host, root))
                Say("NOTE: source checkout has tracked edits; SHA equality does not prove uncommitted behavior is loaded. Probe the changed feature directly.");
            var indexLock = AppHostGitIndexLock.Read(platform, host, root);
            if (indexLock != null) Say(indexLock.Note());

            // CARD-2907: build while the old server is still up. A failure returns before any kill.
            if (build != null && !options.StopOnly && AppHostPrebuild.Build(root, sourceHead, host, files, build, state.Output) != 0)
                return 1;

            // Which process owns the session runner port, so it is never killed.
            var runnerPid = platform.PortOwners(AppHost.SessionRunnerPort).FirstOrDefault();
            if (runnerPid != 0) Say("  preserving session-runner (PID " + runnerPid.ToString(CultureInfo.InvariantCulture) + " on " + AppHost.SessionRunnerPort.ToString(CultureInfo.InvariantCulture) + ")");
            platform.CheckDaemonBuild(host);

            // Ask the server to drain and stop. Refusals never reach this; the wait is not charged to the health window. The
            // force-kill below still runs.
            var shutdown = new List<string>();
            string shutdownTiming = null;
            if (!options.SkipGracefulStop)
            {
                var request = new LiveStartupPhase(host, "shutdown-accept");
                var graceful = platform.GracefulStop("restart-apphost", ShutdownAcceptTimeoutSec);
                var accepted = graceful.Class == "accepted" && graceful.Pid.HasValue;
                shutdownTiming = request.Capture(accepted);
                if (accepted)
                {
                    var exited = WaitForExit(host, platform, graceful.Pid.Value, options.GracefulStopTimeoutSec);
                    var pid = graceful.Pid.Value.ToString(CultureInfo.InvariantCulture);
                    shutdown.Add(exited.HasValue
                        ? "  graceful stop accepted; server PID " + pid + " exited after " + exited.Value.ToString(CultureInfo.InvariantCulture) + "s"
                        : "  graceful stop accepted; server PID " + pid + " still alive after " + options.GracefulStopTimeoutSec.ToString(CultureInfo.InvariantCulture) + "s; forcing");
                }
                else
                {
                    shutdown.Add("  graceful stop " + graceful.Class + ": " + graceful.Detail + "; forcing (accept budget "
                        + ShutdownAcceptTimeoutSec.ToString(CultureInfo.InvariantCulture) + "s)");
                }
            }

            // 1) The AppHost wrapper and the dotnet AppHost tree.
            var appHostPid = ReadPid(files, paths.PidFile);
            if (appHostPid.HasValue)
            {
                platform.StopTree(appHostPid.Value);
                shutdown.Add("  killed AppHost wrapper tree (PID " + appHostPid.Value.ToString(CultureInfo.InvariantCulture) + ")");
            }

            // 2) Every AppHost-owned port (DCP children often escape the wrapper tree); never the session runner.
            host.Sleep(TimeSpan.FromSeconds(1));
            foreach (var port in AppHost.OwnedPorts)
                foreach (var owner in platform.PortOwners(port))
                {
                    if (owner == runnerPid) continue;
                    platform.StopProcess(owner);
                    shutdown.Add("  freed port " + port.ToString(CultureInfo.InvariantCulture) + " (PID " + owner.ToString(CultureInfo.InvariantCulture) + ")");
                }

            // 3) Stale DCP and dashboard processes an unclean exit left behind.
            foreach (var stray in platform.Processes(new[] { "dcpctrl", "Aspire.Dashboard" }))
            {
                if (stray.Pid == runnerPid) continue;
                platform.StopProcess(stray.Pid);
                shutdown.Add("  killed stale " + stray.Name + " (PID " + stray.Pid.ToString(CultureInfo.InvariantCulture) + ")");
            }
            // Keep the human-readable outcome even if only the timing sink fails.
            if (shutdownTiming != null) shutdown.Add(shutdownTiming);
            state.ReportShutdown(shutdown);

            var indexLockAfter = AppHostGitIndexLock.Read(platform, host, root);
            if (indexLockAfter != null && indexLockAfter.LastWriteTimeUtc > restartBegan)
                Say("NOTE: git index lock appeared during this restart's kill (mtime after the restart began); probably orphaned by this restart's kill. "
                    + indexLockAfter.Path + ". Remove it with: Remove-Item '" + indexLockAfter.Path + "'. Never remove a lock while a git process older than it is running.");

            if (options.StopOnly)
            {
                Say("STOP-ONLY: AppHost stopped. Relaunch skipped.");
                Say("  preserving session-runner port " + AppHost.SessionRunnerPort.ToString(CultureInfo.InvariantCulture) + " and antiphon-postgres.");
                return 0;
            }

            // 4) Reset the launch signals so the wait is not fooled by stale state (CARD-1680: the log is rotated, not emptied).
            try { files.File.Delete(paths.UrlFile); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            AppHostLaunchLog.Rotate(files, paths.LogFile);

            // 5) Relaunch through the logon task (CARD-0427): Task Scheduler owns the launch, outside this process's Job.
            Say("  starting scheduled task '" + AppHost.LogonTaskName + "'...");
            var taskLog = files.Path.Combine(paths.LogDir, "autostart-apphost.log");
            DateTime? stalePidStamp = files.File.Exists(paths.PidFile) ? files.File.GetLastWriteTimeUtc(paths.PidFile) : null;
            var started = platform.Run("schtasks.exe", new[] { "/Run", "/TN", AppHost.LogonTaskName }, 30);
            if (started.TimedOut || started.ExitCode != 0)
            {
                var first = (started.Output ?? "").Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
                Say("AppHost task '" + AppHost.LogonTaskName + "' did not start (schtasks " + (started.TimedOut ? "timed out" : "exit " + started.ExitCode.ToString(CultureInfo.InvariantCulture))
                    + "): " + first);
                Say("  The AppHost is stopped. Fix the cause, then run: Start-ScheduledTask -TaskName '" + AppHost.LogonTaskName + "'");
                return 1;
            }
            state.KeepLock = true;
            var child = new TaskLaunch(platform, taskBefore, () =>
            {
                var fresh = LaunchedPid(files, paths.PidFile, stalePidStamp);
                return fresh.HasValue && platform.Holder(fresh.Value) == AppHostHolder.Alive;
            });

            return Wait(options, host, platform, state, paths, child, expectedSha, taskLog, stalePidStamp);
        }

        // 6) The dashboard URL, backend health and the intended loaded SHA. CARD-1680: TimeoutSec is a no-progress window; log or
        // task log growth, the URL file, the server port opening, the dashboard's first answer (CARD-1806) or a non-200
        // /health answer restart it, up to MaxWaitSec from the launch. Progress is not credited once /health answers 200: the SHA
        // check then has the rest of the current window.
        private static int Wait(AppHostRestartOptions options, NightlyHost host, IAppHostPlatform platform, RestartState state, RestartPaths paths,
            IAppHostChild child, string expectedSha, string taskLog, DateTime? stalePidStamp)
        {
            var files = platform.Files;
            void Say(string line) => state.Output.WriteLine(line);
            var waitStarted = host.UtcNow;
            var hardCap = Math.Max(options.MaxWaitSec, options.TimeoutSec);
            var hardDeadline = waitStarted.AddSeconds(hardCap);
            var deadline = waitStarted.AddSeconds(options.TimeoutSec);
            var lastProgressAt = waitStarted;
            var lastProgress = "launch started";
            var progressFiles = new[] { paths.LogFile, taskLog, paths.UrlFile };
            var snapshot = AppHostLaunchLog.Snapshot(platform, progressFiles);
            var waitEnd = "no-progress";
            string dashUrl = null;
            var backendEverHealthy = false;
            var backendHealthy = false;
            var verified = false;
            var clientOk = false;
            string observed = null;
            var reason = "unavailable";
            string freshHead = null;
            var timing = new LiveStartupPhase(host, "health-wait");
            try
            {
                while (true)
                {
                    var now = host.UtcNow;
                    if (now >= hardDeadline) { waitEnd = "hard-cap"; break; }
                    if (now >= deadline) { waitEnd = "no-progress"; break; }
                    var poll = TimeSpan.FromSeconds(3);
                    var untilDeadline = (deadline < hardDeadline ? deadline : hardDeadline) - now;
                    host.Sleep(untilDeadline < poll ? untilDeadline : poll);
                    now = host.UtcNow;
                    if (now >= hardDeadline) { waitEnd = "hard-cap"; break; }
                    if (now >= deadline) { waitEnd = "no-progress"; break; }
                    if (dashUrl == null && files.File.Exists(paths.UrlFile))
                    {
                        string text = null;
                        try { text = files.File.ReadAllText(paths.UrlFile).Trim(); }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                        if (text != null && Url.IsMatch(text)) dashUrl = text;
                    }
                    // CARD-1806: dev-aspire gives up on the URL file 90 s after the launch, build included; ask the pinned port.
                    string dashFound = null;
                    if (dashUrl == null)
                    {
                        var dashboard = "http://localhost:" + AppHost.DashboardPort.ToString(CultureInfo.InvariantCulture);
                        var probe = platform.Get(dashboard + "/", 3);
                        if (probe.StatusCode.HasValue) { dashUrl = dashboard; dashFound = dashboard; }
                    }
                    var verdict = AppHostLaunchLog.Verdict(files, paths.LogFile);
                    if (verdict.Kind == "BuildFailed")
                    {
                        state.KeepLock = false;
                        child.Stop();
                        Say("AppHost build FAILED - check: Get-Content '" + paths.LogFile + "' -Tail 40");
                        return 1;
                    }
                    if (verdict.Kind == "DcpDependencyTimeout")
                    {
                        // The exception names podman because podman's probe had returned when the deadline hit; say what docker
                        // reported. The lock stays: the spawned launch may still be in flight.
                        foreach (var line in AppHostLaunchLog.DcpTimeoutLines(paths.LogFile, verdict, AppHostLaunchLog.Docker(platform, host, 10), paths.LaunchLock,
                            paths.RestartLock, paths.WatchdogLog))
                            Say(line);
                        return 4;
                    }
                    if (!backendEverHealthy)
                    {
                        // CARD-1680: a dead launch ends the wait at once instead of at the window.
                        if (LauncherFailure(child).HasValue) { waitEnd = "launcher-exited"; break; }
                        var launched = LaunchedPid(files, paths.PidFile, stalePidStamp);
                        if (launched.HasValue && platform.Holder(launched.Value) != AppHostHolder.Alive && platform.PortOwners(AppHost.ServerPort).Count == 0)
                        {
                            state.KeepLock = false;
                            child.Stop();
                            Say("AppHost process " + launched.Value.ToString(CultureInfo.InvariantCulture)
                                + " exited before health was confirmed and nothing listens on 17202; removing this restart's lock.");
                            Say("  check: Get-Content '" + paths.LogFile + "' -Tail 40; task output: " + taskLog);
                            return 1;
                        }
                    }
                    var previous = snapshot;
                    snapshot = AppHostLaunchLog.Snapshot(platform, progressFiles);
                    var progress = AppHostLaunchLog.Progress(previous, snapshot);
                    if (progress == null && dashFound != null) progress = "dashboard answered on " + dashFound;
                    AppHostHttpAnswer health = null;
                    if (dashUrl != null) health = platform.Get("http://localhost:" + AppHost.ServerPort.ToString(CultureInfo.InvariantCulture) + "/health", 5);
                    backendHealthy = health != null && health.StatusCode == 200;
                    if (progress == null && health != null && health.StatusCode.HasValue && !backendHealthy)
                        progress = "/health answered " + health.StatusCode.Value.ToString(CultureInfo.InvariantCulture);
                    if (progress != null && !backendEverHealthy && !backendHealthy)
                    {
                        lastProgressAt = host.UtcNow;
                        lastProgress = progress;
                        deadline = lastProgressAt.AddSeconds(options.TimeoutSec);
                    }
                    if (!backendHealthy)
                    {
                        verified = false;
                        continue;
                    }
                    backendEverHealthy = true;
                    var identity = AppHostProbes.LoadedIdentity(platform.Get("http://localhost:" + AppHost.ServerPort.ToString(CultureInfo.InvariantCulture) + "/api/version", 5));
                    var shaOk = identity.Ok && identity.Sha.ToLowerInvariant() == expectedSha;
                    clientOk = shaOk && platform.Get(AppHost.ClientUrl, 5).StatusCode == 200;
                    var identityDeadline = deadline < hardDeadline ? deadline : hardDeadline;
                    var remaining = identityDeadline - host.UtcNow;
                    var headTimedOut = remaining <= TimeSpan.Zero;
                    if (!headTimedOut)
                    {
                        try { freshHead = AppHostProbes.SourceHead(host, paths.Root, remaining); }
                        catch (TimeoutException) { headTimedOut = true; }
                    }
                    if (headTimedOut || host.UtcNow >= identityDeadline)
                    {
                        verified = false;
                        reason = "source HEAD deadline expired";
                        observed = null;
                        if (host.UtcNow >= hardDeadline) waitEnd = "hard-cap";
                        break;
                    }
                    var moved = freshHead == null || freshHead != expectedSha;
                    if (shaOk && !moved)
                    {
                        verified = true;
                        observed = identity.Sha;
                        if (clientOk) break;
                        continue;
                    }
                    verified = false;
                    if (moved) { reason = "checkout moved"; observed = freshHead; }
                    else if (identity.Ok) { reason = identity.Sha; observed = identity.Sha; }
                    else { reason = identity.Reason; observed = identity.Sha; }
                }
            }
            finally
            {
                Say(timing.Capture(verified && clientOk));
            }

            var waited = (int)(host.UtcNow - waitStarted).TotalSeconds;
            var progressAge = (int)(host.UtcNow - lastProgressAt).TotalSeconds;
            var summary = "  health wait ended after " + waited.ToString(CultureInfo.InvariantCulture) + "s: "
                + (waitEnd == "hard-cap"
                    ? "hit the hard cap of " + hardCap.ToString(CultureInfo.InvariantCulture) + "s"
                    : "no launch progress for " + options.TimeoutSec.ToString(CultureInfo.InvariantCulture) + "s (hard cap " + hardCap.ToString(CultureInfo.InvariantCulture) + "s)")
                + "; last progress: " + lastProgress + ", " + progressAge.ToString(CultureInfo.InvariantCulture) + "s ago";
            var launcherFailure = LauncherFailure(child);
            if (!backendEverHealthy && launcherFailure.HasValue)
            {
                state.KeepLock = false;
                Say("AppHost task '" + AppHost.LogonTaskName + "' ended with result " + launcherFailure.Value.ToString(CultureInfo.InvariantCulture)
                    + " before health was confirmed; removing this restart's lock.");
                Say("  task output: " + taskLog);
                return 1;
            }
            if (dashUrl != null && backendHealthy && verified)
            {
                if (!clientOk)
                {
                    Say("Backend healthy with server " + observed + ", but the client on 17203 did not return HTTP 200.");
                    Say(summary);
                    Say("  Check the client resource in the Aspire dashboard and " + paths.LogFile + ".");
                    Say("  Leaving " + paths.RestartLock + " so a watchdog fire treats this as still in flight.");
                    return 1;
                }
                state.KeepLock = false;
                Say("AppHost restarted - dashboard " + dashUrl + ", backend healthy, server " + observed + ".");
                return 0;
            }
            if (dashUrl != null && backendHealthy)
            {
                Say(summary);
                Say("REFUSED: server build unverified (exit 5).");
                Say("  expected SHA: " + expectedSha);
                Say("  observed SHA: " + (string.IsNullOrWhiteSpace(observed) ? reason : observed));
                Say("  reason: " + reason);
                if (reason == "checkout moved") Say("  checkout moved: expected " + expectedSha + ", HEAD now " + freshHead);
                Say("  source root: " + paths.Root);
                Say("  lock: " + paths.RestartLock);
                Say("  inspect: Get-Content '" + paths.LogFile + "' -Tail 40; Get-Content '" + paths.RestartLock + "'");
                Say("  The launched child was left running; the restart lock is retained.");
                return 5;
            }
            if (dashUrl != null)
            {
                if (backendEverHealthy)
                    Say("Dashboard up (" + dashUrl + ") but backend health was lost while waiting for restart readiness.");
                else
                    Say("Dashboard up (" + dashUrl + ") but backend health not confirmed in " + waited.ToString(CultureInfo.InvariantCulture) + "s.");
                Say(summary);
                Say("  Leaving " + paths.RestartLock + " so a watchdog fire treats this as still in flight.");
                return 1;
            }
            Say("AppHost did not come up within " + waited.ToString(CultureInfo.InvariantCulture) + "s - check '" + paths.LogFile + "'.");
            Say(summary);
            Say("  NOTE: the dev-aspire the AppHost task started may STILL be launching (its own");
            Say("  budget is longer than " + waited.ToString(CultureInfo.InvariantCulture) + "s). Do not re-run blind - re-running kills a");
            Say("  DCP that is still coming up (CARD-0075). Check " + paths.LaunchLock + " first.");
            Say("  Leaving " + paths.RestartLock + " for LockMaxAgeMinutes. Do not delete it to force a retry.");
            Say("  Prefer inspection, guarded dead-launch admission, or ordinary expiry.");
            return 1;
        }

        /// <summary>Wait-AppHostProcessExit: whole seconds until the process is gone, or null after the timeout (polled each second).</summary>
        public static int? WaitForExit(NightlyHost host, IAppHostPlatform platform, int pid, int timeoutSec)
        {
            var started = host.UtcNow;
            while (true)
            {
                if (platform.Holder(pid) != AppHostHolder.Alive) return Math.Max(0, (int)Math.Floor((host.UtcNow - started).TotalSeconds));
                if ((host.UtcNow - started).TotalSeconds >= timeoutSec) return null;
                host.Sleep(TimeSpan.FromSeconds(1));
            }
        }

        /// <summary>Get-AppHostLauncherFailure: the launcher's non-zero exit code once it has exited, else null.</summary>
        public static int? LauncherFailure(IAppHostChild child)
        {
            if (child == null || !child.HasExited) return null;
            var code = child.ExitCode;
            return code.HasValue && code.Value != 0 ? code : null;
        }

        /// <summary>
        /// Get-AppHostLaunchedPid (CARD-1680): the AppHost wrapper pid dev-aspire wrote for this launch. A pid file still
        /// carrying the write time it had before the launch belongs to the AppHost the restart killed.
        /// </summary>
        public static int? LaunchedPid(System.IO.Abstractions.IFileSystem files, string pidFile, DateTime? staleStampUtc)
        {
            if (!files.File.Exists(pidFile)) return null;
            if (staleStampUtc.HasValue && files.File.GetLastWriteTimeUtc(pidFile) == staleStampUtc.Value) return null;
            return ReadPid(files, pidFile);
        }

        private static int? ReadPid(System.IO.Abstractions.IFileSystem files, string path)
        {
            if (!files.File.Exists(path)) return null;
            string text;
            try { text = files.File.ReadAllText(path).Trim(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return null; }
            return Regex.IsMatch(text, @"^\d+$") && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : null;
        }
    }
}

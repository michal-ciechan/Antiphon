using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-0427 (docs/superpowers/plans/2026-12-24-card-0427-restart-apphost-task-handoff-plan.md): restart-apphost relaunches
/// through the "Antiphon AppHost" scheduled task (schtasks /Run), so the AppHost is owned by Task Scheduler and never by the
/// caller's kill-on-close Job. Every refusal happens before anything is stopped and writes no lock; a disabled task (CARD-1744
/// maintenance) is never bypassed. V-1 and R-1..R-11 run on AppHostWorld's fake clock: no process, no schtasks, no real task.
/// </summary>
[Category("Unit")]
public sealed class AppHostRestartTaskHandoffTests
{
    private const string TaskStart = "run schtasks.exe /Run /TN " + Antiphon.Nightly.AppHost.LogonTaskName;

    private static (int Exit, string Text) Run(AppHostWorld world, params string[] arguments)
    {
        var before = world.Out.ToString().Length;
        var exit = AppHostRestart.Run(AppHostRestartOptions.Parse(arguments, world.Root), world.Host(), world);
        return (exit, world.Out.ToString()[before..] + world.Error.ToString());
    }

    private static AppHostWorld World(Action<AppHostWorld>? configure = null)
    {
        var world = new AppHostWorld();
        File.WriteAllText(world.LogPath("apphost.pid"), "111");
        configure?.Invoke(world);
        return world;
    }

    private static void NothingStopped(AppHostWorld world, (int Exit, string Text) r)
    {
        r.Exit.ShouldBe(3, r.Text);
        r.Text.ShouldContain("Nothing was killed.");
        (world.Count("graceful"), world.Count("stop-tree"), world.Count("stop-id"), world.Count("run schtasks.exe")).ShouldBe((0, 0, 0, 0), r.Text);
        world.CliStarts.ShouldBeEmpty();
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse("a refusal writes no restart lock");
    }

    [Test]
    public void Relaunch_starts_the_apphost_task_and_never_the_cli()
    {
        using var world = World(w => w.GracefulClass = "accepted");
        File.WriteAllText(world.LogPath("apphost.log"), "previous launch\n");
        File.WriteAllText(world.LogPath("apphost.log.1"), "older launch\n");

        var r = Run(world, "--timeout-sec", "8");

        r.Exit.ShouldBe(0, r.Text);
        world.Count(TaskStart).ShouldBe(1);
        world.CliStarts.ShouldBeEmpty();
        r.Text.ShouldContain("starting scheduled task 'Antiphon AppHost'");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
        File.ReadAllText(world.LogPath("apphost.log.1")).ShouldBe("previous launch\n");
        File.ReadAllText(world.LogPath("apphost.log.2")).ShouldBe("older launch\n");
        world.IndexOf("graceful").ShouldBeGreaterThanOrEqualTo(0);
        world.IndexOf("stop-tree").ShouldBeGreaterThan(world.IndexOf("graceful"));
        world.IndexOf(TaskStart).ShouldBeGreaterThan(world.IndexOf("stop-tree"));
    }

    [Test]
    public void Missing_task_refuses_before_any_stop()
    {
        using var world = World(w => w.Tasks.Remove(Antiphon.Nightly.AppHost.LogonTaskName));
        var r = Run(world, "--timeout-sec", "8");
        NothingStopped(world, r);
        r.Text.ShouldContain("'Antiphon AppHost'");
        r.Text.ShouldContain("install-autostart --apphost-only");
    }

    [Test]
    public void Disabled_task_refuses_before_any_stop()
    {
        using var world = World(w => w.Tasks[Antiphon.Nightly.AppHost.LogonTaskName] = new AppHostTaskInfo("Disabled", "State=Disabled"));
        var r = Run(world, "--timeout-sec", "8");
        NothingStopped(world, r);
        r.Text.ShouldContain("'Antiphon AppHost'");
        r.Text.ShouldContain("disabled");
        r.Text.ShouldContain("CARD-1744");
    }

    [Test]
    public void Watchdog_restart_with_a_disabled_task_refuses()
    {
        using var world = World(w => w.Tasks[Antiphon.Nightly.AppHost.LogonTaskName] = new AppHostTaskInfo("Disabled", "State=Disabled"));
        var capture = AppHostWatchdog.CaptureRestart(world.Root, world.Host(), world);
        capture.ExitCode.ShouldBe(3, string.Join("\n", capture.Tail));
        (world.Count("graceful"), world.Count("stop-tree"), world.Count("run schtasks.exe")).ShouldBe((0, 0, 0));
        world.CliStarts.ShouldBeEmpty();
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
    }

    [Test]
    public void Unreadable_task_refuses_before_any_stop()
    {
        using var world = World(w => w.Tasks[Antiphon.Nightly.AppHost.LogonTaskName] = new AppHostTaskInfo("Unknown", "Access is denied."));
        var r = Run(world, "--timeout-sec", "8");
        NothingStopped(world, r);
        r.Text.ShouldContain("'Antiphon AppHost'");
        r.Text.ShouldContain("Access is denied.");
    }

    [Test]
    public void Running_task_refuses_before_any_stop()
    {
        using var world = World(w => w.LogonTaskRunning = true);
        var r = Run(world, "--timeout-sec", "8");
        NothingStopped(world, r);
        r.Text.ShouldContain("'Antiphon AppHost'");
        r.Text.ShouldContain("a launch is already in flight");
        r.Text.ShouldContain("Get-ScheduledTaskInfo -TaskName 'Antiphon AppHost'");
        r.Text.ShouldContain("Stop-ScheduledTask -TaskName 'Antiphon AppHost'");
        // Review 3c93bc81 D-3: stop only when all four hold. A slow launch meets a quiet autostart log and no launch lock during
        // its Docker, Postgres and health waits, so the age bound must clear those waits (300 + 120 + 180 s by default) at least
        // twice over: under load the unbounded docker/compose calls between them stretch the total.
        const int stopAfterMinutes = 30;
        var waits = new AppHostAutostartOptions();
        (stopAfterMinutes * 60).ShouldBeGreaterThanOrEqualTo(2 * (waits.DockerTimeoutSec + 120 + waits.HealthTimeoutSec));
        r.Text.ShouldContain("Stop it only when all of these hold");
        r.Text.ShouldContain("its LastRunTime is more than " + stopAfterMinutes + " minutes old");
        r.Text.ShouldContain("logs\\apphost.log and logs\\autostart-apphost.log have both stopped growing");
        r.Text.ShouldContain("no logs\\apphost.launch.lock is held");
        r.Text.ShouldContain("http://localhost:17202/health does not answer");
        r.Text.ShouldNotContain("only when that log has stopped growing");
    }

    [Test]
    public void No_build_without_stop_only_refuses()
    {
        using (var world = World())
        {
            var r = Run(world, "--no-build", "--timeout-sec", "8");
            NothingStopped(world, r);
            r.Text.ShouldContain("--no-build");
        }
        using (var world = World())
        {
            var r = Run(world, "--stop-only", "--no-build");
            r.Exit.ShouldBe(0, r.Text);
            world.Count("stop-tree").ShouldBe(1);
            world.Count("run schtasks.exe").ShouldBe(0);
            r.Text.ShouldContain("STOP-ONLY: AppHost stopped");
        }
    }

    [Test]
    public void Allow_worktree_without_stop_only_refuses()
    {
        using var world = World();
        var r = Run(world, "--allow-worktree", "--timeout-sec", "8");
        NothingStopped(world, r);
        r.Text.ShouldContain("--allow-worktree");
    }

    [Test]
    public void A_task_start_failure_is_exit_1_with_the_lock_removed()
    {
        using var world = World(w => w.TaskStartResult = new AppHostCommandResult(false, 1, "ERROR: The task is disabled.\r\n"));
        var r = Run(world, "--timeout-sec", "8");
        r.Exit.ShouldBe(1, r.Text);
        world.Count(TaskStart).ShouldBe(1);
        world.IndexOf(TaskStart).ShouldBeGreaterThan(world.IndexOf("stop-tree"));
        r.Text.ShouldContain("The AppHost is stopped");
        r.Text.ShouldContain("ERROR: The task is disabled.");
        r.Text.ShouldContain("Start-ScheduledTask -TaskName 'Antiphon AppHost'");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
        world.CliStarts.ShouldBeEmpty();
    }

    [Test]
    public void A_task_that_ends_nonzero_before_health_ends_the_wait_and_removes_the_lock()
    {
        using var world = World(w => { w.OnLaunch = null; w.ChildExit = 7; });
        var started = world.UtcNow;
        var r = Run(world, "--timeout-sec", "60");
        r.Exit.ShouldBe(1, r.Text);
        world.Count(TaskStart).ShouldBe(1);
        (world.UtcNow - started).TotalSeconds.ShouldBeLessThan(60, "the task end ends the wait before the no-progress window");
        r.Text.ShouldContain("AppHost task 'Antiphon AppHost' ended with result 7 before health was confirmed; removing this restart's lock.");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
    }

    [Test]
    public void A_previous_task_result_is_not_this_launchs_failure()
    {
        using var world = World();
        var previousRun = world.UtcNow.AddHours(-1);
        world.LogonTaskLastResult = 1;
        world.LogonTaskLastRunUtc = previousRun;
        world.OnLaunch = w =>
        {
            File.WriteAllText(w.LogPath("apphost-dashboard-url.txt"), "http://127.0.0.1:9/");
            // Task Scheduler has not yet published this run: the first two reads still show the previous run's failure.
            w.TaskRunAnswers.Enqueue(new AppHostTaskRun(false, previousRun, 1));
            w.TaskRunAnswers.Enqueue(new AppHostTaskRun(false, previousRun, 1));
        };
        var r = Run(world, "--timeout-sec", "8");
        r.Exit.ShouldBe(0, r.Text);
        world.Count(TaskStart).ShouldBe(1);
        world.CliStarts.ShouldBeEmpty();
        r.Text.ShouldNotContain("ended with result");
    }

    // Review 1452516d A-1: a read as the task starts can show State Ready, this run's time and result 0x41301
    // (SCHED_S_TASK_RUNNING); that is not an end.
    [Test]
    public void A_still_running_result_is_not_an_end()
    {
        using var world = World();
        world.OnLaunch = w =>
        {
            File.WriteAllText(w.LogPath("apphost-dashboard-url.txt"), "http://127.0.0.1:9/");
            w.TaskRunAnswers.Enqueue(new AppHostTaskRun(false, w.LogonTaskLastRunUtc, 0x41301));
        };
        var r = Run(world, "--timeout-sec", "8");
        r.Exit.ShouldBe(0, r.Text);
        world.Count(TaskStart).ShouldBe(1);
        r.Text.ShouldNotContain("ended with result");
    }

    [Test]
    public void A_task_failure_with_a_live_fresh_apphost_keeps_waiting()
    {
        using var world = World(w => w.ChildExit = 1);
        world.OnLaunch = w =>
        {
            File.WriteAllText(w.LogPath("apphost-dashboard-url.txt"), "http://127.0.0.1:9/");
            File.WriteAllText(w.LogPath("apphost.pid"), "6001");
            File.SetLastWriteTimeUtc(w.LogPath("apphost.pid"), DateTime.UtcNow.AddMinutes(1));
            w.AlwaysAlive.Add(6001);
        };
        var healthPolls = 0;
        world.Http = url => url switch
        {
            "http://localhost:17202/health" => ++healthPolls > 2
                ? new AppHostHttpAnswer(200, "Healthy", null)
                : new AppHostHttpAnswer(null, null, "connection refused"),
            "http://localhost:17202/api/version" => new AppHostHttpAnswer(200, "{\"version\":\"" + AppHostWorld.Head + "\"}", null),
            "http://localhost:17203/" => new AppHostHttpAnswer(200, null, null),
            _ => new AppHostHttpAnswer(null, null, "connection refused"),
        };
        var r = Run(world, "--timeout-sec", "60");
        r.Exit.ShouldBe(0, r.Text);
        healthPolls.ShouldBeGreaterThan(2);
        world.Count(TaskStart).ShouldBe(1);
        world.CliStarts.ShouldBeEmpty();
        r.Text.ShouldNotContain("ended with result");
    }
}

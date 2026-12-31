using System.Net;
using System.Net.Sockets;
using System.Text;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// Unit 31 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md: restart-apphost (AppHostRestart) in process on
/// AppHostWorld. The CARD-0716 rows were the deleted scripts/test-apphost-graceful-stop.ps1 cases (T-1..T-6, T-8 against a
/// loopback server with the real HTTP, T-9, T-10, T-12; scripts/test-cutover-postgres-server2.ps1 W-7 ran T-9, T-10 and T-12),
/// the CARD-1533 hint rows were RestartApphostLockHintTests (a text check of the script), and the outcome rows (CARD-0310,
/// CARD-1527, CARD-1680, CARD-1806) are new. Dropped: T-7 (ASCII and 5.1/pwsh parse of the deleted script, common library and
/// driver; the kept launcher's parse is AntiphonCliLauncherTests') and T-13/T-14 (the driver's dot-source closure copy).
/// </summary>
[Category("Unit")]
public sealed class AppHostRestartTests
{
    // CARD-0427: the relaunch is the logon task's start, not a CLI child.
    private const string TaskStart = "run schtasks.exe /Run /TN " + Antiphon.Nightly.AppHost.LogonTaskName;

    private static (int Exit, string Text) Run(AppHostWorld world, params string[] arguments) =>
        Run(world, null, arguments);

    private static (int Exit, string Text) Run(AppHostWorld world, BuildSlotRunner? build, params string[] arguments)
    {
        var before = world.Out.ToString().Length;
        var exit = AppHostRestart.Run(AppHostRestartOptions.Parse(arguments, world.Root), world.Host(), world, build);
        return (exit, world.Out.ToString()[before..] + world.Error.ToString());
    }

    private static AppHostWorld World(Action<AppHostWorld>? configure = null)
    {
        var world = new AppHostWorld();
        File.WriteAllText(world.LogPath("apphost.pid"), "111");
        configure?.Invoke(world);
        return world;
    }

    // CARD-2907: the AppHost build is measured and finished before the old server is stopped.
    [Test]
    public void The_apphost_build_runs_before_the_old_server_stops_and_records_an_unchanged_tree()
    {
        using var world = World();
        var dll = world.PathOf("Antiphon.AppHost", "bin", "Debug", "net9.0", "Antiphon.AppHost.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        File.WriteAllText(dll, "already");
        BuildSlotOptions? seen = null;
        BuildSlotRunner build = (options, capture) =>
        {
            seen = options;
            world.Record("slot " + options.Label);
            capture.WriteLine("Build succeeded.");
            return 0;
        };
        var r = Run(world, build, "--timeout-sec", "8");
        r.Exit.ShouldBe(0, r.Text);
        seen.ShouldNotBeNull();
        seen!.Label.ShouldBe("apphost-prebuild");
        seen.WorkingDirectory.ShouldBe(world.PathOf("Antiphon.AppHost"));
        seen.Command.ShouldBe(["dotnet", "build", "-p:SourceRevisionId=" + AppHostWorld.Head, "-clp:PerformanceSummary"]);
        world.IndexOf("slot").ShouldBeGreaterThanOrEqualTo(0);
        world.IndexOf("graceful").ShouldBeGreaterThan(world.IndexOf("slot"));
        r.Text.ShouldContain("prebuild: outputs unchanged before the server stops");
        File.ReadAllText(world.LogPath("apphost.prebuild")).Trim().ShouldBe(AppHostWorld.Head);
    }

    [Test]
    public void A_prebuild_that_rewrites_outputs_says_so_and_still_stops_only_after_it()
    {
        using var world = World();
        var dll = world.PathOf("Antiphon.AppHost", "bin", "Debug", "net9.0", "Antiphon.AppHost.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        File.WriteAllText(dll, "old");
        File.SetLastWriteTimeUtc(dll, DateTime.UtcNow.AddMinutes(-2));
        BuildSlotRunner build = (options, capture) =>
        {
            world.Record("slot " + options.Label);
            File.WriteAllText(dll, "new");
            capture.WriteLine("Build succeeded.");
            return 0;
        };
        var r = Run(world, build, "--timeout-sec", "8");
        r.Exit.ShouldBe(0, r.Text);
        world.IndexOf("graceful").ShouldBeGreaterThan(world.IndexOf("slot"));
        r.Text.ShouldContain("prebuild: outputs rewritten before the server stops");
    }

    [Test]
    public void A_failed_prebuild_kills_nothing()
    {
        using var world = World();
        BuildSlotRunner build = (_, capture) =>
        {
            world.Record("slot apphost-prebuild");
            capture.WriteLine("The build failed. Fix the build errors and run again.");
            return 1;
        };
        var r = Run(world, build, "--timeout-sec", "8");
        r.Exit.ShouldBe(1, r.Text);
        r.Text.ShouldContain("dotnet build failed. Nothing was killed.");
        world.IndexOf("graceful").ShouldBe(-1);
        world.Count("stop-tree").ShouldBe(0);
        world.Count(TaskStart).ShouldBe(0);
        File.Exists(world.LogPath("apphost.prebuild")).ShouldBeFalse();
    }

    [Test]
    public void Stop_only_does_not_build()
    {
        using var world = World();
        var called = false;
        BuildSlotRunner build = (_, _) => { called = true; return 0; };
        var r = Run(world, build, "--stop-only");
        r.Exit.ShouldBe(0, r.Text);
        called.ShouldBeFalse();
    }

    [Test]
    public void T1_graceful_stop_runs_before_the_force_kill_and_reports_the_exit()
    {
        // CARD-2209: the loaded desktop took up to 6 s to answer. The PID gets its own wait after the reply.
        using var world = World(w => { w.GracefulClass = "accepted"; w.GracefulResponseSec = 6; w.AliveCalls[4242] = 2; });
        var r = Run(world, "--timeout-sec", "8", "--graceful-stop-timeout-sec", "3");
        r.Exit.ShouldBe(0, r.Text);
        world.IndexOf("graceful").ShouldBeGreaterThanOrEqualTo(0);
        world.IndexOf("stop-tree").ShouldBeGreaterThan(world.IndexOf("graceful"));
        r.Text.ShouldContain("graceful stop accepted; server PID 4242 exited after 2s");
        r.Text.ShouldNotContain("; forcing");
        world.Count("graceful").ShouldBe(1);
        world.Trace.ShouldContain("graceful accepted restart-apphost 12");
        r.Text.ShouldContain("\"phase\":\"network-loopback\",\"operation\":\"shutdown-accept\",\"elapsedMs\":6000,\"outcome\":\"completed\"");
        r.Text.ShouldContain("AppHost restarted - dashboard http://127.0.0.1:9/, backend healthy, server " + AppHostWorld.Head + ".");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse("a healthy exit removes the restart lock");
    }

    [Test]
    public void A_verified_backend_with_an_unavailable_client_is_a_failed_restart()
    {
        using var world = World(w => w.ClientStatus = 502);
        var r = Run(world, "--timeout-sec", "8");

        r.Exit.ShouldBe(1, r.Text);
        r.Text.ShouldContain("the client on 17203 did not return HTTP 200");
        world.Trace.ShouldContain("get http://localhost:17203/");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeTrue();
    }

    [Test]
    public void A_backend_lost_while_waiting_for_the_client_is_reported_as_down()
    {
        using var world = World();
        var healthPolls = 0;
        world.Http = url => url switch
        {
            "http://localhost:17202/health" => ++healthPolls == 1
                ? new AppHostHttpAnswer(200, "Healthy", null)
                : new AppHostHttpAnswer(null, null, "connection refused"),
            "http://localhost:17202/api/version" => new AppHostHttpAnswer(200, "{\"version\":\"" + AppHostWorld.Head + "\"}", null),
            "http://localhost:17203/" => new AppHostHttpAnswer(502, null, null),
            _ => throw new InvalidOperationException(url),
        };

        var r = Run(world, "--timeout-sec", "8");

        r.Exit.ShouldBe(1, r.Text);
        healthPolls.ShouldBeGreaterThan(1);
        world.Count("get http://localhost:17203/").ShouldBe(1);
        r.Text.ShouldContain("backend health was lost");
        r.Text.ShouldNotContain("Backend healthy");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeTrue();
    }

    [Test]
    public void A_source_head_answer_past_the_hard_deadline_keeps_the_restart_unverified()
    {
        using var world = World();
        var reads = 0;
        world.Git.Reply(args => args.Contains("rev-parse") && args.Contains("HEAD"), _ =>
        {
            if (++reads > 1) world.Clock.Advance(TimeSpan.FromSeconds(600));
            return new NightlyGitResult(0, AppHostWorld.Head);
        });

        var r = Run(world, "--timeout-sec", "8");

        reads.ShouldBe(2);
        r.Exit.ShouldBe(5, r.Text);
        r.Text.ShouldContain("source HEAD deadline expired");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeTrue();
    }

    [Test]
    public void T2_a_server_that_never_exits_is_forced_after_the_graceful_timeout()
    {
        using var baseline = World(w => w.GracefulClass = "unreachable");
        using var subject = World(w => { w.GracefulClass = "accepted"; w.AlwaysAlive.Add(4242); });
        var b = Run(baseline, "--timeout-sec", "8", "--graceful-stop-timeout-sec", "3");
        var s = Run(subject, "--timeout-sec", "8", "--graceful-stop-timeout-sec", "3");
        s.Exit.ShouldBe(b.Exit, s.Text);
        s.Text.ShouldContain("graceful stop accepted; server PID 4242 still alive after 3s; forcing");
        subject.Count("stop-tree").ShouldBeGreaterThanOrEqualTo(1);
    }

    [Test]
    public void Shutdown_request_timeout_names_the_accept_budget_and_skips_the_pid_wait()
    {
        using var world = World(w => { w.GracefulClass = "accepted"; w.GracefulResponseSec = 13; w.AlwaysAlive.Add(4242); });
        var r = Run(world, "--stop-only");
        r.Exit.ShouldBe(0, r.Text);
        r.Text.ShouldContain("graceful stop unreachable: timeout; forcing (accept budget 12s)");
        r.Text.ShouldContain("\"phase\":\"network-loopback\",\"operation\":\"shutdown-accept\",\"elapsedMs\":12000,\"outcome\":\"failed-or-canceled\"");
        world.Count("graceful").ShouldBe(1);
        world.Count("sleep").ShouldBe(1, "only the port-free pause");
        world.IndexOf("stop-tree").ShouldBeGreaterThan(world.IndexOf("graceful"));
    }

    private sealed class ShutdownWriter(Action onTiming) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.StartsWith("LIVE_TIMING ", StringComparison.Ordinal) == true
                && value.Contains("\"operation\":\"shutdown-accept\"", StringComparison.Ordinal))
                onTiming();
        }
    }

    [Test]
    public void Throwing_shutdown_timing_writer_cannot_prevent_pid_wait_or_cleanup()
    {
        using var world = World(w => { w.GracefulClass = "accepted"; w.AliveCalls[4242] = 2; });
        using var writer = new ShutdownWriter(() =>
        {
            world.Record("timing");
            throw new IOException("shutdown timing output failed");
        });
        var host = DevStack.WithOutput(world.Host(), writer);
        var exit = AppHostRestart.Run(new() { RepoRoot = world.Root, StopOnly = true }, host, world);

        world.Count("timing").ShouldBe(1);
        world.Trace.ShouldContain("stop-tree 111");
        world.Count("sleep").ShouldBe(3, "two PID polls and the port-free pause");
        exit.ShouldBe(0);
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
    }

    [Test]
    public async Task Stalled_shutdown_timing_writer_cannot_hold_cleanup_or_the_restart_lock()
    {
        using var world = World(w => w.GracefulResponseSec = 13);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        using var writer = new ShutdownWriter(() =>
        {
            entered.SetResult();
            resume.Wait();
            released.SetResult();
        });
        // Console.Out also serializes later writes behind a stalled WriteLine.
        var host = DevStack.WithOutput(world.Host(), TextWriter.Synchronized(writer));
        var run = Task.Run(() => AppHostRestart.Run(new() { RepoRoot = world.Root }, host, world));
        var guard = TimeSpan.FromSeconds(5);
        try
        {
            await entered.Task.WaitAsync(guard);
            world.Trace.ShouldContain("stop-tree 111");
            (await run.WaitAsync(guard)).ShouldBe(0);
            world.Count(TaskStart).ShouldBe(1);
            File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
        }
        finally
        {
            resume.Set();
            await run.WaitAsync(guard);
            if (entered.Task.IsCompleted) await released.Task.WaitAsync(guard);
        }
    }

    [Test]
    public void T3_unreachable_graceful_stop_does_not_wait_and_still_forces()
    {
        using var world = World(w => { w.GracefulClass = "unreachable"; w.GracefulDetail = "connection refused"; });
        var r = Run(world, "--timeout-sec", "8");
        r.Text.ShouldMatch(@"graceful stop unreachable: .*; forcing");
        world.Trace.Count(row => row.StartsWith("sleep 1", StringComparison.Ordinal)).ShouldBe(1, "only the port-free pause; no exit wait");
        world.Count("stop-tree").ShouldBeGreaterThanOrEqualTo(1);
    }

    [Test]
    [Arguments("unsupported", "http 404")]
    [Arguments("refused", "http 403")]
    public void T4_unsupported_and_refused_graceful_stops_still_force(string graceful, string detail)
    {
        using var world = World(w => { w.GracefulClass = graceful; w.GracefulDetail = detail; });
        var r = Run(world, "--timeout-sec", "8");
        r.Text.ShouldContain("graceful stop " + graceful + ": " + detail + "; forcing");
        world.Count("stop-tree").ShouldBeGreaterThanOrEqualTo(1);
    }

    [Test]
    public void T5_skip_graceful_stop_goes_straight_to_the_force_kill()
    {
        using var world = World(w => w.GracefulClass = "accepted");
        var r = Run(world, "--timeout-sec", "8", "--skip-graceful-stop");
        world.Count("graceful").ShouldBe(0, r.Text);
        world.Count("stop-tree").ShouldBeGreaterThanOrEqualTo(1);
    }

    [Test]
    public void T6_a_held_restart_lock_refuses_before_any_stop()
    {
        using var world = World(w => w.GracefulClass = "accepted");
        world.WriteLock("apphost.restart.lock", 12345, world.UtcNow);
        var r = Run(world, "--timeout-sec", "8");
        r.Exit.ShouldBe(3, r.Text);
        world.Count("graceful").ShouldBe(0);
        world.Count("stop-tree").ShouldBe(0);
        world.Count(TaskStart).ShouldBe(0);
    }

    [Test]
    public void T9_stop_only_what_if_neither_posts_nor_launches_nor_locks()
    {
        using var world = World(w => w.GracefulClass = "accepted");
        var r = Run(world, "--stop-only", "--what-if");
        r.Exit.ShouldBe(0, r.Text);
        (world.Count("graceful"), world.Count(TaskStart), world.Count("stop-tree")).ShouldBe((0, 0, 0));
        r.Text.ShouldContain("STOP-ONLY WHATIF");
        r.Text.ShouldContain("  ports: 17200,17202,17203,17205,17206,17207,17209");
        r.Text.ShouldNotContain("starting scheduled task");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
    }

    [Test]
    public void T10_stop_only_posts_frees_the_tree_and_exits_before_the_relaunch()
    {
        using var world = World(w => { w.GracefulClass = "accepted"; w.AliveCalls[4242] = 1; });
        var r = Run(world, "--stop-only", "--timeout-sec", "8");
        r.Exit.ShouldBe(0, r.Text);
        world.IndexOf("graceful").ShouldBeGreaterThanOrEqualTo(0);
        world.IndexOf("stop-tree").ShouldBeGreaterThan(world.IndexOf("graceful"));
        world.Count(TaskStart).ShouldBe(0);
        r.Text.ShouldContain("STOP-ONLY: AppHost stopped");
        r.Text.ShouldNotContain("starting scheduled task");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
    }

    [Test]
    public void T12_what_if_without_stop_only_refuses()
    {
        using var world = World(w => w.GracefulClass = "accepted");
        var r = Run(world, "--what-if");
        r.Exit.ShouldBe(3, r.Text);
        (world.Count("graceful"), world.Count(TaskStart)).ShouldBe((0, 0));
        r.Text.ShouldContain("REFUSED:");
        r.Text.ShouldContain("Nothing was killed");
    }

    // The budget the answered T-8 cases give the real client: a 202/403/404/500 stub answers at once, so the budget only bounds
    // how long a loaded host may take to schedule the stub and the client (rc a4f7e6f8 saw a 2 s budget expire on the 202 case).
    // A green run never waits for it; 30 s is far past any stall seen on a loaded qualification host.
    private const int AnsweredBudgetSec = 30;

    [Test]
    [Arguments(307)]
    [Arguments(308)]
    public async Task Shutdown_redirect_is_one_post_and_forces_cleanup(int status)
    {
        using var world = World();
        var token = world.PathOf("operator-token");
        File.WriteAllText(token, "C2209-LOOPBACK");
        using var target = new LoopbackServer(202, "{\"pid\":4242}", TimeSpan.Zero);
        using var server = new LoopbackServer(status, "", TimeSpan.Zero, target.BaseUrl + "/api/operator/shutdown");
        world.OnGracefulStop = (reason, timeout) =>
            AppHostGracefulStop.Run(world.Files, token, server.BaseUrl, reason, timeout, AppHostHttp.Post);

        var result = await Task.Run(() => Run(world, "--stop-only"));

        (server.Method, server.Path).ShouldBe(("POST", "/api/operator/shutdown"));
        target.Seen.IsSet.ShouldBeFalse("the redirect target must receive no second request");
        result.Text.ShouldContain($"graceful stop error: http {status}; forcing (accept budget 12s)");
        world.Count("graceful").ShouldBe(1);
        world.Trace.ShouldContain("stop-tree 111");
        world.Count("sleep").ShouldBe(1, "only the port-free pause");
        result.Exit.ShouldBe(0);
    }

    // CARD-0716 T-8: the real graceful stop (AppHostGracefulStop.Run on AppHostHttp.Post) against a loopback server: the class,
    // pid and detail of each answer, the token header and path, and the token never in any result.
    [Test]
    [ParallelLimiter<TestHelpers.ProcessSpawnLimit>]
    public async Task T8_the_real_graceful_stop_classifies_each_answer_and_never_shows_the_token()
    {
        const string sentinel = "C716-SENTINEL-TOKEN-9f3a";
        using var world = new AppHostWorld();
        var token = world.PathOf("operator-token");
        File.WriteAllText(token, sentinel);
        var outputs = new List<string>();
        foreach (var (status, body, hold, timeout, klass, pid, detail) in new (int, string, int, int, string, int?, string?)[]
                 {
                     (202, "{\"pid\":4242}", 0, AnsweredBudgetSec, "accepted", 4242, null),
                     (403, "", 0, AnsweredBudgetSec, "refused", null, "http 403"),
                     (404, "", 0, AnsweredBudgetSec, "unsupported", null, "http 404"),
                     (500, "", 0, AnsweredBudgetSec, "error", null, "http 500"),
                     (200, "", -1, 1, "unreachable", null, "timeout"),
                 })
        {
            // hold -1: the stub never answers until it is disposed, so the 1 s budget is the only clock in the timeout case.
            using var server = new LoopbackServer(status, body, hold < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(hold));
            var result = await Task.Run(() => AppHostGracefulStop.Run(world.Files, token, server.BaseUrl, "restart-apphost", timeout, AppHostHttp.Post));
            outputs.Add(result.ToString());
            (result.Class, result.Pid, result.Detail).ShouldBe((klass, pid, detail), status + " hold " + hold);
            if (hold == 0)
            {
                server.Seen.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
                (server.Path, server.Token).ShouldBe(("/api/operator/shutdown", sentinel));
                server.Body.ShouldBe("{\"reason\":\"restart-apphost\"}");
            }
        }
        var closed = LoopbackServer.FreePort();
        var refused = AppHostGracefulStop.Run(world.Files, token, "http://127.0.0.1:" + closed, "restart-apphost", 2, AppHostHttp.Post);
        refused.Class.ShouldBe("unreachable");
        var missing = AppHostGracefulStop.Run(world.Files, world.PathOf("missing-token"), "http://127.0.0.1:" + closed, "restart-apphost", 2, AppHostHttp.Post);
        (missing.Class, missing.Detail).ShouldBe(("refused", "token file missing"));
        outputs.Add(refused.ToString());
        outputs.Add(missing.ToString());
        string.Join("\n", outputs).ShouldNotContain(sentinel);
    }

    // rc a4f7e6f8 (antiphon-scripts-all): T-8's 202 case read (unreachable, , timeout) when the loaded host took longer than the
    // answered budget to schedule the stub's reply. A reply that comes 3 s late (a scheduling stall, not a hung server) is still
    // classified by its status.
    [Test]
    [ParallelLimiter<TestHelpers.ProcessSpawnLimit>]
    public async Task T8_a_reply_stalled_by_a_loaded_host_is_still_classified_within_the_answered_budget()
    {
        using var world = new AppHostWorld();
        var token = world.PathOf("operator-token");
        File.WriteAllText(token, "C716-STALL-TOKEN");
        using var server = new LoopbackServer(202, "{\"pid\":4242}", TimeSpan.FromSeconds(3));
        var result = await Task.Run(() => AppHostGracefulStop.Run(world.Files, token, server.BaseUrl, "restart-apphost", AnsweredBudgetSec, AppHostHttp.Post));
        (result.Class, result.Pid, result.Detail).ShouldBe(("accepted", (int?)4242, (string?)null), "a 3 s stalled 202 inside the answered budget");
    }

    // ---- CARD-1533: the refusal and the timeout never tell an operator to delete a fresh lock ----

    [Test]
    public void Refusal_hint_refuses_holder_death_as_delete_permission()
    {
        using var world = World();
        world.AlwaysAlive.Add(5150);
        world.WriteLock("apphost.restart.lock", 5150, world.UtcNow.AddMinutes(-2));
        var r = Run(world);
        r.Exit.ShouldBe(3, r.Text);
        r.Text.ShouldNotContain("genuinely gone");
        var lines = r.Text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        lines.ShouldContain("  Nothing was killed. A dead holder is not a reason to delete " + world.LogPath("apphost.restart.lock") + ".");
        lines.ShouldContain("  Inspect both locks, launcher output, owned processes, listeners and health.");
        lines.ShouldContain("  Early recovery needs the same lock identity on two watchdog fires within five minutes,");
        lines.ShouldContain("  holder state Dead, launcher activity Absent, connection-refused health, and no launch lock.");
        lines[^1].ShouldBe("  Otherwise wait for LockMaxAgeMinutes. Unknown, live, slow, or replacement evidence does not qualify.");
        world.Count("graceful").ShouldBe(0);
    }

    [Test]
    public void Timeout_hint_refuses_delete_to_force_a_retry()
    {
        using var world = World(w => w.OnLaunch = null);
        var r = Run(world, "--timeout-sec", "6");
        r.Exit.ShouldBe(1, r.Text);
        r.Text.ShouldNotContain("; delete it to force a retry.");
        (r.Text.Length - r.Text.Replace("force a retry", "").Length).ShouldBe("force a retry".Length, "one mention");
        var lines = r.Text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        lines.ShouldContain("  Leaving " + world.LogPath("apphost.restart.lock") + " for LockMaxAgeMinutes. Do not delete it to force a retry.");
        lines[^1].ShouldBe("  Prefer inspection, guarded dead-launch admission, or ordinary expiry.");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeTrue("a timed-out launch may still be coming up (CARD-0310)");
    }

    // ---- outcomes ----

    [Test]
    public void A_different_loaded_sha_is_exit_5_with_the_lock_kept_and_the_child_left_running()
    {
        using var world = World(w => w.VersionSha = new string('b', 40));
        var r = Run(world, "--timeout-sec", "9");
        r.Exit.ShouldBe(5, r.Text);
        r.Text.ShouldContain("REFUSED: server build unverified (exit 5).");
        r.Text.ShouldContain("  expected SHA: " + AppHostWorld.Head);
        r.Text.ShouldContain("  observed SHA: " + new string('b', 40));
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeTrue();
        world.Count("task-end").ShouldBe(0);
    }

    [Test]
    public void A_checkout_that_moved_during_the_wait_is_exit_5_naming_both_heads()
    {
        var moved = new string('c', 40);
        using var world = World(w => w.OnLaunch = x =>
        {
            File.WriteAllText(x.LogPath("apphost-dashboard-url.txt"), "http://127.0.0.1:9/");
            x.CurrentHead = moved;
        });
        var r = Run(world, "--timeout-sec", "9");
        r.Exit.ShouldBe(5, r.Text);
        r.Text.ShouldContain("  reason: checkout moved");
        r.Text.ShouldContain("  checkout moved: expected " + AppHostWorld.Head + ", HEAD now " + moved);
    }

    [Test]
    public void A_failed_build_is_exit_1_stopping_the_launch_and_removing_the_lock()
    {
        using var world = World(w => w.OnLaunch = x => File.WriteAllText(x.LogPath("apphost.log"), "Restore complete\nThe build failed. Fix the build errors and run again.\n"));
        var r = Run(world, "--timeout-sec", "9");
        r.Exit.ShouldBe(1, r.Text);
        r.Text.ShouldContain("AppHost build FAILED - check: Get-Content '" + world.LogPath("apphost.log") + "' -Tail 40");
        world.Count("task-end").ShouldBe(1);
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
        r.Text.ShouldContain("LIVE_TIMING {\"version\":1,");
        r.Text.ShouldContain("\"phase\":\"network-loopback\",\"operation\":\"health-wait\"");
    }

    [Test]
    public void A_dcp_dependency_timeout_is_exit_4_with_the_docker_verdict_and_the_lock_kept()
    {
        using var world = World(w => w.OnLaunch = x => File.WriteAllText(x.LogPath("apphost.log"),
            "fail: Aspire.Hosting.Dcp.DcpDependencyCheck: dependency check returned an error: podman: executable file not found\n"));
        world.Commands = (file, args) => new AppHostCommandResult(false, 0, "antiphon-postgres (Up 3 hours)\n");
        var r = Run(world, "--timeout-sec", "9");
        r.Exit.ShouldBe(4, r.Text);
        r.Text.ShouldContain("AppHost launch FAILED: Aspire's DCP dependency check TIMED OUT.");
        r.Text.ShouldContain("  docker: docker answered in 0.0s: 1 container(s) running");
        r.Text.ShouldContain("  IGNORE the podman text in that message.");
        r.Text.ShouldContain("    " + world.LogPath("apphost.restart.lock"));
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeTrue();
        world.Trace.ShouldContain("run docker ps --format {{.Names}} ({{.Status}})");
    }

    [Test]
    public void A_task_that_ends_nonzero_ends_the_wait_and_removes_the_lock()
    {
        using var world = World(w => { w.OnLaunch = null; w.ChildExit = 7; });
        var r = Run(world, "--timeout-sec", "60");
        r.Exit.ShouldBe(1, r.Text);
        r.Text.ShouldContain("AppHost task 'Antiphon AppHost' ended with result 7 before health was confirmed; removing this restart's lock.");
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
    }

    [Test]
    public void An_apphost_that_died_with_nothing_on_17202_ends_the_wait_at_once()
    {
        // The fresh pid file is told from the stale one by its write time, which Linux keeps to a 4 ms kernel tick: a launch write
        // in the setup write's tick read as stale (rc/2026-12-23 run 20261224-144043-e431). A real launch writes it long after.
        using var world = World(w => w.OnLaunch = x =>
        {
            File.WriteAllText(x.LogPath("apphost.pid"), "5555");
            File.SetLastWriteTimeUtc(x.LogPath("apphost.pid"), DateTime.UtcNow.AddMinutes(1));
        });
        var r = Run(world, "--timeout-sec", "60");
        r.Exit.ShouldBe(1, r.Text);
        r.Text.ShouldContain("AppHost process 5555 exited before health was confirmed and nothing listens on 17202; removing this restart's lock.", customMessage: r.Text);
        world.Count("task-end").ShouldBe(1);
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
    }

    [Test]
    public void The_dashboard_port_answer_is_progress_when_no_url_file_appears()
    {
        using var world = World(w => w.OnLaunch = null);
        world.Http = url => url.Contains(":17205/", StringComparison.Ordinal) ? new AppHostHttpAnswer(302, null, "redirect")
            : url.EndsWith("/health", StringComparison.Ordinal) ? new AppHostHttpAnswer(200, "Healthy", null)
            : new AppHostHttpAnswer(200, "{\"version\":\"" + AppHostWorld.Head + "\"}", null);
        var r = Run(world, "--timeout-sec", "9");
        r.Exit.ShouldBe(0, r.Text);
        r.Text.ShouldContain("AppHost restarted - dashboard http://localhost:17205, backend healthy");
    }

    [Test]
    public void A_present_phone_home_configuration_refuses_a_launch_but_not_a_stop_only()
    {
        using var world = World();
        File.WriteAllText(world.PhoneHomeConfigPath, "{}");
        var r = Run(world);
        r.Exit.ShouldBe(3, r.Text);
        r.Text.ShouldContain("REFUSED: phone-home-config-present");
        r.Text.ShouldContain("delete " + world.PhoneHomeConfigPath + ", run scripts\\antiphon.cmd restart-session-runner --hard, then retry.");
        world.Count("graceful").ShouldBe(0);
        File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse();
        var stop = Run(world, "--stop-only");
        stop.Exit.ShouldBe(0, stop.Text);
    }

    [Test]
    public void Sha_admission_refuses_before_any_stop()
    {
        using (var world = World())
        {
            var r = Run(world, "--expected-server-sha", "abc123");
            (r.Exit, world.Count("graceful")).ShouldBe((3, 0), r.Text);
            r.Text.ShouldContain("REFUSED: --expected-server-sha is not a full 40- or 64-character SHA: abc123");
        }
        using (var world = World())
        {
            var r = Run(world, "--expected-server-sha", new string('d', 40));
            (r.Exit, world.Count("graceful")).ShouldBe((3, 0), r.Text);
            r.Text.ShouldContain("does not match source-root HEAD " + AppHostWorld.Head);
        }
        using (var world = World(w => w.HeadExit = 128))
        {
            var r = Run(world, "--expected-server-sha", new string('d', 40));
            r.Exit.ShouldBe(3, r.Text);
            r.Text.ShouldContain("REFUSED: could not read a full HEAD SHA from source root " + world.Root);
            r.Text.ShouldContain("  supplied --expected-server-sha: " + new string('d', 40));
            File.Exists(world.LogPath("apphost.restart.lock")).ShouldBeFalse("a refusal releases the lock it took");
        }
        using (var world = World())
        {
            var r = Run(world, "--expected-server-sha", AppHostWorld.Head.ToUpperInvariant(), "--timeout-sec", "8");
            r.Exit.ShouldBe(0, r.Text);
        }
    }

    [Test]
    public void The_session_runner_and_its_port_are_preserved_and_other_owners_freed()
    {
        using var world = World();
        world.Owners[17204] = [7204];
        world.Owners[17203] = [7203, 7204];
        world.Named.Add(new AppHostProcessRow(8001, "dcpctrl", null, null));
        world.Named.Add(new AppHostProcessRow(7204, "Aspire.Dashboard", null, null));
        world.TrackedEdits = true;
        var r = Run(world, "--timeout-sec", "8");
        r.Exit.ShouldBe(0, r.Text);
        r.Text.ShouldContain("  preserving session-runner (PID 7204 on 17204)");
        r.Text.ShouldContain("  freed port 17203 (PID 7203)");
        r.Text.ShouldContain("  killed stale dcpctrl (PID 8001)");
        r.Text.ShouldContain("NOTE: source checkout has tracked edits");
        world.Trace.ShouldNotContain("stop-id 7204");
        world.Trace.ShouldContain("check-daemon-build");
        // CARD-0427: the relaunch is the "Antiphon AppHost" scheduled task, never a CLI child of this process.
        world.Count(TaskStart).ShouldBe(1);
        world.CliStarts.ShouldBeEmpty();
    }

    // ---- CARD-1527: the restart lock reclaims a generation the watchdog proved dead on two fires, revalidated here ----

    [Test]
    [Arguments(2, 0)]
    [Arguments(1, 3)]
    public void A_proven_dead_restart_generation_is_reclaimed_in_place(int count, int exit)
    {
        using var world = World(w => w.HealthStatus = 0);
        var stamp = world.UtcNow.AddMinutes(-2);
        var path = world.WriteLock("apphost.restart.lock", 777, stamp);
        var identity = "777 " + stamp.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        File.WriteAllText(world.LogPath("apphost-watchdog.state"), "{\"deadLaunch\":{\"Identity\":\"" + identity + "\",\"Count\":" + count
            + ",\"FireId\":\"f\",\"ObservedUtc\":\"" + world.UtcNow.AddMinutes(-1).ToString("o", System.Globalization.CultureInfo.InvariantCulture) + "\"}}");
        world.HealthStatus = 0;
        var held = AppHostLocks.TakeRestart(world, world.Host(), path, world.Root, 15);
        try
        {
            held.Acquired.ShouldBe(exit == 0, held.Reason);
            if (held.Acquired) held.Identity.ShouldStartWith("424242 ");
            else held.Reason!.ShouldContain("holder PID 777 exited; child may still be launching");
        }
        finally
        {
            held.Release(keepFile: false);
        }
    }

    [Test]
    public void A_live_launch_vetoes_the_reclaim()
    {
        using var world = World(w => w.HealthStatus = 0);
        var stamp = world.UtcNow.AddMinutes(-2);
        var path = world.WriteLock("apphost.restart.lock", 777, stamp);
        File.WriteAllText(world.LogPath("apphost-watchdog.state"), "{\"deadLaunch\":{\"Identity\":\"777 " + stamp.ToString("o", System.Globalization.CultureInfo.InvariantCulture)
            + "\",\"Count\":2,\"FireId\":\"f\",\"ObservedUtc\":\"" + world.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) + "\"}}");
        // A dev-aspire launch from this checkout's run copy (dotnet exec bin-launcher/run-<hash>/Antiphon.Scripts.dll dev-aspire).
        world.CensusRows.Add(new AppHostProcessRow(31337, "dotnet.exe", "dotnet exec " + Path.Combine(world.Root, "bin-launcher", "run-0123", "Antiphon.Scripts.dll") + " dev-aspire", null));
        var held = AppHostLocks.TakeRestart(world, world.Host(), path, world.Root, 15);
        held.Acquired.ShouldBeFalse();
        held.Release(false);
    }

    /// <summary>A one-request loopback HTTP server (no http.sys): records the path, the token header and the body, then answers.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _serve;
        private readonly CancellationTokenSource _release = new();

        public LoopbackServer(int status, string body, TimeSpan hold, string? location = null)
        {
            _listener.Start();
            BaseUrl = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serve = Task.Run(async () =>
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    using var stream = client.GetStream();
                    var buffer = new byte[65536];
                    var text = new StringBuilder();
                    while (!text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer);
                        if (read == 0) return;
                        text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }
                    var request = text.ToString();
                    var head = request[..request.IndexOf("\r\n\r\n", StringComparison.Ordinal)];
                    var lines = head.Split("\r\n");
                    var requestLine = lines[0].Split(' ');
                    Method = requestLine[0];
                    Path = requestLine[1];
                    Token = lines.Select(line => line.Split(':', 2)).Where(pair => pair.Length == 2 && pair[0].Trim().Equals("X-Antiphon-Operator-Token", StringComparison.OrdinalIgnoreCase))
                        .Select(pair => pair[1].Trim()).FirstOrDefault();
                    var length = lines.Select(line => line.Split(':', 2)).Where(pair => pair.Length == 2 && pair[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        .Select(pair => int.Parse(pair[1].Trim(), System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
                    var received = request[(head.Length + 4)..];
                    while (Encoding.ASCII.GetByteCount(received) < length)
                    {
                        var read = await stream.ReadAsync(buffer);
                        if (read == 0) break;
                        received += Encoding.ASCII.GetString(buffer, 0, read);
                    }
                    Body = received;
                    Seen.Set();
                    if (hold != TimeSpan.Zero) await Task.Delay(hold, _release.Token);
                    var payload = Encoding.ASCII.GetBytes(body);
                    var redirect = location == null ? "" : "Location: " + location + "\r\n";
                    var answer = "HTTP/1.1 " + status + " X\r\n" + redirect + "Content-Type: application/json\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
                    await stream.WriteAsync(payload);
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }
                catch (OperationCanceledException) { }
            });
        }

        public string BaseUrl { get; }

        public ManualResetEventSlim Seen { get; } = new();

        public string? Method { get; private set; }

        public string? Path { get; private set; }

        public string? Token { get; private set; }

        public string? Body { get; private set; }

        public static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public void Dispose()
        {
            _release.Cancel();
            _listener.Stop();
            try { _serve.Wait(TimeSpan.FromSeconds(10)); }
            catch (AggregateException) { }
            _release.Dispose();
        }
    }
}

using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// GitHub #188: apphost-restart-lock (AppHostRestartLock) and recover-always-on (AlwaysOnRecovery) in process on AppHostWorld
/// and a recording HTTP transport. A restart lock is stale only with a dead holder, no launch lock, the server port refusing
/// connections and no launch present; only an explicit switch deletes it, and a held lock refuses before any request.
/// Nothing reaches a real port, process, lock or server.
/// </summary>
[Category("Unit")]
public sealed class AlwaysOnRecoveryCommandTests
{
    private const string Lock = "apphost.restart.lock";

    private static (int Exit, string Text) RunLock(AppHostWorld world, params string[] arguments)
    {
        var before = world.Out.ToString().Length;
        var exit = AppHostRestartLock.Run(AppHostRestartLockOptions.Parse(arguments, world.Root), world.Host(), world);
        return (exit, world.Out.ToString()[before..] + world.Error.ToString());
    }

    [Test]
    public void A_dead_holder_with_no_launch_lock_and_a_refused_port_is_stale_and_only_clear_deletes_it()
    {
        using var world = new AppHostWorld { HealthStatus = 0 };
        var path = world.WriteLock(Lock, 5150, world.UtcNow.AddMinutes(-3));

        var report = RunLock(world);
        report.Exit.ShouldBe(0, report.Text);
        report.Text.ShouldContain("holder PID 5150: Dead");
        report.Text.ShouldContain("launch lock: none");
        report.Text.ShouldContain("server port 17202: connection refused");
        report.Text.ShouldContain("launcher activity: Absent");
        report.Text.ShouldContain("stale: the holder is gone");
        report.Text.ShouldContain("apphost-restart-lock --clear");
        File.Exists(path).ShouldBeTrue("reporting deletes nothing");

        var clear = RunLock(world, "--clear");
        clear.Exit.ShouldBe(0, clear.Text);
        clear.Text.ShouldContain("Cleared " + path);
        File.Exists(path).ShouldBeFalse();
        world.Count("stop-id").ShouldBe(0);
        world.Count("stop-tree").ShouldBe(0);
    }

    [Test]
    public void A_live_holder_an_answering_server_or_a_launch_lock_is_held_and_clear_refuses()
    {
        using (var alive = new AppHostWorld { HealthStatus = 0 })
        {
            alive.AlwaysAlive.Add(5150);
            var path = alive.WriteLock(Lock, 5150, alive.UtcNow.AddMinutes(-3));
            var r = RunLock(alive, "--clear");
            r.Exit.ShouldBe(3, r.Text);
            r.Text.ShouldContain("held: the holder may be alive (Alive)");
            r.Text.ShouldContain("REFUSED: the restart lock is not stale (held). Nothing was deleted.");
            File.Exists(path).ShouldBeTrue();
        }

        using (var answering = new AppHostWorld { HealthStatus = 200 })
        {
            var path = answering.WriteLock(Lock, 5150, answering.UtcNow.AddMinutes(-3));
            var r = RunLock(answering, "--clear");
            r.Exit.ShouldBe(3, r.Text);
            r.Text.ShouldContain("the server port does not refuse connections");
            File.Exists(path).ShouldBeTrue();
        }

        using (var launching = new AppHostWorld { HealthStatus = 0 })
        {
            launching.AlwaysAlive.Add(6160);
            launching.WriteLock("apphost.launch.lock", 6160, launching.UtcNow.AddMinutes(-1));
            var path = launching.WriteLock(Lock, 5150, launching.UtcNow.AddMinutes(-3));
            var r = RunLock(launching, "--clear");
            r.Exit.ShouldBe(3, r.Text);
            r.Text.ShouldContain("a launch lock is held");
            File.Exists(path).ShouldBeTrue();
        }
    }

    [Test]
    public void An_expired_lock_is_reported_as_ignored_and_may_be_cleared()
    {
        using var world = new AppHostWorld();
        var path = world.WriteLock(Lock, 5150, world.UtcNow.AddMinutes(-20));
        var r = RunLock(world, "--clear");
        r.Exit.ShouldBe(0, r.Text);
        r.Text.ShouldContain("restart-apphost already ignores it");
        File.Exists(path).ShouldBeFalse();
    }

    [Test]
    public void Recovery_refuses_while_a_restart_is_in_flight_and_sends_nothing()
    {
        using var world = new AppHostWorld { HealthStatus = 0 };
        world.AlwaysAlive.Add(5150);
        world.WriteLock(Lock, 5150, world.UtcNow.AddMinutes(-3));
        var http = new RecordingHttp();

        var exit = Recover(world, http, out var text);

        exit.ShouldBe(3, text);
        text.ShouldContain("REFUSED: a restart or launch may be in flight. No seat was touched");
        http.Calls.ShouldBeEmpty();
    }

    [Test]
    public void Recovery_clears_a_stale_lock_only_when_asked_and_stops_when_the_server_is_not_healthy()
    {
        using var world = new AppHostWorld { HealthStatus = 0 };
        var path = world.WriteLock(Lock, 5150, world.UtcNow.AddMinutes(-3));
        var http = new RecordingHttp { Health = 503 };

        Recover(world, http, out var report).ShouldBe(1, report);
        report.ShouldContain("re-run with --clear-stale-restart-lock");
        File.Exists(path).ShouldBeTrue();

        Recover(world, http, out var cleared, "--clear-stale-restart-lock").ShouldBe(1, cleared);
        cleared.ShouldContain("Cleared the stale restart lock.");
        cleared.ShouldContain("Server not healthy at http://api.test (HTTP 503");
        File.Exists(path).ShouldBeFalse();
        http.Calls.ShouldAllBe(call => call.Method == "GET", "no seat is touched while the server is down");
    }

    [Test]
    public void Recovery_posts_with_the_operator_token_and_prints_each_seat()
    {
        using var world = new AppHostWorld();
        var http = new RecordingHttp
        {
            Answer = """{"at":"2026-12-07T09:00:00Z","dryRun":false,"seats":[{"agentId":"a1","agentName":"Seat A","priorSessionId":"s1","outcome":"resumed","detail":"Resume of session s1 queued."},{"agentId":"a2","agentName":"Seat B","priorSessionId":"s2","outcome":"held-native-session-missing","detail":"Held."}]}""",
        };

        var exit = Recover(world, http, out var text, "--keep-herdr-holds");

        exit.ShouldBe(0, text);
        text.ShouldContain("restart lock: none");
        text.ShouldContain("AlwaysOn Herdr seats: 2");
        text.ShouldContain("  resumed  Seat A (a1): Resume of session s1 queued.");
        text.ShouldContain("  held-native-session-missing  Seat B (a2): Held.");
        text.ShouldNotContain("TOKEN-188");
        var post = http.Calls.Single(call => call.Method == "POST");
        post.Uri.ShouldBe("http://api.test" + AlwaysOnRecovery.Path);
        post.Headers[OperatorApi.OperatorTokenHeader].ShouldBe("TOKEN-188");
        var body = JsonNode.Parse(post.Body!)!.AsObject();
        body["dryRun"]!.GetValue<bool>().ShouldBeFalse();
        body["resetHerdrFailureHold"]!.GetValue<bool>().ShouldBeFalse("--keep-herdr-holds");
    }

    private static int Recover(AppHostWorld world, RecordingHttp http, out string text, params string[] arguments)
    {
        var token = world.PathOf("operator-token");
        File.WriteAllText(token, "TOKEN-188");
        var before = world.Out.ToString().Length;
        var beforeError = world.Error.ToString().Length;
        var exit = AlwaysOnRecovery.Run(AlwaysOnRecoveryOptions.Parse(arguments, world.Root, "http://api.test/", token), world.Host(), world,
            world.Files, http.Send);
        text = world.Out.ToString()[before..] + world.Error.ToString()[beforeError..];
        return exit;
    }

    private sealed class RecordingHttp
    {
        public int Health { get; init; } = 200;
        public string Answer { get; init; } = """{"seats":[]}""";
        public List<(string Method, string Uri, Dictionary<string, string> Headers, string? Body)> Calls { get; } = [];

        public NightlyReportHttpResponse Send(string method, string uri, IReadOnlyDictionary<string, string> headers, string body)
        {
            Calls.Add((method, uri, headers.ToDictionary(pair => pair.Key, pair => pair.Value), body));
            if (method == "GET") return new NightlyReportHttpResponse(Health, Health == 200 ? "Healthy" : "down");
            return new NightlyReportHttpResponse(200, Answer);
        }
    }
}

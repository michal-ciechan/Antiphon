using System.Text.Json;
using System.Threading.Channels;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
public sealed class C2456HerdrProfileTests
{
    private const string Missing = "unknown_method";
    private const string Subscribe = "events.subscribe";
    private static readonly TimeSpan Join = TimeSpan.FromSeconds(5);
    private static int Count(FakeHerdrServer fake, string name) =>
        fake.Requests.Count(x => x.GetProperty("method").GetString() == name);

    private static async Task<Exception?> Outcome(Task call)
    {
        try { await call; return null; }
        catch (Exception ex) { return ex; }
    }

    [Test, Timeout(10_000)]
    public async Task Learns_only_matched_methods(CancellationToken ct)
    {
        await using var f = new HerdrPaneDisposalFixture();
        await f.StartAsync();
        var fake = f.Fake;
        fake.Profile = FakeHerdrProfile.V095;
        var client = f.Client;
        (await client.ConnectAndValidateAsync(ct)).InstanceId.ShouldNotBeNull();
        await CheckAsync("pane.send_text", () => client.PaneSendTextAsync(f.PaneId, "once", ct));
        await CheckAsync("pane.process_info", () => client.PaneProcessInfoAsync(f.PaneId, ct));

        async Task CheckAsync(string method, Func<Task> call)
        {
            fake.FailMethod(method, Missing);
            var first = await Should.ThrowAsync<HerdrApiException>(call);
            first.Code.ShouldBe(Missing);
            first.Message.ShouldContain(method + " failed");
            var second = await Outcome(call());
            Count(fake, method).ShouldBe(1, method);
            var cached = second.ShouldBeOfType<HerdrApiException>();
            cached.Code.ShouldBe(Missing);
            cached.Message.ShouldBe("Herdr API error 'unknown_method': The validated server does not support this method.");
        }

        foreach (var (method, code, retry) in new (string, string, Func<Task>)[]
        {
            ("pane.get", "Unknown_Method", () => client.PaneGetAsync(f.PaneId, ct)),
            ("workspace.list", "pane_not_found", () => client.WorkspaceListAsync(ct)),
            ("agent.list", "server_unavailable", () => client.AgentListAsync(ct)),
        })
        {
            fake.FailMethod(method, code);
            (await Should.ThrowAsync<HerdrApiException>(retry)).Code.ShouldBe(code);
            var result = await Outcome(retry());
            Count(fake, method).ShouldBe(2);
            result.ShouldBeNull();
        }

        fake.ErrorIdOverride = "unrelated";
        fake.FailMethod("pane.list", Missing);
        await Should.ThrowAsync<HerdrProtocolException>(() => client.PaneListAsync(null, ct));
        fake.ErrorIdOverride = null;
        await client.PaneListAsync(null, ct);
        Count(fake, "pane.list").ShouldBe(2);

        for (var i = 0; i < 2; i++)
        {
            fake.FailMethod("raw.unmapped", Missing);
            await Should.ThrowAsync<HerdrApiException>(() => client.SendRequestAsync("raw.unmapped", null, ct));
        }
        Count(fake, "raw.unmapped").ShouldBe(2);
        fake.FailMethod("ping", Missing);
        await Should.ThrowAsync<HerdrApiException>(() => client.ConnectAndValidateAsync(ct));
        var ping = await Outcome(client.ConnectAndValidateAsync(ct));
        Count(fake, "ping").ShouldBe(3);
        ping.ShouldBeNull();
    }

    [Test, Timeout(10_000)]
    public async Task Scopes_negatives_to_the_peer(CancellationToken ct)
    {
        await using var f = new HerdrPaneDisposalFixture();
        await f.StartAsync();
        var a = f.Fake;
        a.Profile = FakeHerdrProfile.V095;
        var client = f.Client;
        const string method = "workspace.list";
        async Task LearnAsync()
        {
            a.FailMethod(method, Missing);
            var failure = await Should.ThrowAsync<HerdrApiException>(() => client.WorkspaceListAsync(ct));
            failure.Message.ShouldContain("workspace.list failed");
        }
        async Task CheckFrameAsync(FakeHerdrServer server, bool sent)
        {
            var before = Count(server, method);
            var failure = await Outcome(client.WorkspaceListAsync(ct));
            Count(server, method).ShouldBe(before + (sent ? 1 : 0));
            if (sent) failure.ShouldBeNull();
            else failure.ShouldBeOfType<HerdrApiException>().Code.ShouldBe(Missing);
        }
        var initial = await client.ConnectAndValidateAsync(ct);
        initial.InstanceId.ShouldNotBeNull();
        await LearnAsync();
        await client.ConnectAndValidateAsync(ct);
        await CheckFrameAsync(a, false);

        foreach (var change in new Action[]
        {
            () => a.Profile = a.Profile with { Version = "0.9.4" },
            () => a.PingProtocol = 21,
            () => a.TransformResult = (name, json) => name == "ping"
                ? json.Replace("\"health_check\":true", "\"health_check\":false") : json,
        })
        {
            change();
            await client.ConnectAndValidateAsync(ct);
            await CheckFrameAsync(a, true);
            await LearnAsync();
        }

        await using var b = new FakeHerdrServer { Profile = a.Profile, PingProtocol = 21, TransformResult = a.TransformResult };
        b.Start();
        await b.WaitUntilListeningAsync();
        client.Settings.SocketPath = b.EndpointPath;
        await CheckFrameAsync(b, true);
        await client.ConnectAndValidateAsync(ct);
        await CheckFrameAsync(b, true);
        client.Settings.SocketPath = a.EndpointPath;
        await client.ConnectAndValidateAsync(ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.BeforeRequest = name => { if (name == method) entered.TrySetResult(); };
        var gate = a.GateMethod(method);
        var late = LearnAsync();
        try
        {
            await entered.Task.WaitAsync(Join);
            client.Settings.SocketPath = b.EndpointPath;
            await client.ConnectAndValidateAsync(ct);
        }
        finally { gate.Release(); await late; }
        await CheckFrameAsync(b, true);

        client.Settings.SocketPath = a.EndpointPath;
        var original = HerdrPeerIdentity.ForceUnavailable.Value;
        try
        {
            HerdrPeerIdentity.ForceUnavailable.Value = true;
            (await client.ConnectAndValidateAsync(ct)).InstanceId.ShouldBeNull();
            await LearnAsync();
            await CheckFrameAsync(a, true);
            await InspectAsync(20, false);
        }
        finally { HerdrPeerIdentity.ForceUnavailable.Value = original; }
        await InspectAsync(22, false);
        await InspectAsync(20, true);
        initial.SupportsGuardedDisposal.ShouldBeFalse();
        var peer = new HerdrServerProfile("a", initial with { InstanceId = "14:70" });
        peer.Matches("a", "14:70").ShouldBeTrue();
        peer.Matches("a", "14:71").ShouldBeFalse();
        peer.Matches("b", "14:70").ShouldBeFalse();
        new HerdrServerProfile("a", initial with { InstanceId = null }).Matches("a", null).ShouldBeFalse();
        a.BeforeRequest = null;
        a.TransformResult = null;
        foreach (var protocol in new[] { 20, 21, 22, 23 })
        {
            a.Profile = protocol == 20 ? FakeHerdrProfile.V082 : FakeHerdrProfile.V095;
            a.PingProtocol = protocol;
            var observed = await client.ConnectAndValidateAsync(ct);
            var profile = new HerdrServerProfile(a.EndpointPath, observed);
            profile.ReplaysClosedPanes.ShouldBe(protocol == 20);
            observed.SupportsGuardedDisposal.ShouldBe(protocol == 20);
            observed.Unverified.ShouldBe(protocol == 23);
            if (protocol == 20) profile.Capabilities.ShouldBeNull();
            else profile.Capabilities.ShouldBe(new HerdrServerCapabilities(true, true, 1, true, true, true));
        }

        async Task InspectAsync(int protocol, bool allowed)
        {
            a.PingProtocol = protocol;
            var pings = 0;
            a.BeforeRequest = name => { if (name == "ping" && ++pings == 2) a.PingProtocol = 20; };
            a.FailMethod("pane.get", "sentinel");
            var before = Count(a, "pane.get");
            var error = await Outcome(f.Backend.InspectAsync(f.PaneId, false, ct));
            Count(a, "pane.get").ShouldBe(before + (allowed ? 1 : 0));
            Count(a, "pane.close").ShouldBe(0);
            pings.ShouldBe(1);
            if (allowed) error.ShouldBeOfType<HerdrApiException>().Code.ShouldBe("sentinel");
            else error.ShouldBeOfType<HerdrLaunchException>().Code.ShouldBe(HerdrPaneDisposalCodes.GuardUnavailable);
        }
    }

    [Test, Timeout(10_000)]
    public async Task Learns_only_subscribe_rejections(CancellationToken ct)
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var client = new HerdrClient(new HerdrSettings { Enabled = true, SocketPath = fake.EndpointPath });
        int callbacks = 0;
        async Task<string> ReadAsync()
        {
            await foreach (var e in client.SubscribeEventsAsync([new("pane.closed")], ct,
                _ => { callbacks++; return Task.CompletedTask; }))
                return e.Name;
            throw new InvalidOperationException("No event");
        }

        foreach (var profile in new[] { FakeHerdrProfile.V082, FakeHerdrProfile.V095 })
        {
            fake.Profile = profile;
            var before = Count(fake, Subscribe);
            for (var i = 0; i < 2; i++)
            {
                fake.FailMethod(Subscribe, Missing);
                (await Should.ThrowAsync<HerdrApiException>(ReadAsync)).Code.ShouldBe(Missing);
            }
            Count(fake, Subscribe).ShouldBe(before + 1);
            callbacks.ShouldBe(0);
        }
        Count(fake, "ping").ShouldBe(4);

        fake.Profile = FakeHerdrProfile.V095 with { Version = "0.9.4" };
        fake.ErrorIdOverride = "unrelated";
        fake.FailMethod(Subscribe, Missing);
        await Should.ThrowAsync<HerdrProtocolException>(ReadAsync);
        fake.ErrorIdOverride = null;
        callbacks.ShouldBe(0);
        fake.EndSubscriptionWithError(Missing);
        (await Should.ThrowAsync<HerdrApiException>(ReadAsync)).Code.ShouldBe(Missing);
        callbacks.ShouldBe(1);
        var frames = Count(fake, Subscribe);
        fake.EnqueueEvent("pane_closed", new { pane_id = "p" });
        var read = ReadAsync();
        var error = await Outcome(read);
        Count(fake, Subscribe).ShouldBe(frames + 1);
        error.ShouldBeNull();
        (await read).ShouldBe("pane_closed");
        callbacks.ShouldBe(2);
        client.Settings.MinProtocol = 23;
        await Should.ThrowAsync<HerdrProtocolMismatchException>(ReadAsync);
        Count(fake, Subscribe).ShouldBe(frames + 1);
    }

    private sealed class Clock(ChannelWriter<string> actions) : FakeTimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (period == Timeout.InfiniteTimeSpan) actions.TryWrite($"timer {dueTime.TotalSeconds}");
            return timer;
        }
    }

    [Test, Timeout(10_000)]
    public async Task Recovers_after_stream_errors(CancellationToken ct)
    {
        await using var fake = new FakeHerdrServer { Profile = FakeHerdrProfile.V095 };
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var settings = new HerdrSettings { Enabled = true, SocketPath = fake.EndpointPath, EventsReconnectMinSeconds = 2 };
        var client = new HerdrClient(settings);
        var root = Directory.CreateTempSubdirectory("c2456-pump-");
        var runtime = new SessionRunnerRuntime(Options.Create(new SessionRunnerSettings { SessionLogPath = root.FullName }),
            NullLogger<SessionRunnerRuntime>.Instance, client, new PowershellProcessProbe());
        var id = Guid.NewGuid();
        var actions = Channel.CreateUnbounded<string>();
        var clock = new Clock(actions.Writer);
        using var pump = new HerdrEventPumpService(runtime, client, Options.Create(settings),
            NullLogger<HerdrEventPumpService>.Instance, clock);
        var events = runtime.Subscribe(ct);
        try
        {
            var started = await runtime.StartAsync(new RunnerLaunchRequest(id, "claude", ["--dangerously-skip-permissions"],
                new Dictionary<string, string>(), root.FullName, 120, 30, TranscriptEnabled: false, Backend: SessionBackends.Herdr,
                Herdr: new HerdrLaunchOptions($"test-{id:N}"[..32], "pump", root.FullName, "pump")), ct);
            started.Status.ShouldBe("Running");
            var pane = fake.RequireAgentPaneId();
            var workspace = fake.Workspaces[0].WorkspaceId;
            fake.BeforeRequest = name => { if (name is Subscribe or "pane.get") actions.Writer.TryWrite(name); };
            async Task ExpectAsync(string action) =>
                (await actions.Reader.ReadAsync(ct).AsTask().WaitAsync(Join)).ShouldBe(action);
            void Push(string status) => fake.EnqueuePaneAgentStatusChanged(pane, workspace, status);
            async Task VerifyAsync(params string[] expected)
            {
                var history = new List<string>();
                while (true)
                {
                    var item = await events.ReadAsync(ct).AsTask().WaitAsync(Join);
                    if (item.EventName == SessionRunnerEventNames.SessionExited) break;
                    if (item.EventName != SessionRunnerEventNames.SessionAgentStatus) continue;
                    var status = JsonSerializer.Deserialize<RunnerAgentStatusEvent>(item.Json)!;
                    status.SessionId.ShouldBe(id);
                    history.Add(status.AgentStatus);
                    if (status.AgentStatus == expected[^1]) break;
                }
                runtime.Get(id).Status.ShouldBe("Running");
                runtime.Get(id).AgentStatus.ShouldBe(expected[^1]);
                history.TakeLast(expected.Length).ShouldBe(expected);
                while (actions.Reader.TryRead(out _)) { }
            }

            fake.RejectSubscribePaneId = pane;
            await pump.StartAsync(ct);
            await ExpectAsync(Subscribe);
            await ExpectAsync("pane.get");
            await pump.FirstBaselineSwept.WaitAsync(Join);
            Push("ready");
            await VerifyAsync("ready");

            var before = Count(fake, Subscribe);
            fake.EndSubscriptionWithError("pane_not_found");
            await ExpectAsync("timer 2");
            Count(fake, Subscribe).ShouldBe(before);
            actions.Reader.TryPeek(out _).ShouldBeFalse();
            fake.TransformResult = (method, json) => method == "pane.get" ? json.Replace("unknown", "baseline") : json;
            var ack = fake.GateMethod(Subscribe);
            var sweep = fake.GateMethod("pane.get");
            try
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                await ExpectAsync(Subscribe);
                actions.Reader.TryPeek(out _).ShouldBeFalse();
                ack.Release();
                await ExpectAsync("pane.get");
                Push("queued");
                Push("barrier");
            }
            finally { ack.Release(); sweep.Release(); }
            await VerifyAsync("baseline", "queued", "barrier");

            fake.TransformResult = (method, json) => method == "pane.get" ? json.Replace("unknown", "repaired") : json;
            fake.EndSubscriptionWithEventsLost();
            await ExpectAsync(Subscribe);
            Push("live");
            await VerifyAsync("repaired", "live");

            fake.Profile = FakeHerdrProfile.V082;
            fake.AddReplayPaneClosed(pane, workspace);
            fake.TransformResult = null;
            var reads = Count(fake, "pane.get");
            fake.EndSubscriptionWithEventsLost();
            await ExpectAsync("timer 2");
            clock.Advance(TimeSpan.FromSeconds(2));
            await ExpectAsync(Subscribe);
            Push("marker");
            await VerifyAsync("unknown", "marker");
            Count(fake, "pane.get").ShouldBeGreaterThanOrEqualTo(reads + 3);
        }
        finally
        {
            await pump.StopAsync(CancellationToken.None).WaitAsync(Join);
            if (pump.ExecuteTask is { } execution)
            {
                try { await execution.WaitAsync(Join); }
                catch (OperationCanceledException) when (execution.IsCanceled) { }
            }
            await runtime.KillAsync(id, TimeSpan.FromSeconds(2), CancellationToken.None);
            await runtime.DisposeAsync();
            root.Delete(true);
        }
    }
}

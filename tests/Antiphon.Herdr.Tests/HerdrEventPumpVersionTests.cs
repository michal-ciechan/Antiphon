using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// GitHub #250: the event pump against herdr 0.9's subscription behaviour, through <see cref="FakeHerdrServer"/>'s
/// <see cref="FakeHerdrProfile.V095"/>. herdr 0.9 starts a subscription with live events (no replayed
/// <c>pane_closed</c> history), so the pump subscribes first and sweeps once herdr acknowledges; and a subscription
/// that falls behind ends with <c>events_lost</c>, which resubscribes at once (no backoff) and sweeps again.
/// </summary>
public class HerdrEventPumpVersionTests
{
    [Test]
    [Arguments("0.8.2")]
    [Arguments("0.9.5")]
    public async Task The_pump_subscribes_before_its_baseline_sweep(string version)
    {
        await using var h = await PumpHarness.StartAsync(version == "0.9.5" ? FakeHerdrProfile.V095 : FakeHerdrProfile.V082);
        var before = h.Fake.Requests.Count;

        await h.StartPumpAsync(reconnectMinSeconds: 1);
        await h.Pump.FirstBaselineSwept.WaitAsync(TimeSpan.FromSeconds(10));

        var methods = h.MethodsSince(before).Where(m => m is "events.subscribe" or "pane.get").ToList();
        methods.ShouldContain("pane.get");
        methods[0].ShouldBe("events.subscribe", $"herdr {version}: the subscription opens before the sweep reads any pane; saw {string.Join(", ", h.MethodsSince(before))}");
    }

    [Test]
    public async Task Events_lost_resubscribes_at_once_and_sweeps_again_and_a_second_loss_in_a_row_backs_off()
    {
        await using var h = await PumpHarness.StartAsync(FakeHerdrProfile.V095);
        // Force the first pane read to be visible while the rest of the sweep is outstanding.
        var firstRead = h.Fake.GateMethod("pane.get");
        var firstPane = h.NextRequest("pane.get");
        try
        {
            await h.StartPumpAsync(reconnectMinSeconds: 30);
            await firstPane.WaitAsync(TimeSpan.FromSeconds(10));
            h.Pump.FirstBaselineSwept.IsCompleted.ShouldBeFalse();
        }
        finally { firstRead.Release(); }
        // Liveness verification reads the pane again. Count only requests after the whole sweep.
        await h.Pump.FirstBaselineSwept.WaitAsync(TimeSpan.FromSeconds(10));
        var subscriptions = h.Fake.SubscriptionRecords.Count;
        subscriptions.ShouldBe(1);
        var afterFirst = h.Fake.Requests.Count;
        var nextPane = h.NextRequest("pane.get");

        h.Fake.EndSubscriptionWithEventsLost();

        // The reconnect clock has not advanced, so a delayed resubscribe cannot pass.
        await nextPane.WaitAsync(TimeSpan.FromSeconds(5));
        h.Fake.SubscriptionRecords.Count.ShouldBe(subscriptions + 1);
        var methods = h.MethodsSince(afterFirst).Where(m => m is "events.subscribe" or "pane.get").ToList();
        methods[0].ShouldBe("events.subscribe", $"the resubscribe precedes the re-sweep; saw {string.Join(", ", h.MethodsSince(afterFirst))}");

        subscriptions = h.Fake.SubscriptionRecords.Count;
        h.Fake.EndSubscriptionWithEventsLost();
        (await h.Clock.Backoff.Task.WaitAsync(TimeSpan.FromSeconds(2))).ShouldBe(TimeSpan.FromSeconds(30));
        h.Clock.Advance(TimeSpan.FromSeconds(29));
        h.Fake.SubscriptionRecords.Count.ShouldBe(subscriptions, "a second events_lost in a row waits out the reconnect backoff");
        h.Pump.ExecuteTask.ShouldNotBeNull().IsCompleted.ShouldBeFalse("events_lost never ends the pump");
        var afterBackoff = h.NextRequest("pane.get");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await afterBackoff.WaitAsync(TimeSpan.FromSeconds(5));
        h.Fake.SubscriptionRecords.Count.ShouldBe(subscriptions + 1);
    }

    private sealed class ReconnectClock : FakeTimeProvider
    {
        public TaskCompletionSource<TimeSpan> Backoff { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (period == Timeout.InfiniteTimeSpan) Backoff.TrySetResult(dueTime);
            return timer;
        }
    }

    private sealed class PumpHarness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(40));
        private SessionRunnerSettings _settings = null!;
        private Guid _sessionId;

        public FakeHerdrServer Fake { get; } = new();
        public SessionRunnerRuntime Runtime { get; private set; } = null!;
        public HerdrEventPumpService Pump { get; private set; } = null!;

        public ReconnectClock Clock { get; } = new();

        public static async Task<PumpHarness> StartAsync(FakeHerdrProfile profile)
        {
            var h = new PumpHarness();
            h.Fake.Profile = profile;
            h.Fake.Start();
            await h.Fake.WaitUntilListeningAsync();
            h._settings = new SessionRunnerSettings
            {
                SessionLogPath = Path.Combine(Path.GetTempPath(), $"antiphon-herdr-pump-{Guid.NewGuid():N}"),
                PtyHostLingerHours = 0.02,
            };
            h.Runtime = new SessionRunnerRuntime(Options.Create(h._settings), NullLogger<SessionRunnerRuntime>.Instance,
                new HerdrClient(h.Settings()), new PowershellProcessProbe());
            h._sessionId = Guid.NewGuid();
            var started = await h.Runtime.StartAsync(
                new RunnerLaunchRequest(
                    h._sessionId, "claude", ["--dangerously-skip-permissions"], new Dictionary<string, string>(),
                    h._settings.SessionLogPath, 120, 30, TranscriptEnabled: false, Backend: SessionBackends.Herdr,
                    Herdr: new HerdrLaunchOptions($"test-{h._sessionId:N}"[..32], "issue250-pump", h._settings.SessionLogPath, "issue250-pump")),
                CancellationToken.None);
            started.Status.ShouldBe("Running");
            return h;
        }

        public HerdrSettings Settings(int reconnectMinSeconds = 1) => new()
        {
            Enabled = true,
            Session = Fake.Session,
            SocketPath = Fake.EndpointPath,
            EventsReconnectMinSeconds = reconnectMinSeconds,
            EventsReconnectMaxSeconds = Math.Max(30, reconnectMinSeconds),
        };

        public async Task StartPumpAsync(int reconnectMinSeconds)
        {
            var settings = Settings(reconnectMinSeconds);
            Pump = new HerdrEventPumpService(Runtime, new HerdrClient(settings), Options.Create(settings), NullLogger<HerdrEventPumpService>.Instance, Clock);
            await Pump.StartAsync(_cts.Token);
        }

        public List<string> MethodsSince(int index) =>
            Fake.Requests.Skip(index).Select(r => r.GetProperty("method").GetString()!).ToList();

        public Task NextRequest(string method)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Fake.BeforeRequest = name => { if (name == method) seen.TrySetResult(); };
            return seen.Task;
        }

        public async ValueTask DisposeAsync()
        {
            if (Pump is not null)
                await Pump.StopAsync(CancellationToken.None);
            await Runtime.KillAsync(_sessionId, TimeSpan.FromSeconds(2), CancellationToken.None);
            await Runtime.DisposeAsync();
            await Fake.DisposeAsync();
            _cts.Dispose();
            try { Directory.Delete(_settings.SessionLogPath, recursive: true); } catch { }
        }
    }
}

using System.Threading.Channels;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Herdr.Tests;

public sealed class HerdrEventPumpCancellationTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);
    private const int ReconnectSeconds = 2;

    [Test]
    public async Task Live_stream_token_cancellation_waits_for_reconnect_backoff()
    {
        using var fixture = new PumpFixture(recyclePaneSet: false);
        await fixture.Pump.StartAsync(CancellationToken.None);
        try
        {
            var first = await fixture.FirstReconnectAction.Task.WaitAsync(Watchdog);
            first.ShouldBe(ReconnectAction.BackoffArmed,
                "an unexplained cancellation must arm the reconnect timer before probing panes again");
            fixture.AssertLogged("[Warning] Herdr event stream dropped; reconnecting in 2s");
            fixture.NextPaneProbe.Task.IsCompleted.ShouldBeFalse();

            fixture.Clock.Advance(TimeSpan.FromSeconds(ReconnectSeconds));
            await fixture.NextPaneProbe.Task.WaitAsync(Watchdog);
            fixture.Pump.ExecuteTask!.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            await fixture.StopAndJoinAsync();
        }
    }

    [Test]
    public async Task Pane_set_cancellation_recycles_without_backoff()
    {
        using var fixture = new PumpFixture(recyclePaneSet: true);
        await fixture.Pump.StartAsync(CancellationToken.None);
        try
        {
            var first = await fixture.FirstReconnectAction.Task.WaitAsync(Watchdog);
            first.ShouldBe(ReconnectAction.PaneProbe, "pane-set cancellation must recycle immediately");
            fixture.AssertLogged("[Debug] Herdr event pump recycling subscription after pane-set change");
            fixture.Pump.ExecuteTask!.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            await fixture.StopAndJoinAsync();
        }
    }

    private enum ReconnectAction { BackoffArmed, PaneProbe }

    private sealed class PumpFixture : IDisposable
    {
        private readonly ProbeHost _host;
        private readonly List<string> _logs = [];
        public TaskCompletionSource<ReconnectAction> FirstReconnectAction { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource NextPaneProbe { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FakeTimeProvider Clock { get; }
        public HerdrEventPumpService Pump { get; }

        public PumpFixture(bool recyclePaneSet)
        {
            _host = new ProbeHost(recyclePaneSet, FirstReconnectAction, NextPaneProbe);
            Clock = new ReconnectClock(FirstReconnectAction);
            var settings = new HerdrSettings { Enabled = true, EventsReconnectMinSeconds = ReconnectSeconds };
            Pump = new HerdrEventPumpService(_host, new HerdrClient(settings), Options.Create(settings),
                new ListLogger<HerdrEventPumpService>(_logs), Clock);
        }

        public void AssertLogged(string message)
        {
            lock (_logs)
                _logs.ShouldContain(message);
        }

        public async Task StopAndJoinAsync()
        {
            using var stopDeadline = new CancellationTokenSource(Watchdog);
            await Pump.StopAsync(stopDeadline.Token);
            var execution = Pump.ExecuteTask!;
            try { await execution.WaitAsync(Watchdog); }
            catch (OperationCanceledException) when (execution.IsCanceled) { }
            _host.HasPaneSetHandlers.ShouldBeFalse("shutdown must detach the owned pane-set handlers");
        }

        public void Dispose() => Pump.Dispose();
    }

    private sealed class ReconnectClock(TaskCompletionSource<ReconnectAction> firstAction) : FakeTimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(ReconnectSeconds) && period == Timeout.InfiniteTimeSpan)
                firstAction.TrySetResult(ReconnectAction.BackoffArmed);
            return timer;
        }
    }

    private sealed class ProbeHost(
        bool recyclePaneSet,
        TaskCompletionSource<ReconnectAction> firstAction,
        TaskCompletionSource nextPaneProbe) : IHerdrRunnerHost
    {
        private int _probes;

        public event Action? PaneSetChanged;
        public bool HasPaneSetHandlers => PaneSetChanged is not null;
        public void NotifyPaneSetChanged() => PaneSetChanged?.Invoke();

        public IReadOnlyList<LiveHerdrPane> LiveHerdrPanes()
        {
            switch (++_probes)
            {
                case 1:
                    // The outer probe only checks the count. The in-stream probe fails before any pane I/O.
                    return [new LiveHerdrPane(Guid.Empty, "fixture-pane", null!)];
                case 2:
                    // RunOneStreamAsync enters after the stream's pane-set handler is attached.
                    if (recyclePaneSet)
                        NotifyPaneSetChanged();
                    throw new OperationCanceledException("Fixture in-stream pane probe canceled.");
                default:
                    firstAction.TrySetResult(ReconnectAction.PaneProbe);
                    nextPaneProbe.TrySetResult();
                    return [];
            }
        }

        public IHerdrRunnerBackend Herdr => throw new NotSupportedException();
        public ChannelReader<RunnerServerSentEvent> Subscribe(CancellationToken ct) => throw new NotSupportedException();
        public RunnerSessionDto Get(Guid sessionId) => throw new NotSupportedException();
        public RunnerTranscriptDto GetTranscript(Guid sessionId) => throw new NotSupportedException();
        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string paneId, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<RunnerSessionDto> AttachHerdrAsync(HerdrAttachRequest request, CancellationToken ct)
            => throw new NotSupportedException();
    }
}

using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

[Category("Unit")]
public class RunnerTerminalSessionGenerationTests
{
    [Test]
    public async Task Cleanup_after_a_Start_that_threw_kills_conditionally_on_the_captured_generation()
    {
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var client = new RecordingClient { ThrowOnStart = true };
        var session = new RunnerTerminalSession(client);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            session.StartAsync(Spec(sessionId, generation), CancellationToken.None));

        (await session.KillGenerationAsync(generation, CancellationToken.None)).ShouldBeTrue();
        client.KillGenerationCalls.ShouldBe([(sessionId, generation)]);
        client.KillCalls.ShouldBeEmpty();
    }

    [Test]
    public async Task An_exit_waiter_finishes_as_superseded_when_GET_names_another_generation()
    {
        var sessionId = Guid.NewGuid();
        var generationA = SessionGeneration.Normalize(DateTime.UtcNow);
        var generationB = SessionGeneration.Next(generationA, generationA.AddMinutes(1));
        var client = new RecordingClient
        {
            StartDto = new SessionRunnerSessionDto(
                sessionId, 1, generationA, "Running", null, AgentExitReason.Unknown, 0,
                AcceptedStartedAt: generationA),
        };
        var current = generationA;
        var exitCode = 0;
        client.GetOverride = _ => new SessionRunnerSessionDto(
            sessionId, 1, current, current == generationB && exitCode != 0 ? "Exited" : "Running",
            exitCode == 0 ? null : exitCode, AgentExitReason.KilledByRequest, 0,
            AcceptedStartedAt: current);

        var session = new RunnerTerminalSession(client);
        await session.StartAsync(Spec(sessionId, generationA), CancellationToken.None);
        var waiter = session.Exited;

        current = generationB;
        var result = await waiter.WaitAsync(TimeSpan.FromSeconds(5));
        result.ShouldNotBe(42);

        exitCode = 42;
        current = generationB;
        result.ShouldNotBe(42);
    }

    [Test]
    public async Task C514_Every_maintenance_phase_is_guarded_and_stops_on_mismatch()
    {
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var client = new RecordingClient
        {
            StartDto = new SessionRunnerSessionDto(
                sessionId, 1, generation, "Running", null, AgentExitReason.Unknown, 0,
                AcceptedStartedAt: generation),
        };
        var session = new RunnerTerminalSession(client);
        await session.StartAsync(Spec(sessionId, generation), CancellationToken.None);
        var body = await session.WriteConditionalAsync(
            new RunnerConditionalInputRequest(generation, 0, "/remote-control"), CancellationToken.None);
        body.Outcome.ShouldBe(ConditionalInputOutcomes.Written);
        var mismatch = await session.WriteConditionalAsync(
            new RunnerConditionalInputRequest(generation.AddTicks(SessionGeneration.MicrosecondTicks), 0, "\r"),
            CancellationToken.None);
        mismatch.Outcome.ShouldBe(ConditionalInputOutcomes.GenerationMismatch);
        client.RawInputs.ShouldBeEmpty();
        client.ConditionalInputs.ShouldBe(["/remote-control"]);
    }

    // CARD-0679 R5 repair 2 (review 18f52a40): a remote adapter follows the runner's current connection,
    // so the exit watcher of an adapter the launch loop already released kept polling Get through
    // the replacement connection for the life of the session.
    [Test]
    [Arguments(AgentKind.Raw)]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.OpenCode)]
    [Arguments(AgentKind.Grok)]
    public async Task A_disposed_adapter_stops_its_exit_watcher(AgentKind kind)
    {
        var sessionId = Guid.NewGuid();
        var client = new RecordingClient();
        var adapter = new AgentProtocolAdapterFactory(Options.Create(new AgentRegistrySettings()), client).Create(kind);
        await ((IAttachableProtocolAdapter)adapter).AttachAsync(sessionId, CancellationToken.None);
        // The attach's own Get, then the watcher's polls: the watcher is running.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (client.GetCalls < 3 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        client.GetCalls.ShouldBeGreaterThanOrEqualTo(3, "the exit watcher polls Get while the adapter is live");

        await adapter.DisposeAsync();
        await Task.Delay(100);
        var afterDispose = client.GetCalls;
        // Four of the watcher's 250 ms poll intervals.
        await Task.Delay(1000);

        client.GetCalls.ShouldBe(afterDispose, "a disposed adapter's exit watcher sends no further Get");
        adapter.Exited.IsCompleted.ShouldBeTrue("the watcher ends when its adapter is disposed");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C0591_Persistent_not_found_slows_polling_until_the_session_returns(bool phoneHome)
    {
        var id = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var step = 0;
        var client = new RecordingClient
        {
            GetOverride = _ => ++step switch
            {
                11 => throw new HttpRequestException("transport fault"),
                13 => Listed(id, generation, "Running", null),
                15 => Listed(id, generation, "Exited", 17),
                _ when phoneHome => throw new RunnerProblemException(404, "missing", "not_found"),
                _ => throw new HttpRequestException("missing", null, System.Net.HttpStatusCode.NotFound),
            },
        };
        var clock = new ExitWatchClock();
        var session = new RunnerTerminalSession(client, clock);
        await session.StartAsync(Spec(id, generation), CancellationToken.None);

        // Ten misses, then a different fault breaks the 404 streak. Running resets both.
        int[] delaysMs = [250, 500, 1000, 2000, 4000, 8000, 16000, 32000, 60000, 60000, 4000, 4000, 250, 250];
        for (var i = 0; i < delaysMs.Length; i++)
        {
            await clock.WaitForDueCount(i + 1);
            session.Exited.IsCompleted.ShouldBeFalse();
            session.Completion.IsCompleted.ShouldBeFalse();
            var delay = TimeSpan.FromMilliseconds(delaysMs[i]);
            clock.DueTimes[i].ShouldBe(delay, $"delay after GET {i + 1}");
            clock.Advance(delay);
        }

        (await session.Exited.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(17);
        client.GetCalls.ShouldBe(15);
    }

    // CARD-2400. A failed GET is not an exit. The first assertion is red until the watcher
    // keeps polling; the later checks are the exit, generation, and StopWatching regressions.
    [Test]
    public async Task C2400_Read_fault_does_not_complete_the_exit_watcher()
    {
        const string fault = "The read attempt limit was reached.";
        const string sentinel = "c2400-body-sentinel";
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var step = 0;
        var client = new RecordingClient
        {
            GetOverride = _ =>
            {
                var n = Interlocked.Increment(ref step);
                if (n <= 5)
                    throw new HttpRequestException(fault);
                if (n == 6)
                    return Listed(sessionId, generation, "Running", null);
                if (n == 7)
                    throw new OperationCanceledException();
                return Listed(sessionId, generation, "Exited", 7);
            },
        };
        var clock = new ExitWatchClock();
        var logger = new CaptureLogger();
        var session = new RunnerTerminalSession(client, clock, logger);
        await session.StartAsync(Spec(sessionId, generation), CancellationToken.None);

        await Task.WhenAny(session.Exited, clock.FirstDelayRegistered, Task.Delay(TimeSpan.FromSeconds(5)));
        session.Exited.IsCompleted.ShouldBeFalse("readFault");

        for (var i = 0; i < 4; i++)
        {
            var before = client.GetCalls;
            var next = clock.DueTimes.Length + 1;
            clock.Advance(clock.DueTimes[^1]);
            await clock.WaitForDueCount(next);
            client.GetCalls.ShouldBeGreaterThan(before, "getCallsAdvance");
        }

        clock.DueTimes.ShouldBe(new[]
        {
            TimeSpan.FromMilliseconds(250),
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(4),
        }, "backoffSchedule");
        logger.Entries[0].Level.ShouldBe(LogLevel.Warning, "firstFaultWarning");
        logger.Entries[0].Text.Contains(fault, StringComparison.Ordinal).ShouldBeTrue("firstFaultWarning");
        logger.Entries[0].Text.Contains(sentinel, StringComparison.Ordinal).ShouldBeFalse("bodySentinelAbsent");
        logger.Entries.Skip(1).Any(entry => entry.Level == LogLevel.Debug).ShouldBeTrue("laterFaultDebug");

        var runningCount = clock.DueTimes.Length;
        clock.Advance(clock.DueTimes[^1]);
        await clock.WaitForDueCount(runningCount + 1);
        clock.DueTimes[^1].ShouldBe(TimeSpan.FromMilliseconds(250), "runningResetsDelay");
        session.Exited.IsCompleted.ShouldBeFalse("runningStaysOpen");

        var canceledCount = clock.DueTimes.Length;
        clock.Advance(clock.DueTimes[^1]);
        await clock.WaitForDueCount(canceledCount + 1);
        clock.DueTimes[^1].ShouldBe(TimeSpan.FromMilliseconds(250), "canceledReadBacksOff");
        session.Exited.IsCompleted.ShouldBeFalse("canceledReadStaysOpen");

        clock.Advance(clock.DueTimes[^1]);
        await Task.WhenAny(session.Exited, Task.Delay(TimeSpan.FromSeconds(5)));
        session.Exited.IsCompleted.ShouldBeTrue("realExit");
        (await session.Exited).ShouldBe(7, "realExit");

        var sessionId2 = Guid.NewGuid();
        var generationA = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(1));
        var generationB = SessionGeneration.Next(generationA, generationA.AddMinutes(1));
        var client2 = new RecordingClient
        {
            GetOverride = _ => Listed(sessionId2, generationB, "Running", 7),
        };
        var session2 = new RunnerTerminalSession(client2, new ExitWatchClock());
        await session2.StartAsync(Spec(sessionId2, generationA), CancellationToken.None);
        await Task.WhenAny(session2.Exited, Task.Delay(TimeSpan.FromSeconds(5)));
        session2.Exited.IsCompleted.ShouldBeTrue("generationCompletes");
        (await session2.Exited).ShouldNotBe(7, "generationCompletes");

        var sessionId3 = Guid.NewGuid();
        var generationC = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(3));
        var client3 = new RecordingClient
        {
            GetOverride = _ => Listed(sessionId3, generationC, "Running", null),
        };
        var clock3 = new ExitWatchClock();
        var session3 = new RunnerTerminalSession(client3, clock3);
        await session3.StartAsync(Spec(sessionId3, generationC), CancellationToken.None);
        await Task.WhenAny(clock3.FirstDelayRegistered, Task.Delay(TimeSpan.FromSeconds(5)));
        clock3.FirstDelayRegistered.IsCompleted.ShouldBeTrue("stopWatchDelayRegistered");
        session3.StopWatching();
        await Task.WhenAny(session3.Exited, Task.Delay(TimeSpan.FromSeconds(5)));
        session3.Exited.IsCompleted.ShouldBeTrue("stopWatchingCompletes");
    }

    private static SessionRunnerSessionDto Listed(Guid sessionId, DateTime generation, string status, int? exitCode) =>
        new(sessionId, 1, generation, status, exitCode, AgentExitReason.Unknown, 0, AcceptedStartedAt: generation);

    private static AgentLaunchSpec Spec(Guid sessionId, DateTime generation) =>
        new("fake", AgentKind.ClaudeCode, "cmd", [], new Dictionary<string, string>(), Path.GetTempPath(), 120, 30,
            SessionId: sessionId, AcceptedStartedAt: generation);

    private sealed class RecordingClient : ISessionRunnerClient
    {
        public bool ThrowOnStart { get; set; }
        public SessionRunnerSessionDto? StartDto { get; set; }
        public Func<Guid, SessionRunnerSessionDto>? GetOverride { get; set; }
        public List<(Guid SessionId, DateTime Expected)> KillGenerationCalls { get; } = [];
        public List<Guid> KillCalls { get; } = [];
        public List<string> ConditionalInputs { get; } = [];
        public List<string> RawInputs { get; } = [];
        public DateTime? BoundGeneration { get; set; }
        private int _getCalls;
        public int GetCalls => Volatile.Read(ref _getCalls);

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
        {
            if (ThrowOnStart)
                throw new InvalidOperationException("start failed");
            return Task.FromResult(StartDto ?? new SessionRunnerSessionDto(
                sessionId, 1, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, 0,
                AcceptedStartedAt: spec.AcceptedStartedAt));
        }

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
        {
            Interlocked.Increment(ref _getCalls);
            return Task.FromResult(GetOverride?.Invoke(sessionId)
                ?? new SessionRunnerSessionDto(sessionId, 1, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, 0));
        }

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerBufferDto(sessionId, "", 0));

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
        {
            RawInputs.Add(input);
            return Task.CompletedTask;
        }

        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(
            Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct)
        {
            var bound = BoundGeneration ?? StartDto?.AcceptedStartedAt;
            if (bound is { } g && !SessionGeneration.Equal(g, request.ExpectedAcceptedStartedAt))
            {
                return Task.FromResult(new RunnerConditionalInputResult(
                    sessionId, ConditionalInputOutcomes.GenerationMismatch, g, 0));
            }

            ConditionalInputs.Add(request.Input);
            return Task.FromResult(new RunnerConditionalInputResult(
                sessionId, ConditionalInputOutcomes.Written, request.ExpectedAcceptedStartedAt,
                request.ExpectedLastSequence));
        }
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
        {
            KillCalls.Add(sessionId);
            return Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0));
        }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(
            Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
        {
            KillGenerationCalls.Add((sessionId, expectedAcceptedStartedAt));
            return Task.FromResult(new RunnerKillGenerationResult(
                sessionId, true, KillGenerationOutcomes.Killed, expectedAcceptedStartedAt));
        }

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    /// <summary>
    /// Records each <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/> due time and
    /// fires it only when <see cref="Advance"/> covers that due time. Cancellation still completes
    /// the delay without an advance, which is how <c>StopWatching</c> ends the watcher.
    /// </summary>
    private sealed class ExitWatchClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<TimeSpan> _dueTimes = [];
        private readonly List<ArmedTimer> _armed = [];
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _added = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _utcTicks = DateTimeOffset.UnixEpoch.Ticks;

        public Task FirstDelayRegistered => _first.Task;

        public TimeSpan[] DueTimes
        {
            get
            {
                lock (_gate)
                    return _dueTimes.ToArray();
            }
        }

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);

        public async Task WaitForDueCount(int count)
        {
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (_dueTimes.Count >= count)
                        return;
                    wait = _added.Task;
                }

                var finished = await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(5)));
                if (finished != wait)
                {
                    lock (_gate)
                    {
                        if (_dueTimes.Count >= count)
                            return;
                    }

                    throw new TimeoutException($"exit-watch clock registered {DueTimes.Length} delays, wanted {count}");
                }
            }
        }

        public void Advance(TimeSpan by)
        {
            ArmedTimer[] due;
            lock (_gate)
            {
                _utcTicks += by.Ticks;
                var now = _utcTicks;
                due = _armed.Where(timer => !timer.Fired && !timer.IsDisposed && timer.DueTicks <= now).ToArray();
                foreach (var timer in due)
                    timer.Fired = true;
            }

            foreach (var timer in due)
                timer.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ArmedTimer(callback, state, Volatile.Read(ref _utcTicks) + dueTime.Ticks);
            lock (_gate)
            {
                _dueTimes.Add(dueTime);
                _armed.Add(timer);
                _first.TrySetResult();
                var added = _added;
                _added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                added.TrySetResult();
            }

            return timer;
        }

        private sealed class ArmedTimer(TimerCallback callback, object? state, long dueTicks) : ITimer
        {
            private int _disposed;

            public long DueTicks { get; } = dueTicks;
            public bool Fired { get; set; }
            public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            public void Fire()
            {
                if (!IsDisposed)
                    callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class CaptureLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Text)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Text)> Entries
        {
            get
            {
                lock (_entries)
                    return _entries.ToArray();
            }
        }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (exception?.Message is { Length: > 0 } message
                && text.Contains(message, StringComparison.Ordinal) == false)
                text += " " + message;
            lock (_entries)
                _entries.Add((logLevel, text));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}

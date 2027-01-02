using System.Diagnostics;
using Confluent.Kafka;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Testcontainers.Redpanda;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// One Redpanda broker shared by test classes instead of one per test: <see cref="C519"/> serves the C519 transport and
/// crash classes, so at most one such broker is up even when their tests interleave. It is disposed once both classes
/// have finished (<see cref="ClassFinishedAsync"/>, from each class's After(Class): the second of those runs only when
/// no test of either class is left), or after the test assembly when a run selects only one of them
/// (SharedRedpandaBrokerHooks). A single class's hook must not dispose it, since hooks do not run under the classes'
/// OutboundDeliveryProcessLimit and the other class's test could be using it. Several of those tests may use this
/// broker at once (that limiter's degree). Every scenario has its own topic
/// (with its own size cap, deleted when the scenario is disposed), consumer group, database
/// schema and gateway (UnifiedOutboundTransport), so no test sees another's broker state; a test must not change
/// broker-wide state. Started by the first test that needs it, with the CARD-1934 timed start (both classes' broker
/// lines carry the C1934_BROKER_PHASE label); a later test that reuses it prints `C1934_BROKER_PHASE shared=true`.
/// Before each reuse the broker must answer a metadata request (Testcontainers' State is cached, not live), allowed
/// 20 seconds and asked twice because a loaded host can be slow, recorded as a TestTiming FixtureSetup phase: one that
/// still does not answer waits until every caller has released it, a world's teardown included until that work
/// finishes, fails or is canceled, then prints `shared=replaced` and is disposed
/// (bounded; a failed disposal is logged and left to the reaper) and replaced. After two failed starts in a row within FailFastWindow the remaining tests fail at once
/// with the last start's error instead of each spending its own startup budget; a start after that window is tried
/// again. Every step under the gate bounds itself (two 30-second probes, a 60-second disposal, a start of at most
/// 120 seconds plus a 60-second wait for a failed start to settle and a 60-second disposal of it), so a gate holder
/// always finishes; a start Docker keeps past that is disposed when it completes, or reaped at process exit (Ryuk).
/// A caller waits for the gate at most <see cref="GateWait"/>
/// (more than the longest holder) and then does its own bounded work. A test's own scenario deadline starts after it
/// has the broker.
/// </summary>
internal sealed class SharedRedpandaBroker(
    Func<Task<RedpandaContainer>> start,
    string label,
    Func<RedpandaContainer, Task<bool>>? probe = null,
    Func<RedpandaContainer, string, Task>? dispose = null)
{
    public const string Image = "docker.redpanda.com/redpandadata/redpanda:v25.3.4";
    private const string C519Label = "C1934_BROKER_PHASE";
    public static readonly TimeSpan GateWait = TimeSpan.FromSeconds(480);
    private static readonly TimeSpan FailFastWindow = TimeSpan.FromMinutes(10);
    private readonly Func<RedpandaContainer, Task<bool>> _probe = probe ?? AnswersAsync;
    private readonly Func<RedpandaContainer, string, Task> _dispose = dispose ?? DisposeAsync;

    /// <summary>The broker of the C519 transport and crash classes, started with the CARD-1934 phase timing.</summary>
    public static SharedRedpandaBroker C519 { get; } = new(StartTimedAsync, C519Label);

    private static readonly string[] C519Classes = ["ChannelOutboundUnifiedTransportTests", "ChannelOutboundUnifiedCrashTests"];
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RedpandaContainer? _broker;
    private int _users;
    private int _startFailures;
    private Exception? _startFailure;
    private DateTimeOffset _lastStartFailure;

    public async Task<SharedBrokerLease> GetAsync()
    {
        if (!await _gate.WaitAsync(GateWait))
            throw new TimeoutException("the shared Redpanda broker (C519 classes) was held by another test past every bound");
        var holdsGate = true;
        try
        {
            while (true)
            {
                if (_broker is { } current)
                {
                    bool answers;
                    using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "shared-broker-probe"))
                        answers = await _probe(current) || await _probe(current);
                    if (answers)
                    {
                        Console.WriteLine(label + " shared=true");
                        return Checkout(current);
                    }
                    if (_users > 0)
                    {
                        var idle = _idle.Task;
                        _gate.Release();
                        holdsGate = false;
                        try
                        {
                            await idle.WaitAsync(GateWait);
                        }
                        catch (TimeoutException ex)
                        {
                            throw new TimeoutException(
                                "the shared Redpanda broker stayed in use past the gate wait", ex);
                        }
                        if (!await _gate.WaitAsync(GateWait))
                            throw new TimeoutException(
                                "the shared Redpanda broker (C519 classes) was held by another test past every bound");
                        holdsGate = true;
                        continue;
                    }
                    Console.WriteLine(label + " shared=replaced");
                    _broker = null;
                    await _dispose(current, label);
                }
                if (_startFailures >= 2 && DateTimeOffset.UtcNow - _lastStartFailure < FailFastWindow)
                    throw new InvalidOperationException(
                        "the shared Redpanda broker failed to start twice in a row within " + FailFastWindow.TotalMinutes
                        + " minutes; this test did not try again", _startFailure);
                try
                {
                    // The start bounds itself (StartTimedAsync): it finishes, or fails, before the gate is released.
                    var started = await start();
                    _broker = started;
                    _startFailures = 0;
                    _startFailure = null;
                    return Checkout(started);
                }
                catch (Exception ex)
                {
                    _startFailures++;
                    _startFailure = ex;
                    _lastStartFailure = DateTimeOffset.UtcNow;
                    throw;
                }
            }
        }
        finally
        {
            if (holdsGate)
                _gate.Release();
        }
    }

    private SharedBrokerLease Checkout(RedpandaContainer container)
    {
        _users++;
        return new SharedBrokerLease(this, container);
    }

    private async Task ReleaseAsync()
    {
        if (!await _gate.WaitAsync(GateWait))
            throw new TimeoutException("the shared Redpanda broker lease was not released; the gate stayed busy");
        try
        {
            if (_users <= 0)
                throw new InvalidOperationException("the shared Redpanda broker lease was released twice");
            _users--;
            if (_users == 0)
            {
                var idle = _idle;
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                idle.TrySetResult();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // Takes a claim on the broker the caller still holds, then runs body. The claim is held before this
    // returns, and released only after body finishes, fails or is canceled. The token is the body's, not
    // the claim's: cancelling it does not drop the claim while body is still using the broker.
    internal async Task<Task> RetainForTeardownAsync(
        RedpandaContainer container,
        Func<CancellationToken, Task> body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(body);
        var claim = await ClaimAsync(container);
        try
        {
            return Task.Run(async () =>
            {
                try
                {
                    await body(cancellationToken);
                }
                finally
                {
                    await claim.DisposeAsync();
                }
            });
        }
        catch
        {
            await claim.DisposeAsync();
            throw;
        }
    }

    // A world that uses this broker claims it. A world that brought its own broker does not: claiming here would
    // require the shared broker the caller does not hold. The claim, when taken, is held before this returns.
    internal async Task<Task> RetainForTeardownWhenHeldAsync(
        RedpandaContainer container,
        Func<CancellationToken, Task> body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(body);
        if (!await CallerStillHoldsAsync(container))
            return Task.Run(async () => await body(cancellationToken));
        return await RetainForTeardownAsync(container, body, cancellationToken);
    }

    private async Task<bool> CallerStillHoldsAsync(RedpandaContainer container)
    {
        if (!await _gate.WaitAsync(GateWait))
            throw new TimeoutException("the shared Redpanda broker teardown claim was not taken; the gate stayed busy");
        try
        {
            return ReferenceEquals(_broker, container) && _users > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SharedBrokerLease> ClaimAsync(RedpandaContainer container)
    {
        if (!await _gate.WaitAsync(GateWait))
            throw new TimeoutException("the shared Redpanda broker teardown claim was not taken; the gate stayed busy");
        try
        {
            if (!ReferenceEquals(_broker, container) || _users <= 0)
                throw new InvalidOperationException("a teardown claim requires the broker its caller still holds");
            return Checkout(container);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One caller's hold on the broker. Disposing it is the only way the user count drops.</summary>
    internal sealed class SharedBrokerLease : IAsyncDisposable
    {
        private SharedRedpandaBroker? _owner;
        internal SharedBrokerLease(SharedRedpandaBroker owner, RedpandaContainer container)
        {
            _owner = owner;
            Container = container;
        }

        public RedpandaContainer Container { get; }

        public async ValueTask DisposeAsync()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is not null)
                await owner.ReleaseAsync();
        }
    }

    /// <summary>A C519 class has finished (its After(Class)): the broker is disposed once both have.</summary>
    public Task ClassFinishedAsync(string className)
    {
        lock (_finished)
        {
            _finished.Add(className);
            if (!C519Classes.All(_finished.Contains)) return Task.CompletedTask;
        }
        return StopAsync(GateWait);
    }

    /// <summary>Disposes the broker; at assembly end no test should hold the gate, so a short wait is enough there.</summary>
    public async Task StopAsync(TimeSpan gateWait)
    {
        if (!await _gate.WaitAsync(gateWait))
        {
            Console.WriteLine(label + " stop: gate not acquired; the reaper removes any broker left");
            return;
        }
        try
        {
            if (_broker is { } broker)
            {
                _broker = null;
                await DisposeAsync(broker, label);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // A live answer from the broker itself: cluster metadata. The client is built, asked and disposed off this thread,
    // and the whole probe is bounded; an abandoned probe is observed.
    private static async Task<bool> AnswersAsync(RedpandaContainer broker)
    {
        try
        {
            var bootstrap = broker.GetBootstrapAddress();
            var asking = Task.Run(() =>
            {
                using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
                return admin.GetMetadata(TimeSpan.FromSeconds(20)).Brokers.Count > 0;
            });
            _ = asking.ContinueWith(attempt => _ = attempt.Exception,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return await asking.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>Disposal of a broker that is gone may itself fail or hang (Docker): bounded, logged, never thrown.</summary>
    public static async Task DisposeAsync(RedpandaContainer broker, string label)
    {
        try
        {
            await broker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.WriteLine(label + " dispose-failed " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    // CARD-1934 (ChannelOutboundUnifiedTransportTests). C519_Partial_prompt_requires_complete_receipt,
    // C519_Enabled_loss_notice_reaches_adapter and C519_Size_refusal used to pass their 120-second deadline to this same StartAsync. The broker is now shared
    // (C519, above): StartTimedAsync gives every start 120 seconds (plus at most 60 seconds for a failed start to
    // settle and 60 to dispose it), and each caller bounds its wait for the shared broker (GateWait; each test's own
    // deadline starts once it has the broker). On 08cc3dc the exact main
    // UID spent 12.3s, 16.0s and 13.1s of the old 30-second token on Docker time before the Redpanda
    // container existed (load 21.63, 35.46 and 27.30), 40 to 53 percent of that budget, before Kafka
    // readiness. A failing-tail p95 is unavailable: those three passes finished inside 30 seconds, and
    // R5 would set the budget from about twice that p95. This aligns QueueToAdapterAsync and
    // C519_Converter_handoff with the sibling 120 seconds. Delivery assertions and every other timeout
    // stay as they are. Phases are TestTiming FixtureSetup spans: Ryuk create/start until the default
    // reaper reaches MaintainingConnection, Redpanda container create until Created (image check plus
    // Docker create), then Created until Started. That last span is UnsafeStartAsync through
    // UntilMessageIsLogged("Started Kafka API server"), including the container start and the
    // startup-script copy that precede the log line. C1934_BROKER_PHASE repeats the same durations
    // on the test output.
    private static async Task<RedpandaContainer> StartTimedAsync()
    {
        var broker = new RedpandaBuilder(Image).Build();
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            await TimeOwnedBrokerStartAsync(broker, startup.Token);
            return broker;
        }
        catch
        {
            await DisposeAsync(broker, C519Label);
            throw;
        }
    }

    private static async Task TimeOwnedBrokerStartAsync(RedpandaContainer broker, CancellationToken startup)
    {
        var ryukReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redpandaCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kafkaReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<ResourceReaperStateEventArgs> onReaper = (_, args) =>
        {
            if (args.State == ResourceReaperState.MaintainingConnection
                && args.Instance.SessionId == ResourceReaper.DefaultSessionId)
                ryukReady.TrySetResult();
        };
        ResourceReaper.StateChanged += onReaper;
        broker.Created += (_, _) => redpandaCreated.TrySetResult();
        broker.Started += (_, _) => kafkaReady.TrySetResult();
        long? ryukMs = null;
        long? createMs = null;
        long? kafkaMs = null;
        var starting = broker.StartAsync(startup);
        try
        {
            try
            {
                var ryuk = Stopwatch.StartNew();
                try
                {
                    using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "c1934-ryuk-create-start"))
                    {
                        if (ResourceReaper.IsUnavailable && TestcontainersSettings.ResourceReaperEnabled)
                            await WhenBrokerSignalAsync(ryukReady.Task, starting, startup);
                    }
                }
                finally
                {
                    ryukMs = ryuk.ElapsedMilliseconds;
                }

                var create = Stopwatch.StartNew();
                try
                {
                    using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "c1934-redpanda-container-create"))
                        await WhenBrokerSignalAsync(redpandaCreated.Task, starting, startup);
                }
                finally
                {
                    createMs = create.ElapsedMilliseconds;
                }

                var kafka = Stopwatch.StartNew();
                try
                {
                    using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "c1934-kafka-api-server"))
                        await WhenBrokerSignalAsync(kafkaReady.Task, starting, startup);
                }
                finally
                {
                    kafkaMs = kafka.ElapsedMilliseconds;
                }

                await starting.WaitAsync(startup);
            }
            catch
            {
                // The phase wait already surfaced the startup failure. Await StartAsync (at most 60 more seconds) so
                // its exception is observed, then keep the original failure.
                try
                {
                    await starting.WaitAsync(TimeSpan.FromSeconds(60));
                }
                catch (TimeoutException)
                {
                    // Docker kept the start past every bound: whatever it starts is disposed when it completes.
                    _ = starting.ContinueWith(late =>
                        {
                            if (late.IsCompletedSuccessfully) _ = DisposeAsync(broker, C519Label);
                            else _ = late.Exception;
                        }, TaskContinuationOptions.ExecuteSynchronously);
                }
                catch (Exception)
                {
                }

                throw;
            }
        }
        finally
        {
            ResourceReaper.StateChanged -= onReaper;
            Console.WriteLine("C1934_BROKER_PHASE ryukMs=" + PhaseMs(ryukMs)
                + " createMs=" + PhaseMs(createMs) + " kafkaMs=" + PhaseMs(kafkaMs));
        }
    }

    private static async Task WhenBrokerSignalAsync(Task signal, Task starting, CancellationToken startup)
    {
        var done = await Task.WhenAny(signal, starting).WaitAsync(startup);
        if (!ReferenceEquals(done, signal))
            await starting;
    }

    private static string PhaseMs(long? value) =>
        value is long ms ? ms.ToString(System.Globalization.CultureInfo.InvariantCulture) : "incomplete";
}

/// <summary>Disposes the shared C519 broker once, after the test assembly (see <see cref="SharedRedpandaBroker"/>).</summary>
internal static class SharedRedpandaBrokerHooks
{
    [After(Assembly)]
    public static async Task StopSharedBrokersAsync()
    {
        // The After(Class) of a C519 class can still delete topics on this broker.
        await WebTestAssemblyBootstrap.WaitForClassTeardownsAsync();
        await SharedRedpandaBroker.C519.StopAsync(TimeSpan.FromSeconds(60));
    }
}

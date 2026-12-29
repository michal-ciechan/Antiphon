using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1362 S1 witnesses. V-1: a runner that never answers the List does not hold the only
/// continuation thread while a watchdog scan awaits it. V-2a/V-2b: the runtime's live-read
/// deadline runs on the injected clock and keeps each read's outcome class (the list family
/// throws, <c>TryGet*</c> reads as unavailable, caller cancellation rethrows). No database, no
/// process: the watchdog reads an in-memory store, which an empty live list never reaches.
/// </summary>
[Category("Unit")]
public sealed class AgentSessionRuntimeBoundedReadTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 19, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task C2883_The_prompt_watchdog_still_checks_a_known_live_remote_when_local_inventory_times_out()
    {
        var live = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        var runner = new BlockingSessionRunnerClient();
        Fault(runner, "canceled");
        var time = new FakeTimeProvider(Start);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = NewRuntime(runner, provider, time, new RemoteInventoryDirectory([live], [unknown]));
        var store = new Antiphon.Tests.TestHelpers.Ports.InMemoryWatchdogStore();
        store.ActiveSessions.Add(new(live, AgentKind.ClaudeCode, Start.UtcDateTime));
        store.ActiveSessions.Add(new(unknown, AgentKind.ClaudeCode, Start.UtcDateTime));
        var watchdog = new WatchdogService(
            store, runtime, new WatchdogMatcher(), new WatchdogCooldownStore(), new MockEventBus(),
            Options.Create(new WatchdogSettings()), time, NullLogger<WatchdogService>.Instance);

        (await watchdog.ScanAsync(default)).ShouldBe(0);
        runner.ListCalls.ShouldBe(1);
        runner.SnapshotCalls.ShouldBe(1, "only the confirmed live remote should be probed");
        (await runtime.IsLiveForExpectationAsync(live, default)).ShouldBeTrue();
        await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ServiceUnavailableException>(
            () => runtime.IsLiveForExpectationAsync(unknown, default));
        runner.ListCalls.ShouldBe(1, "neither remote decision needs another local List");
    }

    [Test]
    public async Task C1362_Blocked_runner_list_does_not_hold_the_pump_during_a_watchdog_scan()
    {
        var runner = new BlockingSessionRunnerClient();
        var time = new FakeTimeProvider(Start);
        var bus = new MockEventBus();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-c1362-{Guid.NewGuid():N}");
        var runtime = new AgentSessionRuntime(
            runner, bus,
            Options.Create(new AgentSessionSettings { SessionLogPath = Path.Combine(tempRoot, "session-logs") }),
            provider.GetRequiredService<IServiceScopeFactory>(),
            time, NullLogger<AgentSessionRuntime>.Instance);
        var store = new Antiphon.Tests.TestHelpers.Ports.InMemoryWatchdogStore();
        var service = new WatchdogService(
            store, runtime, new WatchdogMatcher(), new WatchdogCooldownStore(), bus,
            Options.Create(new WatchdogSettings()), time, NullLogger<WatchdogService>.Instance);

        await using var pump = new SingleThreadContinuationPump();
        var scan = pump.InvokeAsync(() => service.ScanAsync(CancellationToken.None));
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref runner.ListCalls) == 1);
            var probe = pump.PostProbeAsync();
            var first = await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(30)));
            first.ShouldBe(probe, "an unrelated continuation must run on the pump while the runner list is still unanswered");
        }
        finally
        {
            runner.ReleaseList([]);
        }
        (await scan.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(0);
        store.ActiveSessionReads.ShouldBe(0, "an empty live list returns before the store read");
    }

    [Test]
    public async Task C1362_List_deadline_throws_on_the_injected_clock()
    {
        var runner = new BlockingSessionRunnerClient();
        var time = new FakeTimeProvider(Start);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = NewRuntime(runner, provider, time);
        using var cts = new CancellationTokenSource();

        var task = runtime.ListLiveSessionsAsync(cts.Token);
        await WaitUntilAsync(() => Volatile.Read(ref runner.ListCalls) == 1);

        time.Advance(TimeSpan.FromMilliseconds(4999));
        task.IsCompleted.ShouldBeFalse("the deadline is 5 s on the injected clock; 4999 ms must not fire it");

        time.Advance(TimeSpan.FromMilliseconds(1));
        await Should.ThrowAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(30)));
        cts.IsCancellationRequested.ShouldBeFalse("the deadline must not cancel the caller's token");
        runner.LastListToken.IsCancellationRequested.ShouldBeTrue("the token handed to the runner carries the deadline");
    }

    [Test]
    public async Task C1362_Snapshot_deadline_reads_as_unavailable()
    {
        var sessionId = Guid.NewGuid();

        // Part one: the deadline alone reads as "unavailable" (null), never as a thrown error.
        var runner = new BlockingSessionRunnerClient();
        var time = new FakeTimeProvider(Start);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = NewRuntime(runner, provider, time);

        var task = runtime.TryGetLiveSnapshotAsync(sessionId, CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref runner.SnapshotCalls) == 1);
        time.Advance(TimeSpan.FromMilliseconds(5000));
        (await task.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeNull();
        runner.LastSnapshotToken.IsCancellationRequested.ShouldBeTrue("the token handed to the runner carries the deadline");

        // Part two: a cancelled caller token rethrows instead of reading as unavailable.
        var runner2 = new BlockingSessionRunnerClient();
        var time2 = new FakeTimeProvider(Start);
        await using var provider2 = new ServiceCollection().BuildServiceProvider();
        var runtime2 = NewRuntime(runner2, provider2, time2);
        using var cts = new CancellationTokenSource();

        var t2 = runtime2.TryGetLiveSnapshotAsync(sessionId, cts.Token);
        await WaitUntilAsync(() => Volatile.Read(ref runner2.SnapshotCalls) == 1);
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => t2.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    /// <summary>
    /// CARD-1679 D-2 (W1): a session bound to another runner reads live or unknown from that runner's
    /// phone-home inventory alone. The local runner's List cannot name it, so a local List that is
    /// canceled, refused or past its deadline must neither be called nor fail the answer.
    /// </summary>
    [Test]
    [Arguments("canceled")]
    [Arguments("http")]
    [Arguments("deadline")]
    public async Task C1679_Remote_bound_liveness_ignores_a_failing_local_list(string fault)
    {
        var live = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        var absent = Guid.NewGuid();
        var runner = new BlockingSessionRunnerClient();
        Fault(runner, fault);
        var time = new FakeTimeProvider(Start);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = NewRuntime(runner, provider, time, new RemoteInventoryDirectory([live], [unknown]));

        (await AnswerAsync(() => runtime.IsLiveOrUnknownAsync(Bound(live, RemoteRunner), CancellationToken.None), runner, time))
            .ShouldBeTrue("a live server2 session reads live from its inventory");
        (await AnswerAsync(() => runtime.IsLiveOrUnknownAsync(unknown, RemoteRunner, CancellationToken.None), runner, time))
            .ShouldBeTrue("an unknown server2 session is never read as gone");
        (await AnswerAsync(() => runtime.IsLiveOrUnknownAsync(Bound(absent, RemoteRunner), CancellationToken.None), runner, time))
            .ShouldBeFalse("a server2 session its inventory does not name is not live");
        Volatile.Read(ref runner.ListCalls).ShouldBe(0, "no local List for a session bound to another runner");
    }

    /// <summary>CARD-1679 control (CARD-1362 D-3): a locally bound session still fails on a failed local List.</summary>
    [Test]
    [Arguments("canceled", null)]
    [Arguments("http", null)]
    [Arguments("deadline", null)]
    [Arguments("canceled", PhoneHomeProtocol.LocalRunnerId)]
    [Arguments("deadline", PhoneHomeProtocol.LocalRunnerId)]
    public async Task C1679_Local_bound_liveness_still_propagates_a_list_failure(string fault, string? runnerId)
    {
        var live = Guid.NewGuid();
        var runner = new BlockingSessionRunnerClient();
        Fault(runner, fault);
        var time = new FakeTimeProvider(Start);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = NewRuntime(runner, provider, time, new RemoteInventoryDirectory([live], []));

        var failure = await Should.ThrowAsync<Exception>(
            () => AnswerAsync(() => runtime.IsLiveOrUnknownAsync(Bound(live, runnerId), CancellationToken.None), runner, time));
        if (fault == "http")
            failure.ShouldBeOfType<HttpRequestException>();
        else
            failure.ShouldBeAssignableTo<OperationCanceledException>();
        Volatile.Read(ref runner.ListCalls).ShouldBe(1);
    }

    /// <summary>
    /// CARD-1688 (mutants A17/A18): a session-id caller (the resume guard, pool release, orchestrator
    /// liveness) passes the local runner id or none, and is answered from the local List. The remote
    /// inventory never names a local session, so answering from it reads a running local session as gone.
    /// </summary>
    [Test]
    [Arguments(null)]
    [Arguments(PhoneHomeProtocol.LocalRunnerId)]
    public async Task C1679_Session_id_liveness_on_the_local_runner_reads_the_local_list(string? runnerId)
    {
        var live = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var runner = new BlockingSessionRunnerClient();
        runner.ReleaseList([new SessionRunnerSessionDto(live, 4242, Start.UtcDateTime, "Running", null, AgentExitReason.Unknown, 0)]);
        var time = new FakeTimeProvider(Start);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = NewRuntime(runner, provider, time, new RemoteInventoryDirectory([Guid.NewGuid()], []));

        (await runtime.IsLiveOrUnknownAsync(live, runnerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)))
            .ShouldBeTrue("a running local session the remote inventory does not name is live");
        Volatile.Read(ref runner.ListCalls).ShouldBe(1, "a local session is answered by the local List");
        (await runtime.IsLiveOrUnknownAsync(gone, runnerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)))
            .ShouldBeFalse("a local session neither the List nor the inventory names is gone");
    }

    /// <summary>
    /// CARD-1688 (mutant A21), the session-id twin of the control above (CARD-1362 D-3): a failed
    /// local List, the deadline included, propagates to a session-id caller and never reads as gone.
    /// </summary>
    [Test]
    [Arguments("canceled", null)]
    [Arguments("http", null)]
    [Arguments("deadline", null)]
    [Arguments("canceled", PhoneHomeProtocol.LocalRunnerId)]
    [Arguments("deadline", PhoneHomeProtocol.LocalRunnerId)]
    public async Task C1679_Session_id_liveness_on_the_local_runner_propagates_a_list_failure(string fault, string? runnerId)
    {
        var live = Guid.NewGuid();
        var runner = new BlockingSessionRunnerClient();
        Fault(runner, fault);
        var time = new FakeTimeProvider(Start);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = NewRuntime(runner, provider, time, new RemoteInventoryDirectory([live], []));

        var failure = await Should.ThrowAsync<Exception>(
            () => AnswerAsync(() => runtime.IsLiveOrUnknownAsync(live, runnerId, CancellationToken.None), runner, time));
        if (fault == "http")
            failure.ShouldBeOfType<HttpRequestException>();
        else
            failure.ShouldBeAssignableTo<OperationCanceledException>();
        Volatile.Read(ref runner.ListCalls).ShouldBe(1);
    }

    private const string RemoteRunner = "server2";

    private static AgentSession Bound(Guid id, string? runnerId) =>
        new() { Id = id, RunnerId = runnerId, Status = SessionStatus.Running };

    private static void Fault(BlockingSessionRunnerClient runner, string fault)
    {
        if (fault == "canceled")
            runner.FaultAll(new TaskCanceledException("C1679 local list canceled"));
        else if (fault == "http")
            runner.FaultAll(new HttpRequestException("C1679 local runner refused"));
        else if (fault != "deadline")
            throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
    }

    /// <summary>A blocked local List is released by advancing the injected clock past the 5 s deadline.</summary>
    private static async Task<bool> AnswerAsync(Func<Task<bool>> ask, BlockingSessionRunnerClient runner, FakeTimeProvider time)
    {
        var calls = Volatile.Read(ref runner.ListCalls);
        var answer = ask();
        await WaitUntilAsync(() => answer.IsCompleted || Volatile.Read(ref runner.ListCalls) > calls);
        if (!answer.IsCompleted)
            time.Advance(TimeSpan.FromMilliseconds(5000));
        return await answer.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class RemoteInventoryDirectory(Guid[] live, Guid[] unknown) : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            throw new NotSupportedException();
        public IReadOnlyList<string> KnownRunnerIds { get; } = [PhoneHomeProtocol.LocalRunnerId, RemoteRunner];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public IReadOnlyCollection<Guid> LiveRemoteSessionIds() => live;
        public IReadOnlyCollection<Guid> UnknownRemoteSessionIds() => unknown;
        public bool RemoteInventoryPending(string? runnerId) => false;
    }

    private static AgentSessionRuntime NewRuntime(
        BlockingSessionRunnerClient runner, ServiceProvider provider, FakeTimeProvider time,
        ISessionRunnerDirectory? directory = null)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-c1362-{Guid.NewGuid():N}");
        return new AgentSessionRuntime(
            runner, new MockEventBus(),
            Options.Create(new AgentSessionSettings { SessionLogPath = Path.Combine(tempRoot, "session-logs") }),
            provider.GetRequiredService<IServiceScopeFactory>(),
            time, NullLogger<AgentSessionRuntime>.Instance, directory: directory);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met within 10 s");
            await Task.Delay(10);
        }
    }
}

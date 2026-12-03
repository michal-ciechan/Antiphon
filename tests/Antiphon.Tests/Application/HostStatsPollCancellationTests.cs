using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class HostStatsPollCancellationTests
{
    private const string RunnerId = "test-runner";
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Test]
    public async Task Live_token_descriptor_cancellation_falls_back_and_recovers()
    {
        using var owner = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();
        var fault = new TaskCanceledException("Descriptor deadline expired.", null, deadline.Token);
        var calls = 0;
        var directory = new PollDirectory(ct =>
        {
            ct.ShouldBe(owner.Token);
            ct.IsCancellationRequested.ShouldBeFalse();
            return ++calls == 1
                ? Task.FromException<RunnerDescriptor?>(fault)
                : Task.FromResult<RunnerDescriptor?>(new(RunnerId, "Recovered runner", null, Now,
                    Available: true, DispatchEligible: true, Stale: false, Capacity: 7, Capabilities: null));
        });
        var (poll, cache, bus, logger) = CreatePoll(directory);
        using var service = poll;

        await Should.NotThrowAsync(() => service.TickOnceAsync(owner.Token).WaitAsync(Watchdog));

        calls.ShouldBe(1);
        var publication = bus.Events.ShouldHaveSingleItem();
        publication.Group.ShouldBe("hosts");
        publication.EventName.ShouldBe("HostStatsUpdated");
        var fallback = publication.Payload.ShouldBeAssignableTo<IReadOnlyList<HostStatsDto>>().ShouldHaveSingleItem();
        fallback.HostId.ShouldBe(RunnerId);
        fallback.DisplayName.ShouldBe(RunnerId);
        fallback.State.ShouldBe("offline");
        fallback.Reason.ShouldBe("unavailable");
        fallback.Antiphon.SeatsDeclared.ShouldBeNull();
        var warning = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ShouldHaveSingleItem();
        warning.Message.ShouldBe($"Host stats descriptor poll fault for {RunnerId}");
        warning.Exception.ShouldBeSameAs(fault);

        await service.TickOnceAsync(owner.Token).WaitAsync(Watchdog);

        calls.ShouldBe(2);
        var recovered = cache.Project().ShouldHaveSingleItem();
        recovered.DisplayName.ShouldBe("Recovered runner");
        recovered.State.ShouldBe("live");
        recovered.Antiphon.SeatsDeclared.ShouldBe(7);
        bus.Events.Count.ShouldBe(2);
    }

    [Test]
    public async Task Owner_cancellation_leaves_the_tick_canceled()
    {
        using var owner = new CancellationTokenSource();
        var directory = new PollDirectory(ct =>
        {
            owner.Cancel();
            return Task.FromCanceled<RunnerDescriptor?>(ct);
        });
        var (poll, cache, bus, logger) = CreatePoll(directory);
        using var service = poll;

        var tick = service.TickOnceAsync(owner.Token);
        var cancellation = await Should.ThrowAsync<OperationCanceledException>(() => tick.WaitAsync(Watchdog));

        tick.IsCanceled.ShouldBeTrue();
        cancellation.CancellationToken.ShouldBe(owner.Token);
        cache.Project().ShouldBeEmpty();
        bus.Events.ShouldBeEmpty();
        logger.Entries.ShouldBeEmpty();
    }

    private static (HostStatsPollService Poll, HostStatsCache Cache, RecordingHostStatsEventBus Bus,
        RecordingLogger<HostStatsPollService> Logger) CreatePoll(PollDirectory directory)
    {
        var time = new FakeTimeProvider(Now);
        var settings = new HostStatsSettings();
        var cache = new HostStatsCache(settings, time);
        var bus = new RecordingHostStatsEventBus();
        var logger = new RecordingLogger<HostStatsPollService>();
        var poll = new HostStatsPollService(directory, cache, new HostStatsPollServiceTests.EmptyCounters(),
            bus, Options.Create(settings), time, logger);
        return (poll, cache, bus, logger);
    }

    private sealed class PollDirectory(Func<CancellationToken, Task<RunnerDescriptor?>> describe)
        : ISessionRunnerDirectory, IRunnerHostPollClient
    {
        public IReadOnlyList<string> KnownRunnerIds => [RunnerId];
        public IRunnerHostPollClient? TryResolveForPolling(string? runnerId) => this;
        public Task<RunnerDescriptor?> DescribeForPollingAsync(string? runnerId, CancellationToken ct) => describe(ct);
        public Task<RunnerHostPollResult<RunnerHostStatsDto>> PollHostStatsAsync(CancellationToken ct) =>
            Task.FromResult(new RunnerHostPollResult<RunnerHostStatsDto>(RunnerHostPollStatus.Received,
                HostStatsCacheTests.Sample(Now)));

        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
        public Task<RunnerHostPollResult<HostLoadHistoryPage>> PollHostHistoryAsync(string? after, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}

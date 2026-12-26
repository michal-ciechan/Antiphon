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

/// <summary>
/// CARD-2126. Host-stats samples are stored only for a matching connection epoch, a received body with At and Current,
/// and a poll that returns before the three-second deadline.
/// </summary>
[Category("Unit")]
[Timeout(10_000)]
public sealed class C2126HostStatsSampleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task matching_epoch_stores_disks_and_the_hold_reads_them()
    {
        var directory = new EpochDirectory();
        var (service, cache, time, pressure, _) = Create(directory);
        directory.Poll = _ => Task.FromResult(Received(DiskSample(time.GetUtcNow())));
        using (service)
            await service.TickOnceAsync();

        directory.ApplyInvocations.ShouldBe(1);
        var row = cache.Project().ShouldHaveSingleItem();
        row.State.ShouldBe("live");
        row.Current!.Disks.Select(disk => disk.Path).ShouldBe(["/", "/tmp", "/work"]);
        pressure.Read(EpochDirectory.RunnerId).ShouldNotBeNull().Hold.ShouldBeTrue();
    }

    [Test]
    public async Task epoch_mismatch_records_nothing()
    {
        var directory = new EpochDirectory { LiveEpoch = 12 };
        var (service, cache, time, _, _) = Create(directory);
        directory.Poll = _ => Task.FromResult(Received(DiskSample(time.GetUtcNow())));
        using (service)
            await service.TickOnceAsync();

        directory.ApplyInvocations.ShouldBe(0);
        cache.Latest(EpochDirectory.RunnerId).ShouldBeNull();
        cache.Project().ShouldHaveSingleItem().State.ShouldBe("offline");
    }

    [Test]
    public async Task three_second_cancel_stays_offline()
    {
        new HostStatsSettings().RequestTimeoutMs.ShouldBe(3000);
        var directory = new EpochDirectory();
        var (service, cache, time, pressure, logger) = Create(directory);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        directory.Poll = ct =>
        {
            var done = new TaskCompletionSource<RunnerHostPollResult<RunnerHostStatsDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => done.TrySetCanceled(ct));
            entered.TrySetResult();
            return done.Task;
        };
        using (service)
        {
            var tick = service.TickOnceAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            time.Advance(TimeSpan.FromMilliseconds(3000));
            await tick.WaitAsync(TimeSpan.FromSeconds(30));
        }

        directory.ApplyInvocations.ShouldBe(1);
        cache.Latest(EpochDirectory.RunnerId).ShouldBeNull();
        cache.Project().ShouldHaveSingleItem().State.ShouldBe("offline");
        pressure.Read(EpochDirectory.RunnerId).ShouldBeNull();
        logger.Entries.ShouldNotContain(entry => entry.Message.Contains("Host stats poll fault"));
    }

    [Test]
    public async Task null_at_does_not_hold()
    {
        var directory = new EpochDirectory();
        var (service, cache, time, pressure, _) = Create(directory);
        var sample = DiskSample(time.GetUtcNow()) with { At = null };
        directory.Poll = _ => Task.FromResult(Received(sample));
        using (service)
            await service.TickOnceAsync();

        directory.ApplyInvocations.ShouldBe(1);
        cache.Latest(EpochDirectory.RunnerId).ShouldBeNull();
        pressure.Read(EpochDirectory.RunnerId).ShouldBeNull();
        cache.Project().ShouldHaveSingleItem().State.ShouldBe("offline");
    }

    private static RunnerHostPollResult<RunnerHostStatsDto> Received(RunnerHostStatsDto sample) =>
        new(RunnerHostPollStatus.Received, sample);

    private static RunnerHostStatsDto DiskSample(DateTimeOffset at)
    {
        var sample = HostStatsCacheTests.Sample(at);
        const long giB = 1L << 30;
        return sample with
        {
            Current = sample.Current! with
            {
                Disks =
                [
                    new RunnerHostDiskDto("/", 10 * giB, 100 * giB),
                    new RunnerHostDiskDto("/tmp", 10 * giB, 100 * giB),
                    new RunnerHostDiskDto("/work", 10 * giB, 100 * giB),
                ],
            },
        };
    }

    private static (HostStatsPollService Service, HostStatsCache Cache, FakeTimeProvider Time, WorkspaceDiskPressure Pressure,
        RecordingLogger<HostStatsPollService> Logger) Create(EpochDirectory directory)
    {
        var time = new FakeTimeProvider(Now);
        var settings = new HostStatsSettings();
        var cache = new HostStatsCache(settings, time);
        var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
        {
            Runners = new Dictionary<string, string> { [EpochDirectory.RunnerId] = "/work" },
        }), time);
        var logger = new RecordingLogger<HostStatsPollService>();
        var service = new HostStatsPollService(directory, cache, new HostStatsPollServiceTests.EmptyCounters(),
            new RecordingHostStatsEventBus(), Options.Create(settings), time, logger);
        return (service, cache, time, pressure, logger);
    }

    private sealed class EpochDirectory : ISessionRunnerDirectory, IRunnerHostPollClient
    {
        public const string RunnerId = "server2";
        public long? ConnectionEpoch { get; set; } = 11;
        public long SlotEpoch { get; set; } = 11;
        public long LiveEpoch { get; set; } = 11;
        public int ApplyInvocations { get; private set; }
        public Func<CancellationToken, Task<RunnerHostPollResult<RunnerHostStatsDto>>> Poll { get; set; } =
            _ => Task.FromResult(new RunnerHostPollResult<RunnerHostStatsDto>(RunnerHostPollStatus.Received, HostStatsCacheTests.Sample()));

        public IReadOnlyList<string> KnownRunnerIds => [RunnerId];
        public IRunnerHostPollClient? TryResolveForPolling(string? runnerId) => this;

        public bool TryApplyHostPollResult(string runnerId, long? epoch, Action apply)
        {
            if (epoch is null || epoch != SlotEpoch || epoch != LiveEpoch)
                return false;
            ApplyInvocations++;
            apply();
            return true;
        }

        public Task<RunnerDescriptor?> DescribeForPollingAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerDescriptor?>(new(RunnerId, RunnerId, "linux", Now, true, true, false, 4,
                new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false)));

        public Task<RunnerHostPollResult<RunnerHostStatsDto>> PollHostStatsAsync(CancellationToken ct) => Poll(ct);
        public Task<RunnerHostPollResult<HostLoadHistoryPage>> PollHostHistoryAsync(string? after, CancellationToken ct) =>
            throw new NotSupportedException();
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => null;
    }
}

using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Antiphon.Tests.TestHelpers;

/// <summary>A host stats sample and a phone-home host with its poll service, for the host stats, disk alert and disk floor tests.</summary>
internal static class HostStatsFixture
{
    internal static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
    internal const int DesktopSeats = 6;

    internal static RunnerHostStatsDto Sample(DateTimeOffset? at = null, double cpu = 42) =>
        new(at ?? Now, 5, 30, 24,
            new RunnerHostCurrentDto(cpu, 2, 3, 4, 50, 50, 100, null, null, [], 10, []),
            new Dictionary<string, RunnerHostWindowRollups>
            {
                ["1m"] = new(new RunnerHostRollupDto(cpu, cpu), null, null),
            }, null);

    internal sealed class EmptyCounters : IHostStatsAntiphonCounters
    {
        public Task<IReadOnlyDictionary<string, HostStatsAntiphonDto>> ReadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, HostStatsAntiphonDto>>(new Dictionary<string, HostStatsAntiphonDto>());
    }

    internal static HostStatsPollService Service(PhoneHomeTestHost host, FakeTimeProvider time,
        HostStatsCache cache, RecordingHostStatsEventBus bus, ILogger<HostStatsPollService>? logger = null) =>
        new(host.Directory, cache, new EmptyCounters(), bus, Options.Create(new HostStatsSettings()),
            time, logger ?? NullLogger<HostStatsPollService>.Instance,
            Options.Create(new DelegationSettings { MaxConcurrentTasks = DesktopSeats }));

    internal static PhoneHomeFrame Reply(PhoneHomeFrame request, RunnerHostStatsDto dto) =>
        new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(dto, PhoneHomeFraming.Json));

    internal static async Task<(PhoneHomeTestHost Host, PhoneHomeScriptedPeer Peer, FakeTimeProvider Time,
        HostStatsCache Cache, RecordingHostStatsEventBus Bus, HostStatsPollService Poll)> SetupAsync(
        ILogger<HostStatsPollService>? logger = null)
    {
        var time = new FakeTimeProvider(Now);
        var host = await PhoneHomeTestHost.StartAsync(clock: time);
        host.Local.HostStats = Sample(cpu: 25);
        var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
            ? Reply(frame, Sample(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), 42))
            : null;
        var cache = new HostStatsCache(new HostStatsSettings(), time);
        var bus = new RecordingHostStatsEventBus();
        return (host, peer, time, cache, bus, Service(host, time, cache, bus, logger));
    }
}

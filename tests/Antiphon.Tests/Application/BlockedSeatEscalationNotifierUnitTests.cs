using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="BlockedSeatEscalationNotifier"/> over an in-memory <see cref="IBlockedTaskNotifierStore"/> (CARD-1729
/// Phase 9; the notifier shares BlockedTaskNotifier's reads): the sweep stops before the next read when the wake or
/// seat watch is off, when no channel has the digest, when no seat snapshot has a host and when no task is Blocked,
/// so it never reaches attention or the channels. BlockedSeatEscalationNotifierTests covers the pages on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class BlockedSeatEscalationNotifierUnitTests
{
    [Test]
    public async Task Each_empty_input_stops_the_sweep_before_the_next_read()
    {
        var wakeOff = new FakeStore([Guid.NewGuid()], [BlockedTask()]);
        await Notifier(wakeOff, Hosted(), wake: false).SweepAsync(default);
        wakeOff.Reads.ShouldBeEmpty();

        var watchOff = new FakeStore([Guid.NewGuid()], [BlockedTask()]);
        await Notifier(watchOff, Hosted(), seatWatch: false).SweepAsync(default);
        watchOff.Reads.ShouldBeEmpty();

        var noChannels = new FakeStore([], [BlockedTask()]);
        await Notifier(noChannels, Hosted()).SweepAsync(default);
        noChannels.Reads.ShouldBe(["channels"]);

        var noHosts = new FakeStore([Guid.NewGuid()], [BlockedTask()]);
        await Notifier(noHosts, new SeatOccupancyState()).SweepAsync(default);
        noHosts.Reads.ShouldBe(["channels"]);

        var noBlocked = new FakeStore([Guid.NewGuid()], []);
        await Notifier(noBlocked, Hosted()).SweepAsync(default);
        noBlocked.Reads.ShouldBe(["channels", "blocked"]);
        noBlocked.Added.ShouldBeEmpty();
    }

    private static BlockedSeatEscalationNotifier Notifier(
        FakeStore store, SeatOccupancyState seats, bool wake = true, bool seatWatch = true) =>
        new(store, work: null!, attention: null!, channels: null!,
            Options.Create(new DigestSettings { WakeOnBlocked = wake }), seats,
            Options.Create(new AttentionSettings { SeatWatchEnabled = seatWatch }),
            new FakeTimeProvider(), NullLogger<BlockedSeatEscalationNotifier>.Instance);

    private static SeatOccupancyState Hosted()
    {
        var seats = new SeatOccupancyState();
        seats.Publish(new SeatOccupancySnapshot(DateTime.UtcNow, [new HostOccupancyObservation(
            "server2", "runner", "listed", null, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null, [])]));
        return seats;
    }

    private static AgentTask BlockedTask() => new() { Id = Guid.NewGuid(), Status = AgentTaskStatus.Blocked };

    private sealed class FakeStore(List<Guid> channels, List<AgentTask> blocked) : IBlockedTaskNotifierStore
    {
        public List<string> Reads { get; } = [];
        public List<AgentTaskEvent> Added { get; } = [];

        public Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct)
        {
            Reads.Add("channels");
            return Task.FromResult(channels.ToList());
        }

        public Task<List<AgentTask>> ListBlockedTasksAsync(CancellationToken ct)
        {
            Reads.Add("blocked");
            return Task.FromResult(blocked.ToList());
        }

        public Task<List<AgentTaskEvent>> ListEventsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct)
        {
            Reads.Add("events");
            return Task.FromResult(new List<AgentTaskEvent>());
        }

        public void AddEvent(AgentTaskEvent taskEvent) => Added.Add(taskEvent);
    }
}

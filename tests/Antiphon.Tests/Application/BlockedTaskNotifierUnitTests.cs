using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="BlockedTaskNotifier"/> over an in-memory <see cref="IBlockedTaskNotifierStore"/> (CARD-1729 Phase 9): the
/// sweep stops before the next read when pings are off, when no channel has the digest, and when no task is Blocked,
/// so it never reaches attention or the channels. BlockedTaskNotifierTests covers the pings on PostgreSQL and
/// Phase9BlockedTaskNotifierStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class BlockedTaskNotifierUnitTests
{
    [Test]
    public async Task Each_empty_read_stops_the_sweep_before_the_next()
    {
        var off = new FakeStore([Guid.NewGuid()], [BlockedTask()]);
        await Notifier(off, wake: false).SweepAsync(default);
        off.Reads.ShouldBeEmpty();

        var noChannels = new FakeStore([], [BlockedTask()]);
        await Notifier(noChannels).SweepAsync(default);
        noChannels.Reads.ShouldBe(["channels"]);

        var noBlocked = new FakeStore([Guid.NewGuid()], []);
        await Notifier(noBlocked).SweepAsync(default);
        noBlocked.Reads.ShouldBe(["channels", "blocked"]);
        noBlocked.Added.ShouldBeEmpty();
    }

    private static BlockedTaskNotifier Notifier(FakeStore store, bool wake = true) =>
        new(store, work: null!, attention: null!, channels: null!, Options.Create(new DigestSettings { WakeOnBlocked = wake }),
            new FakeTimeProvider(), NullLogger<BlockedTaskNotifier>.Instance);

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

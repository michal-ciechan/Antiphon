using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AwayDigestNotifier"/> over an in-memory <see cref="IAwayDigestNotifierStore"/> (CARD-1729 Phase 9): no
/// digest channel answers <c>no_digest_channel</c> for the asked channel, and a channel already stamped after the last
/// send time is <c>not_due</c> without computing or saving. AwayDigestNotifierTests covers the sends on PostgreSQL and
/// Phase9AwayDigestNotifierStoreTests the query.
/// </summary>
[Category("Unit")]
public sealed class AwayDigestNotifierUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task No_digest_channel_answers_for_the_asked_channel()
    {
        var asked = Guid.NewGuid();
        var store = new FakeStore([]);
        var (work, saves) = Work();

        var results = await Notifier(store, work).SendDueAsync(asked, null, force: false, default);

        results.ShouldBe([new AwayDigestSendResult(asked, false, "no_digest_channel")]);
        store.Asked.ShouldBe([asked]);
        saves().ShouldBe(0);
    }

    [Test]
    public async Task A_channel_stamped_after_the_last_send_time_is_not_due_and_nothing_saves()
    {
        var stamped = Now.UtcDateTime.AddMinutes(-30);
        var channel = new ChatChannel { Id = Guid.NewGuid(), DigestEnabled = true, DigestLastSentAt = stamped };
        var store = new FakeStore([channel]);
        var (work, saves) = Work();

        var results = await Notifier(store, work).SendDueAsync(null, null, force: false, default);

        results.ShouldBe([new AwayDigestSendResult(channel.Id, false, "not_due")]);
        store.Asked.ShouldBe([null]);
        channel.DigestLastSentAt.ShouldBe(stamped);
        saves().ShouldBe(0);
    }

    // The projection and channels are never reached on these paths.
    private static AwayDigestNotifier Notifier(FakeStore store, IUnitOfWork work) =>
        new(store, work, projection: null!, channels: null!,
            Options.Create(new DigestSettings { TimeZone = "UTC", SendTimesLocal = ["08:00"] }),
            new FakeTimeProvider(Now), NullLogger<AwayDigestNotifier>.Instance);

    private static (IUnitOfWork Work, Func<int> Saves) Work()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var saves = 0;
        work.Participate(() => saves++, () => { });
        return (work, () => saves);
    }

    private sealed class FakeStore(List<ChatChannel> channels) : IAwayDigestNotifierStore
    {
        public List<Guid?> Asked { get; } = [];

        public Task<List<ChatChannel>> ListDigestChannelsAsync(Guid? channelId, CancellationToken ct)
        {
            Asked.Add(channelId);
            return Task.FromResult(channels.Where(c => channelId is null || c.Id == channelId).ToList());
        }
    }
}

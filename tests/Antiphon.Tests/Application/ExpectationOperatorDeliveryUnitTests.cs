using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ExpectationOperatorDeliveryUnitTests
{
    [Test]
    public async Task C650_Unanswered_nudge_pages_exact_channel_at_deadline()
    {
        var f = new Fixture();
        await f.MarkDueAsync();
        var sent = await f.PublishAsync();
        sent.ShouldBe(1);
        f.Producer.Sent.Count.ShouldBe(1);
        var reply = f.Producer.Sent.Single();
        reply.Channel.ShouldBe("telegram");
        reply.ConversationId.ShouldBe("c650-operator-" + f.Directive.OperatorChannelId.ToString("N"));
        reply.ReplyHandle.ShouldBeNull();
        reply.Text.ShouldContain(f.Nudge.Id.ToString("D"));
        (await f.ReloadAsync()).OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Published);
    }

    [Test]
    public async Task C650_Unavailable_or_unsafe_recipient_pages_immediately()
    {
        var f = new Fixture();
        await f.MarkDueAsync(ExpectationAttemptState.Refused);
        (await f.PublishAsync()).ShouldBe(1);
        f.Producer.Sent.Single().Text.ShouldContain("Prompt=Refused");
    }

    [Test]
    public async Task C650_Broker_failure_retries_same_frozen_page_after_restart()
    {
        var f = new Fixture();
        await f.MarkDueAsync();
        f.Producer.FailNext = true;
        (await f.PublishAsync()).ShouldBe(0);
        var failed = await f.ReloadAsync();
        failed.OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Due);
        failed.OperatorPageBody.ShouldNotBeNull();
        failed.OperatorNextAttemptAt.ShouldBe(f.Clock.GetUtcNow().UtcDateTime.AddMinutes(1));
        (await f.PublishAsync()).ShouldBe(0);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        f.Producer.FailNext = true;
        (await f.PublishAsync()).ShouldBe(0);
        (await f.ReloadAsync()).OperatorNextAttemptAt.ShouldBe(f.Clock.GetUtcNow().UtcDateTime.AddMinutes(5));
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        f.Producer.FailNext = true;
        (await f.PublishAsync()).ShouldBe(0);
        (await f.ReloadAsync()).OperatorNextAttemptAt.ShouldBe(f.Clock.GetUtcNow().UtcDateTime.AddMinutes(15));
        f.Clock.Advance(TimeSpan.FromMinutes(15));
        (await f.PublishAsync()).ShouldBe(1);
        var accepted = await f.ReloadAsync();
        accepted.OperatorPageBody.ShouldBe(failed.OperatorPageBody);
        accepted.OperatorPageDigest.ShouldBe(failed.OperatorPageDigest);
        accepted.OperatorPublicationOrdinal.ShouldBe(failed.OperatorPublicationOrdinal);
    }

    [Test]
    public async Task C650_Disabled_channel_retains_visible_unsent_debt()
    {
        var f = new Fixture();
        await f.MarkDueAsync();
        f.Channel.Enabled = false;
        (await f.PublishAsync()).ShouldBe(0);
        f.Producer.Sent.ShouldBeEmpty();
        (await f.ReloadAsync()).OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Due);
    }

    [Test]
    public async Task C650_Reminders_are_bounded_and_audited()
    {
        var f = new Fixture();
        await f.MarkDueAsync();
        (await f.PublishAsync()).ShouldBe(1);
        f.Clock.Advance(TimeSpan.FromMinutes(29));
        (await f.PublishAsync()).ShouldBe(0);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        (await f.PublishAsync()).ShouldBe(1);
        f.Producer.Sent.Count.ShouldBe(2);
        f.Producer.Sent[0].Text.ShouldContain(":1]");
        f.Producer.Sent[1].Text.ShouldContain(":2]");
        f.Audit.Snapshot().Count(c => c.Body.Contains("Broker accepted page")).ShouldBe(2);
    }

    private sealed class Fixture
    {
        private const string Digest = "seeded-directive-digest";
        private readonly InMemoryDatabase _database = new();
        private readonly InMemoryRows<ExpectationNudge> _nudges;
        private readonly ExpectationEpisode _episode;

        public ExpectationDirectiveSettings Directive { get; }
        public ChatChannel Channel { get; }
        public ExpectationNudge Nudge { get; }
        public InMemoryRows<CardComment> Audit { get; }
        public ExpectationEscalationTests.FakeProducer Producer { get; } = new();
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

        public Fixture()
        {
            var now = Clock.GetUtcNow().UtcDateTime;
            var channelId = Guid.NewGuid();
            Directive = new()
            {
                Enabled = true, Id = "operator-test", ActiveUntilUtc = now.AddDays(1),
                OperatorChannelId = channelId, BoardId = Guid.NewGuid(), AuditCardId = Guid.NewGuid(),
            };
            Channel = new()
            {
                Id = channelId, Enabled = true, Provider = "telegram",
                ExternalId = "c650-operator-" + channelId.ToString("N"),
            };
            _episode = new ExpectationEpisode
            {
                Id = Guid.NewGuid(), DirectiveId = Directive.Id, ConfigDigest = Digest,
            };
            Nudge = new ExpectationNudge
            {
                Id = Guid.NewGuid(), DirectiveId = Directive.Id, ConfigDigest = Digest,
                CreatedAt = now.AddMinutes(-10), EvidenceSnapshot = "fence three queued tasks",
                EpisodeIdsJson = JsonSerializer.Serialize(new[] { _episode.Id }), AuditCommentId = Guid.NewGuid(),
            };
            _nudges = _database.Table(new InMemoryRows<ExpectationNudge>(n => n.Id), n => n.Id);
            _nudges.Insert(Nudge);
            Audit = _database.Table(new InMemoryRows<CardComment>(c => c.Id), c => c.Id);
            Audit.Insert(new CardComment { Id = Nudge.AuditCommentId, CardId = Directive.AuditCardId, Body = "watchdog audit" });
        }

        public Task MarkDueAsync(ExpectationAttemptState state = ExpectationAttemptState.Confirmed)
        {
            _nudges.Edit(Nudge.Id, n =>
            {
                n.AttemptState = state;
                n.OperatorOutboxState = ExpectationOperatorOutboxState.Due;
                n.OperatorFirstDueAt = Clock.GetUtcNow().UtcDateTime;
                n.OperatorNextAttemptAt = n.OperatorFirstDueAt;
            });
            return Task.CompletedTask;
        }

        public Task<int> PublishAsync()
        {
            var unit = _database.OpenUnitOfWork();
            return new ExpectationOperatorDeliveryService(new Store(this, unit), unit,
                new InMemorySetBasedWriter(_database), Producer, Clock, new ExpectationTimingSettings())
                .PublishDueAsync(Directive, default);
        }

        public Task<ExpectationNudge> ReloadAsync() => Task.FromResult(_nudges.Snapshot().Single());

        // Single-writer cases use a fixed digest and one open episode. The PostgreSQL
        // fixture covers real digest resolution, audit joins and competing claims.
        private sealed class Store : IExpectationOperatorDeliveryStore
        {
            private readonly Fixture _world;
            private readonly List<CardComment> _pending = [];

            public Store(Fixture world, InMemoryUnitOfWork unit)
            {
                _world = world;
                unit.Participate(Flush, _pending.Clear);
            }

            private void Flush()
            {
                foreach (var comment in _pending)
                    _world.Audit.Insert(comment);
                _pending.Clear();
            }

            public Task<string> ResolveDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct) =>
                Task.FromResult(Digest);

            public Task<List<Guid>> ReadDueIdsAsync(string directiveId, string digest, DateTime now, int repeatMinutes, CancellationToken ct) =>
                Task.FromResult(_world._nudges.Snapshot()
                    .Where(n => n.DirectiveId == directiveId && n.ConfigDigest == digest && n.AnsweredAt is null
                        && (n.OperatorOutboxState == ExpectationOperatorOutboxState.Due
                            || n.OperatorOutboxState == ExpectationOperatorOutboxState.Published
                                && n.OperatorPublishedAt <= now.AddMinutes(-repeatMinutes)))
                    .OrderBy(n => n.OperatorNextAttemptAt).ThenBy(n => n.CreatedAt)
                    .Select(n => n.Id).Take(50).ToList());

            public Task<ExpectationOperatorChannel?> FindEnabledChannelAsync(Guid id, CancellationToken ct)
            {
                var channel = _world.Channel;
                return Task.FromResult<ExpectationOperatorChannel?>(channel.Id == id && channel.Enabled
                    ? new(channel.Id, channel.Provider, channel.ExternalId) : null);
            }

            public Task<ExpectationOperatorRoute?> FindRouteAsync(Guid id, CancellationToken ct)
            {
                var channel = _world.Channel;
                return Task.FromResult<ExpectationOperatorRoute?>(channel.Id == id
                    ? new(channel.Enabled, channel.Provider, channel.ExternalId) : null);
            }

            public Task<ExpectationNudge> ReadNudgeAsync(Guid id, CancellationToken ct) =>
                Task.FromResult(_world._nudges.Snapshot().Single(n => n.Id == id));

            public Task<bool> HasOpenEpisodeAsync(Guid[] ids, string digest, CancellationToken ct) =>
                Task.FromResult(ids.Contains(_world._episode.Id) && digest == _world._episode.ConfigDigest
                    && _world._episode.ResolvedAt is null);

            public Task AddAuditAsync(Guid commentId, string checkEventIdsJson, string detail, string author, DateTime at, CancellationToken ct)
            {
                var original = _world.Audit.Snapshot().Single(c => c.Id == commentId);
                _pending.Add(new CardComment
                {
                    Id = Guid.NewGuid(), CardId = original.CardId, Body = detail, Author = author, CreatedAt = at,
                });
                return Task.CompletedTask;
            }

            public async Task AddNudgeAuditAsync(Guid id, string detail, string author, TimeProvider time, CancellationToken ct)
            {
                var nudge = await ReadNudgeAsync(id, ct);
                await AddAuditAsync(nudge.AuditCommentId, nudge.CheckEventIdsJson, detail, author, time.GetUtcNow().UtcDateTime, ct);
            }
        }
    }
}

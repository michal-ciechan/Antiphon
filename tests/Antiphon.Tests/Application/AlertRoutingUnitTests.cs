using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class AlertRoutingUnitTests
{
    [Test]
    public async Task Failed_send_leaves_the_configured_sink_digest_pending()
    {
        var rig = new RoutingFixture(AlertSeverity.Warning, new FailFirstSend());
        var alert = await rig.RouteAsync(AlertSeverity.Warning, "workspace-disk", "Runner disk space is low", "disk");

        (await rig.FlushAsync()).ShouldBe(0);
        (await rig.Store.FindAlertAsync(alert, default)).ShouldNotBeNull().RoutedAt.ShouldBeNull();
        (await rig.FlushAsync()).ShouldBe(1);
        ((FailFirstSend)rig.Producer).Delivered.ShouldHaveSingleItem().ConversationId.ShouldBe(rig.Destination);
        (await rig.FlushAsync()).ShouldBe(0);
        (await rig.Store.FindAlertAsync(alert, default)).ShouldNotBeNull().RoutedAt.ShouldNotBeNull();
    }

    [Test]
    public async Task Burst_collapses_to_one_grouped_digest_and_window_blocks_the_next_send()
    {
        var producer = new FakeAntiphonMessagingClient();
        var rig = new RoutingFixture(AlertSeverity.Warning, producer);

        for (var i = 1; i <= 3; i++)
            await rig.RouteAsync(AlertSeverity.Warning, "supervisor", "Crash: agent supervision", "k1", $"crash-{i}");
        await rig.RouteAsync(AlertSeverity.Error, "launch", "Launch failed", "k2", "boom");
        (await rig.FlushAsync()).ShouldBe(1);

        var reply = producer.SentReplies.ShouldHaveSingleItem();
        reply.ConversationId.ShouldBe(rig.Destination);
        var text = reply.Text!;
        text.ShouldContain("Launch failed");
        text.ShouldContain("Crash: agent supervision ×3");
        text.IndexOf("Launch failed", StringComparison.Ordinal)
            .ShouldBeLessThan(text.IndexOf("Crash", StringComparison.Ordinal));

        await rig.RouteAsync(AlertSeverity.Warning, "supervisor", "Crash: agent supervision", "k1", "crash-4");
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        (await rig.FlushAsync()).ShouldBe(0);
        rig.Clock.Advance(TimeSpan.FromMinutes(4));
        (await rig.FlushAsync()).ShouldBe(1);
        producer.SentReplies.Count.ShouldBe(2);
    }

    [Test]
    public async Task Severity_threshold_filters_per_sink_and_routed_alerts_are_marked()
    {
        var producer = new FakeAntiphonMessagingClient();
        var rig = new RoutingFixture(AlertSeverity.Error, producer);
        await rig.RouteAsync(AlertSeverity.Warning, "reconciler", "Below threshold", "w");
        var error = await rig.RouteAsync(AlertSeverity.Error, "launch", "At threshold", "e");

        (await rig.FlushAsync()).ShouldBe(1);
        var text = producer.SentReplies.ShouldHaveSingleItem().Text!;
        text.ShouldContain("At threshold");
        text.ShouldNotContain("Below threshold");
        var routed = (await rig.Store.FindAlertAsync(error, default)).ShouldNotBeNull();
        routed.RoutedAt.ShouldNotBeNull();
        routed.SuppressedCount.ShouldBe(0);
    }

    private sealed class RoutingFixture
    {
        private readonly ChannelAlertRouter _router;
        private readonly AlertDigestFlusher _flusher;

        public SeededAlertStore Store { get; } = new();
        public MutableTimeProvider Clock { get; } = new();
        public IAntiphonMessagingProducer Producer { get; }
        public string Destination { get; } = "test-alert-sink";

        public RoutingFixture(AlertSeverity minimum, IAntiphonMessagingProducer producer)
        {
            Producer = producer;
            Store.Sinks.Insert(new ChatChannel
            {
                Id = Guid.NewGuid(), Provider = "telegram", ExternalId = Destination,
                Kind = ChatChannelKind.Group, Title = "Alerts", AlertMinSeverity = minimum,
            });
            var throttle = new AlertThrottle();
            var settings = Options.Create(new AlertsSettings { MinMinutesBetweenSends = 5 });
            _router = new ChannelAlertRouter(Store, throttle, settings, NullLogger<ChannelAlertRouter>.Instance);
            _flusher = new AlertDigestFlusher(Store, throttle, producer, settings, Clock,
                NullLogger<AlertDigestFlusher>.Instance);
        }

        public async Task<Guid> RouteAsync(AlertSeverity severity, string source, string title, string key, string? detail = null)
        {
            var alert = new Alert
            {
                Id = Guid.NewGuid(), Severity = severity, Source = source, Title = title,
                CreatedAt = Clock.GetUtcNow().UtcDateTime, DedupKey = key, Detail = detail,
            };
            Store.Alerts.Insert(alert);
            await _router.RouteAsync(alert.Id, default);
            return alert.Id;
        }

        public Task<int> FlushAsync() => _flusher.FlushDueAsync(default);
    }

    private sealed class SeededAlertStore : IChannelAlertStore
    {
        public InMemoryRows<Alert> Alerts { get; } = new(row => row.Id);
        public InMemoryRows<ChatChannel> Sinks { get; } = new(row => row.Id);

        public Task<Alert?> FindAlertAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Alerts.FirstOrDefault(row => row.Id == id));

        public Task<ChatChannel?> FindSinkAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Sinks.FirstOrDefault(row => row.Id == id));

        public Task<Guid[]> ListEligibleSinksAsync(AlertSeverity severity, CancellationToken ct) =>
            Task.FromResult(Sinks.Snapshot().Where(row => severity >= row.AlertMinSeverity)
                .Select(row => row.Id).ToArray());

        public Task<Alert[]> ListPendingDiskAlertsAsync(DateTime cut, string source, string keyPrefix, CancellationToken ct) =>
            Task.FromResult(Alerts.Snapshot().Where(row => row.RoutedAt is null && row.CreatedAt >= cut
                    && row.Severity == AlertSeverity.Critical && row.Source == source
                    && row.DedupKey.StartsWith(keyPrefix, StringComparison.Ordinal))
                .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).Take(128).ToArray());

        public Task StampExemplarAsync(Guid id, int suppressedCount, DateTime? routedAt, CancellationToken ct)
        {
            Alerts.UpdateWhere(row => row.Id == id, row =>
            {
                row.SuppressedCount = suppressedCount;
                if (routedAt is not null)
                    row.RoutedAt = routedAt;
            });
            return Task.CompletedTask;
        }

        public Task StampRecoveredAsync(Guid[] ids, DateTime routedAt, CancellationToken ct)
        {
            Alerts.UpdateWhere(row => ids.Contains(row.Id) && row.RoutedAt is null, row => row.RoutedAt = routedAt);
            return Task.CompletedTask;
        }
    }

    private sealed class FailFirstSend : IAntiphonMessagingProducer
    {
        public List<ChannelReply> Delivered { get; } = [];
        private bool _failed;

        public Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("fixture messaging transport unavailable");
            }
            Delivered.Add(reply);
            return Task.CompletedTask;
        }
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

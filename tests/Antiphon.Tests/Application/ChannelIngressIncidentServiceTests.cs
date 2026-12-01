using Antiphon.Messaging;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ChannelIngressIncidentService"/> over the in-memory incident store. One row and one
/// Critical alert per (topic, partition, offset); a replay writes and raises nothing. The attention projection of the
/// same rows stays Postgres-backed in <see cref="ChannelIngressIncidentTests"/>.
/// </summary>
[Category("Unit")]
public sealed class ChannelIngressIncidentServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task The_first_event_is_one_row_and_one_critical_alert_and_a_replay_is_neither()
    {
        var store = new InMemoryChannelIngressIncidentStore();
        var alerts = new List<AlertRaise>();
        var sut = Service(store, alerts);
        var evt = Event(offset: 42);

        (await sut.PersistAsync(evt, CancellationToken.None)).ShouldBeTrue();
        (await sut.PersistAsync(evt, CancellationToken.None)).ShouldBeFalse();

        var row = store.Incidents.Snapshot().ShouldHaveSingleItem();
        row.Id.ShouldNotBe(Guid.Empty);
        row.Provider.ShouldBe("slack");
        row.ConversationId.ShouldBe("C-1");
        row.OriginalMessageId.ShouldBe("msg-1");
        (row.Topic, row.Partition, row.Offset).ShouldBe(("channels.inbound", 0, 42L));
        row.FirstSeenAt.ShouldBe(new DateTimeOffset(2026, 12, 1, 10, 48, 0, TimeSpan.Zero));
        row.FirstSeenAt.Offset.ShouldBe(TimeSpan.Zero, "stored as UTC");
        row.DetectedAt.ShouldBe(new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero));
        row.Acknowledged.ShouldBeTrue();
        row.AppHostHealth.ShouldBe("fail: timeout");
        row.CreatedAt.ShouldBe(Now.UtcDateTime);

        var alert = alerts.ShouldHaveSingleItem();
        alert.Severity.ShouldBe(AlertSeverity.Critical);
        alert.Source.ShouldBe("ingress");
        alert.DedupKey.ShouldBe("ingress:unconsumed:channels.inbound:0:42");
        alert.Detail.ShouldContain("Acknowledged to the chat.");
    }

    [Test]
    public async Task Another_offset_is_another_incident()
    {
        var store = new InMemoryChannelIngressIncidentStore();
        var alerts = new List<AlertRaise>();
        var sut = Service(store, alerts);

        (await sut.PersistAsync(Event(offset: 1), CancellationToken.None)).ShouldBeTrue();
        (await sut.PersistAsync(Event(offset: 2, acknowledged: false), CancellationToken.None)).ShouldBeTrue();

        store.Incidents.Snapshot().Select(row => row.Offset).ShouldBe([1L, 2L]);
        alerts.Count.ShouldBe(2);
        alerts[1].Detail.ShouldContain("Acknowledgement not yet delivered.");
    }

    private static ChannelIngressIncidentService Service(IChannelIngressIncidentStore store, List<AlertRaise> alerts) =>
        new(store, new RecordingAlerts(alerts), new FakeTimeProvider(Now),
            NullLogger<ChannelIngressIncidentService>.Instance);

    private static InboundUnconsumedEvent Event(long offset, bool acknowledged = true) => new()
    {
        Provider = "slack",
        ConversationId = "C-1",
        OriginalMessageId = "msg-1",
        FirstSeenAt = new DateTimeOffset(2026, 12, 1, 11, 48, 0, TimeSpan.FromHours(1)),
        Topic = "channels.inbound",
        Partition = 0,
        Offset = offset,
        DetectedAt = new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero),
        Acknowledged = acknowledged,
        AppHostHealth = "fail: timeout",
    };

    private sealed class RecordingAlerts(List<AlertRaise> sink) : IAlertService
    {
        public Task RaiseAsync(AlertRaise alert, CancellationToken ct)
        {
            sink.Add(alert);
            return Task.CompletedTask;
        }
    }
}

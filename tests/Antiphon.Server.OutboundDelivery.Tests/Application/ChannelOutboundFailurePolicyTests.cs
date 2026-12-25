using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ChannelOutboundFailurePolicyTests
{
    [Test]
    public Task C519_Loss_is_critical_and_identifiable() => AssertCriticalLossAsync();

    internal static async Task AssertCriticalLossAsync()
    {
        var fixture = new Fixture();
        (await fixture.Recorder.RecordDeliveryAsync(fixture.Delivery,
            ChannelOutboundDeliveryState.Failed, "negative acknowledgement", default)).ShouldBeTrue();

        var incident = fixture.Store.Incidents.ShouldHaveSingleItem();
        incident.Kind.ShouldBe(AgentIncidentKind.ChannelReplyLost);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
        incident.SessionId.ShouldBe(fixture.Delivery.SourceSessionId);
        incident.AgentId.ShouldBe(fixture.Delivery.InboundAgentId);
        incident.Message.ShouldContain(fixture.Store.Member.Id.ToString());
        incident.Message.ShouldContain(fixture.Delivery.Id.ToString());
        var alert = fixture.Store.Alerts.ShouldHaveSingleItem();
        alert.Severity.ShouldBe(AlertSeverity.Critical);
        alert.Detail.ShouldContain(fixture.Store.Member.Id.ToString());
        alert.Detail.ShouldContain(fixture.Delivery.Id.ToString());
        fixture.Store.Member.ChannelReplySettledAt.ShouldNotBeNull();
    }

    [Test]
    public Task C519_Uncertainty_message_does_not_claim_nondelivery() => AssertUncertaintyAsync();

    internal static async Task AssertUncertaintyAsync()
    {
        var fixture = new Fixture();
        fixture.Delivery.State = ChannelOutboundDeliveryState.Publishing;
        (await fixture.Recorder.RecordDeliveryAsync(fixture.Delivery,
            ChannelOutboundDeliveryState.PublishUncertain, "lost acknowledgement", default)).ShouldBeTrue();

        foreach (var message in new[] { fixture.Store.Incidents.ShouldHaveSingleItem().Message,
                     fixture.Store.Alerts.ShouldHaveSingleItem().Detail! })
        {
            message.ShouldContain("acceptance is unknown");
            message.ShouldContain("may have published");
            message.ShouldNotContain("never sent");
            message.ShouldNotContain("no turn");
        }
        fixture.Store.Member.ChannelReplySettledAt.ShouldBeNull();
        (await fixture.Recorder.RecordDeliveryAsync(fixture.Delivery,
            ChannelOutboundDeliveryState.PublishUncertain, "lost acknowledgement", default)).ShouldBeFalse();
        fixture.Store.Alerts.Count.ShouldBe(1);
    }

    private sealed class Fixture
    {
        public ChannelOutboundDelivery Delivery { get; } = new()
        {
            Id = Guid.NewGuid(), InboundAgentId = Guid.NewGuid(), SourceSessionId = Guid.NewGuid(),
            State = ChannelOutboundDeliveryState.Ready, LeaseOwner = Guid.NewGuid(), LeaseUntil = DateTime.MaxValue,
        };

        public StoreFake Store { get; }
        public ChannelOutboundFailureRecorder Recorder { get; }

        public Fixture()
        {
            var unitOfWork = new InMemoryDatabase().OpenUnitOfWork();
            Store = new StoreFake(Delivery, unitOfWork);
            Recorder = new ChannelOutboundFailureRecorder(Store, unitOfWork, TimeProvider.System);
        }
    }

    // Single-writer policy tests. The EF tests own lock, rollback and route coverage.
    private sealed class StoreFake : IChannelOutboundFailureStore
    {
        private readonly ChannelOutboundDelivery _delivery;
        private readonly List<(AgentIncident Incident, Alert Alert)> _pending = [];

        public SessionQueuedMessage Member { get; } = new() { Id = Guid.NewGuid() };
        public List<AgentIncident> Incidents { get; } = [];
        public List<Alert> Alerts { get; } = [];

        public StoreFake(ChannelOutboundDelivery delivery, InMemoryUnitOfWork unitOfWork)
        {
            _delivery = delivery;
            unitOfWork.Participate(() =>
            {
                foreach (var (incident, alert) in _pending)
                {
                    Incidents.Add(incident);
                    Alerts.Add(alert);
                }
                _pending.Clear();
            }, _pending.Clear);
        }

        public Task<ChannelOutboundDelivery> LockDeliveryAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(id == _delivery.Id ? _delivery : throw new InvalidOperationException());

        public Task<List<SessionQueuedMessage>> ReadMembersAsync(Guid deliveryId, CancellationToken ct) =>
            Task.FromResult<List<SessionQueuedMessage>>(deliveryId == _delivery.Id ? [Member] : []);

        public Task<Guid?> FindOwnerAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<Guid?>(id == _delivery.InboundAgentId ? id : null);

        public void AddLoss(AgentIncident incident, Alert alert) => _pending.Add((incident, alert));

        public Task<SessionQueuedMessage?> LockSourceAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ChatChannel>> ReadDestinationsAsync(string[] keys, CancellationToken ct) => throw new NotSupportedException();

        public Task LockDestinationAsync(Guid destinationId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Guid?> FindSessionOwnerAsync(string sessionId, CancellationToken ct) => throw new NotSupportedException();
    }
}

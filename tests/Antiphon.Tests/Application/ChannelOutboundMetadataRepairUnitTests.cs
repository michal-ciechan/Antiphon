using Antiphon.Messaging;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ChannelOutboundMetadataRepairUnitTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Repair_projects_only_the_version_whose_payload_was_read(bool versionChanges)
    {
        var now = new DateTimeOffset(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);
        var database = new InMemoryDatabase();
        var unitOfWork = database.OpenUnitOfWork();
        var rows = database.Table(new InMemoryRows<ChannelOutboundDelivery>(d => d.Id), d => d.Id);
        var delivery = new ChannelOutboundDelivery
        {
            Id = Guid.NewGuid(), Version = 1, State = ChannelOutboundDeliveryState.Published,
            PublishedAt = now.UtcDateTime.AddMinutes(-1)
        };
        rows.Insert(delivery);
        var store = new MetadataStore(rows, unitOfWork);
        var files = new ReplyFiles(() =>
        {
            unitOfWork.InTransaction.ShouldBeFalse();
            if (versionChanges)
                rows.Edit(delivery.Id, current => current.Version++);
        });
        var repair = new ChannelOutboundMetadataRepair(store, unitOfWork, new InMemoryRowLocks(unitOfWork),
            new InMemorySetBasedWriter(database), files, new FakeTimeProvider(now));

        await repair.RepairAsync(delivery.Id, default);

        var current = rows.Snapshot().ShouldHaveSingleItem();
        current.Version.ShouldBe(2);
        current.MetadataAppliedAt.ShouldBe(versionChanges ? (DateTime?)null : now.UtcDateTime);
        store.Preview.ShouldBe(versionChanges ? null : new string('a', 200));
    }

    // Records the projection request. The Postgres store test owns ordering and SQL coverage.
    private sealed class MetadataStore : IChannelOutboundMetadataStore
    {
        private readonly InMemoryRows<ChannelOutboundDelivery> _rows;
        private ChannelOutboundDelivery? _tracked;

        public MetadataStore(InMemoryRows<ChannelOutboundDelivery> rows, InMemoryUnitOfWork unitOfWork)
        {
            _rows = rows;
            unitOfWork.Participate(() => _rows.Update(_tracked!), () => _tracked = null);
        }

        public string? Preview { get; private set; }

        public Task<ChannelOutboundDelivery> ReadAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_rows.Snapshot().Single(d => d.Id == id));

        public async Task<ChannelOutboundDelivery> ReadTrackedAsync(Guid id, CancellationToken ct) =>
            _tracked = await ReadAsync(id, ct);

        public Task UpdatePreviewAsync(ChannelOutboundDelivery delivery, DateTime acceptedAt, string? preview, CancellationToken ct)
        {
            Preview = preview;
            return Task.CompletedTask;
        }
    }

    private sealed class ReplyFiles(Action read) : IChannelOutboundFileStore
    {
        public Task<ChannelReply> ReadReplyAsync(string path, string expectedSha256, CancellationToken ct)
        {
            read();
            return Task.FromResult(new ChannelReply { Channel = "test", Text = new string('a', 201) });
        }

        public Task<ChannelOutboundSnapshot> StageAsync(Guid id, ChannelReply reply, CancellationToken ct,
            string? sourceManifestJson = null) => throw new NotSupportedException();

        public Task<ChannelOutboundSealed> ValidateAndSealAsync(Guid id, string replyPath, string replySha256,
            int maxMessageBytes, CancellationToken ct) => throw new NotSupportedException();
    }
}

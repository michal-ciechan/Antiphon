using Antiphon.Messaging;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Repairs projections of committed acceptance. This service cannot publish.</summary>
public sealed class ChannelOutboundMetadataRepair(IChannelOutboundMetadataStore store, IUnitOfWork unitOfWork,
    IRowLocks rowLocks, ISetBasedWriter writer, IChannelOutboundFileStore files, TimeProvider clock)
{
    public async Task RepairAsync(Guid id, CancellationToken ct)
    {
        unitOfWork.Discard();
        var delivery = await store.ReadAsync(id, ct);
        if (delivery.State != ChannelOutboundDeliveryState.Published || delivery.MetadataAppliedAt != null)
            return;
        var acceptedAt = delivery.PublishedAt
            ?? throw new InvalidDataException("A published delivery has no acceptance time.");
        var reply = await files.ReadReplyAsync(delivery.OutputPath ?? delivery.InputPath,
            delivery.OutputSha256 ?? delivery.InputSha256, ct);
        if (delivery.ConversionOutcome is "Fallback" or "Expired" or "QueueOverflow")
            reply = reply with { Text = ChannelOutboundService.AnnotateFallback(reply.Text, reply.Attachments.Count > 0) };
        IReadOnlyList<ChannelReplyBundleSnapshot> bundles = [];
        if (delivery.CaptureJson is not null)
        {
            var snapshot = await files.TryAdoptAsync(id, delivery.CaptureJson, ct)
                ?? throw new IOException("The accepted delivery snapshot is missing.");
            bundles = snapshot.Bundles;
        }

        // File I/O is complete before the short projection transaction. The conditional
        // channel update is the ordering fence even for two repair owners racing.
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        if (!await rowLocks.LockAsync<ChannelOutboundDelivery>(id, ct))
            throw new InvalidOperationException("Sequence contains no elements.");
        var current = await store.ReadTrackedAsync(id, ct);
        if (current.State != ChannelOutboundDeliveryState.Published || current.MetadataAppliedAt != null
            || current.Version != delivery.Version)
            return;
        var preview = reply.Text is { Length: > 200 } text ? text[..200] : reply.Text;
        await store.UpdatePreviewAsync(delivery, acceptedAt, preview, ct);
        foreach (var bundle in bundles)
        {
            if (!ChannelOutboundDeliveryPump.HasCompleteFrozenSourceAttachments(bundle.Directory, bundle.Manifest, reply.Attachments))
                continue;
            await writer.UpdateAsync<AgentTask>(t => t.Id == bundle.TaskId && t.DeliverableDeliveredAt == null,
                [ColumnValue<AgentTask>.Of(t => t.DeliverableDeliveredAt, (DateTime?)acceptedAt)], ct);
        }
        current.MetadataAppliedAt = clock.GetUtcNow().UtcDateTime;
        current.Version++;
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
    }
}

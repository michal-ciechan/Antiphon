using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Messaging.Service;

public sealed partial class EfInboxReceiptStore
{
    public async Task AdmitSendAsync(string operationId, ChannelReply reply, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var ids = reply.Kind == ChannelReplyKind.Answer && !string.IsNullOrEmpty(reply.ConversationId)
            ? reply.AnsweredMessageIds : [];
        var json = JsonSerializer.Serialize(ids);
        var payload = JsonSerializer.Serialize(reply, MessagingJson.Options);
        var hold = reply.OutboundOperationId == null && ids.Count > 0
            && await db.InboxAnswerReceipts.AnyAsync(r => r.Channel == reply.Channel
                && r.ConversationId == reply.ConversationId && ids.Contains(r.ChannelMessageId), ct);
        var now = DateTimeOffset.UtcNow;
        var state = hold ? OutboundOperationState.Uncertain : OutboundOperationState.Admitted;
        DateTimeOffset? uncertainAt = hold ? now : null;
        // The legacy receipt check belongs to admission. A crash must not turn a legacy hold
        // into permission to send, or an admitted operation into a legacy hold.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "GatewayOutboundOperations"
                ("Id", "Channel", "ConversationId", "AnsweredMessageIdsJson", "StartedAt", "State", "ReplyJson", "UncertainAt")
            VALUES ({operationId}, {reply.Channel}, {reply.ConversationId}, {json}, {now}, {(int)state}, {payload}, {uncertainAt})
            ON CONFLICT ("Id") DO NOTHING
            """, ct);
    }

    public async Task<bool> TryStartSendAsync(string operationId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        return await db.GatewayOutboundOperations
            .Where(o => o.Id == operationId && o.State == OutboundOperationState.Admitted)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.State, OutboundOperationState.Sending), ct) == 1;
    }

    public async Task MarkUncertainAsync(string operationId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var now = DateTimeOffset.UtcNow;
        if (await db.GatewayOutboundOperations
            .Where(o => o.Id == operationId && o.State == OutboundOperationState.Sending)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.State, OutboundOperationState.Uncertain)
                .SetProperty(o => o.UncertainAt, now), ct) == 1)
            logger.LogCritical("Provider send outcome is uncertain for outbound operation {OperationId}", operationId);
    }

    public async Task RejectSendAsync(string operationId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        await db.GatewayOutboundOperations
            .Where(o => o.Id == operationId
                && (o.State == OutboundOperationState.Sending || o.State == OutboundOperationState.Uncertain))
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.State, OutboundOperationState.Rejected), ct);
    }

    public async Task<bool> ConfirmSendAsync(string operationId, SendResult accepted, CancellationToken ct)
    {
        if (!accepted.Ok || string.IsNullOrWhiteSpace(accepted.ChannelMessageId))
            throw new ArgumentException("A native provider message ID is required.", nameof(accepted));
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var changed = await db.GatewayOutboundOperations.Where(o => o.Id == operationId
            && (o.State == OutboundOperationState.Sending || o.State == OutboundOperationState.Uncertain))
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.State, OutboundOperationState.Confirmed)
                .SetProperty(o => o.AcceptedAt, now)
                .SetProperty(o => o.ProviderMessageId, accepted.ChannelMessageId)
                .SetProperty(o => o.ReplyJson, (string?)null), ct);
        var op = await db.GatewayOutboundOperations.AsNoTracking().SingleAsync(o => o.Id == operationId, ct);
        if (changed == 0 && (op.State != OutboundOperationState.Confirmed || op.ProviderMessageId != accepted.ChannelMessageId))
            return false;
        if (changed != 0)
        {
            var ids = JsonSerializer.Deserialize<string[]>(op.AnsweredMessageIdsJson)!;
            await RecordAnswerIdsAsync(db, op.Channel, op.ConversationId, ids, accepted.ChannelMessageId, now, ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }
}

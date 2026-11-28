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
            ON CONFLICT ("Id") DO UPDATE SET "ReplyJson" = excluded."ReplyJson"
            WHERE "GatewayOutboundOperations"."State" = {(int)OutboundOperationState.Uncertain}
              AND "GatewayOutboundOperations"."ReplyJson" IS NULL
            """, ct);
    }

    public async Task<IReadOnlyList<string>> FindRecoverableSendsAsync(string topic, string[] channels, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var prefix = topic + "/";
        var supported = channels.Select(channel => channel.ToLowerInvariant()).ToArray();
        return await db.GatewayOutboundOperations.AsNoTracking()
            .Where(o => o.Id.StartsWith(prefix) && supported.Contains(o.Channel.ToLower())
                && (o.State == OutboundOperationState.Sending || o.State == OutboundOperationState.Admitted))
            .OrderBy(o => o.Id).Select(o => o.Id).Take(16).ToListAsync(ct);
    }

    public async Task<ChannelReply?> TryStartSendAsync(string operationId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        if (await db.GatewayOutboundOperations
            .Where(o => o.Id == operationId && o.State == OutboundOperationState.Admitted && o.ReplyJson != null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.State, OutboundOperationState.Sending)
                .SetProperty(o => o.AttemptGeneration, o => o.AttemptGeneration + 1), ct) == 0)
            return null;
        var payload = await db.GatewayOutboundOperations.Where(o => o.Id == operationId)
            .Select(o => o.ReplyJson).SingleAsync(ct);
        var reply = JsonSerializer.Deserialize<ChannelReply>(payload!, MessagingJson.Options)!;
        var suffix = operationId[(operationId.LastIndexOf('/') + 1)..];
        return Guid.TryParseExact(suffix, "N", out var id) ? reply with { OutboundOperationId = id } : reply;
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

    public Task<bool> ConfirmSendAsync(string operationId, SendResult accepted, CancellationToken ct) =>
        ConfirmSendAsync(operationId, accepted, actor: null, reason: null, ct);

    internal Task<bool> ConfirmSendAsync(ConfirmOperation request, string actor, CancellationToken ct) =>
        ConfirmSendAsync(request.OperationId, SendResult.Sent(request.ProviderMessageId.Trim()), actor,
            request.Reason!.Trim(), ct);

    private async Task<bool> ConfirmSendAsync(string operationId, SendResult accepted, string? actor,
        string? reason, CancellationToken ct)
    {
        if (!accepted.Ok || string.IsNullOrWhiteSpace(accepted.ChannelMessageId))
            throw new ArgumentException("A native provider message ID is required.", nameof(accepted));
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (actor != null && !await TryLockOperatorDecisionAsync(db, operationId, ct))
            return false;
        var now = DateTimeOffset.UtcNow;
        var changed = await db.GatewayOutboundOperations.Where(o => o.Id == operationId
            && (o.State == OutboundOperationState.Uncertain
                || (actor == null && o.State == OutboundOperationState.Sending)))
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.State, OutboundOperationState.Confirmed)
                .SetProperty(o => o.AcceptedAt, now)
                .SetProperty(o => o.ProviderMessageId, accepted.ChannelMessageId)
                .SetProperty(o => o.ReplyJson, (string?)null), ct);
        var op = await db.GatewayOutboundOperations.AsNoTracking().SingleAsync(o => o.Id == operationId, ct);
        if (changed == 0 && (actor != null || op.State != OutboundOperationState.Confirmed
            || op.ProviderMessageId != accepted.ChannelMessageId))
            return false;
        if (changed != 0)
        {
            var ids = JsonSerializer.Deserialize<string[]>(op.AnsweredMessageIdsJson)!;
            await RecordAnswerIdsAsync(db, op.Channel, op.ConversationId, ids, accepted.ChannelMessageId, now, ct);
            if (actor != null)
                await RecordOperatorDecisionAsync(db, operationId, "Confirm", actor, reason!, now,
                    accepted.ChannelMessageId, attemptGeneration: null, ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    internal async Task<bool> RetryVerifiedNoSendAsync(RetryOperation request, string actor, CancellationToken ct)
    {
        if (request.AttemptGeneration is not long generation || generation < 0) return false;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var locked = await TryLockOperatorDecisionAsync(db, request.OperationId, ct);
        var reason = request.Reason!.Trim();
        var recorded = await db.Set<GatewayOutboundOperatorDecision>().AsNoTracking()
            .SingleOrDefaultAsync(d => d.OperationId == request.OperationId
                && d.Decision == "RetryVerifiedNoSend" && d.AttemptGeneration == generation, ct);
        if (recorded is not null) return recorded.Actor == actor && recorded.Reason == reason;
        if (!locked) return false;
        var now = DateTimeOffset.UtcNow;
        var changed = await db.GatewayOutboundOperations.Where(o => o.Id == request.OperationId
            && o.AttemptGeneration == generation && o.ReplyJson != null
            && (o.State == OutboundOperationState.Rejected || o.State == OutboundOperationState.Uncertain))
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.State, OutboundOperationState.Admitted)
                .SetProperty(o => o.RetryRequestedAt, now)
                .SetProperty(o => o.UncertainAt, (DateTimeOffset?)null)
                .SetProperty(o => o.UncertaintyPublishedAt, (DateTimeOffset?)null), ct);
        if (changed == 0) return false;
        await RecordOperatorDecisionAsync(db, request.OperationId, "RetryVerifiedNoSend", actor,
            reason, now, providerMessageId: null, generation, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static Task<int> RecordOperatorDecisionAsync(MessagingDbContext db, string operationId,
        string decision, string actor, string reason, DateTimeOffset now, string? providerMessageId,
        long? attemptGeneration, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "GatewayOutboundOperatorDecisions"
                ("Id", "OperationId", "Decision", "Actor", "Reason", "RecordedAt", "ProviderMessageId", "AttemptGeneration")
            VALUES ({Guid.NewGuid()}, {operationId}, {decision}, {actor}, {reason}, {now}, {providerMessageId}, {attemptGeneration})
            """, ct);
}

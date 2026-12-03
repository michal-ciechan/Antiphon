using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Durable, direct operator publication. Broker acceptance is the Published boundary.</summary>
public sealed class ExpectationOperatorDeliveryService(IExpectationOperatorDeliveryStore store,
    IUnitOfWork unitOfWork, ISetBasedWriter writer,
    IAntiphonMessagingProducer producer, TimeProvider time, ExpectationTimingSettings timing)
{
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromSeconds(30);

    public async Task<int> PublishDueAsync(ExpectationDirectiveSettings directive, CancellationToken ct)
    {
        if (!directive.Enabled || directive.ActiveUntilUtc <= time.GetUtcNow())
            return 0;
        var digest = await store.ResolveDigestAsync(directive, timing, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var ids = await store.ReadDueIdsAsync(directive.Id, digest, now, timing.RepeatMinutes, ct);
        var published = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            if (await PublishOneAsync(directive, id, digest, ct))
                published++;
        }
        return published;
    }

    private async Task<bool> PublishOneAsync(ExpectationDirectiveSettings directive,
        Guid id, string digest, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var channel = await store.FindEnabledChannelAsync(directive.OperatorChannelId, ct);
        if (channel is null || string.IsNullOrWhiteSpace(channel.Provider)
            || string.IsNullOrWhiteSpace(channel.ExternalId))
            return false; // Keep the existing durable debt and expose the config fault in status.

        var token = Guid.NewGuid();
        string? body = null;
        int ordinal = 0;
        await using (var tx = await unitOfWork.BeginAsync(ct, joinExisting: false))
        {
            var nudge = await store.ReadNudgeAsync(id, ct);
            if (nudge.AnsweredAt is not null || nudge.ConfigDigest != digest
                || nudge.OperatorClaimExpiresAt > now
                || (nudge.OperatorOutboxState == ExpectationOperatorOutboxState.Due
                    && nudge.OperatorNextAttemptAt > now))
                return false;
            if (nudge.OperatorPageProvider is not null
                && (nudge.OperatorPageProvider != channel.Provider
                    || nudge.OperatorPageConversationId != channel.ExternalId))
            {
                await writer.UpdateAsync<ExpectationNudge>(n => n.Id == id
                        && n.OperatorOutboxState != ExpectationOperatorOutboxState.Published,
                    [ColumnValue<ExpectationNudge>.Of(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Suppressed)], ct);
                await tx.CommitAsync(ct);
                return false;
            }
            var repeating = nudge.OperatorOutboxState == ExpectationOperatorOutboxState.Published;
            if (repeating && (nudge.OperatorPublishedAt is null
                || nudge.OperatorPublishedAt > now.AddMinutes(-timing.RepeatMinutes)))
                return false;
            var episodeIds = JsonSerializer.Deserialize<Guid[]>(nudge.EpisodeIdsJson) ?? [];
            if (!await store.HasOpenEpisodeAsync(episodeIds, digest, ct))
            {
                await writer.UpdateAsync<ExpectationNudge>(n => n.Id == id
                        && n.OperatorOutboxState != ExpectationOperatorOutboxState.Published,
                    [ColumnValue<ExpectationNudge>.Of(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Suppressed)], ct);
                await tx.CommitAsync(ct);
                return false;
            }

            ordinal = repeating ? nudge.OperatorPublicationOrdinal + 1
                : Math.Max(1, nudge.OperatorPublicationOrdinal);
            body = repeating || nudge.OperatorPageBody is null
                ? PageBody(nudge.Id, ordinal, directive, nudge, now)
                : nudge.OperatorPageBody;
            var rows = await writer.UpdateAsync<ExpectationNudge>(n => n.Id == id
                    && n.AnsweredAt == null && n.ConfigDigest == digest
                    && (n.OperatorClaimExpiresAt == null || n.OperatorClaimExpiresAt <= now)
                    && n.OperatorOutboxState == nudge.OperatorOutboxState,
                [
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Due),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorChannelId, channel.Id),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorPageProvider, channel.Provider),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorPageConversationId, channel.ExternalId),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorPageBody, body),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorPageDigest, ExpectationDirectiveDigest.HashUtf8(body)),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorPublicationOrdinal, ordinal),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorClaimToken, token),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorClaimExpiresAt, now.Add(ClaimLifetime)),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorLastAttemptAt, now),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorAttemptCount, repeating ? 1 : nudge.OperatorAttemptCount + 1),
                ], ct);
            if (rows != 1)
                return false;
            await store.AddAuditAsync(nudge.AuditCommentId, nudge.CheckEventIdsJson,
                $"[expectation-operator:{id:D}:{ordinal}] Claim committed for {channel.Provider}; attempt {nudge.OperatorAttemptCount + 1}.",
                ExpectationLedger.AuditAuthor, now, ct);
            await unitOfWork.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }

        // No database transaction, transcript pull or session lock spans broker I/O.
        var current = await store.ReadNudgeAsync(id, ct);
        var currentChannel = await store.FindRouteAsync(directive.OperatorChannelId, ct);
        var currentEpisodes = JsonSerializer.Deserialize<Guid[]>(current.EpisodeIdsJson) ?? [];
        var stillOpen = await store.HasOpenEpisodeAsync(currentEpisodes, digest, ct);
        if (current.OperatorClaimToken != token || current.AnsweredAt is not null
            || current.ConfigDigest != digest || !directive.Enabled
            || directive.ActiveUntilUtc <= time.GetUtcNow() || !stillOpen
            || currentChannel is not { Enabled: true }
            || currentChannel.Provider != current.OperatorPageProvider
            || currentChannel.ExternalId != current.OperatorPageConversationId)
        {
            await SuppressClaimAsync(id, token, ct);
            return false;
        }
        var accepted = false;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            await producer.SendAsync(new ChannelReply
            {
                Channel = current.OperatorPageProvider!,
                ConversationId = current.OperatorPageConversationId,
                Text = current.OperatorPageBody,
            }, budget.Token);
            accepted = true;
            var publishedAt = time.GetUtcNow().UtcDateTime;
            await using var completion = await unitOfWork.BeginAsync(ct, joinExisting: false);
            var stamped = await writer.UpdateAsync<ExpectationNudge>(n => n.Id == id && n.OperatorClaimToken == token,
                [
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Published),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorPublishedAt, publishedAt),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorClaimToken, (Guid?)null),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorClaimExpiresAt, (DateTime?)null),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorLastError, (string?)null),
                ], ct);
            if (stamped == 1)
                await AuditAsync(id, $"[expectation-operator:{id:D}:{ordinal}] Broker accepted page.", ct);
            await completion.CommitAsync(ct);
            return stamped == 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (accepted)
                return false; // Acceptance may have happened; claim expiry retries the same frozen page.
            var failedAt = time.GetUtcNow().UtcDateTime;
            var count = current.OperatorAttemptCount;
            var delay = count <= 1 ? 1 : count == 2 ? 5 : 15;
            await writer.UpdateAsync<ExpectationNudge>(n => n.Id == id && n.OperatorClaimToken == token,
                [
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorClaimToken, (Guid?)null),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorClaimExpiresAt, (DateTime?)null),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorNextAttemptAt, failedAt.AddMinutes(delay)),
                    ColumnValue<ExpectationNudge>.Of(n => n.OperatorLastError, ex.GetType().Name),
                ], CancellationToken.None);
            await AuditAsync(id, $"[expectation-operator:{id:D}:{ordinal}] Publish failed: {ex.GetType().Name}.",
                CancellationToken.None);
            return false;
        }
    }

    private async Task SuppressClaimAsync(Guid id, Guid token, CancellationToken ct)
    {
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await writer.UpdateAsync<ExpectationNudge>(n => n.Id == id && n.OperatorClaimToken == token,
            [
                ColumnValue<ExpectationNudge>.Of(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Suppressed),
                ColumnValue<ExpectationNudge>.Of(n => n.OperatorClaimToken, (Guid?)null),
                ColumnValue<ExpectationNudge>.Of(n => n.OperatorClaimExpiresAt, (DateTime?)null),
            ], ct);
        await AuditAsync(id, $"[expectation-operator:{id:D}] Unpublished claim suppressed.", ct);
        await tx.CommitAsync(ct);
    }

    private async Task AuditAsync(Guid id, string text, CancellationToken ct)
    {
        await store.AddNudgeAuditAsync(id, text, ExpectationLedger.AuditAuthor, time, ct);
        await unitOfWork.SaveAsync(ct);
    }

    private static string PageBody(Guid id, int ordinal, ExpectationDirectiveSettings directive,
        ExpectationNudge nudge, DateTime now) =>
        $"[expectation-operator:{id:D}:{ordinal}] Directive {directive.Id} has an unanswered watchdog prompt. "
        + $"Created {nudge.CreatedAt:O}; age {(int)(now - nudge.CreatedAt).TotalMinutes} minutes. "
        + $"Prompt={nudge.AttemptState}, receipt={nudge.ReceiptAt?.ToString("O") ?? "none"}, "
        + $"answer={nudge.AnsweredAt?.ToString("O") ?? "none"}. "
        + $"Conditions: {nudge.EvidenceSnapshot}. Audit card {directive.AuditCardId:D}. "
        + $"Inspect GET /api/expectation-watchdog?boardId={directive.BoardId:D}; "
        + "check the caller session and dispatch holds. Do not force recovery without operator evidence.";
}

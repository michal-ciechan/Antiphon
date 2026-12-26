using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    public const int PendingNotePageDefault = 50;
    public const int PendingNotePageMax = 100;
    public const int PendingNotePageMaxBytes = 256 * 1024;
    public const int WithholdReasonMaxLength = 200;

    private async Task<DialogWithhold?> ReadDialogWithholdAsync(
        ISessionMessageQueueStore store, Guid sessionId, bool includeOverflow, CancellationToken ct)
    {
        var session = await store.FindSessionUntrackedAsync(sessionId, ct);
        if (session is null) return null;
        var generation = SessionGeneration.Normalize(session.StartedAt);
        if (await store.ModalEpisodeOpenAsync(sessionId, generation, ct))
            return new DialogWithhold("Remote Control menu blocks input", ConditionalInputOutcomes.ModalBlocked, false);
        if (session.AgentKind != AgentKind.ClaudeCode) return null;
        var (observation, screen) = await _runtime.ObserveDialogScreenAsync(sessionId, ct);
        if (DialogDeliveryAdmission.Describe(observation, sessionId, generation) is { } hold)
            return hold;
        // CARD-2742: Clear permits recovery by Enter. The overflow marker is local to the
        // runner, so read the tail from the very same snapshot before admitting a new body.
        if (includeOverflow && screen is not null && ClaudeScreen.TryReadOverflowedComposer(screen, out _))
            return new DialogWithhold(DialogDeliveryAdmission.ScreenUnknown,
                ConditionalInputOutcomes.ObservationUnknown, true, NewBodyOnly: true);
        return null;
    }

    /// <summary>
    /// Record one durable withhold cycle on notes that have never been typed. The first
    /// observation writes the record. A later observation whose reason differs advances
    /// <see cref="SessionQueuedMessage.WithholdCount"/> and
    /// <see cref="SessionQueuedMessage.LastWithheldAt"/> once and keeps
    /// <see cref="SessionQueuedMessage.FirstWithheldAt"/>. The same reason does not write
    /// again. Does not set <see cref="SessionQueuedMessage.DeliveryAttempts"/>,
    /// <see cref="SessionQueuedMessage.LastDeliveryStartedAt"/>, or
    /// <see cref="SessionQueuedMessage.LastDeliveryBaselineSequence"/>. A real dialog, a
    /// remote-control menu, and a missing snapshot do not call this.
    /// </summary>
    private async Task ChargeDurableWithholdAsync(
        ISessionMessageQueueStore store, Guid sessionId, string reason, CancellationToken ct)
    {
        var now = UtcNow();
        var recorded = reason.Length <= WithholdReasonMaxLength
            ? reason
            : reason[..WithholdReasonMaxLength];
        await store.ChargeDurableWithholdAsync(sessionId, recorded, now, ct);
    }

    /// <summary>
    /// Pending notes for one destination, in sequence order, after <paramref name="since"/>.
    /// Reads only: no flush, no attempt charge, no terminal write.
    /// </summary>
    public async Task<PendingNotePageDto> ListPendingNotesAsync(
        Guid sessionId, long since, int limit, CancellationToken ct)
    {
        if (since < 0) since = 0;
        limit = Math.Clamp(limit <= 0 ? PendingNotePageDefault : limit, 1, PendingNotePageMax);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        if (!await store.SessionExistsUntrackedAsync(sessionId, ct))
            throw new NotFoundException(nameof(AgentSession), sessionId);
        var reason = (await ReadDialogWithholdAsync(store, sessionId, includeOverflow: true, ct))?.Text;
        var rows = await store.ListPendingNotePageAsync(sessionId, since, limit, reason, ct);
        var page = new List<PendingNoteDto>(rows.Count);
        var bytes = 0;
        foreach (var note in rows)
        {
            var size = System.Text.Encoding.UTF8.GetByteCount(note.Body);
            if (page.Count > 0 && bytes + size > PendingNotePageMaxBytes)
                break;
            page.Add(note);
            bytes += size;
        }

        var next = page.Count == 0 ? since : page[^1].Sequence;
        return new PendingNotePageDto(sessionId, since, next, reason is not null, reason, page);
    }
}

using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

// A local refusal before sending Launch. A remote error with the same code cannot skip cleanup.
internal sealed class ResumeStoreChangedException() : ConflictException(
    "The connected runner store does not own this session.", "runner_store_changed");

/// <summary>The original recipient and admission of a canceled launch. Cardless stops have no incident or deadline.</summary>
public sealed record ResumeFence(Guid SessionId, Guid? CardId, DateTime Generation, string RunnerId,
    Guid StoreId, Guid? ReservationId, Guid IntentId, DateTime CreatedAt)
{
    private string Identity =>
        $"{RunnerId}:{StoreId:D}/{Generation.Ticks}/{CardId:D}/{ReservationId?.ToString("D") ?? "none"}";

    internal string RetryMarker => RunnerSlotIntentMarkers.ResumeFence + Identity;
    internal string RecoveryMarker => RunnerSlotIntentMarkers.ResumeRecovery + Identity;
    internal DateTime Deadline => CardId.HasValue ? CreatedAt.AddMinutes(10) : DateTime.MaxValue;

    internal static ResumeFence For(AgentSession session, Guid? reservation, DateTime now) =>
        new(session.Id, session.CardId, SessionGeneration.Normalize(session.StartedAt), session.RunnerId!,
            session.RunnerStoreId!.Value, reservation, Guid.NewGuid(), SessionGeneration.Normalize(now));

    internal static ResumeFence? Parse(Guid id, Guid? sessionId, string? marker, DateTime created)
    {
        if (sessionId is not Guid session || !RunnerSlotIntentMarkers.IsResume(marker)) return null;
        var prefix = marker!.StartsWith(RunnerSlotIntentMarkers.ResumeFence, StringComparison.Ordinal)
            ? RunnerSlotIntentMarkers.ResumeFence : RunnerSlotIntentMarkers.ResumeRecovery;
        // Runner ids may contain colons. Only the typed suffix is delimiter-free.
        var separator = marker.LastIndexOf(':');
        if (separator <= prefix.Length) return null;
        var runner = marker[prefix.Length..separator];
        if (string.IsNullOrWhiteSpace(runner) || runner == PhoneHomeProtocol.LocalRunnerId) return null;
        var fields = marker[(separator + 1)..].Split('/');
        if (fields.Length != 4 || !Guid.TryParse(fields[0], out var store) || store == Guid.Empty
            || !long.TryParse(fields[1], out var ticks) || ticks <= 0 || ticks > DateTime.MaxValue.Ticks
            || ticks % SessionGeneration.MicrosecondTicks != 0
            || !Guid.TryParse(fields[2], out var card) || card == Guid.Empty)
            return null;
        Guid? reservation = Guid.TryParse(fields[3], out var snapshot) ? snapshot : null;
        var fence = new ResumeFence(session, card, new DateTime(ticks, DateTimeKind.Utc), runner, store,
            reservation, id, created);
        return marker == fence.RetryMarker || marker == fence.RecoveryMarker ? fence : null;
    }

    internal bool Matches(AgentSession session) =>
        session.Id == SessionId && session.CardId == CardId && session.StartedAt == Generation
        && session.RunnerId == RunnerId && session.RunnerStoreId == StoreId;

    internal async Task<bool> TryFenceAsync(ISessionRunnerDirectory directory, TimeProvider clock,
        ILogger logger, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var remaining = Deadline - clock.GetUtcNow().UtcDateTime;
        if (remaining <= TimeSpan.Zero) return false;

        // The transport's reply timer does not include the wait for the send gate.
        var limit = TimeSpan.FromSeconds(60);
        using var timeout = new CancellationTokenSource(
            CardId is null ? Timeout.InfiniteTimeSpan : remaining < limit ? remaining : limit, clock);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var confirmed = await directory.Resolve(RunnerId)
                .CancelLaunchGenerationAsync(SessionId, Generation, StoreId, attempt.Token);
            ct.ThrowIfCancellationRequested();
            return confirmed && !timeout.IsCancellationRequested;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Launch fence for session {SessionId} on {RunnerId} remains unconfirmed", SessionId, RunnerId);
            return false;
        }
    }
}

internal static class DirectResumeCancellation
{
    internal const string PendingReason = "Waiting for the session runner to fence the canceled resume generation.";
    internal const string RecoveryReason = "Canceled resume launch fence unconfirmed, operator recovery required.";

    internal static bool IsPending(AgentSession session) =>
        session.Status == SessionStatus.Stopping && session.FailureReason == PendingReason;
}

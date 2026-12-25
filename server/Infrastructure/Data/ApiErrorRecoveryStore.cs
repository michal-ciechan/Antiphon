using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ApiErrorRecoveryStore(AppDbContext db) : IApiErrorRecoveryStore
{
    public void Add(ApiErrorRecovery recovery) => db.ApiErrorRecoveries.Add(recovery);

    public Task ReloadAsync(ApiErrorRecovery recovery, CancellationToken ct) => db.Entry(recovery).ReloadAsync(ct);

    public bool IsUniqueAdoptionConflict(Exception exception)
    {
        if (exception is not DbUpdateException)
            return false;
        var message = exception.InnerException?.Message ?? exception.Message;
        return message.Contains("IX_ApiErrorRecoveries_AgentSessionId_StubSequence", StringComparison.OrdinalIgnoreCase)
            || message.Contains("23505", StringComparison.Ordinal);
    }

    public Task<ApiErrorRecovery?> FindAdoptedAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        db.ApiErrorRecoveries
            .FirstOrDefaultAsync(r => r.AgentSessionId == sessionId && r.StubSequence == stubSequence, ct);

    public Task<ApiErrorRecovery> ReadAdoptedAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        db.ApiErrorRecoveries.SingleAsync(
            r => r.AgentSessionId == sessionId && r.StubSequence == stubSequence, ct);

    public Task<List<ApiErrorRecovery>> LoadOlderUnresolvedAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        db.ApiErrorRecoveries
            .Where(r => r.AgentSessionId == sessionId
                && r.StubSequence < stubSequence
                && r.ResolvedAt == null)
            .ToListAsync(ct);

    public Task<List<ApiErrorStubRow>> LoadRecentStubsAsync(DateTime cutoff, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.IsApiError == true
                && t.Kind == TranscriptKinds.TurnEnd
                && t.CreatedAt >= cutoff)
            .OrderBy(t => t.AgentSessionId)
            .ThenBy(t => t.Sequence)
            .Select(t => new ApiErrorStubRow(
                t.AgentSessionId, t.Sequence, t.Uuid, t.ApiErrorClass, t.ApiErrorStatus, t.Text,
                t.Timestamp, t.CreatedAt))
            .ToListAsync(ct);

    public Task<bool> HasOpenTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t =>
            t.AgentSessionId == sessionId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public Task<List<Guid>> LoadDueIdsAsync(DateTime now, CancellationToken ct) =>
        db.ApiErrorRecoveries.AsNoTracking()
            .Where(r => r.ResolvedAt == null && r.NextAttemptAt != null && r.NextAttemptAt <= now)
            .Select(r => r.Id)
            .ToListAsync(ct);

    public Task<ApiErrorRecovery?> FindRecoveryAsync(Guid recoveryId, CancellationToken ct) =>
        db.ApiErrorRecoveries.FirstOrDefaultAsync(r => r.Id == recoveryId, ct);

    public Task<AgentSession?> LoadSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<TranscriptEntry?> LoadStubAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().FirstOrDefaultAsync(
            t => t.AgentSessionId == sessionId && t.Sequence == stubSequence, ct);

    public Task<bool> HasNewerStubAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().AnyAsync(
            t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.TurnEnd
                && t.IsApiError == true
                && t.Sequence > stubSequence, ct);

    public Task<Guid?> FindOpenTaskIdAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working))
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(ct);

    public async Task<ApiErrorParkWindow> LoadParkWindowAsync(Guid sessionId, CancellationToken ct)
    {
        var healthy = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd && t.IsApiError != true)
            .MaxAsync(t => (long?)t.Sequence, ct) ?? 0;
        var parked = await db.ApiErrorRecoveries.AsNoTracking()
            .Where(r => r.AgentSessionId == sessionId && r.ResolvedReason == ApiErrorRecoveryReasons.TransientParked)
            .MaxAsync(r => (long?)r.StubSequence, ct) ?? 0;
        var floor = Math.Max(healthy, parked);
        var rows = await db.ApiErrorRecoveries.AsNoTracking()
            .Where(r => r.AgentSessionId == sessionId && r.StubSequence > floor)
            .OrderBy(r => r.StubSequence)
            .Select(r => new ApiErrorParkRow(r.StubSequence, r.Classification, r.DetectedAt))
            .ToListAsync(ct);
        return new ApiErrorParkWindow(floor, rows);
    }

    public Task<bool> IsQuotaBlockedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.Id == taskId
            && t.Status == AgentTaskStatus.Blocked
            && t.FailureCode == AgentTaskFailureCode.SubscriptionQuotaExceeded, ct);

    public Task<int> CountWallDeathsAsync(Guid sessionId, CancellationToken ct) =>
        db.ApiErrorRecoveries.CountAsync(
            r => r.AgentSessionId == sessionId
                && r.Classification == ApiErrorClassification.Wall
                && r.ResolvedReason != ApiErrorRecoveryReasons.Superseded, ct);

    public Task<ApiErrorWallTask?> FindWallTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working
                    || (t.Status == AgentTaskStatus.Blocked
                        && t.FailureCode == AgentTaskFailureCode.SubscriptionQuotaExceeded)))
            .Select(t => new ApiErrorWallTask(t.Id, t.Status))
            .FirstOrDefaultAsync(ct);

    public Task<bool> IsHoldClearedAsync(Guid holdId, CancellationToken ct) =>
        db.ModelAvailabilityHolds.AsNoTracking().AnyAsync(
            h => h.Id == holdId && h.ClearedAt != null, ct);

    public Task<long> LoadLatestStubSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.ApiErrorRecoveries.AsNoTracking()
            .Where(r => r.AgentSessionId == sessionId)
            .MaxAsync(r => r.StubSequence, ct);

    public Task<ModelAvailabilityHold?> FindHoldAsync(Guid holdId, CancellationToken ct) =>
        db.ModelAvailabilityHolds
            .FirstOrDefaultAsync(h => h.Id == holdId, ct);

    public Task<AgentKind?> LoadSessionKindAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => (AgentKind?)s.AgentKind)
            .FirstOrDefaultAsync(ct);

    public Task<List<Guid>> LoadRulesMessageIdsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.System
                && m.RulesRefreshKey != null)
            .Select(m => m.Id)
            .ToListAsync(ct);

    public Task<List<ApiErrorLaterEntry>> LoadLaterTranscriptAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > stubSequence)
            .OrderBy(t => t.Sequence)
            .Select(t => new ApiErrorLaterEntry(t.Kind, t.Text, t.IsApiError, t.StopReason, t.Sequence))
            .ToListAsync(ct);

    public Task<AgentTaskStatus?> LoadLatestTaskStatusAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => (AgentTaskStatus?)t.Status)
            .FirstOrDefaultAsync(ct);

    public Task<ApiErrorAgentModel?> FindAgentModelAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        return db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => new ApiErrorAgentModel(a.ModelId, a.ModelLevel))
            .FirstOrDefaultAsync(ct);
    }

    public Task<AgentModelLevel?> LoadLatestTaskModelLevelAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => (AgentModelLevel?)t.ModelLevel)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasAdoptionIncidentAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking().AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.ApiErrorTurnDied, ct);

    public Task<bool> HasDeadTimeIncidentAsync(Guid sessionId, string reason, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking().AnyAsync(
            i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.ApiErrorTurnDied
                && i.FailureReason == reason, ct);

    public Task<Guid?> FindAgentIdAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        return db.Agents
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
    }

    public Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().AnyAsync(c => c.AgentId == agentId, ct);

    public async Task<(string? Text, DateTime? Timestamp, DateTime? CreatedAt, string? TimeZoneId)> LoadTurnEndAsync(
        Guid sessionId, long stubSequence, CancellationToken ct)
    {
        var row = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Sequence == stubSequence
                && t.Kind == TranscriptKinds.TurnEnd)
            .Select(t => new { t.Text, t.Timestamp, t.CreatedAt, t.ApiErrorTimeZoneId })
            .FirstOrDefaultAsync(ct);
        return row is null ? (null, null, null, null) : (row.Text, row.Timestamp, row.CreatedAt, row.ApiErrorTimeZoneId);
    }

    public async Task<(string? Text, DateTime? Timestamp, string? TimeZoneId)> LoadSiblingAsync(
        Guid sessionId, string? stubUuid, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(stubUuid))
            return (null, null, null);
        var row = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Uuid == stubUuid
                && t.Kind == TranscriptKinds.AssistantText
                && t.IsApiError == true)
            .OrderBy(t => t.Sequence)
            .Select(t => new { t.Text, t.Timestamp, t.ApiErrorTimeZoneId })
            .FirstOrDefaultAsync(ct);
        return row is null ? (null, null, null) : (row.Text, row.Timestamp, row.ApiErrorTimeZoneId);
    }

    public async Task<Dictionary<(Guid SessionId, string Uuid), string?>> LoadSiblingsAsync(
        IReadOnlyCollection<(Guid SessionId, string? Uuid)> stubs,
        CancellationToken ct)
    {
        var uuids = stubs
            .Where(s => !string.IsNullOrWhiteSpace(s.Uuid))
            .Select(s => s.Uuid!)
            .Distinct()
            .ToList();
        if (uuids.Count == 0)
            return new Dictionary<(Guid, string), string?>();

        var sessionIds = stubs.Select(s => s.SessionId).Distinct().ToList();
        var rows = await db.TranscriptEntries.AsNoTracking()
            .Where(t => sessionIds.Contains(t.AgentSessionId)
                && t.Kind == TranscriptKinds.AssistantText
                && t.IsApiError == true
                && t.Uuid != null
                && uuids.Contains(t.Uuid))
            .Select(t => new { t.AgentSessionId, t.Uuid, t.Text, t.Sequence })
            .ToListAsync(ct);

        return rows
            .GroupBy(t => (t.AgentSessionId, Uuid: t.Uuid!))
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(x => x.Sequence).Select(x => x.Text).FirstOrDefault());
    }
}

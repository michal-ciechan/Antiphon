using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Caching.Memory;

namespace Antiphon.Server.Application.Services;

/// <summary>Provider-owned wake for a Claude caller whose terminal delivery may be withheld indefinitely.</summary>
public sealed class CallerWakeService(
    ICallerWakeStore store, IUnitOfWork unitOfWork, KeepSixShortfall shortfall, TimeProvider clock, IMemoryCache cache)
{
    internal static readonly TimeSpan ReportInterval = TimeSpan.FromMinutes(10);
    /// <summary>CARD-2382. The wake lists only reports settled within this age; older ones stay owed and are counted.</summary>
    internal static readonly TimeSpan ReportHorizon = TimeSpan.FromDays(7);
    private static readonly object ClaimLock = new();
    public sealed record Wake(IReadOnlyList<Guid> ReportTaskIds, int Shortfall, bool Idle = true, int UnlistedReportCount = 0);

    /// <summary>Test seam: runs after the idle observation and before any cooldown is claimed.</summary>
    internal Func<CancellationToken, Task>? ClaimGate { get; set; }

    public async Task<Wake?> PollAsync(Guid agentId, Guid? conversationId, DateTime? generation, string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hash = AgentTaskService.HashToken(token);
        var agent = await store.FindAgentAsync(agentId, ct);
        if (agent is null) return null;
        AgentSession? session = null;
        if (Guid.TryParse(agent.PersistentSessionId, out var standingId))
            session = await store.FindStandingSessionAsync(standingId, hash, ct);

        var standing = session != null;
        if (standing)
        {
            if (!await store.IsStandingOrchestratorAsync(agentId, InstructionBundles.Orchestrator, StandingSpecialistSeatPolicy.Role, ct))
                return null;
        }
        else
        {
            session = await store.FindTaskSessionAsync(agentId, hash, ct);
        }
        if (session is null || session.AgentKind != AgentKind.ClaudeCode || session.Id != conversationId
            || !SessionGeneration.Equal(session.StartedAt, generation)) return null;

        // The claim is bound to this observed turn boundary: any transcript entry after it, a
        // working turn or a new session generation before the claim commits spends nothing.
        var observed = await store.LastSequenceAsync(session.Id, ct);

        // An empty transcript and a restart boundary both look non-working to the queue.
        // A wake needs positive end-of-turn evidence from this process before it spends a claim.
        if (!await store.HasTurnEndAsync(session.Id, session.StartedAt, ct)
            || await store.IsWorkingAsync(session.Id, ct))
            return new([], 0, Idle: false);

        if (ClaimGate is { } gate) await gate(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var reportsKey = (session.Id, "caller-wake-reports");
        var page = Due(reportsKey, now)
            ? await store.ListOwedReportsAsync(now - ReportInterval, now - ReportHorizon, session.Id, ct)
            : new OwedReportPage([], 0);
        List<Guid> reports = [.. page.Ids];
        var reminder = standing && KeepSixShortfall.Accepts(agent, session)
            ? await WithheldReminderAsync(agent, session.Id, now, ct) : null;
        if (reports.Count == 0 && reminder is null) return new([], 0);

        var sessionId = session.Id;
        var started = session.StartedAt;
        await using var claim = await unitOfWork.BeginAsync(ct, joinExisting: false);
        var reportsClaimed = reports.Count > 0 && Claim(reportsKey, now, ReportInterval);
        if (!reportsClaimed) reports.Clear();
        var count = 0;
        if (reminder is { } held)
        {
            var (row, fleetShortfall) = held;
            var claimed = await store.ClaimReminderAsync(agent.Id, sessionId, now, ReminderCutoff(now),
                KeepSixReminderText.NoteHeader, row.OutstandingMessageId, row.Revision, observed, ct);
            count = claimed == 1 ? fleetShortfall : 0;
        }
        if (await store.HasTranscriptAfterAsync(sessionId, observed, ct)
            || await store.IsWorkingAsync(sessionId, ct)
            || !await store.IsCurrentSessionAsync(sessionId, started, ct))
        {
            await claim.RollbackAsync(ct);
            if (reportsClaimed) Release(reportsKey, now + ReportInterval);
            return new([], 0, Idle: false);
        }
        await claim.CommitAsync(ct);
        // The remainder count rides only a wake whose report claim won.
        return new(reports, count, UnlistedReportCount: reportsClaimed ? page.Unlisted : 0);
    }

    private static DateTime ReminderCutoff(DateTime now) => now.AddMinutes(-KeepSixShortfall.BackoffMinutes);

    private async Task<(KeepSixOrchestrator Row, int Shortfall)?> WithheldReminderAsync(
        Agent agent, Guid sessionId, DateTime now, CancellationToken ct)
    {
        var row = await store.FindReminderAsync(agent.Id, sessionId, now, ReminderCutoff(now), KeepSixReminderText.NoteHeader, ct);
        if (row is null) return null;
        var counts = await shortfall.ReadAsync([agent], new Dictionary<Guid, KeepSixOrchestrator> { [agent.Id] = row }, ct);
        if (!counts.TryGetValue(agent.Id, out var fleet) || fleet.Shortfall == 0
            || !KeepSixShortfall.GraceElapsed(row, fleet, now)) return null;
        return (row, fleet.Shortfall);
    }

    // A fresh server process may repeat an advisory once. The durable receipt and the
    // caller's authenticated report read remain authoritative across process restarts.
    private bool Due((Guid, string) key, DateTime now) =>
        !cache.TryGetValue(key, out DateTime next) || now >= next;

    private bool Claim((Guid, string) key, DateTime now, TimeSpan interval)
    {
        lock (ClaimLock)
        {
            if (!Due(key, now)) return false;
            cache.Set(key, now + interval, interval);
            return true;
        }
    }

    // Undo only this poll's own claim. Any earlier value was already due, so removal restores it.
    private void Release((Guid, string) key, DateTime claimedUntil)
    {
        lock (ClaimLock)
        {
            if (cache.TryGetValue(key, out DateTime next) && next == claimedUntil) cache.Remove(key);
        }
    }
}

using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="ITranscriptBindingIncidentStore"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class TranscriptBindingIncidentStore(AppDbContext db) : ITranscriptBindingIncidentStore
{
    /// <summary>
    /// The same two-step lookup as <c>SessionOwnerLookup.ResolveOwningAgentIdAsync</c> (kept there for its other
    /// callers): standing owner first, then the newest task row whose agent row still exists, because
    /// <c>AgentTasks.AgentId</c> carries no foreign key and dangles once a delegate agent is deleted.
    /// </summary>
    public async Task<Guid?> ResolveOwningAgentIdAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        var standing = await db.Agents
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
        if (standing is Guid standingId)
            return standingId;

        return await db.AgentTasks
            .Where(t => t.AgentSessionId == sessionId
                && t.AgentId != null
                && db.Agents.Any(a => a.Id == t.AgentId))
            .OrderByDescending(t => t.DispatchedAt ?? t.CreatedAt)
            .Select(t => t.AgentId)
            .FirstOrDefaultAsync(ct);
    }

    public Task<bool> HasChannelBindingAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AnyAsync(c => c.AgentId == agentId, ct);

    public Task<bool> HasStuckIncidentSinceAsync(Guid sessionId, DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .AnyAsync(i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.TranscriptBindStuck
                && i.CreatedAt >= since, ct);

    public string DescribeWriteFailure(Exception exception) =>
        exception is DbUpdateException update
            ? DescribeDbFailure(update)
            : DispatchFailureText.Detail(exception.GetBaseException());

    /// <summary>
    /// The same naming as <c>AgentService.DescribeDbFailure</c> (CARD-0056), which the Application layer can no
    /// longer reach with a persistence exception type: the constraint (or table) and what kind of violation it was,
    /// falling back to the innermost message for a non-Postgres failure.
    /// </summary>
    internal static string DescribeDbFailure(DbUpdateException ex)
    {
        if (ex.InnerException is PostgresException pg)
        {
            var constraint = string.IsNullOrEmpty(pg.ConstraintName) ? pg.TableName : pg.ConstraintName;
            var kind = pg.SqlState switch
            {
                PostgresErrorCodes.UniqueViolation => "duplicate value",
                PostgresErrorCodes.ForeignKeyViolation => "referenced row missing or still referenced",
                PostgresErrorCodes.NotNullViolation => "required value missing",
                PostgresErrorCodes.CheckViolation => "check constraint failed",
                PostgresErrorCodes.SerializationFailure => "serialization failure",
                PostgresErrorCodes.DeadlockDetected => "deadlock",
                _ => $"database error {pg.SqlState}"
            };
            return string.IsNullOrEmpty(constraint) ? kind : $"{kind} on {constraint}";
        }

        return DispatchFailureText.Detail(ex.GetBaseException());
    }
}

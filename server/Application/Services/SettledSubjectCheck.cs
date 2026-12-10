using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Cancels a Dispatched Check whose subject is already settled. The reason names
/// that status. An open sibling attempt leaves the request running.
/// </summary>
internal static class SettledSubjectCheck
{
    internal const string ReasonLead = "checked subject is already settled";

    internal static string ReasonFor(AgentTaskStatus subjectStatus) =>
        ReasonLead + ": " + subjectStatus;

    internal static async Task<bool> TryCancelAsync(
        AppDbContext db, Guid sessionId, DateTime utcNow, CancellationToken ct)
    {
        var check = await db.AgentTasks
            .Where(t => t.AgentSessionId == sessionId
                && t.Status == AgentTaskStatus.Dispatched
                && t.Role == StandingSpecialistSeats.Role)
            .OrderByDescending(t => t.DispatchedAt)
            .FirstOrDefaultAsync(ct);
        if (check is null)
            return false;

        var attempt = await db.SpecialistAttempts
            .Where(a => a.TaskId == check.Id && a.Outcome == null && a.CompletedAt == null)
            .FirstOrDefaultAsync(ct);
        if (attempt is null)
            return false;

        var request = await db.SpecialistRequests.FirstOrDefaultAsync(r => r.Id == attempt.RequestId, ct);
        if (request?.CheckedTaskId is not Guid subjectId)
            return false;

        var subjectStatus = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id == subjectId)
            .Select(t => (AgentTaskStatus?)t.Status)
            .FirstOrDefaultAsync(ct);
        if (subjectStatus is not AgentTaskStatus status || !AgentTaskService.IsSettled(status))
            return false;

        var otherOpen = await db.SpecialistAttempts.AnyAsync(a =>
            a.RequestId == request.Id
            && a.Id != attempt.Id
            && a.Outcome == null
            && a.CompletedAt == null, ct);

        var now = utcNow.Kind == DateTimeKind.Utc ? utcNow : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        check.Status = AgentTaskStatus.Canceled;
        check.CompletedAt = now;
        check.FailureReason = ReasonFor(status);
        check.ConcurrencyToken = Guid.NewGuid();
        attempt.Outcome = SpecialistAttemptOutcome.CallerCanceled;
        attempt.CompletedAt = now;
        if (!otherOpen)
        {
            request.Status = SpecialistRequestStatus.Canceled;
            request.Outcome = SpecialistAttemptOutcome.CallerCanceled;
            request.CompletedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return true;
    }
}

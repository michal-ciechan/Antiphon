using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ScheduledReviewRunStore(AppDbContext db) : IScheduledReviewRunStore
{
    public Task<bool> IsOpenAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.AnyAsync(r => r.Id == runId && (r.Status == ReviewRunStatus.Queued || r.Status == ReviewRunStatus.Running), ct);
}

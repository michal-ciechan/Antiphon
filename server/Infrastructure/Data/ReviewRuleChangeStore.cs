using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary><see cref="IReviewRuleChangeStore"/> over the scope's context.</summary>
public sealed class ReviewRuleChangeStore(AppDbContext db) : ReviewLearnMergeStore(db), IReviewRuleChangeStore
{
    /// <summary>ReviewThreadSync.ExternalFlag: a finding imported from a thread on the code host.</summary>
    private const string ExternalFlag = "external";

    private readonly AppDbContext _db = db;

    public Task<List<ReviewLearnProposal>> NewestAsync(string? repo, int max, CancellationToken ct) =>
        Of(repo).OrderByDescending(p => p.CreatedAt).Take(max).ToListAsync(ct);

    public Task<int> CountAsync(string? repo, CancellationToken ct) => Of(repo).CountAsync(ct);

    private IQueryable<ReviewLearnProposal> Of(string? repo) =>
        _db.ReviewLearnProposals.AsNoTracking().Where(p => repo == null || p.Repo == repo || p.Repos.Contains(repo));

    public Task<ReviewLearnProposal?> FindAsync(Guid id, CancellationToken ct) =>
        _db.ReviewLearnProposals.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<List<ReviewRuleChangeDisputeRow>> DisputesAsync(List<Guid> signalIds, CancellationToken ct) =>
        (from s in _db.ReviewLearnSignals.AsNoTracking()
         where signalIds.Contains(s.Id)
         join f in _db.ReviewFindings on s.FindingId equals f.Id into findings
         from f in findings.DefaultIfEmpty()
         join e in _db.ReviewFindingEvents on s.FindingEventId equals (Guid?)e.Id into events
         from e in events.DefaultIfEmpty()
         orderby s.CreatedAt
         select new ReviewRuleChangeDisputeRow
         {
             SignalId = s.Id, Repo = s.Repo, PrNumber = s.PrNumber, FindingKey = s.FindingKey, Title = f == null ? null : f.Title,
             FindingStatus = f == null ? null : f.Status, Login = s.ActorLogin, DisplayName = e == null ? null : e.ActorDisplayName,
             Text = e == null ? null : e.Text, Instruction = s.Instruction, ThreadUrl = s.SourceUrl, CreatedAt = s.CreatedAt,
         }).ToListAsync(ct);

    public Task<List<ReviewCheckDayRow>> FindingDaysAsync(string? repo, DateTime since, CancellationToken ct) =>
        (from f in _db.ReviewFindings.AsNoTracking()
         join r in _db.ReviewRuns on f.RunId equals r.Id
         where f.CreatedAt >= since && f.CheckId != null && !f.Flags.Contains(ExternalFlag) && !r.DryRun && r.EvalCase == null
             && (repo == null || r.Subject.Repo == repo)
         group f by new { CheckId = f.CheckId!, r.Subject.Repo, Day = f.CreatedAt.Date } into g
         select new ReviewCheckDayRow
         {
             CheckId = g.Key.CheckId, Repo = g.Key.Repo, Day = g.Key.Day, Raised = g.Count(),
             Dismissed = g.Count(f => f.Status == ReviewFindingStatus.Dismissed),
         }).ToListAsync(ct);

    public Task<ReviewLearnProposal?> FindTrackedAsync(Guid id, CancellationToken ct) =>
        _db.ReviewLearnProposals.SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<ReviewGate?> FindTrackedGateAsync(Guid id, CancellationToken ct) => _db.ReviewGates.SingleOrDefaultAsync(g => g.Id == id, ct);

    public Task<List<ReviewLearnProposal>> TrackedInPullRequestAsync(DateTime dismissedSince, int max, CancellationToken ct) =>
        _db.ReviewLearnProposals
            .Where(p => p.PullRequestNumber != null && p.LayerRepo != null
                && (ReviewLearnStatuses.OnTheWay.Contains(p.Status) || (p.Status == ReviewLearnStatuses.Rejected && p.UpdatedAt >= dismissedSince)))
            .OrderBy(p => p.UpdatedAt).Take(max).ToListAsync(ct);
}

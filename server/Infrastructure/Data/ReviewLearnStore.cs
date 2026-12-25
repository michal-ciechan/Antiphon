using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IReviewLearnStore"/> over the scope's context.</summary>
public sealed class ReviewLearnStore(AppDbContext db) : ReviewLearnCaseReadStore(db), IReviewLearnStore
{
    private readonly AppDbContext _db = db;

    public Task<Guid?> FindingRunIdAsync(Guid findingId, CancellationToken ct) =>
        _db.ReviewFindings.AsNoTracking().Where(f => f.Id == findingId).Select(f => (Guid?)f.RunId).FirstOrDefaultAsync(ct);

    public Task<List<ReviewLearnProposal>> ListProposalsAsync(string? name, string? status, Guid? learnRunId, CancellationToken ct)
    {
        var query = _db.ReviewLearnProposals.AsNoTracking();
        if (name is not null)
            query = query.Where(p => p.Repo == name || p.Repos.Contains(name));
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(p => p.Status == status.Trim());
        if (learnRunId is { } runId)
            query = query.Where(p => p.LearnRunId == runId);
        return query.OrderByDescending(p => p.CreatedAt).Take(100).ToListAsync(ct);
    }

    public Task<ReviewLearnProposal?> FindProposalAsync(Guid id, CancellationToken ct) =>
        _db.ReviewLearnProposals.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<List<ReviewLearnSignal>> RecentSignalsAsync(DateTime since, Guid? findingId, string? repo, CancellationToken ct)
    {
        var query = _db.ReviewLearnSignals.AsNoTracking().Where(s => s.CreatedAt >= since);
        if (findingId is { } finding)
            query = query.Where(s => s.FindingId == finding);
        if (repo is not null)
            query = query.Where(s => s.Repo == repo);
        return query.ToListAsync(ct);
    }

    public Task<List<List<Guid>>> ProposalSignalIdsAsync(CancellationToken ct) =>
        _db.ReviewLearnProposals.AsNoTracking().Select(p => p.SignalIds).ToListAsync(ct);

    public Task<Dictionary<Guid, string?>> EventTextsAsync(List<Guid> eventIds, CancellationToken ct) =>
        _db.ReviewFindingEvents.AsNoTracking().Where(e => eventIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Text, ct);

    public Task<List<ReviewLearnProposal>> TrackedPoolAsync(List<string> poolStates, CancellationToken ct) =>
        _db.ReviewLearnProposals.Where(p => poolStates.Contains(p.Status)).ToListAsync(ct);

    public Task<List<ReviewLearnSignal>> SignalsByIdAsync(List<Guid> signalIds, CancellationToken ct) =>
        _db.ReviewLearnSignals.AsNoTracking().Where(s => signalIds.Contains(s.Id)).OrderBy(s => s.CreatedAt).ToListAsync(ct);

    public void AddProposal(ReviewLearnProposal proposal) => _db.ReviewLearnProposals.Add(proposal);

    public void AddGate(ReviewGate gate) => _db.ReviewGates.Add(gate);
}

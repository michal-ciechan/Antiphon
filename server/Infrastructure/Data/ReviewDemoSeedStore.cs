using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9, round (d): <see cref="IReviewDemoSeedStore"/> over the context.</summary>
public sealed class ReviewDemoSeedStore(AppDbContext db) : IReviewDemoSeedStore
{
    public void AddSubject(ReviewSubject subject) => db.ReviewSubjects.Add(subject);

    public void AddRun(ReviewRun run) => db.ReviewRuns.Add(run);
}

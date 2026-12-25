using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): where <c>ReviewDemoSeeder</c> adds its demo runs. The adds are tracked; the seeder saves
/// them through the unit of work.
/// </summary>
public interface IReviewDemoSeedStore
{
    void AddSubject(ReviewSubject subject);

    /// <summary>Adds the run with its iterations, node executions, findings and gates.</summary>
    void AddRun(ReviewRun run);
}

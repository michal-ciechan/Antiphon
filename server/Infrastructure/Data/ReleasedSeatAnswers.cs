using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>The released-seat maintenance probe. The partial index uses the same predicate.</summary>
internal static class ReleasedSeatAnswers
{
    public static IQueryable<Guid> Ids(IQueryable<AgentTask> tasks) =>
        tasks.Where(t => t.ReleasedSeatAnswerId != null && t.ReleasedSeatAnswer != null)
            .OrderBy(t => t.ReleasedSeatAnswerAcceptedAt)
            .ThenBy(t => t.Id)
            .Select(t => t.Id);
}

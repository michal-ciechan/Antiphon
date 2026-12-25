using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public sealed record ReviewTaskTranscriptWork(Guid TaskId, AgentTaskStatus Status, int Attempt,
    ReviewArtifactLocation Location, IReadOnlyList<Guid> SessionIds);

public interface IReviewTaskTranscriptWorkStore
{
    Task<IReadOnlyList<ReviewTaskTranscriptWork>> ReadAsync(Guid? after, int limit,
        DateTime cutoff, bool activeOnly, CancellationToken ct);

    Task NotifyPartialAsync(ReviewTaskTranscriptWork work, string part, CancellationToken ct);
}

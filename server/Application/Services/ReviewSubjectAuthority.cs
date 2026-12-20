using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2526 D-11. Which task a Review's evidence may name as its landing owner. A declared subject
/// (<see cref="AgentTask.ReviewSubjectTaskId"/>, validated at create, immutable) is the only one; otherwise the
/// legacy link rule applies: the Review itself, its follow-up predecessor, or a task on the same non-null card.
/// Settlement, the settlement-repair recheck and the stored-report rebind recheck all ask this.
/// </summary>
public static class ReviewSubjectAuthority
{
    public static bool Authorizes(AgentTask review, AgentTask subject) =>
        review.ReviewSubjectTaskId is { } declared
            ? declared == subject.Id
            : review.Id == subject.Id || review.FollowUpOfTaskId == subject.Id
                || review.CardId is { } card && subject.CardId == card;
}

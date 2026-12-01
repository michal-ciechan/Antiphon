namespace Antiphon.Server.Domain.Enums;

/// <summary>What a <see cref="Entities.Schedule"/> does when it fires (CARD-0057).</summary>
public enum ScheduleKind
{
    /// <summary>Enqueue a prompt onto a standing agent's session.</summary>
    Prompt = 0,

    /// <summary>Move a card, optionally releasing the auto-dispatch hold or spawning.</summary>
    Card = 1,

    /// <summary>
    /// Create an on-demand delegate task, as <c>POST /api/agent-tasks</c> would (GitHub #98). Each fire is a
    /// paid task, so creating one needs <c>acceptSpend</c>.
    /// </summary>
    Delegate = 2,

    /// <summary>
    /// Start a review-engine run (GitHub #69): a PR or a Local commit pair, optionally on a named workflow revision and as a
    /// dry run. Each fire spends model calls, so creating one needs <c>acceptSpend</c>.
    /// </summary>
    ReviewRun = 3,
}

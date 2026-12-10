using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// CARD-2412: a PR conversation comment or a submitted review body that names a summary-only finding, recorded as a reply.
/// This commit is the compiling stub: <see cref="ApplyAsync"/> records nothing and <see cref="AnswerHint"/> returns null.
/// </summary>
public static class ReviewConversationReplies
{
    public static IReadOnlyList<string> Statements(string body)
    {
        _ = body;
        return [];
    }

    public static ReviewStatementBinding? Bind(string statement, IReadOnlyList<ReviewFinding> findings)
    {
        _ = (statement, findings);
        return null;
    }

    public static Task<IReadOnlyDictionary<int, string>> MapAsync(IReadOnlyList<ReviewStatementBinding> ambiguous,
        ReviewReplyIntentSettings settings, DecisionChain? decisions, CancellationToken ct)
    {
        _ = (ambiguous, settings, decisions, ct);
        return Task.FromResult<IReadOnlyDictionary<int, string>>(new Dictionary<int, string>());
    }

    public static Task ApplyAsync(ReviewRun run, IReadOnlyList<ReviewFinding> findings, IReadOnlyList<CodeHostConversationComment> comments,
        IReadOnlyList<CodeHostSubmittedReview> reviews, string? postingLogin, string? pullRequestAuthor, bool pullRequestKnown,
        ReviewReplyIntentSettings settings, DecisionChain? decisions, CompletionChain? completions, DateTime now,
        Action<ReviewFindingEvent> addEvent, Action<ReviewLearnSignal>? addSignal, CancellationToken ct)
    {
        _ = (run, findings, comments, reviews, postingLogin, pullRequestAuthor, pullRequestKnown, settings, decisions, completions, now, addEvent, addSignal, ct);
        return Task.CompletedTask;
    }

    public static string? AnswerHint(IReadOnlyList<ReviewFinding> summaryOnly)
    {
        _ = summaryOnly;
        return null;
    }
}

/// <summary>CARD-2412: one statement bound to the findings it names, or to the candidates a decision must choose among.</summary>
public sealed record ReviewStatementBinding(string Text, IReadOnlyList<ReviewFinding> Findings, bool Ambiguous);

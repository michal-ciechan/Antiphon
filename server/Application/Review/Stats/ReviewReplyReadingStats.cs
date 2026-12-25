using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Stats;

/// <summary>
/// GitHub #388: how one first model did against the reply bar under one list of outcomes. <see cref="Model"/> is null for the replies no
/// model read first (the chain was down or refused).
/// </summary>
/// <param name="OptionSet">The hash of the outcomes offered; null for the built-in list.</param>
/// <param name="Replies">Replies it read, with a bar or without.</param>
/// <param name="Checked">The ones held against a bar; <paramref name="Escalated"/> of them went to the judge.</param>
/// <param name="Judged">The ones the judge answered; it agreed with the first reading on <paramref name="Agreed"/>.</param>
/// <param name="FixedFlipped">Replies first read as fixed that the judge read as something else.</param>
public sealed record ReviewReplyReadingGroupDto(string? OptionSet, string? Provider, string? Model, int Replies, int Checked, int Escalated, int Judged,
    int Agreed, int FixedFlipped)
{
    /// <summary>Asked, and gave no answer: the first reading stood.</summary>
    public int JudgeFailed => Escalated - Judged;

    public double? EscalationRate => Rate(Escalated, Checked);
    public double? AgreementRate => Rate(Agreed, Judged);

    private static double? Rate(int part, int of) => of == 0 ? null : Math.Round((double)part / of, 4);
}

/// <summary>GitHub #388: <c>GET /api/review-stats/replies</c>.</summary>
public sealed record ReviewReplyReadingsDto(DateTime Since, DateTime Until, string? Team, string? Repo, IReadOnlyList<ReviewReplyReadingGroupDto> Groups,
    bool Truncated);

public static class ReviewReplyReadingStats
{
    /// <summary>One row per list of outcomes and first model, the busiest first. Replies a rule read are left out: no model scored them.</summary>
    public static IReadOnlyList<ReviewReplyReadingGroupDto> Groups(IEnumerable<ReviewReplyReadingRow> rows) => rows
        .Select(r => (Row: r, Judgement: ReviewReplyJudgement.Parse(r.JudgementJson)))
        .Where(r => r.Judgement is not null || r.Row.Classifier == ReviewReplyIntents.ModelClassifier)
        .GroupBy(r => (r.Row.OptionSet, Provider: r.Judgement is { } j ? j.First.Provider : r.Row.Provider, Model: r.Judgement is { } k ? k.First.Model : r.Row.Model))
        .Select(g =>
        {
            var held = g.Select(r => r.Judgement).OfType<ReviewReplyJudgement>().ToList();
            var judged = held.Where(j => j.Judge is not null).ToList();
            return new ReviewReplyReadingGroupDto(g.Key.OptionSet, g.Key.Provider, g.Key.Model, g.Count(), held.Count, held.Count(j => j.Escalated), judged.Count,
                judged.Count(j => j.Judge!.Outcome == j.First.Outcome), judged.Count(j => IsFixed(j.First.Intent) && !IsFixed(j.Judge!.Intent)));
        })
        .OrderByDescending(g => g.Replies).ThenBy(g => g.OptionSet, StringComparer.Ordinal).ThenBy(g => g.Model, StringComparer.Ordinal).ToList();

    private static bool IsFixed(ReviewReplyIntent intent) => intent is ReviewReplyIntent.Fixed or ReviewReplyIntent.FixClaimed;
}

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #316: what a reviewer deck seeds as questions (<c>deck.questions</c>): the verified findings, the selected checks no finding
/// answers, both (today's) or none. With none there is no Questions slide and the model's own questions are left out too.
/// </summary>
public static class ReviewDeckQuestions
{
    public const string Findings = "findings";
    public const string Checks = "checks";
    public const string Both = "both";
    public const string None = "none";

    public static readonly IReadOnlyList<string> All = [Findings, Checks, Both, None];

    /// <summary>The mode <paramref name="value"/> names (exact spelling), or null.</summary>
    public static string? Parse(string? value) => All.FirstOrDefault(m => string.Equals(m, value, StringComparison.Ordinal));

    /// <summary>The note on the deck instructions for <paramref name="mode"/>; null for <see cref="Both"/>.</summary>
    public static string? Note(string mode) => mode switch
    {
        Findings => "Only the verified findings are seeded as questions (deck.questions: findings); add no questions about checks no finding raised.",
        Checks => "Only the selected checks no finding answers are seeded as questions (deck.questions: checks).",
        None => "This deck has no Questions slide (deck.questions: none): answer asks and questions as [].",
        _ => null,
    };
}

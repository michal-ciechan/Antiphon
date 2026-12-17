namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #219: one deck kind: its id, label, whether it explains one pull request (<c>pr</c>) or several (<c>multi</c>), its outline (the
/// slides it is made of, in order) and what it is for.
/// </summary>
public sealed record ReviewDeckKind(string Id, string Label, string Scope, IReadOnlyList<string> Outline, string Description);

/// <summary>
/// GitHub #219: the deck kinds. Per pull request: the <c>reviewer</c> deck (GitHub #217), the <c>release</c> (operations) deck and the
/// one-slide <c>summary</c> card; over several pull requests: a <c>linked</c> change (named PRs, or found through a shared ticket key or
/// cross-links in the PR bodies) and a <c>release-range</c> deck (every PR merged between two refs). GitHub #317: per finding, the
/// <c>finding</c> deck (one finding of a run, opened from the finding). Each kind has its own outline and prompt, so its own prompt
/// version (part of the cache key), and resolves <c>deck.kinds.&lt;kind&gt;</c> over <c>deck.generation</c>.
/// </summary>
public static class ReviewDeckKinds
{
    public const string Reviewer = "reviewer";
    public const string Release = "release";
    public const string Summary = "summary";
    public const string Linked = "linked";
    public const string ReleaseRange = "release-range";
    public const string Finding = "finding";

    public const string PrScope = "pr";
    public const string MultiScope = "multi";
    public const string FindingScope = "finding";

    public static readonly IReadOnlyList<ReviewDeckKind> All =
    [
        new(Reviewer, "Reviewer deck", PrScope, ["The change", "Call path", "Read first", "Questions", "Rollout", "Test plan"],
            "What a reviewer reads before the diff: the change, its call paths, where to start, questions linked to file:line, rollout and tests."),
        new(Release, "Release deck", PrScope, ["The change", "Rollout", "Configuration", "Rollback", "Watch after release", "Post-release tests"],
            "What on-call and the release manager need: rollout order, configuration and deployment changes, rollback, what to watch, post-release tests."),
        new(Summary, "Summary card", PrScope, ["Summary card"],
            "One slide, small enough to link from the PR comment with a short text preview."),
        new(Linked, "Linked change", MultiScope, ["The change", "Call path", "Rollout", "Questions", "Test plan"],
            "One change over several pull requests, possibly in several repos: one flow across the repos and each PR's step in the rollout."),
        new(ReleaseRange, "Release over a ref range", MultiScope, ["The release", "Pull requests", "Rollout", "Rollback", "Watch after release"],
            "Every pull request merged between two refs or tags, grouped by area, with each one's risk badge and test status."),
        new(Finding, "Finding deck", FindingScope, ["The finding", "Call path", "Evidence", "What verify checked", "Questions"],
            "One finding explained: the claim, the path to the line now and with the fix, the evidence hunks, what verify checked and the question for the author."),
    ];

    public static ReviewDeckKind? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : All.FirstOrDefault(k => string.Equals(k.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    public static bool IsPerPr(string kind) => Find(kind)?.Scope == PrScope;

    public static bool IsMulti(string kind) => Find(kind)?.Scope == MultiScope;

    /// <summary>GitHub #317: a deck about one finding of a run.</summary>
    public static bool IsFinding(string kind) => Find(kind)?.Scope == FindingScope;

    /// <summary>The per-PR kinds, reviewer first.</summary>
    public static IEnumerable<ReviewDeckKind> PerPr => All.Where(k => k.Scope == PrScope);

    /// <summary>The kind's prompt version, part of its decks' cache key: a change to that kind's prompt marks its decks stale.</summary>
    public static string PromptVersionOf(string kind) => PromptVersionWithBudget(kind, null);

    internal static string PromptVersionWithBudget(string kind, int? diffChars) => kind switch
    {
        Linked or ReleaseRange => ReviewDeckMulti.PromptVersionFor(kind),
        Reviewer or Release or Summary or Finding => ReviewDeckBuilder.PromptVersionFor(kind, diffChars),
        _ => ReviewDeckBuilder.PromptVersion,
    };

    public static string LabelOf(string kind) => Find(kind)?.Label ?? kind;
}

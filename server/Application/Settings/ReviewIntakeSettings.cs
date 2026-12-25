namespace Antiphon.Server.Application.Settings;

/// <summary>
/// The "New review" text box (<c>POST /api/review-runs/resolve</c>), section <c>Review:Intake</c>. A link,
/// a shorthand or a configured local folder is read with no model. Anything else, and the title of a
/// change that has no pull request title, goes to a cheap model through a completion chain.
/// </summary>
public sealed class ReviewIntakeSettings
{
    public const string SectionName = "Review:Intake";

    /// <summary>
    /// The completion chain (<c>Review:Completions:Chains</c>) that reads free text and writes a title.
    /// The engine names models through chains, so this is the model setting: <c>completions-cheap</c>,
    /// the cheapest chain the engine has. With no such chain, intake never calls a model.
    /// </summary>
    public string Chain { get; set; } = ReviewCompletionSettings.DefaultChain;

    /// <summary>One model call is given up after this long; the text is then reported as not read.</summary>
    public int TimeoutSeconds { get; set; } = 45;

    /// <summary>How many of the latest runs (repo, PR number, title, head branch, author) the model is shown.</summary>
    public int RecentRuns { get; set; } = 30;
}

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #295: where a run read a range's diff (<see cref="Execution.ReviewWalk.DiffSourceOf"/>).</summary>
public static class ReviewDiffSources
{
    /// <summary>The pull request's own diff (GitHub <c>pulls/{n}</c>).</summary>
    public const string PullRequest = "pull-request";

    /// <summary>The host's diff of the range (a GitHub compare for a recheck or pinned range, a local repo's <c>git diff</c>).</summary>
    public const string Host = "host";

    /// <summary>GitHub's <c>compare/{base}...{head}</c>, read because the pull request diff was refused as too large.</summary>
    public const string Compare = "compare";

    /// <summary>The server's git mirror (or the repo's configured local path), read because the host refused the diff.</summary>
    public const string Mirror = "mirror";

    /// <summary>Nothing rendered it: the reviewers work from the file list.</summary>
    public const string None = "none";

    /// <summary>A readable note for a source other than the usual one, or null: "from compare (GitHub refused the pull request diff as too large)".</summary>
    public static string? Note(string? source) => source switch
    {
        Compare => "from compare (GitHub refused the pull request diff as too large)",
        Mirror => "from the server's git mirror (the code host refused the diff as too large)",
        None => "none: the code host refused the diff as too large and no git mirror could render it",
        _ => null,
    };
}

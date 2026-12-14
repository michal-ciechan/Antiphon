using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #268: on a later push the reviewer's diff is the change since the last reviewed push, so a review-config check reading
/// it compares a policy with the previous push, not with the policy in effect. The repo layer is read at the base SHA, so a value
/// that only an earlier push of the pull request had never took effect. For groups that run a review-config check this section
/// shows each changed review configuration file against the base, labelled as the change against the effective policy.
/// </summary>
internal static class ReviewConfigBaseline
{
    /// <summary>The most characters of base diff the section holds.</summary>
    internal const int MaxChars = 12_000;

    internal const string Heading = "## Review configuration against the base";

    /// <summary>A check that reviews a change to review configuration itself (the built-in LAYER checks, or a check flagged the same way).</summary>
    internal static bool IsReviewConfig(ReviewCheck check) =>
        string.Equals(check.Category, ReviewLayerReviewChecks.Category, StringComparison.OrdinalIgnoreCase)
        || check.Flags.Contains(ReviewLayerReviewChecks.Category, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The section and the files it shows, or empty when the round reviews the whole change already, no check reviews review
    /// configuration, or no review configuration file changed against the base. A host failure is a warning: the review still runs.
    /// </summary>
    internal static async Task<(string Section, IReadOnlyList<string> Paths)> BuildAsync(ReviewWalk walk, DeltaScope scope,
        IReadOnlyCollection<ReviewCheck> configChecks, CancellationToken ct)
    {
        if (configChecks.Count == 0 || (scope.Range.SinceSha is null && scope.Interdiff is null))
            return ("", []);
        var globs = configChecks.SelectMany(c => c.Triggers.Globs).Distinct(StringComparer.Ordinal).ToList();
        if (globs.Count == 0)
            return ("", []);
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddIncludePatterns(globs);
        try
        {
            var whole = walk.WholeRange;
            var files = await walk.Host.ListChangedFilesAsync(walk.Binding.Target, whole, ct);
            var changed = files.Where(f => matcher.Match(f.Path).HasMatches).OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
            if (changed.Count == 0)
                return ("", []);
            var sections = ReviewDiffAnchors.Sections(await walk.DiffAsync(whole, ct));
            var patches = string.Concat(changed.Select(f => sections.GetValueOrDefault(f.Path)).OfType<string>());
            return (Section(scope, whole.BaseSha, changed, patches), changed.Select(f => f.Path).ToList());
        }
        catch (CodeHostException ex)
        {
            walk.Warnings.Add($"Review configuration against the base: {ex.Message}");
            return ("", []);
        }
    }

    internal static string Section(DeltaScope scope, string baseSha, IReadOnlyList<CodeHostChangedFile> changed, string patches)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine().AppendLine(Heading)
            .Append("The diff above covers ").Append(scope.Description).AppendLine(", not the whole pull request.")
            .Append("The review configuration in effect is the base branch's (").Append(ReviewIntake.Short(baseSha))
            .AppendLine("): a pull request's own policy, guard and check files take effect only once it is merged.")
            .AppendLine("Below is each review configuration file this pull request changes, against the base. Judge a policy or guard change, and name its old value, from these.")
            .AppendLine("A value that existed only on an earlier push of this pull request never took effect, so changing or removing it between pushes is not a loosening.")
            .AppendLine("A file that is new against the base is compared with the layers above it and the defaults.")
            .AppendLine();
        foreach (var file in changed)
            text.AppendLine(ReviewIntake.FileLine(file));
        text.AppendLine();
        text.AppendLine(patches.Length == 0
            ? "(the code host will not render these files' diff against the base)"
            : ReviewDiffWindow.Build(patches, MaxChars).Text.TrimEnd());
        return text.AppendLine().ToString();
    }
}

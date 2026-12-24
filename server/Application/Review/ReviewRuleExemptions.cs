using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #386: a commit that changes rule configuration only: which file, in which commit, and the files it covers when that is known.</summary>
public sealed record ReviewRuleExemption(string Config, string Sha, string? Glob)
{
    /// <summary>The exemption as the fix check says it: <c>exempted by `.editorconfig` in `abc1234`</c>.</summary>
    public string Describe() => $"exempted by `{Config}` in `{ReviewIntake.Short(Sha)}`";
}

/// <summary>
/// GitHub #386: "fixed in abc1234" where the commit changes only the configuration of the rule (<c>.editorconfig</c>, a linter's
/// settings, an analyzer suppression, a check exclusion) and not the flagged file. The defect is still there; the author decided the
/// rule does not apply here. That is a by-design answer, not a fix.
/// </summary>
public static partial class ReviewRuleExemptions
{
    // Files that only say which rules apply where. Build files (a NoWarn in a project file) change more than rules, so they are not here.
    [GeneratedRegex(@"^(?:\.editorconfig|\.gitattributes|\.globalconfig|.+\.(?:globalconfig|ruleset|dotsettings)|stylecop\.json|globalsuppressions\.(?:cs|vb)"
        + @"|\.(?:eslint|prettier|stylelint|semgrep|markdownlint)ignore|\.(?:eslintrc|prettierrc|stylelintrc|markdownlint|markdownlint-cli2|markdownlintrc)(?:\.(?:jsonc?|[cm]?[jt]s|ya?ml|toml))?"
        + @"|(?:eslint|prettier|stylelint)\.config\.[cm]?[jt]s|tslint\.json|biome\.jsonc?"
        + @"|\.flake8|\.?pylintrc|\.?ruff\.toml|\.golangci\.(?:ya?ml|toml|json)|\.rubocop(?:_todo)?\.yml|\.yamllint(?:\.ya?ml)?|\.shellcheckrc|\.hadolint\.ya?ml|\.sqlfluff(?:ignore)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConfigName();

    [GeneratedRegex(@"^\s*\[(?<glob>.+)\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Section();

    /// <summary>Whether <paramref name="path"/> only configures which rules apply (Antiphon's own check settings under <c>.antiphon/review/</c> count).</summary>
    public static bool IsRuleConfig(string path) =>
        path.StartsWith(".antiphon/review/", StringComparison.Ordinal) || ConfigName().IsMatch(path[(path.LastIndexOf('/') + 1)..]);

    /// <summary>
    /// The exemption <paramref name="change"/> gives <paramref name="file"/>: every file it changes is rule configuration, and none is
    /// <paramref name="file"/> itself. Null otherwise, and when the <c>.editorconfig</c> sections it changes are all known and none covers the file.
    /// </summary>
    public static ReviewRuleExemption? Of(AuthorCommitChange change, string file)
    {
        if (file.Length == 0 || change.Sections.Count == 0 || change.Sections.Keys.Any(p => p == file || !IsRuleConfig(p)))
            return null;
        foreach (var path in change.Sections.Keys.Order(StringComparer.Ordinal))
        {
            var folder = path[..(path.LastIndexOf('/') + 1)];
            if (!path.EndsWith(".editorconfig", StringComparison.OrdinalIgnoreCase))
                return new(path, change.Sha, null);
            // An .editorconfig says nothing about files outside its folder.
            if (!file.StartsWith(folder, StringComparison.Ordinal))
                continue;
            var globs = ChangedSections(change, path);
            var covering = globs.FirstOrDefault(g => g is not null && ReviewFileConventionSources.GlobMatches(g, file[folder.Length..], braces: true));
            if (covering is not null || globs.Contains(null))
                return new(path, change.Sha, covering is null ? null : folder + (covering.TrimEnd('/').Contains('/') ? covering.TrimStart('/') : "**/" + covering));
        }

        return null;
    }

    /// <summary>The section headers over the lines <paramref name="change"/> edits; null stands for one the hunk does not show.</summary>
    private static List<string?> ChangedSections(AuthorCommitChange change, string path)
    {
        var globs = new List<string?>();
        foreach (var hunk in change.Hunks(path))
        {
            string? current = null;
            foreach (var row in hunk.Text.Split('\n').Skip(1).Where(r => r.Length > 0 && r[0] is '+' or '-' or ' '))
            {
                var text = row[1..].Trim();
                if (Section().Match(text) is { Success: true } header)
                    current = header.Groups["glob"].Value;
                else if (row[0] != ' ' && text.Length > 0 && text[0] is not ('#' or ';'))
                    globs.Add(current);
            }
        }

        return globs;
    }

    /// <summary>
    /// The exemption a person's claim on <paramref name="finding"/> rests on: a commit they name as the fix, when nothing in
    /// <paramref name="commits"/> changes the finding's file. Null when there is none, so an unrelated configuration change exempts nothing.
    /// </summary>
    internal static ReviewRuleExemption? Claimed(ReviewFinding finding, IReadOnlyList<AuthorCommitChange> commits)
    {
        if (finding.FilePath.Length == 0 || commits.Count == 0 || commits.Any(c => c.Sections.ContainsKey(finding.FilePath)))
            return null;
        return finding.Events
            .Where(e => e.ActorLogin != ReviewWalk.BotLogin
                && (e.Action is ReviewFindingAction.Fixed or ReviewFindingAction.Dispute || e.Intent == ReviewReplyIntent.FixClaimed))
            .OrderByDescending(e => e.CreatedAt).SelectMany(e => ReviewReplyClaims.CitedCommits(e.Text))
            .Select(sha => commits.FirstOrDefault(c => c.Sha.StartsWith(sha, StringComparison.OrdinalIgnoreCase)))
            .OfType<AuthorCommitChange>().Select(c => Of(c, finding.FilePath)).FirstOrDefault(e => e is not null);
    }
}

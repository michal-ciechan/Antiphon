using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #143: instance defaults for which model reviews a check, section <c>Review:Reviewers</c>, so a whole set of
/// imported checks can be routed without editing every file. <see cref="Paths"/> is keyed by a glob over the check's folder
/// (relative to its checks root: <c>.antiphon/review/checks</c>, the instance folder, a source's path or the seeds);
/// <see cref="Categories"/> by category name. Precedence: the check's own <c>model:</c> front matter, then the most specific
/// matching path, then the category, then the severity rule (<c>deep</c> for major or worse, else <c>standard</c>).
/// </summary>
public sealed class ReviewReviewerSettings
{
    public const string SectionName = "Review:Reviewers";

    public Dictionary<string, ReviewModelRouteSettings> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ReviewModelRouteSettings> Paths { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// GitHub #153: the tier (in <c>Review:Agents:Tiers</c>) whose reviewer agent answers a chain-routed group when its completion
    /// chain gives no usable answer (every entry failed or answered with something that is not a <c>review-findings/1</c>
    /// document for the group's checks), for chain routes that name no <see cref="ReviewModelRouteSettings.Fallback"/> of their
    /// own. Null (the default) keeps today's behaviour: the reviewer fails.
    /// </summary>
    public string? ChainFallback { get; set; }
}

/// <summary>One model choice: exactly one of <see cref="Tier"/>, <see cref="Chain"/> or <see cref="Profile"/>.</summary>
public sealed class ReviewModelRouteSettings
{
    /// <summary>
    /// GitHub #153: with <see cref="Chain"/> only, the tier whose reviewer agent answers when the chain gives no usable answer
    /// (over <see cref="ReviewReviewerSettings.ChainFallback"/>).
    /// </summary>
    public string? Fallback { get; set; }

    /// <summary>A tier in <c>Review:Agents:Tiers</c> (default <c>cheap</c>, <c>standard</c>, <c>deep</c>).</summary>
    public string? Tier { get; set; }

    /// <summary>A completion chain in <c>Review:Completions:Chains</c>: the reviewer answers from its pack alone, with no checkout.</summary>
    public string? Chain { get; set; }

    /// <summary>A CLI reviewer profile (<c>claude-code</c>, <c>codex</c>); on the delegation transport it picks the agent kind.</summary>
    public string? Profile { get; set; }
}

/// <summary>
/// GitHub #143: refuses to start with a <c>Review:Reviewers</c> row that names no model or more than one, a tier missing from
/// <c>Review:Agents:Tiers</c>, an unknown or unsafe CLI profile, or an empty path glob; also a <c>Review:Agents:Tiers</c>
/// list with a blank entry. Each problem names its key.
/// </summary>
public sealed class ReviewReviewerSettingsValidator(IOptions<ReviewAgentSettings> agents) : IValidateOptions<ReviewReviewerSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewReviewerSettings options) =>
        ReviewCliProfileValidation.Result(Problems(options, agents.Value));

    public static IReadOnlyList<string> Problems(ReviewReviewerSettings options, ReviewAgentSettings agents)
    {
        var problems = new List<string>();
        if (agents.Tiers is { } tiers && tiers.Any(string.IsNullOrWhiteSpace))
            problems.Add($"{ReviewAgentSettings.SectionName}:Tiers has a blank entry; list tier names, least capable first.");
        // GitHub #153: a chain fallback names a configured tier.
        if (options.ChainFallback is { } fallback && !agents.IsKnownTier(fallback))
            problems.Add($"{ReviewReviewerSettings.SectionName}:ChainFallback '{fallback.Trim()}' is not a configured tier; use one of " +
                $"{string.Join(", ", agents.EffectiveTiers)} ({ReviewAgentSettings.SectionName}:Tiers).");
        foreach (var (category, row) in options.Categories)
            Check($"{ReviewReviewerSettings.SectionName}:Categories:{category}", row);
        foreach (var (glob, row) in options.Paths)
        {
            var where = $"{ReviewReviewerSettings.SectionName}:Paths:{glob}";
            if (string.IsNullOrWhiteSpace(glob))
                problems.Add($"{where}: the key must be a folder glob such as 'style/**'.");
            Check(where, row);
        }

        return problems;

        void Check(string where, ReviewModelRouteSettings row)
        {
            var set = new[] { ("Tier", row.Tier), ("Chain", row.Chain), ("Profile", row.Profile) }
                .Where(p => !string.IsNullOrWhiteSpace(p.Item2)).ToList();
            if (set.Count != 1)
            {
                problems.Add(set.Count == 0
                    ? $"{where}: set exactly one of Tier, Chain or Profile."
                    : $"{where}: sets {string.Join(" and ", set.Select(p => p.Item1))}; set exactly one of Tier, Chain or Profile.");
                return;
            }

            if (row.Tier is { } tier && !string.IsNullOrWhiteSpace(tier) && !agents.IsKnownTier(tier))
                problems.Add($"{where}:Tier '{tier.Trim()}' is not a configured tier; use one of {string.Join(", ", agents.EffectiveTiers)} " +
                    $"({ReviewAgentSettings.SectionName}:Tiers).");
            if (ReviewCliProfiles.Problem($"{where}:Profile", row.Profile) is { } profile)
                problems.Add(profile);
            if (row.Fallback is { } rowFallback)
            {
                if (string.IsNullOrWhiteSpace(row.Chain))
                    problems.Add($"{where}:Fallback is set without a Chain; only a chain route can fall back to a tier.");
                else if (!agents.IsKnownTier(rowFallback))
                    problems.Add($"{where}:Fallback '{rowFallback.Trim()}' is not a configured tier; use one of " +
                        $"{string.Join(", ", agents.EffectiveTiers)} ({ReviewAgentSettings.SectionName}:Tiers).");
            }
        }
    }
}

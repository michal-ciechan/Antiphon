using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #117: startup refusal of an approval rationale template, facts path pattern, change-ticket pattern or
/// <c>RequireFacts</c> entry that cannot be used, at the instance level and in every <c>Review:Policy:Repos</c> entry.
/// Registered with <c>ValidateOnStart</c>; each problem names its configuration key.
/// </summary>
public sealed class ReviewPolicySettingsValidator : IValidateOptions<ReviewPolicySettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewPolicySettings options)
    {
        var problems = Problems(options);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }

    public static IReadOnlyList<string> Problems(ReviewPolicySettings options)
    {
        var problems = new List<string>();
        var root = ReviewPolicySettings.SectionName;
        Check(problems, root, options.SimpleChange, options.Facts, options.NoHuman);
        if (options.FixVerify is { } fixVerify && (double.IsNaN(fixVerify.Threshold) || fixVerify.Threshold is < 0 or > 1))
            problems.Add($"{root}:FixVerify:Threshold must be between 0 and 1.");
        foreach (var (repo, entry) in options.Repos)
            Check(problems, $"{root}:Repos:{repo}", entry.SimpleChange, entry.Facts, entry.NoHuman);
        return problems;
    }

    private static void Check(List<string> problems, string prefix, IReadOnlyList<ReviewSimpleChangeRule>? rules, ReviewFactsSettings? facts,
        ReviewNoHumanSettings? noHuman)
    {
        for (var i = 0; i < (rules?.Count ?? 0); i++)
        {
            var rule = rules![i];
            var key = $"{prefix}:SimpleChange:{i}";
            if (ReviewRationaleTemplate.Problem(rule.Rationale) is { } template)
                problems.Add($"{key}:Rationale (rule '{rule.Id}') {template}.");
            RequireFacts(problems, $"{key}:RequireFacts", rule.RequireFacts);
        }

        if (facts is not null)
        {
            for (var i = 0; i < facts.PathPatterns.Count; i++)
            {
                if (ReviewPathFacts.Problem(facts.PathPatterns[i]) is { } path)
                    problems.Add($"{prefix}:Facts:PathPatterns:{i} {path}.");
            }

            if (facts.ChangeTicketPattern is { } ticket && (string.IsNullOrWhiteSpace(ticket) ? "is empty; leave it unset to look for none" : ReviewChangeTicket.Problem(ticket)) is { } bad)
                problems.Add($"{prefix}:Facts:ChangeTicketPattern {bad}.");
        }

        if (noHuman is not null)
        {
            if (ReviewRationaleTemplate.Problem(noHuman.Rationale) is { } template)
                problems.Add($"{prefix}:NoHuman:Rationale {template}.");
            RequireFacts(problems, $"{prefix}:NoHuman:RequireFacts", noHuman.RequireFacts);
        }
    }

    private static void RequireFacts(List<string> problems, string key, Dictionary<string, List<string>>? required)
    {
        foreach (var (fact, allowed) in required ?? [])
        {
            if (string.IsNullOrWhiteSpace(fact))
                problems.Add($"{key} has an empty fact name.");
            else if (allowed is null || !allowed.Any(a => !string.IsNullOrWhiteSpace(a)))
                problems.Add($"{key}:{fact} lists no allowed value, so it could never pass; list the values that need no person.");
        }
    }
}

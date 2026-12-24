using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #388: the outcomes the reply classifier and its judge choose from under one policy, with what each is recorded as.
/// <see cref="Hash"/> tells two lists apart in stats and learn signals; it is null for the built-in list.
/// </summary>
public sealed partial record ReviewReplyOptionSet(IReadOnlyList<(DecisionOption Option, ReviewReplyIntent Intent)> Options, string? Hash)
{
    private const int MaxOutcomes = 20;
    private const int MaxDescriptionChars = 1000;
    private const string OtherName = "other";

    /// <summary>The actions an outcome can be recorded as, and the reading each one stands for.</summary>
    private static readonly IReadOnlyList<(string Name, ReviewReplyIntent Intent)> Actions =
    [
        ("Fixed", ReviewReplyIntent.Fixed),
        ("FixClaim", ReviewReplyIntent.FixClaimed),
        ("WillFix", ReviewReplyIntent.WillFix),
        ("Accepted", ReviewReplyIntent.Accepted),
        ("Defer", ReviewReplyIntent.Deferred),
        ("Dispute", ReviewReplyIntent.ByDesign),
        ("Question", ReviewReplyIntent.Question),
        ("Reply", ReviewReplyIntent.Other),
    ];

    private static readonly ReviewReplyOptionSet BuiltIn = new(ReviewReplyIntents.OutcomeOptions, null);

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex NameShape();

    public static ReviewReplyOptionSet Of(ReviewReplyIntentSettings settings)
    {
        var options = settings.Outcomes is { } own ? Configured(own) : Described(settings.Options);
        return options.SequenceEqual(BuiltIn.Options) ? BuiltIn : new(options, HashOf(options));
    }

    public (DecisionOption Option, ReviewReplyIntent Intent)? Find(string? name)
    {
        var found = Options.FirstOrDefault(o => string.Equals(o.Option.Value, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        return found.Option is null ? null : found;
    }

    /// <summary>The score an answer needs to stand; null when nothing holds it to one.</summary>
    public static double? BarOf(ReviewReplyIntentSettings settings, string name) =>
        settings.MinConfidenceByOutcome?.FirstOrDefault(b => string.Equals(b.Key.Trim(), name, StringComparison.OrdinalIgnoreCase)).Value ?? settings.MinConfidence;

    /// <summary>What is wrong with the outcomes, the bars and the judge, each starting with its key under <c>ReplyIntent</c>.</summary>
    internal static IEnumerable<string> Problems(ReviewReplyIntentSettings settings)
    {
        if (settings.Outcomes is { } outcomes)
        {
            if (settings.Options is { Count: > 0 })
                yield return "Outcomes and Options cannot both be set: put the descriptions in Outcomes, and set Options to null in this layer.";
            foreach (var problem in OutcomeProblems(outcomes))
                yield return problem;
        }

        if (settings.MinConfidence is { } bar && !IsShare(bar))
            yield return "MinConfidence must be between 0 and 1.";
        var names = Of(settings).Options.Select(o => o.Option.Value).ToList();
        foreach (var (name, value) in settings.MinConfidenceByOutcome ?? [])
        {
            if (!names.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase))
                yield return $"MinConfidenceByOutcome names '{name}', which is not one of {string.Join(", ", names)}.";
            if (value is { } own && !IsShare(own))
                yield return $"MinConfidenceByOutcome:{name} must be between 0 and 1.";
        }

        if (settings.Judge is { } judge)
        {
            if (string.IsNullOrWhiteSpace(judge.Chain))
                yield return "Judge:Chain must name a decision chain.";
            if (judge.EvidenceChars is < ReviewReplyJudgeSettings.MinEvidenceChars or > ReviewReplyJudgeSettings.MaxEvidenceChars)
                yield return $"Judge:EvidenceChars must be between {ReviewReplyJudgeSettings.MinEvidenceChars} and {ReviewReplyJudgeSettings.MaxEvidenceChars}.";
        }
        else if (HasBar(settings))
        {
            yield return "MinConfidence and MinConfidenceByOutcome need Judge: it decides the replies below the bar.";
        }
    }

    internal static bool HasBar(ReviewReplyIntentSettings settings) =>
        settings.MinConfidence is not null || settings.MinConfidenceByOutcome?.Values.Any(v => v is not null) == true;

    private static IEnumerable<string> OutcomeProblems(IReadOnlyList<ReviewReplyOutcomeSettings> outcomes)
    {
        if (outcomes.Count is < 2 or > MaxOutcomes)
            yield return $"Outcomes needs 2 to {MaxOutcomes} outcomes.";
        for (var i = 0; i < outcomes.Count; i++)
        {
            var row = outcomes[i];
            var name = row.Name ?? "";
            if (!NameShape().IsMatch(name))
                yield return $"Outcomes:{i}:Name '{name}' must be lower-case letters, digits and _, at most 40, starting with a letter.";
            else if (outcomes.Take(i).Any(o => o.Name == name))
                yield return $"Outcomes names '{name}' twice.";
            var builtIn = ReviewReplyIntents.ParseOutcome(name) is not null;
            if (!builtIn && string.IsNullOrWhiteSpace(row.Description))
                yield return $"Outcomes '{name}' needs a Description: it is not a built-in outcome.";
            if (row.Description?.Length > MaxDescriptionChars)
                yield return $"Outcomes '{name}': Description is over {MaxDescriptionChars} characters.";
            var known = string.Join(", ", Actions.Select(a => a.Name));
            if (string.IsNullOrWhiteSpace(row.Action))
            {
                if (!builtIn)
                    yield return $"Outcomes '{name}' needs an Action, one of {known}: it is not a built-in outcome.";
            }
            else if (ActionIntent(row.Action) is null)
                yield return $"Outcomes '{name}': Action '{row.Action}' is not one of {known}.";
            else if (name == OtherName && ActionIntent(row.Action) != ReviewReplyIntent.Other)
                yield return "Outcomes 'other' must keep the Action Reply: it is the answer for a reply that fits nothing else.";
        }

        if (outcomes.All(o => o.Name != OtherName))
            yield return "Outcomes must keep 'other', the answer for a reply that fits nothing else.";
    }

    private static bool IsShare(double value) => value is >= 0 and <= 1;

    private static ReviewReplyIntent? ActionIntent(string? action)
    {
        var found = Actions.FirstOrDefault(a => string.Equals(a.Name, action?.Trim(), StringComparison.OrdinalIgnoreCase));
        return found.Name is null ? null : found.Intent;
    }

    // GitHub #387: the built-in outcomes with other descriptions; one described as empty is not offered.
    private static List<(DecisionOption Option, ReviewReplyIntent Intent)> Described(Dictionary<string, string>? own) => ReviewReplyIntents.OutcomeOptions
        .Select(o => own?.FirstOrDefault(p => string.Equals(p.Key.Trim(), o.Option.Value, StringComparison.OrdinalIgnoreCase)) is { Key: not null } said
            ? (new DecisionOption(o.Option.Value, said.Value?.Trim() ?? ""), o.Intent) : o)
        .Where(o => !string.IsNullOrWhiteSpace(o.Item1.Description)).ToList();

    // Rows the validator refuses are left out here, so a list can always be read.
    private static List<(DecisionOption Option, ReviewReplyIntent Intent)> Configured(IReadOnlyList<ReviewReplyOutcomeSettings> outcomes)
    {
        var options = new List<(DecisionOption, ReviewReplyIntent)>();
        foreach (var row in outcomes.Where(o => !string.IsNullOrWhiteSpace(o.Name)))
        {
            var builtIn = BuiltIn.Find(row.Name);
            var description = string.IsNullOrWhiteSpace(row.Description) ? builtIn?.Option.Description : row.Description.Trim();
            if (description is null || IntentOf(builtIn?.Intent, row.Action) is not { } intent)
                continue;
            options.Add((new DecisionOption(row.Name.Trim(), description), intent));
        }

        return options;
    }

    // A built-in name keeps its own reading while its action is the one that reading has: a false_positive with Dispute is not a by_design.
    private static ReviewReplyIntent? IntentOf(ReviewReplyIntent? builtIn, string? action)
    {
        if (string.IsNullOrWhiteSpace(action))
            return builtIn;
        var wanted = ActionIntent(action);
        return builtIn is { } own && ActionIntent(ActionName(own)) == wanted ? own : wanted;
    }

    private static string ActionName(ReviewReplyIntent intent) => intent switch
    {
        ReviewReplyIntent.Accepted => "Accepted",
        _ => ReviewReplyIntents.ActionOf(intent).ToString(),
    };

    private static string HashOf(IEnumerable<(DecisionOption Option, ReviewReplyIntent Intent)> options)
    {
        var text = string.Join('\n', options.Select(o => string.Create(CultureInfo.InvariantCulture, $"{o.Option.Value}\t{o.Intent}\t{o.Option.Description}")));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
    }
}

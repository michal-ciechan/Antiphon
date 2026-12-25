using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// A rationale template (GitHub #117): text with <c>{{slot}}</c> slots. A slot name is letters, digits, <c>.</c>, <c>_</c> and
/// <c>-</c>; spaces inside the braces are ignored. A slot with no value renders visibly as <c>{{name?}}</c>, and rendering never throws.
/// </summary>
public static partial class ReviewRationaleTemplate
{
    /// <summary>The longest template accepted, in characters.</summary>
    public const int MaxLength = 4000;

    [GeneratedRegex(@"\{\{\s*([^{}]*?)\s*\}\}")]
    private static partial Regex Slot();

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]+$")]
    private static partial Regex SlotName();

    /// <summary>Why <paramref name="template"/> cannot be used, or null; startup validation reports it with its key.</summary>
    public static string? Problem(string? template)
    {
        if (template is null)
            return null;
        if (string.IsNullOrWhiteSpace(template))
            return "is empty; leave it unset for no rationale";
        if (template.Length > MaxLength)
            return $"is longer than {MaxLength} characters";
        foreach (Match slot in Slot().Matches(template))
        {
            if (!SlotName().IsMatch(slot.Groups[1].Value))
                return $"has a slot '{slot.Value}' whose name is not letters, digits, '.', '_' or '-'";
        }

        var rest = Slot().Replace(template, "");
        if (rest.Contains("{{", StringComparison.Ordinal) || rest.Contains("}}", StringComparison.Ordinal))
            return "has a '{{' or '}}' that does not close a slot such as {{app.riskCategory}}";
        return null;
    }

    /// <summary>The slot names <paramref name="template"/> uses, in order.</summary>
    public static IReadOnlyList<string> Slots(string template) =>
        Slot().Matches(template).Select(m => m.Groups[1].Value).Where(name => SlotName().IsMatch(name)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The template with each slot filled; a missing slot reads <c>{{name?}}</c>.</summary>
    public static string Render(string template, IReadOnlyDictionary<string, string> slots) =>
        Slot().Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            if (!SlotName().IsMatch(name))
                return match.Value;
            return slots.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : $"{{{{{name}?}}}}";
        });
}

/// <summary>
/// The approval rationale (GitHub #117): why a PR needs no person, in the terms the organisation uses, built from facts.
/// <see cref="Compose"/> renders the matched simple-change rules' templates, else <c>NoHuman:Rationale</c>;
/// <see cref="Gate"/> turns <c>RequireFacts</c> into human-required reasons and fails closed.
/// </summary>
public static class ReviewApprovalRationale
{
    /// <summary>The summary-template slot (GitHub #114, not built yet) that will carry the rationale of the run's latest approval.</summary>
    public const string SlotName = "approval.rationale";

    /// <summary>The values a summary template could fill for an approval (GitHub #114 plugs in here): <c>approval.rationale</c>.</summary>
    public static IReadOnlyDictionary<string, string> TemplateSlots(string? rationale) =>
        new Dictionary<string, string>(StringComparer.Ordinal) { [SlotName] = rationale ?? "" };

    /// <summary>
    /// The reasons a person must approve because a required fact is missing or has a value outside its list. Every value of a
    /// fact must be allowed (a PR touching a category A and a category C app is refused). <paramref name="by"/> names the rule.
    /// </summary>
    public static IReadOnlyList<string> Gate(IReadOnlyDictionary<string, List<string>>? required, ReviewFactSet facts, string by)
    {
        if (required is null || required.Count == 0)
            return [];
        var reasons = new List<string>();
        foreach (var (key, allowedRaw) in required.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var allowed = (allowedRaw ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToList();
            var allowedText = allowed.Count == 0 ? "(none)" : string.Join(", ", allowed);
            var fact = facts.Find(key.Trim());
            if (fact is null || fact.Values.Count == 0)
            {
                reasons.Add($"{by}: required fact {key.Trim()} is missing (RequireFacts allows {allowedText})");
                continue;
            }

            var refused = fact.Values.Where(v => !allowed.Contains(v, StringComparer.OrdinalIgnoreCase)).ToList();
            if (refused.Count > 0)
                reasons.Add($"{by}: fact {fact.Key} is {string.Join(", ", refused)} (from {fact.Source}), not one RequireFacts allows ({allowedText})");
        }

        return reasons;
    }

    /// <summary>
    /// The rationale for a no-human verdict: each matched simple-change rule's own template, one line per rule; else the policy's
    /// <c>NoHuman:Rationale</c>; else null (the approval keeps its fixed text).
    /// </summary>
    public static string? Compose(ReviewPolicySettings policy, string repo, bool simple, IReadOnlyList<string> ruleIds,
        IReadOnlyList<SimpleChangeFile> files, ReviewFactSet facts)
    {
        var lines = new List<string>();
        if (simple)
        {
            foreach (var ruleId in ruleIds)
            {
                var rule = (policy.SimpleChange ?? []).FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.Ordinal));
                if (rule?.Rationale is not { } template || string.IsNullOrWhiteSpace(template))
                    continue;
                var slots = Slots(repo, facts, ruleId, rule.PolicyRef ?? policy.NoHuman?.PolicyRef, files.Where(f => f.RuleId == ruleId));
                lines.Add(ReviewRationaleTemplate.Render(template.Trim(), slots));
            }
        }

        if (lines.Count == 0 && policy.NoHuman?.Rationale is { } fallback && !string.IsNullOrWhiteSpace(fallback))
        {
            var slots = Slots(repo, facts, simple ? string.Join(", ", ruleIds) : null, policy.NoHuman.PolicyRef, simple ? files : []);
            lines.Add(ReviewRationaleTemplate.Render(fallback.Trim(), slots));
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>The slot values: every fact by key, then <c>repo</c>, <c>rule.id</c>, <c>policy.ref</c>, <c>old</c> and <c>new</c>.</summary>
    public static IReadOnlyDictionary<string, string> Slots(string repo, ReviewFactSet facts, string? ruleId, string? policyRef,
        IEnumerable<SimpleChangeFile> files)
    {
        var slots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fact in facts.Facts)
            slots[fact.Key] = fact.Text;
        slots["repo"] = repo;
        if (!string.IsNullOrWhiteSpace(ruleId))
            slots["rule.id"] = ruleId;
        if (!string.IsNullOrWhiteSpace(policyRef))
            slots["policy.ref"] = policyRef.Trim();
        var values = files.SelectMany(f => f.Values).ToList();
        if (Join(values.Select(v => v.Old)) is { } old)
            slots["old"] = old;
        if (Join(values.Select(v => v.New)) is { } @new)
            slots["new"] = @new;
        return slots;
    }

    private static string? Join(IEnumerable<string?> values)
    {
        var distinct = values.Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.Ordinal).ToList();
        return distinct.Count == 0 ? null : string.Join(", ", distinct);
    }
}

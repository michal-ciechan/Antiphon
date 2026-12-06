using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Domain.Enums;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>GitHub #174: the fields of one inherited check that a layer's <c>checks.patch.yaml</c> changes; null leaves a field as it is.</summary>
public sealed record ReviewCheckFieldPatch(ReviewSeverity? Severity, bool? RequiresHuman, string? Status, ReviewModelChoice? Model,
    ReviewCheckTriggers? Triggers);

/// <summary>
/// GitHub #174: a layer's <c>checks.patch.yaml</c>: disable inherited checks, or change some of their fields, without copying them.
/// <code>
/// disable: [ SEED-0004 ]
/// change:
///   SEED-0001: { severity: minor, requiresHuman: true, status: shadow, model: { tier: deep }, triggers: { globs: ["src/**"] } }
/// </code>
/// A patch applies to the checks of every layer below it (and of its own layer). An id no lower layer defines is reported, never
/// silently ignored. Guards that refuse a patch (<c>lockChecks</c>) are GitHub #179.
/// </summary>
public sealed record ReviewChecksPatch(string Label, IReadOnlyList<string> Disable, IReadOnlyDictionary<string, ReviewCheckFieldPatch> Change)
{
    /// <summary>The status a disabled check takes: never a candidate for selection, still listed with who disabled it.</summary>
    public const string DisabledStatus = "disabled";

    public bool IsEmpty => Disable.Count == 0 && Change.Count == 0;

    public static ReviewChecksPatch? Parse(string? text, string label, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var source = $"{label}: {ReviewBundleLayout.ChecksPatchFile}";
        try
        {
            if (ReviewBundleYaml.Root(text) is not { } root)
                return null;
            var errors = new List<string>();
            var disable = ReviewBundleYaml.List(root, "disable");
            var change = new Dictionary<string, ReviewCheckFieldPatch>(StringComparer.OrdinalIgnoreCase);
            if (ReviewBundleYaml.Child(root, "change") is { } changeNode)
            {
                if (changeNode is not YamlMappingNode changes)
                    throw new FormatException("'change' must map check ids to the fields to change.");
                foreach (var (key, value) in changes.Children)
                {
                    if (key is not YamlScalarNode { Value: { Length: > 0 } id } || value is not YamlMappingNode fields)
                        throw new FormatException("Each 'change' entry maps a check id to a mapping of fields.");
                    change[id.Trim()] = Fields(id.Trim(), fields, source, errors);
                }
            }

            foreach (var unknown in root.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? "").Where(k => k is not ("disable" or "change")))
                errors.Add($"{source}: unknown key '{unknown}'; use disable and change.");
            if (errors.Count > 0)
            {
                problems.Add($"{source} was left out: {string.Join(" ", errors)}");
                return null;
            }

            return new ReviewChecksPatch(label, disable, change);
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            problems.Add($"{source} was left out: {ex.Message}");
            return null;
        }
    }

    private static ReviewCheckFieldPatch Fields(string id, YamlMappingNode fields, string source, List<string> errors)
    {
        ReviewSeverity? severity = null;
        if (ReviewBundleYaml.Scalar(fields, "severity") is { } severityText)
        {
            if (Enum.TryParse<ReviewSeverity>(severityText, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
                severity = parsed;
            else
                errors.Add($"{source}: {id} severity must be nit, minor, major or blocker, not '{severityText}'.");
        }

        bool? requiresHuman = null;
        if (ReviewBundleYaml.Scalar(fields, "requiresHuman") is { } humanText)
        {
            if (bool.TryParse(humanText, out var human))
                requiresHuman = human;
            else
                errors.Add($"{source}: {id} requiresHuman must be true or false.");
        }

        string? status = null;
        if (ReviewBundleYaml.Scalar(fields, "status") is { } statusText)
        {
            status = statusText.ToLowerInvariant();
            if (!ReviewCheckParser.Statuses.Contains(status) && status != DisabledStatus)
                errors.Add($"{source}: {id} status must be one of {string.Join(", ", ReviewCheckParser.Statuses)} or {DisabledStatus}, not '{statusText}'.");
        }

        var model = ReviewBundleYaml.Child(fields, "model") switch
        {
            null => null,
            YamlScalarNode { Value: { Length: > 0 } tier } => ReviewModelChoice.Tier(tier.Trim().ToLowerInvariant()),
            var node => ReviewCheckParser.ParseModel(node, $"{source}: {id}", errors),
        };

        ReviewCheckTriggers? triggers = null;
        if (ReviewBundleYaml.Child(fields, "triggers") is { } triggerNode)
        {
            if (triggerNode is YamlMappingNode t)
                triggers = new ReviewCheckTriggers(ReviewBundleYaml.List(t, "globs"), ReviewBundleYaml.List(t, "languages"),
                    ReviewBundleYaml.List(t, "tags"), ReviewBundleYaml.List(t, "symbols"));
            else
                errors.Add($"{source}: {id} triggers must be a mapping of globs, languages, tags and symbols.");
        }

        foreach (var unknown in fields.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? "")
                     .Where(k => k is not ("severity" or "requiresHuman" or "status" or "model" or "triggers")))
            errors.Add($"{source}: {id} has unknown field '{unknown}'; a patch changes severity, requiresHuman, status, model or triggers.");
        return new ReviewCheckFieldPatch(severity, requiresHuman, status, model, triggers);
    }

    /// <summary>
    /// Applies the patch to the checks layered so far (by id, case-insensitive). Each patched check records this layer in
    /// <see cref="ReviewCheck.PatchedBy"/>; an id that is not there is a problem.
    /// </summary>
    public void Apply(Dictionary<string, ReviewCheck> byId, List<string> problems)
    {
        foreach (var id in Disable)
        {
            if (!byId.TryGetValue(id, out var check))
            {
                problems.Add($"{Label}: {ReviewBundleLayout.ChecksPatchFile} disables '{id}', which no lower layer defines.");
                continue;
            }

            byId[id] = Mark(check with { Status = DisabledStatus }, "disabled");
        }

        foreach (var (id, fields) in Change)
        {
            if (!byId.TryGetValue(id, out var check))
            {
                problems.Add($"{Label}: {ReviewBundleLayout.ChecksPatchFile} changes '{id}', which no lower layer defines.");
                continue;
            }

            var changed = check with
            {
                Severity = fields.Severity ?? check.Severity,
                RequiresHuman = fields.RequiresHuman ?? check.RequiresHuman,
                Status = fields.Status ?? check.Status,
                Triggers = fields.Triggers ?? check.Triggers,
            };
            if (fields.Model is { } model)
                changed = changed with { Model = model };
            byId[id] = Mark(changed, "changed");
        }
    }

    private ReviewCheck Mark(ReviewCheck check, string how) => check with { PatchedBy = [.. check.PatchedBy ?? [], $"{how} by {Label}"] };
}

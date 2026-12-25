using System.Text.Json;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>Filters a pinned provider patch for model evidence. Hunk coordinates refer to the original patch.</summary>
internal sealed record ReviewTemplateDiffOptions(int Context, bool HunksOnly, bool IncludeRenames, int MaxTokens,
    string Order, Matcher? Files = null, Matcher? Exclude = null, bool IgnoreWhitespace = false)
{
    internal static ReviewTemplateDiffOptions Default { get; } = new(100, false, true, 5_000, "original");

    internal static bool TryParse(JsonElement json, out ReviewTemplateDiffOptions options)
    {
        options = Default;
        if (json.ValueKind != JsonValueKind.Object)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
        {
            var value = property.Value;
            if (!seen.Add(property.Name))
                return false;
            switch (property.Name)
            {
                case "context" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var context) && context is >= 0 and <= 100:
                    options = options with { Context = context };
                    break;
                case "max_tokens" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var tokens) && tokens is >= 32 and <= 5_000:
                    options = options with { MaxTokens = tokens };
                    break;
                case "hunks_only" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    options = options with { HunksOnly = value.GetBoolean() };
                    break;
                case "ignore_whitespace" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    options = options with { IgnoreWhitespace = value.GetBoolean() };
                    break;
                case "renames" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    options = options with { IncludeRenames = value.GetBoolean() };
                    break;
                case "order" when value.ValueKind == JsonValueKind.String && value.GetString() is "changed_lines" or "path" or "risk":
                    options = options with { Order = value.GetString()! };
                    break;
                case "files" or "exclude" when TryMatcher(value, out var matcher):
                    options = property.Name == "files" ? options with { Files = matcher } : options with { Exclude = matcher };
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool TryMatcher(JsonElement json, out Matcher matcher)
    {
        matcher = new Matcher(StringComparison.Ordinal);
        if (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() is 0 or > 16)
            return false;
        foreach (var item in json.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 256 } glob
                || glob.Any(c => char.IsControl(c) || c is '\\' or ':')
                || glob.Split('/').Any(segment => segment is "" or "." or ".."))
                return false;
            matcher.AddInclude(glob);
        }
        return true;
    }

    internal string? Apply(string? patch, CancellationToken ct)
    {
        if (patch is null)
            return null;
        var sections = ReviewDiffAnchors.Sections(patch)
            .Where(entry => (Files is null || Files.Match(entry.Key).HasMatches)
                && (Exclude is null || !Exclude.Match(entry.Key).HasMatches)
                && (IncludeRenames || !entry.Value.Contains("\nrename from ", StringComparison.Ordinal)));
        sections = Order switch
        {
            "risk" => sections.OrderBy(entry => ReviewDiffWindow.Rank(entry.Key)).ThenBy(entry => entry.Key, StringComparer.Ordinal),
            "path" => sections.OrderBy(entry => entry.Key, StringComparer.Ordinal),
            "changed_lines" => sections.OrderByDescending(entry => ReviewDiffAnchors.ChangedHeadLines(entry.Value).Count
                + entry.Value.Split('\n').Count(line => line.StartsWith('-') && !line.StartsWith("--- ", StringComparison.Ordinal)))
                .ThenBy(entry => entry.Key, StringComparer.Ordinal),
            _ => sections,
        };
        var evidence = new System.Text.StringBuilder();
        foreach (var (path, section) in sections)
        {
            ct.ThrowIfCancellationRequested();
            var lines = section.Split('\n');
            var inHunk = false;
            var distance = new int[lines.Length];
            var next = int.MaxValue / 2;
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                next = line.StartsWith("@@", StringComparison.Ordinal) ? int.MaxValue / 2
                    : line.StartsWith('+') || line.StartsWith('-') ? 0 : next + 1;
                distance[i] = next;
            }

            if (HunksOnly)
                evidence.AppendLine(path);
            var previous = int.MaxValue / 2;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    inHunk = true;
                    previous = int.MaxValue / 2;
                }
                else if (inHunk)
                {
                    previous = line.StartsWith('+') || line.StartsWith('-') ? 0 : previous + 1;
                    if (line.StartsWith(' ') && Math.Min(previous, distance[i]) > Context)
                        continue;
                }
                if (IgnoreWhitespace && inHunk && line.StartsWith('-') && i + 1 < lines.Length
                    && lines[i + 1].StartsWith('+') && WithoutWhitespace(line) == WithoutWhitespace(lines[i + 1]))
                {
                    evidence.AppendLine("[whitespace-only replacement omitted]");
                    i++;
                    continue;
                }
                if (inHunk || !HunksOnly)
                    evidence.AppendLine(line);
                if (evidence.Length > MaxTokens * 4)
                    return evidence.ToString(0, MaxTokens * 4) + " [truncated]";
            }
        }
        return evidence.ToString();
    }

    private static string WithoutWhitespace(string line) => new(line.Skip(1).Where(c => !char.IsWhiteSpace(c)).ToArray());
}

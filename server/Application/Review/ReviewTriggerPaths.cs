using System.Text.Json;
using Antiphon.Server.Application.Core;

namespace Antiphon.Server.Application.Review;

public static class ReviewTriggerPaths
{
    internal const int PathLimit = 3000;
    internal const int ExplainLimit = 200;

    internal sealed record Compiled(int Index, IReadOnlyList<CodeOwnersRule>? Patterns,
        IReadOnlyList<string>? Teams, IReadOnlyList<string>? Users, ReviewTriggerRuleSettings Settings)
    {
        public bool Matches(string path, ReviewTriggerFileOwners? owners) =>
            (Patterns is null || ReviewCodeOwners.OwnersOf(Patterns, path).Count > 0)
            && (Teams is null || owners is not null && (owners.Teams.Intersect(Teams, StringComparer.OrdinalIgnoreCase).Any()
                || owners.Users.Intersect(Users!, StringComparer.OrdinalIgnoreCase).Any()));
    }

    public static bool RequiresFiles(IEnumerable<ReviewTriggerRule> rules, bool enrolled, ReviewTrackedState tracked) =>
        rules.Any(rule => Active(rule, enrolled, tracked) &&
            (rule.Settings.Paths is { Count: > 0 } || rule.Settings.AppliesTo?.Contains("owners") == true));

    internal static bool NeedsOwners(IEnumerable<ReviewTriggerRule> rules, bool enrolled, ReviewTrackedState tracked) =>
        rules.Any(rule => Active(rule, enrolled, tracked) && (rule.Settings.AppliesTo?.Contains("owners") == true
            || rule.Settings.Paths?.Any(path => path.Owners is { Count: > 0 }) == true));

    private static bool Active(ReviewTriggerRule rule, bool enrolled, ReviewTrackedState tracked) =>
        !rule.Deleted && (enrolled || tracked != ReviewTrackedState.None || rule.Origin.Source != "repo-file");

    internal static Compiled[] CompileRule(ReviewTriggerRule rule) => Compile(rule.Settings.Paths ?? []);

    internal static Compiled[] Compile(IReadOnlyList<ReviewTriggerPathRule> paths) =>
        paths.Select((entry, index) =>
        {
            if (entry is null || (entry.Match is not { Count: > 0 } && entry.Owners is not { Count: > 0 }))
                throw new FormatException($"Path entry {index} requires match or owners.");
            if (entry.UnknownFields is { Count: > 0 } unknown)
                throw new FormatException($"Unsupported path rule field {JsonSerializer.Serialize(unknown.Keys.First())}.");
            if (entry.Start is { } start && !Enum.IsDefined(start) || entry.Updates is { } updates && !Enum.IsDefined(updates)
                || entry.BaseMoved is { } moved && !Enum.IsDefined(moved) || entry.UpdateDebounceSeconds < 0)
                throw new FormatException($"Invalid behavior in path entry {index}.");

            var patterns = entry.Match is { Count: > 0 } match ? match.Select(CompilePattern).ToArray() : null;
            if (entry.Owners?.Any(owner => string.IsNullOrWhiteSpace(owner) ||
                (owner.Contains('/') ? !owner.StartsWith('@') || ReviewTriggerSnapshot.NormalizeTeam(owner) is null
                    : !owner.TrimStart('@').Any() || !owner.TrimStart('@').All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))) == true)
                throw new FormatException($"Invalid owner in path entry {index}. Use a login or @org/team.");
            var (teams, users) = entry.Owners is { Count: > 0 } owners ? ReviewCodeOwners.Split(owners) : (null, null);
            return new Compiled(index, patterns, teams, users, new()
            {
                Start = entry.Start, Updates = entry.Updates, BaseMoved = entry.BaseMoved,
                UpdateDebounceSeconds = entry.UpdateDebounceSeconds,
            });
        }).ToArray();

    private static CodeOwnersRule CompilePattern(string pattern)
    {
        if (!string.IsNullOrWhiteSpace(pattern) && !pattern.Any(char.IsWhiteSpace)
            && pattern.IndexOfAny(['[', ']', '\\']) < 0 && pattern.Trim('/').Length > 0)
        {
            try
            {
                if (ReviewCodeOwners.Parse(pattern + " match") is [var rule] && rule.Pattern == pattern)
                    return rule;
            }
            catch (ArgumentException)
            {
                // Report the original pattern without exposing a regex implementation detail.
            }
        }
        throw new FormatException($"Invalid CODEOWNERS pattern {JsonSerializer.Serialize(pattern)}.");
    }
}

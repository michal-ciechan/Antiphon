// The ux-votes command: counts the picks people send from Storybook's "Suggestions / Ask people" page. Each person's picks arrive as a
// GitHub issue whose body holds a ```json ux-votes block (client/src/stories/suggestions/verdicts.ts writes it). This reads those issues
// through the signed-in gh CLI and writes nothing back. When one person voted on a screen twice, the newer issue counts.
// Issue text comes from other people: only known fields are read, and it is printed on one line with control characters removed. ASCII only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>One person's pick for one suggestion.</summary>
    public sealed record UxVote(string Suggestion, string Pick, string First, IReadOnlyList<string> Useful, IReadOnlyList<string> Useless, string Note, string By, int Issue);

    /// <summary>The count for one suggestion. FirstShown is how many picked whichever version they saw first.</summary>
    public sealed record UxVoteTally(string Suggestion, int After, int Before, int Same, int FirstShown, IReadOnlyDictionary<string, int> Useful,
        IReadOnlyDictionary<string, int> Useless, IReadOnlyList<UxVote> Votes);

    public static class UxVotes
    {
        public const string Usage = "ux-votes [--json]";

        private static readonly Regex Block = new(@"```json ux-votes\s*\n(.*?)\n```", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        private static readonly Regex Id = new("^[a-z0-9-]{1,60}$", RegexOptions.CultureInvariant);

        /// <summary>The votes in <c>gh issue list --json number,author,createdAt,body</c>, newest vote per person and suggestion. Bad blocks are named in <paramref name="skipped"/>.</summary>
        public static IReadOnlyList<UxVote> Parse(string json, ICollection<int> skipped)
        {
            var latest = new Dictionary<(string, string), UxVote>();
            var issues = (JsonNode.Parse(json) as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .OrderBy(i => Text(i["createdAt"]), StringComparer.Ordinal).ThenBy(Number);
            foreach (var issue in issues)
            {
                var match = Block.Match(Text(issue["body"]).Replace("\r\n", "\n"));
                if (!match.Success)
                    continue;
                var by = Text((issue["author"] as JsonObject)?["login"]);
                var votes = Votes(match.Groups[1].Value, by, Number(issue));
                if (votes is null)
                    skipped.Add(Number(issue));
                else
                    foreach (var vote in votes)
                        latest[(by, vote.Suggestion)] = vote;
            }
            return latest.Values.ToList();
        }

        public static IReadOnlyList<UxVoteTally> Count(IEnumerable<UxVote> votes) =>
            votes.GroupBy(v => v.Suggestion).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new UxVoteTally(g.Key,
                g.Count(v => v.Pick == "after"), g.Count(v => v.Pick == "before"), g.Count(v => v.Pick == "same"), g.Count(v => v.Pick == v.First),
                Parts(g.SelectMany(v => v.Useful)), Parts(g.SelectMany(v => v.Useless)), g.ToList())).ToList();

        /// <summary><paramref name="gh"/> runs gh with the arguments and returns stdout, throwing <see cref="GithubIssueQueueException"/> on failure.</summary>
        public static int Run(IReadOnlyList<string> arguments, Func<string[], string> gh, TextWriter output, TextWriter error)
        {
            foreach (var arg in arguments)
                if (arg != "--json")
                    throw new NightlyUsageException("unknown argument '" + arg + "'");
            string json;
            try
            {
                json = gh(new[] { "issue", "list", "--state", "all", "--limit", "1000", "--search", "\"ux-votes\" in:body", "--json", "number,author,createdAt,body" });
            }
            catch (GithubIssueQueueException ex)
            {
                error.WriteLine(ex.Message);
                return 1;
            }
            var skipped = new List<int>();
            var tallies = Count(Parse(json, skipped));
            foreach (var number in skipped)
                error.WriteLine("#" + number + ": its ux-votes block cannot be read, so it is not counted");
            if (arguments.Count > 0)
            {
                output.WriteLine(JsonSerializer.Serialize(tallies, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                return 0;
            }
            if (tallies.Count == 0)
                output.WriteLine("No votes yet. People vote in Storybook under Suggestions / Ask people.");
            foreach (var t in tallies)
            {
                output.WriteLine(t.Suggestion + ": " + t.After + " for the new version, " + t.Before + " for today's, " + t.Same + " no preference");
                var chose = t.After + t.Before;
                if (chose > 0)
                    output.WriteLine("  picked whichever they saw first: " + t.FirstShown + " of " + chose);
                if (t.Useful.Count > 0)
                    output.WriteLine("  used: " + string.Join(", ", t.Useful.Select(p => p.Key + " " + p.Value)));
                if (t.Useless.Count > 0)
                    output.WriteLine("  would not miss: " + string.Join(", ", t.Useless.Select(p => p.Key + " " + p.Value)));
                foreach (var v in t.Votes.Where(v => v.Note.Length > 0))
                    output.WriteLine("  #" + v.Issue + " " + v.By + " (" + v.Pick + "): " + v.Note);
            }
            return 0;
        }

        private static List<UxVote> Votes(string block, string by, int issue)
        {
            try
            {
                if (JsonNode.Parse(block) is not JsonArray array)
                    return null;
                var votes = new List<UxVote>();
                foreach (var item in array)
                {
                    if (item is not JsonObject v || !Id.IsMatch(Text(v["id"])) || Text(v["pick"]) is not ("after" or "before" or "same"))
                        return null;
                    votes.Add(new UxVote(Text(v["id"]), Text(v["pick"]), Text(v["first"]), List(v["useful"]), List(v["useless"]), OneLine(Text(v["note"]), 300), by, issue));
                }
                return votes;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static SortedDictionary<string, int> Parts(IEnumerable<string> parts)
        {
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var part in parts)
                counts[part] = counts.GetValueOrDefault(part) + 1;
            return counts;
        }

        private static List<string> List(JsonNode node) =>
            (node as JsonArray ?? new JsonArray()).Select(n => OneLine(Text(n), 60)).Where(s => s.Length > 0).Distinct().ToList();

        private static string OneLine(string s, int max)
        {
            var line = new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
            return line.Length > max ? line.Substring(0, max - 3) + "..." : line;
        }

        private static string Text(JsonNode node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

        private static int Number(JsonObject issue) => issue["number"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
    }
}

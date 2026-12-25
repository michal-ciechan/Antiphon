// The GitHub issue work queue (docs/github-issue-workflow.md): antiphon-scripts github-issues, run as
// scripts/antiphon github-issues (scripts\antiphon.cmd on Windows) by an agent working GitHub issues directly.
//
//   github-issues [--since <days>] [--json] [--mark-seen [<n>,<n>...]] [--state-file <path>]
//
// It reads the repository's issues through the signed-in `gh` CLI (no token is read or printed) and prints four lists:
//   FOLLOW-UP    issues already at status:review or status:done (or closed) that changed after they got there: a comment
//                (Antiphon's own system comments and the settler's hand-off note within 10 minutes excluded), reopened, a non-status label added or removed, a review/done
//                label taken off an open issue, a retitle. Activity acknowledged with --mark-seen is not shown again.
//   PICK UP      open status:backlog issues, lowest number first, with the origin/master commits of the last 30 days that
//                already mention them (a board card may be working one: check before claiming).
//   UNTRIAGED    open issues with no status:* label.
//   IN PROGRESS  open status:in-progress issues.
// --since (default 7) bounds the follow-up scan to issues updated in that many days. --mark-seen records now as acknowledged
// for every follow-up issue listed, or only the numbers given. The state is .git/github-issue-queue.json of the checkout (the
// common git dir, so every worktree shares it) unless --state-file names another. Exit 0 printed; 1 gh failed. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>The github-issues command's options.</summary>
    public sealed class GithubIssueQueueOptions
    {
        public const string Usage = "github-issues [--since <days>] [--json] [--mark-seen [<n>,<n>...]] [--state-file <path>]";

        public int SinceDays { get; init; } = 7;
        public bool Json { get; init; }
        public bool MarkSeen { get; init; }
        public IReadOnlyList<int> MarkOnly { get; init; } = Array.Empty<int>();
        public string StateFile { get; init; }

        public static GithubIssueQueueOptions Parse(IReadOnlyList<string> arguments)
        {
            var since = 7;
            var json = false;
            var mark = false;
            var only = new List<int>();
            string state = null;
            for (var i = 0; i < arguments.Count; i++)
            {
                var arg = arguments[i];
                string Next() => i + 1 < arguments.Count && !arguments[i + 1].StartsWith("--", StringComparison.Ordinal) ? arguments[++i] : null;
                switch (arg)
                {
                    case "--since":
                        if (!int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out since) || since < 1)
                            throw new NightlyUsageException("--since expects a whole number of days");
                        break;
                    case "--json":
                        json = true;
                        break;
                    case "--mark-seen":
                        mark = true;
                        var list = Next();
                        if (list is not null)
                            foreach (var part in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            {
                                if (!int.TryParse(part.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1)
                                    throw new NightlyUsageException("--mark-seen expects issue numbers, not '" + part + "'");
                                only.Add(n);
                            }
                        break;
                    case "--state-file":
                        state = Next() ?? throw new NightlyUsageException("--state-file expects a path");
                        break;
                    default:
                        throw new NightlyUsageException("unknown argument '" + arg + "'");
                }
            }
            return new GithubIssueQueueOptions { SinceDays = since, Json = json, MarkSeen = mark, MarkOnly = only, StateFile = state };
        }
    }

    /// <summary>An issue as <c>gh issue list --json</c> gives it.</summary>
    public sealed record GithubIssueRow(int Number, string Title, string State, IReadOnlyList<string> Labels, DateTimeOffset UpdatedAt,
        DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt)
    {
        public bool IsOpen => string.Equals(State, "OPEN", StringComparison.OrdinalIgnoreCase);

        /// <summary>The furthest status:* label in the workflow order, else any other status:* label, else null.</summary>
        public string Status => Labels.Where(l => l.StartsWith("status:", StringComparison.Ordinal))
            .OrderByDescending(l => Array.IndexOf(GithubIssueQueue.StatusOrder, l)).FirstOrDefault();
    }

    /// <summary>One issue timeline event (the REST timeline): its kind, time, actor, label, comment body and link.</summary>
    public sealed record GithubIssueEvent(string Event, DateTimeOffset At, string Actor, string Label = null, string Body = null, string Url = null);

    /// <summary>A follow-up: what changed on a settled issue.</summary>
    public sealed record GithubIssueFollowUp(GithubIssueRow Issue, IReadOnlyList<(DateTimeOffset At, string What, string Url)> Changes);

    /// <summary>The issue work queue.</summary>
    public static class GithubIssueQueue
    {
        public static readonly string[] StatusOrder = { "status:backlog", "status:in-progress", "status:review", "status:done" };

        /// <summary>The hidden marker on Antiphon's own tracker comments (card closed, and the like).</summary>
        public const string SystemCommentMarker = "antiphon:system-comment=";

        /// <summary>A comment by whoever settled the issue within this long after it is the hand-off note, not a follow-up.</summary>
        public static readonly TimeSpan HandOffWindow = TimeSpan.FromMinutes(10);

        private static bool IsSettledLabel(string label) => label is "status:review" or "status:done";

        /// <summary>
        /// What changed on an issue after it settled (its last status:review/status:done label or close) and after
        /// <paramref name="seenAt"/>; empty when the issue never settled or nothing changed since.
        /// </summary>
        public static IReadOnlyList<(DateTimeOffset At, string What, string Url)> Changes(GithubIssueRow issue, IReadOnlyList<GithubIssueEvent> events,
            DateTimeOffset? seenAt)
        {
            var reopened = issue.IsOpen && issue.ClosedAt is not null;
            var settled = !issue.IsOpen || IsSettledLabel(issue.Status ?? "");
            if (!settled && !reopened)
                return Array.Empty<(DateTimeOffset, string, string)>();
            DateTimeOffset? settledAt = null;
            string settledBy = null;
            foreach (var e in events)
                if (e.Event == "closed" || e.Event == "labeled" && IsSettledLabel(e.Label ?? ""))
                {
                    settledAt = e.At;
                    settledBy = e.Actor;
                }
            if (settledAt is null && !reopened)
                return Array.Empty<(DateTimeOffset, string, string)>();
            var after = new[] { settledAt, seenAt }.Where(t => t is not null).Select(t => t.Value).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            var changes = new List<(DateTimeOffset, string, string)>();
            foreach (var e in events.Where(e => e.At > after).OrderBy(e => e.At))
            {
                var who = string.IsNullOrEmpty(e.Actor) ? "?" : e.Actor;
                var status = e.Label is not null && e.Label.StartsWith("status:", StringComparison.Ordinal);
                switch (e.Event)
                {
                    // The hand-off note of whoever settled it (the commit and what is left out) is not a follow-up.
                    case "commented" when settledAt is { } handedOff && e.Actor == settledBy && e.At - handedOff <= HandOffWindow:
                        break;
                    case "commented" when (e.Body ?? "").IndexOf(SystemCommentMarker, StringComparison.Ordinal) < 0:
                        changes.Add((e.At, "comment by " + who + ": " + Clip(Regex.Replace(e.Body ?? "", @"\s+", " "), 140), e.Url));
                        break;
                    case "reopened":
                        changes.Add((e.At, "reopened by " + who, null));
                        break;
                    case "labeled" when !status:
                        changes.Add((e.At, "label added: " + e.Label, null));
                        break;
                    case "unlabeled" when !status:
                        changes.Add((e.At, "label removed: " + e.Label, null));
                        break;
                    case "unlabeled" when IsSettledLabel(e.Label) && issue.IsOpen && !IsSettledLabel(issue.Status ?? ""):
                        changes.Add((e.At, e.Label + " removed by " + who, null));
                        break;
                    case "renamed":
                        changes.Add((e.At, "retitled by " + who, null));
                        break;
                }
            }
            return changes;
        }

        /// <summary>The commits of a <c>git log --format=%h%x09%s%x09%b%x1e</c> listing that mention the issue number.</summary>
        public static IReadOnlyList<string> Mentions(int number, string log)
        {
            var pattern = new Regex(@"(?<![\w/-])(GitHub\s+#|GH-|#)" + number.ToString(CultureInfo.InvariantCulture) + @"(?!\d)");
            return (log ?? "").Split('\x1e').Select(c => c.Trim()).Where(c => c.Length > 0 && pattern.IsMatch(c))
                .Select(c => { var parts = c.Split('\t'); return parts[0] + " " + (parts.Length > 1 ? parts[1] : ""); }).ToArray();
        }

        public static IReadOnlyList<GithubIssueRow> ParseIssues(string json)
        {
            var rows = new List<GithubIssueRow>();
            foreach (var item in JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json)!.AsArray())
            {
                var labels = item!["labels"]?.AsArray().Select(l => (string)l!["name"]).Where(n => n is not null).ToArray() ?? Array.Empty<string>();
                rows.Add(new GithubIssueRow((int)item["number"]!, (string)item["title"] ?? "", (string)item["state"] ?? "OPEN", labels,
                    Time(item["updatedAt"]) ?? DateTimeOffset.MinValue, Time(item["createdAt"]) ?? DateTimeOffset.MinValue, Time(item["closedAt"])));
            }
            return rows;
        }

        /// <summary>The events of a <c>gh api --paginate --slurp</c> timeline (an array of pages).</summary>
        public static IReadOnlyList<GithubIssueEvent> ParseTimeline(string json)
        {
            var events = new List<GithubIssueEvent>();
            var root = JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json)!.AsArray();
            var items = root.Count > 0 && root[0] is JsonArray ? root.SelectMany(page => page!.AsArray()) : root;
            foreach (var e in items)
            {
                if (e is null)
                    continue;
                var at = Time(e["created_at"]) ?? Time(e["submitted_at"]);
                if (at is null)
                    continue;
                events.Add(new GithubIssueEvent((string)e["event"] ?? "", at.Value, (string)e["actor"]?["login"] ?? (string)e["user"]?["login"],
                    (string)e["label"]?["name"], (string)e["body"], (string)e["html_url"]));
            }
            return events;
        }

        private static DateTimeOffset? Time(JsonNode node) =>
            node is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
                ? t : null;

        private static string Clip(string s, int n) => s.Length > n ? s.Substring(0, n - 3) + "..." : s;

        /// <summary>
        /// Prints the queue. <paramref name="gh"/> runs gh with the arguments and returns stdout (throwing on failure);
        /// <paramref name="git"/> runs git and returns stdout, or "" on failure.
        /// </summary>
        public static int Run(GithubIssueQueueOptions options, Func<string[], string> gh, Func<string[], string> git, TextWriter output, TextWriter error,
            DateTimeOffset now)
        {
            try
            {
                return RunCore(options, gh, git, output, now);
            }
            catch (GithubIssueQueueException ex)
            {
                error.WriteLine(ex.Message);
                return 1;
            }
        }

        private static int RunCore(GithubIssueQueueOptions options, Func<string[], string> gh, Func<string[], string> git, TextWriter output, DateTimeOffset now)
        {
            const string fields = "number,title,labels,state,updatedAt,createdAt,closedAt";
            var open = ParseIssues(gh(new[] { "issue", "list", "--state", "open", "--limit", "500", "--json", fields }));
            var since = now.AddDays(-options.SinceDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var recent = ParseIssues(gh(new[] { "issue", "list", "--state", "all", "--limit", "300", "--search", "updated:>=" + since, "--json", fields }));

            var gitDir = git(new[] { "rev-parse", "--git-common-dir" }).Trim();
            var statePath = options.StateFile ?? Path.Combine(gitDir.Length > 0 ? gitDir : ".git", "github-issue-queue.json");
            var seen = ReadState(statePath);

            var followUps = new List<GithubIssueFollowUp>();
            foreach (var issue in recent.OrderBy(i => i.Number))
            {
                var candidate = !issue.IsOpen || IsSettledLabel(issue.Status ?? "") || issue.ClosedAt is not null;
                if (!candidate)
                    continue;
                var events = ParseTimeline(gh(new[] { "api", "--paginate", "--slurp", "repos/{owner}/{repo}/issues/" + issue.Number + "/timeline?per_page=100" }));
                var changes = Changes(issue, events, seen.TryGetValue(issue.Number, out var at) ? at : null);
                if (changes.Count > 0)
                    followUps.Add(new GithubIssueFollowUp(issue, changes));
            }

            git(new[] { "fetch", "-q", "origin" });
            var log = git(new[] { "log", "origin/master", "--since=30.days", "--format=%h%x09%s%x09%b%x1e" });
            var backlog = open.Where(i => i.Status == "status:backlog").OrderBy(i => i.Number).ToArray();
            var untriaged = open.Where(i => i.Status is null).OrderBy(i => i.Number).ToArray();
            var inProgress = open.Where(i => i.Status == "status:in-progress").OrderBy(i => i.Number).ToArray();

            if (options.MarkSeen)
            {
                foreach (var f in followUps.Where(f => options.MarkOnly.Count == 0 || options.MarkOnly.Contains(f.Issue.Number)))
                    seen[f.Issue.Number] = now;
                foreach (var n in options.MarkOnly)
                    seen[n] = now;
                WriteState(statePath, seen);
            }

            if (options.Json)
            {
                var doc = new JsonObject
                {
                    ["followUps"] = new JsonArray(followUps.Select(f => (JsonNode)new JsonObject
                    {
                        ["number"] = f.Issue.Number, ["title"] = f.Issue.Title, ["state"] = f.Issue.State, ["status"] = f.Issue.Status,
                        ["changes"] = new JsonArray(f.Changes.Select(c => (JsonNode)new JsonObject { ["at"] = c.At.ToString("o"), ["what"] = c.What, ["url"] = c.Url }).ToArray()),
                    }).ToArray()),
                    ["backlog"] = new JsonArray(backlog.Select(b => (JsonNode)new JsonObject
                    {
                        ["number"] = b.Number, ["title"] = b.Title, ["mentions"] = new JsonArray(Mentions(b.Number, log).Select(m => (JsonNode)m).ToArray()),
                    }).ToArray()),
                    ["untriaged"] = new JsonArray(untriaged.Select(u => (JsonNode)new JsonObject { ["number"] = u.Number, ["title"] = u.Title }).ToArray()),
                    ["inProgress"] = new JsonArray(inProgress.Select(p => (JsonNode)new JsonObject { ["number"] = p.Number, ["title"] = p.Title }).ToArray()),
                };
                output.WriteLine(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            output.WriteLine("FOLLOW-UP (status:review/done or closed, changed since; issues updated in the last " + options.SinceDays + " days): " + followUps.Count);
            foreach (var f in followUps)
            {
                output.WriteLine("  #" + f.Issue.Number + " [" + f.Issue.State.ToLowerInvariant() + (f.Issue.Status is null ? "" : " " + f.Issue.Status) + "] " + Clip(f.Issue.Title, 110));
                foreach (var c in f.Changes)
                    output.WriteLine("      " + c.At.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " " + c.What + (c.Url is null ? "" : " " + c.Url));
            }
            output.WriteLine();
            output.WriteLine("PICK UP (open status:backlog, lowest first): " + backlog.Length);
            foreach (var b in backlog)
            {
                output.WriteLine("  #" + b.Number + " " + Clip(b.Title, 110));
                foreach (var m in Mentions(b.Number, log).Take(3))
                    output.WriteLine("      already mentioned on origin/master: " + Clip(m, 120));
            }
            output.WriteLine();
            output.WriteLine("UNTRIAGED (open, no status label): " + untriaged.Length);
            foreach (var u in untriaged)
                output.WriteLine("  #" + u.Number + " " + Clip(u.Title, 110) + " (opened " + u.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ")");
            output.WriteLine();
            output.WriteLine("IN PROGRESS: " + inProgress.Length);
            foreach (var p in inProgress)
                output.WriteLine("  #" + p.Number + " " + Clip(p.Title, 110) + " (updated " + p.UpdatedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ")");
            if (options.MarkSeen)
                output.WriteLine("Marked follow-up activity as seen in " + statePath + ".");
            return 0;
        }

        private static Dictionary<int, DateTimeOffset> ReadState(string path)
        {
            var seen = new Dictionary<int, DateTimeOffset>();
            if (!File.Exists(path))
                return seen;
            var node = JsonNode.Parse(File.ReadAllText(path))?["seen"] as JsonObject;
            if (node is null)
                return seen;
            foreach (var (key, value) in node)
                if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && Time(value) is { } at)
                    seen[n] = at;
            return seen;
        }

        private static void WriteState(string path, Dictionary<int, DateTimeOffset> seen)
        {
            var obj = new JsonObject();
            foreach (var (n, at) in seen.OrderBy(p => p.Key))
                obj[n.ToString(CultureInfo.InvariantCulture)] = at.ToString("o", CultureInfo.InvariantCulture);
            File.WriteAllText(path, new JsonObject { ["seen"] = obj }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
    }

    /// <summary>gh failed: the message names the command and its error.</summary>
    public sealed class GithubIssueQueueException : Exception
    {
        public GithubIssueQueueException(string message) : base(message) { }
    }
}

using System.Text.Json;
using Antiphon.Resilience;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.IssueTrackers;

public sealed partial class GitHubIssuesTracker
{
    public async Task<IReadOnlyList<ReviewLabelEvent>> ReadReviewsAsync(
        IssueTrackerConfig config, DateTime enabledAtUtc, CancellationToken ct)
    {
        var budget = ReadBudget();
        using var deadline = new CancellationTokenSource(budget.Duration, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        var token = linked.Token;
        var repo = $"repos/{RequireRepository(config)}";
        var issues = await PagesAsync($"{repo}/issues?state=open&labels=status%3Areview&",
            ResilienceOperations.GitHubReviewIssues);
        var decisions = new List<ReviewLabelEvent>();
        foreach (var number in issues.Where(i => !i.TryGetProperty("pull_request", out _)
                     && i.GetProperty("state").GetString() == "open")
                 .Select(i => i.GetProperty("number").GetInt32()).Where(n => n > 0).Distinct())
        {
            var events = await PagesAsync($"{repo}/issues/{number}/events?", ResilienceOperations.GitHubIssueEvents);
            if (Latest(events) is not { } last || last.At <= enabledAtUtc || !last.Added)
                continue;
            string? denial;
            if (config.ReviewPickupActors is { } actors)
                denial = actors.Contains(last.ActorId) ? null : "outside allowlist";
            else
            {
                if (last.Login is not { Length: > 0 } login || login.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                    continue;
                var user = await GetAsync($"{repo}/collaborators/{login}/permission", ResilienceOperations.GitHubIssuePermission);
                denial = user.GetProperty("user").GetProperty("id").GetInt64() != last.ActorId ? "account mismatch"
                    : user.GetProperty("permission").GetString() is "admin" or "write" ? null : "insufficient permission";
            }
            decisions.Add(new(number, last.Id, last.At, last.ActorId, denial));
        }
        token.ThrowIfCancellationRequested();
        return decisions;

        async Task<JsonElement> GetAsync(string path, string operation)
        {
            token.ThrowIfCancellationRequested();
            using var response = await SendAsync(config, HttpMethod.Get, path, token, operation: operation, budget: budget);
            using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return document.RootElement.Clone();
        }

        async Task<List<JsonElement>> PagesAsync(string path, string operation)
        {
            var result = new List<JsonElement>();
            for (var page = 1; ; page++)
            {
                var items = await GetAsync($"{path}per_page=100&page={page}", operation);
                result.AddRange(items.EnumerateArray());
                if (items.GetArrayLength() < 100)
                    return result;
            }
        }
    }

    public async Task<GitHubReviewEvidence> ReadEvidenceAsync(
        IssueTrackerConfig config, GitHubReviewScope scope, CancellationToken ct)
    {
        var repository = RequireRepository(config).ToLowerInvariant();
        var number = scope.Number;
        var repo = $"repos/{repository}";
        var budget = ReadBudget();
        using var deadline = new CancellationTokenSource(budget.Duration, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        var token = linked.Token;
        async Task<JsonElement> ReadAsync(string operation, string path)
        {
            scope.Require(operation, repository, number, scope.CardId);
            using var response = await SendAsync(config, HttpMethod.Get, $"{repo}/{path}", token,
                operation: ResilienceOperations.GitHubReviewEvidence, budget: budget);
            using var stream = await response.Content.ReadAsStreamAsync(token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return doc.RootElement.Clone();
        }

        static string Bound(string text) => text[..Math.Min(4000, text.Length)];
        static string? Sha(JsonElement value) =>
            value.GetString() is { Length: 40 } sha && sha.All(char.IsAsciiHexDigit) ? sha : null;

        var raw = await ReadAsync("issue", $"issues/{number}");
        if (raw.TryGetProperty("pull_request", out _) || raw.GetProperty("number").GetInt32() != number)
            throw new InvalidOperationException("Issue identity changed.");
        var issue = ParseIssue(repository, raw);
        var text = Bound(issue.Title + "\n" + issue.Description);
        string? pull = null, fix = null;
        int? pullNumber = null;
        try
        {
            // Only a same-repository timeline reference can select a PR. Never dereference a URL in prose.
            var timeline = await ReadAsync("pull", $"issues/{number}/timeline?per_page=100");
            var candidates = timeline.EnumerateArray()
                .Where(e => e.GetProperty("event").GetString() == "cross-referenced")
                .Select(e => e.GetProperty("source").GetProperty("issue"))
                .Where(i => i.TryGetProperty("pull_request", out _) && string.Equals(
                    i.GetProperty("repository").GetProperty("full_name").GetString(), repository, StringComparison.OrdinalIgnoreCase))
                .Select(i => i.GetProperty("number").GetInt32()).Where(n => n > 0).Distinct().ToArray();
            if (candidates is [var pr] && timeline.GetArrayLength() < 100)
            {
                var data = await ReadAsync("pull", $"pulls/{pr}");
                if (data.GetProperty("number").GetInt32() == pr && data.GetProperty("merged").GetBoolean()
                    && string.Equals(data.GetProperty("base").GetProperty("repo").GetProperty("full_name").GetString(),
                        repository, StringComparison.OrdinalIgnoreCase))
                {
                    pull = Bound(data.GetProperty("title").GetString() + "\n" + data.GetProperty("body").GetString());
                    pullNumber = pr;
                    fix = Sha(data.GetProperty("merge_commit_sha"));
                }
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }

        async Task<ReviewRefEvidence> ObserveAsync(bool master)
        {
            var name = master ? "master" : "rc/unknown";
            string? tip = null;
            try
            {
                if (master)
                {
                    var head = await ReadAsync("refs", "git/ref/heads/master");
                    if (head.GetProperty("ref").GetString() == "refs/heads/master")
                        tip = Sha(head.GetProperty("object").GetProperty("sha"));
                }
                else
                {
                    // Cutting a branch does not activate it. Require both the deployed line and its exact tip.
                    if (scope.ProductionRelease is not { } active || !ReviewRefEvidence.IsReleaseLine(active.Name))
                        return new(name, null, null);
                    var refs = await ReadAsync("refs", "git/matching-refs/heads/rc/");
                    if (refs.ValueKind != JsonValueKind.Array)
                        return new(name, null, null);
                    var expected = $"refs/heads/{active.Name}";
                    var matches = refs.EnumerateArray()
                        .Where(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("ref", out var path)
                            && path.ValueKind == JsonValueKind.String && path.ValueEquals(expected)).Take(2).ToArray();
                    if (matches is not [var current] || !current.TryGetProperty("object", out var target)
                        || target.ValueKind != JsonValueKind.Object || !target.TryGetProperty("sha", out var sha)
                        || sha.ValueKind != JsonValueKind.String || Sha(sha) != active.Sha)
                        return new(name, null, null);
                    name = active.Name;
                    tip = active.Sha;
                }
                if (tip != null && fix != null)
                {
                    var comparison = await ReadAsync("refs", $"compare/{fix}...{tip}?per_page=1");
                    return new(name, tip, comparison.GetProperty("status").GetString());
                }
            }
            catch (HttpRequestException ex) when (!master || ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
            catch (JsonException) when (!master) { }
            return new(name, tip, null);
        }
        return new(text, pull, pullNumber, fix, await ObserveAsync(true), await ObserveAsync(false));
    }

    private sealed record Transition(long Id, DateTime At, bool Added, long ActorId, string? Login);

    private static Transition? Latest(IEnumerable<JsonElement> events)
    {
        var transitions = new Dictionary<long, Transition>();
        foreach (var e in events)
        {
            var action = e.GetProperty("event").GetString();
            if (action is not ("labeled" or "unlabeled")
                || !string.Equals(e.GetProperty("label").GetProperty("name").GetString(), "status:review",
                    StringComparison.OrdinalIgnoreCase))
                continue;

            // An unordered transition could supersede any earlier grant. Never substitute the poll time.
            if (!e.TryGetProperty("created_at", out var date) || date.ValueKind != JsonValueKind.String
                || !date.TryGetDateTime(out var at) || at.Kind != DateTimeKind.Utc
                || !e.TryGetProperty("id", out var key) || !key.TryGetInt64(out var id) || id <= 0)
                return null;
            long actorId = 0;
            string? login = null;
            if (e.TryGetProperty("actor", out var actor) && actor.ValueKind == JsonValueKind.Object)
            {
                if (actor.TryGetProperty("id", out var user)) user.TryGetInt64(out actorId);
                if (actor.TryGetProperty("login", out var name)) login = name.GetString();
            }
            var transition = new Transition(id, at, action == "labeled", actorId, login);
            if (transitions.TryGetValue(id, out var prior) && prior != transition)
                return null;
            transitions[id] = transition;
        }
        var latest = transitions.Values.OrderByDescending(t => t.At).Take(2).ToArray();
        return latest.Length == 0 || latest[0].ActorId <= 0
            || (latest.Length == 2 && latest[0].At == latest[1].At) ? null : latest[0];
    }
}

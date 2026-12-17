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

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Antiphon.Resilience;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Infrastructure.Resilience;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Infrastructure.IssueTrackers;

public sealed partial class GitHubIssuesTracker : IBidirectionalIssueTracker, IGitHubReviewPickupReader
{
    private readonly HttpClient _httpClient;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly TimeProvider _time;
    private readonly IOptionsMonitor<ResilienceSettings>? _resilience;

    public GitHubIssuesTracker(
        HttpClient httpClient,
        IHttpClientFactory? httpClientFactory = null,
        TimeProvider? time = null,
        IOptionsMonitor<ResilienceSettings>? resilience = null)
    {
        _httpClient = httpClient;
        _httpClientFactory = httpClientFactory;
        _time = time ?? TimeProvider.System;
        _resilience = resilience;
    }

    /// <summary>CARD-2882: pages of <c>per_page=100</c> followed for one state. The next link, not a short page, ends the list.</summary>
    public const int MaxIssueListPages = 10;

    public TrackerKind Kind => TrackerKind.GitHubIssues;

    /// <inheritdoc cref="IIssueTracker.ListLimitNotice"/>
    public string? ListLimitNotice { get; private set; }

    public Task<IReadOnlyList<TrackedIssue>> FetchCandidatesAsync(
        IssueTrackerConfig config,
        CancellationToken ct) =>
        FetchByStatesAsync(config, config.ActiveStates, ct);

    public async Task<IReadOnlyList<TrackedIssue>> FetchByStatesAsync(
        IssueTrackerConfig config,
        IReadOnlyList<string> states,
        CancellationToken ct)
    {
        ListLimitNotice = null;
        var repository = RequireRepository(config);
        var issues = new List<TrackedIssue>();
        // An issue that moves to a later page while the pages are read is offered twice.
        var listed = new HashSet<string>(StringComparer.Ordinal);
        var budget = ReadBudget();
        var pagesRead = 0;
        foreach (var state in states.Count == 0 ? ["open"] : states)
        {
            // The first address stays the one-page request. Later addresses are GitHub's own next link.
            string? next = $"repos/{repository}/issues?state={Uri.EscapeDataString(state)}&per_page=100";
            for (var page = 1; next is not null; page++)
            {
                HttpResponseMessage response;
                try
                {
                    response = await SendAsync(
                        config, HttpMethod.Get, next, ct, operation: ResilienceOperations.GitHubIssuesByStates, budget: budget);
                }
                catch (Exception ex) when (pagesRead > 0 && IsIncompleteList(ex, ct))
                {
                    throw IncompleteList(page, ListStopReason(ex), ex);
                }

                using (response)
                {
                    JsonDocument doc;
                    try
                    {
                        using var stream = await response.Content.ReadAsStreamAsync(ct);
                        doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                    }
                    catch (Exception ex) when (pagesRead > 0 && IsIncompleteList(ex, ct))
                    {
                        throw IncompleteList(page, ListStopReason(ex), ex);
                    }

                    using (doc)
                    {
                        foreach (var issue in doc.RootElement.EnumerateArray())
                        {
                            if (issue.TryGetProperty("pull_request", out _))
                                continue;

                            var parsed = ParseIssue(repository, issue);
                            if (listed.Add(parsed.ExternalId))
                                issues.Add(parsed);
                        }
                    }

                    pagesRead++;
                    var following = NextPage(response);
                    if (following is not null && page >= MaxIssueListPages)
                    {
                        ListLimitNotice =
                            $"GitHub issue list reached its limit of {MaxIssueListPages} pages. Later issues were not read, and issues that were not listed were not treated as gone.";
                        next = null;
                    }
                    else if (following is not null && !IsOnTracker(config, following))
                    {
                        throw IncompleteList(page + 1, "its address is on another server");
                    }
                    else
                    {
                        next = following;
                    }
                }
            }
        }

        return issues;
    }

    /// <summary>
    /// Fails when one of the issues is missing or belongs to another repository. A transferred issue is left out: GitHub
    /// answers with another one.
    /// </summary>
    public async Task<IReadOnlyList<TrackedIssue>> FetchByIdsAsync(
        IssueTrackerConfig config,
        IReadOnlyList<string> externalIds,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var issues = new List<TrackedIssue>();
        var budget = ReadBudget();
        string? name = null;
        foreach (var externalId in externalIds)
        {
            var (issue, home) = await FetchIssueAsync(config, repository, externalId, budget, ct);
            if (issue is null || !IsNumber(issue, externalId))
                continue;
            if (home == NormalizeRepository(repository)
                || home == (name ??= await FetchRepositoryNameAsync(config, repository, budget, ct)))
                issues.Add(issue);
        }

        return issues;
    }

    /// <summary>
    /// CARD-2879: 404, 410, or a 301 that was not followed, for one issue, or an answer from another place, mean that the issue is gone. That holds only
    /// while the repository itself answers, so one listing at the end confirms all of them, however many they are; it also
    /// tells a transferred issue from a renamed repository, which sends every address on under the same numbers. Any other
    /// failure, and a failing listing, fails the lookup as in <see cref="FetchByIdsAsync"/>. An issue of another repository
    /// than the configured one is gone without a request: here its number is an unrelated issue.
    /// </summary>
    public async Task<TrackedIssueLookup> LookUpByIdsAsync(
        IssueTrackerConfig config,
        IReadOnlyList<string> externalIds,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var issues = new List<TrackedIssue>();
        var gone = new List<GoneIssue>();
        var elsewhere = new List<(string AskedId, TrackedIssue Issue, string Repository)>();
        var budget = ReadBudget();
        foreach (var externalId in externalIds)
        {
            if (!IsIn(repository, externalId))
            {
                gone.Add(new GoneIssue(
                    externalId, $"belongs to {externalId[..externalId.LastIndexOf('#')]}, and the board names {repository}"));
                continue;
            }

            try
            {
                var (issue, home) = await FetchIssueAsync(config, repository, externalId, budget, ct);
                if (issue is null)
                    continue;
                if (home == NormalizeRepository(repository) && IsNumber(issue, externalId))
                    issues.Add(issue);
                else
                    elsewhere.Add((externalId, issue, home));
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.MovedPermanently)
            {
                gone.Add(new GoneIssue(
                    externalId, $"GitHub answers {(int)ex.StatusCode} for this issue (deleted, moved or not visible)"));
            }
        }

        if (elsewhere.Count == 0 && gone.All(issue => !IsIn(repository, issue.ExternalId)))
            return new TrackedIssueLookup(issues, gone);

        var name = await FetchRepositoryNameAsync(config, repository, budget, ct);
        foreach (var (askedId, issue, home) in elsewhere)
        {
            if (home == name && IsNumber(issue, askedId))
                issues.Add(issue);
            else
                gone.Add(new GoneIssue(askedId, $"transferred to {home}{issue.ExternalKey}"));
        }

        return new TrackedIssueLookup(issues, gone);
    }

    /// <summary>The issue, or null for a pull request, and the repository it is in now.</summary>
    private async Task<(TrackedIssue? Issue, string Repository)> FetchIssueAsync(
        IssueTrackerConfig config, string repository, string externalId, ResilienceBudget budget, CancellationToken ct)
    {
        using var response = await SendAsync(
            config, HttpMethod.Get, $"repos/{repository}/issues/{NumberIn(repository, externalId)}", ct,
            operation: ResilienceOperations.GitHubIssuesByIds, budget: budget);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var home = ParseRepository(doc.RootElement) ?? NormalizeRepository(repository);
        return (doc.RootElement.TryGetProperty("pull_request", out _) ? null : ParseIssue(repository, doc.RootElement), home);
    }

    /// <summary>The repository's present name, from its newest issue; the configured one when it has no issue.</summary>
    private async Task<string> FetchRepositoryNameAsync(
        IssueTrackerConfig config, string repository, ResilienceBudget budget, CancellationToken ct)
    {
        using var response = await SendAsync(
            config, HttpMethod.Get, $"repos/{repository}/issues?state=all&per_page=1", ct,
            operation: ResilienceOperations.GitHubIssuesByStates, budget: budget);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.EnumerateArray().Select(ParseRepository).FirstOrDefault() ?? NormalizeRepository(repository);
    }

    private static bool IsNumber(TrackedIssue issue, string externalId) =>
        issue.ExternalKey == $"#{ParseIssueNumber(externalId)}";

    /// <summary><c>owner/repo</c> from the issue's <c>repository_url</c>, <c>https://api.github.com/repos/owner/repo</c>.</summary>
    private static string? ParseRepository(JsonElement issue)
    {
        const string marker = "/repos/";
        return issue.TryGetProperty("repository_url", out var value)
            && value.GetString() is { } url
            && url.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase) is >= 0 and var at
                ? NormalizeRepository(url[(at + marker.Length)..])
                : null;
    }

    public Task<IReadOnlyList<TrackedIssueComment>> FetchCommentsSinceAsync(
        IssueTrackerConfig config,
        DateTime? since,
        CancellationToken ct) =>
        ListCommentsAsync(config, "issues/comments?per_page=100&sort=created&direction=asc", since, ct);

    // One issue's comments come in the order of their ids; that endpoint knows no sort.
    public Task<IReadOnlyList<TrackedIssueComment>> FetchIssueCommentsSinceAsync(
        IssueTrackerConfig config,
        string externalId,
        DateTime since,
        CancellationToken ct) =>
        ListCommentsAsync(config, $"issues/{NumberIn(RequireRepository(config), externalId)}/comments?per_page=100", since, ct);

    private async Task<IReadOnlyList<TrackedIssueComment>> ListCommentsAsync(
        IssueTrackerConfig config,
        string resource,
        DateTime? since,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var comments = new List<TrackedIssueComment>();
        var budget = ReadBudget();
        var page = 1;
        while (true)
        {
            var path = new StringBuilder($"repos/{repository}/{resource}&page={page}");
            if (since is DateTime sinceUtc)
            {
                path.Append("&since=")
                    .Append(Uri.EscapeDataString(sinceUtc.ToUniversalTime().ToString("o")));
            }

            using var response = await SendAsync(
            config, HttpMethod.Get, path.ToString(), ct,
            operation: ResilienceOperations.GitHubIssuesComments, budget: budget);
            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var pageCount = 0;
            foreach (var comment in doc.RootElement.EnumerateArray())
            {
                pageCount++;
                if (!TryParseComment(repository, comment, out var parsed) || parsed is null)
                    continue;

                comments.Add(parsed);
            }

            if (pageCount < 100)
                break;

            page++;
        }

        return comments;
    }

    public async Task<TrackedIssueComment> PostCommentAsync(
        IssueTrackerConfig config,
        string externalId,
        string body,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var number = NumberIn(repository, externalId);
        var payload = JsonSerializer.Serialize(new { body });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await SendAsync(
            config,
            HttpMethod.Post,
            $"repos/{repository}/issues/{number}/comments",
            ct,
            content);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (!TryParseComment(repository, doc.RootElement, out var parsed) || parsed is null)
            throw new InvalidOperationException("GitHub comment POST returned an unparseable body.");

        return parsed with { IssueExternalId = NormalizeExternalId(repository, number) };
    }

    public async Task AddLabelsAsync(
        IssueTrackerConfig config,
        string externalId,
        IReadOnlyList<string> labels,
        CancellationToken ct)
    {
        if (labels.Count == 0)
            return;

        var repository = RequireRepository(config);
        var number = NumberIn(repository, externalId);
        var payload = JsonSerializer.Serialize(new { labels });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await SendAsync(
            config,
            HttpMethod.Post,
            $"repos/{repository}/issues/{number}/labels",
            ct,
            content);
        // Discard body — caller already knows the desired set.
        _ = response;
    }

    public async Task RemoveLabelAsync(
        IssueTrackerConfig config,
        string externalId,
        string label,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var number = NumberIn(repository, externalId);
        using var response = await SendAsync(
            config,
            HttpMethod.Delete,
            $"repos/{repository}/issues/{number}/labels/{Uri.EscapeDataString(label)}",
            ct);
        _ = response;
    }

    public async Task ReplaceLabelsAsync(
        IssueTrackerConfig config,
        string externalId,
        IReadOnlyList<string> labels,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var number = NumberIn(repository, externalId);
        var payload = JsonSerializer.Serialize(new { labels });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await SendAsync(
            config,
            HttpMethod.Patch,
            $"repos/{repository}/issues/{number}",
            ct,
            content);
        _ = response;
    }

    public async Task SetStateAsync(
        IssueTrackerConfig config,
        string externalId,
        string state,
        string? stateReason,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var number = NumberIn(repository, externalId);
        object payload = string.IsNullOrWhiteSpace(stateReason)
            ? new { state }
            : new { state, state_reason = stateReason };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await SendAsync(
            config,
            HttpMethod.Patch,
            $"repos/{repository}/issues/{number}",
            ct,
            content);
        _ = response;
    }

    public async Task<TrackedIssue> CreateIssueAsync(
        IssueTrackerConfig config,
        string title,
        string body,
        IReadOnlyList<string> labels,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var payload = JsonSerializer.Serialize(new { title, body, labels });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await SendAsync(
            config,
            HttpMethod.Post,
            $"repos/{repository}/issues",
            ct,
            content);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseIssue(repository, doc.RootElement);
    }

    public async Task UpdateIssueContentAsync(
        IssueTrackerConfig config,
        string externalId,
        string title,
        string body,
        CancellationToken ct)
    {
        var repository = RequireRepository(config);
        var number = NumberIn(repository, externalId);
        var payload = JsonSerializer.Serialize(new { title, body });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await SendAsync(
            config,
            HttpMethod.Patch,
            $"repos/{repository}/issues/{number}",
            ct,
            content);
        _ = response;
    }

    private async Task<HttpResponseMessage> SendAsync(
        IssueTrackerConfig config,
        HttpMethod method,
        string path,
        CancellationToken ct,
        HttpContent? content = null,
        string? operation = null,
        ResilienceBudget? budget = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseUri(config), path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Antiphon", "1.0"));
        if (ResolveToken(config) is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (content is not null)
            request.Content = content;

        var client = _httpClient;
        if (operation is not null)
        {
            ResilienceRequest.Stamp(request, operation, budget ?? ReadBudget());
            client = ResilienceReadClients.Select(
                _httpClientFactory, _httpClient, ResilienceClientNames.GitHubIssuesRead);
        }

        var response = await client.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Forbidden && await IsRateLimitedAsync(response, ct))
        {
            response.Dispose();
            throw new TrackerRateLimitedException("GitHub limits the number of requests: 403 (Forbidden).");
        }

        try
        {
            response.EnsureSuccessStatusCode();
        }
        catch
        {
            response.Dispose();
            throw;
        }

        return response;
    }

    /// <summary>CARD-2882: the <c>rel="next"</c> URL from a GitHub <c>Link</c> header, or null when this page is the last.</summary>
    private static string? NextPage(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var values))
            return null;

        foreach (var value in values)
        {
            foreach (var part in value.Split(','))
            {
                var pieces = part.Split(';');
                if (pieces.Length < 2 || !pieces.Skip(1).Any(IsNextRel))
                    continue;

                var url = pieces[0].Trim();
                if (url.Length >= 2 && url[0] == '<' && url[^1] == '>')
                    url = url[1..^1].Trim();
                if (url.Length > 0)
                    return url;
            }
        }

        return null;
    }

    private static bool IsNextRel(string piece)
    {
        var rel = piece.Trim();
        return rel.Equals("rel=\"next\"", StringComparison.OrdinalIgnoreCase)
            || rel.Equals("rel=next", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A failure after at least one page. The caller cancelling the run is not one.</summary>
    private static bool IsIncompleteList(Exception ex, CancellationToken ct) =>
        ex is JsonException or HttpRequestException
        || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    /// <summary>Every request carries the token, which belongs to the configured server only.</summary>
    private static bool IsOnTracker(IssueTrackerConfig config, string url)
    {
        var baseUri = BaseUri(config);
        return Uri.TryCreate(baseUri, url, out var target)
            && target.GetLeftPart(UriPartial.Authority) == baseUri.GetLeftPart(UriPartial.Authority);
    }

    private static Uri BaseUri(IssueTrackerConfig config) => new(config.BaseUrl.TrimEnd('/') + "/");

    private static IssueListIncompleteException IncompleteList(int page, string reason, Exception? ex = null) =>
        new(
            $"GitHub issue list stopped on page {page}: {reason}. This run is incomplete, so issues that were not listed were left as they are.",
            ex);

    private static string ListStopReason(Exception ex) => ex switch
    {
        TrackerRateLimitedException => "403 (rate limit)",
        HttpRequestException { StatusCode: { } status } => ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture),
        OperationCanceledException => "the request timed out",
        _ => "the page could not be read",
    };

    /// <summary>
    /// CARD-2879: GitHub answers 403 for "too many requests" as well as for "you may not". The secondary limit can come
    /// without either header; then only the text says so.
    /// </summary>
    private static async Task<bool> IsRateLimitedAsync(HttpResponseMessage response, CancellationToken ct) =>
        response.Headers.RetryAfter is not null
        || (response.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.FirstOrDefault()?.Trim() == "0")
        || (await response.Content.ReadAsStringAsync(ct)).Contains("rate limit", StringComparison.OrdinalIgnoreCase);

    private ResilienceBudget ReadBudget() =>
        ResilienceBudget.Start(_time, _resilience?.CurrentValue ?? new ResilienceSettings(), profile: null);

    private static TrackedIssue ParseIssue(string repository, JsonElement issue)
    {
        var labels = issue.TryGetProperty("labels", out var labelsElement)
            ? labelsElement.EnumerateArray()
                .Select(label => label.GetProperty("name").GetString() ?? string.Empty)
                .Where(label => !string.IsNullOrWhiteSpace(label))
                .Select(label => label.Trim().ToLowerInvariant())
                .ToList()
            : [];

        var number = issue.GetProperty("number").GetInt32();
        return new TrackedIssue(
            ExternalId: NormalizeExternalId(repository, number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ExternalKey: $"#{number}",
            Title: issue.GetProperty("title").GetString() ?? string.Empty,
            Description: issue.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty,
            State: issue.GetProperty("state").GetString() ?? "open",
            Priority: ParsePriority(labels),
            Labels: labels,
            BlockedByExternalIds: [],
            Url: issue.TryGetProperty("html_url", out var url) ? url.GetString() ?? string.Empty : string.Empty,
            RawPayloadJson: issue.GetRawText(),
            Author: ParseAuthor(issue),
            ClosedAt: ParseClosedAt(issue));
    }

    private static DateTime? ParseClosedAt(JsonElement issue) =>
        issue.TryGetProperty("closed_at", out var value)
        && value.GetString() is { Length: > 0 } raw
        && DateTimeOffset.TryParse(raw, out var closed)
            ? closed.UtcDateTime
            : null;

    private static string? ParseAuthor(JsonElement issue)
    {
        if (issue.TryGetProperty("user", out var user)
            && user.TryGetProperty("login", out var login))
        {
            var value = login.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        return null;
    }

    private static bool TryParseComment(
        string repository,
        JsonElement comment,
        out TrackedIssueComment? parsed)
    {
        parsed = null;
        if (!comment.TryGetProperty("id", out var idElement))
            return false;

        var commentId = idElement.ValueKind == JsonValueKind.Number
            ? idElement.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
            : idElement.GetString();
        if (string.IsNullOrWhiteSpace(commentId))
            return false;

        var issueExternalId = string.Empty;
        if (comment.TryGetProperty("issue_url", out var issueUrl)
            && issueUrl.GetString() is { Length: > 0 } issueUrlValue
            && TryDeriveIssueExternalId(repository, issueUrlValue, out var derived))
        {
            issueExternalId = derived;
        }

        var author = comment.TryGetProperty("user", out var user)
            && user.TryGetProperty("login", out var login)
                ? login.GetString() ?? string.Empty
                : string.Empty;

        parsed = new TrackedIssueComment(
            ExternalCommentId: commentId,
            IssueExternalId: issueExternalId,
            Author: author,
            Body: comment.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty,
            Url: comment.TryGetProperty("html_url", out var htmlUrl) ? htmlUrl.GetString() ?? string.Empty : string.Empty,
            CreatedAt: ParseGitHubTimestamp(comment, "created_at"),
            UpdatedAt: ParseGitHubTimestamp(comment, "updated_at"));
        return true;
    }

    private static bool TryDeriveIssueExternalId(string repository, string issueUrl, out string externalId)
    {
        externalId = string.Empty;
        // https://api.github.com/repos/owner/repo/issues/42
        var marker = "/issues/";
        var idx = issueUrl.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return false;

        var number = issueUrl[(idx + marker.Length)..].Trim('/').Split('/')[0];
        if (string.IsNullOrWhiteSpace(number))
            return false;

        externalId = NormalizeExternalId(repository, number);
        return true;
    }

    private static DateTime ParseGitHubTimestamp(JsonElement element, string property)
    {
        if (element.TryGetProperty(property, out var value)
            && value.GetString() is { Length: > 0 } raw
            && DateTimeOffset.TryParse(raw, out var dto))
        {
            return dto.UtcDateTime;
        }

        return DateTime.UtcNow;
    }

    private static int ParsePriority(IReadOnlyList<string> labels)
    {
        foreach (var label in labels)
        {
            var normalized = label.Trim().ToLowerInvariant();
            if (normalized.StartsWith("priority:", StringComparison.Ordinal)
                || normalized.StartsWith("priority/", StringComparison.Ordinal))
            {
                var value = normalized[(normalized.IndexOfAny([':', '/']) + 1)..].Trim();
                if (int.TryParse(value, out var numeric))
                    return numeric;

                return value switch
                {
                    "critical" => 5,
                    "high" => 4,
                    "medium" => 2,
                    "low" => 1,
                    _ => 0
                };
            }

            if (normalized.Length == 2
                && normalized[0] == 'p'
                && int.TryParse(normalized[1..], out var pValue))
            {
                return Math.Max(0, 5 - pValue);
            }
        }

        return 0;
    }

    private static string RequireRepository(IssueTrackerConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Repository))
            throw new ValidationException("tracker.repository", "GitHub Issues tracker requires repository in 'owner/repo' format.");

        return config.Repository.Trim();
    }

    private static string NormalizeRepository(string repository) =>
        repository.Trim().Trim('/').ToLowerInvariant();

    private static string NormalizeExternalId(string repository, string number) =>
        $"{NormalizeRepository(repository)}#{number.Trim().TrimStart('#')}";

    // An id that names no repository is one of the configured repository.
    private static bool IsIn(string repository, string externalId) =>
        externalId.LastIndexOf('#') is var hash
        && (hash <= 0 || NormalizeRepository(externalId[..hash]) == NormalizeRepository(repository));

    /// <summary>For the address of a request. The same number in another repository is an unrelated issue (CARD-2879).</summary>
    private static string NumberIn(string repository, string externalId) =>
        IsIn(repository, externalId)
            ? ParseIssueNumber(externalId)
            : throw new InvalidOperationException($"{externalId} is not an issue of {repository}.");

    private static string ParseIssueNumber(string externalId)
    {
        var normalized = externalId.Trim();
        var hashIndex = normalized.LastIndexOf('#');
        return hashIndex >= 0
            ? normalized[(hashIndex + 1)..]
            : normalized.TrimStart('#');
    }

    /// <summary>
    /// Prefer <see cref="IssueTrackerConfig.ResolvedToken"/> (CARD-0166); fall back to env var
    /// for callers that have not yet run <c>TrackerTokenResolver</c>.
    /// </summary>
    private static string? ResolveToken(IssueTrackerConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.ResolvedToken))
            return config.ResolvedToken;

        return string.IsNullOrWhiteSpace(config.ApiKeyEnv)
            ? null
            : Environment.GetEnvironmentVariable(config.ApiKeyEnv);
    }
}

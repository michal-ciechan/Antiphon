using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #324: what Antiphon holds about one tracked pull request, kept in the store (namespace <see cref="ReviewPrStates.Namespace"/>).
/// Events write it straight from their payloads, with no API call; reads of the pull request write what they saw; the daily reconcile
/// compares it with the host. The ETag of each resource is kept with its answer in the <c>code-host</c> namespace, which a conditional
/// read needs anyway.
/// </summary>
public sealed record ReviewPrState
{
    /// <summary>The repository identity key (<c>{issuer}|{id}</c>).</summary>
    public string RepositoryKey { get; init; } = "";
    public string Repo { get; init; } = "";
    public int Number { get; init; }

    /// <summary><c>open</c>, <c>closed</c> or <c>merged</c>.</summary>
    public string? State { get; init; }
    public string? HeadSha { get; init; }
    public string? HeadRef { get; init; }
    public string? BaseSha { get; init; }
    public string? BaseRef { get; init; }
    public string? Title { get; init; }

    /// <summary>The first 16 hex digits of the body's SHA-256 (empty body: null).</summary>
    public string? BodyHash { get; init; }
    public bool? Draft { get; init; }

    /// <summary>The host's last mergeability answer (null: not computed yet, as in most event payloads).</summary>
    public bool? Mergeable { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = [];
    public IReadOnlyList<string> RequestedReviewers { get; init; } = [];
    public IReadOnlyList<string> RequestedTeams { get; init; } = [];

    /// <summary>Each reviewer's latest review state (<c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, <c>COMMENTED</c>, <c>DISMISSED</c>).</summary>
    public IReadOnlyDictionary<string, string> Reviews { get; init; } = new Dictionary<string, string>();

    /// <summary>The newest conversation comment and review-thread comment seen (their updated time).</summary>
    public DateTimeOffset? CommentCursor { get; init; }
    public DateTimeOffset? ThreadCursor { get; init; }

    /// <summary>The checks and statuses seen for <see cref="ChecksSha"/>, by name: their conclusion or state.</summary>
    public string? ChecksSha { get; init; }
    public IReadOnlyDictionary<string, string> Checks { get; init; } = new Dictionary<string, string>();

    /// <summary>The pull request's own updated time at the host.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset RecordedAt { get; init; }

    /// <summary>What wrote it last: <c>event:{type}.{action}</c>, <c>read</c> or <c>reconcile</c>.</summary>
    public string Source { get; init; } = "";
}

/// <summary>GitHub #324: the store of <see cref="ReviewPrState"/> and how events and reads change it.</summary>
public sealed class ReviewPrStates(ILocalStore store, TimeProvider time, ILogger<ReviewPrStates> logger,
    IOptions<ReviewCodeHostCallSettings>? settings = null)
{
    /// <summary>Entries live 7 days from their last write (closed and abandoned pull requests go), then the archive keeps them 7 more.</summary>
    public const string Namespace = StoreSettings.PrState;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public static string Key(string repositoryKey, int number) => FormattableString.Invariant($"{repositoryKey}#{number}");

    public async Task<ReviewPrState?> GetAsync(string repositoryKey, int number, CancellationToken ct)
    {
        try
        {
            return (await store.GetAsync(Namespace, Key(repositoryKey, number), ct))?.Json<ReviewPrState>(Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The tracked pull requests of one repository that have a state.</summary>
    public IReadOnlyList<int> Numbers(string repositoryKey)
    {
        var prefix = repositoryKey + "#";
        return store.Enumerate(Namespace).Select(e => e.Key)
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(k.AsSpan(prefix.Length), out _))
            .Select(k => int.Parse(k.AsSpan(prefix.Length), System.Globalization.CultureInfo.InvariantCulture)).ToList();
    }

    /// <summary>Writes what a read of the pull request saw (parsed: no mergeability), and returns the state now held.</summary>
    public async Task<ReviewPrState?> RecordPullRequestAsync(string repositoryKey, CodeHostPullRequest pr, string source, CancellationToken ct)
    {
        if (pr.Number is not int number)
            return null;
        await UpdateAsync(repositoryKey, number, held => FromModel(held, pr, source), ct);
        return await GetAsync(repositoryKey, number, ct);
    }

    /// <summary>A value of the namespace that is not a pull request's state (the reconcile report), or null.</summary>
    public async Task<T?> ReadAsync<T>(string key, CancellationToken ct) where T : class
    {
        try
        {
            return (await store.GetAsync(Namespace, key, ct, includeExpired: true))?.Json<T>(Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    public async Task WriteAsync<T>(string key, T value, TimeSpan ttl, CancellationToken ct)
    {
        try
        {
            await store.PutAsync(Namespace, key, JsonSerializer.SerializeToUtf8Bytes(value, Json), new LocalStorePut(Ttl: ttl), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The store could not keep {Key}.", key);
        }
    }

    /// <summary>Writes what a read of the pull request saw (the host's JSON for it).</summary>
    public Task RecordReadAsync(string repositoryKey, JsonElement pullRequest, string source, CancellationToken ct) =>
        UpdateAsync(repositoryKey, Int(pullRequest, "number") ?? 0, state => FromPullRequest(state, pullRequest, source, mergeable: true), ct);

    /// <summary>
    /// Writes what one event's payload says about the pull requests it names: a pull request event its whole object, a review its
    /// reviewer's state, a comment the cursor, a check or status the head's summary, a push to a pull request's branch its new head.
    /// </summary>
    public async Task RecordEventAsync(string repositoryKey, ReviewWebhookEvent evt, CancellationToken ct)
    {
        if (evt.Redacted || evt.Payload.ValueKind != JsonValueKind.Object)
            return;
        var p = evt.Payload;
        var source = evt.Action is { Length: > 0 } verb ? $"event:{evt.EventType}.{verb}" : $"event:{evt.EventType}";
        try
        {
            switch (evt.EventType)
            {
                case "pull_request" when Object(p, "pull_request") is { } pr:
                    await UpdateAsync(repositoryKey, Int(pr, "number") ?? 0, s => FromPullRequest(s, pr, source, mergeable: true), ct);
                    break;
                case "pull_request_review" when Object(p, "pull_request") is { } pr:
                {
                    var login = ReviewWebhookEvents.Str(p, "review", "user", "login");
                    var reviewState = evt.Action == "dismissed" ? "DISMISSED" : ReviewWebhookEvents.Str(p, "review", "state")?.ToUpperInvariant();
                    await UpdateAsync(repositoryKey, Int(pr, "number") ?? 0, s =>
                    {
                        var next = FromPullRequest(s, pr, source, mergeable: false);
                        if (login is null || reviewState is null)
                            return next;
                        var reviews = new Dictionary<string, string>(next.Reviews, StringComparer.OrdinalIgnoreCase) { [login] = reviewState };
                        return next with { Reviews = reviews };
                    }, ct);
                    break;
                }
                case "pull_request_review_comment" or "pull_request_review_thread" when Object(p, "pull_request") is { } pr:
                {
                    var at = Time(p, "comment", "updated_at");
                    await UpdateAsync(repositoryKey, Int(pr, "number") ?? 0, s => FromPullRequest(s, pr, source, mergeable: false) with
                    {
                        ThreadCursor = Max(s?.ThreadCursor, at),
                    }, ct);
                    break;
                }
                case "issue_comment" when Object(p, "issue") is { } issue && issue.TryGetProperty("pull_request", out _):
                {
                    var at = Time(p, "comment", "updated_at");
                    if (Int(issue, "number") is { } number)
                        await UpdateAsync(repositoryKey, number, s => s! with
                        {
                            CommentCursor = Max(s?.CommentCursor, at), RecordedAt = time.GetUtcNow(), Source = source,
                        }, ct, createIfMissing: false);
                    break;
                }
                case "status" or "check_run":
                    await RecordCheckAsync(repositoryKey, evt, source, ct);
                    break;
                case "push":
                    await RecordPushAsync(repositoryKey, p, source, ct);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            logger.LogDebug(ex, "The pull request state of {Repository} was not updated from {Event}.", repositoryKey, source);
        }
    }

    /// <summary>
    /// GitHub #324: the pull request object of a <c>pull_request</c> event produced no more than <c>PayloadSeconds</c> ago, which its own
    /// refresh may read instead of the host. Null for any other event, a redacted or late one.
    /// </summary>
    public string? FreshPayload(ReviewWebhookEvent? evt, int number)
    {
        var seconds = settings?.Value.PayloadSeconds ?? 120;
        if (evt is not { EventType: "pull_request", Redacted: false, ProducedAt: { } produced } || seconds <= 0
            || time.GetUtcNow() - produced > TimeSpan.FromSeconds(seconds) || Object(evt.Payload, "pull_request") is not { } pr
            || Int(pr, "number") != number || Object(pr, "head") is null || Object(pr, "base") is null)
            return null;
        return pr.GetRawText();
    }

    /// <summary>
    /// GitHub #324: what differs between the state held and a fresh read: <c>state</c>, <c>head</c>, <c>base</c>, <c>title</c>,
    /// <c>body</c>, <c>draft</c>, <c>labels</c>, <c>reviewers</c>. Nothing held is <c>missing</c>.
    /// </summary>
    public static IReadOnlyList<string> Drift(ReviewPrState? held, ReviewPrState fresh)
    {
        if (held is null)
            return ["missing"];
        var drift = new List<string>();
        void Check(bool same, string name)
        {
            if (!same)
                drift.Add(name);
        }

        Check(held.State == fresh.State, "state");
        Check(string.Equals(held.HeadSha, fresh.HeadSha, StringComparison.OrdinalIgnoreCase), "head");
        Check(held.BaseRef == fresh.BaseRef, "base");
        Check(held.Title == fresh.Title, "title");
        Check(held.BodyHash == fresh.BodyHash, "body");
        Check(held.Draft == fresh.Draft, "draft");
        Check(held.Labels.Order(StringComparer.Ordinal).SequenceEqual(fresh.Labels.Order(StringComparer.Ordinal)), "labels");
        Check(held.RequestedReviewers.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(fresh.RequestedReviewers.Order(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase)
            && held.RequestedTeams.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(fresh.RequestedTeams.Order(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase), "reviewers");
        return drift;
    }

    /// <summary>The state a read of the pull request JSON gives, over <paramref name="held"/> (or a new one).</summary>
    public ReviewPrState FromPullRequest(ReviewPrState? held, JsonElement pr, string source, bool mergeable)
    {
        var head = Object(pr, "head");
        var @base = Object(pr, "base");
        var merged = pr.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True
            || pr.TryGetProperty("merged_at", out var at) && at.ValueKind == JsonValueKind.String;
        var state = ReviewWebhookEvents.Str(pr, "state") switch
        {
            "closed" => merged ? "merged" : "closed",
            "open" => "open",
            _ => held?.State,
        };
        var body = ReviewWebhookEvents.Str(pr, "body");
        var next = (held ?? new ReviewPrState()) with
        {
            Repo = ReviewWebhookEvents.Str(pr, "base", "repo", "full_name") ?? held?.Repo ?? "",
            Number = Int(pr, "number") ?? held?.Number ?? 0,
            State = state,
            HeadSha = head is { } h ? ReviewWebhookEvents.Str(h, "sha") : held?.HeadSha,
            HeadRef = head is { } hr ? ReviewWebhookEvents.Str(hr, "ref") : held?.HeadRef,
            BaseSha = @base is { } b ? ReviewWebhookEvents.Str(b, "sha") : held?.BaseSha,
            BaseRef = @base is { } br ? ReviewWebhookEvents.Str(br, "ref") : held?.BaseRef,
            Title = ReviewWebhookEvents.Str(pr, "title") ?? held?.Title,
            BodyHash = string.IsNullOrEmpty(body) ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..16],
            Draft = pr.TryGetProperty("draft", out var draft) ? draft.ValueKind == JsonValueKind.True : held?.Draft,
            Labels = Names(pr, "labels", "name") ?? held?.Labels ?? [],
            RequestedReviewers = Names(pr, "requested_reviewers", "login") ?? held?.RequestedReviewers ?? [],
            RequestedTeams = Names(pr, "requested_teams", "slug") ?? held?.RequestedTeams ?? [],
            UpdatedAt = Time(pr, "updated_at") ?? held?.UpdatedAt,
            RecordedAt = time.GetUtcNow(),
            Source = source,
        };
        if (mergeable && pr.TryGetProperty("mergeable", out var canMerge) && canMerge.ValueKind is JsonValueKind.True or JsonValueKind.False)
            next = next with { Mergeable = canMerge.ValueKind == JsonValueKind.True };
        if (!string.Equals(next.HeadSha, held?.HeadSha, StringComparison.OrdinalIgnoreCase) && held?.ChecksSha is not null
            && !string.Equals(held.ChecksSha, next.HeadSha, StringComparison.OrdinalIgnoreCase))
            next = next with { ChecksSha = null, Checks = new Dictionary<string, string>() };
        return next;
    }

    /// <summary>The state a parsed pull request gives, over <paramref name="held"/>; mergeability, reviews, checks and cursors are kept.</summary>
    public ReviewPrState FromModel(ReviewPrState? held, CodeHostPullRequest pr, string source)
    {
        var next = (held ?? new ReviewPrState()) with
        {
            Number = pr.Number ?? held?.Number ?? 0,
            State = pr.State switch
            {
                CodeHostPullRequestState.Merged => "merged",
                CodeHostPullRequestState.Closed => "closed",
                _ => "open",
            },
            HeadSha = pr.HeadSha,
            HeadRef = pr.HeadRef,
            BaseSha = pr.BaseSha,
            BaseRef = pr.BaseRef,
            Title = pr.Title,
            BodyHash = string.IsNullOrEmpty(pr.Description) ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(pr.Description)))[..16],
            Draft = pr.IsDraft,
            Labels = pr.Labels ?? held?.Labels ?? [],
            RequestedReviewers = pr.RequestedReviewers.Select(r => r.Login).OfType<string>().ToArray(),
            RequestedTeams = pr.RequestedReviewers.Select(r => r.TeamSlug).OfType<string>().ToArray(),
            UpdatedAt = pr.UpdatedAt is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : held?.UpdatedAt,
            RecordedAt = time.GetUtcNow(),
            Source = source,
        };
        return next;
    }

    private async Task RecordCheckAsync(string repositoryKey, ReviewWebhookEvent evt, string source, CancellationToken ct)
    {
        var p = evt.Payload;
        var (sha, name, conclusion) = evt.EventType == "status"
            ? (ReviewWebhookEvents.Str(p, "sha"), ReviewWebhookEvents.Str(p, "context"), ReviewWebhookEvents.Str(p, "state"))
            : (ReviewWebhookEvents.Str(p, "check_run", "head_sha"), ReviewWebhookEvents.Str(p, "check_run", "name"),
                ReviewWebhookEvents.Str(p, "check_run", "conclusion") ?? ReviewWebhookEvents.Str(p, "check_run", "status"));
        if (sha is null || name is null || conclusion is null)
            return;
        foreach (var number in Numbers(repositoryKey))
        {
            await UpdateAsync(repositoryKey, number, s =>
            {
                if (s is null || !string.Equals(s.HeadSha, sha, StringComparison.OrdinalIgnoreCase))
                    return s!;
                var checks = string.Equals(s.ChecksSha, sha, StringComparison.OrdinalIgnoreCase)
                    ? new Dictionary<string, string>(s.Checks, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);
                checks[name] = conclusion;
                return s with { ChecksSha = sha, Checks = checks, RecordedAt = time.GetUtcNow(), Source = source };
            }, ct, createIfMissing: false);
        }
    }

    private async Task RecordPushAsync(string repositoryKey, JsonElement p, string source, CancellationToken ct)
    {
        if (ReviewWebhookEvents.Str(p, "ref") is not { } reference || !reference.StartsWith("refs/heads/", StringComparison.Ordinal)
            || ReviewWebhookEvents.Str(p, "after") is not { Length: > 0 } after)
            return;
        var branch = reference["refs/heads/".Length..];
        foreach (var number in Numbers(repositoryKey))
        {
            await UpdateAsync(repositoryKey, number, s => s is not null && s.HeadRef == branch && s.State == "open"
                ? s with { HeadSha = after, RecordedAt = time.GetUtcNow(), Source = source }
                : s!, ct, createIfMissing: false);
        }
    }

    /// <summary>Read, change and write one entry under its own lock; an unchanged instance writes nothing.</summary>
    private async Task UpdateAsync(string repositoryKey, int number, Func<ReviewPrState?, ReviewPrState> change, CancellationToken ct,
        bool createIfMissing = true)
    {
        if (number <= 0 || string.IsNullOrEmpty(repositoryKey))
            return;
        var key = Key(repositoryKey, number);
        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var held = await GetAsync(repositoryKey, number, ct);
            if (held is null && !createIfMissing)
                return;
            var next = change(held);
            if (ReferenceEquals(next, held))
                return;
            next = next with { RepositoryKey = repositoryKey, Number = number };
            // An unchanged state is written at most hourly (each write renews its 7 days).
            if (held is not null && next.RecordedAt - held.RecordedAt < RewriteUnchangedAfter && Same(held, next))
                return;
            await store.PutAsync(Namespace, key, JsonSerializer.SerializeToUtf8Bytes(next, Json), null, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private static readonly TimeSpan RewriteUnchangedAfter = TimeSpan.FromHours(1);

    private static bool Same(ReviewPrState a, ReviewPrState b) =>
        JsonSerializer.Serialize(a with { RecordedAt = default, Source = "" }, Json) == JsonSerializer.Serialize(b with { RecordedAt = default, Source = "" }, Json);

    private static JsonElement? Object(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var n) ? n : null;

    private static DateTimeOffset? Time(JsonElement e, params string[] path) =>
        ReviewWebhookEvents.Str(e, path) is { } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private static IReadOnlyList<string>? Names(JsonElement e, string array, string field) =>
        e.TryGetProperty(array, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Take(100).Select(item => ReviewWebhookEvents.Str(item, field)).OfType<string>().ToArray()
            : null;
}

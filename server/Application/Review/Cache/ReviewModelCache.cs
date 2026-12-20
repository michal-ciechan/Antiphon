using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>
/// GitHub #118: the content-addressed model-call cache. It wraps the decision and completion models a chain uses and the
/// reviewer runner (<see cref="Wrap(IDecisionModel)"/> and friends), so callers do not change. A wrapped call is
/// served from the cache only inside a review node step (<see cref="ReviewModelCacheScope"/>), when
/// <c>Review:ModelCache:Mode</c> covers the run (<c>always</c>, or <c>eval</c> for a dry run), and the run's directive
/// is <c>use</c>. Otherwise the call goes straight to the model: with the mode <c>off</c> nothing is read, written or
/// recorded. Only good answers are stored: a provider failure, timeout, truncation or refusal throws (or, for a
/// decision, carries a refused answer) and is never cached, and a caller can reject an answer before the commit.
/// </summary>
public sealed class ReviewModelCache(
    IReviewModelCacheStore? store,
    IOptions<ReviewModelCacheSettings> settings,
    IOptions<ReviewDecisionSettings> decisions,
    IOptions<ReviewCompletionSettings> completions,
    IOptions<ReviewAgentSettings> agents,
    IClaudeCliVersionProbe? versions,
    ReviewModelCachePruneGate gate,
    TimeProvider time,
    ILogger<ReviewModelCache> logger)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public IDecisionModel Wrap(IDecisionModel model) => new CachingDecisionModel(model, this);

    public ICompletionModel Wrap(ICompletionModel model) => new CachingCompletionModel(model, this);

    public IReviewAgentRunner Wrap(IReviewAgentRunner runner) => new CachingReviewAgentRunner(runner, this);

    /// <summary>Wraps <paramref name="runner"/> when a cache is registered; the runner itself otherwise.</summary>
    public static IReviewAgentRunner Wrap(IReviewAgentRunner runner, ReviewModelCache? cache) => cache is null ? runner : cache.Wrap(runner);

    /// <summary>The current step's context when the cache covers it; null means call straight through and record nothing.</summary>
    internal ReviewModelCacheContext? Active()
    {
        if (store is null || ReviewModelCacheScope.Current is not { } context)
            return null;
        return settings.Value.NormalizedMode switch
        {
            ReviewModelCacheModes.Always => context,
            ReviewModelCacheModes.Eval when context.DryRun => context,
            _ => null,
        };
    }

    private string Epoch => settings.Value.NormalizedEpoch;

    internal async Task<ReviewModelCacheKeyed?> DecisionKeyAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
    {
        if (!decisions.Value.Providers.TryGetValue(options.ProviderId, out var provider))
            return null;
        string? version = null;
        if (provider.Dialect.Equals(ReviewDecisionSettings.ClaudeCliDialect, StringComparison.OrdinalIgnoreCase)
            && (version = await VersionAsync(provider.CliProfile, ct)) is null)
            return null;
        return Keyed(ReviewModelCacheKey.DecisionKind, Scoped(
            ReviewModelCacheKey.Decision(Epoch, options.ProviderId, provider, options.Model, version, request), ReviewModelCacheKey.PromptKinds));
    }

    /// <summary>
    /// GitHub #181 follow-up: the step's origin with the call making the answer (the chain wraps each call in its #171 capture, so the
    /// final prompts view can show that call's request for a later hit).
    /// </summary>
    internal static ReviewModelCacheOrigin CallOrigin(ReviewModelCacheContext context) =>
        ReviewModelCallCapture.Current is { CallId: var id } && id != Guid.Empty ? context.Origin with { CallId = id } : context.Origin;

    /// <summary>
    /// GitHub #177: <paramref name="material"/> with the current step's layer hashes of <paramref name="kinds"/>; GitHub #294: and its eval
    /// repeat past the first. Outside a step, for a run with no bundles and for repeat 1 nothing is added.
    /// </summary>
    private static System.Text.Json.Nodes.JsonObject Scoped(System.Text.Json.Nodes.JsonObject material, IReadOnlyList<string> kinds) =>
        ReviewModelCacheKey.WithEvalRepeat(ReviewModelCacheKey.WithConfig(material, ReviewModelCacheScope.Current?.ConfigHashes, kinds),
            ReviewModelCacheScope.Current?.EvalRepeat);

    internal async Task<ReviewModelCacheKeyed?> CompletionKeyAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct)
    {
        if (!completions.Value.Providers.TryGetValue(options.ProviderId, out var provider))
            return null;
        string? version = null;
        if (provider.Dialect.Equals(ReviewCompletionDialects.ClaudeCli, StringComparison.OrdinalIgnoreCase)
            && (version = await VersionAsync(provider.CliProfile, ct)) is null)
            return null;
        return Keyed(ReviewModelCacheKey.CompletionKind, Scoped(
            ReviewModelCacheKey.Completion(Epoch, options.ProviderId, provider, options.Model, version, request), ReviewModelCacheKey.PromptKinds));
    }

    internal async Task<ReviewModelCacheKeyed?> ReviewerKeyAsync(ReviewAgentRequest request, CancellationToken ct)
    {
        var options = agents.Value;
        ReviewerAgent agent;
        var transport = SelectedReviewAgentRunner.TransportOf(options, request);
        if (transport == ReviewAgentTransports.Api)
        {
            // GitHub #173: an api reviewer is keyed on its endpoint, model and tool loop, never shared with a CLI or delegated answer.
            // GitHub #173 follow-up: the tool loop this call runs (the context plan may turn it on), so a single shot keeps its old key.
            var api = options.Api;
            var tools = api.ToolLoopFor(request.ToolLoop, request.PackCoverage).On;
            agent = new ReviewerAgent(null, tools && CliReviewAgentRunner.RepoPath(request, options) is not null)
            {
                Api = new ReviewerApiAgent(api.Dialect, api.Provider, api.ModelFor(request.Tier, options.TierLadder(request.Tier)).Value, api.Effort,
                    api.MaxOutputTokens, tools),
            };
        }
        else if (transport == ReviewAgentTransports.Cli)
        {
            ReviewCliProfile profile;
            try
            {
                profile = ReviewCliProfiles.RequireReadOnly(
                    options.CliProfileFor(request.CliProfile, request.SettingsGroupKey, request.Repo, request.ModelProfile).Profile);
            }
            catch (CliProfileRefusedException)
            {
                return null;
            }

            if (await VersionAsync(profile.Name, ct) is not { } version)
                return null;
            agent = new ReviewerAgent(new ReviewerCliAgent(profile.Name, version, options.CliModelFor(profile, request.Tier).Value),
                CliReviewAgentRunner.RepoPath(request, options) is not null);
        }
        else
        {
            agent = new ReviewerAgent(null, HasCheckout: true);
        }

        return Keyed(ReviewModelCacheKey.ReviewerKind, Scoped(
            ReviewModelCacheKey.Reviewer(Epoch, options, request, agent), ReviewModelCacheKey.ReviewerKinds));
    }

    /// <summary>GitHub #136: the key of <paramref name="material"/> with its manifest.</summary>
    private static ReviewModelCacheKeyed Keyed(string kind, System.Text.Json.Nodes.JsonObject material) =>
        new(ReviewModelCacheKey.Hash(material), kind, ReviewModelCacheManifest.Build(material));

    private async Task<string?> VersionAsync(string? profile, CancellationToken ct)
    {
        if (versions is null)
            return null;
        try
        {
            return await versions.VersionAsync(profile, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Model cache: the CLI version for profile {Profile} could not be read: {Reason}", profile, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>A usable entry for <paramref name="key"/>: present, unexpired, of this epoch and schema, and not rejected in this step.</summary>
    internal async Task<ReviewModelCacheEntry?> LookupAsync(ReviewModelCacheContext context, string key, CancellationToken ct)
    {
        if (context.Directive != ReviewModelCacheDirectives.Use || context.IsRejected(key))
            return null;
        try
        {
            var entry = await store!.FindAsync(key, ct);
            if (entry is null || entry.Epoch != Epoch || entry.SchemaVersion != ReviewModelCacheKey.SchemaVersion)
                return null;
            return entry.ExpiresAt is { } expires && expires <= Now() ? null : entry;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A cache that cannot be read is a miss: the call is made as if there were no cache.
            logger.LogWarning("Model cache: lookup failed for run {RunId}: {Reason}", context.RunId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// An entry for a good answer, stamped with this epoch, schema and TTL. GitHub #136: the key manifest and the origin
    /// (the run and execution that made the answer) ride in the response JSON beside the answer.
    /// </summary>
    internal ReviewModelCacheEntry Entry(string key, string kind, string response, string? provider, string? model, string? transport,
        long inputTokens, long outputTokens, decimal costUsd, string? costBasis, string? cliName = null, string? cliVersion = null,
        IReadOnlyList<ReviewModelCacheComponent>? manifest = null, ReviewModelCacheOrigin? origin = null)
    {
        response = ReviewModelCacheRecord.Stamp(response, manifest, origin);
        var now = Now();
        var ttl = settings.Value.TtlDays;
        return new ReviewModelCacheEntry
        {
            Id = Guid.NewGuid(),
            Key = key,
            Kind = kind,
            Epoch = Epoch,
            SchemaVersion = ReviewModelCacheKey.SchemaVersion,
            Response = response,
            Provider = Bound(provider, 200),
            Model = Bound(model, 200),
            Transport = Bound(transport, 32),
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CostUsd = costUsd,
            CostBasis = Bound(costBasis, 32),
            CliName = Bound(cliName, 64),
            CliVersion = Bound(cliVersion, 100),
            SizeBytes = Encoding.UTF8.GetByteCount(response),
            CreatedAt = now,
            LastUsedAt = now,
            ExpiresAt = ttl > 0 ? now.AddDays(ttl) : null,
        };
    }

    /// <summary>
    /// After a step: stores the answers it queued, counts its hits, deletes the cached answers it rejected, and prunes
    /// when the prune interval has passed. A cache failure is logged; it never fails the step.
    /// </summary>
    public async Task CommitAsync(ReviewModelCacheContext context, CancellationToken ct)
    {
        if (store is null)
            return;
        var pending = context.Pending;
        var hits = context.HitKeys;
        var rejected = context.RejectedKeys;
        if (pending.Count == 0 && hits.Count == 0 && rejected.Count == 0)
            return;
        try
        {
            var now = Now();
            if (rejected.Count > 0)
                await store.DeleteAsync(rejected, ct);
            foreach (var entry in pending)
                await store.PutAsync(entry, ct);
            foreach (var key in hits)
                await store.TouchAsync(key, now, ct);
            if (pending.Count > 0 && gate.TryEnter(now, TimeSpan.FromMinutes(Math.Max(0, settings.Value.PruneIntervalMinutes))))
                await PruneAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Model cache: commit failed for run {RunId}: {Reason}", context.RunId, ex.Message);
        }
    }

    /// <summary>Deletes expired entries, entries of another epoch or schema, and the least recently used past the caps.</summary>
    public async Task<int> PruneAsync(CancellationToken ct)
    {
        if (store is null)
            return 0;
        var evict = Evictions(await store.RowsAsync(ct), Now(), settings.Value);
        var deleted = evict.Count == 0 ? 0 : await store.DeleteAsync(evict, ct);
        if (deleted > 0)
            logger.LogInformation("Model cache: pruned {Count} entries", deleted);
        return deleted;
    }

    /// <summary>
    /// The prune policy: every expired entry and every entry of another epoch or schema version, then, newest use first,
    /// whatever lies past <see cref="ReviewModelCacheSettings.MaxEntries"/> or <see cref="ReviewModelCacheSettings.MaxBytes"/>.
    /// </summary>
    public static IReadOnlyList<string> Evictions(IReadOnlyList<ReviewModelCacheRow> rows, DateTime now, ReviewModelCacheSettings settings)
    {
        var evict = new List<string>();
        var kept = new List<ReviewModelCacheRow>();
        foreach (var row in rows)
        {
            if (row.ExpiresAt is { } expires && expires <= now || row.Epoch != settings.NormalizedEpoch || row.SchemaVersion != ReviewModelCacheKey.SchemaVersion)
                evict.Add(row.Key);
            else
                kept.Add(row);
        }

        long bytes = 0;
        var count = 0;
        foreach (var row in kept.OrderByDescending(r => r.LastUsedAt).ThenBy(r => r.Key, StringComparer.Ordinal))
        {
            var overCount = settings.MaxEntries > 0 && count + 1 > settings.MaxEntries;
            var overBytes = settings.MaxBytes > 0 && bytes + row.SizeBytes > settings.MaxBytes;
            if (overCount || overBytes)
            {
                evict.Add(row.Key);
                continue;
            }

            count++;
            bytes += row.SizeBytes;
        }

        return evict;
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private static string? Bound(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}

/// <summary>GitHub #118: at most one prune per interval across the server's scopes.</summary>
public sealed class ReviewModelCachePruneGate
{
    private readonly object _lock = new();
    private DateTime? _last;

    public bool TryEnter(DateTime now, TimeSpan interval)
    {
        lock (_lock)
        {
            if (_last is { } last && now - last < interval)
                return false;
            _last = now;
            return true;
        }
    }
}

/// <summary>A decision model behind the cache (see <see cref="ReviewModelCache"/>).</summary>
internal sealed class CachingDecisionModel(IDecisionModel inner, ReviewModelCache cache) : IDecisionModel
{
    public IDecisionModel Inner => inner;

    public bool Serves(string dialect) => inner.Serves(dialect);

    public async Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
    {
        if (cache.Active() is not { } context)
            return await inner.DecideAsync(request, options, ct);
        var keyed = context.Directive == ReviewModelCacheDirectives.Bypass ? null : await cache.DecisionKeyAsync(request, options, ct);
        if (keyed is null)
        {
            var direct = await inner.DecideAsync(request, options, ct);
            context.Record(new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Bypassed, null, 0m));
            return direct;
        }

        var key = keyed.Key;
        if (await cache.LookupAsync(context, key, ct) is { } entry && Read(entry) is { } cached)
        {
            context.NoteHit(key, null);
            context.Record(new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Hit, key, entry.CostUsd));
            context.RecordLookup(new ReviewModelCacheLookup(keyed.Kind, ReviewModelCacheOutcome.Hit, key, keyed.Manifest));
            return cached with { Usage = new DecisionUsage(0, 0), CostUsd = 0m };
        }

        var result = await inner.DecideAsync(request, options, ct);
        context.Record(new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Miss, key, 0m));
        context.RecordLookup(new ReviewModelCacheLookup(keyed.Kind, ReviewModelCacheOutcome.Miss, key, keyed.Manifest));
        // A refused answer is never stored: the next run asks again.
        if (result.Answers.Count > 0 && result.Answers.Values.All(a => !a.Refused))
        {
            context.Queue(cache.Entry(key, ReviewModelCacheKey.DecisionKind, JsonSerializer.Serialize(result, ReviewModelCache.Json),
                result.ServedBy.Provider, result.ServedBy.ResolvedModel, result.ServedBy.Transport, result.Usage.InputTokens,
                result.Usage.OutputTokens, result.CostUsd, result.CostBasis, manifest: keyed.Manifest, origin: ReviewModelCache.CallOrigin(context)), null);
        }

        return result;
    }

    private static DecisionResult? Read(ReviewModelCacheEntry entry)
    {
        try
        {
            return JsonSerializer.Deserialize<DecisionResult>(entry.Response, ReviewModelCache.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A completion model behind the cache. The chain rejects a wrong-shaped answer with <see cref="ReviewModelCacheScope.Discard"/>.</summary>
internal sealed class CachingCompletionModel(ICompletionModel inner, ReviewModelCache cache) : ICompletionModel
{
    public ICompletionModel Inner => inner;

    public bool Serves(string dialect) => inner.Serves(dialect);

    public async Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct)
    {
        if (cache.Active() is not { } context)
            return await inner.CompleteAsync(request, options, ct);
        var keyed = context.Directive == ReviewModelCacheDirectives.Bypass ? null : await cache.CompletionKeyAsync(request, options, ct);
        if (keyed is null)
        {
            var direct = await inner.CompleteAsync(request, options, ct);
            context.Record(new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Bypassed, null, 0m));
            return direct;
        }

        var key = keyed.Key;
        if (await cache.LookupAsync(context, key, ct) is { } entry && Read(entry) is { } cached)
        {
            context.NoteHit(key, cached.Text);
            context.Record(new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Hit, key, entry.CostUsd));
            context.RecordLookup(new ReviewModelCacheLookup(keyed.Kind, ReviewModelCacheOutcome.Hit, key, keyed.Manifest));
            return cached with { Usage = new DecisionUsage(0, 0), CostUsd = 0m };
        }

        var result = await inner.CompleteAsync(request, options, ct);
        context.Record(new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Miss, key, 0m));
        context.RecordLookup(new ReviewModelCacheLookup(keyed.Kind, ReviewModelCacheOutcome.Miss, key, keyed.Manifest));
        if (!string.IsNullOrWhiteSpace(result.Text))
        {
            context.Queue(cache.Entry(key, ReviewModelCacheKey.CompletionKind, JsonSerializer.Serialize(result, ReviewModelCache.Json),
                result.ServedBy.Provider, result.ServedBy.ResolvedModel, result.ServedBy.Transport, result.Usage.InputTokens,
                result.Usage.OutputTokens, result.CostUsd, result.CostBasis, manifest: keyed.Manifest, origin: ReviewModelCache.CallOrigin(context)), result.Text);
        }

        return result;
    }

    private static CompletionResult? Read(ReviewModelCacheEntry entry)
    {
        try
        {
            return JsonSerializer.Deserialize<CompletionResult>(entry.Response, ReviewModelCache.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// The reviewer runner behind the cache: the whole reviewer session is one unit, keyed on its initial input and the
/// repository commit. A hit completes at once; a miss starts the reviewer as usual, and its answer is queued when a
/// later poll completes. The reviewer step rejects an answer that does not parse with <see cref="ReviewModelCacheScope.Discard"/>.
/// </summary>
internal sealed class CachingReviewAgentRunner(IReviewAgentRunner inner, ReviewModelCache cache) : IReviewAgentRunner
{
    private sealed record Stored(string Text);

    /// <summary>CARD-2316: the reviewer behind the cache reserves the handle (a cache hit then answers without using it).</summary>
    public string? ReserveHandle(ReviewAgentRequest request) => inner.ReserveHandle(request);

    public async Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
    {
        if (cache.Active() is not { } context)
            return await inner.RunAsync(request, ct);
        // GitHub #270: a call in a shared reviewer session answers from the turns before it as well, so it is never read from or written to
        // the cache (a replayed answer would also leave no session for the next group to resume).
        var keyed = context.Directive == ReviewModelCacheDirectives.Bypass || request.Session is not null ? null : await cache.ReviewerKeyAsync(request, ct);
        var key = keyed?.Key;
        if (keyed is not null && request.Handle is null && await cache.LookupAsync(context, keyed.Key, ct) is { } entry && Read(entry) is { } text)
        {
            context.NoteHit(keyed.Key, text);
            var transport = Enum.TryParse<ReviewTransport>(entry.Transport, ignoreCase: true, out var parsed) ? parsed : ReviewTransport.OneShot;
            return ReviewAgentResult.Completed(text, new ReviewAgentUsage(entry.Provider ?? "", entry.Model, transport, 0, 0, 0m,
                entry.CostBasis ?? "actual", entry.CliName, entry.CliVersion)) with
            {
                Cache = new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Hit, keyed.Key, entry.CostUsd),
                CacheLookup = new ReviewModelCacheLookup(keyed.Kind, ReviewModelCacheOutcome.Hit, keyed.Key, keyed.Manifest),
            };
        }

        var result = await inner.RunAsync(request, ct);
        if (result.Status != ReviewAgentStatus.Completed)
            return result;
        if (keyed is null || key is null)
            return result with { Cache = new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Bypassed, null, 0m) };

        if (!string.IsNullOrWhiteSpace(result.Text))
        {
            var usage = result.Usage;
            // The reviewer's own execution is the origin: the step's context belongs to the fan-out node.
            var origin = new ReviewModelCacheOrigin(context.RunId, request.NodeExecutionId, null, request.GroupKey, request.Iteration);
            context.Queue(cache.Entry(key, ReviewModelCacheKey.ReviewerKind, JsonSerializer.Serialize(new Stored(result.Text), ReviewModelCache.Json),
                usage?.Provider, usage?.Model, usage?.Transport.ToString(), usage?.InputTokens ?? 0, usage?.OutputTokens ?? 0, usage?.CostUsd ?? 0m,
                usage?.CostBasis, usage?.CliName, usage?.CliVersion, keyed.Manifest, origin), result.Text);
        }

        return result with
        {
            Cache = new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Miss, key, 0m),
            CacheLookup = new ReviewModelCacheLookup(keyed.Kind, ReviewModelCacheOutcome.Miss, key, keyed.Manifest),
        };
    }

    private static string? Read(ReviewModelCacheEntry entry)
    {
        try
        {
            return JsonSerializer.Deserialize<Stored>(entry.Response, ReviewModelCache.Json)?.Text;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

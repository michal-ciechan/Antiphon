using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #165: one case run of an eval, as the run's eval labels name it. GitHub #206: with the case file's text and hash as the eval
/// started (null for runs before it).
/// </summary>
public sealed record ReviewEvalRunRow(
    string EvalId,
    string Suite,
    string Case,
    string? Variant,
    int Repeat,
    Guid RunId,
    ReviewRunStatus Status,
    decimal CostUsd,
    DateTime StartedAt,
    DateTime UpdatedAt,
    string? CaseSnapshot = null,
    string? CaseHash = null)
{
    /// <summary>GitHub #387: set for a <c>replyIntent</c> case, which has no review run: <see cref="RunId"/> is then its own row's id.</summary>
    public ReviewEvalReplyRow? Reply { get; init; }
}

/// <summary>
/// GitHub #294: one model step of an earlier eval case run, for an eval start's cache preview: its node, the key of its first cached
/// call (null when it made no keyed call), whether an answer under that key is still usable (stored, of <c>epoch</c> and the cache
/// schema, not expired), and what it cost and what the cache saved it.
/// </summary>
public sealed record ReviewEvalCacheStep(string NodeId, string? CacheKey, bool Usable, decimal CostUsd, decimal CacheSavedUsd)
{
    /// <summary>GitHub #390: the checks a reviewer step rated (the <c>checks</c> rows of its stored answer); null for any other step.</summary>
    public IReadOnlyList<string>? Checks { get; init; }

    /// <summary>
    /// GitHub #390 follow-up: what a reviewer step's key held for each of its checks (the <c>check.&lt;id&gt;</c> components of the key
    /// manifest kept beside its output: a short hash of the check's prompt hash), by check id; null when it kept none (a step before
    /// #390, or any other step).
    /// </summary>
    public IReadOnlyDictionary<string, string>? CheckHashes { get; init; }

    /// <summary>
    /// GitHub #390 follow-up: the <c>check.&lt;id&gt;</c> components of the key manifest a step kept beside its output (its
    /// <c>modelCache.manifest</c>), by check id, for <see cref="CheckHashes"/>; null when it kept none.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? KeyedCheckHashes(string? outputJson)
    {
        const string prefix = "check.";
        if (string.IsNullOrWhiteSpace(outputJson) || !outputJson.Contains("\"" + prefix, StringComparison.Ordinal))
            return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(outputJson);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("modelCache", out var stored) || stored.ValueKind != System.Text.Json.JsonValueKind.Object
                || !stored.TryGetProperty("manifest", out var manifest) || manifest.ValueKind != System.Text.Json.JsonValueKind.Array)
                return null;
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var component in manifest.EnumerateArray())
            {
                if (component.ValueKind == System.Text.Json.JsonValueKind.Object
                    && component.TryGetProperty("name", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String
                    && component.TryGetProperty("hash", out var hash) && hash.ValueKind == System.Text.Json.JsonValueKind.String
                    && name.GetString() is { Length: > 6 } id && id.StartsWith(prefix, StringComparison.Ordinal))
                    hashes.TryAdd(id[prefix.Length..], hash.GetString()!);
            }

            return hashes.Count == 0 ? null : hashes;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// GitHub #390: the check ids a reviewer step's stored answer rated (its <c>checks</c> rows beside its <c>findings</c>); null for any
    /// other step's output.
    /// </summary>
    public static IReadOnlyList<string>? ReviewerChecks(string? outputJson)
    {
        if (string.IsNullOrWhiteSpace(outputJson) || !outputJson.Contains("\"checks\"", StringComparison.Ordinal))
            return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(outputJson);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("findings", out var findings) || findings.ValueKind != System.Text.Json.JsonValueKind.Array
                || !root.TryGetProperty("checks", out var checks) || checks.ValueKind != System.Text.Json.JsonValueKind.Array)
                return null;
            return checks.EnumerateArray()
                .Select(c => c.ValueKind == System.Text.Json.JsonValueKind.Object && c.TryGetProperty("checkId", out var id)
                    && id.ValueKind == System.Text.Json.JsonValueKind.String ? id.GetString() : null)
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// GitHub #294: the latest earlier run of one case and repeat of a suite, and its model steps; <paramref name="EngineVersion"/> is the
/// review engine build that made it (null before builds were recorded).
/// </summary>
public sealed record ReviewEvalCaseHistory(string Case, int Repeat, Guid RunId, string? Variant, IReadOnlyList<ReviewEvalCacheStep> Steps,
    string? EngineVersion = null)
{
    /// <summary>
    /// GitHub #390: the run's stored overrides (an eval variant's layer files and candidate bundles among them), which a start's are
    /// compared with; null for none.
    /// </summary>
    public string? RunOverridesJson { get; init; }
}

/// <summary>
/// GitHub #165: named eval variants (a simple versioned row each), the runs of evals by their labels, and runs imported into
/// evals from elsewhere.
/// </summary>
public interface IReviewEvalStore
{
    /// <summary>At most this many of a suite's earlier case runs, newest first, are read for a cache preview.</summary>
    const int MaxPreviewRuns = 500;

    /// <summary>
    /// GitHub #294: for each case and repeat of <paramref name="suite"/> among <paramref name="cases"/>, its newest earlier run that is not
    /// queued or running (the one of <paramref name="variant"/> when there is one, else any variant's; null is no variant), with its
    /// model steps; an answer is usable when stored under <paramref name="epoch"/> and <paramref name="schemaVersion"/> and not expired
    /// at <paramref name="now"/>. At most <see cref="MaxPreviewRuns"/> runs are read.
    /// </summary>
    Task<IReadOnlyList<ReviewEvalCaseHistory>> LatestCaseRunsAsync(string suite, IReadOnlyCollection<string> cases, string? variant,
        string epoch, int schemaVersion, DateTime now, CancellationToken ct);

    /// <summary>Every variant, by name, untracked.</summary>
    Task<IReadOnlyList<ReviewEvalVariant>> ListVariantsAsync(CancellationToken ct);

    /// <summary>A variant by name (exact) or id; null when there is none.</summary>
    Task<ReviewEvalVariant?> FindVariantAsync(string nameOrId, CancellationToken ct);

    /// <summary>
    /// Creates the variant, or writes its next revision. With <paramref name="expectedRevision"/> set, a write over any other
    /// revision fails with <see cref="InvalidOperationException"/> (a lost update), so two editors never overwrite each other.
    /// </summary>
    Task<ReviewEvalVariant> SaveVariantAsync(string name, string? description, string definitionJson, string actor, DateTime now,
        int? expectedRevision, CancellationToken ct);

    /// <summary>Deletes the variant; false when there was none. Runs keep its name as their label.</summary>
    Task<bool> DeleteVariantAsync(string name, CancellationToken ct);

    /// <summary>Every case run of one eval, by case then repeat; GitHub #387: its <c>replyIntent</c> cases included.</summary>
    Task<IReadOnlyList<ReviewEvalRunRow>> EvalRunsAsync(string evalId, CancellationToken ct);

    /// <summary>The case runs of the <paramref name="evals"/> most recently started evals, optionally of one suite or variant.</summary>
    Task<IReadOnlyList<ReviewEvalRunRow>> RecentEvalRunsAsync(string? suite, string? variant, int evals, CancellationToken ct);

    Task AddImportAsync(ReviewEvalImport import, CancellationToken ct);

    Task<ReviewEvalImport?> FindImportAsync(string evalId, CancellationToken ct);

    /// <summary>The <paramref name="limit"/> most recent imports, optionally of one suite or variant.</summary>
    Task<IReadOnlyList<ReviewEvalImport>> RecentImportsAsync(string? suite, string? variant, int limit, CancellationToken ct);
}

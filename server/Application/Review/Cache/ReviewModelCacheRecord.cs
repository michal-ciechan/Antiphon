using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>GitHub #136: where a cached answer was first made: the run, and the execution (node, item, iteration) when known.</summary>
public sealed record ReviewModelCacheOrigin(Guid RunId, Guid? ExecutionId, string? NodeId, string? ItemKey, int? Iteration);

/// <summary>
/// GitHub #136: what an execution keeps about its cache lookups, beside its output (key <c>modelCache</c> of
/// <c>OutputJson</c>, as #104 and #128 keep answer traces and chain calls there). <see cref="Manifest"/> belongs to the
/// primary lookup (the first lookup whose status is the execution's, so a miss explains a missed call); <see cref="Reason"/>
/// is the one-line explanation made when the step ran, and <see cref="Reasons"/> its machine form for the eval report
/// (the differing component names, or one of the <c>Reason*</c> codes).
/// </summary>
public sealed record ReviewModelCacheStored(
    string Status,
    string? Kind,
    string? Key,
    IReadOnlyList<ReviewModelCacheComponent> Manifest,
    string? Reason,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ReviewModelCacheStoredLookup> Lookups,
    int LookupsOmitted = 0);

/// <summary>One lookup of an execution, without its manifest.</summary>
public sealed record ReviewModelCacheStoredLookup(string Kind, string Status, string Key);

/// <summary>
/// GitHub #136: reads and writes the key manifest beside a stored answer and beside an execution's output. No column is
/// added: a cache entry's manifest and origin ride in its <c>Response</c> JSON (<see cref="ManifestProperty"/>,
/// <see cref="OriginProperty"/>, ignored when the answer is read back), and an execution's lookups in its
/// <c>OutputJson</c> (<see cref="OutputProperty"/>).
/// </summary>
public static class ReviewModelCacheRecord
{
    public const string OutputProperty = "modelCache";
    public const string ManifestProperty = "cacheManifest";
    public const string OriginProperty = "cacheOrigin";

    /// <summary>At most this many lookups are listed per execution; the rest are counted in <c>lookupsOmitted</c>.</summary>
    public const int MaxStoredLookups = 32;

    /// <summary>Reason code: no earlier execution of the same call was found.</summary>
    public const string ReasonNoPriorEntry = "no-prior-entry";

    /// <summary>Reason code: the nearest earlier lookup had the same key, so its entry had expired, been pruned or been rejected.</summary>
    public const string ReasonEntryGone = "entry-gone";

    /// <summary>Reason code: earlier lookups exist but none kept a manifest (recorded before #136) or the explanation failed.</summary>
    public const string ReasonUnexplained = "unexplained";

    /// <summary>Reason code: the miss had no key manifest of its own.</summary>
    public const string ReasonNoManifest = "no-manifest";

    private static readonly JsonSerializerOptions Json = ReviewWalk.Json;

    /// <summary>
    /// <paramref name="response"/> (a cached answer, a JSON object) with the key manifest and origin beside the answer's
    /// fields. The answer types ignore unknown properties, so a hit reads back as before; a non-object is kept as it is.
    /// </summary>
    public static string Stamp(string response, IReadOnlyList<ReviewModelCacheComponent>? manifest, ReviewModelCacheOrigin? origin)
    {
        if (manifest is null && origin is null)
            return response;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(response);
        }
        catch (JsonException)
        {
            return response;
        }

        if (node is not JsonObject root)
            return response;
        if (manifest is not null)
            root[ManifestProperty] = JsonSerializer.SerializeToNode(manifest, Json);
        if (origin is not null)
            root[OriginProperty] = JsonSerializer.SerializeToNode(origin, Json);
        return root.ToJsonString();
    }

    /// <summary>The manifest and origin stamped on a cached answer; nulls for an entry stored before #136.</summary>
    public static (IReadOnlyList<ReviewModelCacheComponent>? Manifest, ReviewModelCacheOrigin? Origin) ReadEntry(string? response)
    {
        if (string.IsNullOrEmpty(response))
            return (null, null);
        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, null);
            var manifest = root.TryGetProperty(ManifestProperty, out var m) && m.ValueKind == JsonValueKind.Array
                ? Components(m)
                : null;
            var origin = root.TryGetProperty(OriginProperty, out var o) && o.ValueKind == JsonValueKind.Object
                ? o.Deserialize<ReviewModelCacheOrigin>(Json)
                : null;
            return (manifest, origin);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// The primary lookup of <paramref name="lookups"/> for an execution whose summary status is <paramref name="status"/>:
    /// the first with that status, else the first.
    /// </summary>
    public static ReviewModelCacheLookup? Primary(IReadOnlyList<ReviewModelCacheLookup> lookups, string? status) =>
        lookups.FirstOrDefault(l => l.Status == status) ?? lookups.FirstOrDefault();

    /// <summary>The record for an execution's lookups, with the reason already worked out.</summary>
    public static ReviewModelCacheStored Create(string status, IReadOnlyList<ReviewModelCacheLookup> lookups, string? reason, IReadOnlyList<string> reasons)
    {
        var primary = Primary(lookups, status);
        return new ReviewModelCacheStored(status, primary?.Kind, primary?.Key, primary?.Manifest ?? [], reason, reasons,
            lookups.Take(MaxStoredLookups).Select(l => new ReviewModelCacheStoredLookup(l.Kind, l.Status, l.Key)).ToList(),
            Math.Max(0, lookups.Count - MaxStoredLookups));
    }

    /// <summary>
    /// Writes <paramref name="stored"/> beside the execution's output. Only an output that is a JSON object takes it: an
    /// execution with no output keeps none (its "has output" reads stay as they were), and a non-object output is kept.
    /// </summary>
    public static string? Attach(string? outputJson, ReviewModelCacheStored stored)
    {
        if (string.IsNullOrEmpty(outputJson))
            return outputJson;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(outputJson);
        }
        catch (JsonException)
        {
            return outputJson;
        }

        if (node is not JsonObject root)
            return outputJson;
        root[OutputProperty] = JsonSerializer.SerializeToNode(stored, Json);
        return ReviewWalk.ToJson(root);
    }

    /// <summary>What an execution kept about its lookups; null for rows without it (no output, the cache off, or before #136).</summary>
    public static ReviewModelCacheStored? Read(string? outputJson)
    {
        if (string.IsNullOrEmpty(outputJson))
            return null;
        try
        {
            using var document = JsonDocument.Parse(outputJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(OutputProperty, out var stored) || stored.ValueKind != JsonValueKind.Object)
                return null;
            var value = stored.Deserialize<ReviewModelCacheStored>(Json);
            if (value is null || value.Status is null)
                return null;
            return value with
            {
                Manifest = (value.Manifest ?? []).Where(c => c?.Name is not null && c.Hash is not null).ToList(),
                Reasons = value.Reasons ?? [],
                Lookups = (value.Lookups ?? []).Where(l => l?.Key is not null).ToList(),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The one-line reason an execution kept; null when it kept none.</summary>
    public static string? Reason(string? outputJson) => Read(outputJson)?.Reason;

    private static IReadOnlyList<ReviewModelCacheComponent> Components(JsonElement array) =>
        (array.Deserialize<IReadOnlyList<ReviewModelCacheComponent?>>(Json) ?? [])
            .OfType<ReviewModelCacheComponent>().Where(c => c.Name is not null && c.Hash is not null).ToList();
}

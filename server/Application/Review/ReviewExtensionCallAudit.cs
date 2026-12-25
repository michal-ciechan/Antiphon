using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>Metadata about a registered extension call. Arguments and response payloads stay outside this summary.</summary>
public sealed record ReviewExtensionCallAudit(string Extension, string ArgumentsHash, long LatencyMs, string Status,
    bool CacheHit, string? Isolation)
{
    internal static (ReviewExtensionRequest Request, string ArgumentsHash) Prepare(
        IReadOnlyDictionary<string, JsonElement> arguments, ReviewExtensionContext context)
    {
        var canonical = arguments.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
        return (new ReviewExtensionRequest(canonical, context), hash);
    }

    internal static ReviewExtensionCallAudit FromResult(string name, string hash, long start, ReviewExtensionResult result,
        bool cacheHit = false) =>
        new(name, hash, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, result.Status,
            cacheHit || result.CacheHit, result.Isolation);

    internal void Log(ILogger logger) =>
        logger.LogInformation("Review extension {Extension}: {Status}, arguments SHA-256 {ArgumentsHash}, {LatencyMs} ms, cache hit {CacheHit}, isolation {Isolation}",
            Extension, Status, ArgumentsHash, LatencyMs, CacheHit, Isolation);
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Execution;

internal sealed record ReviewExtensionOutput(string Extension, string ArgumentsHash, long LatencyMs, string Status,
    JsonElement? Value, bool CacheHit = false, bool UsedDefault = false, ReviewExtensionEvidence? Evidence = null, string? Isolation = null);

internal sealed class ReviewExtensionCallCache
{
    public SemaphoreSlim Gate { get; } = new(1);
    public Dictionary<(string Name, string ArgumentsHash), ReviewExtensionResult> Results { get; } = [];
}

internal static class ReviewExtensionSteps
{
    private const string Prefix = "ext.";
    internal const int MaxInputs = 8;

    internal static bool TryReadDefault(WorkflowNode node, out JsonElement value)
    {
        value = default;
        if (!node.Params.TryGetValue("defaultValue", out var raw) || raw is not string json
            || Encoding.UTF8.GetByteCount(json) > 16 * 1024)
            return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            value = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool ValidRun(string? run) =>
        run is { Length: > 4 and <= 68 } && run.StartsWith(Prefix, StringComparison.Ordinal)
        && char.IsAsciiLetter(run[Prefix.Length])
        && run[Prefix.Length..].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal static bool TryBind(string expression, out string name, out Dictionary<string, JsonElement> arguments)
    {
        name = "";
        arguments = new(StringComparer.Ordinal);
        var open = expression.IndexOf('(');
        if (open < 0 || !expression.EndsWith(')') || !ValidRun(expression[..open]))
            return false;
        name = expression[Prefix.Length..open];
        var input = expression[(open + 1)..^1].Trim();
        if (input.Length == 0)
            return true;
        if (Encoding.UTF8.GetByteCount(input) > 16 * 1024)
            return false;
        try
        {
            using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (arguments.Count >= MaxInputs || !arguments.TryAdd(property.Name, property.Value.Clone()))
                    return false;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static void ResolveReferences(ReviewWalk walk, Dictionary<string, JsonElement> arguments)
    {
        foreach (var (key, value) in arguments.ToArray())
        {
            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 1
                || !value.TryGetProperty("$ref", out var reference) || reference.ValueKind != JsonValueKind.String)
                continue;
            arguments[key] = reference.GetString() switch
            {
                "pr.title" => JsonSerializer.SerializeToElement(walk.Run.Subject.Title),
                "pr.author" => JsonSerializer.SerializeToElement(walk.Run.Subject.AuthorLogin),
                "pr.number" => JsonSerializer.SerializeToElement(walk.Run.GitHubPrNumber),
                "run.round" => JsonSerializer.SerializeToElement(walk.Run.Round),
                _ => throw new FormatException("Review extension references an unknown review input."),
            };
        }
    }

    internal static IEnumerable<ReviewExtensionOutput> Evidence(ReviewWalk walk) =>
        walk.Workflow.Nodes.Where(node => node.Kind == ReviewNodeKind.Extension)
            .Select(node => walk.Latest(node.Id))
            .Where(row => row?.Status == ReviewNodeStatus.Succeeded)
            .Select(ReviewWalk.Output<ReviewExtensionOutput>)
            .OfType<ReviewExtensionOutput>()
            .Where(output => output.Evidence is not null);

    public static async Task<NodeResult> RunAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (!ValidRun(node.Run))
            return NodeResult.Fail("An extension node needs run: ext.<name>.");

        var name = node.Run![Prefix.Length..];
        var resolver = new ReviewInputResolver(walk, execution);
        var arguments = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var id in node.ListParam("inputs"))
        {
            var records = ReviewPromptInputs.Project(walk.Workflow.Node(id), resolver.Latest(id));
            if (records is null)
                return NodeResult.Fail("A declared extension input is unavailable.");
            arguments[id] = JsonSerializer.SerializeToElement(records, ReviewWalk.Json);
        }
        var output = await CallAsync(walk, name, arguments, ct);
        if (output.Status == "ok")
            return NodeResult.Ok(null, "Extension completed.", output);
        if (node.StringParam("onFailure") == "default" && ReviewWalk.OnFailure(walk.Policy, node) == "default"
            && output.Status is "timeout" or "http-error" or "transport-error" or "invalid-output" or "response-too-large"
                or "schema-mismatch" or "tool-error" or "process-error"
            && TryReadDefault(node, out var value))
            return NodeResult.Ok(null, "Extension failed and supplied its configured default.", output with { Value = value, UsedDefault = true });
        return NodeResult.Fail($"Extension failed ({output.Status}).", output: output);
    }

    internal static async Task<ReviewExtensionOutput> CallAsync(ReviewWalk walk, string name,
        IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct) =>
        await CallAsync(walk.Services.GetRequiredService<IReviewExtensionRegistry>(), walk.ExtensionCalls,
            new(walk.Run.GitHubRepositoryKey, walk.Run.GitHubPrNumber, walk.Iteration.BaseSha, walk.Iteration.HeadSha, walk.Run.Round),
            name, arguments, ct);

    internal static async Task<ReviewExtensionOutput> CallAsync(IReviewExtensionRegistry registry, ReviewExtensionCallCache cache,
        ReviewExtensionContext context, string name, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        var canonical = arguments.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var argumentsHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
        var request = new ReviewExtensionRequest(canonical, context);
        var start = Stopwatch.GetTimestamp();
        await cache.Gate.WaitAsync(ct);
        try
        {
            var key = (name.ToUpperInvariant(), argumentsHash);
            var cacheHit = cache.Results.TryGetValue(key, out var result);
            if (!cacheHit)
            {
                result = cache.Results.Count >= 64 ? new("call-limit") : await registry.InvokeAsync(name, request, ct);
                if (cache.Results.Count < 64)
                    cache.Results.Add(key, result);
            }
            return new(name, argumentsHash, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                result!.Status, result.Value, cacheHit || result.CacheHit, Evidence: result.Evidence, Isolation: result.Isolation);
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    internal static void Audit(ReviewWalk walk, ReviewExtensionOutput output) =>
        walk.Warnings.Add($"Extension {output.Extension}: {output.Status}, arguments SHA-256 {output.ArgumentsHash}, "
            + $"{output.LatencyMs} ms, cache hit {output.CacheHit}"
            + (output.Isolation is { } isolation ? $", isolation {isolation}" : ""));
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Execution;

internal sealed record ReviewExtensionOutput(string Extension, string ArgumentsHash, long LatencyMs, string Status,
    JsonElement? Value, bool CacheHit = false, bool UsedDefault = false);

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
        var argumentsHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(arguments)));
        var request = new ReviewExtensionRequest(arguments, new(walk.Run.GitHubRepositoryKey, walk.Run.GitHubPrNumber,
            walk.Iteration.BaseSha, walk.Iteration.HeadSha, walk.Run.Round));
        var registry = walk.Services.GetRequiredService<IReviewExtensionRegistry>();
        var start = Stopwatch.GetTimestamp();
        var result = await registry.InvokeAsync(name, request, ct);
        var output = new ReviewExtensionOutput(name, argumentsHash, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds,
            result.Status, result.Value, result.CacheHit);
        if (result.Status == "ok")
            return NodeResult.Ok(null, "Extension completed.", output);
        if (node.StringParam("onFailure") == "default" && ReviewWalk.OnFailure(walk.Policy, node) == "default"
            && result.Status is "timeout" or "http-error" or "transport-error" or "invalid-output" or "response-too-large"
                or "schema-mismatch" or "tool-error" or "process-error"
            && TryReadDefault(node, out var value))
            return NodeResult.Ok(null, "Extension failed and supplied its configured default.", output with { Value = value, UsedDefault = true });
        return NodeResult.Fail($"Extension failed ({result.Status}).", output: output);
    }
}

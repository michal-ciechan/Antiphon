using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Execution;

internal sealed record ReviewExtensionOutput(string Extension, string ArgumentsHash, long LatencyMs, string Status, JsonElement? Value);

internal static class ReviewExtensionSteps
{
    private const string Prefix = "ext.";
    private static readonly string EmptyArgumentsHash = Convert.ToHexString(SHA256.HashData("{}"u8));

    internal static bool ValidRun(string? run) =>
        run is { Length: > 4 and <= 68 } && run.StartsWith(Prefix, StringComparison.Ordinal)
        && char.IsAsciiLetter(run[Prefix.Length])
        && run[Prefix.Length..].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    public static async Task<NodeResult> RunAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (!ValidRun(node.Run))
            return NodeResult.Fail("An extension node needs run: ext.<name>.");

        var name = node.Run![Prefix.Length..];
        var registry = walk.Services.GetRequiredService<IReviewExtensionRegistry>();
        var start = Stopwatch.GetTimestamp();
        var result = await registry.InvokeAsync(name, walk.Run.GitHubRepositoryKey, ct);
        var output = new ReviewExtensionOutput(name, EmptyArgumentsHash, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds,
            result.Status, result.Value);
        return result.Status == "ok"
            ? NodeResult.Ok(null, "Extension completed.", output)
            : NodeResult.Fail($"Extension failed ({result.Status}).", output: output);
    }
}

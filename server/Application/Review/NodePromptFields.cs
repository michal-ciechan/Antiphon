using System.Text.Json;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Reads a stored Prompt execution for the run view's read-only inspector (GH-63 S2): the accepted schema
/// values, the bounded metadata of every chain call, and a failed run's reason. A Prompt execution stores
/// nothing else, so there is no raw prompt or response to show. Other kinds read null, and so does a row
/// that did not fail and has no readable output (older rows render as before).
/// </summary>
public static class NodePromptFields
{
    private const string ContinuedPrefix = "Failed, continued (onFailure: continue): ";

    public static NodePromptDto? Read(ReviewNodeExecution execution)
    {
        if (execution.Kind != ReviewNodeKind.Prompt)
            return null;

        var reason = FailureReason(execution);
        PromptOutput? output = null;
        if (execution.OutputJson is { Length: > 0 } json)
        {
            try
            {
                output = JsonSerializer.Deserialize<PromptOutput>(json, ReviewWalk.Json);
            }
            catch (JsonException)
            {
            }
        }

        if (output is null)
            return reason is null ? null : new NodePromptDto(null, [], reason);

        // jsonb keeps no key order, so the fields read back in ordinal key order.
        var fields = output.Values?.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new PromptFieldDto(pair.Key, pair.Value)).ToList();
        var attempts = (output.Attempts ?? []).Where(attempt => attempt is not null)
            .Select(a => new PromptAttemptDto(a.Provider, a.Outcome, a.Model, a.InputTokens, a.OutputTokens, a.CostUsd, a.CostBasis, a.LatencyMs))
            .ToList();
        return new NodePromptDto(fields, attempts, reason);
    }

    /// <summary>
    /// GitHub #169: a Prompt execution's stored attempts as stored (with each failed call's HTTP status and reason, and the
    /// artifact attempt that kept it), for the trace; empty for other kinds and unreadable rows.
    /// </summary>
    internal static IReadOnlyList<PromptAttempt> ReadAttempts(ReviewNodeExecution execution)
    {
        if (execution.Kind != ReviewNodeKind.Prompt || execution.OutputJson is not { Length: > 0 } json)
            return [];
        try
        {
            return (JsonSerializer.Deserialize<PromptOutput>(json, ReviewWalk.Json)?.Attempts ?? []).Where(a => a is not null).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The executor's first summary line for a failure, without the continue-policy prefix.</summary>
    private static string? FailureReason(ReviewNodeExecution execution)
    {
        if (execution.Status is not (ReviewNodeStatus.Failed or ReviewNodeStatus.FailedContinued) || execution.Summary is not { } summary)
            return null;

        if (execution.Status == ReviewNodeStatus.FailedContinued && summary.StartsWith(ContinuedPrefix, StringComparison.Ordinal))
            summary = summary[ContinuedPrefix.Length..];
        var line = summary.Split('\n', 2)[0].TrimEnd('\r');
        return line.Length > 0 ? line : null;
    }
}

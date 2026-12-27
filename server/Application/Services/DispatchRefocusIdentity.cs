using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Durable identity of the housekeeping command before an unrelated warm dispatch.
/// This excludes a positively identified non-brief; it never proves brief delivery.
/// Untagged legacy rows and inconsistent purpose/body/ownership remain uncertain.
/// </summary>
internal static class DispatchRefocusIdentity
{
    // CARD-0041: echo, manual boundary, continuation, command wrapper and output.
    // Arrival order can vary. One more entry rules out this exception to the prompt gate.
    public const int CompletedRowCount = 5;

    public static bool IsCompletedRefocusOnly(
        IReadOnlyList<RefocusTranscriptRow> rows, string body, AgentKind kind) =>
        rows.Count == CompletedRowCount
        && ProviderContractCatalog.For(kind).RefocusCompact.Command is { } command
        && rows.All(r => r.Timestamp is not null)
        && rows.Any(r => r.Kind == TranscriptKinds.UserPrompt && r.Text == body)
        && rows.Any(r => TranscriptKinds.IsManualCompactBoundary(r.Kind, r.Text))
        && rows.Any(r => TranscriptKinds.IsCompactionContinuationPrompt(r.Kind, r.Text))
        && rows.Any(r => TranscriptKinds.TryReadLocalCommandName(r.Kind, r.Text) == command)
        && rows.Any(r => r.Kind == TranscriptKinds.UserPrompt
            && r.Text?.TrimStart().StartsWith(TranscriptKinds.LocalCommandStdoutPrefix, StringComparison.Ordinal) == true);

    public static string Key(DispatchBriefEnsureRequest request, AgentKind kind) =>
        FormattableString.Invariant($"refocus-compact:v1:{request.TaskId:D}:{request.Attempt}:{request.SessionId:D}:{SessionGeneration.Normalize(request.DispatchedAt).Ticks}:{SessionGeneration.Normalize(request.SessionStartedAt).Ticks}:{kind}");

    public static string Body(string command, string goal)
    {
        var focus = goal.ReplaceLineEndings(" ").Trim();
        if (focus.Length > 300) focus = focus[..300];
        return $"{command} This session is being handed NEW, unrelated work. Keep only context useful for: {focus}".TrimEnd();
    }

    public static bool Matches(DispatchBriefRowEvidence row, DispatchBriefEnsureRequest request,
        AgentKind? sessionKind, string? goal)
    {
        if (sessionKind is not AgentKind kind || !Enum.IsDefined(kind) || goal is null
            || row.AgentSessionId != request.SessionId || row.ExecutionTaskId != request.TaskId
            || row.Origin != QueuedMessageOrigin.Delegation || row.SourceTaskId is not null
            || row.SourceLandNotificationId is not null || row.RulesCoveredByMessageId is not null
            || !string.IsNullOrEmpty(row.RemoteSpillBody) || !string.IsNullOrEmpty(row.RemoteSpillRelativePath)
            || string.IsNullOrEmpty(row.Body) || row.Body.Contains("[antiphon-task:", StringComparison.Ordinal)
            || SessionGeneration.Normalize(row.CreatedAt) < SessionGeneration.Normalize(request.DispatchedAt)
            || !string.Equals(row.ConversationKey, Key(request, kind), StringComparison.Ordinal))
            return false;

        var compact = ProviderContractCatalog.For(kind).RefocusCompact;
        return compact is { State: AgentTuiCapabilityState.Supported, Command: not null }
            && string.Equals(row.Body, Body(compact.Command, goal), StringComparison.Ordinal);
    }
}

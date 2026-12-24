using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// One aged Pending note. <see cref="Idle"/> is a Running Claude session that is not Working.
/// <see cref="Alerted"/> means this session generation already raised its adopted-session Error.
/// </summary>
public sealed record PendingNotesAgedRow(
    Guid Id, Guid SessionId, DateTime Since, bool Idle, bool Alerted, Guid? AgentId, string? AgentName);

/// <summary>
/// CARD-2693: a Running session adopted by a restarted runner refuses every guarded Claude write
/// until a relaunch. One Error per session generation, combined per supervisor tick.
/// </summary>
public static class DeafSession
{
    public const string AlertKeyPrefix = "supervisor:session-deaf:";

    // The digest shows 200 characters of detail. Keep the runbook anchor inside them.
    public const string Guidance = "Adopted by a runner restart, so queued notes are refused. "
        + "Prune stale Pending notes, then stop and start each agent. "
        + "docs/incident-runbook-standing-agent-recovery.md#7-adopted-sessions";

    public static string Name(PendingNotesAgedRow row) =>
        row.AgentName ?? $"session {row.SessionId.ToString("N")[..8]}";

    public static string AlertTitle(IEnumerable<string> names) => ColumnText.Clip(
        "Stopped receiving messages: " + string.Join(", ",
            names.Select(name => ColumnText.Clip(name.ReplaceLineEndings(" "), 64))), 400);
}

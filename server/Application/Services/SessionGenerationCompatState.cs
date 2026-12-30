using System.Collections.Concurrent;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0502 D-5: one compatibility report per session per server uptime for unbound
/// legacy exits and runner DTOs that carry no accepted generation.
/// CARD-2144: the stop-retry audits use separate latches, so an unbound-exit report
/// cannot consume them and they cannot consume the exit report.
/// </summary>
public sealed class SessionGenerationCompatState
{
    private readonly ConcurrentDictionary<Guid, byte> _reported = new();
    private readonly ConcurrentDictionary<Guid, byte> _killSuperseded = new();
    private readonly ConcurrentDictionary<Guid, byte> _killLegacy = new();

    public bool TryReport(Guid sessionId) => _reported.TryAdd(sessionId, 0);

    /// <summary>One superseded-generation stop-retry audit per session per server uptime.</summary>
    public bool TryReportKillSuperseded(Guid sessionId) => _killSuperseded.TryAdd(sessionId, 0);

    /// <summary>One legacy-runner stop-retry audit per session per server uptime.</summary>
    public bool TryReportKillLegacy(Guid sessionId) => _killLegacy.TryAdd(sessionId, 0);
}

internal static class SessionStopGuidance
{
    private const string DesktopRestart =
        "run scripts/antiphon restart-session-runner from the main checkout on the desktop, then retry.";

    internal const string LegacyRunner =
        "The desktop runner is too old to tell this session's process from another. From the main checkout on the desktop, run scripts/antiphon restart-session-runner, then retry.";

    internal const string Mismatch =
        "The process has no matching start time for this session. To avoid closing someone else's work, close only that process, then "
        + DesktopRestart;

    /// <summary>The stop was skipped because the runner did not confirm it. Nothing here is safe to close.</summary>
    internal const string UnconfirmedStop =
        "Antiphon could not confirm the stop. Check the runner is connected, and retry.";

    internal static string Delete(string? runnerId, Guid sessionId) =>
        IsDesktop(runnerId)
            ? "If the desktop runner is too old to tell this session's process from another, " + DesktopRestart
              + " If the process has no matching start time, close only that process, then " + DesktopRestart
              + " Otherwise check the runner is connected, and retry."
            : RemoteDelete(runnerId!, sessionId);

    internal static string RemoteMismatch(string runnerId, Guid sessionId) =>
        RemoteMismatchPrefix + runnerId + " --session-id " + sessionId.ToString("D")
        + " --reason \"start time does not match\", then retry in a few minutes.";

    /// <summary>
    /// A stored refusal is advice about a stop that did not happen. A later close replaces it.
    /// Any other reason, including "kill not delivered", is not a refusal. A failed exit event replaces it too.
    /// Sentences from before this repair still match, so an in-flight row clears too.
    /// </summary>
    internal static bool IsRefusal(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
            return false;
        if (reason is Mismatch or LegacyRunner or UnconfirmedStop)
            return true;
        if (reason == Delete(null, Guid.Empty))
            return true;
        return reason.StartsWith(RemoteMismatchPrefix, StringComparison.Ordinal)
            || reason.StartsWith(OldRemoteMismatchPrefix, StringComparison.Ordinal)
            || reason.StartsWith(RemoteDeletePrefix, StringComparison.Ordinal);
    }

    private const string RemoteMismatchPrefix =
        "The process has no matching start time for this session. Check that the process belongs to this session. Only the operator, as the account the server runs under, can run scripts/antiphon runner-slots release --runner-id ";

    private const string OldRemoteMismatchPrefix =
        "The process has no matching start time for this session. To avoid closing someone else's work, close only that process, then restart the ";

    private const string RemoteDeletePrefix =
        "Check that the process belongs to this session. If it is alive under another start time, or has exited, only the operator, as the account the server runs under, runs scripts/antiphon runner-slots release --runner-id ";

    private static string RemoteDelete(string runnerId, Guid sessionId) =>
        RemoteDeletePrefix + runnerId + " --session-id " + sessionId.ToString("D")
        + " --reason \"release this session\", then retries in a few minutes. If the runner is offline, check it is connected, then retry.";

    private static bool IsDesktop(string? runnerId) =>
        string.IsNullOrWhiteSpace(runnerId) || runnerId == PhoneHomeProtocol.LocalRunnerId;
}

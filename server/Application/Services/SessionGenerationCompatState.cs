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

    internal static string Delete(string? runnerId) =>
        IsDesktop(runnerId)
            ? "If the desktop runner is too old to tell this session's process from another, " + DesktopRestart
              + " If the process has no matching start time, close only that process, then " + DesktopRestart
              + " Otherwise check the runner is connected, and retry."
            : RemoteDelete(runnerId!);

    internal static string RemoteMismatch(string runnerId) =>
        "The process has no matching start time for this session. To avoid closing someone else's work, close only that process, then restart the "
        + runnerId + " session runner, then retry.";

    private static string RemoteDelete(string runnerId) =>
        "If the " + runnerId + " runner is too old to tell this session's process from another, restart the "
        + runnerId + " session runner, then retry. If the process has no matching start time, close only that process, then restart the "
        + runnerId + " session runner, then retry. Otherwise check the runner is connected, and retry.";

    private static bool IsDesktop(string? runnerId) =>
        string.IsNullOrWhiteSpace(runnerId) || runnerId == PhoneHomeProtocol.LocalRunnerId;
}

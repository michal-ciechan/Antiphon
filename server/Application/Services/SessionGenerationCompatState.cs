using System.Collections.Concurrent;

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
    private const string UpdateRunner =
        "run scripts/antiphon restart-session-runner from the updated main checkout on the desktop, then retry.";
    private const string CheckProcess =
        "ask the operator to verify which process belongs to this session on the runner and close only that process. "
        + "Restarting the runner cannot restore a missing start time.";

    internal const string LegacyRunner =
        "The desktop runner cannot check session start times (sessionGenerationV1). To update it, " + UpdateRunner;
    internal const string Mismatch =
        "The process has no matching start time for this session. To avoid closing someone else's work, " + CheckProcess;

    // Delete sees only whether the session is still live or unconfirmed.
    internal const string Unconfirmed =
        "If the desktop runner is too old to check session start times (sessionGenerationV1), " + UpdateRunner
        + " If the process has no matching start time, " + CheckProcess;
}

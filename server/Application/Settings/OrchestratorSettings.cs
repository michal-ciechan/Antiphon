using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Settings;

public sealed class OrchestratorSettings
{
    public GitHubReviewPickupSettings GitHubReviewPickup { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 30;
    public int MaxDispatchesPerTick { get; set; } = 25;
    public int DefaultCols { get; set; } = 120;
    public int DefaultRows { get; set; } = 30;
    public int ContinuationDelayMs { get; set; } = 1_000;
    public int FailureBackoffBaseMs { get; set; } = 10_000;
    public int FailureBackoffMaxMs { get; set; } = 300_000;
    public int StartingSessionGraceSeconds { get; set; } = 300;
    public string? InternalTrackerRepositoryPathPrefix { get; set; }

    /// <summary>
    /// Minimum minutes between read-only external tracker syncs on the orchestrator tick.
    /// Default 30 so activating a real GitHub board does not poll every 30 seconds.
    /// 0 = every tick (pre-CARD-0166 behaviour).
    /// </summary>
    public int TrackerSyncIntervalMinutes { get; set; } = 30;
}

public sealed class GitHubReviewPickupSettings
{
    public int PollIntervalMinutes { get; set; } = 5;
    public int MaxInFlight { get; set; } = 1;
    public int MaxPerUtcDay { get; set; } = 6;
    public AgentKind AgentKind { get; set; } = AgentKind.Codex;
    public AgentModelLevel ModelLevel { get; set; } = AgentModelLevel.High;
}

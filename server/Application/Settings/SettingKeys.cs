using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #264: which configuration keys a database override may set, which the catalog must never show, and which
/// the server applies without a restart.
/// </summary>
public static class SettingKeys
{
    /// <summary>The switch for database overrides (default on). Read before the database layer loads, so it cannot be overridden there.</summary>
    public const string OverridesEnabledKey = "Settings:DatabaseOverrides:Enabled";

    /// <summary>Seconds between reloads of the override rows (default 5).</summary>
    public const string OverridesPollSecondsKey = "Settings:DatabaseOverrides:PollSeconds";

    public const int DefaultPollSeconds = 5;

    /// <summary>
    /// Sections read before the database layer loads: the database connection itself and the override switch. An
    /// override of them could never apply, so it is refused.
    /// </summary>
    private static readonly string[] BootstrapSections = ["ConnectionStrings", "Postgres", "Settings:DatabaseOverrides"];

    /// <summary>
    /// Sections whose every reader takes the value per use from an options monitor (or from <c>IOptions&lt;T&gt;.Value</c> served by
    /// the monitor, <c>LiveOptions</c>), so an override applies at once. Each entry was checked reader by reader; every other key
    /// needs a restart until it is converted (#264 slice 4).
    /// </summary>
    public static readonly IReadOnlyList<string> LiveSections =
    [
        "Resilience", "Review:Credentials", "Review:Policy", "Schedules",
        // GitHub #264 slice 5: the review engine's knobs.
        "Review:Agents", "Review:Reviewers", "Review:ContextSelection", "Review:ContextPlan", "Review:Decisions", "Review:Completions",
        "Review:ModelCache", "Review:Intake",
        // GitHub #274: the context-miss map, read per request and per context plan.
        "Review:ContextMap",
        // GitHub #344: when an ignored pull request comes back, read per list request.
        "Review:Queue",
        // GitHub #358: the per-check report's flag thresholds, read per request.
        "Review:Stats:Checks",
        "Review:Authors",
        // GitHub #324: read per code-host call and per reconcile check.
        "Review:CodeHostCalls",
        // CARD-2424's command node keys sit in the root Review section, but the step and the runner read them from the options monitor.
        "Review:CommandNodesEnabled", "Review:CommandIsolation", "Review:CommandTimeoutSeconds",
        // CARD-2493: the review background services read their settings every tick.
        "Review:Executor", "Review:Polling", "Review:Triggers", "Review:Replies:Mentions", "Review:Trace:Otlp",
        // CARD-2495: the orchestration sections whose readers take .Value per call, per scope or per job run.
        "BlockedTaskParking", "WorkspaceAdmission", "Attention", "ExpectationWatchdog", "Watchdog", "Landing",
        // CARD-2494: the file classifier is rebuilt when its globs change; the artifact size and retention limits are read per use.
        "Review:Files", "Review:Artifacts",
        // CARD-2495 slice 2: scoped readers copy the value per scope; the singletons, hosted loops and session adapters read it per use.
        "Delegation", "Supervision",
        // GitHub #290: the avatar style, upload limits and approval, read per request.
        "People:Avatars",
        // The board summary's terminal-column cap and the card list bounds: BoardService and CardService copy .Value per scope.
        "Cards",
        // CARD-2896 S2: the retention service is built per sweep scope and reads the task mode again between its mark writes.
        "Retention",
    ];

    /// <summary>Keys inside a <see cref="LiveSections"/> section that are still read once at startup (a worker count).</summary>
    public static readonly IReadOnlyList<string> RestartKeys =
    [
        "Schedules:CommandWorkers",
        // Decides at startup whether the tree-sitter splitter is registered at all.
        "Review:ContextSelection:Splitters:TreeSitterEnabled",
        // CARD-2493: read once, by the exporter's first scan after startup.
        "Review:Trace:Otlp:StartupLookbackMinutes",
        // CARD-2493: the trigger rule defaults (a separate options type) are still served from the plain options cache.
        "Review:Triggers:Defaults",
        // CARD-2495: the occupancy loop returns at startup while the seat watch is off, and builds its timer once.
        "Attention:SeatWatchEnabled", "Attention:OccupancySampleIntervalSeconds",
        // CARD-2495: the Hangfire job is registered at startup only while the watchdog is on (the timing is resolved per scope, slice 2).
        "ExpectationWatchdog:Enabled",
        // CARD-2495: the scan loop returns at startup while the watchdog is off, and builds its timer once.
        "Watchdog:Enabled", "Watchdog:ScanIntervalMs",
        // CARD-2896 S2: the retention sweep builds its timer once.
        "Retention:SweepHours",
        // CARD-2495: the branch deletion job is registered at startup only while deletion is on, under this id and schedule.
        "Landing:DeleteSourceBranchAfterPublication", "Landing:SourceBranchDeletionJobId", "Landing:SourceBranchDeletionCron",
        // CARD-2494: the artifact storage is composed once: which store, its path or bucket and client, whether the sweeper and the
        // pruner run (and the pruner's interval), and the agent runners' copy of ExcludePullRequestText taken when they are built.
        "Review:Artifacts:Store", "Review:Artifacts:Path", "Review:Artifacts:S3", "Review:Artifacts:SweepEnabled", "Review:Artifacts:Prune",
        "Review:Artifacts:ExcludePullRequestText",
        // CARD-2495 slice 2: the dispatcher, check worker and land sweep loops return at startup while delegation is off, and the dispatcher
        // takes its interval once; the check worker provisions the interpreter once.
        "Delegation:Enabled", "Delegation:PollIntervalSeconds", "Delegation:CheckEnabled", "Delegation:CheckInterpreterEnabled",
        // CARD-2495 slice 2: the land sweep's and the diagnose sweep's timers are built once; the diagnose and distiller workers return at
        // startup while off, and the distiller channel is bounded once.
        "Delegation:LandSweepSeconds", "Delegation:DiagnoseEnabled", "Delegation:DiagnoseSweepEnabled", "Delegation:DiagnoseSweepMinutes",
        "Delegation:OutputDistillerEnabled", "Delegation:OutputDistillerQueueCapacity",
        // CARD-2495 slice 2: the supervisor and session health loops return at startup while supervision is off; the supervisor's timer is
        // built once; the boot clock takes its catch-up window once.
        "Supervision:Enabled", "Supervision:TickSeconds", "Supervision:ServerOutageCatchUpMinutes",
        // CARD-2495 slice 2: the AppHost watchdog state loop and the session health loop return at startup while off and build their timers once.
        "Supervision:AppHostWatchdogState:Enabled", "Supervision:AppHostWatchdogState:PollSeconds",
        "Supervision:RcWatch:Enabled", "Supervision:RcWatch:ProbeIntervalSeconds",
        "Supervision:RcModalWatch:Enabled", "Supervision:RcModalWatch:ProbeIntervalSeconds",
    ];

    /// <summary>
    /// A secret (<see cref="SettingOverrideRules.IsSecret"/>): never stored as an override and never shown; the catalog reports only that
    /// it is set and where from.
    /// </summary>
    public static bool IsSecret(string key) => SettingOverrideRules.IsSecret(key);

    public static bool IsBootstrap(string key) => BootstrapSections.Any(section => InSection(key, section));

    public static bool IsLive(string key) =>
        LiveSections.Any(section => InSection(key, section)) && !RestartKeys.Any(restart => InSection(key, restart));

    /// <summary>Why an override of <paramref name="key"/> cannot apply, or null when it can.</summary>
    public static string? Refusal(string key) =>
        SettingOverrideRules.IsMalformed(key)
            ? "not a configuration key"
            : IsSecret(key)
                ? "a secret: secrets are never stored in the database"
                : IsBootstrap(key)
                    ? "read before the database layer loads"
                    : null;

    private static bool InSection(string key, string section) => SettingOverrideRules.InSection(key, section);
}

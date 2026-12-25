using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Settings;

public sealed class PhoneHomeRunnerSettings
{
    public bool Enabled { get; set; }
    public string AllowedRunnerId { get; set; } = "grok-linux";

    /// <summary>
    /// CARD-0604 D-2/D-14: when true the runner is a bounded pool rather than one pinned agent,
    /// so <see cref="StandingAgentId"/> becomes optional and delegated Worktree tasks may be
    /// routed to it. Card-backed starts, OnAgent, Shared, ReadOnly and pins stay refused.
    /// </summary>
    public bool AllowDelegatedTasks { get; set; }

    public Guid StandingAgentId { get; set; }
    public string HostWorkspaceRoot { get; set; } = "";
    public string RunnerWorkspace { get; set; } = "/work";

    /// <summary>The runner-side checkout the mirror worktrees are created from (CARD-0604 D-15).</summary>
    public string RunnerRepository { get; set; } = "/work/repos/antiphon";

    /// <summary>
    /// Image-owned executables a runner-bound Raw agent may project to. Anything outside this list
    /// (or "grok") is refused: the runner must never be told to run an arbitrary host path.
    /// </summary>
    public IReadOnlyList<string> RawExeAllowList { get; set; } = ["/bin/sh", "/bin/bash", "/usr/local/bin/pwsh"];

    /// <summary>Upper bound on a registration's declared capacity (CARD-0604 D-14).</summary>
    public int MaxCapacity { get; set; } = 10;

    public string ChildGrokHome { get; set; } = "/state/grok";
    public string ChildClaudeHome { get; set; } = "/state/claude";
    public bool ClaudeAuthProbeEnabled { get; set; } = true;

    /// <summary>
    /// CARD-0660 D-3: the runner-only Codex home, projected as <c>CODEX_HOME</c> on every
    /// runner-bound Codex launch. It must agree with the runner's compose <c>CODEX_HOME</c> and
    /// <c>PhoneHome__CodexHome</c>; a desktop or <c>/tmp</c> home is refused.
    /// </summary>
    public string ChildCodexHome { get; set; } = "/state/codex";

    /// <summary>
    /// CARD-0660 D-9: a runner-bound Codex create/retry asks THAT runner whether its Codex home has
    /// a login. Only a definite "no" refuses; the answer is a presence hint, never token validity.
    /// </summary>
    public bool CodexAuthProbeEnabled { get; set; } = true;
    public string CallbackOrigin { get; set; } = "";
    public string SharedSecret { get; set; } = "";
    public int TicketTtlSeconds { get; set; } = 30;
    public int HeartbeatSeconds { get; set; } = PhoneHomeProtocol.DefaultHeartbeatSeconds;
    public int LeaseSeconds { get; set; } = PhoneHomeProtocol.DefaultLeaseSeconds;

    /// <summary>
    /// CARD-2398. Seconds of silence before a phone-home socket is aborted. 0 is the rollback:
    /// no advertisement, no ack, and no abort. A positive value must be at least twice
    /// <see cref="HeartbeatSeconds"/> and strictly below <see cref="LeaseSeconds"/>.
    /// </summary>
    public int HeartbeatDeadlineSeconds { get; set; } = PhoneHomeProtocol.DefaultHeartbeatDeadlineSeconds;

    /// <summary>
    /// CARD-1424 D-2/D-8: after an ambiguous failed desktop capabilities probe (deadline, limiter,
    /// circuit, transport), the desktop row keeps its last good answer while that answer is at most
    /// this old. A definite failure (refused, HTTP status, bad body) goes stale at once. <c>0</c> is
    /// the rollback: every failure is stale, as before. Read whether or not <see cref="Enabled"/> is set.
    /// </summary>
    public int DesktopCapabilitiesGraceSeconds { get; set; } = 180;

    /// <summary>CARD-1424 D-5: within one failure streak with an unchanged reason, at most one Warning per this many seconds.</summary>
    public int DesktopCapabilitiesFailureLogSeconds { get; set; } = 60;

    /// <summary>
    /// CARD-0633 D-2: after a catch-up List fails or times out, the recovery pump waits this long
    /// (on the live connection's clock) before asking again. The runner stays dispatch-ineligible
    /// meanwhile; without the delay a fast-failing List would be re-sent every 50 ms.
    /// </summary>
    public int CatchUpRetrySeconds { get; set; } = 5;

    /// <summary>
    /// CARD-1964 D-1: the recovery pump's budget for one List (catch-up and inventory refresh), on
    /// the connection's clock. The reply timer is 60 s; the rest covers the send gate and the write,
    /// which are outside it. <c>0</c> or less removes the bound (the rollback).
    /// </summary>
    public int CatchUpListTimeoutSeconds { get; set; } = 90;

    /// <summary>
    /// CARD-1964 D-3: one session's catch-up budget, shared by its owner lookup, transcript fetch
    /// and persist. A session that runs out is skipped and counted unverified; it keeps its seat.
    /// <c>0</c> or less removes the bound.
    /// </summary>
    public int CatchUpSessionTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// CARD-1964 D-3: the whole catch-up budget after any test hold. Once the List has completed,
    /// running out skips the remaining sessions and eligibility rests on that List. <c>0</c> or
    /// less removes the bound.
    /// </summary>
    public int CatchUpTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// CARD-1964 watchdog: a runner with no completed List for this many inventory refresh
    /// intervals gets one Error and one restart of its recovery cycle. <c>0</c> or less turns the
    /// watchdog off.
    /// </summary>
    public int RecoveryWatchdogIntervals { get; set; } = 6;

    /// <summary>CARD-1964 watchdog: real seconds between polls. <c>0</c> or less leaves the watchdog loop stopped.</summary>
    public int RecoveryWatchdogPollSeconds { get; set; } = 10;

    /// <summary>CARD-1964 D-5: within one lease re-recovery refusal streak, at most one Warning per this many seconds.</summary>
    public int RecoveryRefusalLogSeconds { get; set; } = 60;

    /// <summary>
    /// CARD-0679 D-10: while a connection is recovered, the recovery pump re-reads the runner's
    /// List this often to refresh the cached inventory <c>ListLiveSessions</c> reads. Launch acks,
    /// exits and kills update it between refreshes. <c>0</c> or less disables the refresh.
    /// </summary>
    public int InventoryRefreshSeconds { get; set; } = 30;

    /// <summary>
    /// CARD-0679 D-10 (review 57fa2e6a): a cached inventory entry that no refresh List, launch ack
    /// or event has confirmed for this many <see cref="InventoryRefreshSeconds"/> intervals no longer
    /// counts as live, so refreshes that keep failing while heartbeats hold the lease cannot keep a
    /// lost session "live" forever. The pump logs a Warning when this many refreshes in a row fail.
    /// <c>0</c> or less (or a disabled refresh) removes the bound.
    /// </summary>
    public int InventoryStaleAfterRefreshes { get; set; } = 3;

    /// <summary>The age past which a cached inventory entry stops counting as live, or null for no bound.</summary>
    public TimeSpan? InventoryMaxAge =>
        InventoryRefreshSeconds > 0 && InventoryStaleAfterRefreshes > 0
            ? TimeSpan.FromSeconds((double)InventoryRefreshSeconds * InventoryStaleAfterRefreshes)
            : null;

    /// <summary>
    /// CARD-0679 D-3: how long the recovery pump trusts a "not ours" owner lookup for one session on
    /// one connection before reading the binding again (a match is trusted for the connection's
    /// life). Short, so a session row committed just after its first event is still picked up;
    /// <c>0</c> re-reads every miss.
    /// </summary>
    public int OwnerCacheNegativeSeconds { get; set; } = 5;

    /// <summary>Fixed per-connection observers. One restores serial observation for diagnosis.</summary>
    public int EventConsumerConcurrency { get; set; } = 4;

    /// <summary>
    /// CARD-1219 D-2/D-3: the <c>TranscriptIncidentReplayGuard</c> window; minimum 1 per
    /// <c>PhoneHomeRunnerSettingsValidatorTests.Replay_window_below_one_second_is_refused</c>.
    /// </summary>
    public int TranscriptIncidentReplayWindowSeconds { get; set; } = 900;

    /// <summary>
    /// CARD-0679 D-8: how many times a remote launch retries its Start-to-ready segment after the
    /// phone-home connection is lost under it (re-attach after the runner acknowledged the Launch,
    /// re-launch before). <c>0</c> fails on the first loss.
    /// </summary>
    public int LaunchTransportRetries { get; set; } = 2;

    /// <summary>
    /// CARD-0679 D-8: how long one retry waits for the runner to be dispatch-eligible again before
    /// the launch fails. Defaults to the lease; the row stays Starting while it waits.
    /// </summary>
    public int LaunchReattachWaitSeconds { get; set; } = PhoneHomeProtocol.DefaultLeaseSeconds;

    /// <summary>
    /// CARD-0653: the owner-only file holding the operator credential for every operator surface.
    /// Empty means <c>%LOCALAPPDATA%\Antiphon\operator-token</c> (else the XDG data home). Set
    /// from <c>Operator:TokenPath</c> first, this legacy key second (CARD-0676 F-1; Program.cs).
    /// </summary>
    public string OperatorTokenPath { get; set; } = "";

    public const string DefaultSlotReconcileCron = "*/2 * * * *";

    /// <summary>CARD-0653: how often pending slot-release intents are reconciled.</summary>
    public string SlotReconcileCron { get; set; } = DefaultSlotReconcileCron;

    public string RunnerRetireCron { get; set; } = "* * * * *";
    public int RetireMinDrainSeconds { get; set; } = 60;
    public int RetireIdleSeconds { get; set; } = 120;

    public PhoneHomeLimits Limits { get; set; } = new();

    /// <summary>
    /// CARD-0710 D-6. When this map is non-empty it is the only remote configuration: the singleton
    /// keys above are ignored. An empty map normalizes those keys into one entry.
    /// </summary>
    public Dictionary<string, PhoneHomeRunnerEntry> Runners { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>One configured phone-home runner. Secrets stay on the entry; nothing here is logged.</summary>
public sealed class PhoneHomeRunnerEntry
{
    public bool Enabled { get; set; } = true;
    public string DisplayName { get; set; } = "";
    public bool AllowDelegatedTasks { get; set; }
    public Guid StandingAgentId { get; set; }
    public string HostWorkspaceRoot { get; set; } = "";
    public string RunnerWorkspace { get; set; } = "/work";
    public string RunnerRepository { get; set; } = "/work/repos/antiphon";
    public IReadOnlyList<string> RawExeAllowList { get; set; } = ["/bin/sh", "/bin/bash", "/usr/local/bin/pwsh"];
    public int MaxCapacity { get; set; } = 10;
    public string ChildGrokHome { get; set; } = "/state/grok";
    public string ChildClaudeHome { get; set; } = "/state/claude";
    public bool ClaudeAuthProbeEnabled { get; set; } = true;
    public string ChildCodexHome { get; set; } = "/state/codex";
    public bool CodexAuthProbeEnabled { get; set; } = true;
    public string CallbackOrigin { get; set; } = "";
    public string SharedSecret { get; set; } = "";
}

public sealed record ResolvedPhoneHomeRunner(string Id, PhoneHomeRunnerEntry Entry);

public static class PhoneHomeRunnerCatalog
{
    public static bool UsesMap(PhoneHomeRunnerSettings settings) => settings.Runners is { Count: > 0 };

    /// <summary>Enabled remotes. Empty when phone-home is off. Map entries win over the singleton.</summary>
    public static IReadOnlyList<ResolvedPhoneHomeRunner> Resolve(PhoneHomeRunnerSettings settings)
    {
        if (!settings.Enabled)
            return [];
        if (UsesMap(settings))
        {
            var list = new List<ResolvedPhoneHomeRunner>();
            foreach (var (key, entry) in settings.Runners)
            {
                if (string.IsNullOrWhiteSpace(key) || entry is not { Enabled: true })
                    continue;
                list.Add(new ResolvedPhoneHomeRunner(key.Trim(), entry));
            }

            return list;
        }

        if (string.IsNullOrWhiteSpace(settings.AllowedRunnerId))
            return [];
        return [new ResolvedPhoneHomeRunner(settings.AllowedRunnerId.Trim(), FromLegacy(settings))];
    }

    /// <summary>Every map entry, including disabled ones. Legacy mode is the one normalized entry.</summary>
    public static IReadOnlyList<ResolvedPhoneHomeRunner> Configured(PhoneHomeRunnerSettings settings)
    {
        if (UsesMap(settings))
        {
            var list = new List<ResolvedPhoneHomeRunner>();
            foreach (var (key, entry) in settings.Runners)
            {
                if (string.IsNullOrWhiteSpace(key) || entry is null)
                    continue;
                list.Add(new ResolvedPhoneHomeRunner(key.Trim(), entry));
            }

            return list;
        }

        return Resolve(settings);
    }

    public static PhoneHomeRunnerEntry FromLegacy(PhoneHomeRunnerSettings settings) => new()
    {
        Enabled = true,
        DisplayName = settings.AllowedRunnerId.Trim(),
        AllowDelegatedTasks = settings.AllowDelegatedTasks,
        StandingAgentId = settings.StandingAgentId,
        HostWorkspaceRoot = settings.HostWorkspaceRoot,
        RunnerWorkspace = settings.RunnerWorkspace,
        RunnerRepository = settings.RunnerRepository,
        RawExeAllowList = settings.RawExeAllowList,
        MaxCapacity = settings.MaxCapacity,
        ChildGrokHome = settings.ChildGrokHome,
        ChildClaudeHome = settings.ChildClaudeHome,
        ClaudeAuthProbeEnabled = settings.ClaudeAuthProbeEnabled,
        ChildCodexHome = settings.ChildCodexHome,
        CodexAuthProbeEnabled = settings.CodexAuthProbeEnabled,
        CallbackOrigin = settings.CallbackOrigin,
        SharedSecret = settings.SharedSecret,
    };
}

public static class PhoneHomeRunnerSettingsRules
{
    public static IReadOnlyList<string> Validate(PhoneHomeRunnerSettings options)
    {
        var failures = new List<string>();
        if (!options.Enabled)
            return failures;
        if (PhoneHomeRunnerCatalog.UsesMap(options))
        {
            ValidateMapped(options, failures);
            ValidateGlobal(options, failures);
            return failures;
        }

        if (string.IsNullOrWhiteSpace(options.AllowedRunnerId) || options.AllowedRunnerId.Length > 64)
            failures.Add("PhoneHomeRunner:AllowedRunnerId must be a non-empty string of at most 64 characters.");
        // CARD-0659 D-1: "local" is the reserved desktop token in task creation and the directory.
        else if (options.AllowedRunnerId.Trim().Equals(PhoneHomeProtocol.LocalRunnerId, StringComparison.OrdinalIgnoreCase)
            || options.AllowedRunnerId.Trim().Equals(RunnerPlatformWire.DesktopId, StringComparison.OrdinalIgnoreCase))
            failures.Add($"PhoneHomeRunner:AllowedRunnerId must not be the reserved desktop id '{PhoneHomeProtocol.LocalRunnerId}' or '{RunnerPlatformWire.DesktopId}'.");
        // CARD-0604 D-14: a pinned standing agent is still required when the runner is NOT a pool.
        // With AllowDelegatedTasks the dispatcher creates its own pool delegates, so pinning one
        // named agent would be a second, contradictory shape rather than a safety net.
        if (options.StandingAgentId == Guid.Empty && !options.AllowDelegatedTasks)
            failures.Add("PhoneHomeRunner:StandingAgentId must be set when enabled unless AllowDelegatedTasks is true.");
        if (string.IsNullOrWhiteSpace(options.HostWorkspaceRoot))
            failures.Add("PhoneHomeRunner:HostWorkspaceRoot must be set when enabled.");
        if (!RunnerPathForm.IsAbsolute(options.RunnerWorkspace))
            failures.Add("PhoneHomeRunner:RunnerWorkspace must be a POSIX absolute path or a drive-rooted Windows path.");
        if (!RunnerPathForm.IsAbsolute(options.RunnerRepository))
            failures.Add("PhoneHomeRunner:RunnerRepository must be a POSIX absolute path or a drive-rooted Windows path.");
        if (options.MaxCapacity <= 0)
            failures.Add("PhoneHomeRunner:MaxCapacity must be positive.");
        if (options.RawExeAllowList.Any(exe => !RunnerPathForm.IsAbsolute(exe)))
            failures.Add("PhoneHomeRunner:RawExeAllowList entries must be POSIX absolute paths or drive-rooted Windows paths.");
        if (!RunnerPathForm.IsAbsolute(options.ChildGrokHome))
            failures.Add("PhoneHomeRunner:ChildGrokHome must be a POSIX absolute path or a drive-rooted Windows path.");
        if (!RunnerPathForm.IsAbsolute(options.ChildClaudeHome))
            failures.Add("PhoneHomeRunner:ChildClaudeHome must be a POSIX absolute path or a drive-rooted Windows path.");
        // CARD-0660 D-3: the persistent runner-state home, never a temporary one.
        if (!RunnerPathForm.IsAbsolute(options.ChildCodexHome)
            || RunnerPathForm.HasParentSegment(options.ChildCodexHome))
            failures.Add("PhoneHomeRunner:ChildCodexHome must be a POSIX absolute path or a drive-rooted Windows path.");
        else if (options.ChildCodexHome.TrimEnd('/') is "/tmp" || RunnerPathForm.IsFilesystemRoot(options.ChildCodexHome)
            || options.ChildCodexHome.StartsWith("/tmp/", StringComparison.Ordinal))
            failures.Add("PhoneHomeRunner:ChildCodexHome must be a persistent path, not /tmp or the filesystem root.");
        if (!Uri.TryCreate(options.CallbackOrigin, UriKind.Absolute, out var origin)
            || (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps))
            failures.Add("PhoneHomeRunner:CallbackOrigin must be an absolute http(s) URI.");
        if (string.IsNullOrWhiteSpace(options.SharedSecret))
            failures.Add("PhoneHomeRunner:SharedSecret must be set when enabled.");
        ValidateGlobal(options, failures);
        return failures;
    }

    private static void ValidateGlobal(PhoneHomeRunnerSettings options, List<string> failures)
    {
        if (options.TicketTtlSeconds <= 0)
            failures.Add("PhoneHomeRunner:TicketTtlSeconds must be positive.");
        if (options.HeartbeatSeconds <= 0)
            failures.Add("PhoneHomeRunner:HeartbeatSeconds must be positive.");
        if (options.LeaseSeconds <= 0)
            failures.Add("PhoneHomeRunner:LeaseSeconds must be positive.");
        if (options.HeartbeatDeadlineSeconds != 0)
        {
            if (options.HeartbeatDeadlineSeconds < options.HeartbeatSeconds * 2)
                failures.Add("PhoneHomeRunner:HeartbeatDeadlineSeconds must be at least twice HeartbeatSeconds.");
            if (options.HeartbeatDeadlineSeconds >= options.LeaseSeconds)
                failures.Add("PhoneHomeRunner:HeartbeatDeadlineSeconds must be strictly below LeaseSeconds.");
        }
        if (options.CatchUpRetrySeconds < 1)
            failures.Add("PhoneHomeRunner:CatchUpRetrySeconds must be at least 1.");
        if (options.OwnerCacheNegativeSeconds < 0)
            failures.Add("PhoneHomeRunner:OwnerCacheNegativeSeconds must not be negative.");
        if (options.EventConsumerConcurrency is < 1 or > 16)
            failures.Add("PhoneHomeRunner:EventConsumerConcurrency must be between 1 and 16.");
        if (options.TranscriptIncidentReplayWindowSeconds < 1)
            failures.Add("PhoneHomeRunner:TranscriptIncidentReplayWindowSeconds must be at least 1.");
        if (options.LaunchTransportRetries < 0)
            failures.Add("PhoneHomeRunner:LaunchTransportRetries must not be negative.");
        if (options.LaunchReattachWaitSeconds < 1)
            failures.Add("PhoneHomeRunner:LaunchReattachWaitSeconds must be at least 1.");
        if (!string.IsNullOrWhiteSpace(options.OperatorTokenPath) && !Path.IsPathFullyQualified(options.OperatorTokenPath))
            failures.Add("Operator:TokenPath (alias PhoneHomeRunner:OperatorTokenPath) must be an absolute path.");
        if (string.IsNullOrWhiteSpace(options.SlotReconcileCron))
            failures.Add("PhoneHomeRunner:SlotReconcileCron must be set when enabled.");
        if (string.IsNullOrWhiteSpace(options.RunnerRetireCron))
            failures.Add("PhoneHomeRunner:RunnerRetireCron must be set when enabled.");
        if (options.RetireMinDrainSeconds < 1)
            failures.Add("PhoneHomeRunner:RetireMinDrainSeconds must be positive.");
        if (options.RetireIdleSeconds < 1)
            failures.Add("PhoneHomeRunner:RetireIdleSeconds must be positive.");
        try { options.Limits.Validate("PhoneHomeRunner:Limits"); }
        catch (InvalidOperationException ex) { failures.Add(ex.Message); }
    }

    private static void ValidateMapped(PhoneHomeRunnerSettings options, List<string> failures)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pins = new HashSet<Guid>();
        foreach (var (key, entry) in options.Runners)
        {
            if (string.IsNullOrWhiteSpace(key) || entry is null)
            {
                failures.Add("PhoneHomeRunner:Runners keys must be non-empty runner ids.");
                continue;
            }

            var id = key.Trim();
            if (id.Length > 64 || id.Any(char.IsControl))
                failures.Add($"PhoneHomeRunner:Runners:{id} must be at most 64 characters and contain no controls.");
            else if (id.Equals(PhoneHomeProtocol.LocalRunnerId, StringComparison.OrdinalIgnoreCase)
                || id.Equals(RunnerPlatformWire.DesktopId, StringComparison.OrdinalIgnoreCase))
                failures.Add($"PhoneHomeRunner:Runners:{id} is reserved for the desktop.");
            if (!seen.Add(id))
                failures.Add($"PhoneHomeRunner:Runners id '{id}' is duplicated.");
            if (!entry.Enabled)
                continue;
            if (entry.StandingAgentId != Guid.Empty && !pins.Add(entry.StandingAgentId))
                failures.Add("PhoneHomeRunner:Runners standing agent ids must be unique.");
            if (entry.StandingAgentId == Guid.Empty && !entry.AllowDelegatedTasks)
                failures.Add($"PhoneHomeRunner:Runners:{id}:StandingAgentId must be set unless AllowDelegatedTasks is true.");
            if (string.IsNullOrWhiteSpace(entry.HostWorkspaceRoot))
                failures.Add($"PhoneHomeRunner:Runners:{id}:HostWorkspaceRoot must be set.");
            if (!RunnerPathForm.IsAbsolute(entry.RunnerWorkspace))
                failures.Add($"PhoneHomeRunner:Runners:{id}:RunnerWorkspace must be a POSIX absolute path or a drive-rooted Windows path.");
            if (!RunnerPathForm.IsAbsolute(entry.RunnerRepository))
                failures.Add($"PhoneHomeRunner:Runners:{id}:RunnerRepository must be a POSIX absolute path or a drive-rooted Windows path.");
            if (entry.MaxCapacity <= 0)
                failures.Add($"PhoneHomeRunner:Runners:{id}:MaxCapacity must be positive.");
            if (entry.RawExeAllowList.Any(exe => !RunnerPathForm.IsAbsolute(exe)))
                failures.Add($"PhoneHomeRunner:Runners:{id}:RawExeAllowList entries must be POSIX absolute paths or drive-rooted Windows paths.");
            if (!RunnerPathForm.IsAbsolute(entry.ChildGrokHome))
                failures.Add($"PhoneHomeRunner:Runners:{id}:ChildGrokHome must be a POSIX absolute path or a drive-rooted Windows path.");
            if (!RunnerPathForm.IsAbsolute(entry.ChildClaudeHome))
                failures.Add($"PhoneHomeRunner:Runners:{id}:ChildClaudeHome must be a POSIX absolute path or a drive-rooted Windows path.");
            if (!RunnerPathForm.IsAbsolute(entry.ChildCodexHome)
                || RunnerPathForm.HasParentSegment(entry.ChildCodexHome)
                || entry.ChildCodexHome.TrimEnd('/') is "/tmp"
                || RunnerPathForm.IsFilesystemRoot(entry.ChildCodexHome)
                || entry.ChildCodexHome.StartsWith("/tmp/", StringComparison.Ordinal))
                failures.Add($"PhoneHomeRunner:Runners:{id}:ChildCodexHome must be a persistent POSIX or drive-rooted Windows path.");
            if (!Uri.TryCreate(entry.CallbackOrigin, UriKind.Absolute, out var origin)
                || (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps))
                failures.Add($"PhoneHomeRunner:Runners:{id}:CallbackOrigin must be an absolute http(s) URI.");
            if (string.IsNullOrWhiteSpace(entry.SharedSecret))
                failures.Add($"PhoneHomeRunner:Runners:{id}:SharedSecret must be set.");
        }
    }
}

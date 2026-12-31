using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #264: the database configuration layer. It beats the sources before it, swaps its keys at once (options monitors see
/// the change), never applies a secret or a bootstrap key, and the catalog says where each value comes from, whether it is
/// live, and when a restart-only key changed since the start.
/// </summary>
[Category("Unit")]
public sealed class SettingOverridesTests
{
    [Test]
    [Arguments("GitHub:Token")]
    [Arguments("Llm:Providers:0:ApiKey")]
    [Arguments("WebPush:PrivateKey")]
    [Arguments("ConnectionStrings:DefaultConnection")]
    [Arguments("GITHUB_TOKEN")]
    [Arguments("Review:GitHubPat")]
    [Arguments("Review:App:ClientSecret")]
    [Arguments("Smtp:Password")]
    public void Secret_keys_are_never_overridden_or_shown(string key)
    {
        SettingKeys.IsSecret(key).ShouldBeTrue(key);
        SettingKeys.Refusal(key).ShouldNotBeNull().ShouldStartWith("a secret");
    }

    [Test]
    [Arguments("Review:MaxOutputTokens")]
    [Arguments("Review:TokenBudget")]
    [Arguments("Serilog:LogPath")]
    [Arguments("Review:Credentials:Profiles:0:Name")]
    [Arguments("Resilience:MaxRetryAttempts")]
    public void Ordinary_keys_can_be_overridden(string key)
    {
        SettingKeys.IsSecret(key).ShouldBeFalse(key);
        SettingKeys.Refusal(key).ShouldBeNull(key);
    }

    [Test]
    public void Bootstrap_and_malformed_keys_are_refused_and_only_audited_sections_are_live()
    {
        SettingKeys.Refusal("Postgres:DisableJit").ShouldBe("read before the database layer loads");
        SettingKeys.Refusal(SettingKeys.OverridesEnabledKey).ShouldBe("read before the database layer loads");
        foreach (var bad in new[] { "", " Review:X", "Review:", ":X", "Review::X" })
            SettingKeys.Refusal(bad).ShouldBe("not a configuration key", $"'{bad}'");
        SettingKeys.IsLive("Resilience:MaxRetryAttempts").ShouldBeTrue();
        SettingKeys.IsLive("Review:Credentials:Profiles:0:Name").ShouldBeTrue();
        SettingKeys.IsLive("ResilienceExtra:X").ShouldBeFalse("a section prefix is matched on a whole segment");
        SettingKeys.IsLive("Review:MaxOutputTokens").ShouldBeFalse();
        // Slice 4: the review policy and schedules are live, except the command worker count read once at startup.
        SettingKeys.IsLive("Review:Policy:FixVerify:Threshold").ShouldBeTrue();
        SettingKeys.IsLive("Schedules:SweepSeconds").ShouldBeTrue();
        SettingKeys.IsLive("Schedules:CommandWorkers").ShouldBeFalse();
        SettingKeys.IsLive("Review:Agents:Transport").ShouldBeTrue("C264 slice 5: the review engine's knobs");
        SettingKeys.IsLive("Review:Reviewers:MaxTurns").ShouldBeTrue();
        SettingKeys.IsLive("Review:Decisions:Chains:default:0:Provider").ShouldBeTrue();
        SettingKeys.IsLive("Review:ContextSelection:Splitters:TreeSitterEnabled").ShouldBeFalse("registers the splitter at startup");
        SettingKeys.IsLive("Review:CommandIsolation").ShouldBeTrue("the command node reads it from the options monitor");
        SettingKeys.IsLive("Review:CommandNodesEnabled").ShouldBeTrue();
        SettingKeys.IsLive("Review:CommandTimeoutSeconds").ShouldBeTrue();
    }

    /// <summary>
    /// CARD-2493: the review background services read their settings every tick, so Review:Executor, Review:Polling, Review:Triggers and
    /// Review:Trace:Otlp are live; the keys still read once (the startup lookback, the trigger rule defaults kept by the plain options
    /// cache) stay flagged for a restart, and the sibling Review:Trace viewer section is unchanged.
    /// </summary>
    [Test]
    public void C2493_the_review_background_services_are_live_and_their_startup_keys_need_a_restart()
    {
        foreach (var key in new[]
        {
            "Review:Executor:Enabled", "Review:Executor:PollSeconds", "Review:Executor:LeaseSeconds",
            "Review:Polling:Enabled", "Review:Polling:IntervalSeconds", "Review:Polling:Repos:0:Repo",
            "Review:Triggers:Kafka:Enabled", "Review:Triggers:Kafka:BootstrapServers", "Review:Triggers:Kafka:MissGraceSeconds",
            "Review:Trace:Otlp:Enabled", "Review:Trace:Otlp:PollSeconds", "Review:Trace:Otlp:MaxNodesPerPass",
        })
            SettingKeys.IsLive(key).ShouldBeTrue(key);

        SettingKeys.IsLive("Review:Trace:Otlp:StartupLookbackMinutes").ShouldBeFalse("read once, by the first scan after startup");
        SettingKeys.IsLive("Review:Triggers:Defaults:MaxRunsPerDay").ShouldBeFalse("the trigger rule defaults are served from the plain options cache");
        SettingKeys.IsLive("Review:Trace:ViewerUrl").ShouldBeFalse("the viewer section is not converted");
    }

    /// <summary>
    /// CARD-2495: the orchestration sections whose readers take <c>.Value</c> per use (or per scope, or per job run) are live:
    /// BlockedTaskParking, WorkspaceAdmission, Attention, ExpectationWatchdog, Watchdog and Landing. The keys a hosted loop or a
    /// startup job registration reads once stay flagged for a restart, and the sections whose readers copy the value at startup
    /// (StaleWorkingTranscript) or are not audited yet (Delegation, Supervision) stay restart-only.
    /// </summary>
    [Test]
    public void C2495_the_orchestration_sections_read_per_use_are_live_and_their_startup_keys_need_a_restart()
    {
        foreach (var key in new[]
        {
            "BlockedTaskParking:Enabled", "BlockedTaskParking:ReclaimExisting", "BlockedTaskParking:ReclaimIntervalSeconds",
            "BlockedTaskParking:ReclaimHeldBackoffSeconds",
            "WorkspaceAdmission:LockTimeoutMilliseconds",
            "Attention:SeatIdleWarningMinutes", "Attention:SeatIdleErrorMinutes", "Attention:BlockedSeatEscalationHours",
            "Attention:OccupancySampleRetentionDays", "Attention:InventoryTimeoutMs",
            "ExpectationWatchdog:Directives:0:Enabled", "ExpectationWatchdog:Directives:0:AgentId",
            "Watchdog:CooldownMs", "Watchdog:Rules:0:Pattern",
            "Landing:ForceVerificationBuild", "Landing:BuildSlotWaitMinutes", "Landing:RefuseKnownBrokenTarget",
            "Landing:SourceBranchDeleteDelayMinutes", "Landing:SourceBranchDeletionDryRun", "Landing:SourceBranchDeletionRunnerIds:0",
        })
            SettingKeys.IsLive(key).ShouldBeTrue(key);

        foreach (var (key, reason) in new[]
        {
            ("Attention:SeatWatchEnabled", "the occupancy loop returns at startup when it is off"),
            ("Attention:OccupancySampleIntervalSeconds", "the occupancy loop's timer is built once"),
            ("ExpectationWatchdog:Enabled", "the Hangfire job is registered at startup only while it is on"),
            ("Watchdog:Enabled", "the scan loop returns at startup when it is off"),
            ("Watchdog:ScanIntervalMs", "the scan loop's timer is built once"),
            ("Landing:DeleteSourceBranchAfterPublication", "the deletion job is registered at startup only while it is on"),
            ("Landing:SourceBranchDeletionCron", "the deletion job is registered at startup"),
            ("Landing:SourceBranchDeletionJobId", "the deletion job is registered at startup"),
            ("StaleWorkingTranscript:PollSeconds", "the recovery singleton copies its settings at construction"),
            ("Supervision:ServerOutageCatchUpMinutes", "the boot clock singleton reads it once"),
            ("WatchdogX:Enabled", "a section prefix is matched on a whole segment"),
        })
            SettingKeys.IsLive(key).ShouldBeFalse($"{key}: {reason}");
    }

    /// <summary>
    /// CARD-2495 slice 2: Delegation and Supervision are live (every scoped reader copies the value per scope; the singletons and
    /// hosted loops read it per use), and so is ExpectationWatchdog:Timing (resolved per scope). The keys a hosted loop reads once
    /// before it starts, a timer interval, a channel capacity or the boot clock stay flagged for a restart.
    /// </summary>
    [Test]
    public void C2495_delegation_supervision_and_expectation_timing_are_live_and_their_startup_keys_need_a_restart()
    {
        foreach (var key in new[]
        {
            "Delegation:MaxConcurrentTasks", "Delegation:MaxOpenTasks", "Delegation:WorkspaceSlotRoles", "Delegation:WorkspaceSlotsEnabled",
            "Delegation:ReplyInlineMaxChars", "Delegation:FinalMessageGraceSeconds", "Delegation:LandWarningSeconds",
            "Delegation:RemotePrepBackoffBaseSeconds", "Delegation:AreasFileName", "Delegation:BootModelWaitDeadlineMinutes",
            "Delegation:Pricing:CacheReadMultiplier", "Delegation:StallDetection:Enabled", "Delegation:RolePolicy:Code:Level",
            "Delegation:OrchestratorInstructions:Enabled", "Delegation:OrchestratorInstructions:SweepSeconds",
            "Supervision:HerdrFailureLimit", "Supervision:BackoffMaxSeconds", "Supervision:DeliveryVerification:MaxDeliveryAttempts",
            "Supervision:ApiErrorRecovery:Enabled", "Supervision:ApiErrorRecovery:SweepPeriodSeconds", "Supervision:CapacityRecovery:Enabled",
            "Supervision:HerdrCorroboration:MinSustainedMinutes", "Supervision:PolicyRefresh:IdleMinutes",
            "Supervision:QueuedInputWatch:StuckMinutes", "Supervision:OrchestratorInvestigation:Enabled",
            "Supervision:RcWatch:IdleQuietMinutes", "Supervision:AppHostWatchdogState:StateDocumentPath",
            "ExpectationWatchdog:Timing:QueuedMinutes",
        })
            SettingKeys.IsLive(key).ShouldBeTrue(key);

        foreach (var (key, reason) in new[]
        {
            ("Delegation:Enabled", "the dispatcher, check worker and land sweep loops return at startup while it is off"),
            ("Delegation:PollIntervalSeconds", "the dispatcher loops take their interval once"),
            ("Delegation:CheckEnabled", "the check worker returns at startup while it is off"),
            ("Delegation:CheckInterpreterEnabled", "the check worker provisions the interpreter once, at startup"),
            ("Delegation:LandSweepSeconds", "the land sweep's timer is built once"),
            ("Delegation:DiagnoseEnabled", "the diagnose worker and sweep return at startup while it is off"),
            ("Delegation:DiagnoseSweepEnabled", "the diagnose sweep returns at startup while it is off"),
            ("Delegation:DiagnoseSweepMinutes", "the diagnose sweep's timer is built once"),
            ("Delegation:OutputDistillerEnabled", "the distiller worker completes its queue at startup while it is off"),
            ("Delegation:OutputDistillerQueueCapacity", "the distiller channel is built once"),
            ("Supervision:Enabled", "the supervisor and session health loops return at startup while it is off"),
            ("Supervision:TickSeconds", "the supervisor's timer is built once"),
            ("Supervision:ServerOutageCatchUpMinutes", "the boot clock singleton reads it once"),
            ("Supervision:AppHostWatchdogState:Enabled", "the AppHost watchdog state loop returns at startup while it is off"),
            ("Supervision:AppHostWatchdogState:PollSeconds", "the AppHost watchdog state loop's timer is built once"),
            ("Supervision:RcWatch:Enabled", "the session health loop returns at startup while both watches are off, and sizes its timer from them"),
            ("Supervision:RcWatch:ProbeIntervalSeconds", "the session health loop's timer is built once"),
            ("Supervision:RcModalWatch:Enabled", "the session health loop returns at startup while both watches are off, and sizes its timer from them"),
            ("Supervision:RcModalWatch:ProbeIntervalSeconds", "the session health loop's timer is built once"),
            ("StaleWorkingTranscript:PollSeconds", "the recovery singleton copies its settings at construction"),
            ("DelegationX:Enabled", "a section prefix is matched on a whole segment"),
        })
            SettingKeys.IsLive(key).ShouldBeFalse($"{key}: {reason}");
    }

    /// <summary>
    /// CARD-2494: the file classifier is rebuilt when Review:Files changes, and the artifact stores and pruner read the Review:Artifacts
    /// size and retention limits per use. What the server composes at startup stays flagged for a restart: the store and its path or
    /// bucket, the sweeper, the pruner's switch and interval, and the agent runners' copy of ExcludePullRequestText.
    /// </summary>
    [Test]
    public void C2494_review_files_and_the_artifact_limits_are_live_and_the_artifact_storage_needs_a_restart()
    {
        foreach (var key in new[]
        {
            "Review:Files:Classes:Generated:ExtraGlobs:0", "Review:Files:Classes:Production:Globs:0", "Review:Files:Classes:Snapshot:Summarise",
            "Review:Artifacts:MaxBytes", "Review:Artifacts:RetentionDays", "Review:Artifacts:MaxTotalBytes", "Review:Artifacts:LowSpaceFreeBytes",
        })
            SettingKeys.IsLive(key).ShouldBeTrue(key);

        foreach (var key in new[]
        {
            "Review:Artifacts:Path", "Review:Artifacts:Store", "Review:Artifacts:S3:Bucket", "Review:Artifacts:S3:Prefix",
            "Review:Artifacts:SweepEnabled", "Review:Artifacts:Prune:Enabled", "Review:Artifacts:Prune:Interval",
            "Review:Artifacts:ExcludePullRequestText",
        })
            SettingKeys.IsLive(key).ShouldBeFalse(key);
    }

    [Test]
    public void The_database_layer_beats_earlier_sources_and_an_options_monitor_sees_a_change_at_once()
    {
        var (configuration, source) = Configuration(new() { ["Probe:Mode"] = "file", ["Probe:Count"] = "2" });
        var services = new ServiceCollection().AddOptions().Configure<Probe>(configuration.GetSection("Probe")).BuildServiceProvider();
        var monitor = services.GetRequiredService<IOptionsMonitor<Probe>>();
        monitor.CurrentValue.Mode.ShouldBe("file");
        var changes = 0;
        using var subscription = monitor.OnChange(_ => changes++);

        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database"), new SettingOverrideRow("GitHub:Token", "leak")]).ShouldBeTrue();

        monitor.CurrentValue.Mode.ShouldBe("database");
        monitor.CurrentValue.Count.ShouldBe(2, "keys the database does not set keep their earlier source");
        configuration["GitHub:Token"].ShouldBeNull("a secret row is never applied");
        source.Provider.Refused.ShouldHaveSingleItem().Key.ShouldBe("GitHub:Token");
        changes.ShouldBe(1);

        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database"), new SettingOverrideRow("GitHub:Token", "leak")])
            .ShouldBeFalse("the same rows change nothing and raise no reload");
        changes.ShouldBe(1);

        source.Provider.Apply([]).ShouldBeTrue();
        monitor.CurrentValue.Mode.ShouldBe("file", "a cleared override falls back to the earlier source");
    }

    [Test]
    public void C264_live_options_serve_each_override_at_once_and_keep_the_last_valid_value_when_a_reload_fails_validation()
    {
        var (configuration, source) = Configuration(new() { ["Probe:Mode"] = "file" });
        var services = new ServiceCollection().AddLogging();
        services.AddOptions<Probe>().Bind(configuration.GetSection("Probe")).Validate(p => p.Mode != "broken", "Mode cannot be broken.");
        services.AddOptions<Other>().Bind(configuration.GetSection("Probe"));
        services.AddLiveOptions<Probe>();
        using var provider = services.BuildServiceProvider();
        var live = provider.GetRequiredService<IOptions<Probe>>();
        var frozen = provider.GetRequiredService<IOptions<Other>>();
        live.Value.Mode.ShouldBe("file");
        frozen.Value.Mode.ShouldBe("file");

        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database")]).ShouldBeTrue();
        live.Value.Mode.ShouldBe("database", "IOptions<T>.Value follows the monitor");
        frozen.Value.Mode.ShouldBe("file", "a section not registered live keeps its startup value");

        // A row that never passed the API's check (written straight to the table): applied, never thrown out of the reload.
        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "broken")]).ShouldBeTrue();
        source.Provider.ListenerError.ShouldBe("Mode cannot be broken.");
        live.Value.Mode.ShouldBe("database", "a reload that fails validation keeps the last valid value");
        live.Value.Mode.ShouldBe("database");

        source.Provider.Apply([]).ShouldBeTrue();
        source.Provider.ListenerError.ShouldBeNull();
        live.Value.Mode.ShouldBe("file", "and the next valid one applies");
    }

    /// <summary>
    /// CARD-2493 Review D-2: a value that cannot bind (the settings API stores it when no other source sets the key) makes the options
    /// monitor throw rather than fail validation. Live options keep the last good value for it as well, and with no good value yet (the
    /// first read after a start) serve the type's defaults, so a per-tick read in a hosted loop never throws.
    /// </summary>
    [Test]
    public void C2493_live_options_keep_the_last_good_value_when_an_override_cannot_bind_and_start_from_defaults()
    {
        var (configuration, source) = Configuration(new() { ["Probe:Mode"] = "file" });
        var services = new ServiceCollection().AddLogging();
        services.AddOptions<Probe>().Bind(configuration.GetSection("Probe"));
        services.AddLiveOptions<Probe>();
        using var provider = services.BuildServiceProvider();
        var live = provider.GetRequiredService<IOptions<Probe>>();

        source.Provider.Apply([new SettingOverrideRow("Probe:Count", "many")]).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IOptionsMonitor<Probe>>().CurrentValue);
        var first = live.Value;
        first.Count.ShouldBe(0, "with no good value yet the type's defaults apply");
        first.Mode.ShouldBe("");

        source.Provider.Apply([new SettingOverrideRow("Probe:Count", "3")]).ShouldBeTrue();
        live.Value.Count.ShouldBe(3);
        live.Value.Mode.ShouldBe("file");

        source.Provider.Apply([new SettingOverrideRow("Probe:Count", "3x")]).ShouldBeTrue();
        live.Value.Count.ShouldBe(3, "a value that cannot bind keeps the last good value");
        live.Value.Count.ShouldBe(3);

        source.Provider.Apply([new SettingOverrideRow("Probe:Count", "4")]).ShouldBeTrue();
        live.Value.Count.ShouldBe(4, "and the next valid one applies");
    }

    [Test]
    public void A_failed_read_keeps_the_last_good_set_and_is_reported_until_the_next_good_read()
    {
        var (configuration, source) = Configuration(new() { ["Probe:Mode"] = "file" });
        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database")]);

        source.Provider.Fail(new TimeoutException("database down"));

        configuration["Probe:Mode"].ShouldBe("database");
        source.Provider.LastError.ShouldBe("TimeoutException: database down");
        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database")]);
        source.Provider.LastError.ShouldBeNull();
    }

    [Test]
    public void The_catalog_names_each_source_hides_secrets_and_marks_a_changed_restart_only_key_pending()
    {
        var (configuration, source) = Configuration(new()
        {
            ["Probe:Mode"] = "file",
            ["Resilience:MaxRetryAttempts"] = "6",
            ["GitHub:Token"] = "configured",
        });
        var catalog = new SettingsCatalog(configuration, source);
        var now = new DateTime(2026, 12, 14, 16, 0, 0, DateTimeKind.Utc);
        source.Provider.Apply([new SettingOverrideRow("Probe:Mode", "database"), new SettingOverrideRow("Resilience:MaxRetryAttempts", "3")]);
        SettingOverride[] rows =
        [
            new() { Key = "Probe:Mode", Value = "database", Revision = 2, UpdatedBy = "lee", UpdatedAt = now, Reason = "trial" },
            new() { Key = "Resilience:MaxRetryAttempts", Value = "3", Revision = 1, UpdatedBy = "lee", UpdatedAt = now },
        ];

        var view = catalog.Read(rows);

        view.OverridesEnabled.ShouldBeFalse("this source was built switched off");
        var mode = view.Entries.Single(e => e.Key == "Probe:Mode");
        (mode.Value, mode.RunningValue, mode.Source, mode.Live, mode.PendingRestart).ShouldBe(("database", "file", "database", false, true));
        mode.Override.ShouldBe(new SettingOverrideInfo("database", 2, "lee", now, "trial"));
        var retries = view.Entries.Single(e => e.Key == "Resilience:MaxRetryAttempts");
        (retries.Value, retries.Source, retries.Live, retries.PendingRestart).ShouldBe(("3", "database", true, false));
        var token = view.Entries.Single(e => e.Key == "GitHub:Token");
        (token.Value, token.RunningValue, token.Secret, token.Source).ShouldBe(((string?)null, (string?)null, true, "memory"));
    }

    [Test]
    public void An_override_must_keep_the_key_spelling_and_the_kind_of_its_current_value()
    {
        var (configuration, source) = Configuration(new()
        {
            ["Probe:Enabled"] = "true",
            ["Probe:Count"] = "2",
            ["Probe:Ratio"] = "0.5",
            ["Probe:Wait"] = "00:05:00",
            ["Probe:Nested:Leaf"] = "x",
        });
        var catalog = new SettingsCatalog(configuration, source);

        catalog.Check("Probe:Enabled", "false").ShouldBeNull();
        catalog.Check("Probe:Enabled", "maybe").ShouldBe("Probe:Enabled is a flag (now true); use true or false.");
        catalog.Check("probe:enabled", "false").ShouldBe("Configuration spells this key Probe:Enabled; use that spelling.");
        catalog.Check("Probe:Count", "3").ShouldBeNull();
        catalog.Check("Probe:Count", "three").ShouldBe("Probe:Count is a whole number (now 2).");
        catalog.Check("Probe:Ratio", "0.75").ShouldBeNull();
        catalog.Check("Probe:Ratio", "most").ShouldBe("Probe:Ratio is a number (now 0.5).");
        catalog.Check("Probe:Wait", "00:01:00").ShouldBeNull();
        catalog.Check("Probe:Wait", "soon").ShouldBe("Probe:Wait is a time span (now 00:05:00), such as 00:05:00.");
        catalog.Check("Probe:Nested", "x").ShouldBe("Probe:Nested is a section, not a key; override one of its keys.");
        catalog.Check("Probe:New", "anything").ShouldBeNull("a key no source sets yet takes any value");
        catalog.Check("GitHub:Token", "x").ShouldBe("GitHub:Token cannot be overridden: it is a secret: secrets are never stored in the database.");
        catalog.Check("Probe:Mode", new string('x', 4001)).ShouldBe("An override value is at most 4000 characters.");
    }

    /// <summary>
    /// Slice 2: a write is checked with the candidate in place for the checking flow only. Its options factory sees the candidate (also
    /// through section binding); the monitor and any other async flow keep the rows in force; failures the candidate adds are reported,
    /// a failure already there is not.
    /// </summary>
    [Test]
    public async Task A_candidate_is_validated_through_the_settings_own_options_and_no_other_reader_sees_it()
    {
        var (configuration, source) = Configuration(new() { ["Probe:Mode"] = "file", ["Probe:Count"] = "2", ["Other:Mode"] = "bad" });
        var collection = new ServiceCollection();
        collection.AddOptions<Probe>().Bind(configuration.GetSection("Probe")).Validate(p => p.Count < 10, "Count must stay under 10.");
        collection.AddOptions<Other>().Bind(configuration.GetSection("Other")).Validate(o => o.Mode != "bad", "Other mode is bad.");
        var services = collection.BuildServiceProvider();
        var monitor = services.GetRequiredService<IOptionsMonitor<Probe>>();
        monitor.CurrentValue.Count.ShouldBe(2);
        var validation = new SettingsValidation(services, source, () => SettingsValidation.ValidatedTypes(collection),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SettingsValidation>.Instance);
        validation.OptionTypes.ShouldBe([typeof(Probe), typeof(Other)], ignoreOrder: true);

        validation.Problems("Probe:Count", "12").ShouldBe(["Probe: Count must stay under 10."], "Other was failing already: not this write's problem");
        validation.Problems("Probe:Count", "5").ShouldBeEmpty();
        validation.Problems("Probe:Extra", "1").ShouldBeEmpty("a key no option reads changes nothing");

        using (source.Provider.Trial("Probe:Count", "12"))
        {
            configuration["Probe:Count"].ShouldBe("12");
            configuration.GetSection("Probe").GetChildren().Select(c => c.Key).ShouldBe(["Count", "Mode"]);
            (await Task.Run(() => configuration["Probe:Count"])).ShouldBe("12", "the flow that set the trial carries it into its own tasks");
            monitor.CurrentValue.Count.ShouldBe(2, "the monitor raised no reload and kept its value");
        }

        configuration["Probe:Count"].ShouldBe("2");
        source.Provider.Apply([new SettingOverrideRow("Probe:Count", "4")]);
        using (source.Provider.Trial("Probe:Count", null))
            configuration["Probe:Count"].ShouldBe("2", "a cleared candidate shows the earlier source's value");
        configuration["Probe:Count"].ShouldBe("4");

        // Another request: a thread already running (Thread.Start carries the starter's async-locals, so it starts before the trial).
        using var go = new ManualResetEventSlim();
        var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = new Thread(() =>
        {
            go.Wait();
            seen.SetResult(configuration["Probe:Count"]);
        });
        other.Start();
        using (source.Provider.Trial("Probe:Count", "12"))
        {
            go.Set();
            (await seen.Task).ShouldBe("4", "another flow never sees the candidate");
        }
    }

    public enum ProbeLevel
    {
        Low,
        High,
    }

    /// <summary>
    /// CARD-2896 S2 review: a value the binder cannot read, or an enum number that names no member, is refused like any failure
    /// the candidate adds (it used to be stored, ignored by the live options and refused at the next start).
    /// </summary>
    [Test]
    public void A_value_the_settings_cannot_read_is_refused()
    {
        var (configuration, source) = Configuration(new() { ["Probe:Level"] = "Low" });
        var collection = new ServiceCollection();
        collection.AddOptions<Probe>().Bind(configuration.GetSection("Probe")).Validate(_ => true);
        var services = collection.BuildServiceProvider();
        var validation = new SettingsValidation(services, source, () => SettingsValidation.ValidatedTypes(collection),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SettingsValidation>.Instance);

        validation.Problems("Probe:Level", "high").ShouldBeEmpty("names bind without regard to case");
        validation.Problems("Probe:Level", "dry-run").ShouldHaveSingleItem().ShouldStartWith("Probe: cannot be read:");
        validation.Problems("Probe:Level", "7").ShouldBe(["Probe: Level = 7 is not one of Low, High."]);
        validation.Problems("Probe:Level", "1").ShouldBeEmpty("a number that names a member is accepted");
    }

    public sealed class Other
    {
        public string Mode { get; set; } = "";
    }

    private static (IConfigurationRoot Configuration, DatabaseSettingsSource Source) Configuration(Dictionary<string, string?> values)
    {
        var source = new DatabaseSettingsSource(enabled: false);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Add(source).Build();
        return (configuration, source);
    }

    public sealed class Probe
    {
        public string Mode { get; set; } = "";

        public ProbeLevel Level { get; set; }

        public int Count { get; set; }
    }
}

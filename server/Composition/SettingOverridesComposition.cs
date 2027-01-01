using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Configuration;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Composition;

internal static class SettingOverridesComposition
{
    /// <summary>
    /// GitHub #264: adds the database override layer as the last configuration source, before any section is bound, and
    /// registers its reload service, the settings catalog and the override store.
    /// </summary>
    public static void AddAntiphonSettingOverrides(this WebApplicationBuilder builder)
    {
        var source = DatabaseSettingsSource.AddTo(builder.Configuration);
        builder.Services.AddSingleton(source);
        var collection = builder.Services;
        // CARD-2497: the catalog lists each bound section's code defaults, read from the collection when it is built (at startup, after
        // every registration). CARD-2499: with the sections' PostConfigure actions, and a missed reflection or failed read is logged.
        builder.Services.AddSingleton(sp => new SettingsCatalog(sp.GetRequiredService<IConfiguration>(), source, collection,
            sp.GetRequiredService<ILogger<SettingsCatalog>>()));
        // Slice 2: the validated options types are read from the collection when first asked, after every registration.
        builder.Services.AddSingleton(sp => new SettingsValidation(sp, source, () => SettingsValidation.ValidatedTypes(collection),
            sp.GetRequiredService<ILogger<SettingsValidation>>()));
        builder.Services.AddSingleton<DatabaseSettingsReloadService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<DatabaseSettingsReloadService>());
        // Slice 3: runner-scope overrides pushed to connected phone-home runners (not started on a review-only host: no runners).
        builder.Services.AddSingleton<RunnerSettingsPushService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RunnerSettingsPushService>());
        // Slice 4: sections whose every reader takes IOptions<T>.Value per use apply an override at once (SettingKeys.LiveSections).
        builder.Services.AddLiveOptions<ReviewPolicySettings>();
        builder.Services.AddLiveOptions<ScheduleSettings>();
        // GitHub #264 slice 5: the review engine's knobs. Every reader takes .Value per call (scoped runners, per-call locals in the
        // singletons); the agent transport is picked per run by the scoped SelectedReviewAgentRunner.
        builder.Services.AddLiveOptions<ReviewAgentSettings>();
        builder.Services.AddLiveOptions<ReviewReviewerSettings>();
        builder.Services.AddLiveOptions<ReviewContextSelectionSettings>();
        builder.Services.AddLiveOptions<ReviewContextPlanSettings>();
        builder.Services.AddLiveOptions<ReviewDecisionSettings>();
        builder.Services.AddLiveOptions<ReviewCompletionSettings>();
        builder.Services.AddLiveOptions<ReviewModelCacheSettings>();
        builder.Services.AddLiveOptions<ReviewIntakeSettings>();
        // The board summary's terminal-column cap and the card list bounds: BoardService and CardService are scoped and copy .Value per scope.
        builder.Services.AddLiveOptions<CardsSettings>();
        // GitHub #274: the context-miss map; ReviewContextMapQuery (scoped) and the context plan step read .Value per request and per walk.
        builder.Services.AddLiveOptions<ReviewContextMapSettings>();
        // GitHub #344: the review lists read Review:Queue:IgnoreUntil per request.
        builder.Services.AddLiveOptions<ReviewQueueSettings>();
        builder.Services.AddLiveOptions<ReviewStatsCheckSettings>();
        // GitHub #346: author resolution reads Review:Authors on each resolution.
        builder.Services.AddLiveOptions<ReviewAuthorSettings>();
        // GitHub #324: the code host and the poller read Review:CodeHostCalls per call and per pass.
        builder.Services.AddLiveOptions<ReviewCodeHostCallSettings>();
        // CARD-2493: the review background services (executor, polling, Kafka triggers, OTLP trace export) read these every tick; the
        // Kafka consumer reconnects when its connection settings change.
        builder.Services.AddLiveOptions<ReviewExecutorSettings>();
        builder.Services.AddLiveOptions<ReviewPollingSettings>();
        builder.Services.AddLiveOptions<ReviewTriggerSettings>();
        builder.Services.AddLiveOptions<ReviewMentionReplySettings>();
        builder.Services.AddLiveOptions<ReviewTraceOtlpSettings>();
        // CARD-2495: the orchestration sections whose every reader takes .Value per call, per scope or per job run. The keys a hosted
        // loop or a startup job registration reads once are SettingKeys.RestartKeys; StaleWorkingTranscript (its recovery singleton
        // copies the value at construction) stays restart-only.
        builder.Services.AddLiveOptions<BlockedTaskParkingOptions>();
        builder.Services.AddLiveOptions<WorkspaceAdmissionSettings>();
        builder.Services.AddLiveOptions<AttentionSettings>();
        builder.Services.AddLiveOptions<ExpectationWatchdogSettings>();
        builder.Services.AddLiveOptions<WatchdogSettings>();
        builder.Services.AddLiveOptions<LandingSettings>();
        // CARD-2896 S2: the retention service copies .Value per sweep scope and reads the task mode again between its mark writes.
        builder.Services.AddLiveOptions<RetentionSettings>();
        // CARD-2495 slice 2: every scoped reader copies .Value per scope, and the singletons, hosted loops and session adapters keep the
        // IOptions and read it per use. What a hosted loop reads once before it starts (its switch or interval), the distiller channel's
        // capacity and the boot clock's catch-up window are SettingKeys.RestartKeys.
        builder.Services.AddLiveOptions<DelegationSettings>();
        builder.Services.AddLiveOptions<SupervisionSettings>();
        // CARD-2494: the file classifier is rebuilt when Review:Files changes (ReviewFileClassifierSource); the artifact stores and the
        // pruner read the Review:Artifacts size and retention limits per use. The storage itself is composed once (SettingKeys.RestartKeys).
        // GitHub #290: the avatar settings are read per request (profile, upload and config endpoints, the first-sight assignment).
        builder.Services.AddLiveOptions<PeopleAvatarSettings>();
        builder.Services.AddLiveOptions<ReviewFileSettings>();
        builder.Services.AddLiveOptions<ReviewArtifactSettings>();
        builder.Services.AddScoped<ISettingOverrideStore>(sp =>
            sp.GetService<AppDbContext>() is { } db ? new SettingOverrideStore(db) : null!);
    }
}

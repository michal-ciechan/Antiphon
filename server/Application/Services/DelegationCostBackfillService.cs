using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Re-prices settled tasks below pricing version 2, the original CARD-0023 cutoff.
///
/// Leaving them alone was the cheaper option, but <c>AgentTaskDispatcher.RootIsOverBudgetAsync</c>
/// keeps summing <c>CostUsd</c> across a run — a stale row inflated ~10x goes on throttling its
/// root on spend that never happened. The stored transcripts are still there, so the honest figure
/// is recoverable: this recomputes it through the SAME code path a settle uses, so there is exactly
/// one pricing implementation to maintain.
///
/// A task priced at the rates in force when it RAN (its CompletedAt), not today's — history is not
/// repriced by a later table edit. Rows whose session or transcript is gone cannot be recomputed;
/// they keep their old figure and their version 0, which is what the UI labels.
///
/// New pricing versions leave this sweep's cutoff at 2. Stored v2 estimates are preserved.
/// </summary>
public sealed class DelegationCostBackfillService : BackgroundService
{
    private const int LegacyPricingVersionCeiling = 2;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<DelegationSettings> _settingsOptions;
    private DelegationSettings _settings => _settingsOptions.Value;
    private readonly ILogger<DelegationCostBackfillService> _logger;

    public DelegationCostBackfillService(
        IServiceScopeFactory scopeFactory,
        IOptions<DelegationSettings> settings,
        ILogger<DelegationCostBackfillService> logger)
    {
        _scopeFactory = scopeFactory;
        _settingsOptions = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Off the startup path — a DB scan must never delay the server coming up.
        await Task.Yield();

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var tasks = scope.ServiceProvider.GetRequiredService<IDelegationCostBackfillStore>();
            var transcripts = scope.ServiceProvider.GetRequiredService<ITranscriptUsageReader>();

            var stale = await tasks.ListStaleAsync(LegacyPricingVersionCeiling, ct);
            if (stale.Count == 0)
                return;

            var repriced = 0;
            var unrecoverable = 0;
            decimal before = 0, after = 0;

            foreach (var task in stale)
            {
                ct.ThrowIfCancellationRequested();

                if (task.CompletedAt is not DateTime at)
                {
                    // Still in flight — nothing is costed until it settles, and the settle path
                    // will stamp it. Leaving it alone also keeps this run idempotent.
                    continue;
                }

                var spend = await DelegationUsageRollup.ForSessionAsync(
                    transcripts, task.AgentSessionId!.Value, task.AgentKind, task.DispatchedAt, at, ct);
                var pricingVersion = DelegationCost.PricingVersionFor(task.AgentKind);
                if (spend == TokenSpend.Zero && task.TokensIn == 0 && task.TokensOut == 0)
                {
                    // Nothing was ever recorded (never dispatched, or transcript purged). A zero
                    // row is not a wrong row — stamp it so it stops being rescanned.
                    task.CostPricingVersion = pricingVersion;
                    continue;
                }
                if (spend == TokenSpend.Zero)
                {
                    // It HAD spend once but the transcript is gone: the old figure is all we have.
                    // Leave version 0 so the UI keeps calling it a legacy estimate.
                    unrecoverable++;
                    continue;
                }

                before += task.CostUsd;
                task.TokensIn = spend.InputTokens;
                task.CacheReadTokens = spend.CacheReadTokens;
                task.CacheCreationTokens = spend.CacheCreationTokens;
                task.TokensOut = spend.OutputTokens;
                task.CostUsd = DelegationCost.Estimate(
                    _settings.Pricing, task.ModelLevel, spend, at, task.AgentKind);
                task.CostPricingVersion = pricingVersion;
                after += task.CostUsd;
                repriced++;
            }

            await tasks.SaveAsync(stale, ct);
            _logger.LogInformation(
                "Re-priced {Repriced} delegated task(s) below pricing v{Version}: ${Before:0.00} -> ${After:0.00}"
                    + " ({Unrecoverable} left as legacy estimates — transcript gone)",
                repriced, LegacyPricingVersionCeiling, before, after, unrecoverable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed backfill must not take the server down — the old figures stay, labelled.
            _logger.LogWarning(ex, "Delegation cost backfill failed; existing figures left untouched");
        }
    }
}

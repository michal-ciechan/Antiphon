using Antiphon.Server.Application.Interfaces;
using Hangfire;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

/// <summary>
/// CARD-0653 Hangfire entry point for pending slot-release intents. Triggered
/// once at startup and then on <c>PhoneHomeRunner:SlotReconcileCron</c>, so an intent whose
/// in-request reconcile also failed is not left pending until the next failed release. CARD-1729 Phase 9: Hangfire
/// activates the job in a scope, and its <see cref="IRunnerSlotStore"/> and <see cref="IUnitOfWork"/> come from that
/// scope, as the context did.
/// </summary>
public sealed class RunnerSlotReconcileJob
{
    public const string RecurringJobId = "antiphon:runner-slot-reconcile";
    public const string LocalCustodyJobId = "antiphon:local-custody-release-reconcile";

    private readonly ISessionRunnerDirectory _directory;
    private readonly IRunnerSlotStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<RunnerSlotReconcileJob> _logger;
    private readonly TerminalRunnerSeatReleaseService? _terminalSeats;
    private readonly TimeProvider _clock;

    public RunnerSlotReconcileJob(
        ISessionRunnerDirectory directory, IRunnerSlotStore store, IUnitOfWork unitOfWork, ILogger<RunnerSlotReconcileJob> logger,
        TerminalRunnerSeatReleaseService? terminalSeats = null, TimeProvider? clock = null)
    {
        _directory = directory;
        _store = store;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _terminalSeats = terminalSeats;
        _clock = clock ?? TimeProvider.System;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task<int> ExecuteAsync(CancellationToken cancellationToken)
    {
        var finished = await RunnerSlotService.ReconcilePendingReleasesAsync(_directory, _store, _unitOfWork, cancellationToken, _clock);
        if (finished.Count > 0)
            _logger.LogInformation(
                "Runner slot reconcile audited {Count} pending release(s): {SessionIds}",
                finished.Count,
                string.Join(",", finished));
        var released = 0;
        if (_terminalSeats is not null)
        {
            // Recovery remains active when discovery is disabled. Neither legacy intents nor
            // attention recovery gain authority to force a conditional release.
            await _terminalSeats.ReconcileAttentionAsync(cancellationToken);
            released = await _terminalSeats.DiscoverScheduledAsync(cancellationToken);
            released += (await _terminalSeats.ReclaimScheduledAsync(cancellationToken)).Released;
        }
        return finished.Count + released;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task<int> ExecuteLocalCustodyAsync(CancellationToken cancellationToken) =>
        (await RunnerSlotService.ReconcilePendingReleasesAsync(_directory, _store, _unitOfWork, cancellationToken,
            localCustodyOnly: true)).Count;
}

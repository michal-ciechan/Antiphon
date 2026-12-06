using Antiphon.Server.Application.Interfaces;
using Hangfire;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

/// <summary>
/// CARD-0653 Hangfire entry point for pending slot-release intents. Triggered
/// once at startup and then on <c>PhoneHomeRunner:SlotReconcileCron</c>, so an intent whose
/// in-request reconcile also failed is not left pending until the next failed release.
/// </summary>
public sealed class RunnerSlotReconcileJob
{
    public const string RecurringJobId = "antiphon:runner-slot-reconcile";
    public const string LocalCustodyJobId = "antiphon:local-custody-release-reconcile";

    private readonly ISessionRunnerDirectory _directory;
    private readonly AppDbContext _db;
    private readonly ILogger<RunnerSlotReconcileJob> _logger;
    private readonly TerminalRunnerSeatReleaseService? _terminalSeats;

    public RunnerSlotReconcileJob(
        ISessionRunnerDirectory directory, AppDbContext db, ILogger<RunnerSlotReconcileJob> logger,
        TerminalRunnerSeatReleaseService? terminalSeats = null)
    {
        _directory = directory;
        _db = db;
        _logger = logger;
        _terminalSeats = terminalSeats;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task<int> ExecuteAsync(CancellationToken cancellationToken)
    {
        var finished = await RunnerSlotService.ReconcilePendingReleasesAsync(_directory, new RunnerSlotStore(_db), new EfUnitOfWork(_db), cancellationToken);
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
        (await RunnerSlotService.ReconcilePendingReleasesAsync(_directory, new RunnerSlotStore(_db), new EfUnitOfWork(_db), cancellationToken,
            localCustodyOnly: true)).Count;
}

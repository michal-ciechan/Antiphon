using Antiphon.Server.Application.Core;
using System.Diagnostics.Metrics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #134: one run the prune deleted or would delete. <see cref="Reason"/> is <c>retention</c> (finished before the
/// retention cutoff) or <c>cap</c> (oldest finished run while the store is over <c>Review:Artifacts:MaxTotalBytes</c>).
/// <see cref="Basis"/> is <c>run-finished</c> (the run's last update, from the database) or <c>dated-path</c> (no run row:
/// the newest dated folder or write the store holds for it). <see cref="Error"/> is set when its deletion failed.
/// </summary>
public sealed record ReviewArtifactPruneRunDto(
    Guid RunId, string Reason, string Basis, DateTime FinishedAt, DateOnly OldestDate, long Bytes, int Files,
    int FilesDeleted = 0, long BytesFreed = 0, int Kept = 0, string? Error = null);

/// <summary>
/// GitHub #134: one prune pass, a dry run (<see cref="DryRun"/>: nothing deleted, <see cref="Runs"/> is the preview) or a
/// deletion. <see cref="Supported"/> is false when the store cannot prune (or capture is off), with <see cref="Detail"/>.
/// For a dry run <see cref="TotalBytesAfter"/> is the projected size once the listed runs are gone.
/// </summary>
public sealed record ReviewArtifactPruneResultDto(
    bool DryRun,
    bool Supported,
    string Store,
    DateTime StartedAt,
    DateTime CompletedAt,
    int RetentionDays,
    long MaxTotalBytes,
    int RunsScanned,
    int OpenRunsKept,
    long TotalBytesBefore,
    long TotalBytesAfter,
    int RunsDeleted,
    int FilesDeleted,
    long BytesFreed,
    int Failures,
    IReadOnlyList<ReviewArtifactPruneRunDto> Runs,
    string? Detail = null);

/// <summary>
/// GitHub #134: <c>GET /api/review-artifacts/status</c>. Sizes are as stored (compressed). <see cref="FreeBytes"/> and
/// <see cref="VolumeBytes"/> are the file store's volume (null for a database or bucket store); <see cref="LowSpace"/> is
/// true when free space is under <see cref="LowSpaceFreeBytes"/>. <see cref="LastPrune"/> is the last prune since startup.
/// </summary>
public sealed record ReviewArtifactStatusDto(
    string Store,
    bool Enabled,
    bool PruneSupported,
    bool PruneEnabled,
    string PruneInterval,
    int RetentionDays,
    long MaxTotalBytes,
    int RunCount,
    long TotalBytes,
    int FileCount,
    DateOnly? OldestDate,
    long? FreeBytes,
    long? VolumeBytes,
    long LowSpaceFreeBytes,
    bool LowSpace,
    ReviewArtifactPruneResultDto? LastPrune,
    string? Detail = null);

/// <summary>
/// GitHub #134: deletes the stored artifacts of FINISHED review runs, run by run, through the store's own
/// <see cref="IReviewArtifactStore.DeleteRunsAsync"/>. A run counts as finished by <see cref="ReviewRunActivityRule"/>
/// (Merged, Closed, spend-skipped, or Failed for longer than <c>Review:RunsList:FailedActiveDays</c>); its finish time is its last
/// update. A run with no row in the database is judged by the newest dated folder or write the store holds for it.
/// An open run is never deleted, whatever its age. Two rules pick runs:
/// <list type="bullet">
/// <item>retention: finished before now minus <c>Review:Artifacts:RetentionDays</c>;</item>
/// <item>cap: while the store is over <c>Review:Artifacts:MaxTotalBytes</c> (when set), the oldest finished runs first,
/// leaving runs that finished within the last <see cref="CapGrace"/>.</item>
/// </list>
/// Runs hourly (<c>Review:Artifacts:Prune:Interval</c>) when <see cref="ReviewArtifactSettings.PruneEnabled"/>, and on
/// request through <c>POST /api/review-artifacts/prune</c>. Prunes never overlap.
/// </summary>
public sealed class ReviewArtifactPruner(
    IReviewArtifactStore store,
    IServiceScopeFactory scopes,
    IOptions<ReviewArtifactSettings> settings,
    IOptions<ReviewSettings> reviewSettings,
    TimeProvider time,
    ILogger<ReviewArtifactPruner> logger, BackgroundCosts? costs = null) : BackgroundService
{
    public const string MeterName = "Antiphon.Review.Artifacts";
    public const string Retention = "retention";
    public const string Cap = "cap";
    public const string RunFinished = "run-finished";
    public const string DatedPath = "dated-path";

    /// <summary>A run that finished this recently is left by the size cap, so a late write never races its deletion.</summary>
    public static readonly TimeSpan CapGrace = TimeSpan.FromHours(1);

    private const int RunLookupChunk = 500;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Meter _meter = new(MeterName);
    private Counter<long>? _prunedRuns;
    private Counter<long>? _prunedBytes;
    private Counter<long>? _failures;
    private ReviewArtifactPruneResultDto? _last;
    private ReviewArtifactInventory? _lastInventory;

    public ReviewArtifactPruneResultDto? LastResult => Volatile.Read(ref _last);

    private string StoreName => string.IsNullOrWhiteSpace(settings.Value.Store) ? "File" : settings.Value.Store.Trim();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _prunedRuns = _meter.CreateCounter<long>("review.artifacts.pruned.runs", description: "Review runs whose artifacts were pruned.");
        _prunedBytes = _meter.CreateCounter<long>("review.artifacts.pruned.bytes", unit: "By", description: "Bytes freed by artifact pruning.");
        _failures = _meter.CreateCounter<long>("review.artifacts.prune.failures", description: "Runs or passes the pruner could not delete.");
        _meter.CreateObservableGauge("review.artifacts.bytes", () => Volatile.Read(ref _lastInventory)?.TotalBytes ?? 0, unit: "By",
            description: "Stored review artifact bytes at the last prune or status read.");
        _meter.CreateObservableGauge("review.artifacts.files", () => (long)(Volatile.Read(ref _lastInventory)?.FileCount ?? 0),
            description: "Stored review artifact files at the last prune or status read.");
        _meter.CreateObservableGauge("review.artifacts.free_bytes", () => Volatile.Read(ref _lastInventory)?.FreeBytes ?? -1, unit: "By",
            description: "Free bytes on the file store's volume (-1: not a file store).");
        return base.StartAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _meter.Dispose();
        _gate.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave startup before the first (possibly long) store scan.
        await Task.Yield();
        var options = settings.Value;
        if (!options.PruneEnabled || !store.Enabled || !store.CanPrune)
        {
            logger.LogInformation("Review artifact pruning is off (enabled {Enabled}, store {Store} capture {Capture}, prunable {Prunable}).",
                options.PruneEnabled, StoreName, store.Enabled, store.CanPrune);
            return;
        }
        using var timer = new PeriodicTimer(options.Prune.Interval, time);
        do
        {
            try
            {
                using var passCost = costs?.Start(nameof(ReviewArtifactPruner));
                await PruneAsync(dryRun: false, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _failures?.Add(1);
                logger.LogWarning("Review artifact prune failed: {ErrorType}", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One prune pass: <paramref name="dryRun"/> lists what would go and deletes nothing.</summary>
    public async Task<ReviewArtifactPruneResultDto> PruneAsync(bool dryRun, CancellationToken ct)
    {
        var options = settings.Value;
        var started = time.GetUtcNow().UtcDateTime;
        if (Unsupported() is { } why)
            return new(dryRun, false, StoreName, started, started, options.EffectiveRetentionDays, options.MaxTotalBytes,
                0, 0, 0, 0, 0, 0, 0, 0, [], why);

        await _gate.WaitAsync(ct);
        try
        {
            var inventory = await store.InventoryAsync(ct);
            Volatile.Write(ref _lastInventory, inventory);
            var plan = await PlanAsync(inventory, started, ct);
            if (dryRun)
                return Result(dryRun, started, inventory, plan.OpenKept, plan.Candidates,
                    inventory.TotalBytes - plan.Candidates.Sum(run => run.Bytes));

            // A run may have reopened (a failed run retried) since the plan was made: look again just before deleting.
            var stillFinished = await FinishedNowAsync(plan.Candidates, time.GetUtcNow().UtcDateTime, ct);
            var targets = plan.Candidates.Where(run => stillFinished.Contains(run.RunId)).ToList();
            var reopened = plan.Candidates.Count - targets.Count;
            var deletions = new Dictionary<Guid, ReviewArtifactRunDeletion>();
            if (targets.Count > 0)
                foreach (var deleted in await store.DeleteRunsAsync(targets.Select(run => run.RunId).ToArray(), ct))
                    deletions[deleted.RunId] = deleted;
            var done = targets.Select(run => deletions.TryGetValue(run.RunId, out var deleted)
                ? run with { FilesDeleted = deleted.Files, BytesFreed = deleted.Bytes, Kept = deleted.Kept, Error = deleted.Error }
                : run with { Error = "The store reported nothing for this run." }).ToList();
            var freed = done.Sum(run => run.BytesFreed);
            var result = Result(dryRun, started, inventory, plan.OpenKept + reopened, done, inventory.TotalBytes - freed);
            Volatile.Write(ref _last, result);
            _prunedRuns?.Add(result.RunsDeleted);
            _prunedBytes?.Add(result.BytesFreed);
            if (result.Failures > 0)
                _failures?.Add(result.Failures);
            logger.LogInformation(
                "Review artifact prune ({Store}): deleted {Runs} runs, {Files} files, {Bytes} bytes freed; {Failures} failed; "
                + "{OpenKept} open runs kept; {Remaining} bytes remain.",
                StoreName, result.RunsDeleted, result.FilesDeleted, result.BytesFreed, result.Failures, result.OpenRunsKept,
                result.TotalBytesAfter);
            if (IsLowSpace(inventory.FreeBytes, options))
                logger.LogWarning("Review artifact volume is low on space: {FreeBytes} bytes free (threshold {Threshold}).",
                    inventory.FreeBytes, options.LowSpaceFreeBytes);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The store's size, free space and the last prune.</summary>
    public async Task<ReviewArtifactStatusDto> StatusAsync(CancellationToken ct)
    {
        var options = settings.Value;
        var interval = options.Prune.Interval.ToString("c");
        if (Unsupported() is { } why)
            return new(StoreName, store.Enabled, false, false, interval, options.EffectiveRetentionDays, options.MaxTotalBytes,
                0, 0, 0, null, null, null, options.LowSpaceFreeBytes, false, LastResult, why);
        var inventory = await store.InventoryAsync(ct);
        Volatile.Write(ref _lastInventory, inventory);
        return new(StoreName, true, true, options.PruneEnabled, interval, options.EffectiveRetentionDays, options.MaxTotalBytes,
            inventory.Runs.Count, inventory.TotalBytes, inventory.FileCount, inventory.OldestDate, inventory.FreeBytes,
            inventory.VolumeBytes, options.LowSpaceFreeBytes, IsLowSpace(inventory.FreeBytes, options), LastResult);
    }

    private string? Unsupported() =>
        !store.Enabled ? "Review artifact capture is off (set Review:Artifacts:Path for the file store)."
        : !store.CanPrune ? $"The {StoreName} review artifact store does not support pruning."
        : null;

    private static bool IsLowSpace(long? free, ReviewArtifactSettings options) => free is { } bytes && bytes < options.LowSpaceFreeBytes;

    private sealed record Plan(int OpenKept, IReadOnlyList<ReviewArtifactPruneRunDto> Candidates);

    /// <summary>The runs to delete, by retention and then by the size cap; open runs are never candidates.</summary>
    private async Task<Plan> PlanAsync(ReviewArtifactInventory inventory, DateTime now, CancellationToken ct)
    {
        var options = settings.Value;
        // A failed lookup throws: an unreachable database never turns every run into a run with no row.
        var runs = await LoadRunsAsync(inventory.Runs.Select(run => run.RunId).ToList(), ct);
        var finished = FinishedRule(now);
        var openKept = 0;
        var eligible = new List<ReviewArtifactPruneRunDto>();
        foreach (var usage in inventory.Runs)
        {
            if (runs.TryGetValue(usage.RunId, out var run))
            {
                if (!finished(run))
                {
                    openKept++;
                    continue;
                }
                eligible.Add(new(usage.RunId, "", RunFinished, DateTime.SpecifyKind(run.UpdatedAt, DateTimeKind.Utc), usage.OldestDate,
                    usage.Bytes, usage.Files));
            }
            else
                eligible.Add(new(usage.RunId, "", DatedPath, usage.LastWrittenAt, usage.OldestDate, usage.Bytes, usage.Files));
        }

        var cutoff = now.AddDays(-options.EffectiveRetentionDays);
        var ordered = eligible.OrderBy(run => run.FinishedAt).ThenBy(run => run.OldestDate).ToList();
        var candidates = ordered.Where(run => run.FinishedAt < cutoff).Select(run => run with { Reason = Retention }).ToList();
        if (options.MaxTotalBytes > 0)
        {
            var remaining = inventory.TotalBytes - candidates.Sum(run => run.Bytes);
            var graceCutoff = now - CapGrace;
            foreach (var run in ordered.Where(run => run.FinishedAt >= cutoff && run.FinishedAt < graceCutoff))
            {
                if (remaining <= options.MaxTotalBytes)
                    break;
                candidates.Add(run with { Reason = Cap });
                remaining -= run.Bytes;
            }
        }
        return new(openKept, candidates);
    }

    private Func<ReviewRun, bool> FinishedRule(DateTime now) =>
        ReviewRunActivityRule.Finished(now.AddDays(-Math.Max(0, reviewSettings.Value.RunsList.FailedActiveDays))).Compile();

    private async Task<HashSet<Guid>> FinishedNowAsync(IReadOnlyList<ReviewArtifactPruneRunDto> candidates, DateTime now, CancellationToken ct)
    {
        var runs = await LoadRunsAsync(candidates.Select(run => run.RunId).ToList(), ct);
        var finished = FinishedRule(now);
        // A run with no row stays eligible only while it still has none.
        return candidates.Where(run => run.Basis == DatedPath ? !runs.ContainsKey(run.RunId) : runs.TryGetValue(run.RunId, out var row) && finished(row))
            .Select(run => run.RunId).ToHashSet();
    }

    private async Task<Dictionary<Guid, ReviewRun>> LoadRunsAsync(IReadOnlyList<Guid> runIds, CancellationToken ct)
    {
        var found = new Dictionary<Guid, ReviewRun>();
        if (runIds.Count == 0)
            return found;
        using var scope = scopes.CreateScope();
        var reviews = scope.ServiceProvider.GetRequiredService<IReviewStore>();
        foreach (var chunk in runIds.Chunk(RunLookupChunk))
            foreach (var run in await reviews.RunsAsync(ReviewRunScope.Instance, chunk, ct))
                found[run.Id] = run;
        return found;
    }

    private ReviewArtifactPruneResultDto Result(bool dryRun, DateTime started, ReviewArtifactInventory inventory, int openKept,
        IReadOnlyList<ReviewArtifactPruneRunDto> runs, long totalAfter)
    {
        var options = settings.Value;
        return new(dryRun, true, StoreName, started, time.GetUtcNow().UtcDateTime, options.EffectiveRetentionDays,
            options.MaxTotalBytes, inventory.Runs.Count, openKept, inventory.TotalBytes, totalAfter,
            dryRun ? 0 : runs.Count(run => run.Error is null),
            runs.Sum(run => run.FilesDeleted), runs.Sum(run => run.BytesFreed),
            runs.Count(run => run.Error is not null), runs);
    }
}

using System.Threading.Channels;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.HostLoad;

/// <summary>Two pending 1MiB pages per runner. Refusal retains the runner spool's unacknowledged page.</summary>
public sealed class HostLoadIngestPump(IServiceScopeFactory scopes, ISessionRunnerDirectory directory,
    IOptions<HostLoadHistorySettings> settings, TimeProvider time, ILogger<HostLoadIngestPump> logger,
    HostLoadRunnerKeys? keys = null) : BackgroundService
{
    private readonly HostLoadRunnerKeys _keys = keys ?? HostLoadRunnerKeys.Default;
    private readonly Channel<HostLoadIngestBatch> _queue = Channel.CreateBounded<HostLoadIngestBatch>(256);
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RunnerHostPollBackoff> _polls = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _consumer = new(1, 1);
    public long RefusedBatches { get; private set; }
    public long CommittedBatches { get; private set; }
    public string? LastFailure { get; private set; }
    public bool TryEnqueue(HostLoadIngestBatch batch)
    {
        HostLoadIngestService.Validate(batch, _keys);
        lock (_gate)
        {
            var runner = _keys.Canonical(batch.RunnerId);
            var count = _pending.GetValueOrDefault(runner);
            if (count >= settings.Value.IngestQueueCapacityPerRunner || (_pending.Count >= 128 && !_pending.ContainsKey(runner)))
            { RefusedBatches++; return false; }
            _pending[runner] = count + 1;
            if (_queue.Writer.TryWrite(batch)) return true;
            _pending[runner]--; RefusedBatches++; return false;
        }
    }
    public Task<bool> PollOnceAsync(string runnerId, CancellationToken ct) => ReadHistoryAsync(runnerId, backoff: null, ct);

    internal Task<bool> PollScheduledRunnerAsync(string runnerId, CancellationToken ct)
    {
        if (!_polls.TryGetValue(runnerId, out var backoff))
            _polls.Add(runnerId, backoff = new RunnerHostPollBackoff(time));
        return ReadHistoryAsync(runnerId, backoff, ct);
    }

    private async Task<bool> ReadHistoryAsync(string runnerId, RunnerHostPollBackoff? backoff, CancellationToken ct)
    {
        var runner = backoff is null ? null : directory.TryResolveForPolling(runnerId);
        if (backoff is not null && runner is null)
        {
            backoff.Reset();
            LastFailure = "history_read_unavailable";
            return false;
        }
        if (runner is not null)
            backoff?.ObserveConnection(runner.ConnectionEpoch);
        if (backoff?.IsWaiting == true)
            return false;

        var started = time.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var canonical = _keys.Canonical(runnerId);
        var after = await db.HostLoadIngestCursors.AsNoTracking().Where(c => c.RunnerId == canonical).Select(c => c.Cursor).SingleOrDefaultAsync(linked.Token);
        if (backoff is null)
            return await directory.Resolve(runnerId).GetHostLoadHistoryAsync(after, 120, linked.Token) is { } page
                && TryEnqueue(new(canonical, after, page));

        RunnerHostPollResult<HostLoadHistoryPage> result;
        try
        {
            result = await runner!.PollHostHistoryAsync(after, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            result = new(RunnerHostPollStatus.TimedOut);
        }
        backoff.Observe(result.Unavailable, started);
        if (result.Status != RunnerHostPollStatus.Received)
            LastFailure = "history_read_unavailable";
        return result.Value is { } batch && TryEnqueue(new(canonical, after, batch));
    }
    public async Task<HostLoadIngestReceipt> ProcessOneAsync(CancellationToken ct)
    {
        await _consumer.WaitAsync(ct);
        try
        {
            var batch = await _queue.Reader.ReadAsync(ct);
            lock (_gate) _pending[_keys.Canonical(batch.RunnerId)]--;
            using var scope = scopes.CreateScope();
            var receipt = await scope.ServiceProvider.GetRequiredService<HostLoadIngestService>().IngestAsync(batch, ct);
            CommittedBatches++; LastFailure = null; return receipt;
        }
        finally { _consumer.Release(); }
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Value.Enabled) return;
        await Task.Yield(); // No history DB/HTTP work delays hosted startup or the live sampler.
        await Task.WhenAll(ProduceAsync(stoppingToken), ConsumeAsync(stoppingToken));
    }
    private async Task ProduceAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(settings.Value.PollIntervalMs), time);
        do
        {
            foreach (var runner in directory.KnownRunnerIds.Distinct(StringComparer.Ordinal).Take(128))
            {
                try { await PollScheduledRunnerAsync(runner, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    LastFailure = "history_read_unavailable";
                    logger.LogWarning(ex, "Host load history read fault for {RunnerId}", runner);
                }
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }
    private async Task ConsumeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await ProcessOneAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception)
            {
                LastFailure = "history_commit_unavailable";
                logger.LogWarning("Host load ingest failed; the committed cursor is unchanged and spool replay remains pending");
            }
        }
    }
}

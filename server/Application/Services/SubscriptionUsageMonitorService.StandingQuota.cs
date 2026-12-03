using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class SubscriptionUsageMonitorService
{
    private static readonly TimeSpan SlotDuration = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(35);
    private readonly SemaphoreSlim _standingSweep = new(1, 1);

    private SubscriptionUsageMonitoringSettings CurrentSettings => _settingsMonitor?.CurrentValue ?? _settings;

    public async Task<int> SweepStandingAsync(CancellationToken ct)
    {
        var settings = CurrentSettings;
        if (!settings.StandingCodexEnabled || !settings.HasValidCodexEnrollments()
            || !await _standingSweep.WaitAsync(0, ct))
            return 0;

        try
        {
            var startedAt = UtcNow();
            var slot = SlotAt(startedAt);
            var elapsed = Stopwatch.StartNew();
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISubscriptionQuotaObservationStore>();
            var runners = scope.ServiceProvider.GetRequiredService<ICodexQuotaRunnerProbe>();
            var latest = await store.LatestSlotsAsync(settings.CodexEnrollments, ct);
            _logger.LogDebug("Standing Codex quota slot lookup completed in {ElapsedMs} ms", elapsed.ElapsedMilliseconds);

            var due = settings.CodexEnrollments.Where(e => latest.GetValueOrDefault(e.BindingId) < slot)
                .OrderBy(e => latest.GetValueOrDefault(e.BindingId))
                .ThenBy(e => e.BindingId)
                .ToArray();
            var missed = due.Where(e => latest.ContainsKey(e.BindingId))
                .Sum(e => (slot - latest[e.BindingId]).Ticks / SlotDuration.Ticks - 1);
            var attempted = 0;
            var records = 0;
            foreach (var batch in due.Chunk(CodexQuotaReadRequest.Concurrency))
            {
                if (SlotAt(UtcNow()) != slot)
                    break;
                var current = batch.Where(IsCurrentEnrollment).ToArray();
                attempted += current.Length;
                var outcomes = await Task.WhenAll(current.Select(e => CollectAsync(e, slot, runners, ct)));
                records += outcomes.Count(stored => stored);
            }

            _logger.LogDebug(
                "Standing Codex quota slot {Slot} lag {LagSeconds}s due {Due} attempted {Attempted} missed earlier slots {Missed} stored {Stored} elapsed {ElapsedMs}ms",
                slot, (startedAt - slot).TotalSeconds, due.Length, attempted, missed, records, elapsed.ElapsedMilliseconds);
            return records;
        }
        finally
        {
            _standingSweep.Release();
        }
    }

    private static DateTime SlotAt(DateTime now) =>
        new(now.Ticks - now.Ticks % SlotDuration.Ticks, DateTimeKind.Utc);

    private bool IsCurrentEnrollment(CodexQuotaEnrollment enrollment)
    {
        var settings = CurrentSettings;
        return settings.StandingCodexEnabled && settings.HasValidCodexEnrollments()
            && settings.CodexEnrollments.Contains(enrollment);
    }

    private async Task<bool> CollectAsync(CodexQuotaEnrollment enrollment, DateTime slot,
        ICodexQuotaRunnerProbe runners, CancellationToken ct)
    {
        var request = new CodexQuotaReadRequest(Guid.NewGuid(), enrollment.RunnerStoreId,
            enrollment.BindingId, enrollment.Generation);
        var elapsed = Stopwatch.StartNew();
        var reply = await ReadAsync(runners, enrollment.RunnerId, request, ct);
        var status = reply?.Status ?? CodexQuotaReadStatus.Unavailable;
        _logger.LogDebug("Standing Codex quota runner read {Status} in {ElapsedMs} ms", status, elapsed.ElapsedMilliseconds);

        if (reply is not null && (reply.Request != request || status == CodexQuotaReadStatus.BindingSuperseded))
            return false;

        var observedAt = _time.GetUtcNow();
        var observed = reply?.HasValidReadings == true;
        var primary = observed ? reply!.Primary : null;
        var secondary = observed ? reply!.Secondary : null;
        var observation = new SubscriptionQuotaObservation
        {
            BindingId = enrollment.BindingId,
            Generation = enrollment.Generation,
            SlotAt = slot,
            ObservedAt = observedAt.UtcDateTime,
            Provider = AgentKind.Codex,
            Bucket = CodexQuotaWindow.Bucket,
            Outcome = observed ? SubscriptionQuotaObservationOutcome.Observed : SubscriptionQuotaObservationOutcome.Unavailable,
            PrimaryDurationMinutes = primary?.DurationMinutes,
            PrimaryRemainingPercent = primary?.RemainingPercent,
            PrimaryResetsAt = primary?.ConfirmedReset(observedAt),
            SecondaryDurationMinutes = secondary?.DurationMinutes,
            SecondaryRemainingPercent = secondary?.RemainingPercent,
            SecondaryResetsAt = secondary?.ConfirmedReset(observedAt),
        };
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISubscriptionQuotaObservationStore>();
        if (!IsCurrentEnrollment(enrollment))
            return false;
        elapsed.Restart();
        try
        {
            var stored = await store.TryRecordAsync(observation, ct);
            _logger.LogDebug("Standing Codex quota ledger write stored {Stored} in {ElapsedMs} ms", stored, elapsed.ElapsedMilliseconds);
            return stored;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Standing Codex quota ledger write failed ({FailureType}) in {ElapsedMs} ms",
                ex.GetType().Name, elapsed.ElapsedMilliseconds);
            return false;
        }
    }

    private async Task<CodexQuotaReadResult?> ReadAsync(ICodexQuotaRunnerProbe runners, string runnerId,
        CodexQuotaReadRequest request, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(ProbeBudget, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await runners.ReadAsync(runnerId, request, linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new(request, CodexQuotaReadStatus.TimedOut);
        }
    }

}

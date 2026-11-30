using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public enum ReceiptReadinessStatus { Unknown, Behind, Ready }

public sealed record ReceiptReadinessObservation(
    ReceiptReadinessStatus Status, string Reason, long? BaselineSequence = null,
    string? BindingId = null, long? ParsedThrough = null, long? ObservedLength = null,
    bool AttentionRequired = false);

internal sealed record ReceiptLaunchStamp(DateTime Generation, string? RunnerId,
    Guid? RunnerStoreId, string? RunnerCwd, Guid StandingAgentId);

internal sealed record ReceiptTranscriptCursor(ReceiptLaunchStamp Launch, string Stream, long Sequence);

public sealed partial class AgentSessionRuntime
{
    private readonly ConcurrentDictionary<Guid, FailedReceiptRead> _failedReceiptReads = new();
    private readonly ConcurrentDictionary<Guid, ReceiptReadRefusal> _receiptReadRefusals = new();

    private sealed record ReceiptPageRequest(ReceiptLaunchStamp Launch, string? Stream, long Sequence);
    private sealed record ReceiptReadRefusal(ReceiptPageRequest Request, string Reason, long RefusedAt, int DelaySeconds);

    // Recovery rereads the whole snapshot in bounded pages. The failed read's byte position
    // prevents a shorter snapshot from closing the gap, even if the reader has been replaced.
    private sealed record FailedReceiptRead(ReceiptLaunchStamp Launch, long? ParsedThrough, TranscriptPersistFailure? Failure);

    /// <summary>
    /// Persists gap-free live-reader pages before qualifying absence. This is an observation,
    /// never a delivery receipt or authority to write input/stop a process. Remote and local
    /// routes use the same captured ownership coordinates. No lease spans the runner call.
    /// </summary>
    public async Task<ReceiptReadinessObservation> ObserveReceiptReadinessAsync(
        Guid sessionId, DateTime expectedGeneration, Guid standingAgentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var started = _timeProvider.GetTimestamp();
        SessionRunnerTranscriptReadiness? progress = null;
        ReceiptReadinessObservation Result(
            ReceiptReadinessStatus status, string reason, long? baseline = null, bool attention = false)
        {
            _logger.LogDebug("Receipt readiness session {SessionId} generation {Generation} status {Status} reason {Reason} parsed {ParsedThrough} length {ObservedLength} elapsedMs {ElapsedMs}",
                sessionId, expectedGeneration, status, reason, progress?.ParsedThrough, progress?.ObservedLength,
                _timeProvider.GetElapsedTime(started).TotalMilliseconds);
            return new(status, reason, baseline, progress?.BindingId, progress?.ParsedThrough, progress?.ObservedLength, attention);
        }
        if (_states is null) return Result(ReceiptReadinessStatus.Unknown, "store_absent");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var token = budget.Token;
        try
        {
            const int maxPages = 8;
            for (var page = 0; page < maxPages; page++)
            {
                ReceiptLaunchStamp? before;
                SessionStateSnapshot stamp;
                ReceiptTranscriptCursor? previousCursor;
                ReceiptPageRequest request;
                using (var lease = await _states.BeginWriteAsync(sessionId, token))
                {
                    before = await ReadReceiptLaunchStampAsync(sessionId, standingAgentId, token);
                    if (before is null || !SessionGeneration.Equal(before.Generation, expectedGeneration))
                        return Result(ReceiptReadinessStatus.Unknown, "ownership_unavailable");
                    stamp = lease.Snapshot;
                    previousCursor = lease.ReceiptCursor;
                    if (_failedReceiptReads.TryGetValue(sessionId, out var failed) && failed.Launch != before)
                        ClearReceiptFailure(sessionId, failed);
                    var cursor = previousCursor?.Launch == before ? previousCursor : null;
                    request = new(before, cursor?.Stream, cursor?.Sequence ?? 0);
                    if (_receiptReadRefusals.TryGetValue(sessionId, out var backoff) && backoff.Request == request
                        && _timeProvider.GetElapsedTime(backoff.RefusedAt) < TimeSpan.FromSeconds(backoff.DelaySeconds))
                        return Result(ReceiptReadinessStatus.Unknown, backoff.Reason, attention: true);
                }

                bool SameFrontier(SessionStateStore.Lease lease) =>
                    lease.Snapshot.ServerEpoch == stamp.ServerEpoch && lease.Snapshot.Revision == stamp.Revision
                    && lease.Snapshot.ResetEpoch == stamp.ResetEpoch && lease.ReceiptCursor == previousCursor;

                async Task<ReceiptReadinessObservation> RefuseAsync(string reason)
                {
                    using var lease = await _states.BeginWriteAsync(sessionId, token);
                    if (await ReadReceiptLaunchStampAsync(sessionId, standingAgentId, token) != before)
                        return Result(ReceiptReadinessStatus.Unknown, "ownership_changed");
                    if (!SameFrontier(lease))
                        return Result(ReceiptReadinessStatus.Unknown, "frontier_changed");
                    var delay = 5;
                    if (_receiptReadRefusals.TryGetValue(sessionId, out var prior) && prior.Request == request)
                    {
                        // Another observer may have finished the same read while this one was in flight.
                        if (_timeProvider.GetElapsedTime(prior.RefusedAt) < TimeSpan.FromSeconds(prior.DelaySeconds))
                            return Result(ReceiptReadinessStatus.Unknown, prior.Reason, attention: true);
                        delay = Math.Min(300, prior.DelaySeconds * 2);
                    }
                    _receiptReadRefusals[sessionId] = new(request, reason, _timeProvider.GetTimestamp(), delay);
                    return Result(ReceiptReadinessStatus.Unknown, reason, attention: true);
                }

                var snapshot = await _runnerClient.GetReceiptTranscriptAsync(sessionId,
                    request.Sequence, request.Stream, token);
                token.ThrowIfCancellationRequested();
                progress = snapshot.Readiness;
                if (snapshot.PageRefusal is { } refusal)
                    return await RefuseAsync(refusal == TranscriptPage.TooLarge ? refusal : "transcript_page_refused");
                if (snapshot.SessionId != sessionId || snapshot.Entries is null
                    || snapshot.Entries.Any(e => e.SessionId != sessionId))
                    return Result(ReceiptReadinessStatus.Unknown, "session_mismatch");
                if (snapshot.AcceptedStartedAt is null
                    || !SessionGeneration.Equal(snapshot.AcceptedStartedAt, expectedGeneration))
                    return Result(ReceiptReadinessStatus.Unknown, "generation_mismatch");
                if (snapshot.PageStart is not null && snapshot.Entries.Count > 0 && string.IsNullOrEmpty(snapshot.Stream))
                    return await RefuseAsync("invalid_transcript_page");
                var start = snapshot.PageStart ?? 0;
                if (start != 0 && (start != request.Sequence || snapshot.Stream != request.Stream))
                    return await RefuseAsync("invalid_transcript_page");
                var previous = start;
                foreach (var entry in snapshot.Entries)
                {
                    if (entry.Sequence <= previous || (snapshot.PageStart is not null && entry.Sequence != previous + 1))
                        return await IncompleteAsync();
                    previous = entry.Sequence;
                }
                var more = previous < snapshot.LastSequence && previous > start && !string.IsNullOrEmpty(snapshot.Stream)
                    && snapshot.PageStart is not null;
                if (snapshot.LastSequence != previous && !more)
                    return await IncompleteAsync();

                Task<ReceiptReadinessObservation> IncompleteAsync() => snapshot.PageStart is not null
                    ? RefuseAsync("incomplete_snapshot") : Task.FromResult(Result(ReceiptReadinessStatus.Unknown, "incomplete_snapshot"));

                using (var lease = await _states.BeginWriteAsync(sessionId, token))
                {
                    if (await ReadReceiptLaunchStampAsync(sessionId, standingAgentId, token) != before)
                        return Result(ReceiptReadinessStatus.Unknown, "ownership_changed");
                    if (!SameFrontier(lease))
                        return Result(ReceiptReadinessStatus.Unknown, "frontier_changed");
                    if (_receiptReadRefusals.TryGetValue(sessionId, out var refused) && refused.Request == request)
                        _receiptReadRefusals.TryRemove(new KeyValuePair<Guid, ReceiptReadRefusal>(sessionId, refused));
                    PersistResult persisted;
                    try
                    {
                        persisted = await PersistTranscriptCoreAsync(sessionId, snapshot.Entries, lease,
                            expectedReceipt: before, ct: token);
                    }
                    catch (OperationCanceledException)
                    {
                        // A cancellation can obscure a completed commit. Reconcile before releasing
                        // the lease; the caller still gets Unknown (or its own cancellation), not Ready.
                        if (snapshot.PageStart is not null)
                            RememberFailedReceiptRead(sessionId, before, progress);
                        await lease.ReconcileAsync(false, CancellationToken.None);
                        throw;
                    }
                    if (persisted.NeedsReload || persisted.HasUnverifiedRows)
                    {
                        lease.ReceiptCursor = null;
                        if (snapshot.PageStart is not null)
                            RememberFailedReceiptRead(sessionId, before, persisted.HasUnverifiedRows ? null : progress);
                    }
                    await PublishCommittedAsync(lease, persisted);
                    token.ThrowIfCancellationRequested();
                    if (persisted.RecoveryFenceRejection is { } rejection)
                        return Result(ReceiptReadinessStatus.Unknown, rejection);
                    if (persisted.NeedsReload || persisted.HasUnverifiedRows)
                        return Result(ReceiptReadinessStatus.Unknown, "persist_uncertain", attention: persisted.HasUnverifiedRows);
                    if (await ReadReceiptLaunchStampAsync(sessionId, standingAgentId, token) != before)
                        return Result(ReceiptReadinessStatus.Unknown, "ownership_changed_after_persist");
                    token.ThrowIfCancellationRequested();
                    lease.ReceiptCursor = snapshot.PageStart is not null && previous > 0 && snapshot.Stream is { Length: > 0 } stream
                        ? new(before, stream, previous) : null;
                    if (more)
                        continue;
                    // Behind/legacy snapshots still ingest their available positive receipt evidence.
                    // Only a current complete binding qualifies the negative (absence) observation.
                    if (progress is null || string.IsNullOrWhiteSpace(progress.BindingId)
                        || progress.ParsedThrough < 0 || progress.ObservedLength < progress.ParsedThrough)
                        return Result(ReceiptReadinessStatus.Unknown, "reader_unknown");
                    if (progress.Status == "Behind") return Result(ReceiptReadinessStatus.Behind, "reader_behind");
                    if (progress.Status != "Ready" || progress.ParsedThrough != progress.ObservedLength)
                        return Result(ReceiptReadinessStatus.Unknown, "reader_unknown");
                    if (_failedReceiptReads.TryGetValue(sessionId, out var recovery))
                    {
                        if (snapshot.PageStart is null
                            || recovery.ParsedThrough is not long required || progress.ParsedThrough < required)
                            return Result(ReceiptReadinessStatus.Unknown, "persist_uncertain", attention: true);
                        ClearReceiptFailure(sessionId, recovery);
                    }
                    if (TryGetTranscriptPersistFailure(sessionId, out _))
                        return Result(ReceiptReadinessStatus.Unknown, "persist_uncertain");
                    return Result(ReceiptReadinessStatus.Ready, "committed_current_snapshot", lease.Snapshot.LastSequence);
                }
            }
            return Result(ReceiptReadinessStatus.Behind, "transcript_pages_pending");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result(ReceiptReadinessStatus.Unknown, "observation_timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Receipt readiness unavailable for session {SessionId}", sessionId);
            return Result(ReceiptReadinessStatus.Unknown, "observation_failed");
        }
    }

    private void RememberFailedReceiptRead(Guid sessionId, ReceiptLaunchStamp launch,
        SessionRunnerTranscriptReadiness? progress)
    {
        long? parsed = progress is { Status: "Ready" or "Behind", ParsedThrough: >= 0 }
            && progress.ObservedLength >= progress.ParsedThrough && !string.IsNullOrWhiteSpace(progress.BindingId)
            ? progress.ParsedThrough : null;
        _persistFailures.TryGetValue(sessionId, out var failure);
        if (_failedReceiptReads.TryGetValue(sessionId, out var previous) && previous.Launch == launch)
        {
            parsed = previous.ParsedThrough is long earlier && parsed is long current ? Math.Max(earlier, current) : null;
            failure ??= previous.Failure;
        }
        _failedReceiptReads[sessionId] = new(launch, parsed, failure);
    }

    private void ClearReceiptFailure(Guid sessionId, FailedReceiptRead failed)
    {
        _failedReceiptReads.TryRemove(new KeyValuePair<Guid, FailedReceiptRead>(sessionId, failed));
        if (failed.Failure is { } failure)
            _persistFailures.TryRemove(new KeyValuePair<Guid, TranscriptPersistFailure>(sessionId, failure));
    }

    private async Task<ReceiptLaunchStamp?> ReadReceiptLaunchStampAsync(
        Guid sessionId, Guid standingAgentId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await ReadReceiptLaunchStampAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(),
            sessionId, standingAgentId, ct);
    }

    private static async Task<ReceiptLaunchStamp?> ReadReceiptLaunchStampAsync(
        AppDbContext db, Guid sessionId, Guid standingAgentId, CancellationToken ct) =>
        await db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId
            && s.Status == SessionStatus.Running && s.StartedAt != default
            && s.StandingAgentId == standingAgentId
            && db.Agents.Any(a => a.Id == standingAgentId && a.PersistentSessionId == sessionId.ToString("D")))
            .Select(s => new ReceiptLaunchStamp(s.StartedAt, s.RunnerId, s.RunnerStoreId, s.RunnerCwd, standingAgentId))
            .SingleOrDefaultAsync(ct);
}

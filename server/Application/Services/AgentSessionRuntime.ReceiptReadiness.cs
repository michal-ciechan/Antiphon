using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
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
    private readonly ConcurrentDictionary<Guid, FailedReceiptPages> _failedReceiptPages = new();
    private readonly ConcurrentDictionary<Guid, ReceiptReadRefusal> _receiptReadRefusals = new();

    private sealed record ReceiptPageRequest(ReceiptLaunchStamp Launch, string? Stream, long Sequence);
    private sealed record ReceiptReadRefusal(ReceiptPageRequest Request, string Reason, long RefusedAt, int DelaySeconds);

    private readonly record struct ReceiptRowIdentity(string? Uuid, string Kind, Guid? ReplayId);

    private const int ReplayIdVersion = 8;

    // The version-8 row ID stores the digest in the existing primary key. Hash the source row
    // before normalization or rebasing. Both event ingestion and a page replay see that identity.
    private static Guid? TranscriptReplayId(SessionRunnerTranscriptEvent entry, string? pageStream = null)
    {
        var stream = pageStream ?? entry.SourceStream;
        if (entry.Uuid is not null || string.IsNullOrEmpty(stream)) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { Stream = stream, Row = entry with { SourceStream = null } });
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        hash[6] = (byte)((hash[6] & 0x0f) | (ReplayIdVersion << 4));
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash[..16], bigEndian: true);
    }

    // The state lease serializes changes. Retain identities through cache reconciliation
    // and stream replacement so a re-numbered replay can still repair an uncertain commit.
    private sealed record FailedReceiptPages(ReceiptLaunchStamp Launch,
        HashSet<ReceiptRowIdentity> Rows, TranscriptPersistFailure? Failure);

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
                    if (_failedReceiptPages.TryGetValue(sessionId, out var failed) && failed.Launch != before)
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
                var pageStream = snapshot.PageStart is null ? null : snapshot.Stream;
                if (snapshot.PageStart is not null && snapshot.Entries.Count > 0
                    && (string.IsNullOrEmpty(pageStream)
                        || snapshot.Entries.Any(e => e.SourceStream is { } source && source != pageStream)))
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
                            expectedReceipt: before, pageStream: pageStream, ct: token);
                    }
                    catch (OperationCanceledException)
                    {
                        // A cancellation can obscure a completed commit. Reconcile before releasing
                        // the lease; the caller still gets Unknown (or its own cancellation), not Ready.
                        if (pageStream is { Length: > 0 })
                            RememberFailedPage(sessionId, before, pageStream, snapshot.Entries, null);
                        await lease.ReconcileAsync(false, CancellationToken.None);
                        throw;
                    }
                    if (pageStream is { Length: > 0 } && (persisted.NeedsReload || persisted.HasUnverifiedRows))
                    {
                        TryGetTranscriptPersistFailure(sessionId, out var failure);
                        RememberFailedPage(sessionId, before, pageStream, snapshot.Entries, failure);
                    }
                    await PublishCommittedAsync(lease, persisted);
                    token.ThrowIfCancellationRequested();
                    if (persisted.RecoveryFenceRejection is { } rejection)
                        return Result(ReceiptReadinessStatus.Unknown, rejection);
                    if (persisted.NeedsReload || persisted.HasUnverifiedRows)
                        return Result(ReceiptReadinessStatus.Unknown, "persist_uncertain");
                    // A valid duplicate prefix may advance the replay. Only the full tail
                    // can qualify absence, after the outstanding page rows are proved durable.
                    var persistUncertain = !more && await ReceiptPersistenceUncertainAsync(sessionId, token);
                    if (await ReadReceiptLaunchStampAsync(sessionId, standingAgentId, token) != before)
                        return Result(ReceiptReadinessStatus.Unknown, "ownership_changed_after_persist");
                    token.ThrowIfCancellationRequested();
                    lease.ReceiptCursor = snapshot.PageStart is not null && previous > 0 && snapshot.Stream is { Length: > 0 } stream
                        ? new(before, stream, previous) : null;
                    if (more)
                        continue;
                    if (persistUncertain)
                        return Result(ReceiptReadinessStatus.Unknown, "persist_uncertain");
                    // Behind/legacy snapshots still ingest their available positive receipt evidence.
                    // Only a current complete binding qualifies the negative (absence) observation.
                    if (progress is null || string.IsNullOrWhiteSpace(progress.BindingId)
                        || progress.ParsedThrough < 0 || progress.ObservedLength < progress.ParsedThrough)
                        return Result(ReceiptReadinessStatus.Unknown, "reader_unknown");
                    if (progress.Status == "Behind") return Result(ReceiptReadinessStatus.Behind, "reader_behind");
                    if (progress.Status != "Ready" || progress.ParsedThrough != progress.ObservedLength)
                        return Result(ReceiptReadinessStatus.Unknown, "reader_unknown");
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

    private void RememberFailedPage(Guid sessionId, ReceiptLaunchStamp launch, string stream,
        IReadOnlyList<SessionRunnerTranscriptEvent> entries, TranscriptPersistFailure? failure)
    {
        var rows = _failedReceiptPages.TryGetValue(sessionId, out var previous) && previous.Launch == launch
            ? previous.Rows : [];
        var sanitized = SanitizeEntries(entries);
        for (var i = 0; i < entries.Count; i++)
            rows.Add(new(sanitized[i].Uuid, sanitized[i].Kind, TranscriptReplayId(entries[i], stream)));
        _failedReceiptPages[sessionId] = new(launch, rows, failure ?? previous?.Failure);
    }

    private async Task<bool> ReceiptPersistenceUncertainAsync(Guid sessionId, CancellationToken ct)
    {
        if (_failedReceiptPages.TryGetValue(sessionId, out var failed))
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var batch in failed.Rows.Chunk(512))
            {
                var uuids = batch.Where(r => r.Uuid is not null).Select(r => r.Uuid!).Distinct().ToArray();
                var replayIds = batch.Where(r => r.ReplayId is not null).Select(r => r.ReplayId!.Value).ToArray();
                var stored = await db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId
                    && (t.Uuid != null ? uuids.Contains(t.Uuid) : replayIds.Contains(t.Id))
                    && (t.Text == null || !t.Text.StartsWith(TranscriptStubPrefix)))
                    .Select(t => new { t.Uuid, t.Kind, t.Id }).ToListAsync(ct);
                var identities = stored.Select(t => new ReceiptRowIdentity(t.Uuid, t.Kind, t.Uuid is null ? t.Id : null)).ToHashSet();
                if (batch.Any(r => !identities.Contains(r)))
                    return true;
            }
            ClearReceiptFailure(sessionId, failed);
        }
        return TryGetTranscriptPersistFailure(sessionId, out _);
    }

    private void ClearReceiptFailure(Guid sessionId, FailedReceiptPages failed)
    {
        _failedReceiptPages.TryRemove(new KeyValuePair<Guid, FailedReceiptPages>(sessionId, failed));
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

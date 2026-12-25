using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.IO.Compression;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Short, recoverable preparation/publish steps. No task wait or broker call holds a DB transaction.</summary>
public sealed class ChannelOutboundDeliveryPump
{
    private readonly IChannelOutboundDeliveryStore _store;
    private readonly IUnitOfWork _work;
    private readonly OutboundConversionTaskRunner _runner;
    private readonly IChannelOutboundFileStore _files;
    private readonly IAntiphonMessagingProducer _producer;
    private readonly AntiphonMessagingOptions _messaging;
    private readonly ChannelOutboundSettings _outboundSettings;
    private readonly TimeProvider _clock;
    private readonly ILogger<ChannelOutboundDeliveryPump> _logger;
    private sealed class LeaseChangedException(string message) : Exception(message);

    private readonly Guid _owner = Guid.NewGuid();
    private readonly ChannelReplyPreparation? _preparation;
    private readonly ChannelOutboundFailureRecorder _failures;
    private readonly ChannelOutboundWorkCursor _cursor;
    private readonly ChannelOutboundMetadataRepair _repair;

    // Test-only, per-instance stop point. Production leaves this null. Write-boundary
    // callbacks run after commit; before-conversion-claim runs after the worker's
    // independently committed settlement and before this pump takes a lease.
    internal Func<string, Guid, CancellationToken, Task>? ProbeBarrierAsync { get; set; }

    public ChannelOutboundDeliveryPump(IChannelOutboundDeliveryStore store, IUnitOfWork work, OutboundConversionTaskRunner runner,
        IChannelOutboundFileStore files, IAntiphonMessagingProducer producer,
        IOptions<AntiphonMessagingOptions> messaging, TimeProvider clock,
        ILogger<ChannelOutboundDeliveryPump> logger,
        ChannelOutboundFailureRecorder failures, ChannelOutboundMetadataRepair repair,
        IOptions<ChannelOutboundSettings>? outboundSettings = null,
        ChannelReplyPreparation? preparation = null, ChannelOutboundWorkCursor? cursor = null)
    {
        _store = store;
        _work = work;
        _runner = runner;
        _files = files;
        _producer = producer;
        _messaging = messaging.Value;
        _outboundSettings = outboundSettings?.Value ?? new ChannelOutboundSettings();
        _clock = clock;
        _logger = logger;
        _preparation = preparation;
        _failures = failures;
        _cursor = cursor ?? new ChannelOutboundWorkCursor();
        _repair = repair;
    }

    public async Task<int> TickAsync(CancellationToken ct)
    {
        var processed = 0;
        var unified = _outboundSettings.UnifiedRecoveryEnabled;
        var pageSize = unified ? _outboundSettings.PageSize : 32;
        var pages = unified ? _outboundSettings.MaximumPages : 1;
        for (var page = 0; page < pages; page++)
        {
            var now = UtcNow();
            var cursor = unified ? _cursor.Send : null;
            var candidates = await _store.ReadSendPageAsync(now, _preparation is not null, unified,
                cursor?.CreatedAt, cursor?.Id, pageSize, ct);
            if (candidates.Count == 0) { _cursor.Send = null; break; }
            foreach (var candidate in candidates)
            {
                if (ProbeBarrierAsync is { } beforeClaimBarrier)
                    await beforeClaimBarrier("before-claim", candidate.Id, ct);
                if (candidate.State == ChannelOutboundDeliveryState.Converting
                    && ProbeBarrierAsync is { } beforeClaim)
                    await beforeClaim("before-conversion-claim", candidate.Id, ct);
                if (await ClaimAsync(candidate.Id, candidate.Version, ct))
                {
                    processed++;
                    await ProcessClaimAsync(candidate.Id, ct);
                }
                if (unified) _cursor.Send = new(candidate.CreatedAt, candidate.Id);
            }
            if (candidates.Count < pageSize) { _cursor.Send = null; break; }
        }
        if (unified)
        {
            for (var page = 0; page < pages; page++)
            {
                var cursor = _cursor.Repair;
                var candidates = await _store.ReadRepairPageAsync(cursor?.CreatedAt, cursor?.Id, pageSize, ct);
                if (candidates.Count == 0) { _cursor.Repair = null; break; }
                foreach (var candidate in candidates)
                {
                    try { await _repair.RepairAsync(candidate.Id, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { _logger.LogWarning(ex, "Accepted outbound delivery {DeliveryId} needs metadata repair", candidate.Id); }
                    finally { _work.Discard(); }
                    _cursor.Repair = new(candidate.CreatedAt, candidate.Id);
                }
                if (candidates.Count < pageSize) { _cursor.Repair = null; break; }
            }
        }
        return processed;
    }

    private async Task<bool> ClaimAsync(Guid id, long version, CancellationToken ct)
    {
        var now = UtcNow();
        var leaseUntil = now.AddSeconds(_outboundSettings.UnifiedRecoveryEnabled ? _outboundSettings.LeaseSeconds : 300);
        return await _store.ClaimAsync(id, version, _owner, now, leaseUntil, ct) == 1;
    }

    private async Task ProcessClaimAsync(Guid id, CancellationToken ct)
    {
        _work.Discard();
        var delivery = await _store.ReadDeliveryAsync(id, ct);
        try
        {
            if (delivery.State == ChannelOutboundDeliveryState.Publishing)
            {
                if (_outboundSettings.UnifiedRecoveryEnabled)
                {
                    await _failures.RecordDeliveryAsync(delivery, ChannelOutboundDeliveryState.PublishUncertain,
                        "Publication began before the server stopped; broker acceptance is unknown.", ct);
                    return;
                }
                delivery.State = ChannelOutboundDeliveryState.PublishUncertain;
                delivery.FailureReason = "Publication began before the server stopped; broker acceptance is unknown.";
                delivery.Version++;
                await _work.SaveAsync(ct);
                return;
            }
            if (delivery.State == ChannelOutboundDeliveryState.Captured)
            {
                if (_outboundSettings.UnifiedRecoveryEnabled && delivery.FailureReason is not null
                    && delivery.NextAttemptAt is null)
                {
                    await _failures.RecordDeliveryAsync(delivery, ChannelOutboundDeliveryState.Failed,
                        delivery.FailureReason, ct);
                    return;
                }
                await MaterializeAsync(delivery, ct);
                return;
            }
            if (delivery.State == ChannelOutboundDeliveryState.Pending)
            {
                await PrepareAsync(delivery, ct);
                // Creation may commit on another context or clear this context after a failure.
                // The next tick always reloads the durable state before taking another step.
                return;
            }
            if (delivery.State == ChannelOutboundDeliveryState.Converting)
            {
                if (ProbeBarrierAsync is { } observationBarrier)
                    await observationBarrier("before-conversion-observation", delivery.Id, ct);
                await ObserveConversionAsync(delivery, ct);
            }
            if (delivery.State == ChannelOutboundDeliveryState.Ready)
                await PublishReadyAsync(delivery, ct);
        }
        catch (Exception ex) when (ex is LeaseChangedException || _store.IsConcurrencyConflict(ex))
        {
            _logger.LogWarning("Outbound delivery {DeliveryId} lost its preparation lease", id);
            _work.Discard();
        }
        catch (ChannelOutboundFailureRecordingException ex)
        {
            _logger.LogError(ex, "Outbound delivery {DeliveryId} still needs loss recording", id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Outbound delivery {DeliveryId} preparation failed", id);
            _work.Discard();
            var current = await _store.FindDeliveryAsync(id, ct);
            if (current?.LeaseOwner == _owner && current.State is not (ChannelOutboundDeliveryState.Publishing or ChannelOutboundDeliveryState.Published))
            {
                var state = current.State == ChannelOutboundDeliveryState.Captured
                    && current.PreparationAttempts < PreparationAttemptLimit && current.PreparationDeadlineAt > UtcNow()
                    && ex is not (InvalidDataException or System.Text.Json.JsonException)
                    ? ChannelOutboundDeliveryState.Captured : ChannelOutboundDeliveryState.Failed;
                if (_outboundSettings.UnifiedRecoveryEnabled && state == ChannelOutboundDeliveryState.Failed)
                {
                    // Retain definite preparation failure while loss recording is unavailable.
                    // This is still an open obligation, not a terminal outcome. A fresh
                    // owner repairs recording without reopening sources or staged files.
                    if (current.State == ChannelOutboundDeliveryState.Captured)
                    {
                        current.FailureReason = Bound(ex.Message);
                        current.NextAttemptAt = null;
                        current.Version++;
                        await _work.SaveAsync(ct);
                    }
                    await _failures.RecordDeliveryAsync(current, state, Bound(ex.Message), ct);
                    return;
                }
                current.State = state;
                current.NextAttemptAt = current.State == ChannelOutboundDeliveryState.Captured ? UtcNow().AddSeconds(RetryDelaySeconds) : null;
                current.FailureReason = Bound(ex.Message);
                current.Version++;
                await _work.SaveAsync(ct);
            }
        }
        finally
        {
            _work.Discard();
            await _store.ReleaseAsync(id, _owner, CancellationToken.None);
        }
    }

    private async Task MaterializeAsync(ChannelOutboundDelivery delivery, CancellationToken ct)
    {
        var capture = ChannelReplyPreparation.Deserialize(delivery.CaptureJson
            ?? throw new InvalidDataException("A captured reply requires its original intent."));
        if (!await RevalidateAsync(delivery, beforePublish: false, ct)) return;
        if (delivery.PreparationDeadlineAt is null
            || delivery.PreparationDeadlineAt <= UtcNow())
            throw new InvalidDataException("The captured preparation budget or original obligation deadline was exhausted.");
        // Count failed adoption I/O as preparation too. A completed third stage
        // may still be adopted after a crash, without authorizing a fourth read
        // of the original sources.
        var preparationAuthorized = delivery.PreparationAttempts < PreparationAttemptLimit;
        if (preparationAuthorized)
        {
            delivery.PreparationAttempts++;
            delivery.NextAttemptAt = null;
            delivery.FailureReason = null;
            delivery.Version++;
            await _work.SaveAsync(ct);
        }
        var materialized = await _files.TryAdoptAsync(delivery.Id, delivery.CaptureJson!, ct);
        if (materialized is null)
        {
            if (!preparationAuthorized)
                throw new InvalidDataException("The captured preparation attempt budget was exhausted.");
            var prepared = await _preparation!.PrepareAsync(delivery, ct,
                prepareConversion: delivery.ConversionOutcome != "Revoked");
            materialized = await _files.StageCapturedAsync(delivery.Id, delivery.CaptureJson!, prepared, ct);
        }
        if (ProbeBarrierAsync is { } staged) await staged("captured-staged", delivery.Id, ct);
        // The lease can expire while reading or staging. A stale owner leaves the
        // complete directory for the next owner; it cannot transition this row.
        var now = UtcNow();
        if (!await _store.OwnsLeaseAsync(delivery.Id, delivery.Version, _owner, now, null, ct))
            throw new LeaseChangedException("The captured materialization lease expired.");
        var reply = await _files.ReadReplyAsync(materialized.Snapshot.ReplyPath, materialized.Snapshot.ReplySha256, ct);
        await using var transaction = await _work.BeginAsync(ct, joinExisting: false);
        await _store.LockDestinationAsync(delivery.ChannelId, ct);
        // Revalidate again after fallible I/O and lock acquisition. Revocation
        // never substitutes today's prompt/profile for the captured policy.
        if (!await RevalidateAsync(delivery, beforePublish: false, ct))
        { await transaction.CommitAsync(ct); return; }
        now = UtcNow();
        if (!await _store.OwnsLeaseAsync(delivery.Id, delivery.Version, _owner, now, null, ct))
            throw new LeaseChangedException("The captured materialization lease expired during admission.");
        delivery.InputPath = materialized.Snapshot.ReplyPath;
        delivery.InputSha256 = materialized.Snapshot.ReplySha256;
        delivery.PromptText = materialized.PromptText;
        delivery.PromptRevision = materialized.PromptRevision;
        var qualifies = capture.Profile is { } profile && delivery.ConversionOutcome != "Revoked"
            && (profile.Trigger == "EveryAgentReply" || ChannelOutboundService.MatchesMarkdownSources(reply, materialized.SourceManifestJson));
        var pending = await _store.CountPendingAsync(delivery.ChannelId, ct);
        var overflow = qualifies && pending >= capture.Profile!.MaxPending;
        delivery.State = qualifies && !overflow ? ChannelOutboundDeliveryState.Pending : ChannelOutboundDeliveryState.Ready;
        if (!qualifies && delivery.ConversionOutcome != "Revoked") delivery.ConversionOutcome = "Passthrough";
        if (overflow)
        { delivery.ConversionOutcome = "QueueOverflow"; delivery.FailureReason = "Conversion queue full; original files retained."; }
        delivery.Version++;
        await _work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task PrepareAsync(ChannelOutboundDelivery delivery, CancellationToken ct)
    {
        if (!await RevalidateAsync(delivery, beforePublish: false, ct))
            return;
        if (delivery.DeadlineAt <= UtcNow())
        {
            Fallback(delivery, "Conversion deadline elapsed in queue.");
            await _work.SaveAsync(ct);
            return;
        }
        // The shared connection owns this lock across the runner's task-creation
        // transaction. Two server instances therefore cannot both observe a free seat.
        await using var conversionLock = await _store.AcquireConversionLockAsync(ct);
        if (await _store.ConversionCapacityExhaustedAsync(delivery.ConverterAgentId, ct))
            return;
        try
        {
            if (ProbeBarrierAsync is { } beforeCreateBarrier)
                await beforeCreateBarrier("before-conversion-create", delivery.Id, ct);
            // The advisory lock and the final pre-create work can outlive the
            // frozen deadline. Do not create a worker after that wait.
            if (delivery.DeadlineAt <= UtcNow())
            {
                Fallback(delivery, "Conversion deadline elapsed before worker creation.");
                await _work.SaveAsync(ct);
                return;
            }
            await _runner.CreateAsync(delivery, ct);
        }
        catch (Exception ex) when (ex is LeaseChangedException || _store.IsConcurrencyConflict(ex))
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _work.Discard();
            var current = await _store.ReadDeliveryAsync(delivery.Id, ct);
            Fallback(current, "Conversion worker unavailable: " + Bound(ex.Message));
            await _work.SaveAsync(ct);
        }
    }

    private async Task ObserveConversionAsync(ChannelOutboundDelivery delivery, CancellationToken ct)
    {
        if (delivery.DeadlineAt <= UtcNow())
        {
            if (delivery.ConversionTaskId is Guid taskId)
            {
                var completedAt = UtcNow();
                await _store.CancelQueuedConversionAsync(taskId, completedAt, ct);
            }
            Fallback(delivery, "Conversion deadline elapsed; late output will be ignored.");
            await _work.SaveAsync(ct);
            return;
        }
        var task = delivery.ConversionTaskId is Guid id
            ? await _store.FindTaskAsync(id, false, ct) : null;
        if (task is null)
        {
            Fallback(delivery, "Conversion worker task is missing.");
            await _work.SaveAsync(ct);
            return;
        }
        if (task.Status is AgentTaskStatus.Failed or AgentTaskStatus.Blocked or AgentTaskStatus.Canceled)
        {
            Fallback(delivery, $"Conversion worker {task.Status}: "
                + Bound(task.FailureReason ?? "no reason was recorded."));
            await _work.SaveAsync(ct);
            return;
        }
        if (task.Status != AgentTaskStatus.Succeeded)
            return;
        try
        {
            var sealedReply = await _files.ValidateAndSealAsync(delivery.Id,
                delivery.InputPath, delivery.InputSha256, _messaging.MaxMessageBytes, ct);
            delivery.OutputPath = sealedReply.ReplyPath;
            delivery.OutputSha256 = sealedReply.ReplySha256;
            delivery.ConversionOutcome = sealedReply.Outcome;
            delivery.State = ChannelOutboundDeliveryState.Ready;
            delivery.Version++;
            await _work.SaveAsync(ct);
            if (ProbeBarrierAsync is { } readyBarrier)
                await readyBarrier("ready-committed", delivery.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fallback(delivery, "Conversion result invalid: " + Bound(ex.Message));
            await _work.SaveAsync(ct);
        }
    }

    private async Task PublishReadyAsync(ChannelOutboundDelivery delivery, CancellationToken ct)
    {
        if (_outboundSettings.UnifiedRecoveryEnabled
            && delivery.PublicationAttempts - delivery.PublicationAttemptBudgetBase >= _outboundSettings.PublicationAttemptLimit)
        {
            await _failures.RecordDeliveryAsync(delivery, ChannelOutboundDeliveryState.Failed,
                "The publication attempt budget was exhausted.", ct);
            return;
        }
        if (!await RevalidateAsync(delivery, beforePublish: true, ct))
            return;
        if (await _store.HasEarlierUnsettledAsync(delivery, ct))
            return;

        var reply = await _files.ReadReplyAsync(delivery.OutputPath ?? delivery.InputPath,
            delivery.OutputSha256 ?? delivery.InputSha256, ct);
        if (delivery.ConversionOutcome is "Fallback" or "Expired" or "QueueOverflow")
            reply = reply with { Text = ChannelOutboundService.AnnotateFallback(reply.Text,
                reply.Attachments.Count > 0) };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, global::Antiphon.Messaging.MessagingJson.Options);
        if (bytes.Length > _messaging.MaxMessageBytes)
        {
            if (_outboundSettings.UnifiedRecoveryEnabled)
            {
                await _failures.RecordDeliveryAsync(delivery, ChannelOutboundDeliveryState.Failed,
                    "The frozen reply exceeds the messaging size cap.", ct);
                return;
            }
            delivery.State = ChannelOutboundDeliveryState.Failed;
            delivery.FailureReason = "The frozen reply exceeds the messaging size cap.";
            delivery.Version++;
            await _work.SaveAsync(ct);
            return;
        }
        if (_outboundSettings.UnifiedRecoveryEnabled)
        {
            await PublishWithRecoveryAsync(delivery, reply, ct);
            return;
        }
        delivery.State = ChannelOutboundDeliveryState.Publishing;
        delivery.Version++;
        await _work.SaveAsync(ct);
        if (ProbeBarrierAsync is { } publishingBarrier)
            await publishingBarrier("publishing-committed", delivery.Id, ct);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            delivery.PublicationAttempts++;
            delivery.Version++;
            await _work.SaveAsync(ct);
            if (ProbeBarrierAsync is { } beforeCallBarrier)
                await beforeCallBarrier("before-producer-call", delivery.Id, ct);
            // The producer call can be delayed after the earlier Ready validation.
            // A binding change that commits during that wait owns the final decision.
            if (!await RevalidateAsync(delivery, beforePublish: true, ct))
                return;
            var callAt = UtcNow();
            if (!await _store.OwnsLeaseAsync(delivery.Id, delivery.Version, _owner, callAt, ChannelOutboundDeliveryState.Publishing, ct))
                return;
            try
            {
                await _producer.SendAsync(reply, ct);
                break;
            }
            catch (MessagingQueueFullException ex)
            {
                if (attempt == 3)
                {
                    delivery.State = ChannelOutboundDeliveryState.Failed;
                    delivery.FailureReason = "Broker queue refused the sealed reply three times: "
                        + Bound(ex.Message);
                    delivery.Version++;
                    await _work.SaveAsync(CancellationToken.None);
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                delivery.State = ChannelOutboundDeliveryState.PublishUncertain;
                delivery.FailureReason = "Broker acceptance unknown: " + Bound(ex.Message);
                delivery.Version++;
                await _work.SaveAsync(CancellationToken.None);
                return;
            }
        }

        if (ProbeBarrierAsync is { } acceptedBarrier)
            await acceptedBarrier("producer-accepted", delivery.Id, ct);

        await using var transaction = await _work.BeginAsync(ct, joinExisting: false);
        delivery.State = ChannelOutboundDeliveryState.Published;
        delivery.PublishedAt = UtcNow();
        delivery.Version++;
        var rows = await _store.ReadMembersAsync(delivery.Id, ct);
        foreach (var row in rows)
            row.ChannelReplySettledAt = delivery.PublishedAt;
        var channel = await _store.ReadChannelAsync(delivery.ChannelId, ct);
        channel.LastReplyAt = delivery.PublishedAt;
        channel.LastReplyPreview = reply.Text is { Length: > 200 } text ? text[..200] : reply.Text;
        channel.UpdatedAt = delivery.PublishedAt.Value;
        await StampCompleteSourceAsync(delivery, reply, ct);
        await _work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        if (ProbeBarrierAsync is { } publishedBarrier)
            await publishedBarrier("published-committed", delivery.Id, ct);
    }

    private async Task PublishWithRecoveryAsync(ChannelOutboundDelivery delivery, ChannelReply reply, CancellationToken ct)
    {
        if (delivery.NextAttemptAt > UtcNow()) return;
        if (delivery.PublicationAttempts - delivery.PublicationAttemptBudgetBase >= _outboundSettings.PublicationAttemptLimit)
        {
            await _failures.RecordDeliveryAsync(delivery, ChannelOutboundDeliveryState.Failed,
                "The publication attempt budget was exhausted.", ct);
            return;
        }
        if (ProbeBarrierAsync is { } beforeAttempt)
            await beforeAttempt("before-publication-attempt", delivery.Id, ct);
        ct.ThrowIfCancellationRequested();
        delivery.State = ChannelOutboundDeliveryState.Publishing;
        delivery.PublicationAttempts++;
        delivery.NextAttemptAt = null;
        delivery.Version++;
        await _work.SaveAsync(ct);
        try
        {
            if (ProbeBarrierAsync is { } publishingBarrier)
                await publishingBarrier("publishing-committed", delivery.Id, ct);
            if (ProbeBarrierAsync is { } entryBarrier)
                await entryBarrier("before-producer-call", delivery.Id, ct);
            if (!await RevalidateAsync(delivery, beforePublish: true, ct)) return;
            var now = UtcNow();
            if (!await _store.OwnsLeaseAsync(delivery.Id, delivery.Version, _owner, now, ChannelOutboundDeliveryState.Publishing, ct)) return;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_outboundSettings.SendTimeoutSeconds), _clock);
            using var send = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var producerTask = _producer.SendAsync(reply, send.Token);
            // Bound even a producer that ignores cancellation. Its late completion
            // cannot commit an outcome; observe a late fault without awaiting it.
            _ = producerTask.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            await producerTask.WaitAsync(send.Token);
            send.Token.ThrowIfCancellationRequested();
            if (ProbeBarrierAsync is { } acceptedBarrier)
                await acceptedBarrier("producer-accepted", delivery.Id, ct);
        }
        catch (MessagingQueueFullException ex)
        {
            var exhausted = delivery.PublicationAttempts - delivery.PublicationAttemptBudgetBase >= _outboundSettings.PublicationAttemptLimit;
            await FinishAttemptAsync(delivery, exhausted ? ChannelOutboundDeliveryState.Failed : ChannelOutboundDeliveryState.Ready,
                "Broker queue definitely refused the frozen reply: " + Bound(ex.Message),
                exhausted ? null : UtcNow().AddSeconds(_outboundSettings.RetryDelaySeconds), CancellationToken.None);
            return;
        }
        catch (MessagingMessageTooLargeException ex)
        {
            await FinishAttemptAsync(delivery, ChannelOutboundDeliveryState.Failed,
                "Broker size limit definitely refused the frozen reply: " + Bound(ex.Message), null, CancellationToken.None);
            return;
        }
        catch (Exception ex) when (ex is LeaseChangedException || _store.IsConcurrencyConflict(ex)) { throw; }
        catch (Exception ex)
        {
            await FinishAttemptAsync(delivery, ChannelOutboundDeliveryState.PublishUncertain,
                "Broker acceptance unknown: " + Bound(ex.Message), null, CancellationToken.None);
            return;
        }

        // Acceptance and every linked source outcome are one fenced commit. Projections
        // are repaired independently and can never reclassify an accepted publication.
        await using var transaction = await _work.BeginAsync(ct, joinExisting: false);
        var current = await _store.LockPublicationAsync(delivery.Id, ct);
        if (current.Version != delivery.Version || current.LeaseOwner != _owner
            || current.LeaseUntil is null || current.LeaseUntil <= UtcNow()
            || current.State != ChannelOutboundDeliveryState.Publishing)
            return;
        delivery.State = ChannelOutboundDeliveryState.Published;
        delivery.PublishedAt = UtcNow();
        delivery.Version++;
        var rows = await _store.ReadMembersAsync(delivery.Id, ct);
        foreach (var row in rows) row.ChannelReplySettledAt = delivery.PublishedAt;
        await _work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        if (ProbeBarrierAsync is { } publishedBarrier)
            await publishedBarrier("published-committed", delivery.Id, ct);
    }

    private async Task FinishAttemptAsync(ChannelOutboundDelivery delivery, ChannelOutboundDeliveryState state,
        string reason, DateTime? due, CancellationToken ct)
    {
        if (state is ChannelOutboundDeliveryState.Failed or ChannelOutboundDeliveryState.PublishUncertain)
        {
            await _failures.RecordDeliveryAsync(delivery, state, reason, ct);
            return;
        }
        var now = UtcNow();
        await _store.RetryPublicationAsync(delivery, _owner, now, state, Bound(reason), due, ct);
    }

    private int PreparationAttemptLimit => _outboundSettings.UnifiedRecoveryEnabled ? _outboundSettings.PreparationAttemptLimit : 3;
    private int RetryDelaySeconds => _outboundSettings.UnifiedRecoveryEnabled ? _outboundSettings.RetryDelaySeconds : 30;

    private async Task<bool> RevalidateAsync(ChannelOutboundDelivery delivery,
        bool beforePublish, CancellationToken ct)
    {
        var channel = await _store.FindChannelAsync(delivery.ChannelId, ct);
        if (channel is null || !channel.Enabled || channel.AgentId != delivery.InboundAgentId)
        {
            delivery.State = ChannelOutboundDeliveryState.Held;
            delivery.FailureReason = "Channel was disabled or rebound before outbound publication.";
            delivery.Version++;
            await _work.SaveAsync(ct);
            return false;
        }
        var project = await _store.FindProjectAsync(channel.AgentId, ct);
        if (project != delivery.ProjectId)
        {
            delivery.State = ChannelOutboundDeliveryState.Held;
            delivery.FailureReason = "Channel project binding changed before outbound publication.";
            delivery.Version++;
            await _work.SaveAsync(ct);
            return false;
        }
        if (delivery.ProfileName.Length > 0
            && (channel.OutboundAgentProfile != delivery.ProfileName
                || !_outboundSettings.Profiles.TryGetValue(delivery.ProfileName, out var activeProfile)
                || activeProfile.AgentId != delivery.ConverterAgentId
                || activeProfile.ProjectId != delivery.ProjectId)
            && delivery.ConversionOutcome != "Revoked")
        {
            delivery.OutputPath = null;
            delivery.OutputSha256 = null;
            delivery.ConversionOutcome = "Revoked";
            var captured = delivery.State == ChannelOutboundDeliveryState.Captured;
            if (!captured) delivery.State = ChannelOutboundDeliveryState.Ready;
            delivery.Version++;
            await _work.SaveAsync(ct);
            return captured;
        }
        return true;
    }

    private async Task StampCompleteSourceAsync(ChannelOutboundDelivery delivery,
        ChannelReply reply, CancellationToken ct)
    {
        if (delivery.SourceTaskId is not Guid id)
            return;
        var task = await _store.FindTaskAsync(id, true, ct);
        if (task?.DeliverableBundleDir is not { } dir)
            return;
        var manifestPath = Path.Combine(dir, DeliverableBundleService.SourceManifestName);
        if (!File.Exists(manifestPath))
            return;
        SourceManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<SourceManifest>(
                await File.ReadAllTextAsync(manifestPath, ct), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return;
        }
        if (manifest?.Complete != true)
            return;
        if (HasCompleteSourceAttachments(task, manifest, reply.Attachments))
            task.DeliverableDeliveredAt = delivery.PublishedAt;
    }

    internal static bool HasCompleteSourceAttachments(AgentTask task,
        SourceManifest manifest,
        IReadOnlyList<OutboundAttachment> attachments)
    {
        var files = DeliverableBundleService.ListAttachableFiles(task);
        if (manifest.Sources is null || files.Count != manifest.Sources.Select(s => s.StoredFile)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count())
            return false;
        if (!manifest.Sources.All(source => files.Any(path => string.Equals(
                Path.GetFileName(path), source.StoredFile, StringComparison.OrdinalIgnoreCase))))
            return false;
        return task.DeliverableBundleDir is { } directory
            && HasCompleteFrozenSourceAttachments(directory, manifest, attachments);
    }

    internal static bool HasCompleteFrozenSourceAttachments(string directory,
        SourceManifest manifest, IReadOnlyList<OutboundAttachment> attachments)
    {
        if (manifest.Version != 1 || !manifest.Complete || manifest.Sources is not { Count: > 0 and <= 256 }
            || manifest.Sources.Any(s => !DeliverableBundleService.IsSafeStoredSourceName(s.StoredFile)))
            return false;
        const long maxSourceBytes = 64L * 1024 * 1024;
        long sourceBytes = 0;
        foreach (var source in manifest.Sources)
        {
            if (source.Length < 0 || source.Length > maxSourceBytes - sourceBytes)
                return false;
            sourceBytes += source.Length;
        }
        var required = manifest.Sources.Select(s => s.StoredFile)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var files = required.Select(name => Path.Combine(directory, name)).ToArray();
        foreach (var source in manifest.Sources)
        {
            var file = files.SingleOrDefault(path =>
                string.Equals(Path.GetFileName(path), source.StoredFile, StringComparison.OrdinalIgnoreCase));
            var attached = attachments.Where(a => a.Source is not null && a.Content is not null
                && string.Equals(a.Source, file, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (file is null || attached.Length != 1)
                return false;
            var content = attached[0].Content!;
            if (source.ZipEntry is null)
            {
                if (content.LongLength != source.Length || !MatchesHash(content, source.Sha256))
                    return false;
                continue;
            }
            try
            {
                using var archive = new ZipArchive(new MemoryStream(content, writable: false),
                    ZipArchiveMode.Read);
                var entries = archive.Entries.Where(entry =>
                    string.Equals(entry.FullName, source.ZipEntry, StringComparison.Ordinal))
                    .Take(2).ToArray();
                if (entries.Length != 1 || entries[0].Length != source.Length)
                    return false;
                using var stream = entries[0].Open();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long length = 0;
                int read;
                while ((read = stream.Read(buffer)) > 0)
                {
                    if (read > source.Length - length)
                        return false;
                    hash.AppendData(buffer, 0, read);
                    length += read;
                }
                if (length != source.Length || !string.Equals(
                        Convert.ToHexString(hash.GetHashAndReset()), source.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return false;
            }
        }
        return true;
    }

    private static bool MatchesHash(byte[] content, string expected) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(content)), expected,
            StringComparison.OrdinalIgnoreCase);

    private static void Fallback(ChannelOutboundDelivery delivery, string reason)
    {
        delivery.State = ChannelOutboundDeliveryState.Ready;
        delivery.OutputPath = null;
        delivery.OutputSha256 = null;
        delivery.ConversionOutcome = "Fallback";
        delivery.FailureReason = Bound(reason);
        delivery.Version++;
    }

    private static string Bound(string value) => value.Length <= 500 ? value : value[..500];
    private DateTime UtcNow() => _clock.GetUtcNow().UtcDateTime;
}

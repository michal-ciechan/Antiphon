using System.Runtime.CompilerServices;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0514: shared remote-control policy, maintenance reservation, idle-gated dismissal and
/// modal-episode persistence. Callers that already hold the per-session queue lock use the
/// UnderLock methods and must not re-enter <see cref="SessionMessageQueueService.GetLock"/>.
/// CARD-1729 Phase 9: each operation resolves <see cref="IRemoteControlRecoveryStore"/> and <see cref="IUnitOfWork"/>
/// from its own scope, as it resolved the context; tracked rows and save points are unchanged.
/// </summary>
public sealed class RemoteControlRecoveryService
{
    public const string EpisodeReasonPrefix = "rc-modal:";
    public const string EscPayload = "\u001b";
    public static readonly TimeSpan MenuSettleDelay = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan MenuDismissBudget = TimeSpan.FromSeconds(3);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SessionMessageQueueService _queue;
    private readonly ISessionRunnerClient _runner;
    private readonly IRcBridgeProbe? _probe;
    private readonly AgentSessionRuntime _runtime;
    private readonly ILaunchOwnership _launchOwnership;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly SupervisionSettings _settings;
    private readonly ILogger<RemoteControlRecoveryService> _logger;

    public RemoteControlRecoveryService(
        IServiceScopeFactory scopeFactory,
        SessionMessageQueueService queue,
        ISessionRunnerClient runner,
        AgentSessionRuntime runtime,
        ILaunchOwnership launchOwnership,
        IEventBus eventBus,
        TimeProvider timeProvider,
        IOptions<SupervisionSettings> settings,
        ILogger<RemoteControlRecoveryService> logger,
        IRcBridgeProbe? probe = null)
    {
        _scopeFactory = scopeFactory;
        _queue = queue;
        _runner = runner;
        _runtime = runtime;
        _launchOwnership = launchOwnership;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _settings = settings.Value;
        _logger = logger;
        _probe = probe;
    }

    /// <summary>
    /// Test seam: named persist point before SaveChanges. Return true to abort the persist.
    /// Production never sets this.
    /// </summary>
    public Func<string, Task<bool>>? BeforePersist { get; set; }

    /// <summary>Test seam: held during runner I/O after intent is committed. Production never sets this.</summary>
    public Func<Task>? HoldDuringIo { get; set; }

    public static string EpisodeReason(Guid episodeId) => $"{EpisodeReasonPrefix}{episodeId:D}";

    public static bool TryParseEpisodeReason(string? failureReason, out Guid episodeId)
    {
        episodeId = default;
        if (string.IsNullOrEmpty(failureReason) || !failureReason.StartsWith(EpisodeReasonPrefix, StringComparison.Ordinal))
            return false;
        return Guid.TryParse(failureReason[EpisodeReasonPrefix.Length..], out episodeId);
    }

    public async Task<bool> HasConditionalInputCapabilityAsync(CancellationToken ct)
    {
        try
        {
            var caps = await _runner.GetCapabilitiesAsync(ct);
            return caps?.Features is { } features
                && features.Contains(RunnerCapabilityFeatures.ConditionalMaintenanceInputV1, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Conditional-input capability probe failed");
            return false;
        }
    }

    public RemoteControlBridgeState ProbeBridge(int? pid)
    {
        if (_probe is null || pid is null)
            return RemoteControlBridgeState.Unknown;
        try
        {
            return RemoteControlBridgeClassifier.Classify(_probe.Probe(pid.Value), pid, probeFailed: false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "RC bridge probe failed for pid {Pid}", pid);
            return RemoteControlBridgeClassifier.Classify(null, pid, probeFailed: true);
        }
    }

    public async Task<RemoteControlScreenObservation> ObserveAsync(Guid sessionId, DateTime expectedGeneration, CancellationToken ct)
    {
        var snapshot = await TryReadSnapshotAsync(sessionId, ct);
        if (snapshot is null)
        {
            return new RemoteControlScreenObservation(
                RemoteControlMenuScreen.Classify(null),
                null,
                false,
                0,
                "read-failure");
        }

        var proven = SessionGeneration.Equal(snapshot.AcceptedStartedAt, expectedGeneration);
        var reason = snapshot.AcceptedStartedAt is null
            ? "ObservationGenerationUnproven"
            : proven
                ? null
                : "generation-mismatch";
        return new RemoteControlScreenObservation(
            RemoteControlMenuScreen.Classify(snapshot.RenderedScreen),
            snapshot.AcceptedStartedAt,
            proven,
            snapshot.LastSequence,
            reason);
    }

    private async Task<SessionRunnerSnapshotDto?> TryReadSnapshotAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var seconds = Math.Max(1, _settings.RcModalWatch.SnapshotTimeoutSeconds);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            return await _runner.GetScreenSnapshotAsync(sessionId, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<bool> HasOpenModalBarrierAsync(Guid sessionId, DateTime generation, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRemoteControlRecoveryStore>();
        return await store.HasOpenEpisodeAsync(sessionId, SessionGeneration.Normalize(generation), ct);
    }

    public async Task CloseGenerationEndedAsync(Guid sessionId, DateTime oldGeneration, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRemoteControlRecoveryStore>();
        var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var normalized = SessionGeneration.Normalize(oldGeneration);
        var open = await store.ListOpenEpisodesAsync(sessionId, normalized, ct);
        if (open.Count == 0)
            return;
        var now = UtcNow();
        foreach (var episode in open)
        {
            episode.ResolvedAt = now;
            episode.Resolution = RemoteControlEpisodeResolution.GenerationEnded;
            episode.LastTransition = nameof(RemoteControlEpisodeResolution.GenerationEnded);
        }

        await work.SaveAsync(ct);
    }

    public async Task ReconcileLegacyRemoteControlRowsAsync(CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRemoteControlRecoveryStore>();
        var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var unresolved = await store.ListUnclassifiedOpenMessagesAsync(ct);
        var now = UtcNow();
        var changed = 0;
        foreach (var row in unresolved)
        {
            if (!IsExactRemoteControlToken(row.Body))
                continue;
            row.MaintenanceKind = RemoteControlMaintenanceKind.LegacyUnclassified;
            row.MaintenanceEvidence = "legacy-unclassified";
            row.MaintenanceResultAt = now;
            changed++;
        }

        if (changed > 0)
            await work.SaveAsync(ct);
    }

    public static bool IsExactRemoteControlToken(string body)
    {
        var trimmed = body.AsSpan().Trim();
        if (trimmed.IsEmpty)
            return false;
        var end = 0;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]))
            end++;
        return trimmed[..end].Equals("/remote-control", StringComparison.Ordinal);
    }

    public async Task<Guid?> TryReserveAutomaticArmAsync(
        Guid sessionId,
        DateTime acceptedGeneration,
        QueuedMessageOrigin origin,
        CancellationToken ct)
    {
        if (origin is not (QueuedMessageOrigin.System or QueuedMessageOrigin.Supervision))
            throw new ArgumentOutOfRangeException(nameof(origin), origin, "Automatic RC must keep System or Supervision origin.");

        var generation = SessionGeneration.Normalize(acceptedGeneration);
        var sem = _queue.GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            return await ReserveAutomaticArmUnderLockAsync(sessionId, generation, origin, ct);
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<Guid?> ReserveAutomaticArmUnderLockAsync(
        Guid sessionId,
        DateTime generation,
        QueuedMessageOrigin origin,
        CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRemoteControlRecoveryStore>();
        var normalized = SessionGeneration.Normalize(generation);

        if (await store.HasUnconfirmedArmAsync(sessionId, normalized, ct))
            return null;

        var existing = await store.FindActiveSlotAsync(sessionId, ct);
        if (existing is not null)
            return existing.Id;

        if (await BeforePersistInvoke("reservation", ct))
            return null;

        var now = UtcNow();
        var nextSequence = await store.ReadMaxQueueSequenceAsync(sessionId, ct) ?? 0;
        var row = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Body = "/remote-control",
            Status = QueuedMessageStatus.Pending,
            Sequence = nextSequence + 1,
            Origin = origin,
            CreatedAt = now,
            MaintenanceKind = RemoteControlMaintenanceKind.AutomaticArm,
            MaintenanceAcceptedStartedAt = normalized,
            MaintenanceResult = RemoteControlArmResult.Requested,
            MaintenanceResultAt = now,
            MaintenanceSlotActive = true,
        };
        if (!await store.TryAddReservationAsync(row, ct))
        {
            var raced = await store.FindActiveSlotIdAsync(sessionId, ct);
            return raced == Guid.Empty ? null : raced;
        }

        return row.Id;
    }

    public async Task<RemoteControlArmResult> ExecuteAutomaticArmUnderLockAsync(
        Guid sessionId, Guid requestId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = Resolve(scope);
        var row = await db.Store.FindQueuedMessageAsync(requestId, ct);
        if (row is null || row.AgentSessionId != sessionId)
            return RemoteControlArmResult.WithheldUnknown;

        var session = await db.Store.ReadSessionAsync(sessionId, ct);
        if (session is null)
            return await FinishArmAsync(db, row, RemoteControlArmResult.WithheldUnknown, "missing-session", ct);

        if (!RemoteControlPolicy.Permits(session.AgentKind))
            return await FinishArmAsync(db, row, RemoteControlArmResult.WithheldCapability, "kind-not-capable", ct);

        var currentGeneration = SessionGeneration.Normalize(session.StartedAt);
        if (row.MaintenanceAcceptedStartedAt is not { } stamped
            || !SessionGeneration.Equal(stamped, currentGeneration))
            return await FinishArmAsync(db, row, RemoteControlArmResult.SupersededGeneration, "generation-mismatch", ct);

        if (session.Status == SessionStatus.Stopping)
            return await FinishArmAsync(db, row, RemoteControlArmResult.WithheldStopping, "stopping", ct);

        if (row.Origin == QueuedMessageOrigin.Supervision && _launchOwnership.Owns(sessionId))
            return await FinishArmAsync(db, row, RemoteControlArmResult.WithheldLaunchOwner, "launch-owner", ct, closeSlot: false);

        if (!await HasConditionalInputCapabilityAsync(ct))
            return await FinishArmAsync(db, row, RemoteControlArmResult.WithheldTransport, "conditional-input-unsupported", ct);

        var pid = TryPid(sessionId);
        var bridge = ProbeBridge(pid);
        if (bridge == RemoteControlBridgeState.Armed)
            return await FinishArmAsync(db, row, RemoteControlArmResult.SuppressedAlreadyArmed, "already-armed", ct);
        if (bridge == RemoteControlBridgeState.Unknown)
            return await FinishArmAsync(db, row, RemoteControlArmResult.WithheldUnknown, "probe-unknown", ct);

        var observation = await ObserveAsync(sessionId, currentGeneration, ct);
        if (observation.Menu.IsPresent)
            return await FinishArmAsync(db, row, RemoteControlArmResult.WithheldMenuPresent, "menu-present", ct);

        await _runtime.CatchUpTranscriptAsync(sessionId, ct);
        if (await db.Store.IsWorkingAsync(sessionId, WorkingReadCaller(), ct))
            return await FinishArmAsync(db, row, RemoteControlArmResult.WithheldNotIdle, "not-idle", ct, closeSlot: false);

        if (await BeforePersistInvoke("submission-started", ct))
            return RemoteControlArmResult.Requested;

        row.MaintenanceResult = RemoteControlArmResult.SubmissionStarted;
        row.MaintenanceResultAt = UtcNow();
        row.SubmissionStartedAt = UtcNow();
        await db.Work.SaveAsync(ct);

        if (HoldDuringIo is not null)
            await HoldDuringIo();

        var custody = await _runtime.ObserveDialogAsync(sessionId, ct);
        if (ProviderDialogObservationService.Refusal(custody, sessionId, currentGeneration) is { } refusal)
            return await FinishArmAsync(db, row, MapWriteOutcome(refusal), refusal, ct);

        var sequence = observation.LastSequence;
        var bodyWrite = await SendGuardedAsync(
            sessionId, currentGeneration, sequence, "/remote-control", ct, custody);
        if (bodyWrite.Outcome != ConditionalInputOutcomes.Written)
            return await FinishArmAsync(db, row, MapWriteOutcome(bodyWrite.Outcome), bodyWrite.Outcome, ct, unconfirmed: bodyWrite.Outcome == ConditionalInputOutcomes.Unknown);

        // One successful body write advances input revision exactly once. Only output may change
        // while waiting for its composer frame; any intervening input ends this arm's authority.
        var enterWrite = await WaitComposerAndSubmitArmAsync(db, sessionId, currentGeneration,
            custody! with { InputRevision = custody!.InputRevision + 1 }, ct);
        if (enterWrite.Outcome != ConditionalInputOutcomes.Written)
            return await FinishArmAsync(db, row, MapWriteOutcome(enterWrite.Outcome), enterWrite.Outcome, ct, unconfirmed: enterWrite.Outcome == ConditionalInputOutcomes.Unknown);

        // The child writes its bridge state AFTER it processes the submitting Enter, so a single
        // probe taken the instant the write returns races the child and reports unarmed every time
        // against a real one. Poll for the unarmed-to-armed transition inside the same evidence
        // budget the composer wait uses; a deadline still means ArmUnconfirmed, never assumed armed.
        if (await WaitArmedAsync(sessionId, ct))
            return await FinishArmAsync(db, row, RemoteControlArmResult.ArmedObserved, "armed-observed", ct);

        return await FinishArmAsync(db, row, RemoteControlArmResult.ArmUnconfirmed, "arm-unconfirmed", ct, unconfirmed: true);
    }

    public async Task<RemoteControlModalEpisode?> DetectAsync(
        Guid sessionId, DateTime generation, RemoteControlScreenObservation observation, Guid? relatedQueueId, CancellationToken ct)
    {
        if (!observation.GenerationProven)
            return null;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = Resolve(scope);
        var normalized = SessionGeneration.Normalize(generation);
        var existing = await db.Store.FindOpenEpisodeAsync(sessionId, normalized, ct);
        var now = SessionGeneration.Normalize(UtcNow());
        if (existing is not null)
        {
            if (!observation.Menu.IsPresent && !observation.Menu.HasRemnant)
                return existing;
            existing.LastObservedAt = now;
            existing.AfterOutputSequence = observation.LastSequence;
            if (relatedQueueId is not null && existing.RelatedMaintenanceQueueId is null)
                existing.RelatedMaintenanceQueueId = relatedQueueId;
            await db.Work.SaveAsync(ct);
            return existing;
        }

        if (!observation.Menu.IsPresent)
            return null;

        if (await BeforePersistInvoke("detection", ct))
            return null;

        var session = await db.Store.ReadSessionAsync(sessionId, ct);
        var channelBound = session is not null && await db.Store.IsChannelBoundAsync(session.Id, ct);
        var episode = new RemoteControlModalEpisode
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            AcceptedStartedAt = normalized,
            FirstObservedAt = now,
            LastObservedAt = now,
            ChildPid = TryPid(sessionId),
            BeforeOutputSequence = observation.LastSequence,
            AfterOutputSequence = observation.LastSequence,
            RelatedMaintenanceQueueId = relatedQueueId,
            ChannelBound = channelBound,
            LastTransition = nameof(AgentIncidentKind.RemoteControlModalDetected),
            DismissalResult = RemoteControlDismissalResult.DetectionOnly,
        };
        if (!await db.Store.TryAddEpisodeAsync(episode, ct))
            return await db.Store.FindOpenEpisodeAsync(sessionId, normalized, ct);

        await RecordEpisodeIncidentAsync(
            db, sessionId, episode, AgentIncidentKind.RemoteControlModalDetected,
            channelBound ? AlertSeverity.Critical : AlertSeverity.Warning,
            "Remote Control menu blocks input",
            ct);
        return episode;
    }

    public async Task<RemoteControlDismissalResult> TryDismissIdleUnderLockAsync(
        Guid sessionId, Guid episodeId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = Resolve(scope);
        var episode = await db.Store.FindEpisodeAsync(episodeId, ct);
        if (episode is null || episode.ResolvedAt is not null)
            return RemoteControlDismissalResult.ObservedClear;
        // An Esc may already have been sent in this episode (CARD-0528). It is never repeated, and
        // its stored result is kept, but a screen now seen to be clear still resolves the episode.
        var escRecorded = episode.DismissalIntentAt is not null;
        var storedResult = episode.DismissalResult ?? RemoteControlDismissalResult.EscSentUnverified;

        async Task<RemoteControlDismissalResult> WithholdAsync(RemoteControlDismissalResult withheld)
        {
            if (!escRecorded)
                episode.DismissalResult = withheld;
            await db.Work.SaveAsync(ct);
            return escRecorded ? storedResult : withheld;
        }

        await _runtime.CatchUpTranscriptAsync(sessionId, ct);
        var working = await db.Store.IsWorkingAsync(sessionId, WorkingReadCaller(), ct);
        episode.TranscriptWorking = working;
        var bound = _runtime.TryGetLiveMetadata(sessionId, out var meta) && meta.TranscriptBound == true;
        if (!bound)
        {
            return await WithholdAsync(RemoteControlDismissalResult.WithheldUnboundTranscript);
        }

        if (working)
        {
            return await WithholdAsync(RemoteControlDismissalResult.WithheldWorking);
        }

        var observation = await ObserveAsync(sessionId, episode.AcceptedStartedAt, ct);
        if (!observation.GenerationProven)
        {
            return await WithholdAsync(RemoteControlDismissalResult.WithheldUnprovenGeneration);
        }

        if (observation.Menu.HasRemnant && !observation.Menu.IsPresent)
        {
            return await WithholdAsync(RemoteControlDismissalResult.WithheldPartialScreen);
        }

        if (!observation.Menu.IsPresent)
        {
            episode.ResolvedAt = UtcNow();
            episode.Resolution = RemoteControlEpisodeResolution.ObservedClear;
            episode.DismissalResult = RemoteControlDismissalResult.ObservedClear;
            episode.LastTransition = nameof(RemoteControlEpisodeResolution.ObservedClear);
            await db.Work.SaveAsync(ct);
            return RemoteControlDismissalResult.ObservedClear;
        }

        if (escRecorded)
            return storedResult;

        if (!await HasConditionalInputCapabilityAsync(ct))
        {
            episode.DismissalResult = RemoteControlDismissalResult.WithheldUnsupportedTransport;
            await db.Work.SaveAsync(ct);
            return RemoteControlDismissalResult.WithheldUnsupportedTransport;
        }

        if (await BeforePersistInvoke("esc-intent", ct))
            return RemoteControlDismissalResult.DetectionOnly;

        episode.DismissalIntentAt = UtcNow();
        episode.DismissalResult = RemoteControlDismissalResult.EscSentUnverified;
        await db.Work.SaveAsync(ct);

        if (HoldDuringIo is not null)
            await HoldDuringIo();

        var write = await SendGuardedAsync(
            sessionId, episode.AcceptedStartedAt, observation.LastSequence, EscPayload, ct);
        if (write.Outcome != ConditionalInputOutcomes.Written)
        {
            if (write.Outcome is ConditionalInputOutcomes.StaleObservation or ConditionalInputOutcomes.GenerationMismatch)
            {
                episode.DismissalIntentAt = null;
                episode.DismissalResult = write.Outcome == ConditionalInputOutcomes.GenerationMismatch
                    ? RemoteControlDismissalResult.GenerationMismatch
                    : RemoteControlDismissalResult.WithheldStaleSnapshot;
                await db.Work.SaveAsync(ct);
                return episode.DismissalResult.Value;
            }

            episode.DismissalSentAt = UtcNow();
            episode.Resolution = RemoteControlEpisodeResolution.DismissUnverified;
            await db.Work.SaveAsync(ct);
            return RemoteControlDismissalResult.EscSentUnverified;
        }

        episode.DismissalSentAt = UtcNow();
        await db.Work.SaveAsync(ct);

        var budget = UtcNow() + MenuDismissBudget;
        RemoteControlScreenObservation? firstClear = null;
        while (UtcNow() < budget)
        {
            await Task.Delay(MenuSettleDelay, _timeProvider, ct);
            RemoteControlScreenObservation post;
            try
            {
                post = await ObserveAsync(sessionId, episode.AcceptedStartedAt, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                episode.DismissalResult = RemoteControlDismissalResult.EscSentUnverified;
                episode.Resolution = RemoteControlEpisodeResolution.DismissUnverified;
                await db.Work.SaveAsync(ct);
                return RemoteControlDismissalResult.EscSentUnverified;
            }

            if (!post.GenerationProven)
            {
                if (post.Reason == "read-failure")
                {
                    episode.DismissalResult = RemoteControlDismissalResult.EscSentUnverified;
                    episode.Resolution = RemoteControlEpisodeResolution.DismissUnverified;
                    await db.Work.SaveAsync(ct);
                    return RemoteControlDismissalResult.EscSentUnverified;
                }

                episode.DismissalResult = RemoteControlDismissalResult.GenerationMismatch;
                await db.Work.SaveAsync(ct);
                return RemoteControlDismissalResult.GenerationMismatch;
            }

            if (!post.Menu.IsClear)
            {
                firstClear = null;
                if (UtcNow() >= budget)
                    break;
                continue;
            }

            if (firstClear is null)
            {
                firstClear = post;
                continue;
            }

            episode.DismissalVerifiedAt = UtcNow();
            episode.DismissalResult = RemoteControlDismissalResult.DismissedVerified;
            episode.ResolvedAt = episode.DismissalVerifiedAt;
            episode.Resolution = RemoteControlEpisodeResolution.DismissedVerified;
            episode.AfterOutputSequence = post.LastSequence;
            episode.LastTransition = nameof(RemoteControlEpisodeResolution.DismissedVerified);
            await db.Work.SaveAsync(ct);
            await RecordEpisodeIncidentAsync(
                db, sessionId, episode, AgentIncidentKind.RemoteControlModalDismissed,
                AlertSeverity.Info, "Remote Control menu dismissed after verified idle Esc", ct);
            return RemoteControlDismissalResult.DismissedVerified;
        }

        episode.DismissalResult = RemoteControlDismissalResult.EscSentUnverified;
        episode.Resolution = RemoteControlEpisodeResolution.DismissUnverified;
        await db.Work.SaveAsync(ct);
        return RemoteControlDismissalResult.EscSentUnverified;
    }

    private async Task<RunnerConditionalInputResult> WaitComposerAndSubmitArmAsync(
        RecoveryScope db, Guid sessionId, DateTime generation, ProviderDialogObservation custody,
        CancellationToken ct)
    {
        var deadline = UtcNow() + TimeSpan.FromSeconds(Math.Max(1, _settings.DeliveryVerification.EvidenceTimeoutSeconds));
        var last = new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.ObservationUnknown);
        while (UtcNow() < deadline)
        {
            var dialog = await _runtime.ObserveDialogAsync(sessionId, ct);
            if (dialog is null || !dialog.InputHistoryKnown
                || dialog.RuntimeEpoch != custody.RuntimeEpoch || dialog.InputRevision != custody.InputRevision)
                return new(sessionId, ConditionalInputOutcomes.ObservationUnknown);
            if (!SessionGeneration.Equal(dialog.AcceptedStartedAt, generation))
                return new(sessionId, ConditionalInputOutcomes.GenerationMismatch);
            if (dialog.State == ProviderDialogState.Blocked)
                return new(sessionId, ConditionalInputOutcomes.ModalBlocked);

            // Composer proof and the Enter fence must describe the same runner frame.
            // A later redraw is then a zero-byte stale refusal, never an unreadable frame
            // accidentally accepted as the composer evidence's output sequence.
            var snap = await TryReadSnapshotAsync(sessionId, ct);
            if (snap is null || !SessionGeneration.Equal(snap.AcceptedStartedAt, generation))
                return new(sessionId, ConditionalInputOutcomes.ObservationUnknown);
            var current = ClaudeDialogObservation.Observe(snap.RenderedScreen);
            if (current.AllowsRemoteControlSubmit
                && ClaudeScreen.TryReadComposer(snap.RenderedScreen, out var composer)
                && composer == "/remote-control")
            {
                await _runtime.CatchUpTranscriptAsync(sessionId, ct);
                if (await db.Store.IsWorkingAsync(sessionId, WorkingReadCaller(), ct))
                    return new(sessionId, ConditionalInputOutcomes.ObservationUnknown);

                last = await SendGuardedAsync(sessionId, generation, snap.LastSequence, "\r", ct, custody);
                // StaleObservation guarantees ZERO backend bytes. Refresh only the output fence,
                // within the original composer-evidence budget. Written/Unknown and every other
                // result are terminal: never replay a possibly submitted RC command.
                if (last.Outcome != ConditionalInputOutcomes.StaleObservation)
                    return last;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), _timeProvider, ct);
        }

        return last;
    }

    private async Task<bool> WaitArmedAsync(Guid sessionId, CancellationToken ct)
    {
        var deadline = UtcNow() + TimeSpan.FromSeconds(Math.Max(1, _settings.DeliveryVerification.EvidenceTimeoutSeconds));
        while (true)
        {
            if (ProbeBridge(TryPid(sessionId)) == RemoteControlBridgeState.Armed)
                return true;
            if (UtcNow() >= deadline)
                return false;
            await Task.Delay(TimeSpan.FromMilliseconds(100), _timeProvider, ct);
        }
    }

    private async Task<RunnerConditionalInputResult> SendGuardedAsync(
        Guid sessionId, DateTime generation, long sequence, string input, CancellationToken ct,
        ProviderDialogObservation? custody = null)
    {
        try
        {
            return await _runtime.SendConditionalInputAsync(
                sessionId,
                new RunnerConditionalInputRequest(generation, sequence, input,
                    ExpectedInputRevision: custody?.InputRevision, ExpectedRuntimeEpoch: custody?.RuntimeEpoch,
                    DialogIntent: input == "\u001b" ? ClaudeDialogInputIntent.RemoteControlDismiss : ClaudeDialogInputIntent.None),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Conditional RC write failed for session {SessionId}", sessionId);
            return new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unknown, generation, sequence);
        }
    }

    private static RemoteControlArmResult MapWriteOutcome(string outcome) =>
        outcome switch
        {
            ConditionalInputOutcomes.GenerationMismatch => RemoteControlArmResult.SupersededGeneration,
            ConditionalInputOutcomes.Unsupported => RemoteControlArmResult.WithheldTransport,
            ConditionalInputOutcomes.StaleObservation => RemoteControlArmResult.ArmUnconfirmed,
            ConditionalInputOutcomes.Missing or ConditionalInputOutcomes.Exited => RemoteControlArmResult.WithheldUnknown,
            ConditionalInputOutcomes.Unknown => RemoteControlArmResult.ArmUnconfirmed,
            _ => RemoteControlArmResult.ArmUnconfirmed,
        };

    private async Task<RemoteControlArmResult> FinishArmAsync(
        RecoveryScope db,
        SessionQueuedMessage row,
        RemoteControlArmResult result,
        string evidence,
        CancellationToken ct,
        bool unconfirmed = false,
        bool closeSlot = true)
    {
        if (await BeforePersistInvoke("arm-result", ct))
            return row.MaintenanceResult ?? RemoteControlArmResult.Requested;

        row.MaintenanceResult = unconfirmed ? RemoteControlArmResult.ArmUnconfirmed : result;
        row.MaintenanceResultAt = UtcNow();
        row.MaintenanceEvidence = Truncate(evidence, 500);
        if (closeSlot)
            row.MaintenanceSlotActive = false;
        if (row.MaintenanceResult is RemoteControlArmResult.ArmedObserved
            or RemoteControlArmResult.SuppressedAlreadyArmed
            or RemoteControlArmResult.SupersededGeneration
            or RemoteControlArmResult.WithheldUnknown
            or RemoteControlArmResult.WithheldMenuPresent
            or RemoteControlArmResult.WithheldCapability
            or RemoteControlArmResult.WithheldTransport
            or RemoteControlArmResult.ArmUnconfirmed)
        {
            row.Status = QueuedMessageStatus.Sent;
            row.SentAt ??= UtcNow();
        }

        await db.Work.SaveAsync(ct);
        return row.MaintenanceResult ?? result;
    }

    private async Task RecordEpisodeIncidentAsync(
        RecoveryScope db,
        Guid sessionId,
        RemoteControlModalEpisode episode,
        AgentIncidentKind kind,
        AlertSeverity severity,
        string message,
        CancellationToken ct)
    {
        var agentId = await db.Store.FindPersistentAgentIdAsync(sessionId, ct);
        var recorder = _scopeFactory.CreateScope().ServiceProvider.GetService<IAgentIncidentRecorder>();
        if (recorder is not null)
        {
            await recorder.RecordIncidentAsync(
                agentId, sessionId, kind, severity, message,
                failureReason: EpisodeReason(episode.Id), raiseAlert: severity >= AlertSeverity.Warning, ct: ct);
        }
        else
        {
            db.Store.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agentId,
                SessionId = sessionId,
                Kind = kind,
                Severity = severity,
                Message = message,
                FailureReason = EpisodeReason(episode.Id),
                CreatedAt = UtcNow(),
            });
            await db.Work.SaveAsync(ct);
        }

        episode.LastIncidentAt = UtcNow();
        await db.Work.SaveAsync(ct);
        if (agentId is Guid id)
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(id), ct);
    }

    /// <summary>The store and unit of work one operation resolves from its own scope (its context before CARD-1729).</summary>
    private sealed record RecoveryScope(IRemoteControlRecoveryStore Store, IUnitOfWork Work);

    private static RecoveryScope Resolve(AsyncServiceScope scope) => new(
        scope.ServiceProvider.GetRequiredService<IRemoteControlRecoveryStore>(),
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>());

    /// <summary>
    /// The working read's diagnostics tag: the same <c>file.member</c> suffix the static
    /// <c>SessionMessageQueueService.IsWorkingAsync</c> took from the calling member of this file.
    /// </summary>
    private static string WorkingReadCaller(
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        SessionMessageQueueService.FallbackCaller(callerFile, callerMember);

    private int? TryPid(Guid sessionId)
    {
        try
        {
            if (_runtime.TryGetLiveMetadata(sessionId, out _))
            {
                var dto = _runner.GetAsync(sessionId, CancellationToken.None).GetAwaiter().GetResult();
                return dto.Pid;
            }
        }
        catch
        {
            // Probe absence is Unknown, never Unarmed.
        }

        return null;
    }

    private async Task<bool> BeforePersistInvoke(string name, CancellationToken ct)
    {
        if (BeforePersist is null)
            return false;
        var abort = await BeforePersist(name);
        ct.ThrowIfCancellationRequested();
        return abort;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;
}

public sealed record RemoteControlScreenObservation(
    RemoteControlMenuScreen.Classification Menu,
    DateTime? ObservedGeneration,
    bool GenerationProven,
    long LastSequence,
    string? Reason);

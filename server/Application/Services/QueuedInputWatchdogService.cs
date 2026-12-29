using System.Runtime.CompilerServices;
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
/// CARD-0292 S4: the swallowed-input watchdog. Once a minute (from
/// <c>AgentSupervisorHostedService</c>, the CARD-0067 global-sweep precedent), for every live
/// session whose LATEST <see cref="TranscriptKinds.QueueEnqueue"/> row has no later conversion —
/// no <c>UserPrompt</c>, <c>QueuedUserPrompt</c>, <c>QueueDequeue</c> or <c>QueueRemove</c> above
/// it — while the session reads idle and the enqueue is older than
/// <see cref="QueuedInputWatchSettings.StuckMinutes"/>: raise
/// <see cref="AgentIncidentKind.QueuedInputNeverConverted"/>.
///
/// <para>This is the universal detector for the CARD-0292 wedge: input arriving via the RC
/// bridge, Herdr, or an operator terminal has no delivery-verification layer at all, and the only
/// place every source converges is the transcript. Sequence-window closure, deliberately no text
/// matching — the incident's "Hi" (2 chars) is far below any match floor, so a text gate could
/// never close here.</para>
///
/// <para><b>Detection only</b> (CARD-0153's rule, verbatim): never kills, never types, never
/// Escs — the sweep's evidence is rows, and rows cannot see the screen. Warning at the threshold;
/// Error (Critical when channel-bound) once the same episode passes
/// <see cref="QueuedInputWatchSettings.EscalateToErrorAfterMinutes"/> — the
/// <c>TaskProgressStalled</c> ladder. Deduped per (session, enqueue sequence) episode via
/// <c>FailureReason</c>; closure resets the episode and a new enqueue is a new one. Survives a
/// server restart (no in-memory state).</para>
///
/// <para>CARD-1729 Phase 9: the reads and the staged incident go through <see cref="IQueuedInputWatchdogStore"/>,
/// the owner through <see cref="ISessionOwnerLookupStore"/>, and the save through <see cref="IUnitOfWork"/>, all
/// resolved from the sweep's own scope as its context was.</para>
/// </summary>
public sealed class QueuedInputWatchdogService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<SupervisionSettings> _settingsOptions;
    private SupervisionSettings _settings => _settingsOptions.Value;
    private readonly TimeProvider _time;
    private readonly ILogger<QueuedInputWatchdogService> _logger;
    private readonly AgentSessionRuntime? _runtime;
    internal static readonly TimeSpan AnswerWait = TimeSpan.FromMinutes(8);

    public QueuedInputWatchdogService(
        IServiceScopeFactory scopeFactory,
        IOptions<SupervisionSettings> settings,
        TimeProvider time,
        ILogger<QueuedInputWatchdogService> logger,
        AgentSessionRuntime? runtime = null)
    {
        _scopeFactory = scopeFactory;
        _settingsOptions = settings;
        _time = time;
        _logger = logger;
        _runtime = runtime;
    }

    /// <summary>Returns how many NEW incidents (or severity escalations) this pass raised.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        if (!_settings.QueuedInputWatch.Enabled)
            return 0;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var pass = new Pass(
            scope.ServiceProvider.GetRequiredService<IQueuedInputWatchdogStore>(),
            scope.ServiceProvider.GetRequiredService<ISessionOwnerLookupStore>(),
            scope.ServiceProvider.GetRequiredService<IUnitOfWork>());
        var now = _time.GetUtcNow().UtcDateTime;

        var liveIds = await pass.Store.ListLiveSessionIdsAsync(ct);
        if (liveIds.Count == 0)
            return 0;

        // Latest enqueue per live session. Kind gating is implicit: only Claude transcripts
        // produce queue-operation rows, and only sessions that have any are visited at all.
        var latestEnqueues = await pass.Store.ListLatestEnqueuesAsync(liveIds, ct);

        var raised = 0;
        foreach (var enqueue in latestEnqueues)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await EvaluateSessionAsync(pass, enqueue.SessionId, enqueue.Sequence, now, ct))
                    raised++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                pass.Work.Discard();
                _logger.LogWarning(ex,
                    "Queued-input sweep failed for session {SessionId}; the sweep continues",
                    enqueue.SessionId);
            }
        }

        if (_runtime is null) return raised;
        var cutoff = now - AnswerWait;
        foreach (var prompt in await pass.Store.ListSilentPromptsAsync(cutoff, false, null, ct))
        {
            try
            {
                if (!await _runtime.CatchUpForCeilingAsync(prompt.SessionId, prompt.Generation, ct))
                    continue;
                // The pull can land an answer or a different prompt. Only the very same
                // unanswered turn can raise, and its row ID is the durable one-notice key.
                var current = await pass.Store.ListSilentPromptsAsync(cutoff, false, prompt.SessionId, ct);
                if (!current.Contains(prompt)) continue;
                pass.Store.AddIncident(new AgentIncident
                {
                    Id = prompt.Id,
                    AgentId = await SessionOwnerLookup.ResolveOwningAgentIdAsync(pass.Owners, prompt.SessionId, ct),
                    SessionId = prompt.SessionId,
                    Kind = AgentIncidentKind.LivenessProbeFailed,
                    Severity = AlertSeverity.Warning,
                    FailureReason = $"silentPromptSeq={prompt.Sequence}",
                    Message = prompt.Message(now),
                    CreatedAt = now,
                });
                await pass.Work.SaveAsync(ct);
                raised++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                pass.Work.Discard();
                _logger.LogWarning(ex, "Could not check for a Claude reply on session {SessionId}", prompt.SessionId);
            }
        }
        return raised;
    }

    private sealed record Pass(IQueuedInputWatchdogStore Store, ISessionOwnerLookupStore Owners, IUnitOfWork Work);

    private async Task<bool> EvaluateSessionAsync(
        Pass pass, Guid sessionId, long enqueueSequence, DateTime now, CancellationToken ct)
    {
        var store = pass.Store;
        if (await store.IsEpisodeClosedAsync(sessionId, enqueueSequence, ct))
            return false;

        var enqueue = await store.ReadEnqueueAsync(sessionId, enqueueSequence, ct);
        if (enqueue is null)
            return false;

        // The record's own timestamp is enqueue time; a null stamp falls back to ingestion time.
        var enqueuedAt = enqueue.Timestamp ?? enqueue.CreatedAt;
        var stuckFor = now - enqueuedAt;
        if (stuckFor < TimeSpan.FromMinutes(Math.Max(1, _settings.QueuedInputWatch.StuckMinutes)))
            return false;

        // A mid-turn session legitimately holds queued input for the length of the turn; the
        // wedge shape reads idle (the preamble's renames are local-command records, excluded
        // from activity).
        if (await store.IsWorkingAsync(sessionId, WorkingReadCaller(), ct))
            return false;

        var key = EpisodeKey(enqueueSequence);
        var latest = await store.ReadLatestEpisodeSeverityAsync(sessionId, key, ct);

        var severity = Severity(
            stuckFor,
            alreadyRaised: latest is not null,
            channelBound: await store.IsChannelBoundAsync(sessionId, ct));
        if (latest is not null && latest.Value >= severity)
            return false;

        var head = enqueue.Text is { Length: > 0 } text
            ? (text.Length > 120 ? text[..120] + "…" : text)
            : "(empty)";
        var owner = await SessionOwnerLookup.ResolveOwningAgentIdAsync(pass.Owners, sessionId, ct);
        var message =
            $"Input was accepted into the TUI's own composer queue {Math.Round(stuckFor.TotalMinutes)}m ago "
            + $"and never became a prompt (enqueue seq {enqueueSequence}: \"{head}\"). The session reads "
            + "idle, so nothing is draining it — the usual cause is a blocking modal that swallowed the "
            + "input. Detection only: nothing was killed or typed; an operator Esc (or a restart) clears "
            + "a standing modal.";
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(),
            AgentId = owner,
            SessionId = sessionId,
            Kind = AgentIncidentKind.QueuedInputNeverConverted,
            Severity = severity,
            Message = ColumnText.Clip(message, AgentIncident.MessageMaxLength),
            FailureReason = key,
            CreatedAt = now,
        });
        await pass.Work.SaveAsync(ct);
        _logger.LogWarning(
            "Queued input never converted on session {SessionId} ({Severity}): enqueue seq "
            + "{Sequence} stuck for {Minutes}m",
            sessionId, severity, enqueueSequence, Math.Round(stuckFor.TotalMinutes));
        return true;
    }

    /// <summary>
    /// The working read's diagnostics tag: the same <c>file.member</c> suffix the static
    /// <c>SessionMessageQueueService.IsWorkingAsync</c> took from this file's <c>EvaluateSessionAsync</c>.
    /// </summary>
    private static string WorkingReadCaller(
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        SessionMessageQueueService.FallbackCaller(callerFile, callerMember);

    internal static string EpisodeKey(long enqueueSequence) => $"enqueueSeq={enqueueSequence}";

    internal static bool TryParseEpisodeKey(string? failureReason, out long enqueueSequence)
    {
        enqueueSequence = 0;
        const string prefix = "enqueueSeq=";
        return failureReason is not null
            && failureReason.StartsWith(prefix, StringComparison.Ordinal)
            && long.TryParse(failureReason.AsSpan(prefix.Length), out enqueueSequence);
    }

    private AlertSeverity Severity(TimeSpan stuckFor, bool alreadyRaised, bool channelBound)
    {
        var errorAfter = _settings.QueuedInputWatch.EscalateToErrorAfterMinutes;
        var atError = alreadyRaised
            && errorAfter > 0
            && stuckFor >= TimeSpan.FromMinutes(errorAfter);
        if (!atError)
            return AlertSeverity.Warning;
        return channelBound ? AlertSeverity.Critical : AlertSeverity.Error;
    }
}

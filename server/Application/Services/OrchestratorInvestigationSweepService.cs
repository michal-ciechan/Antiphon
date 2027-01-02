using System.Collections.Concurrent;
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
/// CARD-0247 S3: once-a-minute detection sweep for orchestrator investigation runs.
/// Detection only — one Warning <see cref="AgentIncidentKind.OrchestratorInvestigation"/> per
/// run, never a kill, retype, block, or card move (CARD-0153's rule).
///
/// Singleton: the per-session watermark has to survive the hosted service's per-tick scope.
/// Durable idempotence is the incident row keyed by <c>(session, runStartSeq)</c>.
///
/// CARD-1729 Phase 9: each pass resolves <see cref="IOrchestratorInvestigationSweepStore"/>,
/// <see cref="ISessionOwnerLookupStore"/> and <see cref="IUnitOfWork"/> from the scope it used for the context
/// (the same untracked reads, the tracked run incident, one save per new or updated incident).
/// </summary>
public sealed class OrchestratorInvestigationSweepService
{
    public static readonly TimeSpan BehaviourLookback = TimeSpan.FromDays(7);

    private readonly ConcurrentDictionary<Guid, long> _watermarks = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<SupervisionSettings> _settingsOptions;
    private SupervisionSettings _settings => _settingsOptions.Value;
    private readonly TimeProvider _time;
    private readonly ILogger<OrchestratorInvestigationSweepService> _logger;

    public OrchestratorInvestigationSweepService(
        IServiceScopeFactory scopeFactory,
        IOptions<SupervisionSettings> settings,
        TimeProvider time,
        ILogger<OrchestratorInvestigationSweepService> logger)
    {
        _scopeFactory = scopeFactory;
        _settingsOptions = settings;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Evaluate every orchestrator-by-behaviour or by-declaration session. Returns how many
    /// NEW investigation incidents this pass raised (not a global count).
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        if (!_settings.OrchestratorInvestigation.Enabled)
            return 0;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOrchestratorInvestigationSweepStore>();
        var owners = scope.ServiceProvider.GetRequiredService<ISessionOwnerLookupStore>();
        var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        var sessionIds = await LoadCandidateSessionIdsAsync(store, ct);
        var raised = 0;
        foreach (var sessionId in sessionIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                raised += await SweepSessionAsync(store, owners, work, sessionId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                work.Discard();
                _logger.LogWarning(ex,
                    "Orchestrator investigation sweep failed for session {SessionId}; continues",
                    sessionId);
            }
        }

        return raised;
    }

    internal async Task<int> SweepSessionAsync(
        IOrchestratorInvestigationSweepStore store,
        ISessionOwnerLookupStore owners,
        IUnitOfWork work,
        Guid sessionId,
        CancellationToken ct)
    {
        var watermark = _watermarks.GetOrAdd(sessionId, 0);
        var entries = await store.ListEntriesAfterAsync(sessionId, watermark, ct);

        if (entries.Count == 0)
            return 0;

        // A run that started just below the watermark still needs the preceding source reads.
        if (watermark > 0)
        {
            var lookback = await store.ListLookbackEntriesAsync(sessionId, watermark, ct);
            entries = lookback.Concat(entries).ToList();
        }

        // Every run has a source read. Without one, the caller's whole dispatch and report history decides nothing.
        if (!entries.Any(IsSourceRead))
        {
            _watermarks[sessionId] = entries[^1].Sequence;
            return 0;
        }

        var dispatchTimes = await store.ListDispatchTimesAsync(sessionId, ct);
        var reports = await store.ListSentReportsAsync(sessionId, ct);

        var events = ClassifyEntries(entries, dispatchTimes, reports);
        var runs = OrchestratorInvestigationDetector.FindRuns(events);
        if (runs.Count == 0)
        {
            _watermarks[sessionId] = entries[^1].Sequence;
            return 0;
        }

        var existing = await store.ListInvestigationReasonsAsync(sessionId, ct);
        var known = new HashSet<long>();
        foreach (var reason in existing)
        {
            if (OrchestratorInvestigationDetector.TryParseRunStart(reason, out var seq))
                known.Add(seq);
        }

        var owner = await SessionOwnerLookup.ResolveOwningAgentIdAsync(owners, sessionId, ct);
        var raised = 0;
        foreach (var run in runs)
        {
            if (known.Contains(run.StartSequence))
            {
                await MaybeUpdateMessageAsync(store, work, sessionId, run, ct);
                continue;
            }

            var message = OrchestratorInvestigationDetector.FormatMessage(run);
            store.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = owner,
                SessionId = sessionId,
                Kind = AgentIncidentKind.OrchestratorInvestigation,
                Severity = AlertSeverity.Warning,
                Message = ColumnText.Clip(message, AgentIncident.MessageMaxLength),
                FailureReason = OrchestratorInvestigationDetector.RunStartKey(run.StartSequence),
                CreatedAt = _time.GetUtcNow().UtcDateTime,
            });
            await work.SaveAsync(ct);
            known.Add(run.StartSequence);
            raised++;
            _logger.LogInformation(
                "Orchestrator investigation on session {SessionId}: {Message} (runStartSeq={Seq})",
                sessionId, message, run.StartSequence);
        }

        _watermarks[sessionId] = entries[^1].Sequence;
        return raised;
    }

    private static bool IsSourceRead(OrchestratorInvestigationEntry entry) =>
        entry.Kind == TranscriptKinds.ToolCall
        && OrchestratorInvestigationDetector.ClassifyCall(entry.ToolName, entry.ToolInput).Kind
            == OrchestratorInvestigationDetector.EventKind.SourceRead;

    internal static List<OrchestratorInvestigationDetector.ClassifiedEvent> ClassifyEntries(
        IReadOnlyList<OrchestratorInvestigationEntry> entries,
        IReadOnlyList<DateTime> dispatchTimes,
        IReadOnlyList<(string Body, DateTime SentAt)> reports)
    {
        var events = new List<OrchestratorInvestigationDetector.ClassifiedEvent>(entries.Count + dispatchTimes.Count);
        foreach (var e in entries)
        {
            if (e.Kind == TranscriptKinds.ToolCall)
            {
                var call = OrchestratorInvestigationDetector.ClassifyCall(e.ToolName, e.ToolInput);
                var identifiers = OrchestratorInvestigationDetector.IdentifiersFromCall(e.ToolName, e.ToolInput);
                events.Add(new OrchestratorInvestigationDetector.ClassifiedEvent(
                    call.Kind, e.Sequence, e.Timestamp, e.ToolUseId, e.ToolName, identifiers, e.Text));
                continue;
            }

            if (e.Kind is TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt)
            {
                if (OrchestratorInvestigationDetector.IsReportText(e.Text)
                    || MatchesQueuedReport(e.Text, e.Timestamp, reports))
                {
                    events.Add(new OrchestratorInvestigationDetector.ClassifiedEvent(
                        OrchestratorInvestigationDetector.EventKind.Report,
                        e.Sequence, e.Timestamp, null, null,
                        OrchestratorInvestigationDetector.IdentifiersFromText(e.Text), e.Text));
                }
                else if (OrchestratorInvestigationDetector.IsHumanPrompt(e.Text)
                    || OrchestratorInvestigationDetector.ContainsNudge(e.Text))
                {
                    events.Add(new OrchestratorInvestigationDetector.ClassifiedEvent(
                        OrchestratorInvestigationDetector.EventKind.Human,
                        e.Sequence, e.Timestamp, null, null,
                        OrchestratorInvestigationDetector.IdentifiersFromText(e.Text), e.Text));
                }
            }
            else if (OrchestratorInvestigationDetector.ContainsNudge(e.Text))
            {
                events.Add(new OrchestratorInvestigationDetector.ClassifiedEvent(
                    OrchestratorInvestigationDetector.EventKind.OtherTool,
                    e.Sequence, e.Timestamp, e.ToolUseId, e.ToolName, [], e.Text));
            }
        }

        // Places come from the transcript alone: a dispatch added here carries the place of an earlier row.
        events.AddRange(dispatchTimes.Select(at => new OrchestratorInvestigationDetector.ClassifiedEvent(
            OrchestratorInvestigationDetector.EventKind.Dispatch,
            SequenceAtOrBefore(events, at), at, null, null, [])).ToList());

        events.Sort((a, b) =>
        {
            var bySeq = a.Sequence.CompareTo(b.Sequence);
            if (bySeq != 0)
                return bySeq;
            var at = a.Timestamp ?? DateTime.MinValue;
            var bt = b.Timestamp ?? DateTime.MinValue;
            var byTime = at.CompareTo(bt);
            if (byTime != 0)
                return byTime;
            var aDispatch = a.Kind == OrchestratorInvestigationDetector.EventKind.Dispatch ? 0 : 1;
            var bDispatch = b.Kind == OrchestratorInvestigationDetector.EventKind.Dispatch ? 0 : 1;
            return aDispatch.CompareTo(bDispatch);
        });
        return events;
    }

    private static bool MatchesQueuedReport(
        string? text, DateTime? timestamp, IReadOnlyList<(string Body, DateTime SentAt)> reports)
    {
        if (string.IsNullOrEmpty(text) || reports.Count == 0)
            return false;
        foreach (var (body, sentAt) in reports)
        {
            if (timestamp is DateTime ts && ts < sentAt.AddSeconds(-5))
                continue;
            if (text.Contains(body, StringComparison.Ordinal)
                || body.Contains(text, StringComparison.Ordinal)
                || OrchestratorInvestigationDetector.IsReportText(body))
            {
                if (OrchestratorInvestigationDetector.IsReportText(body)
                    && PromptHeadsMatch(text, body))
                    return true;
            }
        }

        return false;
    }

    private static bool PromptHeadsMatch(string text, string body)
    {
        var a = text.Trim();
        var b = body.Trim();
        if (a.Length == 0 || b.Length == 0)
            return false;
        var window = Math.Min(80, Math.Min(a.Length, b.Length));
        return a.AsSpan(0, window).Equals(b.AsSpan(0, window), StringComparison.Ordinal);
    }

    private static long SequenceAtOrBefore(
        List<OrchestratorInvestigationDetector.ClassifiedEvent> events, DateTime at)
    {
        long seq = 0;
        foreach (var ev in events)
        {
            if (ev.Timestamp is DateTime ts && ts <= at)
                seq = ev.Sequence;
        }

        return seq;
    }

    private static async Task MaybeUpdateMessageAsync(
        IOrchestratorInvestigationSweepStore store, IUnitOfWork work, Guid sessionId,
        OrchestratorInvestigationDetector.InvestigationRun run, CancellationToken ct)
    {
        var key = OrchestratorInvestigationDetector.RunStartKey(run.StartSequence);
        var row = await store.FindRunIncidentAsync(sessionId, key, ct);
        if (row is null)
            return;
        var next = OrchestratorInvestigationDetector.FormatMessage(run);
        if (string.Equals(row.Message, next, StringComparison.Ordinal))
            return;
        row.Message = ColumnText.Clip(next, AgentIncident.MessageMaxLength);
        await work.SaveAsync(ct);
    }

    private async Task<List<Guid>> LoadCandidateSessionIdsAsync(IOrchestratorInvestigationSweepStore store, CancellationToken ct)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - BehaviourLookback;

        var byBehaviour = await store.ListDispatchingSessionIdsAsync(cutoff, ct);

        var byBundle = new List<Guid>();
        foreach (var text in await store.ListOrchestratorBundleSessionTextsAsync(ct))
        {
            if (Guid.TryParse(text, out var id))
                byBundle.Add(id);
        }

        var byKind = await store.ListOrchestratorTaskSessionIdsAsync(cutoff, ct);

        return byBehaviour.Concat(byBundle).Concat(byKind).Distinct().ToList();
    }
}

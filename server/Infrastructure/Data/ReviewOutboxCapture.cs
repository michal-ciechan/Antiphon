using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewOutboxCapture(bool includeBodies = false) : SaveChangesInterceptor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>GitHub #269: the most characters of a finding title an event carries (a title is one line; the body is opt-in).</summary>
    internal const int MaxTitleLength = 500;

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is AppDbContext db)
        {
            var entries = Entries(db);
            Capture(db, entries, FindingRuns(entries) is { Count: > 0 } runs ? HeadsQuery(db, runs).ToList() : null);
        }
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is AppDbContext db)
        {
            var entries = Entries(db);
            Capture(db, entries, FindingRuns(entries) is { Count: > 0 } runs ? await HeadsQuery(db, runs).ToListAsync(cancellationToken) : null);
        }
        return result;
    }

    /// <summary>GitHub #269: one round's head, for the head commit a finding event names.</summary>
    internal sealed record IterationHead(Guid RunId, int Iteration, int Round, string? HeadSha);

    /// <summary>
    /// GitHub #269: the runs whose findings this save raises, posts or changes the status of. Their stored rounds are read before the save
    /// starts (a person's response loads the run row only, so its rounds are not tracked); any other save queries nothing.
    /// </summary>
    private static List<Guid> FindingRuns(IEnumerable<EntityEntry> entries) =>
        entries.Where(e => e.Entity is ReviewFinding && (e.State == EntityState.Added
                || e.State == EntityState.Modified && (e.Property(nameof(ReviewFinding.Status)).IsModified || e.Property(nameof(ReviewFinding.Posted)).IsModified)))
            .Select(e => ((ReviewFinding)e.Entity).RunId).Distinct().ToList();

    private static IQueryable<IterationHead> HeadsQuery(AppDbContext db, List<Guid> runs) =>
        db.ReviewIterations.AsNoTracking().Where(i => runs.Contains(i.RunId))
            .Select(i => new IterationHead(i.RunId, i.Iteration, i.Round, i.HeadSha));

    // EF enumerates added entries before modified ones. Describe the run and round before
    // their child changes when both are flushed by the same save.
    private static EntityEntry[] Entries(AppDbContext db) => db.ChangeTracker.Entries()
        .OrderBy(entry => entry.Entity switch { ReviewRun => 0, ReviewIteration => 1, _ => 2 })
        .ToArray();

    internal void Capture(AppDbContext db, IReadOnlyList<IterationHead>? storedHeads = null) => Capture(db, Entries(db), storedHeads);

    private void Capture(AppDbContext db, EntityEntry[] entries, IReadOnlyList<IterationHead>? storedHeads)
    {
        // GitHub #269: the rounds' heads, stored and tracked (a tracked round wins: it may be new, or pinned in this save).
        Dictionary<Guid, List<IterationHead>>? heads = null;
        string? HeadOf(Guid runId, int? round)
        {
            heads ??= (storedHeads ?? [])
                .Concat(entries.Where(e => e.State != EntityState.Deleted).Select(e => e.Entity).OfType<ReviewIteration>()
                    .Select(i => new IterationHead(i.RunId, i.Iteration, i.Round, i.HeadSha)))
                .GroupBy(h => (h.RunId, h.Iteration)).Select(g => g.Last())
                .GroupBy(h => h.RunId).ToDictionary(g => g.Key, g => g.Where(h => !string.IsNullOrEmpty(h.HeadSha)).ToList());
            var rows = heads.GetValueOrDefault(runId) ?? [];
            var head = (round is { } n ? rows.Where(h => h.Round == n).MaxBy(h => h.Iteration) : null) ?? rows.MaxBy(h => h.Iteration);
            if (head?.HeadSha is { } sha)
                return sha;
            // A run with no round stored yet: its subject's head, when the subject is tracked.
            return entries.Select(e => e.Entity).OfType<ReviewRun>().FirstOrDefault(r => r.Id == runId)?.Subject?.HeadSha is { Length: > 0 } subject
                ? subject
                : null;
        }

        foreach (var entry in entries)
        {
            var added = entry.State == EntityState.Added;
            if (!added && entry.State != EntityState.Modified)
                continue;

            bool Changed(string property) => entry.Property(property).IsModified &&
                !Equals(entry.OriginalValues[property], entry.CurrentValues[property]);

            switch (entry.Entity)
            {
                case ReviewRun run:
                    // GitHub #165: an eval case run's events carry its labels; every other run's state is unchanged.
                    object state = run.EvalId is null
                        ? new { status = run.Status.ToString(), stage = run.Stage.ToString(), run.Round, run.DryRun }
                        : new
                        {
                            status = run.Status.ToString(), stage = run.Stage.ToString(), run.Round, run.DryRun,
                            eval = new { id = run.EvalId, suite = run.EvalSuite, @case = run.EvalCase, variant = run.EvalVariant, repeat = run.EvalRepeat ?? 1 },
                        };
                    if (added)
                        Enqueue(db, run.Id, "review.run.created", state);
                    var pollingRequeue = run.Status == ReviewRunStatus.Queued
                        && Equals(entry.OriginalValues[nameof(run.Status)], ReviewRunStatus.Running)
                        && !Changed(nameof(run.Round))
                        && entries.Any(nodeEntry => nodeEntry.Entity is ReviewNodeExecution
                            { Kind: ReviewNodeKind.FanOut, Status: ReviewNodeStatus.Waiting, ItemKey: null } fanOut
                            && fanOut.RunId == run.Id
                            && nodeEntry.Property(nameof(fanOut.Status)).IsModified
                            && Equals(nodeEntry.OriginalValues[nameof(fanOut.Status)], ReviewNodeStatus.Running));
                    if (Changed(nameof(run.Stage)) || (Changed(nameof(run.Status)) && !pollingRequeue))
                        Enqueue(db, run.Id, "review.run.status_changed", state);
                    if ((added || Changed(nameof(run.Status))) &&
                        run.Status is ReviewRunStatus.Closed or ReviewRunStatus.Merged or ReviewRunStatus.Failed)
                        Enqueue(db, run.Id, "review.run.finished", state);
                    if ((added || Changed(nameof(run.NeedsHumanApproval))) && run.NeedsHumanApproval is bool needed &&
                        !db.ReviewOutboxEvents.Local.Any(row => row.RunId == run.Id && row.Type == "review.needs_human.decided"
                            && db.Entry(row).State == EntityState.Added))
                        Enqueue(db, run.Id, "review.needs_human.decided", new { needed });
                    if (Changed(nameof(run.WorkflowRevisionId)) && run.WorkflowRevisionId is { } revisionId)
                        Enqueue(db, run.Id, "review.workflow.revision_activated",
                            new { id = revisionId, name = run.WorkflowName, hash = run.WorkflowHash, scope = "NextRound", run.Round });
                    // The list is append-only. Bodies and host request payloads stay in the review store.
                    var recorded = added ? 0 : ((List<string>)entry.OriginalValues[nameof(run.DryRunWrites)]!).Count;
                    for (var index = recorded; index < run.DryRunWrites.Count; index++)
                        Enqueue(db, run.Id, "review.run.dry_run_recorded", new { index });
                    break;
                case ReviewWorkflowRevision revision when added && revision.Scope is ReviewWorkflowScope.Instance or ReviewWorkflowScope.Repository:
                    Enqueue(db, Guid.Empty, "review.workflow.revision_activated",
                        new { revision.Id, revision.Name, revision.Hash, scope = revision.Scope.ToString(), revision.AuthorLogin },
                        revision.RepositoryKey is { } key ? "repo:" + key : "review:instance");
                    break;
                case ReviewSourcePinEvent pin when added && pin.Action == "Accepted":
                    Enqueue(db, Guid.Empty, "review.source.pin_moved",
                        new { pin.Id, pin.SourceName, pin.FromSha, pin.ToSha, pin.ConfigSha, pin.Actor },
                        "review:source:" + pin.SourceName);
                    break;
                case ReviewIteration iteration when added:
                    Enqueue(db, iteration.RunId, "review.run.round_started",
                        new { iteration.Id, iteration.Iteration, iteration.Round, iteration.Trigger, iteration.HeadSha });
                    break;
                case ReviewNodeExecution node when added || Changed(nameof(node.Status)):
                    // StartedAt survives polling and shutdown release for this execution ID.
                    if (node.Status == ReviewNodeStatus.Running && !added
                        && entry.OriginalValues[nameof(node.StartedAt)] is not null)
                        break;
                    CaptureNode(db, node, added || Changed(nameof(node.OutputJson)));
                    break;
                case ReviewFinding finding:
                    // GitHub #269: the title, location and head commit, so a notifier can say what a finding is about and link to the
                    // code without the run API. raised and posted name the head of the round that raised it; status_changed the latest.
                    object Details(string? headSha) => new
                    {
                        finding.Id, finding.Key, finding.CheckId, status = finding.Status.ToString(),
                        severity = finding.Severity.ToString(), finding.ExternalThreadUrl,
                        finding.ExternalCommentId, finding.ExternalThreadId,
                        body = includeBodies ? CapText(finding.Body) : null,
                        title = CapText(finding.Title, MaxTitleLength), finding.FilePath, finding.LineStart, finding.LineEnd, headSha,
                    };
                    if (added)
                        Enqueue(db, finding.RunId, "review.finding.raised", Details(HeadOf(finding.RunId, finding.RoundRaised)));
                    if ((added || Changed(nameof(finding.Posted))) && finding.Posted)
                        Enqueue(db, finding.RunId, "review.finding.posted", new
                        {
                            finding.Id, finding.Key, finding.CheckId, status = finding.Status.ToString(), severity = finding.Severity.ToString(),
                            finding.ExternalThreadUrl, finding.ExternalCommentId, finding.ExternalThreadId,
                            body = includeBodies ? CapText(finding.Body) : null, postingMode = finding.PostingMode,
                            title = CapText(finding.Title, MaxTitleLength), finding.FilePath, finding.LineStart, finding.LineEnd,
                            headSha = HeadOf(finding.RunId, finding.RoundRaised),
                        });
                    if (Changed(nameof(finding.Status)))
                        Enqueue(db, finding.RunId, "review.finding.status_changed", Details(HeadOf(finding.RunId, null)));
                    if (added || Changed(nameof(finding.ObservedResolvedThreadId)))
                    {
                        var previousThread = added ? null : (string?)entry.OriginalValues[nameof(finding.ObservedResolvedThreadId)];
                        var threadId = finding.ObservedResolvedThreadId ?? previousThread;
                        if (threadId is not null)
                            Enqueue(db, finding.RunId, finding.ObservedResolvedThreadId is null
                                ? "review.finding.thread_reopened" : "review.finding.thread_resolved", new
                                {
                                    findingId = finding.Id, finding.Key, threadId, finding.ExternalThreadUrl, source = "code_host",
                                });
                    }

                    // GitHub #335: a reaction seen or removed on the finding's comment (ReviewFindingReactions as JSON).
                    if (!added && Changed(nameof(finding.ReactionsJson)) && Reactions(finding.ReactionsJson) is { } reactions)
                    {
                        var before = Reactions((string?)entry.OriginalValues[nameof(finding.ReactionsJson)]) ?? [];
                        bool WasThere(StoredReaction r) => before.Any(b => b.RemovedAt is null && b.Login == r.Login && b.Content == r.Content);
                        var seen = reactions.Where(r => r.RemovedAt is null && !WasThere(r)).ToList();
                        var removed = reactions.Where(r => r.RemovedAt is not null && WasThere(r)).ToList();
                        if (seen.Count > 0 || removed.Count > 0)
                            Enqueue(db, finding.RunId, "review.finding.reacted", new
                            {
                                findingId = finding.Id, finding.Key, finding.CheckId, finding.ExternalCommentId, finding.ExternalThreadUrl,
                                positive = reactions.Count(r => r.RemovedAt is null && r.Meaning == "positive"),
                                negative = reactions.Count(r => r.RemovedAt is null && r.Meaning == "negative"),
                                added = seen.Select(r => new { r.Login, r.Content, r.Meaning, r.ReactedAt }),
                                removed = removed.Select(r => new { r.Login, r.Content, r.Meaning }),
                            });
                    }

                    break;
                case ReviewFindingEvent response when added:
                    // Both the UI response path and the thread importer track the parent finding.
                    var parent = db.ReviewFindings.Local.FirstOrDefault(f => f.Id == response.FindingId);
                    if (parent is null)
                        break;
                    if (response.ObservedResolvedThreadId is null && (response.ImportedCommentId is not null ||
                        response.Action is ReviewFindingAction.Reply or ReviewFindingAction.Question))
                        Enqueue(db, parent.RunId, "review.finding.reply_received", new
                        {
                            response.Id, response.FindingId, parent.Key, parent.ExternalThreadUrl,
                            parent.ExternalCommentId, parent.ExternalThreadId,
                            action = response.Action.ToString(), response.ActorLogin, response.ImportedCommentId,
                            text = includeBodies ? CapText(response.Text) : null,
                            // GitHub #190: the reply's classification (additive; null for a response made in Antiphon).
                            intent = response.Intent?.ToString(), intentConfidence = response.IntentConfidence, intentSource = response.IntentSource,
                            intentPick = response.IntentPick?.ToString(), intentNote = response.IntentNote, response.RequestedFrom,
                            // GitHub #388: null unless the policy sets its own outcomes or a confidence bar.
                            response.IntentOptionSet, response.IntentOption, intentJudgement = StoredJson(response.IntentJudgementJson),
                            response.StandingInstruction,
                        });
                    break;
                case ReviewLearnSignal signal when added:
                    // GitHub #190 (learn loop #189): every learn signal is on the stream, for learn proposals (#191) and evals (#192).
                    Enqueue(db, signal.RunId, "review.learn.signal_recorded", new
                    {
                        signal.Id, signal.Kind, signal.RunId, signal.FindingId, signal.FindingEventId, signal.FindingKey, signal.Repo,
                        signal.PrNumber, signal.CheckId, outcome = signal.Outcome.ToString(), signal.StandingInstruction, signal.Confidence,
                        // Text taken from a reply is a body: on the stream only when bodies are (it is always in the store).
                        instruction = includeBodies ? CapText(signal.Instruction) : null, scope = signal.Scope?.ToString(), signal.ScopePath, signal.SourceUrl,
                        signal.SourceCommentId, signal.ActorLogin, signal.Classifier, signal.Chain, signal.Provider, signal.Model,
                        modelOutcome = signal.ModelOutcome?.ToString(),
                        signal.OptionSet, signal.Option, judgement = StoredJson(signal.JudgementJson),
                        signal.CorrectsSignalId, signal.CreatedAt,
                    }, repo: signal.Repo, prNumber: signal.PrNumber);
                    break;
                case ReviewGate gate:
                    var gateDetails = new
                    {
                        gate.Id, gate.NodeId, gate.Iteration, kind = gate.Kind.ToString(),
                        gate.AssigneeLogin, decision = gate.Decision?.ToString(), gate.DecidedBy,
                        steerPrompt = includeBodies ? CapText(gate.SteerPrompt) : null,
                        // GitHub #227: why the gate waits for a person, with each check reason's id, title and severity.
                        reasons = GateReasons(gate),
                    };
                    if (added)
                        Enqueue(db, gate.RunId, "review.gate.opened", gateDetails);
                    if ((added || Changed(nameof(gate.AssigneeLogin))) && gate.AssigneeLogin is not null)
                        Enqueue(db, gate.RunId, "review.gate.assigned", gateDetails);
                    if (Changed(nameof(gate.Decision)) && gate.Decision is not null)
                        Enqueue(db, gate.RunId, "review.gate.decided", gateDetails);
                    if (Changed(nameof(gate.Status)) && gate.Status == ReviewQueueItemStatus.Done && gate.Decision is null)
                        Enqueue(db, gate.RunId, "review.gate.superseded", gateDetails);
                    break;
                case Ask ask:
                    CaptureAsk(db, ask, added, Changed);
                    break;
            }
        }
    }

    /// <summary>
    /// GitHub #227: the gate's reasons as data (kind, text, and a check reason's checkId, title and severity), as stored when it
    /// opened; a gate stored before #227 gives its text reasons as <c>{ kind: "text", text }</c>.
    /// </summary>
    private static JsonElement GateReasons(ReviewGate gate)
    {
        if (gate.ReasonDetailsJson is { Length: > 0 } json)
        {
            try
            {
                return JsonSerializer.Deserialize<JsonElement>(json);
            }
            catch (JsonException)
            {
            }
        }

        return JsonSerializer.SerializeToElement(gate.Reasons.Select(text => new { kind = "text", text }));
    }

    /// <summary>
    /// GitHub #183: an ask's change through the same outbox, keyed <c>ask:&lt;id&gt;</c> so its events stay in order: opened when
    /// added, answered or closed when its state moves, updated for any other new version (a prompt, a reply, a reminder, widened
    /// recipients). The data is the ask in full (what phase 2's router and an integrator need) and the thread lines this save added.
    /// </summary>
    private static void CaptureAsk(AppDbContext db, Ask ask, bool added, Func<string, bool> changed)
    {
        string? type = added
            ? "ask.opened"
            : changed(nameof(Ask.State))
                ? ask.State == AskState.Answered ? "ask.answered" : ask.State is AskState.Expired or AskState.Cancelled ? "ask.closed" : "ask.updated"
                : changed(nameof(Ask.Version)) ? "ask.updated" : null;
        if (type is null)
            return;
        JsonElement? actions = null;
        try
        {
            actions = JsonSerializer.Deserialize<JsonElement>(ask.ActionsJson);
        }
        catch (JsonException)
        {
            // An unreadable catalogue is left out rather than failing the save.
        }

        var lines = db.ChangeTracker.Entries<AskThreadEntry>()
            .Where(e => e.State == EntityState.Added && e.Entity.AskId == ask.Id)
            .Select(e => e.Entity).OrderBy(t => t.Seq)
            .Select(t => new { t.Seq, t.At, t.Author, t.Channel, t.Kind, t.Text, t.ActionId })
            .ToList();
        // GitHub #183 phase 4: the whole thread as loaded with the ask (texts capped), so the antiphon.asks topic carries the full ask.
        var history = ask.Thread.OrderBy(t => t.Seq)
            .Select(t => new { t.Seq, t.At, t.Author, t.Channel, t.Kind, Text = CapText(t.Text), t.ActionId })
            .ToList();
        Enqueue(db, Guid.Empty, type, new
        {
            ask.Id, ask.Version, ask.Kind,
            subject = new { kind = ask.SubjectKind, id = ask.SubjectId, link = ask.SubjectLink },
            ask.Title, ask.Body, actions, ask.AllowsPrompt,
            recipients = ask.Recipients.Select(r => new { r.Login, r.Reason }).ToList(),
            state = ask.State.ToString(), ask.AnsweredBy, ask.AnsweredAt, answer = ask.AnswerActionId, ask.AnswerText,
            ask.ExpiresAt, ask.DeferredUntil, ask.ClosedReason, thread = lines, history,
        }, partitionKey: $"ask:{ask.Id:D}");
    }

    internal static void CaptureNode(AppDbContext db, ReviewNodeExecution node, bool includeDecisionAnswers = false)
    {
        var type = node.Status switch
        {
            ReviewNodeStatus.Running => "review.node.started",
            ReviewNodeStatus.Failed or ReviewNodeStatus.FailedContinued => "review.node.failed",
            ReviewNodeStatus.Succeeded or ReviewNodeStatus.Skipped or ReviewNodeStatus.Superseded => "review.node.completed",
            _ => null,
        };
        if (type is not null)
            Enqueue(db, node.RunId, type, new
            {
                node.Id, node.NodeId, kind = node.Kind.ToString(), status = node.Status.ToString(),
                node.Iteration, node.Outcome, node.Provider, node.Model, node.InputTokens, node.OutputTokens,
                node.CostUsd, durationMs = (node.CompletedAt - node.StartedAt)?.TotalMilliseconds,
                decisionAnswers = includeDecisionAnswers ? DecisionAnswers(node.OutputJson) : null,
                // GitHub #201: a reviewer's agent turns, tool calls and calls per tool, and (on collate) each group's file reads and
                // those of files its pack did not hold (optional, additive; null otherwise).
                activity = includeDecisionAnswers ? OutputProperty(node.OutputJson, "activity", JsonValueKind.Object) : null,
                reviewerReads = includeDecisionAnswers ? OutputProperty(node.OutputJson, "reviewerReads", JsonValueKind.Array) : null,
                // GitHub #136: the model-call cache status and the reason the step kept (optional, additive).
                cache = node.CacheStatus is null ? null : new
                {
                    status = node.CacheStatus, key = node.CacheKey, savedUsd = node.CacheSavedUsd, reason = CacheReason(node.OutputJson),
                },
                artifactsUrl = node.Kind is ReviewNodeKind.Agent or ReviewNodeKind.Decision or ReviewNodeKind.Completion or ReviewNodeKind.Prompt
                    ? $"/api/review-runs/{node.RunId}/nodes/{node.Id}/artifacts" : null,
            });
    }

    // Callers hold the run write lock across selection, update and outbox save.
    // No tracking keeps stale executor and refresh snapshots out of the write.
    internal static async Task<int> UpdateNodesAsync(AppDbContext db, IQueryable<ReviewNodeExecution> candidates,
        bool enabled, Func<IQueryable<ReviewNodeExecution>, Task<int>> update, CancellationToken ct)
    {
        if (!enabled)
            return await update(candidates);

        var ids = await candidates.Select(node => node.Id).ToArrayAsync(ct);
        if (ids.Length == 0)
            return 0;

        var selected = db.ReviewNodeExecutions.Where(node => ids.Contains(node.Id));
        var updated = await update(selected);
        var nodes = await selected.AsNoTracking().OrderBy(node => node.Sequence).ToListAsync(ct);
        foreach (var node in nodes)
            CaptureNode(db, node);
        return updated;
    }

    // A stored JSON column as JSON on the event, not as text in it.
    private static System.Text.Json.Nodes.JsonNode? StoredJson(string? stored) => stored is null ? null : System.Text.Json.Nodes.JsonNode.Parse(stored);

    private static string? CapText(string? text, int maxLength = 4096)
    {
        if (text is null || text.Length <= maxLength)
            return text;
        var length = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text[..length];
    }

    /// <summary>GitHub #335: one kept reaction, as <c>ReviewFinding.ReactionsJson</c> stores it (the Application's ReviewFindingReaction).</summary>
    private sealed record StoredReaction(string Login, string Content, string Meaning, DateTime ReactedAt, DateTime? RemovedAt);

    private sealed record StoredReactions(List<StoredReaction>? Items);

    /// <summary>GitHub #335: the reactions kept on a finding; null when none or unreadable.</summary>
    private static List<StoredReaction>? Reactions(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<StoredReactions>(json, Json)?.Items;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? DecisionAnswers(string? output) => OutputProperty(output, "decisionAnswers", JsonValueKind.Array);

    /// <summary>The top-level <paramref name="name"/> of a node's output when it is of <paramref name="kind"/>; null otherwise.</summary>
    private static JsonElement? OutputProperty(string? output, string name, JsonValueKind kind)
    {
        if (output is null || !output.Contains($"\"{name}\"", StringComparison.Ordinal))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == kind
                    ? value.Clone()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>GitHub #136: <c>modelCache.reason</c> of a node's output (written by <c>ReviewModelCacheRecord</c>); null when absent.</summary>
    internal static string? CacheReason(string? output)
    {
        if (output is null || !output.Contains("\"modelCache\"", StringComparison.Ordinal))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("modelCache", out var cache) && cache.ValueKind == JsonValueKind.Object
                && cache.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                    ? CapText(reason.GetString())
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static void Enqueue(AppDbContext db, Guid runId, string type, object data,
        string? partitionKey = null, string? repo = null, int? prNumber = null)
    {
        var payload = JsonSerializer.Serialize(data, Json);
        // A failed SaveChanges can leave its outbox inserts pending in this context.
        if (db.ReviewOutboxEvents.Local.Any(row => row.RunId == runId && row.PartitionKey == partitionKey && row.Type == type && row.Data == payload
            && db.Entry(row).State == EntityState.Added))
            return;

        db.ReviewOutboxEvents.Add(new ReviewOutboxEvent
        {
            RunId = runId, Type = type, Data = payload, OccurredAt = DateTime.UtcNow,
            PartitionKey = partitionKey, Repo = repo, PrNumber = prNumber,
        });
    }
}

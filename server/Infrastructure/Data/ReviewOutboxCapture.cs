using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewOutboxCapture(bool includeBodies = false) : SaveChangesInterceptor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is AppDbContext db)
            Capture(db);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(SavingChanges(eventData, result));

    private void Capture(AppDbContext db)
    {
        // EF enumerates added entries before modified ones. Describe the run and round before
        // their child changes when both are flushed by the same save.
        var entries = db.ChangeTracker.Entries()
            .OrderBy(entry => entry.Entity switch { ReviewRun => 0, ReviewIteration => 1, _ => 2 })
            .ToArray();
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
                    var state = new { status = run.Status.ToString(), stage = run.Stage.ToString(), run.Round, run.DryRun };
                    if (added)
                        Enqueue(db, run.Id, "review.run.created", state);
                    if (Changed(nameof(run.Status)) || Changed(nameof(run.Stage)))
                    {
                        Enqueue(db, run.Id, "review.run.status_changed", state);
                        if (Changed(nameof(run.Status)) && run.Status is ReviewRunStatus.Closed or ReviewRunStatus.Merged or ReviewRunStatus.Failed)
                            Enqueue(db, run.Id, "review.run.finished", state);
                    }
                    if ((added || Changed(nameof(run.NeedsHumanApproval))) && run.NeedsHumanApproval is bool needed &&
                        !db.ReviewOutboxEvents.Local.Any(row => row.RunId == run.Id && row.Type == "review.needs_human.decided"
                            && db.Entry(row).State == EntityState.Added))
                        Enqueue(db, run.Id, "review.needs_human.decided", new { needed });
                    // The list is append-only. Bodies and host request payloads stay in the review store.
                    var recorded = added ? 0 : ((List<string>)entry.OriginalValues[nameof(run.DryRunWrites)]!).Count;
                    for (var index = recorded; index < run.DryRunWrites.Count; index++)
                        Enqueue(db, run.Id, "review.run.dry_run_recorded", new { index });
                    break;
                case ReviewIteration iteration when added:
                    Enqueue(db, iteration.RunId, "review.run.round_started",
                        new { iteration.Id, iteration.Iteration, iteration.Round, iteration.Trigger, iteration.HeadSha });
                    break;
                case ReviewNodeExecution node when added || Changed(nameof(node.Status)):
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
                            decisionAnswers = added || Changed(nameof(node.OutputJson)) ? DecisionAnswers(node.OutputJson) : null,
                        });
                    break;
                case ReviewFinding finding:
                    var details = new
                    {
                        finding.Id, finding.Key, finding.CheckId, status = finding.Status.ToString(),
                        severity = finding.Severity.ToString(), finding.ExternalThreadUrl,
                        finding.ExternalCommentId, finding.ExternalThreadId,
                        body = includeBodies ? CapText(finding.Body) : null,
                    };
                    if (added)
                        Enqueue(db, finding.RunId, "review.finding.raised", details);
                    if ((added || Changed(nameof(finding.Posted))) && finding.Posted)
                        Enqueue(db, finding.RunId, "review.finding.posted", details);
                    if (Changed(nameof(finding.Status)))
                        Enqueue(db, finding.RunId, "review.finding.status_changed", details);
                    break;
                case ReviewFindingEvent response when added &&
                    response.Action is ReviewFindingAction.Reply or ReviewFindingAction.Question:
                    // Both the UI response path and the thread importer track the parent finding.
                    if (db.ReviewFindings.Local.FirstOrDefault(f => f.Id == response.FindingId) is { } parent)
                        Enqueue(db, parent.RunId, "review.finding.reply_received", new
                        {
                            response.Id, response.FindingId, parent.Key, parent.ExternalThreadUrl,
                            parent.ExternalCommentId, parent.ExternalThreadId,
                            action = response.Action.ToString(), response.ActorLogin,
                            text = includeBodies ? CapText(response.Text) : null,
                        });
                    break;
                case ReviewGate gate:
                    var gateDetails = new
                    {
                        gate.Id, gate.NodeId, gate.Iteration, kind = gate.Kind.ToString(),
                        gate.AssigneeLogin, decision = gate.Decision?.ToString(), gate.DecidedBy,
                        steerPrompt = includeBodies ? CapText(gate.SteerPrompt) : null,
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
            }
        }
    }

    private static string? CapText(string? text)
    {
        const int maxLength = 4096;
        if (text is null || text.Length <= maxLength)
            return text;
        var length = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text[..length];
    }

    private static JsonElement? DecisionAnswers(string? output)
    {
        if (output is null)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("decisionAnswers", out var answers) && answers.ValueKind == JsonValueKind.Array
                    ? answers.Clone()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static void Enqueue(AppDbContext db, Guid runId, string type, object data)
    {
        var payload = JsonSerializer.Serialize(data, Json);
        // A failed SaveChanges can leave its outbox inserts pending in this context.
        if (db.ReviewOutboxEvents.Local.Any(row => row.RunId == runId && row.Type == type && row.Data == payload
            && db.Entry(row).State == EntityState.Added))
            return;

        db.ReviewOutboxEvents.Add(new ReviewOutboxEvent
        {
            RunId = runId, Type = type, Data = payload, OccurredAt = DateTime.UtcNow,
        });
    }
}

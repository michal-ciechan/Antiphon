using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Antiphon.E2E.Fixtures;

public sealed partial class LandDeliveryFixture
{
    private const int ReviewDiagnosticRowLimit = 8;
    private const int ReviewObservationCountLimit = 32;
    private const int ReviewObservationFileLimit = 256;
    private const int ReviewDiagnosticMessageLimit = 4096;

    public Guid ReviewTaskId { get; private set; }
    public Guid HeldReviewQueueId { get; private set; }
    public string ReviewReportText { get; private set; } = "";
    internal Func<bool?>? ReadReviewChildExited { get; init; }

    // The API writes enums as names; the default reader expects numbers.
    private static readonly JsonSerializerOptions ApiJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public sealed record ReviewReceipt(
        AgentTaskLandNotification Note, string WireText, Guid EvidenceId, string ReviewedSha);

    public async Task StartReviewDelegateAsync(string form)
    {
        ReviewTaskId = Guid.NewGuid();
        var marker = DelegationReportFormatter.TaskMarker(ReviewTaskId);
        var finding = DelegationReportFormatter.FindingToken(ReviewTaskId, "clean");
        var pad = string.Equals(form, "spill", StringComparison.Ordinal)
            ? new string('x', 9000) + "\nSPILL-MARKER-C494\n" + new string('y', 9000) + "\n"
            : "";
        ReviewReportText = (pad
            + "Reviewed the owned change.\n"
            + finding + "\n"
            + "--- review evidence ---\n"
            + "subjectTaskId: " + TaskId.ToString("D") + "\n"
            + "reviewedSourceSha: " + SourceSha + "\n"
            + "ordinaryScopeCompleted: Full\n"
            // CARD-1305 / CARD-0835: the reviewed source is the committed, pushed c467-source tip at
            // SourceSha, so this synthetic Review truthfully declares a clean source; LandApproval
            // refuses evidence without it before the subject and SHA checks.
            + "reviewedSourceClean: true\n"
            + "--- next stage ---\n"
            + "next: land\n"
            + "handoff: land the reviewed source\n"
            + "[antiphon-report:" + DelegationReportFormatter.Short(ReviewTaskId) + " done]\n")
            .ReplaceLineEndings("\n");
        var reportPath = Path.Combine(Root, "review-assistant.txt");
        await File.WriteAllTextAsync(reportPath, ReviewReportText, new UTF8Encoding(false));

        var reviewDir = Path.Combine(Root, "review-agent");
        Directory.CreateDirectory(reviewDir);
        Guid agentId;
        await using (var db = CreateContext())
        {
            var agent = new Agent
            {
                Id = Guid.NewGuid(), Name = "C494 review provider", Slug = "c494-" + Guid.NewGuid().ToString("N"),
                Kind = AgentKind.Grok, WorkingDirectory = reviewDir, AlwaysOn = false, AutoCompactEnabled = false,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            db.Agents.Add(agent);
            db.AgentTasks.Add(new AgentTask
            {
                Id = ReviewTaskId, RootTaskId = ReviewTaskId, Title = "C494 review", Goal = "Review the owned change.",
                Role = AgentTaskRole.Review, Stage = OrchestrationStage.Review, Kind = AgentTaskKind.Worker,
                AgentKind = AgentKind.Grok, Workspace = WorkspaceMode.ReadOnly, Status = AgentTaskStatus.Working,
                WorkingDirectory = reviewDir, RepoPath = Repository, ReplyTo = AgentTaskReplyTo.Session,
                ParentSessionId = CallerId, FollowUpOfTaskId = TaskId, VerificationProfileVersion = 1,
                VerificationRound = VerificationRound.Final, DispatchedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
                AgentId = agent.Id,
            });
            await db.SaveChangesAsync();
            agentId = agent.Id;
        }

        using var response = await _http.PostAsJsonAsync("/api/agents/" + agentId + "/start",
            new StartAgentRequest(Prompt: marker + "\nReview the owned change.", IgnoreSubscriptionQuota: true));
        response.EnsureSuccessStatusCode();
        var started = (await response.Content.ReadFromJsonAsync<AgentDetailDto>(ApiJson)).ShouldNotBeNull();
        var sessionId = Guid.Parse(started.PersistentSessionId!);
        await using (var db = CreateContext())
        {
            await db.AgentTasks.Where(t => t.Id == ReviewTaskId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.AgentSessionId, sessionId));
        }
        await UntilAsync(
            () => Task.FromResult(File.Exists(Path.Combine(Root, "review-report-hold.held"))),
            "review provider held the marked prompt", 180);
    }

    public Task ReleaseReviewReportAsync() =>
        File.WriteAllTextAsync(Path.Combine(Root, "review-report-hold.release"), "release");

    public async Task<ReviewReceipt> WaitForReviewReceiptAsync(string form = "raw", int seconds = 180)
    {
        AgentTaskLandNotification? note = null;
        try
        {
            await UntilAsync(async () =>
            {
                await using var db = CreateContext();
                note = await db.AgentTaskLandNotifications.AsNoTracking().FirstOrDefaultAsync(n =>
                    n.TaskId == ReviewTaskId && n.Kind == LandNotificationKind.TaskCompletion && n.ConfirmedAt != null);
                return note is not null;
            }, "complete native Review receipt", seconds);
        }
        catch (TimeoutException ex)
        {
            throw await ReviewDeliveryTimeoutAsync(ex);
        }

        await using var observer = CreateContext();
        var stored = await observer.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note!.Id);
        var rendering = TaskCompletionNotification.TryReadDelivery(stored.CompletionDeliveryJson);
        rendering.ShouldNotBeNull();
        var wire = rendering.WireText;
        var row = await observer.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == stored.QueueMessageId);
        var prompt = await observer.TranscriptEntries.AsNoTracking().SingleAsync(p =>
            p.AgentSessionId == CallerId && p.Sequence == stored.ConfirmingPromptSequence);
        prompt.Kind.ShouldBe(TranscriptKinds.UserPrompt);
        PromptSubmissionMatch.IsCompleteIn(wire, prompt.Text!).ShouldBeTrue();
        PromptSubmissionMatch.IsConfirmedBy(wire, prompt.Text!).ShouldBeTrue();
        if (row.LastDeliveryBaselineSequence is long floor)
            prompt.Sequence.ShouldBeGreaterThan(floor);
        else
            (prompt.Timestamp >= row.LastDeliveryStartedAt).ShouldBeTrue();

        var match = Regex.Match(wire, @"review-evidence=([0-9a-f]{32}); subject=([0-9a-f]{32}); reviewed-sha=([0-9a-f]{40})");
        match.Success.ShouldBeTrue(wire);
        var evidenceId = Guid.Parse(match.Groups[1].Value);
        Guid.Parse(match.Groups[2].Value).ShouldBe(TaskId);
        var sha = match.Groups[3].Value;
        sha.ShouldBe(SourceSha);
        wire.ShouldContain("verification=Final");
        wire.ShouldContain("scope=Full");
        var outcome = await observer.StageOutcomes.AsNoTracking().SingleAsync(o => o.StageTaskId == ReviewTaskId);
        outcome.Id.ShouldBe(evidenceId);
        outcome.Outcome.ShouldBe(StageOutcomeKind.Clean);
        outcome.OrdinaryScopeCompleted.ShouldBe(VerificationScope.Full);
        outcome.CommissionedRound.ShouldBe(VerificationRound.Final);
        outcome.ReviewedSourceSha.ShouldBe(SourceSha);
        outcome.ReviewedSourceClean.ShouldBe(true, "CARD-0835: evidence-backed land admission requires the clean-source assertion");
        outcome.SubjectTaskId.ShouldBe(TaskId);
        var snapshot = TaskCompletionNotification.TryReadSnapshot(stored.CompletionSnapshotJson);
        snapshot.ShouldNotBeNull();
        snapshot.RawSha256.ShouldBe(TaskCompletionNotification.Sha256(snapshot.RawResult));
        snapshot.StageOutcomeId.ShouldBe(evidenceId);
        if (form == "Apply")
        {
            snapshot.DistillRequested.ShouldBeTrue();
            snapshot.DistillMode.ShouldBe(OutputDistillerMode.Apply);
            wire.ShouldContain("review-evidence=" + evidenceId.ToString("N"));
        }

        if (ReviewReportText.Contains("SPILL-MARKER-C494", StringComparison.Ordinal))
        {
            snapshot.RawResult.ShouldContain("SPILL-MARKER-C494");
            prompt.Text!.ShouldNotContain("SPILL-MARKER-C494");
            var spilled = rendering.SpillPath ?? (await observer.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == ReviewTaskId)).ResultFilePath;
            spilled.ShouldNotBeNull();
            var bytes = await File.ReadAllBytesAsync(spilled);
            if (rendering.SpillSha256 is not null)
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant().ShouldBe(rendering.SpillSha256);
            else
                (await File.ReadAllTextAsync(spilled)).ShouldContain("SPILL-MARKER-C494");
        }

        var prompts = await observer.TranscriptEntries.AsNoTracking().Where(p =>
            p.AgentSessionId == CallerId && p.Kind == TranscriptKinds.UserPrompt && p.Text != null).ToListAsync();
        prompts.Count(p => p.Text!.Contains("review-evidence=" + evidenceId.ToString("N"))).ShouldBe(1);
        var native = Directory.GetFiles(Path.Combine(Root, "native"), "updates.jsonl", SearchOption.AllDirectories)
            .SelectMany(File.ReadAllLines).Count(line => line.Contains("user_message_chunk", StringComparison.Ordinal)
                && line.Contains(evidenceId.ToString("N"), StringComparison.Ordinal));
        native.ShouldBe(1);
        return new ReviewReceipt(stored, wire, evidenceId, sha);
    }

    /// <summary>
    /// C488: Review-task, note, queue and outcome projection. Null before the Review is created.
    /// Metadata only: no body, wire text or error prose.
    /// </summary>
    private async Task<JsonElement?> CaptureReviewDeliveryStateAsync(AppDbContext db, CancellationToken ct = default,
        bool bounded = false)
    {
        if (ReviewTaskId == Guid.Empty) return null;
        var task = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id == ReviewTaskId)
            .Select(t => new { t.Status, t.AgentSessionId, t.CompletedAt })
            .SingleOrDefaultAsync(ct);
        var noteRows = db.AgentTaskLandNotifications.AsNoTracking().Where(n => n.TaskId == ReviewTaskId);
        var queueRows = db.SessionQueuedMessages.AsNoTracking().Where(m => m.SourceTaskId == ReviewTaskId);
        var outcomeRows = db.StageOutcomes.AsNoTracking().Where(o => o.StageTaskId == ReviewTaskId);
        if (bounded)
        {
            // Read one extra row to detect truncation without an unbounded count query.
            noteRows = noteRows.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
                .Take(ReviewDiagnosticRowLimit + 1);
            queueRows = queueRows.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
                .Take(ReviewDiagnosticRowLimit + 1);
            outcomeRows = outcomeRows.OrderByDescending(o => o.RecordedAt).ThenByDescending(o => o.Id)
                .Take(ReviewDiagnosticRowLimit + 1);
        }
        var notes = await noteRows
            .Select(n => new { n.Id, n.Kind, n.State, n.QueueMessageId, n.LastErrorCode, n.LastErrorAt,
                n.EnqueueAttempts, n.NextAttemptAt, n.EnqueuedAt, n.ConfirmedAt })
            .ToListAsync(ct);
        var queue = await queueRows
            .Select(m => new { m.Id, m.SourceLandNotificationId, m.CreatedAt, m.Status, m.DeliveryAttempts,
                m.DeliveryVerdict, m.LastDeliveryStartedAt, m.HoldUntil })
            .ToListAsync(ct);
        var outcomes = await outcomeRows
            .Select(o => new { o.Id, o.Stage, o.Outcome, o.StageTaskId, o.SubjectTaskId, o.RecordedAt })
            .ToListAsync(ct);
        if (!bounded)
            return JsonSerializer.SerializeToElement(new { task, notes, queue, outcomes }, ApiJson);

        return JsonSerializer.SerializeToElement(new
        {
            notesCount = notes.Count,
            queueCount = queue.Count,
            outcomesCount = outcomes.Count,
            truncated = notes.Count > ReviewDiagnosticRowLimit || queue.Count > ReviewDiagnosticRowLimit
                || outcomes.Count > ReviewDiagnosticRowLimit,
            task,
            notes = notes.Take(ReviewDiagnosticRowLimit),
            queue = queue.Take(ReviewDiagnosticRowLimit),
            outcomes = outcomes.Take(ReviewDiagnosticRowLimit),
        }, ApiJson);
    }

    private async Task<TimeoutException> ReviewDeliveryTimeoutAsync(TimeoutException original, string? barrierPath = null)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var held = barrierPath is null ? null : new
            {
                barrierPresent = File.Exists(barrierPath),
                reportHeld = File.Exists(Path.Combine(Root, "review-report-hold.held")),
                reportReleased = File.Exists(Path.Combine(Root, "review-report-hold.release")),
                childPid = _child?.Id,
                childExited = ReadReviewChildExited?.Invoke() ?? _child?.HasExited,
            };
            var completionScans = new ReviewObservationSample("completion-scan-");
            var notificationScans = new ReviewObservationSample("notification-scan-");
            var queueRelinks = new ReviewObservationSample("queue-existing-key-");
            var droppedSchedules = new ReviewObservationSample("wakeup-dropped-completion-schedule-");
            ReviewObservationSample[] observations = [completionScans, notificationScans, queueRelinks, droppedSchedules];
            var scanTruncated = CaptureReviewObservations(observations, deadline.Token);

            JsonElement? review = null;
            if (ReviewTaskId != Guid.Empty)
            {
                await using var db = CreateContext();
                review = await CaptureReviewDeliveryStateAsync(db, deadline.Token, bounded: true);
            }
            deadline.Token.ThrowIfCancellationRequested();

            // Put counts before the samples so the message preview retains them even when clipped.
            var state = JsonSerializer.Serialize(new
            {
                held,
                completionScanCount = completionScans.Count,
                notificationScanCount = notificationScans.Count,
                queueRelinkCount = queueRelinks.Count,
                droppedScheduleCount = droppedSchedules.Count,
                truncated = scanTruncated || observations.Any(sample => sample.Count > sample.Files.Count),
                observationCountsTruncated = scanTruncated || observations.Any(sample => sample.Count > ReviewObservationCountLimit),
                review,
                observationFiles = new { completionScans = completionScans.Files, notificationScans = notificationScans.Files,
                    queueRelinks = queueRelinks.Files, droppedSchedules = droppedSchedules.Files },
            }, ApiJson);
            var message = $"{original.Message} | reviewTaskId={ReviewTaskId} evidenceRoot={Root} | reviewState={state}";
            const string clipped = " ... (message truncated)";
            if (message.Length > ReviewDiagnosticMessageLimit)
                message = message[..(ReviewDiagnosticMessageLimit - clipped.Length)] + clipped;
            return new TimeoutException(message, original);
        }
        catch (Exception ex)
        {
            return new TimeoutException($"{original.Message} | diagnostics unavailable: {ex.GetType().Name}", original);
        }
    }

    private bool CaptureReviewObservations(ReviewObservationSample[] samples, CancellationToken ct)
    {
        var scanned = 0;
        foreach (var path in Directory.EnumerateFiles(Root))
        {
            ct.ThrowIfCancellationRequested();
            if (scanned++ == ReviewObservationFileLimit) return true;
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".observation.json", StringComparison.Ordinal)) continue;
            foreach (var sample in samples)
            {
                if (!name.StartsWith(sample.Prefix, StringComparison.Ordinal)) continue;
                sample.Observe(name);
                break;
            }
        }
        return false;
    }

    private sealed class ReviewObservationSample(string prefix)
    {
        public string Prefix { get; } = prefix;
        public int Count { get; private set; }
        public List<string> Files { get; } = [];

        public void Observe(string name)
        {
            if (Count <= ReviewObservationCountLimit) Count++;
            if (Files.Count < 3) Files.Add(name);
        }
    }

    public async Task WaitForUnattemptedReviewQueueAsync()
    {
        await UntilAsync(async () =>
        {
            await using var db = CreateContext();
            var note = await db.AgentTaskLandNotifications.AsNoTracking().FirstOrDefaultAsync(n =>
                n.TaskId == ReviewTaskId && n.Kind == LandNotificationKind.TaskCompletion && n.QueueMessageId != null);
            if (note is null)
                return false;
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == note.QueueMessageId);
            row.DeliveryAttempts.ShouldBe(0);
            note.ConfirmedAt.ShouldBeNull();
            return true;
        }, "busy caller has the review completion queued and untyped", 180);
    }

    public async Task AssertReviewHeldAsync(string cut, int seconds = 180)
    {
        var barrier = cut switch
        {
            "settlement-before-save" => "settlement-before-save",
            "settlement-before-commit" => "settlement-before-commit",
            "queue-before-commit" => "queue-before-commit",
            "queue-inserted-before-outbox-link" => "queue-inserted",
            "queue-committed-before-wakeup" => "queue-committed-before-wakeup",
            "before-typing" => "queue-before-typing",
            "prompt-before-verdict" => "queue-before-verdict",
            "settlement-committed-before-enqueue" => "settlement-saved",
            _ => throw new ArgumentOutOfRangeException(nameof(cut)),
        };
        var barrierPath = Path.Combine(Root, barrier + ".barrier.json");
        try
        {
            await UntilAsync(() => Task.FromResult(File.Exists(barrierPath)), barrier, seconds);
        }
        catch (TimeoutException ex)
        {
            throw await ReviewDeliveryTimeoutAsync(ex, barrierPath);
        }
        await using var db = CreateContext();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == ReviewTaskId);
        if (cut is "settlement-before-save" or "settlement-before-commit")
        {
            task.Status.ShouldBe(AgentTaskStatus.Working);
            (await db.StageOutcomes.CountAsync(o => o.StageTaskId == ReviewTaskId)).ShouldBe(0);
            (await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == ReviewTaskId)).ShouldBe(0);
            return;
        }

        task.Status.ShouldBe(AgentTaskStatus.Succeeded);
        (await db.StageOutcomes.CountAsync(o => o.StageTaskId == ReviewTaskId && o.Outcome == StageOutcomeKind.Clean)).ShouldBe(1);
        var note = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n =>
            n.TaskId == ReviewTaskId && n.Kind == LandNotificationKind.TaskCompletion);
        if (cut == "settlement-committed-before-enqueue")
        {
            note.QueueMessageId.ShouldBeNull();
            (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == note.Id)).ShouldBe(0);
            return;
        }

        if (cut == "queue-before-commit")
        {
            (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == note.Id)).ShouldBe(0);
            note.QueueMessageId.ShouldBeNull();
            return;
        }

        var queued = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceLandNotificationId == note.Id);
        if (cut == "queue-inserted-before-outbox-link")
        {
            // The producer is held after the keyed insert commits and before it saves the link.
            // A concurrent reconcile may already have repaired QueueMessageId to that same row.
            if (note.QueueMessageId is Guid linked)
                linked.ShouldBe(queued.Id);
            queued.DeliveryAttempts.ShouldBe(0);
            note.ConfirmedAt.ShouldBeNull();
            HeldReviewQueueId = queued.Id;
            return;
        }

        note.QueueMessageId.ShouldBe(queued.Id);
        if (cut == "queue-committed-before-wakeup")
        {
            note.ConfirmedAt.ShouldBeNull();
            // The cut models a crash before any wakeup: nothing in the held child may have
            // claimed the row. A claimed row here is the race rc b8cbfb24 split-8 hit.
            queued.Status.ShouldBe(QueuedMessageStatus.Pending);
            queued.DeliveryAttempts.ShouldBe(0, "no in-child wakeup may claim the row before the kill");
            Directory.GetFiles(Root, "wakeup-dropped-completion-schedule-*.observation.json")
                .Select(path => JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("identity").GetGuid())
                .ShouldContain(queued.Id, "the queue-side completion flush for this row must be dropped by the cut");
            return;
        }

        if (cut == "before-typing")
        {
            queued.DeliveryAttempts.ShouldBeGreaterThan(0);
            note.ConfirmedAt.ShouldBeNull();
            (await db.TranscriptEntries.AnyAsync(p => p.AgentSessionId == CallerId && p.Kind == TranscriptKinds.UserPrompt
                && p.Text != null && p.Text.Contains("review-evidence="))).ShouldBeFalse();
            return;
        }

        note.ConfirmedAt.ShouldBeNull();
        (await db.TranscriptEntries.CountAsync(p => p.AgentSessionId == CallerId && p.Kind == TranscriptKinds.UserPrompt
            && p.Text != null && p.Text.Contains("review-evidence="))).ShouldBe(1);
    }

    public async Task AssertReviewSettlementRolledBackAsync()
    {
        // A separate connection after the worker's death must still see an open Review.
        await using var db = CreateContext();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == ReviewTaskId)).Status
            .ShouldBe(AgentTaskStatus.Working);
        (await db.StageOutcomes.CountAsync(o => o.StageTaskId == ReviewTaskId)).ShouldBe(0);
        (await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == ReviewTaskId
            && n.Kind == LandNotificationKind.TaskCompletion)).ShouldBe(0);
    }

    public async Task AssertReviewSettledOnceAfterScansAsync(ReviewReceipt receipt)
    {
        await AssertOnePromptAsync(receipt.Note);
        await using var db = CreateContext();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == ReviewTaskId)).Status
            .ShouldBe(AgentTaskStatus.Succeeded);
        (await db.StageOutcomes.CountAsync(o => o.StageTaskId == ReviewTaskId && o.Id == receipt.EvidenceId))
            .ShouldBe(1);
        (await db.StageOutcomes.CountAsync(o => o.StageTaskId == ReviewTaskId)).ShouldBe(1);
        (await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == ReviewTaskId
            && n.Kind == LandNotificationKind.TaskCompletion)).ShouldBe(1);
        var queued = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m =>
            m.SourceLandNotificationId == receipt.Note.Id);
        receipt.Note.QueueMessageId.ShouldBe(queued.Id);
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == ReviewTaskId
            && m.SourceLandNotificationId != null)).ShouldBe(1);
    }

    /// <summary>The Review settled once with one notification and one linked queue row, unconfirmed.</summary>
    public async Task AssertReviewSettledOnceHeldAsync()
    {
        await using var db = CreateContext();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == ReviewTaskId)).Status
            .ShouldBe(AgentTaskStatus.Succeeded);
        (await db.StageOutcomes.CountAsync(o => o.StageTaskId == ReviewTaskId && o.Outcome == StageOutcomeKind.Clean))
            .ShouldBe(1);
        (await db.StageOutcomes.CountAsync(o => o.StageTaskId == ReviewTaskId)).ShouldBe(1);
        var note = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n =>
            n.TaskId == ReviewTaskId && n.Kind == LandNotificationKind.TaskCompletion);
        note.ConfirmedAt.ShouldBeNull();
        var queued = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceLandNotificationId == note.Id);
        note.QueueMessageId.ShouldBe(queued.Id);
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == ReviewTaskId
            && m.SourceLandNotificationId != null)).ShouldBe(1);
    }

    public async Task SeedFalseReviewCandidateAsync(string arm)
    {
        await UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(Root, "queue-before-typing.barrier.json"))),
            "paused before native Review typing", 180);
        Guid noteId;
        await using (var db = CreateContext())
        {
            var note = await db.AgentTaskLandNotifications.SingleAsync(n =>
                n.TaskId == ReviewTaskId && n.Kind == LandNotificationKind.TaskCompletion);
            noteId = note.Id;
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceLandNotificationId == note.Id);
            var rendering = TaskCompletionNotification.TryReadDelivery(note.CompletionDeliveryJson);
            rendering.ShouldNotBeNull();
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            var wire = rendering.WireText;
            var floor = row.LastDeliveryBaselineSequence ?? 0;
            var seededId = Guid.NewGuid();
            if (arm == "old-time")
            {
                row.LastDeliveryBaselineSequence = null;
                row.LastDeliveryStartedAt = DateTime.UtcNow;
            }
            else if (arm == "old-sequence")
                row.LastDeliveryBaselineSequence = floor + 100;

            if (arm != "Sent-only")
            {
                var evidence = Regex.Match(wire, @"review-evidence=([0-9a-f]{32})").Groups[1].Value;
                var text = arm switch
                {
                    "wrong-id" => wire.Replace(evidence, new string('a', 32), StringComparison.Ordinal),
                    "wrong-sha" => wire.Replace(SourceSha, new string('b', 40), StringComparison.Ordinal),
                    "partial-middle" => wire.Length < 30 ? wire[..1] : string.Concat(wire.AsSpan(0, wire.Length / 3), wire.AsSpan(wire.Length * 2 / 3)),
                    _ => wire,
                };
                var sessionId = CallerId;
                if (arm == "wrong-session")
                    sessionId = (await db.AgentTasks.Where(t => t.Id == ReviewTaskId).Select(t => t.AgentSessionId).SingleAsync())!.Value;
                var timestamp = arm == "old-time" ? DateTime.UtcNow.AddHours(-2) : DateTime.UtcNow;
                db.TranscriptEntries.Add(new TranscriptEntry
                {
                    Id = seededId, AgentSessionId = sessionId, Sequence = floor + 40,
                    Kind = arm == "QueuedUserPrompt" ? TranscriptKinds.QueuedUserPrompt : TranscriptKinds.UserPrompt,
                    Text = text, Timestamp = timestamp, CreatedAt = timestamp,
                });
            }

            await db.SaveChangesAsync();
            using (var scope = _app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<AgentTaskLandNotificationService>()
                    .ReconcileAsync(noteId, CancellationToken.None);
            }
            (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == noteId)).ConfirmedAt.ShouldBeNull();
            if (arm is "old-time" or "old-sequence")
            {
                row.LastDeliveryBaselineSequence = floor;
                await db.SaveChangesAsync();
            }
            if (arm != "Sent-only")
                await db.TranscriptEntries.Where(t => t.Id == seededId).ExecuteDeleteAsync();
        }

        await using var after = CreateContext();
        var saved = await after.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == noteId);
        saved.ConfirmedAt.ShouldBeNull();
        saved.State.ShouldNotBe(LandNotificationState.Confirmed);
    }

    public async Task LandReviewedAsync(ReviewReceipt receipt)
    {
        var requestId = await RequestAsync(expectedSha: receipt.ReviewedSha, reviewEvidenceId: receipt.EvidenceId);
        await ReleaseExecutionAsync();
        var note = await ReceiptAsync(requestId: requestId, seconds: 180);
        await AssertRemoteAsync();
        await AssertOnePromptAsync(note);
        await using var db = CreateContext();
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        request.ExpectedSourceSha.ShouldBe(receipt.ReviewedSha);
        request.ReviewEvidenceId.ShouldBe(receipt.EvidenceId);
        var operation = await db.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.TaskId == TaskId);
        operation.ReviewedSourceSha.ShouldBe(receipt.ReviewedSha);
        operation.ReviewEvidenceId.ShouldBe(receipt.EvidenceId);
        operation.OriginalSourceSha.ShouldBe(receipt.ReviewedSha);
    }

    public async Task RefuseStaleReviewAsync(ReviewReceipt receipt)
    {
        var stale = (await GitAsync(Repository, "rev-parse", "HEAD")).Trim();
        stale.ShouldNotBe(receipt.ReviewedSha);
        // The delegate command in process (it replaced scripts/delegate.ps1 in unit 28 of the 2026-11-22 plan).
        var (exitCode, stdout, stderr) = await DelegateCommand.RunAsync(_address, _token, null,
            "land", TaskId.ToString(), "--expected-source-sha", stale, "--review-evidence-id", receipt.EvidenceId.ToString("D")).WaitAsync(TimeSpan.FromSeconds(60));
        exitCode.ShouldNotBe(0, stdout);
        var text = stdout + "\n" + stderr;
        text.ShouldContain("review_evidence_sha_mismatch");
        await File.WriteAllTextAsync(Path.Combine(Root, "stale-refusal.txt"),
            "expected=" + stale + " evidence=" + receipt.EvidenceId.ToString("D") + "\n" + text);
        await using var db = CreateContext();
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == TaskId)).ShouldBe(0);
        (await db.AgentTaskLandRequests.CountAsync(r => r.TaskId == TaskId)).ShouldBe(0);
        (await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == TaskId && n.Kind == LandNotificationKind.Outcome)).ShouldBe(0);
    }
}

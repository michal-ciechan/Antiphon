using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewOutboxNodeEffectsTests
{
    [Test]
    [Arguments(ReviewRunStatus.Closed)]
    [Arguments(ReviewRunStatus.Merged)]
    [Arguments(ReviewRunStatus.Failed)]
    public void Runs_inserted_in_terminal_state_capture_created_and_finished(ReviewRunStatus status)
    {
        using var db = CreateContext();
        var run = new ReviewRun { Id = Guid.NewGuid(), Status = status, Stage = ReviewStage.Done };
        db.ReviewRuns.Add(run);

        new ReviewOutboxCapture().Capture(db);

        var events = db.ReviewOutboxEvents.Local.OrderBy(row => row.Type).ToArray();
        events.Select(row => row.Type).ShouldBe(["review.run.created", "review.run.finished"]);
        events.ShouldAllBe(row => row.RunId == run.Id);
        events[1].Data.ShouldBe(events[0].Data);
        using var payload = JsonDocument.Parse(events[1].Data);
        payload.RootElement.GetProperty("status").GetString().ShouldBe(status.ToString());
        payload.RootElement.GetProperty("stage").GetString().ShouldBe("Done");
    }

    [Test]
    public void Family_topics_override_the_default_only_for_configured_families()
    {
        var settings = new ReviewKafkaEventSettings
        {
            Topic = "review-events",
            FamilyTopics = { ["FINDING"] = "review-findings", ["gate"] = "" },
        };

        settings.TopicFor("review.finding.raised").ShouldBe("review-findings");
        settings.TopicFor("review.finding.posted").ShouldBe("review-findings");
        settings.TopicFor("review.gate.opened").ShouldBe("review-events");
        settings.TopicFor("review.run.created").ShouldBe("review-events");
    }

    [Test]
    [Arguments("review.node.completed")]
    [Arguments("review.node.failed")]
    public async Task Terminal_node_events_link_only_retained_transcript_attempts(string type)
    {
        var runId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var location = new ReviewArtifactLocation(runId, executionId, 2, DateTime.UtcNow);
        var data = JsonSerializer.Serialize(new { id = executionId, artifactsUrl = "/scoped", outcome = "finished" });
        var store = new TranscriptListing(location, [new(3, "transcript"), new(2, "output"), new(1, "transcript")]);

        var enriched = await ReviewOutboxDispatcher.AttachTranscriptLinksAsync(runId, type, data, store, Find, CancellationToken.None);

        using var payload = JsonDocument.Parse(enriched);
        payload.RootElement.GetProperty("outcome").GetString().ShouldBe("finished");
        var links = payload.RootElement.GetProperty("transcripts").EnumerateArray().ToArray();
        links.Select(link => link.GetProperty("attempt").GetInt32()).ShouldBe([1, 3]);
        links[1].GetProperty("url").GetString().ShouldBe(
            $"/api/review-runs/{runId}/nodes/{executionId}/artifacts/transcript?attempt=3");

        store.Parts = [new(2, "output")];
        (await ReviewOutboxDispatcher.AttachTranscriptLinksAsync(runId, type, data, store, Find, CancellationToken.None))
            .ShouldBe(data);
        store.Parts = null;
        (await ReviewOutboxDispatcher.AttachTranscriptLinksAsync(runId, type, data, store, Find, CancellationToken.None))
            .ShouldBe(data);
        (await ReviewOutboxDispatcher.AttachTranscriptLinksAsync(runId, "review.node.started", data, store,
            (_, _, _) => throw new InvalidOperationException("Started events should skip the lookup."), CancellationToken.None))
            .ShouldBe(data);

        Task<ReviewArtifactLocation?> Find(Guid run, Guid execution, CancellationToken ct)
        {
            run.ShouldBe(runId);
            execution.ShouldBe(executionId);
            return Task.FromResult<ReviewArtifactLocation?>(location);
        }
    }

    [Test]
    [Arguments(ReviewNodeKind.Agent, true)]
    [Arguments(ReviewNodeKind.Decision, true)]
    [Arguments(ReviewNodeKind.Code, false)]
    public void Node_events_link_the_scoped_artifact_listing(ReviewNodeKind kind, bool hasArtifactLink)
    {
        using var db = CreateContext();
        var node = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = Guid.NewGuid(), Kind = kind, Status = ReviewNodeStatus.Succeeded,
        };
        ReviewOutboxCapture.CaptureNode(db, node);

        var row = db.ReviewOutboxEvents.Local.ShouldHaveSingleItem();
        row.Type.ShouldBe("review.node.completed");
        using var payload = JsonDocument.Parse(row.Data);
        payload.RootElement.GetProperty("artifactsUrl").GetString().ShouldBe(hasArtifactLink
            ? $"/api/review-runs/{node.RunId}/nodes/{node.Id}/artifacts"
            : null);
    }

    [Test]
    public void Policy_results_enqueue_structured_events_without_saving()
    {
        using var db = CreateContext();
        var node = new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = Guid.NewGuid(), NodeId = "policy", Iteration = 2 };
        var mismatch = new SimpleChangeMismatch("labels", "rules.yml", "tag", "unexpected", "^v", true);
        ReviewWorkflowExecutor.CaptureNodeEffects(new ReviewWorkflowExecutorStore(db), node, new SimpleChangeOutput(false, "repo", [], [], "pattern mismatch", [mismatch]));
        ReviewWorkflowExecutor.CaptureNodeEffects(new ReviewWorkflowExecutorStore(db), node, new ApprovalVerdict(true, ["labels requires a human"], [], "repo"));

        var events = db.ReviewOutboxEvents.Local.ToDictionary(row => row.Type);
        events.Count.ShouldBe(2);
        var rejected = events["review.simple_change.rejected"];
        rejected.RunId.ShouldBe(node.RunId);
        using var rejection = JsonDocument.Parse(rejected.Data);
        var details = rejection.RootElement.GetProperty("mismatches")[0];
        details.GetProperty("ruleId").GetString().ShouldBe("labels");
        details.GetProperty("key").GetString().ShouldBe("tag");
        details.GetProperty("value").GetString().ShouldBe("unexpected");
        using var decision = JsonDocument.Parse(events["review.needs_human.decided"].Data);
        decision.RootElement.GetProperty("needed").GetBoolean().ShouldBeTrue();
        decision.RootElement.GetProperty("reasons")[0].GetString().ShouldBe("labels requires a human");
    }

    [Test]
    public void Verifier_events_distinguish_drops_and_deduplicate_pending_inserts()
    {
        using var db = CreateContext();
        var node = new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = Guid.NewGuid(), NodeId = "verify", Iteration = 1 };
        var drop = new DroppedFinding("group", "check", "file.cs", "anchor", "disproved");
        var output = new VerifyOutput([], [drop, drop], true);
        ReviewWorkflowExecutor.CaptureNodeEffects(new ReviewWorkflowExecutorStore(db), node, output);
        ReviewWorkflowExecutor.CaptureNodeEffects(new ReviewWorkflowExecutorStore(db), node, output);

        var events = db.ReviewOutboxEvents.Local.ToArray();
        events.Length.ShouldBe(2);
        events.ShouldAllBe(row => row.Type == "review.finding.dropped_by_verifier" && row.RunId == node.RunId);
        using var first = JsonDocument.Parse(events[0].Data);
        using var second = JsonDocument.Parse(events[1].Data);
        first.RootElement.GetProperty("executionId").GetGuid().ShouldBe(node.Id);
        new[] { first.RootElement.GetProperty("index").GetInt32(), second.RootElement.GetProperty("index").GetInt32() }
            .Order().ShouldBe([0, 1]);
    }

    [Test]
    public void Thread_sync_captures_classified_replies_and_resolution_without_closing_a_blocker()
    {
        using var db = CreateContext();
        var run = new ReviewRun { Id = Guid.NewGuid() };
        var blocker = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", Severity = ReviewSeverity.Blocker,
            Status = ReviewFindingStatus.Open, ExternalCommentId = "root", ExternalThreadUrl = "https://example.test/thread",
        };
        db.Attach(blocker);
        var now = DateTime.UtcNow;
        ReviewThreadSync.Apply(run, [blocker],
            [new CodeHostReviewThread("thread", true, false, "src/file.cs", 1,
                [new("root", "antiphon", "finding", now, null), new("reply", "dev", "Fixed in abc1234", now, null)])],
            now, f => db.ReviewFindings.Add(f), e => db.ReviewFindingEvents.Add(e));
        new ReviewOutboxCapture().Capture(db);

        blocker.Status.ShouldBe(ReviewFindingStatus.WillFix);
        var events = db.ReviewOutboxEvents.Local.ToDictionary(row => row.Type);
        events.Count.ShouldBe(3);
        using var reply = JsonDocument.Parse(events["review.finding.reply_received"].Data);
        reply.RootElement.GetProperty("action").GetString().ShouldBe("Fixed");
        reply.RootElement.GetProperty("importedCommentId").GetString().ShouldBe("reply");
        reply.RootElement.GetProperty("text").ValueKind.ShouldBe(JsonValueKind.Null);
        using var resolution = JsonDocument.Parse(events["review.finding.thread_resolved"].Data);
        resolution.RootElement.GetProperty("threadId").GetString().ShouldBe("thread");
        resolution.RootElement.GetProperty("source").GetString().ShouldBe("code_host");
    }

    /// <summary>
    /// GitHub #269: raised and posted carry the finding's title (capped), file, line range and the head of the round that raised it;
    /// status_changed carries the latest round's head. Tracked rounds count, and so do stored ones passed in (a person's response
    /// loads the run row only).
    /// </summary>
    [Test]
    public void C269_finding_events_carry_the_title_location_and_head_commit()
    {
        using var db = CreateContext();
        var runId = Guid.NewGuid();
        db.Attach(new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, HeadSha = "head-one" });
        db.Attach(new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 2, Round = 2, HeadSha = "head-two" });
        db.Add(new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = runId, Key = "F5", CheckId = "ticket.001", Severity = ReviewSeverity.Major, RoundRaised = 1,
            Title = new string('t', ReviewOutboxCapture.MaxTitleLength + 50), FilePath = "src/Foo.cs", LineStart = 42, LineEnd = 44,
            Posted = true, PostingMode = "inline",
        });
        new ReviewOutboxCapture().Capture(db);

        foreach (var type in new[] { "review.finding.raised", "review.finding.posted" })
        {
            using var data = JsonDocument.Parse(db.ReviewOutboxEvents.Local.Single(row => row.Type == type).Data);
            var root = data.RootElement;
            root.GetProperty("title").GetString()!.Length.ShouldBe(ReviewOutboxCapture.MaxTitleLength, type);
            (root.GetProperty("filePath").GetString(), root.GetProperty("lineStart").GetInt32(), root.GetProperty("lineEnd").GetInt32())
                .ShouldBe(("src/Foo.cs", 42, 44), type);
            root.GetProperty("headSha").GetString().ShouldBe("head-one", $"{type}: the head of the round that raised it");
        }

        using var stored = CreateContext();
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = runId, Key = "F5", Title = "Lost update", FilePath = "src/Foo.cs", LineStart = 42, RoundRaised = 1,
        };
        stored.Attach(finding);
        finding.Status = ReviewFindingStatus.Fixed;
        new ReviewOutboxCapture().Capture(stored, [new(runId, 1, 1, "head-one"), new(runId, 2, 2, "head-two"), new(runId, 3, 3, null)]);
        using var changed = JsonDocument.Parse(stored.ReviewOutboxEvents.Local.Single(row => row.Type == "review.finding.status_changed").Data);
        (changed.RootElement.GetProperty("headSha").GetString(), changed.RootElement.GetProperty("title").GetString(), changed.RootElement.GetProperty("lineEnd").ValueKind)
            .ShouldBe(("head-two", "Lost update", JsonValueKind.Null), "the latest round with a pinned head");
    }

    [Test]
    public void Thread_sync_captures_a_reopen_even_for_an_accepted_finding()
    {
        using var db = CreateContext();
        var run = new ReviewRun { Id = Guid.NewGuid() };
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", ExternalCommentId = "root",
            ObservedResolvedThreadId = "thread", Status = ReviewFindingStatus.Accepted,
        };
        db.Attach(finding);
        var now = DateTime.UtcNow;
        var thread = new CodeHostReviewThread("thread", false, false, "src/file.cs", 1,
            [new("root", "antiphon", "finding", now, null)]);
        ReviewThreadSync.Apply(run, [finding], [thread], now, _ => { }, _ => { });
        new ReviewOutboxCapture().Capture(db);
        finding.ObservedResolvedThreadId.ShouldBeNull();
        finding.Status.ShouldBe(ReviewFindingStatus.Open);
        var row = db.ReviewOutboxEvents.Local.Single(row => row.Type == "review.finding.thread_reopened");
        row.Type.ShouldBe("review.finding.thread_reopened");
        using var change = JsonDocument.Parse(row.Data);
        change.RootElement.GetProperty("threadId").GetString().ShouldBe("thread");
    }

    [Test]
    [Arguments("inline")]
    [Arguments("proxy_thread")]
    [Arguments("summary")]
    [Arguments("external_thread")]
    public void Posting_mode_is_captured_on_the_posted_transition(string mode)
    {
        using var db = CreateContext();
        var finding = new ReviewFinding { Id = Guid.NewGuid(), RunId = Guid.NewGuid(), Key = "F1" };
        db.Attach(finding);
        finding.Posted = true;
        finding.PostingMode = mode;
        new ReviewOutboxCapture().Capture(db);

        var row = db.ReviewOutboxEvents.Local.ShouldHaveSingleItem();
        row.Type.ShouldBe("review.finding.posted");
        using var payload = JsonDocument.Parse(row.Data);
        payload.RootElement.GetProperty("postingMode").GetString().ShouldBe(mode);
    }

    [Test]
    [Arguments(ReviewNodeStatus.Waiting)]
    [Arguments(ReviewNodeStatus.Pending)]
    public void Node_start_is_captured_only_on_first_start(ReviewNodeStatus pausedStatus)
    {
        using var db = CreateContext();
        var node = new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = Guid.NewGuid(), NodeId = "reviewer" };
        var capture = new ReviewOutboxCapture();
        db.Attach(node);

        node.StartedAt = DateTime.UtcNow;
        node.Status = ReviewNodeStatus.Running;
        capture.Capture(db);
        db.ReviewOutboxEvents.Local.ShouldHaveSingleItem().Type.ShouldBe("review.node.started");

        db.ChangeTracker.Clear();
        node.Status = pausedStatus;
        db.Attach(node);
        node.Status = ReviewNodeStatus.Running;
        capture.Capture(db);
        db.ReviewOutboxEvents.Local.ShouldBeEmpty();

        node.Status = ReviewNodeStatus.Succeeded;
        capture.Capture(db);
        db.ReviewOutboxEvents.Local.ShouldHaveSingleItem().Type.ShouldBe("review.node.completed");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void Internal_fan_out_requeue_preserves_stage_events(bool stageChanges)
    {
        using var db = CreateContext();
        var run = new ReviewRun { Id = Guid.NewGuid(), Status = ReviewRunStatus.Running, Stage = ReviewStage.Review };
        var fanOut = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "review", Kind = ReviewNodeKind.FanOut,
            Status = ReviewNodeStatus.Running, StartedAt = DateTime.UtcNow,
        };
        db.Attach(run);
        db.Attach(fanOut);
        run.Status = ReviewRunStatus.Queued;
        fanOut.Status = ReviewNodeStatus.Waiting;
        if (stageChanges)
            run.Stage = ReviewStage.Intake;
        new ReviewOutboxCapture().Capture(db);

        if (stageChanges)
            db.ReviewOutboxEvents.Local.ShouldHaveSingleItem().Type.ShouldBe("review.run.status_changed");
        else
            db.ReviewOutboxEvents.Local.ShouldBeEmpty();
    }

    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);

    private sealed class TranscriptListing(ReviewArtifactLocation expected, IReadOnlyList<ReviewArtifactPart> parts)
        : IReviewArtifactStore
    {
        public IReadOnlyList<ReviewArtifactPart>? Parts { get; set; } = parts;
        public bool Enabled => true;
        public int MaxBytes => throw new NotSupportedException();
        public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct)
        {
            location.ShouldBe(expected);
            return Task.FromResult(Parts ?? throw new IOException());
        }
        public Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}

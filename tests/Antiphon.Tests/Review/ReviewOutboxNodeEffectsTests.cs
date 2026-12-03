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
        ReviewWorkflowExecutor.CaptureNodeEffects(db, node, new SimpleChangeOutput(false, "repo", [], [], "pattern mismatch", [mismatch]));
        ReviewWorkflowExecutor.CaptureNodeEffects(db, node, new ApprovalVerdict(true, ["labels requires a human"], [], "repo"));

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
        ReviewWorkflowExecutor.CaptureNodeEffects(db, node, output);
        ReviewWorkflowExecutor.CaptureNodeEffects(db, node, output);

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

    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
}

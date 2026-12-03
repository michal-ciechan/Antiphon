using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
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

    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
}

using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GH-63 remainder 2: a push commits iteration 2 while the Prompt's model call is in flight. The stale answer
    /// is discarded: the Prompt row ends Skipped with no output or cost, and Publish never posts for the old head.
    /// The fixture parks the run (AwaitingFixes) instead of queueing it, so iteration 2 is not walked here.
    /// </summary>
    [Test]
    public async Task C2110_R2_pg_superseded_prompt_completion_cannot_publish_for_the_old_head()
    {
        const int number = 21143;
        var marker = $"SUPERSEDE_{Guid.NewGuid():N}";
        var pr = factory.Host.Open(number, "Prompt fixture", "dana", BaseSha, HeadSha, Files, Diff);
        var candidate = PublishCandidate("A", "Kept finding", 13);
        var runId = Guid.Empty;
        var answered = 0;
        factory.Completions.Prompted = async (request, options, ct) =>
        {
            if (!request.Instructions.Contains(marker, StringComparison.Ordinal))
                return null;

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = await db.ReviewRuns.SingleAsync(r => r.Id == runId, ct);
            db.ReviewIterations.Add(new ReviewIteration
            {
                Id = Guid.NewGuid(), RunId = runId, Iteration = 2, Round = 1, Trigger = "synchronize", BaseSha = BaseSha,
                HeadSha = "new-head-sha", StartedAt = DateTime.UtcNow,
            });
            run.Status = ReviewRunStatus.AwaitingFixes;
            await db.SaveChangesAsync(ct);
            Interlocked.Increment(ref answered);
            return new CompletionResult("{\"summary\":\"STALE_OVERVIEW\"}", new DecisionUsage(10, 5), 0.05m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "model-x"));
        };

        try
        {
            var graph = PromptGraph(["collate", "verify", ComposeId], routed: true);
            var prompt = graph.Node(ComposeId)!;
            graph = graph with
            {
                Nodes = graph.Nodes.Select(n => n.Id != ComposeId ? n : prompt with
                {
                    Params = new Dictionary<string, object?>(prompt.Params) { ["prompt"] = $"{marker}: summarise {{{{input.verify}}}}." },
                }).ToList(),
            };
            await WalkPublishAsync(number, graph,
            [
                Producer("collate", ReviewNodeKind.Join, 1, new CollateOutput([candidate], [], [])),
                Producer("verify", ReviewNodeKind.Completion, 2, new VerifyOutput(["A"], [], true)),
            ], arrange: run => runId = run.Id);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }

        answered.ShouldBe(1, "the prompt's model call ran once, under iteration 1");
        await using var reader = factory.Services.CreateAsyncScope();
        var store = reader.ServiceProvider.GetRequiredService<AppDbContext>();
        var nodes = await store.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == runId).ToListAsync();
        var compose = nodes.Where(n => n.NodeId == ComposeId).ShouldHaveSingleItem();
        compose.Status.ShouldBe(ReviewNodeStatus.Skipped, compose.Summary);
        compose.Summary.ShouldBe("superseded by iteration 2");
        compose.OutputJson.ShouldBeNull("the stale answer is not stored");
        compose.CostUsd.ShouldBe(0m, "the stale answer is not charged to the run");
        compose.Model.ShouldBeNull();
        nodes.ShouldNotContain(n => n.NodeId == "publish", "Publish never starts for the superseded iteration");
        (await store.ReviewRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.CostUsd).SingleAsync()).ShouldBe(0m);
        pr.Reviews.ShouldBeEmpty("nothing is posted for the old head");
    }
}

using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #328: another writer changes the run's status (no new iteration) while a step runs. The step's result is not thrown away
    /// while the walk goes on past it: the node goes back to Pending with why, nothing after it starts, and when the run is queued again
    /// the next walk runs the node again and then carries on. Here the writer parks the run, so the test decides when it is walked again.
    /// </summary>
    [Test]
    public async Task C328_a_step_interrupted_by_a_status_change_runs_again_when_the_walk_resumes()
    {
        const int number = 32811;
        var marker = $"INTERRUPT_{Guid.NewGuid():N}";
        var pr = factory.Host.Open(number, "Prompt fixture", "dana", BaseSha, HeadSha, Files, Diff);
        var candidate = PublishCandidate("A", "Kept finding", 13);
        var runId = Guid.Empty;
        var answered = 0;
        factory.Completions.Prompted = async (request, options, ct) =>
        {
            if (!request.Instructions.Contains(marker, StringComparison.Ordinal))
                return null;
            var call = Interlocked.Increment(ref answered);
            if (call == 1)
            {
                await using var scope = factory.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var run = await db.ReviewRuns.SingleAsync(r => r.Id == runId, ct);
                run.Status = ReviewRunStatus.AwaitingFixes;
                await db.SaveChangesAsync(ct);
            }

            return new CompletionResult($"{{\"summary\":\"{(call == 1 ? "FIRST" : "SECOND")}_OVERVIEW\"}}", new DecisionUsage(10, 5), 0.05m, "actual",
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

            await using (var reader = factory.Services.CreateAsyncScope())
            {
                var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
                var nodes = await db.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == runId).ToListAsync();
                var interrupted = nodes.Where(n => n.NodeId == ComposeId).ShouldHaveSingleItem();
                interrupted.Status.ShouldBe(ReviewNodeStatus.Pending, interrupted.Summary);
                interrupted.Summary.ShouldBe("interrupted: the run became AwaitingFixes during this step; it runs again when the walk resumes");
                interrupted.OutputJson.ShouldBeNull("the interrupted answer is not stored");
                interrupted.StartedAt.ShouldBeNull();
                nodes.ShouldNotContain(n => n.NodeId == "publish", "nothing after the interrupted step starts");
            }

            // The run is queued again (a recheck, the next pass): the walk resumes at the interrupted step.
            await using (var writer = factory.Services.CreateAsyncScope())
            {
                var db = writer.ServiceProvider.GetRequiredService<AppDbContext>();
                var run = await db.ReviewRuns.SingleAsync(r => r.Id == runId);
                run.Status = ReviewRunStatus.Queued;
                await db.SaveChangesAsync();
            }

            using var deadline = new CancellationTokenSource(StepTimeout);
            var executor = factory.Services.GetServices<IHostedService>().OfType<ReviewWorkflowExecutor>().Single();
            await executor.RunPendingAsync(deadline.Token);
            await using var check = factory.Services.CreateAsyncScope();
            var store = check.ServiceProvider.GetRequiredService<AppDbContext>();
            while (await store.ReviewRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.Status).SingleAsync(deadline.Token)
                       is ReviewRunStatus.Queued or ReviewRunStatus.Running)
                await Task.Delay(25, deadline.Token);

            answered.ShouldBe(2, "the interrupted step's model call ran again");
            var after = await store.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == runId).ToListAsync();
            var compose = after.Where(n => n.NodeId == ComposeId).ShouldHaveSingleItem();
            compose.Status.ShouldBe(ReviewNodeStatus.Succeeded, compose.Summary);
            compose.OutputJson!.ShouldContain("SECOND_OVERVIEW");
            after.ShouldContain(n => n.NodeId == "publish" && n.Status == ReviewNodeStatus.Succeeded, "the walk carried on after the step ran again");
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }
}

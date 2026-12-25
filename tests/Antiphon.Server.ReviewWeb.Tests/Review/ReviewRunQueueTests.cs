using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #293: a queued run's place in the executor's queue and what it waits for, in words.</summary>
[Category("Unit")]
public sealed class ReviewRunQueueTests
{
    [Test]
    public void Each_queued_run_gets_its_place_and_the_live_runs_ahead_of_it()
    {
        var (live1, live2, eval) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var places = ReviewRunQueue.Places([new(live1, false), new(live2, false), new(eval, true)]);

        places[live1].ShouldBe(new ReviewRunQueueDto(1, 0, 0, "next: the review executor walks it on its next pass"));
        places[live2].ShouldBe(new ReviewRunQueueDto(2, 1, 1, "1 queued run ahead"));
        places[eval].ShouldBe(new ReviewRunQueueDto(3, 2, 2, "2 queued runs ahead, 2 of them live: live reviews go before eval and dry runs"));
    }

    [Test]
    public void A_run_past_one_pass_says_it_waits_for_a_later_pass()
    {
        var queue = Enumerable.Range(0, IReviewWorkflowExecutorStore.MaxRunsPerPass + 1).Select(_ => new ReviewQueuedRun(Guid.NewGuid(), true)).ToList();

        var places = ReviewRunQueue.Places(queue);

        places[queue[^2].Id].Waiting.ShouldBe("19 queued runs ahead");
        places[queue[^1].Id].Waiting.ShouldBe("20 queued runs ahead; the executor takes 20 runs per pass, so it waits for a later pass");
    }
}

/// <summary>
/// GitHub #293: the runs list and a run's detail carry each queued run's place, in the executor's claim order (CARD-2524: a newer live
/// run before an older eval run). The executor stays off, so the queue holds still.
/// </summary>
[Category("Integration")]
[ClassDataSource<ReviewBotRoundLimitGateHoldTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewRunQueueApiTests(ReviewBotRoundLimitGateHoldTests.Factory factory)
{
    private static readonly DateTime SeedTime = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_list_and_the_detail_place_a_newer_live_run_before_an_older_eval_run(CancellationToken ct)
    {
        var eval = await SeedAsync(293001, ReviewRunStatus.Queued, SeedTime, evalId: "eval-293", ct);
        var live = await SeedAsync(293002, ReviewRunStatus.Queued, SeedTime.AddMinutes(10), evalId: null, ct);
        var running = await SeedAsync(293003, ReviewRunStatus.Running, SeedTime, evalId: null, ct);
        using var client = factory.CreateClient();

        var list = await client.GetFromJsonAsync<JsonElement>("/api/review-runs?repo=acme/queue", ct);

        var items = list.GetProperty("items").EnumerateArray().ToDictionary(i => Guid.Parse(i.GetProperty("id").GetString()!));
        Place(items[live]).ShouldBe((1, 0, 0));
        Place(items[eval]).ShouldBe((2, 1, 1));
        items[eval].GetProperty("queue").GetProperty("waiting").GetString()
            .ShouldBe("1 queued run ahead, 1 of them live: live reviews go before eval and dry runs");
        items[running].TryGetProperty("queue", out _).ShouldBeFalse("only a queued run has a place");

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{eval}", ct);
        Place(detail).ShouldBe((2, 1, 1));
    }

    private static (int, int, int) Place(JsonElement run)
    {
        var queue = run.GetProperty("queue");
        return (queue.GetProperty("position").GetInt32(), queue.GetProperty("ahead").GetInt32(), queue.GetProperty("liveAhead").GetInt32());
    }

    private async Task<Guid> SeedAsync(int number, ReviewRunStatus status, DateTime updated, string? evalId, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var definition = ReviewWorkflowYaml.LoadDefault();
        var hash = definition.Hash();
        var revision = await db.ReviewWorkflowRevisions.SingleOrDefaultAsync(row => row.Hash == hash, ct);
        if (revision is null)
        {
            revision = new ReviewWorkflowRevision
            {
                Id = Guid.NewGuid(), Name = definition.Name, Hash = hash, CreatedAt = SeedTime,
                GraphJson = JsonSerializer.SerializeToNode(ReviewWorkflowService.ToDto(definition, null), ReviewWorkflowService.GraphJsonOptions)!.ToJsonString(),
            };
            db.ReviewWorkflowRevisions.Add(revision);
            await db.SaveChangesAsync(ct);
        }

        var runId = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/queue", PrNumber = number, Title = $"PR {number}",
            AuthorLogin = "author", BaseRef = "main", HeadRef = $"fix/pr-{number}", BaseSha = new string('a', 40), HeadSha = new string('b', 40),
            CreatedAt = SeedTime,
        };
        db.ReviewRuns.Add(new ReviewRun
        {
            Id = runId, Subject = subject, SubjectId = subject.Id, Status = status, Stage = ReviewStage.Intake, WaitingOn = ReviewWaitingOn.Bot,
            Round = 1, WorkflowRevisionId = revision.Id, WorkflowHash = hash, WorkflowName = definition.Name, StartedAt = SeedTime, UpdatedAt = updated,
            DryRun = evalId is not null, EvalId = evalId, EvalSuite = evalId is null ? null : "suite", EvalCase = evalId is null ? null : $"case-{number}",
            Iterations =
            [
                new ReviewIteration
                {
                    Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = evalId is null ? "opened" : $"eval:{evalId}:base/case-{number}",
                    HeadSha = subject.HeadSha, BaseSha = subject.BaseSha, StartedAt = SeedTime,
                },
            ],
        });
        await db.SaveChangesAsync(ct);
        return runId;
    }
}

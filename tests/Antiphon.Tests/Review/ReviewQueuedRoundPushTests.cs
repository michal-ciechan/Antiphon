using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #291: a push onto a round still queued at intake (it reviewed nothing) starts the new head as that same round, and the
/// new intake says so; a push onto a round that started is the next round, as before. The executor stays off.
/// </summary>
[Category("Integration")]
[ClassDataSource<ReviewBotRoundLimitGateHoldTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewQueuedRoundPushTests(ReviewBotRoundLimitGateHoldTests.Factory factory)
{
    private const string Repo = "acme/queued";
    private static readonly string BaseSha = new('a', 40);
    private static readonly string FirstHead = new('b', 40);
    private static readonly string PushedHead = new('c', 40);
    private static readonly DateTime SeedTime = new(2026, 12, 16, 12, 1, 51, DateTimeKind.Utc);
    private static int _nextPr = 291000;

    [Test]
    public async Task GH291_a_push_onto_a_round_still_queued_at_intake_keeps_the_round(CancellationToken ct)
    {
        var (runId, pr) = await SeedAsync(started: false, ct);
        pr.Push(PushedHead, [], "");

        await RefreshAsync(runId, ct);

        var run = await RunAsync(runId, ct);
        run.Round.ShouldBe(1, "round 1 reviewed nothing");
        run.BotOnlyRounds.ShouldBe(0);
        var latest = run.Iterations.MaxBy(i => i.Iteration).ShouldNotBeNull();
        (latest.Iteration, latest.Round, latest.Trigger, latest.HeadSha).ShouldBe((2, 1, "push", PushedHead));
        run.Nodes.Single(n => n.NodeId == ReviewIntake.NodeId && n.Iteration == 2).Summary.ShouldNotBeNull()
            .ShouldContain("round 1 was still queued and reviewed nothing, so this head is reviewed as round 1");
    }

    [Test]
    public async Task GH291_a_push_onto_a_round_that_started_is_the_next_round(CancellationToken ct)
    {
        var (runId, pr) = await SeedAsync(started: true, ct);
        pr.Push(PushedHead, [], "");

        await RefreshAsync(runId, ct);

        var run = await RunAsync(runId, ct);
        run.Round.ShouldBe(2);
        run.Iterations.MaxBy(i => i.Iteration).ShouldNotBeNull().Round.ShouldBe(2);
        run.Nodes.Single(n => n.NodeId == ReviewIntake.NodeId && n.Iteration == 2).Summary.ShouldNotBeNull()
            .ShouldNotContain("reviewed nothing");
    }

    private async Task RefreshAsync(Guid runId, CancellationToken ct)
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsync($"/api/review-runs/{runId}/refresh", null, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>A queued round-1 run whose iteration 1 intook <see cref="FirstHead"/>; <paramref name="started"/> adds a delta that ran.</summary>
    private async Task<(Guid RunId, ScriptedPr Pr)> SeedAsync(bool started, CancellationToken ct)
    {
        var number = Interlocked.Increment(ref _nextPr);
        var pr = factory.Host.Open(number, "Add editorconfig", "author", BaseSha, FirstHead, [], "");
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
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // The other test seeded the same revision first.
                db.ChangeTracker.Clear();
                revision = await db.ReviewWorkflowRevisions.SingleAsync(row => row.Hash == hash, ct);
            }
        }

        var runId = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = Repo, PrNumber = number, Title = "Add editorconfig",
            AuthorLogin = "author", BaseRef = "main", HeadRef = $"chore/pr-{number}", BaseSha = BaseSha, HeadSha = FirstHead,
            CreatedAt = SeedTime,
        };
        List<ReviewNodeExecution> nodes =
        [
            new()
            {
                Id = Guid.NewGuid(), RunId = runId, NodeId = ReviewIntake.NodeId, Kind = ReviewNodeKind.Code, Iteration = 1,
                Sequence = 1, Status = ReviewNodeStatus.Succeeded, StartedAt = SeedTime, CompletedAt = SeedTime,
            },
        ];
        if (started)
        {
            nodes.Add(new()
            {
                Id = Guid.NewGuid(), RunId = runId, NodeId = "delta", Kind = ReviewNodeKind.Code, Iteration = 1, Sequence = 2,
                Status = ReviewNodeStatus.Succeeded, StartedAt = SeedTime, CompletedAt = SeedTime,
            });
        }

        db.ReviewRuns.Add(new ReviewRun
        {
            Id = runId, Subject = subject, SubjectId = subject.Id, Status = ReviewRunStatus.Queued, Stage = started ? ReviewStage.Categorise : ReviewStage.Intake,
            WaitingOn = ReviewWaitingOn.Bot, Round = 1, BotOnlyRounds = 0,
            WorkflowRevisionId = revision.Id, WorkflowHash = hash, WorkflowName = definition.Name,
            StartedAt = SeedTime, UpdatedAt = SeedTime,
            Iterations =
            [
                new ReviewIteration
                {
                    Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened",
                    HeadSha = FirstHead, BaseSha = BaseSha, StartedAt = SeedTime,
                },
            ],
            Nodes = nodes,
        });
        await db.SaveChangesAsync(ct);
        return (runId, pr);
    }

    private async Task<ReviewRun> RunAsync(Guid runId, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ReviewRuns.AsNoTracking()
            .Include(run => run.Iterations)
            .Include(run => run.Nodes)
            .SingleAsync(run => run.Id == runId, ct);
    }
}

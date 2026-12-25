using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2479 (GitHub #277): an update-only refresh must not post "review is behind, comment /antiphon recheck" while a round
/// for the new head is already on its way: the parked wait took the push and the run is queued for the next iteration, or
/// the next iteration's intake has not read the head yet. The executor stays off, so the seeded state holds.
/// </summary>
[Category("Integration")]
[ClassDataSource<ReviewRoundComingBehindTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewRoundComingBehindTests(ReviewRoundComingBehindTests.Factory factory)
{
    private const string Repo = "acme/round-coming";
    private static readonly string BaseSha = new('a', 40);
    private static readonly string ReviewedHead = new('b', 40);
    private static readonly string PushedHead = new('c', 40);
    private static readonly DateTime SeedTime = new(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
    private static int _nextPr = 247900;
    private static readonly SemaphoreSlim RevisionGate = new(1, 1);

    [Test]
    public async Task A_wait_that_took_the_push_posts_no_recheck_notice_before_the_next_iteration(CancellationToken ct)
    {
        var seeded = await SeedAsync(Shape.WaitTookPush, ct);
        seeded.Pr.Push(PushedHead, [], "");

        await RefreshUpdateOnlyAsync(seeded, ct);
        // A second event in the same window (the bot's own thread replies in the report) still posts nothing.
        await RefreshUpdateOnlyAsync(seeded, ct);

        AnnouncesBehind(seeded.Pr).ShouldBeFalse();
        (await RunAsync(seeded.RunId, ct)).BehindHeadSha.ShouldBeNull();
        var status = seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, PushedHead).ShouldNotBeNull();
        status.State.ShouldBe(CodeHostStatusState.Pending);
        status.Description.ShouldNotBe(ReviewService.BehindDescription);
        status.Description.ShouldStartWith("New commits; the next review round");
    }

    [Test]
    public async Task A_next_iteration_whose_intake_has_not_run_posts_no_recheck_notice(CancellationToken ct)
    {
        var seeded = await SeedAsync(Shape.NextIntakePending, ct);
        seeded.Pr.Push(PushedHead, [], "");

        await RefreshUpdateOnlyAsync(seeded, ct);

        AnnouncesBehind(seeded.Pr).ShouldBeFalse();
        (await RunAsync(seeded.RunId, ct)).BehindHeadSha.ShouldBeNull();
        seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, PushedHead).ShouldNotBeNull()
            .Description.ShouldNotBe(ReviewService.BehindDescription);
    }

    [Test]
    public async Task A_parked_wait_with_no_round_coming_still_posts_the_recheck_notice_once(CancellationToken ct)
    {
        var seeded = await SeedAsync(Shape.Parked, ct);
        seeded.Pr.Push(PushedHead, [], "");

        await RefreshUpdateOnlyAsync(seeded, ct);
        await RefreshUpdateOnlyAsync(seeded, ct);

        seeded.Pr.Read(pr => pr.ConversationReplies.Count(reply => reply.Contains("/antiphon recheck", StringComparison.Ordinal))).ShouldBe(1);
        (await RunAsync(seeded.RunId, ct)).BehindHeadSha.ShouldBe(PushedHead);
        seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, PushedHead).ShouldNotBeNull()
            .Description.ShouldBe(ReviewService.BehindDescription);
    }

    /// <summary>Review D-1: the poller's debounced round failed. The head is announced as behind once, however often it is told.</summary>
    [Test]
    public async Task A_missed_debounced_round_announces_the_head_as_behind_once(CancellationToken ct)
    {
        var seeded = await SeedAsync(Shape.Parked, ct);
        seeded.Pr.Push(PushedHead, [], "");

        await AnnounceMissedRoundAsync(seeded, ct);
        await AnnounceMissedRoundAsync(seeded, ct);

        seeded.Pr.Read(pr => pr.ConversationReplies.Count(reply => reply.Contains("/antiphon recheck", StringComparison.Ordinal))).ShouldBe(1);
        (await RunAsync(seeded.RunId, ct)).BehindHeadSha.ShouldBe(PushedHead);
        seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, PushedHead).ShouldNotBeNull()
            .Description.ShouldBe(ReviewService.BehindDescription);
    }

    /// <summary>Review D-1: a failed refresh after the round got under way (the wait took the push) announces nothing.</summary>
    [Test]
    public async Task A_missed_debounced_round_whose_round_is_under_way_announces_nothing(CancellationToken ct)
    {
        var seeded = await SeedAsync(Shape.WaitTookPush, ct);
        seeded.Pr.Push(PushedHead, [], "");

        await AnnounceMissedRoundAsync(seeded, ct);

        AnnouncesBehind(seeded.Pr).ShouldBeFalse();
        (await RunAsync(seeded.RunId, ct)).BehindHeadSha.ShouldBeNull();
        seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, PushedHead).ShouldBeNull();
    }

    private async Task AnnounceMissedRoundAsync(Seeded seeded, CancellationToken ct)
    {
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon");
        await scope.ServiceProvider.GetRequiredService<ReviewService>().AnnounceMissedRoundAsync(seeded.RunId, PushedHead, ct);
    }

    private static bool AnnouncesBehind(ScriptedPr pr) => pr.Read(item => item.ConversationReplies.Any(reply =>
        reply.Contains("review is behind", StringComparison.Ordinal) || reply.Contains("/antiphon recheck", StringComparison.Ordinal)));

    private async Task RefreshUpdateOnlyAsync(Seeded seeded, CancellationToken ct)
    {
        var fresh = await factory.Host.GetPullRequestAsync(new CodeHostTarget("github", ReviewHost.GitHub, Repo, seeded.Number), ct);
        // The poller calls this outside a request. A raw scope has no HTTP user, so ReviewViewer cannot resolve.
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon");
        await scope.ServiceProvider.GetRequiredService<ReviewService>().RefreshAsync(seeded.RunId, null, ct, fresh: fresh, updateOnly: true);
    }

    private enum Shape
    {
        /// <summary>await-fixes is parked; nothing has decided a round.</summary>
        Parked,

        /// <summary>await-fixes completed with <c>push</c>; the run is queued and the executor has not started the next iteration.</summary>
        WaitTookPush,

        /// <summary>The executor started iteration 2 for the push; its intake is still pending.</summary>
        NextIntakePending,
    }

    private async Task<Seeded> SeedAsync(Shape shape, CancellationToken ct)
    {
        var number = Interlocked.Increment(ref _nextPr);
        var pr = factory.Host.Open(number, "Round coming", "author", BaseSha, ReviewedHead, [], "");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var definition = ReviewWorkflowYaml.LoadDefault();
        var hash = definition.Hash();
        await RevisionGate.WaitAsync(ct);
        ReviewWorkflowRevision? revision;
        try
        {
            revision = await db.ReviewWorkflowRevisions.SingleOrDefaultAsync(row => row.Hash == hash, ct);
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
        }
        finally
        {
            RevisionGate.Release();
        }

        var runId = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = Repo, PrNumber = number, Title = "Round coming",
            AuthorLogin = "author", BaseRef = "main", HeadRef = $"fix/pr-{number}", BaseSha = BaseSha, HeadSha = ReviewedHead,
            CreatedAt = SeedTime,
        };
        var parked = shape == Shape.Parked;
        var run = new ReviewRun
        {
            Id = runId, Subject = subject, SubjectId = subject.Id,
            Status = parked ? ReviewRunStatus.AwaitingFixes : ReviewRunStatus.Queued,
            Stage = parked ? ReviewStage.AwaitingFixes : shape == Shape.NextIntakePending ? ReviewStage.Intake : ReviewStage.AwaitingFixes,
            WaitingOn = parked ? ReviewWaitingOn.Author : ReviewWaitingOn.Bot,
            Round = shape == Shape.NextIntakePending ? 2 : 1,
            WorkflowRevisionId = revision.Id, WorkflowHash = hash, WorkflowName = definition.Name,
            StartedAt = SeedTime, UpdatedAt = SeedTime,
            Iterations =
            [
                new ReviewIteration
                {
                    Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened",
                    HeadSha = ReviewedHead, BaseSha = BaseSha, StartedAt = SeedTime,
                },
            ],
            Nodes =
            [
                new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, NodeId = ReviewIntake.NodeId, Kind = ReviewNodeKind.Code, Iteration = 1,
                    Sequence = 1, Status = ReviewNodeStatus.Succeeded, StartedAt = SeedTime, CompletedAt = SeedTime,
                },
                new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, NodeId = "route", Kind = ReviewNodeKind.Code, Iteration = 1, Sequence = 2,
                    Status = ReviewNodeStatus.Succeeded, Outcome = "findings", StartedAt = SeedTime, CompletedAt = SeedTime,
                },
                new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, NodeId = "await-fixes", Kind = ReviewNodeKind.Wait, Iteration = 1, Sequence = 3,
                    Status = parked ? ReviewNodeStatus.Waiting : ReviewNodeStatus.Succeeded, Outcome = parked ? null : "push",
                    StartedAt = SeedTime, CompletedAt = parked ? null : SeedTime,
                },
            ],
        };
        if (shape == Shape.NextIntakePending)
        {
            run.Iterations.Add(new ReviewIteration
            {
                Id = Guid.NewGuid(), RunId = runId, Iteration = 2, Round = 2, Trigger = "push", StartedAt = SeedTime,
            });
            run.Nodes.Add(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = runId, NodeId = ReviewIntake.NodeId, Kind = ReviewNodeKind.Code, Iteration = 2,
                Sequence = 4, Status = ReviewNodeStatus.Pending,
            });
        }
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync(ct);
        return new Seeded(runId, number, pr);
    }

    private async Task<ReviewRun> RunAsync(Guid runId, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.AsNoTracking().SingleAsync(run => run.Id == runId, ct);
    }

    private sealed record Seeded(Guid RunId, int Number, ScriptedPr Pr);

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal ScriptedCodeHost Host { get; } = new() { RefuseReusedNumbers = true };

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
        }
    }
}

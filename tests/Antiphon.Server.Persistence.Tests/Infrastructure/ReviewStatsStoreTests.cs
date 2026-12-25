using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #298 (CARD-2539 Review f93836fc D-1): <see cref="ReviewStatsStore"/> against PostgreSQL. A run's first review is the end of its
/// first real round (iteration 1 and up) before that round parks at a gate or a wait: the close and finish-report steps the engine writes to
/// iteration 0, the gate and wait steps that finish when a person decides or an event arrives, and the steps after them, are left out. Gates
/// closed with no decision come through with their empty decision.
/// </summary>
[Category("Integration")]
public sealed class ReviewStatsStoreTests
{
    private static readonly DateTime Start = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2539_first_review_is_the_first_rounds_work_before_its_gate_not_the_close_finish_report_or_gate_decision()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var merged = Run("Acme/Widgets", 12);
        var reviewing = Run("Acme/Widgets", 13);
        db.ReviewRuns.AddRange(merged, reviewing);
        var sequence = 0;
        ReviewNodeExecution Node(ReviewRun run, int iteration, string node, ReviewNodeKind kind, int startedMinute, int? completedMinute,
            ReviewNodeStatus status = ReviewNodeStatus.Succeeded) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = node, Iteration = iteration, Sequence = ++sequence, Kind = kind, Status = status,
            StartedAt = Start.AddMinutes(startedMinute), CompletedAt = completedMinute is { } m ? Start.AddMinutes(m) : null,
        };

        db.ReviewNodeExecutions.AddRange(
            // The merged run's first round: intake at once, the reviewer after 20 minutes, the route after 26.
            Node(merged, 1, "intake", ReviewNodeKind.Code, 0, 1),
            Node(merged, 1, "reviewer", ReviewNodeKind.Agent, 2, 20),
            Node(merged, 1, "route", ReviewNodeKind.Code, 21, 26),
            // Then it waits for the checks, a person approves at the gate five hours later, and the branch update runs after that.
            Node(merged, 1, "await-checks", ReviewNodeKind.Wait, 26, 60),
            Node(merged, 1, "human-approve", ReviewNodeKind.Gate, 60, 300),
            Node(merged, 1, "update-branch", ReviewNodeKind.Code, 300, 302),
            // A later round, then the merge's finish report and the close step on iteration 0, two days on.
            Node(merged, 2, "reviewer", ReviewNodeKind.Agent, 400, 410),
            Node(merged, 0, "finish-report", ReviewNodeKind.Code, 2880, 2880),
            Node(merged, 0, "close", ReviewNodeKind.Completion, 2881, 2881),
            // The open run's first round: reviewed after 15 minutes; its gate is still open and a reviewer retired by a push is skipped.
            Node(reviewing, 1, "intake", ReviewNodeKind.Code, 0, 2),
            Node(reviewing, 1, "reviewer", ReviewNodeKind.Agent, 3, 15),
            Node(reviewing, 1, "reviewer", ReviewNodeKind.Agent, 3, 90, ReviewNodeStatus.Superseded),
            Node(reviewing, 1, "human-approve", ReviewNodeKind.Gate, 16, null, ReviewNodeStatus.Waiting));
        db.ReviewGates.AddRange(
            Gate(merged, ReviewGateKind.ApprovalGate, 60, 300, ReviewGateDecision.Approve, "lee"),
            Gate(reviewing, ReviewGateKind.ApprovalGate, 16, 95, null, null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var data = await new ReviewStatsStore(db).LoadAsync(ReviewRunScope.Instance, [merged.Id, reviewing.Id], Start.AddDays(-1), Start.AddDays(7),
            CancellationToken.None);

        data.Runs.Select(r => (r.RunId, r.FirstReviewAt)).ShouldBe(
            [(merged.Id, Start.AddMinutes(26)), (reviewing.Id, Start.AddMinutes(15))],
            "the first round's own work, not the close or finish report on iteration 0, the gate decision, or the steps after it");
        data.Gates.Single(g => g.RunId == reviewing.Id).ShouldSatisfyAllConditions(
            g => g.DecidedAt.ShouldBe(Start.AddMinutes(95)), g => g.Decision.ShouldBeNull(), g => g.DecidedBy.ShouldBeNull());
    }

    [Test]
    public async Task C2539_first_review_skips_a_first_round_a_push_retired_while_queued_or_mid_review()
    {
        // CARD-2539 Review c8c58084 D-3: a push during round 1 starts iteration 2 and retires iteration 1's open reviewers (Skipped), so
        // iteration 1 never reaches its gate or wait; its intake, delta and packs times are not a review.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var queued = Run("Acme/Widgets", 21, ReviewRunStatus.AtGate);
        var midReview = Run("Acme/Widgets", 22, ReviewRunStatus.AwaitingChecks);
        db.ReviewRuns.AddRange(queued, midReview);
        var sequence = 0;
        ReviewNodeExecution Node(ReviewRun run, int iteration, string node, ReviewNodeKind kind, int startedMinute, int? completedMinute,
            ReviewNodeStatus status = ReviewNodeStatus.Succeeded) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = node, Iteration = iteration, Sequence = ++sequence, Kind = kind, Status = status,
            StartedAt = Start.AddMinutes(startedMinute), CompletedAt = completedMinute is { } m ? Start.AddMinutes(m) : null,
        };

        db.ReviewNodeExecutions.AddRange(
            // Pushed while queued: iteration 1 got only its intake, then the push at 10:06 started iteration 2, which reviewed and
            // routed by 10:31 and opened its gate.
            Node(queued, 1, "intake", ReviewNodeKind.Code, 0, 1),
            Node(queued, 2, "intake", ReviewNodeKind.Code, 6, 7),
            Node(queued, 2, "reviewer", ReviewNodeKind.Agent, 8, 28),
            Node(queued, 2, "route", ReviewNodeKind.Code, 29, 31),
            Node(queued, 2, "human-approve", ReviewNodeKind.Gate, 31, null, ReviewNodeStatus.Waiting),
            // Pushed mid-review: iteration 1's intake, delta and packs finished by 10:04, the push at 10:06 retired its reviewer
            // (Skipped at the push), and iteration 2 routed by 10:31 and waits for the checks.
            Node(midReview, 1, "intake", ReviewNodeKind.Code, 0, 1),
            Node(midReview, 1, "delta", ReviewNodeKind.Code, 1, 2),
            Node(midReview, 1, "packs", ReviewNodeKind.Code, 2, 4),
            Node(midReview, 1, "reviewer", ReviewNodeKind.Agent, 4, 6, ReviewNodeStatus.Skipped),
            Node(midReview, 2, "intake", ReviewNodeKind.Code, 6, 7),
            Node(midReview, 2, "reviewer", ReviewNodeKind.Agent, 8, 28),
            Node(midReview, 2, "route", ReviewNodeKind.Code, 29, 31),
            Node(midReview, 2, "await-checks", ReviewNodeKind.Wait, 31, null, ReviewNodeStatus.Waiting));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var data = await new ReviewStatsStore(db).LoadAsync(ReviewRunScope.Instance, [queued.Id, midReview.Id], Start.AddDays(-1), Start.AddDays(7),
            CancellationToken.None);

        data.Runs.Select(r => (r.RunId, r.FirstReviewAt)).ShouldBe(
            [(queued.Id, Start.AddMinutes(31)), (midReview.Id, Start.AddMinutes(31))],
            "iteration 2's route, not the intake or packs of the iteration 1 a push retired before its gate or wait");
    }

    [Test]
    public async Task C2539_first_review_of_a_round_with_no_gate_or_wait_counts_only_once_the_run_left_it()
    {
        // D-3: a round with no gate or wait ends when the run is no longer queued or running it and no newer iteration started; a run
        // still running that round has no first review yet.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var closed = Run("Acme/Widgets", 31, ReviewRunStatus.Closed);
        var running = Run("Acme/Widgets", 32, ReviewRunStatus.Running);
        db.ReviewRuns.AddRange(closed, running);
        var sequence = 0;
        ReviewNodeExecution Node(ReviewRun run, string node, ReviewNodeKind kind, int startedMinute, int? completedMinute,
            ReviewNodeStatus status = ReviewNodeStatus.Succeeded) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = node, Iteration = 1, Sequence = ++sequence, Kind = kind, Status = status,
            StartedAt = Start.AddMinutes(startedMinute), CompletedAt = completedMinute is { } m ? Start.AddMinutes(m) : null,
        };

        db.ReviewNodeExecutions.AddRange(
            Node(closed, "intake", ReviewNodeKind.Code, 0, 1),
            Node(closed, "reviewer", ReviewNodeKind.Agent, 2, 18),
            Node(closed, "publish", ReviewNodeKind.Code, 19, 20),
            Node(running, "intake", ReviewNodeKind.Code, 0, 1),
            Node(running, "packs", ReviewNodeKind.Code, 2, 4),
            Node(running, "reviewer", ReviewNodeKind.Agent, 5, null, ReviewNodeStatus.Running));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var data = await new ReviewStatsStore(db).LoadAsync(ReviewRunScope.Instance, [closed.Id, running.Id], Start.AddDays(-1), Start.AddDays(7),
            CancellationToken.None);

        data.Runs.Select(r => (r.RunId, r.FirstReviewAt)).ShouldBe(
            [(closed.Id, (DateTime?)Start.AddMinutes(20)), (running.Id, null)],
            "the ended run's round counts; the round still running has not reviewed yet");
    }

    private static ReviewRun Run(string repo, int pr, ReviewRunStatus status = ReviewRunStatus.Queued) => new()
    {
        Id = Guid.NewGuid(),
        Subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = repo, ProviderRepositoryKey = "github|2539", PrNumber = pr, Title = "Change",
            AuthorLogin = "dana", OwnerTeams = ["acme/payments"], CreatedAt = Start,
        },
        Status = status,
        StartedAt = Start,
        UpdatedAt = Start,
    };

    private static ReviewGate Gate(ReviewRun run, ReviewGateKind kind, int openedMinute, int? decidedMinute, ReviewGateDecision? decision, string? by) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Kind = kind, Iteration = 1, Status = ReviewQueueItemStatus.Unassigned, TeamKey = "acme/payments",
        OpenedAt = Start.AddMinutes(openedMinute), DecidedAt = decidedMinute is { } m ? Start.AddMinutes(m) : null, Decision = decision, DecidedBy = by,
    };
}

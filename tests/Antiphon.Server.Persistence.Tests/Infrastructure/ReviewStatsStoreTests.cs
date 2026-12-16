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

    private static ReviewRun Run(string repo, int pr) => new()
    {
        Id = Guid.NewGuid(),
        Subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = repo, ProviderRepositoryKey = "github|2539", PrNumber = pr, Title = "Change",
            AuthorLogin = "dana", OwnerTeams = ["acme/payments"], CreatedAt = Start,
        },
        StartedAt = Start,
        UpdatedAt = Start,
    };

    private static ReviewGate Gate(ReviewRun run, ReviewGateKind kind, int openedMinute, int? decidedMinute, ReviewGateDecision? decision, string? by) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Kind = kind, Iteration = 1, Status = ReviewQueueItemStatus.Unassigned, TeamKey = "acme/payments",
        OpenedAt = Start.AddMinutes(openedMinute), DecidedAt = decidedMinute is { } m ? Start.AddMinutes(m) : null, Decision = decision, DecidedBy = by,
    };
}

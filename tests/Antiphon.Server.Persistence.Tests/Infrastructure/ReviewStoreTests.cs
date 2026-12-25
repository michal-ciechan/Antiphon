using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="ReviewStore"/> against Postgres: the repository-grant subquery on runs, gates,
/// findings and executions, the case-insensitive <c>ILIKE</c> search, the open-gate queue, the KPI aggregates, the summary
/// window counted in Unicode scalars (<c>substr</c>), tracked versus untracked reads, and the task-credential pack
/// binding. Rows use repository keys unique to the test, and every read is scoped to them.
/// </summary>
[Category("Integration")]
public sealed class ReviewStoreTests
{
    [Test]
    [Arguments("%", "Fix 100% of cases")]
    [Arguments("_", "Fix edge_cases")]
    [Arguments("\\", @"Fix docs\notes")]
    [Arguments(" mArKeR ", "Fix the marker placement")]
    public async Task Run_search_matches_literal_text(string search, string title)
    {
        var options = TestDbFixture.CreateDbContextOptions();
        var tag = Guid.NewGuid().ToString("N");
        var repositoryKey = $"https://github.example/api/v3/|{tag}";
        var scope = new ReviewRunScope([repositoryKey]);
        var now = DateTime.UtcNow;
        var match = Run("octo/" + tag, repositoryKey, title, 41, now);
        var other = Run("octo/" + tag, repositoryKey, "Unrelated change", 42, now);
        var ct = CancellationToken.None;
        await using var db = new AppDbContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.AddRange(match, other);
        await db.SaveChangesAsync(ct);

        var store = new ReviewStore(db);
        (await store.ListRunsAsync(scope, new ReviewRunFilter(Search: search), ct)).Select(r => r.Id).ShouldBe([match.Id]);
    }

    [Test]
    public async Task Scoped_reads_queries_and_pack_binding()
    {
        var options = TestDbFixture.CreateDbContextOptions();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var granted = $"https://github.example/api/v3/|{tag}-1";
        var other = $"https://github.example/api/v3/|{tag}-2";
        var scope = new ReviewRunScope([granted]);
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var runIds = new List<Guid>();
        var sessionId = Guid.Empty;
        var ct = CancellationToken.None;
        try
        {
            Guid mineId, hiddenId, nodeId, gateId, findingId, otherNodeId;
            await using (var db = new AppDbContext(options))
            {
                var mine = Run("octo/" + tag, granted, $"Fix 100% of {tag}_cases", 41, now);
                mine.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = mine.Id, Iteration = 1, Trigger = "manual", StartedAt = now });
                var node = new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = mine.Id, NodeId = "review", Iteration = 1, Kind = ReviewNodeKind.Agent,
                    Status = ReviewNodeStatus.Running, ItemKey = "group-a", Model = "m1", Provider = "p", CostUsd = 2m,
                    StartedAt = now, Summary = "café \U0001F600 line",
                };
                mine.Nodes.Add(node);
                var gate = new ReviewGate
                {
                    Id = Guid.NewGuid(), RunId = mine.Id, Kind = ReviewGateKind.ApprovalGate, Status = ReviewQueueItemStatus.Unassigned,
                    TeamKey = "team-a", OpenedAt = now,
                };
                mine.Gates.Add(gate);
                var hidden = Run("octo/" + tag, other, $"Fix {tag} elsewhere", 42, now);
                hidden.UpdatedAt = now.AddMinutes(1);
                var otherNode = new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = hidden.Id, NodeId = "review", Iteration = 1, Kind = ReviewNodeKind.Agent,
                    Status = ReviewNodeStatus.Running, ItemKey = "group-a", Summary = "hidden",
                };
                hidden.Nodes.Add(otherNode);
                hidden.Gates.Add(new ReviewGate
                {
                    Id = Guid.NewGuid(), RunId = hidden.Id, Kind = ReviewGateKind.ApprovalGate, Status = ReviewQueueItemStatus.Unassigned,
                    TeamKey = "team-a", OpenedAt = now,
                });
                var finding = new ReviewFinding
                {
                    Id = Guid.NewGuid(), RunId = mine.Id, Key = "F1", Title = "t", Body = "b", FilePath = "a.cs", Anchor = "a",
                    Status = ReviewFindingStatus.Accepted, CreatedAt = now, UpdatedAt = now,
                };
                var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
                var task = Phase9Rows.Task(now, session.Id, status: AgentTaskStatus.Working);
                task.ReviewerRunId = mine.Id;
                task.ReviewerNodeId = node.Id;
                task.ReviewerAttempt = 1;
                task.TokenHash = "phase9-" + tag;
                db.AddRange(mine.Subject, hidden.Subject, mine, hidden, finding, session, task,
                    new ReviewContextPack { Id = Guid.NewGuid(), RunId = mine.Id, Iteration = 1, GroupKey = "group-a", Content = "pack", CreatedAt = now });
                await db.SaveChangesAsync(ct);
                (mineId, hiddenId, nodeId, gateId, findingId, otherNodeId) = (mine.Id, hidden.Id, node.Id, gate.Id, finding.Id, otherNode.Id);
                runIds.AddRange([mine.Id, hidden.Id]);
                sessionId = session.Id;
            }

            await using (var db = new AppDbContext(options))
            {
                var store = new ReviewStore(db);
                (await store.RunVisibleAsync(scope, mineId, ct)).ShouldBeTrue();
                (await store.RunVisibleAsync(scope, hiddenId, ct)).ShouldBeFalse();
                (await store.RunVisibleAsync(ReviewRunScope.Instance, hiddenId, ct)).ShouldBeTrue();

                (await store.ListRunsAsync(scope, new ReviewRunFilter(Search: " fix 100"), ct)).Select(r => r.Id).ShouldBe([mineId]);
                (await store.ListRunsAsync(scope, new ReviewRunFilter(Search: "#41"), ct)).Select(r => r.Id).ShouldBe([mineId]);
                (await store.ListRunsAsync(scope, new ReviewRunFilter(Search: "FIX"), ct)).Single().Subject.ShouldNotBeNull();
                (await store.ListRunsAsync(scope, new ReviewRunFilter(Gate: ReviewGateKind.ApprovalGate), ct)).Count.ShouldBe(1);
                (await store.RunsAsync(ReviewRunScope.Instance, [mineId, hiddenId], ct)).Select(r => r.Id).ShouldBe([hiddenId, mineId]);
                (await store.RunHeaderAsync(scope, mineId, ct)).ShouldBe(new ReviewRunHeader(ReviewHost.GitHub, "octo/" + tag, "octocat", null));
                (await store.RunHeaderAsync(scope, hiddenId, ct)).ShouldBeNull();

                var detail = await store.FindRunAsync(scope, mineId, ReviewRunGraph.Detail, tracked: false, ct);
                detail!.Gates.Single().Id.ShouldBe(gateId);
                detail.Nodes.Single().Id.ShouldBe(nodeId);
                db.ChangeTracker.Entries().ShouldBeEmpty("untracked reads");
                var tracked = await store.FindRunAsync(scope, mineId, ReviewRunGraph.Run, tracked: true, ct);
                db.Entry(tracked!).State.ShouldBe(EntityState.Unchanged);
                (await store.FindRunAsync(scope, hiddenId, ReviewRunGraph.Run, tracked: true, ct)).ShouldBeNull();

                (await store.FindingsAsync(scope, mineId, ReviewFindingStatus.Accepted, ct)).Single().Id.ShouldBe(findingId);
                (await store.FindFindingsAsync(scope, [findingId], ct)).Keys.ShouldBe([findingId]);
                (await store.FindGateAsync(scope, gateId, ct)).ShouldNotBeNull();
                (await store.OpenGatesAsync(scope, ReviewGateQueue.Teams, "me", ["team-a"], ct)).Select(g => g.Id).ShouldBe([gateId]);
                (await store.OpenGatesAsync(scope, ReviewGateQueue.Mine, "me", ["team-b"], ct)).ShouldBeEmpty();

                var kpis = await store.KpisAsync(scope, now.AddMinutes(-1), [ReviewRunStatus.Running], [ReviewFindingStatus.Accepted], ct);
                (kpis.InReview, kpis.Accepted, kpis.CostToday, kpis.AverageRounds).ShouldBe((1, 1, 2m, 1d));
                // GitHub #214: the total is over the executions, the reviewer item included, not the run row's stored figure (0 here).
                kpis.TotalCost.ShouldBe(2m);
                kpis.Usage.Single().ShouldBe(new ReviewModelUsage("m1", "p", null, 1, 2m));

                (await store.ExecutionSummaryWindowAsync(scope, mineId, nodeId, 4, 3, ct)).ShouldBe(" \U0001F600 ");
                (await store.ExecutionSummaryWindowAsync(scope, hiddenId, otherNodeId, 0, 3, ct)).ShouldBeNull();
                (await store.FindExecutionAsync(scope, mineId, nodeId, ct))!.ItemKey.ShouldBe("group-a");
                (await store.ContextPackExistsAsync(mineId, 1, "group-a", ct)).ShouldBeTrue();
                (await store.ContextPackAsync(scope, mineId, 1, "group-a", ct)).ShouldBe("pack");
                (await store.ContextPackAsync(new ReviewRunScope([other]), mineId, 1, "group-a", ct)).ShouldBeNull();
                (await store.TaskContextPackAsync("phase9-" + tag, mineId, 1, "group-a", 3, ct)).ShouldBe("pack");
                (await store.TaskContextPackAsync("phase9-" + tag, mineId, 1, "group-b", 3, ct)).ShouldBeNull();
                var taskIds = await store.ReviewerTaskIdsAsync(scope, null, null, 2, ct);
                taskIds.Count.ShouldBe(1);
                (await store.ReviewerTaskAnswersAsync(mineId, nodeId, taskIds, ct))[taskIds[0]].ShouldBeFalse();
                (await store.ReviewerTaskAsync(mineId, nodeId, taskIds[0], ct))!.Goal.ShouldBe("Do the thing.");
            }
        }
        finally
        {
            await using var cleanup = new AppDbContext(options);
            await cleanup.AgentTasks.Where(t => t.ReviewerRunId != null && runIds.Contains(t.ReviewerRunId.Value)).ExecuteDeleteAsync();
            await cleanup.AgentSessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync();
            await cleanup.ReviewContextPacks.Where(p => runIds.Contains(p.RunId)).ExecuteDeleteAsync();
            await cleanup.ReviewFindings.Where(f => runIds.Contains(f.RunId)).ExecuteDeleteAsync();
            await cleanup.ReviewGates.Where(g => runIds.Contains(g.RunId)).ExecuteDeleteAsync();
            await cleanup.ReviewNodeExecutions.Where(n => runIds.Contains(n.RunId)).ExecuteDeleteAsync();
            await cleanup.ReviewIterations.Where(i => runIds.Contains(i.RunId)).ExecuteDeleteAsync();
            await cleanup.ReviewRuns.Where(r => runIds.Contains(r.Id)).ExecuteDeleteAsync();
            await cleanup.ReviewSubjects.Where(s => s.Repo == "octo/" + tag).ExecuteDeleteAsync();
        }
    }

    private static ReviewRun Run(string repo, string repositoryKey, string title, int number, DateTime now)
    {
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = repo, ProviderRepositoryKey = repositoryKey,
            PrNumber = number, Title = title, AuthorLogin = "octocat", OpenedByLogin = "octocat", BaseRef = "main",
            HeadRef = "feat", BaseSha = new string('a', 40), HeadSha = new string('b', 40), CreatedAt = now,
        };
        return new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running,
            Stage = ReviewStage.Review, StartedAt = now, UpdatedAt = now,
        };
    }
}

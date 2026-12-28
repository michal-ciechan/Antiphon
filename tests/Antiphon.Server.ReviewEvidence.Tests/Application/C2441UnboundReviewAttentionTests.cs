using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class C2441UnboundReviewAttentionTests
{
    private const string Kind = "ReviewEvidenceUnbound";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private static CancellationToken Ct => TestContext.Current!.Execution.CancellationToken;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    [Test]
    public async Task C2441_WarnsUntilRebound()
    {
        const string unconfirmed = "review_evidence_rebind_stored_sync_unconfirmed";
        const string reportCanary = "private-report-canary";
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var card = AddCard(db);
        var owner = AddTask(db, card, AgentTaskRole.Code);
        var review = AddTask(db, card);
        var git = new FakeTaskProgressGit { CanonicalRepository = Path.Combine(Path.GetTempPath(), "c2441") };
        foreach (var task in new[] { owner, review })
        {
            task.RepoPath = task.WorkingDirectory = git.CanonicalRepository;
            task.WorktreeBranch = $"feat/{task.Id:N}";
            var fullRef = "refs/heads/" + task.WorktreeBranch;
            git.RemoteRefs[fullRef] = Sha;
            task.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(new(1, Now, Now,
                new(task.RepoPath, task.RepoPath, task.Id, null, fullRef, Sha,
                    new(ProgressRemoteState.Present, Sha, git.EndpointFingerprint)), null));
        }

        review.RunnerId = "test-remote";
        review.Result = reportCanary + "\n" + ReviewRecoveryWorld.Body(review.Id, owner.Id, Sha);
        review.ReportEvidence = AgentTaskReportEvidence.Marked;
        var old = AddFinding(db, review);
        old.Detail = "private-finding-canary";
        var completed = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = review.Id, Type = AgentTaskEventType.Completed,
            At = review.CompletedAt!.Value, Detail = "Delegate reported a Clean review."
        };
        var debt = new AgentTaskSyncDebt
        {
            Id = Guid.NewGuid(), TaskId = review.Id, Attempt = review.Attempt, SettlementEventId = completed.Id,
            FullRef = "refs/heads/" + review.WorktreeBranch, BaselineSha = Sha, SourceSha = Sha,
            State = AgentTaskSyncDebtState.Pending, ReasonCode = RemoteSettlementSyncReasons.LeaseBusy,
            CreatedAt = Now, UpdatedAt = Now
        };
        review.CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(new(1,
            CompletionProgressAssessment.NoAttributedProgress, RemoteSync: new(review.Attempt,
                RemoteSettlementSyncState.Pending, debt.FullRef, ObservedSha: Sha, Reason: debt.ReasonCode,
                MirrorSha: Sha, MirrorDirty: false, MirrorPushed: true)));
        db.AddRange(completed, debt);
        await db.SaveChangesAsync(Ct);

        var debtKey = $"settlement-sync-debt:{debt.Id:D}";
        void CheckLinked(AttentionDto feed, string phase, int debtCount)
        {
            var items = Warnings(feed);
            items.Length.ShouldBe(1, phase + "-count");
            var item = items.Single();
            item.ConditionKey.ShouldBe(Key(old), phase + "-key");
            item.Actions.ShouldBe(new[] { AttentionAction.OpenCard }, "linked-actions");
            item.Severity.ShouldBe(AlertSeverity.Warning);
            ((int)item.Kind).ShouldBe(69);
            Enum.GetValues<AttentionKind>().Count(k => k == item.Kind).ShouldBe(1);
            item.TaskId.ShouldBe(review.Id);
            item.CardId.ShouldBe(card.Id);
            item.BoardId.ShouldBe(card.BoardId);
            item.SinceUtc.ShouldBe(old.RecordedAt);
            item.Headline.ShouldBe("Clean Review has no reviewed commit");
            item.Evidence.ShouldContain(review.Id.ToString("D"));
            item.Evidence.ShouldContain(old.Id.ToString("D"));
            item.Evidence.ShouldContain("This finding cannot approve landing. Inspect the report and sync status. "
                + "Request rebind if eligible or commission a fresh Review.");
            var wire = JsonSerializer.Serialize(item);
            wire.ShouldNotContain(reportCanary);
            wire.ShouldNotContain(old.Detail);
            Census(feed).ShouldBe(new[] { 1 });
            feed.Items.Count(i => i.ConditionKey == debtKey).ShouldBe(debtCount);
        }

        var request = new ReviewEvidenceRecoveryRequest(old.Id,
            ReviewEvidenceBindingService.ReportDigest(review.Result), "Recover retained Clean review");
        async Task<ReviewEvidenceRecoveryResponse?> RebindAsync(string phase, string expected)
        {
            await using var recovery = new AppDbContext(options);
            var service = new ReviewEvidenceRecoveryService(new ReviewEvidenceRecoveryStore(recovery),
                new EfUnitOfWork(recovery), new EfRowLocks(recovery),
                new(new AgentTaskSnapshotReader(recovery), git), git, _clock, new());
            ReviewEvidenceRecoveryResponse? receipt = null;
            string? result;
            try
            {
                receipt = await service.RebindAsync(review.Id, request, "operator", Ct);
                result = receipt.Disposition;
            }
            catch (ConflictException e) { result = e.Code; }
            result.ShouldBe(expected, phase + "-rebind");
            if (receipt is null)
            {
                (await db.StageOutcomes.AsNoTracking().SingleAsync(Ct)).Id.ShouldBe(old.Id);
                (await db.AgentTaskEvents.AnyAsync(e => e.Type == AgentTaskEventType.FindingRecorded, Ct)).ShouldBeFalse();
            }
            return receipt;
        }

        await ReadAsync(schema, feed => CheckLinked(feed, "pending", 0));
        await RebindAsync("pending", unconfirmed);
        _clock.Advance(TimeSpan.FromMinutes(31));
        await ReadAsync(schema, feed => CheckLinked(feed, "aged", 1));

        debt.State = AgentTaskSyncDebtState.Ready;
        debt.ReasonCode = RemoteSettlementSyncReasons.SettlementSyncReady;
        debt.ConfirmedSha = Sha;
        debt.SourceReadyAt = debt.UpdatedAt = Now;
        debt.SettlementEventId = Guid.NewGuid();
        await db.SaveChangesAsync(Ct);
        await RebindAsync("other-event", unconfirmed);

        debt.SettlementEventId = completed.Id;
        await db.SaveChangesAsync(Ct);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == review.Id, Ct);
        TaskProgressJson.TryReadEvidence(stored.CompletionProgressEvidenceJson)!.RemoteSync!.State
            .ShouldBe(RemoteSettlementSyncState.Pending);
        await ReadAsync(schema, feed => CheckLinked(feed, "ready", 0));
        var bound = (await RebindAsync("ready", "bound")).ShouldNotBeNull();
        bound.ReviewEvidenceId.ShouldNotBe(old.Id);
        bound.SubjectTaskId.ShouldBe(owner.Id);
        bound.ReviewedSourceSha.ShouldBe(Sha);
        var rows = await db.StageOutcomes.AsNoTracking().ToListAsync(Ct);
        rows.Count.ShouldBe(2);
        JsonSerializer.Serialize(rows.Single(o => o.Id == old.Id)).ShouldBe(JsonSerializer.Serialize(old));
        var next = rows.Single(o => o.Id == bound.ReviewEvidenceId);
        next.SupersedesId.ShouldBe(old.Id, "predecessor");
        next.StageTaskId.ShouldBe(review.Id);
        next.Stage.ShouldBe(OrchestrationStage.Review);
        next.Source.ShouldBe(StageOutcomeSource.Orchestrator);
        next.Outcome.ShouldBe(StageOutcomeKind.Clean);
        next.SubjectTaskId.ShouldBe(owner.Id);
        next.ReviewedSourceSha.ShouldBe(Sha);
        next.ReviewedSourceClean.ShouldBe(true);
        next.CommissionedRound.ShouldBe(VerificationRound.Final);
        next.OrdinaryScopeCompleted.ShouldBe(VerificationScope.Full);
        var audit = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.Type == AgentTaskEventType.FindingRecorded, Ct);
        audit.AgentTaskId.ShouldBe(review.Id);
        using var detail = JsonDocument.Parse(audit.Detail);
        detail.RootElement.GetProperty("previousEvidenceId").GetGuid().ShouldBe(old.Id);
        detail.RootElement.GetProperty("reviewEvidenceId").GetGuid().ShouldBe(next.Id);
        detail.RootElement.GetProperty("sourceEventId").GetGuid().ShouldBe(completed.Id);
        detail.RootElement.GetProperty("syncDebtId").GetGuid().ShouldBe(debt.Id, "audit-debt");

        await ReadAsync(schema, feed =>
        {
            Warnings(feed).ShouldBeEmpty();
            feed.Items.ShouldNotContain(i => i.ConditionKey == Key(old));
            Census(feed).ShouldBeEmpty();
        }, expectedReviewReads: 1);
    }

    [Test]
    public async Task Later_verdicts_must_agree_with_known_Review_subjects()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var card = AddCard(db);
        var owner = AddTask(db, card, AgentTaskRole.Code);
        var sibling = AddTask(db, card, AgentTaskRole.Code);
        AgentTask Unbound()
        {
            var review = AddTask(db, card);
            review.CompletedAt = Now.AddHours(-1);
            AddFinding(db, review);
            return review;
        }
        var other = Unbound();
        other.ReviewSubjectTaskId = sibling.Id;
        var legacy = Unbound();
        legacy.FollowUpOfTaskId = sibling.Id;
        Unbound().ReviewSubjectTaskId = owner.Id;
        Unbound(); // No named subject or evidence of a different one.
        var later = AddTask(db, card);
        later.ReviewSubjectTaskId = owner.Id;
        var verdict = AddFinding(db, later);
        verdict.ReviewedSourceSha = Sha;
        await db.SaveChangesAsync(Ct);

        var store = new AttentionStore(db);
        var rows = await store.ListUnboundReviewsAsync(Now.AddDays(-1), Ct);
        rows.Select(r => r.ReviewId).ShouldBe([other.Id, legacy.Id], ignoreOrder: true);

        later.ReviewSubjectTaskId = null;
        verdict.SubjectTaskId = owner.Id;
        await db.SaveChangesAsync(Ct);
        rows = await store.ListUnboundReviewsAsync(Now.AddDays(-1), Ct);
        rows.Select(r => r.ReviewId).ShouldBe([other.Id, legacy.Id], ignoreOrder: true);
    }

    [Test]
    public async Task Card_linked_warnings_do_not_rescan_all_verdicts_per_Review()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var capture = new TranscriptCommandCapture();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, capture));
        const int warnings = 16, reviews = 128;
        var cards = Enumerable.Range(0, warnings).Select(_ => AddCard(db)).ToArray();
        for (int i = 0; i < reviews; i++)
        {
            var review = AddTask(db, cards[i % warnings]);
            if (i >= warnings) review.CompletedAt = Now.AddMinutes(i % 2 == 0 ? 1 : -1);
            var finding = AddFinding(db, review);
            if (i >= warnings) finding.ReviewedSourceSha = Sha;
        }
        await db.SaveChangesAsync(Ct);
        await db.Database.ExecuteSqlRawAsync("ANALYZE \"StageOutcomes\"; ANALYZE \"AgentTasks\"; ANALYZE \"Cards\"", Ct);
        capture.Clear();
        var rows = await new AttentionStore(db).ListUnboundReviewsAsync(Now.AddDays(-1), Ct);
        rows.Select(r => r.CardId!.Value).ShouldBe(cards.Where((_, i) => i % 2 == 1).Select(c => c.Id), ignoreOrder: true);

        await using var connection = new NpgsqlConnection(schema.ConnectionString);
        await connection.OpenAsync(Ct);
        long visits = 0;
        foreach (var read in capture.Commands)
        {
            await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + read.Sql, connection);
            explain.Parameters.AddRange(read.Parameters);
            using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync(Ct))!);
            foreach (var node in TranscriptPlanAssertions.Nodes(plan.RootElement)
                .Where(n => TranscriptPlanAssertions.Property(n, "Relation Name") == "StageOutcomes"))
            {
                var filtered = node.TryGetProperty("Rows Removed by Filter", out var value) ? value.GetDouble() : 0;
                visits += (long)((node.GetProperty("Actual Rows").GetDouble() + filtered) * node.GetProperty("Actual Loops").GetDouble());
            }
        }
        // Allow a scan and a supersession check in each query, plus two passes of planner headroom.
        visits.ShouldBeInRange(1L, 6L * reviews);
        capture.Commands.Count.ShouldBe(2);
    }

    [Test]
    public async Task C2441_SelectsCurrentReviews()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var card = AddCard(db);
        var owner = AddTask(db, card, AgentTaskRole.Code);
        var followUp = AddTask(db, card);
        followUp.FollowUpOfTaskId = owner.Id;
        followUp.CompletedAt = Now.AddDays(-2);
        AddFinding(db, followUp, 1);
        var a = AddFinding(db, followUp, 2);
        var boundary = AddTask(db);
        boundary.CompletedAt = Now.AddHours(-24);
        var b = AddFinding(db, boundary);
        var incomplete = AddTask(db);
        incomplete.CompletedAt = null;
        var c = AddFinding(db, incomplete);

        // Two unrelated active findings. The later Found wins despite its smaller ID.
        var laterFound = AddTask(db, card);
        AddFinding(db, laterFound, 4);
        var found = AddFinding(db, laterFound, 3);
        found.Outcome = StageOutcomeKind.Found;
        found.RecordedAt = Now;

        var overridden = AddFinding(db, AddTask(db, card));
        overridden.SubjectTaskId = owner.Id;
        var manual = AddFinding(db, owner);
        manual.SupersedesId = overridden.Id;
        manual.Source = StageOutcomeSource.Orchestrator;
        manual.Outcome = StageOutcomeKind.Found;
        manual.SubjectTaskId = owner.Id;
        manual.RecordedAt = Now;
        AddFinding(db, AddTask(db, card)).Source = StageOutcomeSource.Orchestrator;
        // A later bound verdict on the same card would now resolve followUp too.
        var bound = AddFinding(db, AddTask(db, AddCard(db)));
        bound.ReviewedSourceSha = Sha;
        bound.ReviewedSourceClean = false;

        AgentTask WithFinding(Card? linked)
        {
            var task = AddTask(db, linked);
            AddFinding(db, task);
            return task;
        }
        WithFinding(card).Status = AgentTaskStatus.Failed;
        WithFinding(card).Role = AgentTaskRole.Code;
        WithFinding(card).Stage = OrchestrationStage.Verify;
        AddFinding(db, AddTask(db, card)).Stage = OrchestrationStage.Verify;
        AddFinding(db, AddTask(db, card)).StageTaskId = Guid.NewGuid();
        WithFinding(AddCard(db, CardStatus.Done));
        WithFinding(AddCard(db, CardStatus.Canceled));
        var archived = AddCard(db);
        archived.ArchivedAt = Now;
        WithFinding(archived);
        WithFinding(null).CompletedAt = Now.AddDays(-2);
        await db.SaveChangesAsync(Ct);

        void CheckSelection(AttentionDto feed, params StageOutcome[] expected)
        {
            var items = Warnings(feed);
            items.Select(i => i.ConditionKey).Order().ToArray()
                .ShouldBe(expected.Select(Key).Order().ToArray(), "selected-keys");
            Census(feed).ShouldBe(new[] { expected.Length });
            foreach (var outcome in expected)
            {
                var item = items.Single(i => i.ConditionKey == Key(outcome));
                item.TaskId.ShouldBe(outcome.StageTaskId);
                item.SinceUtc.ShouldBe(outcome.RecordedAt);
                if (outcome.CardId is null)
                {
                    item.CardId.ShouldBeNull();
                    item.BoardId.ShouldBeNull();
                    item.Actions.ShouldBe(new[] { AttentionAction.OpenDrawer });
                }
            }
        }

        await ReadAsync(schema, feed => CheckSelection(feed, a, b, c));
        await ReadAsync(schema, feed => CheckSelection(feed, a, b, c));
        await ReadAsync(schema, feed =>
        {
            Warnings(feed).ShouldBeEmpty();
            Census(feed).ShouldBe(new[] { 3 });
        }, AlertSeverity.Error);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await ReadAsync(schema, feed => CheckSelection(feed, a, c));
    }

    private static string Key(StageOutcome finding) => $"review-evidence-unbound:{finding.Id:D}";
    private static AttentionItemDto[] Warnings(AttentionDto feed) =>
        feed.Items.Where(i => i.Kind.ToString() == Kind).ToArray();
    private static int[] Census(AttentionDto feed) =>
        feed.KindCounts!.Where(c => c.Kind.ToString() == Kind).Select(c => c.Count).ToArray();

    private async Task ReadAsync(IsolatedTestSchema schema, Action<AttentionDto> check, AlertSeverity? floor = null,
        int expectedReviewReads = 2)
    {
        var counter = new FullCommandCounter();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, counter));
        var runner = new AttentionServiceFixture.FakeRunnerClient();
        var service = AttentionServiceFixture.BuildService(runner, timeProvider: _clock, db: db,
            delegation: new DelegationSettings { RunnerSyncDebtAttentionMinutes = 30 });
        check(await service.GetAsync(Ct, includeProgressProbe: false, minSeverity: floor));

        db.ChangeTracker.HasChanges().ShouldBeFalse("feed-has-changes");
        db.ChangeTracker.Entries<StageOutcome>().ShouldBeEmpty();
        (runner.StartCalls, runner.InputCalls, runner.KillCalls).ShouldBe((0, 0, 0));
        var queries = counter.Commands.Where(sql => sql.Contains("\"StageOutcomes\"")).ToArray();
        queries.Length.ShouldBe(expectedReviewReads);
        queries[0].ShouldContain("\"Cards\"");
        foreach (var query in queries)
        {
            query.ShouldContain("\"AgentTasks\"");
            query.ShouldNotContain("\"Result\"");
            query.ShouldNotContain("\"Detail\"");
        }
        counter.Commands.ShouldNotContain(sql => IsWrite(sql));
    }

    private static bool IsWrite(string sql)
    {
        var head = sql.TrimStart();
        return head.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("MERGE", StringComparison.OrdinalIgnoreCase)
            || sql.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase);
    }

    private Card AddCard(AppDbContext db, CardStatus status = CardStatus.Backlog)
    {
        var column = db.BoardColumns.Local.SingleOrDefault();
        if (column is null)
        {
            var project = new Project { Id = Guid.NewGuid(), Name = "C2441", CreatedAt = Now, UpdatedAt = Now };
            var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "C2441", CreatedAt = Now, UpdatedAt = Now };
            column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog",
                Name = "Backlog", CardStatus = CardStatus.Backlog, CreatedAt = Now, UpdatedAt = Now };
            db.AddRange(project, board, column);
        }
        return db.Cards.Add(new Card { Id = Guid.NewGuid(), BoardId = column.BoardId, BoardColumnId = column.Id,
            Identifier = $"CARD-{2441 + db.Cards.Local.Count}", Title = "C2441", Status = status,
            CreatedAt = Now, UpdatedAt = Now }).Entity;
    }

    private AgentTask AddTask(AppDbContext db, Card? card = null, AgentTaskRole role = AgentTaskRole.Review)
    {
        var id = Guid.NewGuid();
        var review = role == AgentTaskRole.Review;
        return db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, Title = "C2441", Goal = "Review", Workspace = WorkspaceMode.Worktree,
            CardId = card?.Id, Role = role, Stage = review ? OrchestrationStage.Review : null,
            VerificationProfileVersion = 1, VerificationRound = VerificationRound.Final,
            Status = review ? AgentTaskStatus.Succeeded : AgentTaskStatus.Blocked,
            CreatedAt = Now.AddDays(-3), CompletedAt = review ? Now : null
        }).Entity;
    }

    private StageOutcome AddFinding(AppDbContext db, AgentTask task, int? order = null) =>
        db.StageOutcomes.Add(new StageOutcome
        {
            Id = order is int n ? Guid.Parse($"00000000-0000-0000-0000-{n:D12}") : Guid.NewGuid(),
            StageTaskId = task.Id, SubjectTaskId = task.FollowUpOfTaskId, CardId = task.CardId,
            Stage = OrchestrationStage.Review, Source = StageOutcomeSource.Delegate, Outcome = StageOutcomeKind.Clean,
            VerificationProfileVersion = 1, CommissionedRound = VerificationRound.Final,
            OrdinaryScopeCompleted = VerificationScope.Unknown, RecordedAt = (task.CompletedAt ?? Now).AddMinutes(-5)
        }).Entity;
}

using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class CardDoneWorktreeCleanupTests
{

    [Test]
    public void C1213_OwnershipBothForms()
    {
        // restore legacy literal -> owner-classification fails for new ref; omit tail -> foreign-owner fails.
        var task = new Antiphon.Server.Domain.Entities.AgentTask { Id = Guid.Parse("deadbeef-0000-0000-0000-000000000001"), Workspace = WorkspaceMode.Worktree, RepoPath = "/repo" };
        foreach (var branch in new[] { "refs/heads/feat/card-task-deadbeef", "refs/heads/feat/card-1213-code-deadbeef" })
            CardWorktreeCleanupService.ClassifyOwnership(task, "/trees/card-task-deadbeef", branch, "/trees").ShouldBeNull("owner-classification");
        foreach (var branch in new[] { "refs/heads/feat/card-task-cafebabe", "refs/heads/feat/card-1213-code-cafebabe", "refs/heads/feat/card-1213-Code-deadbeef", "refs/heads/feat/card-1213-code-deadbeef\n" })
            CardWorktreeCleanupService.ClassifyOwnership(task, "/trees/card-task-deadbeef", branch, "/trees").ShouldBe("ordinary_owner_required", "foreign-owner");
    }
    [Test]
    public void C1213_OwnershipPathGuards()
    {
        // drop leaf/root/canonical exclusion -> unsafe-path admitted.
        foreach (var branch in new[] { "refs/heads/feat/card-task-deadbeef", "refs/heads/feat/card-1213-code-deadbeef" })
        foreach (var vector in new[] { ("/trees/card-task-cafebabe", "/repo", "/trees"), ("/outside/card-task-deadbeef", "/repo", "/trees"), ("/trees/card-task-deadbeef", "/trees/card-task-deadbeef", "/trees") })
        {
            var task = new Antiphon.Server.Domain.Entities.AgentTask { Id = Guid.Parse("deadbeef-0000-0000-0000-000000000001"), Workspace = WorkspaceMode.Worktree, RepoPath = vector.Item2 };
            CardWorktreeCleanupService.ClassifyOwnership(task, vector.Item1, branch, vector.Item3).ShouldBe("ordinary_owner_required", "unsafe-path");
        }
        var owned = new Antiphon.Server.Domain.Entities.AgentTask { Id = Guid.Parse("deadbeef-0000-0000-0000-000000000001"), Workspace = WorkspaceMode.Worktree, RepoPath = "/repo" };
        CardWorktreeCleanupService.ClassifyOwnership(owned, "/trees/card-task-deadbeef", "refs/heads/feat/card-1213-code-deadbeef", "/trees").ShouldBeNull("admitted-path-control");
    }

    [Test]
    public async Task C1017_OnlyDoneAuthorizes()
    {
        foreach (var (status, archiveOnly) in new[] { (CardStatus.InProgress, false), (CardStatus.Review, false), (CardStatus.Canceled, false), (CardStatus.Review, true) })
        {
            await using var f = await CompletedCardCleanupFixture.CreateAsync();
            await f.DiscoverAsync();
            await using (var writer = f.Host.CreateContext())
            {
                var card = await writer.Cards.SingleAsync(c => c.Id == f.CardId);
                card.Status = status;
                if (archiveOnly) card.ArchivedAt = DateTime.UtcNow;
                await writer.SaveChangesAsync();
            }
            await f.CleanupAsync();
            var admittedIntents = await f.IntentsAsync();
            admittedIntents.ShouldBe(0);
            (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        }
        await using var archived = await CompletedCardCleanupFixture.CreateAsync();
        await archived.DiscoverAsync();
        await using (var writer = archived.Host.CreateContext())
        {
            var card = await writer.Cards.SingleAsync(c => c.Id == archived.CardId);
            card.ArchivedAt = DateTime.UtcNow;
            await writer.SaveChangesAsync();
        }
        (await archived.CleanupAsync()).IsClean.ShouldBeTrue();
        await archived.AssertRemovedAsync();
    }

    [Test]
    public async Task C1017_GenerationMustMatch()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        await f.DiscoverAsync();
        await f.MoveAsync(f.ReviewColumnId);
        await f.MoveAsync(f.DoneColumnId);
        await f.CleanupAsync();
        var oldGenerationIntents = await f.IntentsAsync();
        oldGenerationIntents.ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        await f.DiscoverAsync();
        (await f.CleanupAsync()).IsClean.ShouldBeTrue();
        await f.AssertRemovedAsync();
    }

    [Test]
    public async Task C1017_TerminalTaskRequired()
    {
        foreach (var state in new[] { AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked })
        {
            await using var f = await CompletedCardCleanupFixture.CreateAsync();
            await f.ChangeTaskAsync(t => t.Status = state);
            var reason = (await f.CleanupAsync()).Residue;
            reason.ShouldBe("terminal_required");
            (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
            await using (var observer = f.Host.CreateContext())
                (await observer.AgentTasks.SingleAsync(t => t.Id == f.TaskId)).Status.ShouldBe(state);
            await f.ChangeTaskAsync(t => t.Status = AgentTaskStatus.Succeeded);
            (await f.CleanupAsync()).Residue.ShouldBeNull($"{state}; report store: {f.ReportLog.Text}");
            await f.AssertRemovedAsync();
        }
    }

    [Test]
    public void C1230_TempCheckoutIsRefusedByName()
    {
        // AgentReportStore refuses a report root under the temp directory, so the fixture must say so up front.
        CompletedCardCleanupFixture.TempCheckoutRefusal("/tmp/review/.antiphon/test-output/c1017/ab", "/tmp/").ShouldBe("c1017_checkout_under_temp");
        CompletedCardCleanupFixture.TempCheckoutRefusal("/tmp/review/.antiphon/test-output/c1017/ab", "/tmp").ShouldBe("c1017_checkout_under_temp");
        CompletedCardCleanupFixture.TempCheckoutRefusal("/work/worktrees/t/.antiphon/test-output/c1017/ab", "/tmp/").ShouldBeNull();
        CompletedCardCleanupFixture.TempCheckoutRefusal("/tmpx/t/.antiphon/test-output/c1017/ab", "/tmp/").ShouldBeNull();
    }

    [Test]
    public void C1230_ConfiguredReportRootDecidesTheTempRefusal()
    {
        // The store falls back to a configured ReportStorageRoot when the checkout is under temp (CARD-0824 R-5).
        CompletedCardCleanupFixture.FixtureRootRefusal("/tmp/c1017/ab", "/work/.antiphon-test-evidence/r", "/tmp/").ShouldBeNull();
        CompletedCardCleanupFixture.FixtureRootRefusal("/tmp/c1017/ab", null, "/tmp/").ShouldBe("c1017_checkout_under_temp");
        CompletedCardCleanupFixture.FixtureRootRefusal("/tmp/c1017/ab", "/tmp/reports", "/tmp/").ShouldBe("c1017_checkout_under_temp");
        CompletedCardCleanupFixture.FixtureRootRefusal("/work/t/c1017/ab", null, "/tmp/").ShouldBeNull();
    }

    [Test]
    public async Task C1017_UniqueOrdinaryOwner()
    {
        foreach (var vector in new[] { "exact-path", "short-prefix" })
        {
            await using var f = await CompletedCardCleanupFixture.CreateAsync();
            await using var writer = f.Host.CreateContext();
            var id = vector == "short-prefix" ? Guid.ParseExact(f.TaskId.ToString("N")[..8] + Guid.NewGuid().ToString("N")[8..], "N") : Guid.NewGuid();
            writer.AgentTasks.Add(new AgentTask { Id = id, RootTaskId = id, Title = vector, Goal = "fixture",
                Status = AgentTaskStatus.Succeeded, Workspace = WorkspaceMode.Worktree,
                WorktreePath = vector == "exact-path" ? f.Tree : Path.Combine(f.Host.Fixture.Root, "other"),
                WorktreeBranch = vector == "short-prefix" ? "feat/card-task-" + f.TaskId.ToString("N")[..8] : "other",
                CreatedAt = DateTime.UtcNow });
            await writer.SaveChangesAsync();
            await f.CleanupAsync();
            var ambiguousIntents = await f.IntentsAsync();
            ambiguousIntents.ShouldBe(0);
            (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        }
    }

    [Test]
    public async Task C1017_ReopenBeforeIntentRevokes()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        await f.CleanupAsync(executor => executor.BeforeIntentAsync = _ => f.MoveAsync(f.ReviewColumnId));
        var destructiveCalls = f.Host.Fixture.Git.RegistrationDrops.Count;
        destructiveCalls.ShouldBe(0);
        (await f.IntentsAsync()).ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
    }

    [Test]
    public async Task C1017_IntentBeforeReopenKeepsFence()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var oldPathLaunches = -1;
        var result = await f.CleanupAsync(executor => executor.AfterIntentAsync = async ct =>
        {
            await f.MoveAsync(f.ReviewColumnId, ct);
            await using var scope = f.Host.Services.CreateAsyncScope();
            var journal = scope.ServiceProvider.GetRequiredService<IWorkspaceReservationJournal>();
            var key = WorkspaceReservationKey.For(f.Tree, "feat/card-task-" + f.TaskId.ToString("N")[..8], f.Host.Fixture.Repository);
            oldPathLaunches = (await journal.TryAdmitConsumerAsync(new(key, WorkspaceReservationKind.Launch, f.TaskId, null, null), ct)).Accepted ? 1 : 0;
            var fresh = WorkspaceReservationKey.For(Path.Combine(f.Host.Fixture.Root, "trees", "fresh"), "feat/fresh", f.Host.Fixture.Repository);
            (await journal.TryAdmitConsumerAsync(new(fresh, WorkspaceReservationKind.Launch, f.TaskId, null, null), ct)).Accepted.ShouldBeTrue();
        });
        oldPathLaunches.ShouldBe(0);
        result.IsClean.ShouldBeTrue(result.Residue);
        await f.AssertRemovedAsync();
    }

    [Test]
    public async Task C1017_ActiveConsumersHold()
    {
        foreach (var kind in new[] { "follow-up", "child", "repair", "land", "session" })
        {
            await using var f = await CompletedCardCleanupFixture.CreateAsync();
            var consumerId = Guid.NewGuid();
            await using (var writer = f.Host.CreateContext())
            {
                if (kind == "session") writer.AgentSessions.Add(new AgentSession
                {
                    Id = consumerId, Status = SessionStatus.Running, Cwd = f.Tree,
                    CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow
                });
                else writer.AgentTasks.Add(new AgentTask
                {
                    Id = consumerId, RootTaskId = f.TaskId, ParentTaskId = kind == "child" ? f.TaskId : null,
                    RepairSourceTaskId = kind == "repair" ? f.TaskId : null,
                    Role = kind == "land" ? AgentTaskRole.Merge : AgentTaskRole.Code,
                    Status = AgentTaskStatus.Working, Workspace = WorkspaceMode.Shared, WorkingDirectory = f.Tree,
                    Title = kind, Goal = "real workspace consumer", CreatedAt = DateTime.UtcNow
                });
                await writer.SaveChangesAsync();
            }
            await using var scope = f.Host.Services.CreateAsyncScope();
            var journal = scope.ServiceProvider.GetRequiredService<IWorkspaceReservationJournal>();
            var key = WorkspaceReservationKey.For(f.Tree, "feat/card-task-" + f.TaskId.ToString("N")[..8], f.Host.Fixture.Repository);
            var owner = await journal.TryAdmitConsumerAsync(new(key, WorkspaceReservationKind.Launch,
                kind == "session" ? null : consumerId, kind == "session" ? consumerId : null, null), CancellationToken.None);
            owner.Accepted.ShouldBeTrue(kind);
            await f.CleanupAsync();
            var admittedIntents = await f.IntentsAsync();
            admittedIntents.ShouldBe(0, kind);
            (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
            await using (var writer = f.Host.CreateContext())
            {
                if (kind == "session")
                    await writer.AgentSessions.Where(s => s.Id == consumerId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SessionStatus.Stopped));
                else await writer.AgentTasks.Where(t => t.Id == consumerId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, AgentTaskStatus.Succeeded));
            }
            await journal.ReleaseConsumerAsync(owner.Snapshot!.Id, owner.Snapshot.Generation, CancellationToken.None);
            (await f.CleanupAsync()).IsClean.ShouldBeTrue();
            await f.AssertRemovedAsync();
        }
    }

    [Test]
    public async Task C1017_RecoveryDebtHolds()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        await using (var writer = f.Host.CreateContext())
        {
            writer.AgentTaskLandRequests.Add(new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = f.TaskId, IsPending = true,
                RequestedAt = DateTime.UtcNow, LastEvaluatedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow });
            await writer.SaveChangesAsync();
        }
        await f.CleanupAsync();
        var settledRemovalCalls = f.Host.Fixture.Git.RegistrationDrops.Count;
        settledRemovalCalls.ShouldBe(0);
        (await f.IntentsAsync()).ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
    }

    [Test]
    public async Task C1017_SnapshotAttemptIsFresh()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        await f.CleanupAsync(executor => executor.BeforeIntentAsync = _ => f.ChangeTaskAsync(t => t.Attempt++));
        var staleIntentCount = await f.IntentsAsync();
        staleIntentCount.ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
    }

    [Test]
    public async Task C1017_SnapshotReportIsFresh()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        await f.CleanupAsync(executor => executor.BeforeIntentAsync = _ => f.ChangeTaskAsync(t => t.Result += "new author detail\n"));
        var staleIntentCount = await f.IntentsAsync();
        staleIntentCount.ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
    }

    [Test]
    public async Task C1017_NoDbLockAcrossIo()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var secondWriterCommittedBeforeIoRelease = false;
        f.Host.Fixture.Git.BeforeUnregister = async _ =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await f.MoveAsync(f.ReviewColumnId, deadline.Token); secondWriterCommittedBeforeIoRelease = true; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        };
        var result = await f.CleanupAsync();
        secondWriterCommittedBeforeIoRelease.ShouldBeTrue();
        result.IsClean.ShouldBeTrue(result.Residue);
        await f.AssertRemovedAsync();
    }

    [Test]
    public async Task C1017_SharedAndBorrowedExcluded()
    {
        foreach (var mode in new[] { WorkspaceMode.Shared, WorkspaceMode.ReadOnly, WorkspaceMode.Worktree })
        {
            await using var fixture = await CompletedCardCleanupFixture.CreateAsync();
            if (mode == WorkspaceMode.Worktree) await fixture.BindRepairOwnerAsync(borrowed: true);
            else await fixture.ChangeTaskAsync(t => t.Workspace = mode);
            await fixture.CleanupAsync();
            var originalBytes = fixture.OriginalBytes;
            var borrowedBytes = await fixture.SentinelAsync();
            borrowedBytes.ShouldBe(originalBytes);
        }
        await using var owned = await CompletedCardCleanupFixture.CreateAsync();
        await owned.BindRepairOwnerAsync(borrowed: false);
        (await owned.CleanupAsync()).IsClean.ShouldBeTrue();
        await owned.AssertRemovedAsync();
    }

    [Test]
    public async Task C1017_SourceLandingExcluded()
    {
        await using var fixture = await CompletedCardCleanupFixture.CreateAsync();
        await fixture.BindSourceLandingAsync();
        await fixture.CleanupAsync();
        var verificationTreeExists = Directory.Exists(fixture.Tree);
        verificationTreeExists.ShouldBeTrue();
        (await fixture.SentinelAsync()).ShouldBe(fixture.OriginalBytes);
        await using var ordinary = await CompletedCardCleanupFixture.CreateAsync();
        await ordinary.ChangeTaskAsync(t => t.Role = AgentTaskRole.Mutation);
        (await ordinary.CleanupAsync()).IsClean.ShouldBeTrue();
        await ordinary.AssertRemovedAsync();
    }

    [Test]
    public async Task C1017_SlotAndCanonicalExcluded()
    {
        await using var fixture = await CompletedCardCleanupFixture.CreateAsync("reusable-slot");
        await fixture.CleanupAsync();
        var originalBytes = fixture.OriginalBytes;
        var slotSentinel = await fixture.SentinelAsync();
        slotSentinel.ShouldBe(originalBytes);
        foreach (var root in new[] { "canonical", "land", "external-evidence", "runner-state" })
        {
            await using var protectedRoot = await CompletedCardCleanupFixture.CreateAsync();
            await protectedRoot.RebindProtectedRootAsync(root);
            await protectedRoot.CleanupAsync();
            (await protectedRoot.SentinelAsync()).ShouldBe(protectedRoot.OriginalBytes, root);
            (await protectedRoot.IntentsAsync()).ShouldBe(0, root);
        }
        await using var ordinary = await CompletedCardCleanupFixture.CreateAsync();
        (await ordinary.CleanupAsync()).IsClean.ShouldBeTrue();
        await ordinary.AssertRemovedAsync();
    }

    [Test]
    public async Task C1017_DiscoverPostDoneAttempts()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var (cardId, doneId) = await SeedAsync(schema);
        var taskId = await SeedTaskAsync(schema, cardId);
        await DoneAsync(schema, cardId, doneId);
        await using (var first = Connect(schema))
        {
            var ids = await Cleanup(first).DiscoverAsync(cardId, CancellationToken.None);
            ids.ShouldHaveSingleItem();
            var endpoint = await first.CardWorktreeCleanupEndpoints.SingleAsync();
            endpoint.State = CardWorktreeCleanupEndpointState.Complete;
            await first.SaveChangesAsync();
        }
        await using (var writer = Connect(schema))
        {
            var task = await writer.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.Attempt = 2;
            task.Status = AgentTaskStatus.Working;
            await writer.SaveChangesAsync();
        }
        await using (var restarted = Connect(schema))
            await Cleanup(restarted).DiscoverAsync(cardId, CancellationToken.None);
        await using var observer = Connect(schema);
        var targetAttempts = await observer.CardWorktreeCleanupTargets.OrderBy(t => t.TaskAttempt).Select(t => t.TaskAttempt).ToArrayAsync();
        targetAttempts.ShouldBe(new[] { 1, 2 });
        (await observer.AgentTasks.SingleAsync(t => t.Id == taskId)).Status.ShouldBe(AgentTaskStatus.Working);
        (await observer.CardWorktreeCleanupEndpoints.CountAsync(e => e.OperationId != null)).ShouldBe(0);
    }

    [Test]
    public async Task C1017_ExactCardBinding()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var (cardId, doneId) = await SeedAsync(schema);
        var (foreignCardId, _) = await SeedAsync(schema);
        var ownTaskId = await SeedTaskAsync(schema, cardId);
        var foreignTaskId = await SeedTaskAsync(schema, foreignCardId);
        await DoneAsync(schema, cardId, doneId);
        await using (var writer = Connect(schema))
            await Cleanup(writer).DiscoverAsync(cardId, CancellationToken.None);
        await using var observer = Connect(schema);
        var targets = await observer.CardWorktreeCleanupTargets.Select(t => t.TaskId).ToArrayAsync();
        targets.ShouldNotContain(foreignTaskId);
        targets.ShouldBe(new[] { ownTaskId });
    }

    [Test]
    public async Task C1017_DuplicateDoneIsIdempotent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var (cardId, doneId) = await SeedAsync(schema);
        await SeedTaskAsync(schema, cardId);
        await DoneAsync(schema, cardId, doneId);
        await using (var simulateOldVersion = Connect(schema))
        {
            // A historical Done revision whose callback was absent still needs discovery.
            simulateOldVersion.CardWorktreeCleanups.RemoveRange(await simulateOldVersion.CardWorktreeCleanups.ToListAsync());
            await simulateOldVersion.SaveChangesAsync();
        }
        await using var first = Connect(schema);
        await using var second = Connect(schema);
        var arrived = 0;
        var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Barrier(CancellationToken ct)
        {
            if (Interlocked.Increment(ref arrived) == 2) bothReady.TrySetResult();
            await bothReady.Task.WaitAsync(ct);
        }
        var results = await Task.WhenAll(
            Cleanup(first, Barrier).DiscoverAsync(cardId, CancellationToken.None),
            Cleanup(second, Barrier).DiscoverAsync(cardId, CancellationToken.None));
        await using var observer = Connect(schema);
        var generationRows = await observer.CardWorktreeCleanups.ToListAsync();
        generationRows.Count.ShouldBe(1);
        var target = await observer.CardWorktreeCleanupTargets.SingleAsync();
        results[0].ShouldBe([target.Id]);
        results[1].ShouldBe([target.Id]);
        (await observer.CardWorktreeCleanupEndpoints.CountAsync()).ShouldBe(1);
        (await observer.CardWorktreeCleanupEndpoints.CountAsync(e => e.OperationId != null)).ShouldBe(0);
    }

    [Test]
    public async Task C1017_DoneSaveIsAtomic()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var (cardId, doneId) = await SeedAsync(schema);
        await using (var writer = Connect(schema))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync();
            var card = await writer.Cards.SingleAsync(c => c.Id == cardId);
            await Cards(writer).MoveAsync(cardId, new MoveCardRequest(doneId, card.ConcurrencyToken, "completed"), CancellationToken.None);
            await using var observer = Connect(schema);
            (await observer.Cards.SingleAsync(c => c.Id == cardId)).Status.ShouldBe(CardStatus.Review);
            (await ReadObligationsAsync(schema, cardId)).ShouldBeEmpty();
            await transaction.RollbackAsync();
        }
        await using (var observer = Connect(schema))
        {
            (await observer.Cards.SingleAsync(c => c.Id == cardId)).Status.ShouldBe(CardStatus.Review);
            (await observer.CardRevisions.CountAsync(r => r.CardId == cardId)).ShouldBe(0);
            (await ReadObligationsAsync(schema, cardId)).ShouldBeEmpty();
        }
        await using (var writer = Connect(schema))
        {
            var card = await writer.Cards.SingleAsync(c => c.Id == cardId);
            await Cards(writer).MoveAsync(cardId, new MoveCardRequest(doneId, card.ConcurrencyToken, "completed"), CancellationToken.None);
        }
        // A new context/connection observes the actual card-service commit, not tracked entities.
        await using var restarted = Connect(schema);
        var revision = await restarted.CardRevisions.SingleAsync(r => r.CardId == cardId && r.ToStatus == CardStatus.Done);
        var committedObligations = await ReadObligationsAsync(schema, cardId);
        committedObligations.ShouldHaveSingleItem().ShouldBe(revision.Id);
        (await restarted.Cards.SingleAsync(c => c.Id == cardId)).Status.ShouldBe(CardStatus.Done);
    }

    private static CardWorktreeCleanupService Cleanup(AppDbContext db, Func<CancellationToken, Task>? beforeSave = null) =>
        new(new CardWorktreeCleanupStore(db), new EfUnitOfWork(db), new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(db), new EfUnitOfWork(db), new EfRowLocks(db)), TimeProvider.System)
        { BeforeInventorySaveAsync = beforeSave };

    private static AppDbContext Connect(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private static CardService Cards(AppDbContext db) =>
        new(new CardStore(db), new CardContextUsageReader(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfAdvisoryLocks(db),
            null!, null!, null!, new MockEventBus(), TimeProvider.System, null!);

    private static async Task DoneAsync(IsolatedTestSchema schema, Guid cardId, Guid doneId)
    {
        await using var db = Connect(schema);
        var card = await db.Cards.SingleAsync(c => c.Id == cardId);
        await Cards(db).MoveAsync(cardId, new MoveCardRequest(doneId, card.ConcurrencyToken, "completed"), CancellationToken.None);
    }

    private static async Task<Guid> SeedTaskAsync(IsolatedTestSchema schema, Guid cardId)
    {
        var id = Guid.NewGuid();
        var path = Path.Combine(Path.GetTempPath(), "c1017-" + cardId.ToString("N"), "card-task-" + id.ToString("N")[..8]);
        await using var db = Connect(schema);
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, CardId = cardId, Title = "CARD-1017 cleanup", Goal = "fixture",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            RepoPath = Path.GetDirectoryName(path), WorktreePath = path, WorkingDirectory = path,
            WorktreeBranch = "feat/card-task-" + id.ToString("N")[..8], Attempt = 1,
            Status = AgentTaskStatus.Succeeded, CreatedAt = DateTime.UtcNow.AddHours(-5),
            CompletedAt = DateTime.UtcNow.AddHours(-3), Result = "fixture report", ReplyTo = AgentTaskReplyTo.None
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<(Guid CardId, Guid DoneId)> SeedAsync(IsolatedTestSchema schema)
    {
        await using var db = Connect(schema);
        var project = new Project { Id = Guid.NewGuid(), Name = "cleanup fixture " + Guid.NewGuid().ToString("N"), GitRepositoryUrl = "https://example.test/c1017.git", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var board = new Board { Id = Guid.NewGuid(), Project = project, Name = "cleanup fixture", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var review = new BoardColumn { Id = Guid.NewGuid(), Board = board, StateKey = "review", Name = "Review", CardStatus = CardStatus.Review, ColumnOrder = 0 };
        var done = new BoardColumn { Id = Guid.NewGuid(), Board = board, StateKey = "done", Name = "Done", CardStatus = CardStatus.Done, IsTerminal = true, ColumnOrder = 1 };
        board.Columns.Add(review);
        board.Columns.Add(done);
        var card = new Card { Id = Guid.NewGuid(), Board = board, BoardColumn = review, Identifier = "CARD-1017", Title = "cleanup fixture", Status = CardStatus.Review,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, ConcurrencyToken = Guid.NewGuid() };
        db.Cards.Add(card);
        await db.SaveChangesAsync();
        return (card.Id, done.Id);
    }

    private static async Task<List<Guid>> ReadObligationsAsync(IsolatedTestSchema schema, Guid cardId)
    {
        await using var connection = new NpgsqlConnection(schema.ConnectionString);
        await connection.OpenAsync();
        // Baseline compatibility: the current defect has no obligation table at all.
        // Absence means zero obligations; an existing table must provide real persisted rows.
        await using var present = new NpgsqlCommand("SELECT to_regclass('\"CardWorktreeCleanups\"') IS NOT NULL", connection);
        if ((bool)(await present.ExecuteScalarAsync())! == false) return [];
        await using var query = new NpgsqlCommand("SELECT \"DoneRevisionId\" FROM \"CardWorktreeCleanups\" WHERE \"CardId\" = @card", connection);
        query.Parameters.AddWithValue("card", cardId);
        await using var rows = await query.ExecuteReaderAsync();
        var result = new List<Guid>();
        while (await rows.ReadAsync()) result.Add(rows.GetGuid(0));
        return result;
    }
}

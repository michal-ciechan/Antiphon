using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

internal sealed class CompletedCardSchedulingFixture(CompletedCardCleanupFixture card, CompletedCardMirrorFixture? mirror = null)
{
    internal readonly WorktreeResidueSweepTests.RecordingResidueWorktrees Inventory = new();
    internal Func<CancellationToken, Task>? BeforeIntent { get; init; }
    internal Func<CancellationToken, Task>? AfterIntent { get; init; }
    internal Action<AppDbContext>? Configure { get; set; }

    private WorktreeResidueSweepService Sweep(IServiceProvider services)
    {
        var db = services.GetRequiredService<AppDbContext>();
        Configure?.Invoke(db);
        var executor = services.GetRequiredService<CardWorktreeCleanupExecutor>();
        executor.BeforeIntentAsync = BeforeIntent;
        executor.AfterIntentAsync = AfterIntent;
        return new(new WorktreeResidueSweepStore(db), new EfUnitOfWork(db), Inventory,
            Options.Create(card.Residue), services.GetRequiredService<IOptions<GitSettings>>(),
            card.Host.Clock, NullLogger<WorktreeResidueSweepService>.Instance,
            services.GetRequiredService<TaskWorktreeRetirementService>(), services.GetRequiredService<AgentTaskLandService>(),
            cards: new(services.GetRequiredService<CardWorktreeCleanupService>(),
                executor, mirror?.Coordinator(db, services)));
    }

    internal async Task<WorktreeResidueRunDto> PreviewAsync(Guid? project = null, Guid? board = null)
    {
        await using var scope = card.Host.Services.CreateAsyncScope();
        return await Sweep(scope.ServiceProvider).PreviewAsync(project, board, default);
    }

    internal async Task<WorktreeResidueRun> RunAsync(CancellationToken ct = default)
    {
        await using var scope = card.Host.Services.CreateAsyncScope();
        await Sweep(scope.ServiceProvider).RunAsync(ct);
        var id = scope.ServiceProvider.GetRequiredService<AppDbContext>().WorktreeResidueRuns.Local.Single().Id;
        await using var observer = card.Host.CreateContext();
        return await observer.WorktreeResidueRuns.SingleAsync(r => r.Id == id && r.FinishedAt != null && !r.Preview, ct);
    }

    internal async Task<List<WorktreeResidueRunCandidate>> RowsAsync(Guid runId)
    {
        await using var db = card.Host.CreateContext();
        return await db.WorktreeResidueRunCandidates.Where(c => c.RunId == runId).ToListAsync();
    }

    internal async Task<Guid> PreviewRunAsync()
    {
        await using var db = card.Host.CreateContext();
        var run = new WorktreeResidueRun { Id = Guid.NewGuid(), StartedAt = DateTime.UtcNow, Preview = true, ActionBudget = 25 };
        db.WorktreeResidueRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    // The original land keeps disposable evidence. The cleanup-only request can then
    // prove the difference between a queued retry and an authorized CardDone removal.
    internal async Task<Guid> PublishAsync()
    {
        await card.Host.Fixture.RequiredAsync(card.Tree, "push", "origin", "HEAD");
        await card.Host.RequestAsync(expectedSourceSha: card.Host.Fixture.SeedSha);
        await card.Host.RunQueuedAsync();
        await using var db = card.Host.CreateContext();
        var op = (await card.Host.OperationAsync()).ShouldNotBeNull(
            string.Join(" ", await db.AgentTaskEvents.Select(e => e.Detail).ToListAsync()));
        new AgentTaskLandingState().HasPublication(op).ShouldBeTrue(op.LastReason);
        op.Cleanup.ShouldBe(LandCleanupStatus.Refused);
        (await card.SentinelAsync()).ShouldBe(card.OriginalBytes);
        return op.Id;
    }

    internal async Task<Guid> AddLegacyAsync(bool publication, Guid? cardId = null, Guid? project = null)
    {
        var g = card.Host.Fixture;
        var id = Guid.NewGuid();
        var suffix = id.ToString("N")[..8];
        var branch = "feat/card-task-" + suffix;
        var path = Path.Combine(g.Root, "trees", "card-task-" + suffix);
        await g.RequiredAsync(g.Repository, "worktree", "add", "-b", branch, path, g.SeedSha);
        var now = card.Host.Clock.GetUtcNow().UtcDateTime;
        await using var db = card.Host.CreateContext();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, CardId = cardId, ProjectId = project, Title = "same name", Goal = "fixture",
            Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree, Attempt = 1, Status = AgentTaskStatus.Succeeded,
            CreatedAt = now.AddHours(-4), CompletedAt = now.AddHours(-3), WorktreePath = path, WorkingDirectory = path,
            WorktreeBranch = branch, WorktreeBaseSha = g.SeedSha, RepoPath = g.Repository, Result = "report", MergeTargetRef = "master"
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        if (!publication)
        {
            await using var scope = card.Host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>().ReleaseAsync(id,
                WorktreeRetirementCrashWorker.ReleaseBody(task, g.SeedSha), new AgentTaskService.Caller(null, null, ""), default);
            return id;
        }

        // Seed the confirmed receipt directly. Only the retry goes through the real queue.
        var key = Guid.NewGuid();
        var destination = await g.Git.DestinationAsync(g.Repository, g.TargetRef, default);
        var op = new AgentTaskLanding
        {
            Id = key, TaskId = id, SchemaVersion = 1, Active = true, CreatedAt = now, UpdatedAt = now,
            RepositoryPath = g.Repository, WorktreePath = path, SourceFullRef = "refs/heads/" + branch,
            CommonDirectory = Path.Combine(g.Repository, ".git"), GitDirectory = Path.Combine(g.Repository, ".git", "worktrees", Path.GetFileName(path)),
            TargetFullRef = g.TargetRef, DestinationFullRef = g.TargetRef, RemoteFingerprint = destination.Fingerprint,
            OriginalSourceSha = g.SeedSha, TargetBeforeSha = g.SeedSha, ExpectedDeletionSha = g.SeedSha,
            VerifiedSourceSha = g.SeedSha, ObservedRemoteTargetSha = g.SeedSha, VerifiedAt = now, RemoteConfirmedAt = now,
            SourcePinned = true, TargetPinned = true, VerificationPassed = true,
            RecoveryRefPrefix = $"refs/antiphon/land/{id:N}/{key:N}", ConfirmationMethod = "push-endpoint-read-fetch-ancestry",
            Phase = LandPhase.CleanupStarted, Cleanup = LandCleanupStatus.Refused, Publication = LandPublicationOutcome.AlreadyPresent
        };
        new AgentTaskLandingState().HasPublication(op).ShouldBeTrue();
        db.AgentTaskLandings.Add(op);
        await db.SaveChangesAsync();
        task.ActiveLandingId = key;
        await db.SaveChangesAsync();
        return id;
    }

    internal async Task<Guid> AddBoardAsync(Guid? project = null)
    {
        await using var db = card.Host.CreateContext();
        var now = DateTime.UtcNow;
        var board = new Board { Id = Guid.NewGuid(), Name = Guid.NewGuid().ToString(), CreatedAt = now, UpdatedAt = now };
        if (project is Guid id) board.ProjectId = id;
        else board.Project = new Project { Id = Guid.NewGuid(), Name = board.Name, GitRepositoryUrl = "https://example.test/x.git", CreatedAt = now, UpdatedAt = now };
        var column = new BoardColumn { Id = Guid.NewGuid(), Board = board, StateKey = "review", Name = "Review", CardStatus = CardStatus.Review };
        var other = new Card { Id = Guid.NewGuid(), Board = board, BoardColumn = column, Identifier = "CARD-1017",
            Title = "same name", Status = CardStatus.Review, CreatedAt = now, UpdatedAt = now, ConcurrencyToken = Guid.NewGuid() };
        db.Cards.Add(other);
        await db.SaveChangesAsync();
        return other.Id;
    }
}

using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class C2531CheckoutDebtEpisodeTests
{
    [Test]
    public Task MetadataOnly() => RunAsync("token-only");

    [Test]
    public Task ChangedInputs() => RunAsync("branch", "working-directory", "mode", "role",
        "source-landing", "slot-id", "generation");

    [Test]
    public Task ChangedAttempt() => RunAsync("attempt", "ref-control", "ref-token", "winner");

    private static async Task RunAsync(params string[] cases)
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        DirectoryInfo checkout;
        using (TestTiming.BeginPhase(TestPhaseKind.Filesystem, "create-tree"))
            checkout = Directory.CreateTempSubdirectory("c2531-");
        try
        {
            foreach (var label in cases)
                await ExerciseAsync(options, checkout.FullName, label, ct);
        }
        finally
        {
            checkout.Delete();
        }
    }

    private static async Task ExerciseAsync(DbContextOptions<AppDbContext> options, string path, string label,
        CancellationToken ct)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var refOnly = label is "ref-control" or "ref-token";
        var (task, debt) = C2531Seed.Pair(now, path, refOnly);
        var landingId = Guid.NewGuid();
        await using var db = new AppDbContext(options);
        var store = new SettlementSyncRecoveryStore(db);
        var work = new EfUnitOfWork(db);
        var locks = new EfRowLocks(db);
        var resolver = new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(db), work, locks);
        using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed"))
        {
            db.Add(task);
            if (label == "source-landing")
                db.Add(new AgentTaskLanding
                {
                    Id = landingId, TaskId = task.Id, Active = false, Phase = LandPhase.Complete,
                    Publication = LandPublicationOutcome.Landed, Cleanup = LandCleanupStatus.Complete,
                    OriginalSourceSha = debt.SourceSha!, CreatedAt = now, UpdatedAt = now,
                });
            if (refOnly)
                db.Add(new TaskRefWorkspaceBinding
                {
                    Id = task.TaskRefWorkspaceBindingId!.Value, TaskId = task.Id, RepositoryPath = task.RepoPath!,
                    CommonDirectory = Path.Combine(task.RepoPath!, ".git"), IdentityPath = task.WorktreePath!,
                    Branch = task.WorktreeBranch!, FullRef = debt.FullRef!, SelectedBaseSha = task.WorktreeBaseSha!,
                    SelectedBaseRef = task.WorktreeBaseRef!, SelectedBaseSource = task.WorktreeBaseSource,
                    PreparationState = TaskRefWorkspacePreparationState.Published, Revision = 1,
                });
            await db.SaveChangesAsync(ct);
            debt.WorkspaceSnapshotJson = await SettlementSyncWorkspaceSnapshot.CaptureAsync(resolver, task, ct);
            (debt.WorkspaceSnapshotJson != null).ShouldBe(refOnly, "captured workspace");
            db.Add(debt);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        (await store.ListDueAsync(now, ct)).Select(row => row.Debt.Id).ToArray().ShouldBe(new[] { debt.Id }, "one due episode");
        var events = new MockEventBus();
        var sweep = C2531Seed.Sweep(db, clock, events);
        var stages = new List<string>();
        var token = Guid.NewGuid();
        var winnerRetry = now.AddHours(4);
        string? winner = null;
        Exception? callbackFailure = null;
        sweep.BoundaryAsync = async (stage, cancel) =>
        {
            stages.Add(stage);
            if (stage != "synced") return;
            try
            {
                await using var writer = new AppDbContext(options);
                var rows = writer.AgentTasks.Where(t => t.Id == task.Id);
                if (label == "winner")
                {
                    var debts = writer.AgentTaskSyncDebts.Where(d => d.Id == debt.Id && d.Revision == debt.Revision + 1);
                    (await debts.ExecuteUpdateAsync(u => u.SetProperty(d => d.Revision, d => d.Revision + 1)
                        .SetProperty(d => d.NextAttemptAt, winnerRetry).SetProperty(d => d.ReasonCode, "competitor"), cancel))
                        .ShouldBe(1, "competing claim");
                    winner = JsonSerializer.Serialize(await writer.AgentTaskSyncDebts.AsNoTracking()
                        .SingleAsync(d => d.Id == debt.Id, cancel));
                }
                else if (label != "ref-control")
                {
                    var changed = label switch
                    {
                        "token-only" or "ref-token" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.ConcurrencyToken, token), cancel),
                        "branch" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.WorktreeBranch, "feat/alternate"), cancel),
                        "working-directory" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.WorkingDirectory, path), cancel),
                        "mode" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.Workspace, WorkspaceMode.Shared), cancel),
                        "role" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.Role, AgentTaskRole.Mutation), cancel),
                        "source-landing" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.SourceLandingOperationId, landingId), cancel),
                        "slot-id" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.RemoteWorkspaceSlotId, "other"), cancel),
                        "generation" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.RemoteWorkspaceSlotGeneration, 6), cancel),
                        "attempt" => rows.ExecuteUpdateAsync(u => u.SetProperty(t => t.Attempt, 2), cancel),
                        _ => throw new ArgumentOutOfRangeException(nameof(label)),
                    };
                    (await changed).ShouldBe(1, "one input update");
                }
            }
            catch (Exception ex)
            {
                callbackFailure = ex;
                throw;
            }
        };

        using (TestTiming.BeginPhase(TestPhaseKind.OurCode, "run"))
            (await sweep.SweepAsync(ct)).ShouldBe(1, "one attempted claim");
        if (callbackFailure != null) throw callbackFailure;
        var current = (await store.FindTaskAsync(task.Id, ct))!;
        current.ConcurrencyToken.ShouldBe(label is "token-only" or "ref-token" ? token : task.ConcurrencyToken, "task revision");
        var persisted = label switch
        {
            "branch" => current.WorktreeBranch == "feat/alternate",
            "working-directory" => current.WorkingDirectory == path && current.WorktreePath == path,
            "mode" => current.Workspace == WorkspaceMode.Shared,
            "role" => current.Role == AgentTaskRole.Mutation,
            "source-landing" => current.SourceLandingOperationId == landingId,
            "slot-id" => current.RemoteWorkspaceSlotId == "other",
            "generation" => current.RemoteWorkspaceSlotGeneration == 6,
            "attempt" => current.Attempt == 2,
            _ => current.Attempt == task.Attempt && current.WorktreeBranch == task.WorktreeBranch,
        };
        persisted.ShouldBeTrue("committed input");
        var result = await store.GetDebtAsync(debt.Id, ct);
        if (label == "winner")
        {
            result.ReasonCode.ShouldBe("competitor", "winner-reason");
            result.NextAttemptAt.ShouldBe(winnerRetry, "winner retry");
            JsonSerializer.Serialize(result).ShouldBe(winner, "winner image");
            stages.ToArray().ShouldBe(new[] { "claimed", "synced" }, "stale claim");
            events.PublishedEvents.ShouldBeEmpty("no stale publish");
        }
        else
        {
            var retry = label is "token-only" or "ref-control";
            result.State.ShouldBe(retry ? AgentTaskSyncDebtState.Pending : AgentTaskSyncDebtState.Held, label);
            result.ReasonCode.ShouldBe(retry ? "runner_sync_dependency_unavailable" : "settlement_sync_episode_changed", "result");
            result.NextAttemptAt.ShouldBe(now.AddMinutes(retry ? 1 : 60), "deadline");
            stages.ToArray().ShouldBe(new[] { "claimed", "synced", "saved" }, "recovery boundaries");
            events.PublishedEvents.Count.ShouldBe(1, "save publish");
        }
        result.Attempts.ShouldBe(0, "no admission");
        result.Revision.ShouldBe(debt.Revision + 2, "pace and write");
        result.ConfirmedSha.ShouldBeNull("no confirmation");
        result.SourceReadyAt.ShouldBeNull("no ready time");
        result.SettlementEventId.ShouldBe(debt.SettlementEventId, "settlement");
        result.SourceSha.ShouldBe(debt.SourceSha, "source");
        result.WorkspaceSnapshotJson.ShouldBe(debt.WorkspaceSnapshotJson, "snapshot");
        (await store.ListDueAsync(now, ct)).ShouldBeEmpty("paced");
    }
}

internal static class C2531Seed
{
    internal static (AgentTask Task, AgentTaskSyncDebt Debt) Pair(DateTime now, string path, bool refOnly = false)
    {
        var id = Guid.NewGuid();
        var repo = Path.Combine(path, "repo");
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "sync", Goal = "sync", Result = "settled", Attempt = 1,
            Status = AgentTaskStatus.Succeeded, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            CreatedAt = now.AddDays(-5), CompletedAt = now.AddDays(-4),
            DesktopWorkspaceKind = refOnly ? DesktopWorkspaceKind.RefOnly : DesktopWorkspaceKind.Checkout,
            TaskRefWorkspaceBindingId = refOnly ? Guid.NewGuid() : null,
            RepoPath = repo, WorkingDirectory = repo, WorktreePath = refOnly ? Path.Combine(path, "identity", id.ToString("N")) : path,
            WorktreeBranch = RemoteWorkspaceService.OwnedBranch(id), WorktreeBaseSha = new string('a', 40),
            WorktreeBaseSource = WorktreeBaseSource.Explicit, WorktreeBaseRef = "refs/heads/master",
            RunnerId = "remote", RemoteWorktreePath = "/mirror/" + id.ToString("N"),
            RemoteWorkspaceSlotId = "slot", RemoteWorkspaceSlotGeneration = 5,
            CompletionProgressEvidenceJson = """{"schemaVersion":1,"remoteSync":{"state":"Pending","confirmedSha":null}}""",
        };
        var primary = new ProgressSourceBaseline(repo, Path.Combine(repo, ".git"), id, refOnly ? null : path,
            "refs/heads/" + task.WorktreeBranch, task.WorktreeBaseSha,
            new ProgressRemoteBaseline(ProgressRemoteState.Present, task.WorktreeBaseSha, new string('e', 64)))
        {
            DesktopWorkspaceKind = task.DesktopWorkspaceKind, TaskRefWorkspaceBindingId = task.TaskRefWorkspaceBindingId,
        };
        task.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(new ProgressBaselineSnapshot(
            refOnly ? 2 : 1, task.CreatedAt, task.CreatedAt, primary, null));
        var debt = new AgentTaskSyncDebt
        {
            Id = Guid.NewGuid(), TaskId = id, Attempt = 1, SettlementEventId = Guid.NewGuid(),
            RunnerId = task.RunnerId, RemoteWorktreePath = task.RemoteWorktreePath, WorktreePath = task.WorktreePath,
            RepositoryPath = repo, FullRef = primary.FullRef, EndpointFingerprint = primary.Remote.EndpointFingerprint,
            BaselineSha = primary.LocalSha, DesktopBeforeSha = primary.LocalSha, SourceSha = new string('b', 40),
            State = AgentTaskSyncDebtState.Pending, NextAttemptAt = now, CreatedAt = now.AddDays(-4),
            UpdatedAt = now.AddDays(-2), Revision = 9,
        };
        return (task, debt);
    }

    internal static SettlementSyncRecoveryService Sweep(AppDbContext db, TimeProvider clock, IEventBus bus,
        ILandingGit? git = null)
    {
        var work = new EfUnitOfWork(db);
        var locks = new EfRowLocks(db);
        var resolver = new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(db), work, locks);
        var workspace = new RemoteWorkspaceService(new SingleRunnerDirectory(new RefusingSessionRunnerClient()),
            git ?? new RemoteWorkspacePreparerFixture.PushOnlyGit(), NullLogger<RemoteWorkspaceService>.Instance, workspaceContexts: resolver);
        return new(new SettlementSyncRecoveryStore(db), work, locks, resolver, workspace, bus, clock,
            NullLogger<SettlementSyncRecoveryService>.Instance, Options.Create(new DelegationSettings { RunnerSyncDebtMaxAttempts = 48 }));
    }
}

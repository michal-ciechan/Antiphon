using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class DispatchPreparationTests
{
    private const string Message = "Include the deferred invoice.";

    [Test]
    public Task Cancel_during_checkout_wins_and_removes_only_the_new_checkout() => DuringCheckoutAsync("cancel");

    [Test]
    public Task Refinement_during_checkout_reaches_the_dispatched_brief() => DuringCheckoutAsync("refine");

    [Test]
    public Task Competing_dispatch_cannot_cut_or_launch_twice() => DuringCheckoutAsync("compete");

    [Test]
    public async Task Contended_queued_refinement_is_refused_without_recording_acceptance()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, Path.GetTempPath());
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, Path.GetTempPath());
        await using var claim = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = {task.Id} FOR UPDATE");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var refusal = await Should.ThrowAsync<ConflictException>(() =>
            provider.GetRequiredService<AgentTaskReplyService>().RefineAsync(task.Id, Message, deadline.Token));
        refusal.StatusCode.ShouldBe(409);
        refusal.Message.ShouldContain("being prepared");
        refusal.Message.ShouldContain("message was not taken");
        await claim.RollbackAsync();
        (await db.AgentTasks.AsNoTracking().SingleAsync()).Goal.ShouldNotContain(Message);
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
    }

    private static async Task DuringCheckoutAsync(string action)
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2817", "seed.txt", "seed\n");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sink = new RemoteWorkspacePreparerFixture.RecordingLaunchSink();
        var entered = new TaskCompletionSource<WorktreeInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, repo.WorktreeRoot,
            worktreeFactory: sp => new SlowCheckout(new WorktreeManager(
                sp.GetRequiredService<IOptions<GitSettings>>(), TimeProvider.System, NullLogger<WorktreeManager>.Instance,
                leases: sp.GetRequiredService<IRepositoryMutationLease>(), landingGit: sp.GetRequiredService<ILandingGit>()),
                entered, release.Task),
            configure: services => services.AddSingleton<IAgentTaskLaunchSink>(sink));
        await using var caller = provider.CreateAsyncScope();
        var db = caller.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, repo.Path);
        async Task<AgentTaskDispatcher.DispatchOneResult> DispatchAsync(AgentTask snapshot)
        {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchOneAsync(snapshot, default);
        }

        var dispatch = DispatchAsync(task);
        WorktreeInfo checkout;
        try
        {
            await Task.WhenAny(dispatch, entered.Task);
            if (dispatch.IsCompleted) throw new InvalidOperationException($"Checkout was bypassed: {await dispatch}");
            checkout = await entered.Task;
            Directory.Exists(checkout.Path).ShouldBeTrue();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            switch (action)
            {
                case "cancel":
                    await caller.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(task.Id, deadline.Token);
                    break;
                case "refine":
                    await provider.GetRequiredService<AgentTaskReplyService>().RefineAsync(task.Id, Message, deadline.Token);
                    break;
                case "compete":
                    (await DispatchAsync(task)).ShouldBe(AgentTaskDispatcher.DispatchOneResult.HeldOnLease);
                    break;
            }
        }
        finally
        {
            release.TrySetResult();
            await dispatch;
        }

        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        if (action == "cancel")
        {
            stored.Status.ShouldBe(AgentTaskStatus.Canceled);
            stored.WorktreePath.ShouldBeNull();
            Directory.Exists(checkout.Path).ShouldBeFalse();
            (await repo.GitReadAsync("worktree", "list", "--porcelain")).ShouldNotContain(checkout.Branch);
            (await repo.GitReadAsync("branch", "--list", checkout.Branch)).Trim().ShouldBeEmpty();
            (await db.AgentSessions.AnyAsync()).ShouldBeFalse();
            sink.Specs.ShouldBeEmpty();
            return;
        }

        if (action == "refine")
        {
            stored.Goal.ShouldContain(Message);
            if (stored.Status == AgentTaskStatus.Queued)
                (await DispatchAsync(stored)).ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
            var body = (await db.SessionQueuedMessages.SingleAsync()).Body;
            // FitBriefForTyping writes a local spill in the task's working directory.
            var path = Path.Combine(stored.WorkingDirectory, ".antiphon", $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md");
            if (File.Exists(path))
            {
                body.ShouldContain(path);
                body = await File.ReadAllTextAsync(path);
            }
            body.ShouldContain("Read the notes.");
            body.ShouldContain(Message);
        }
        else (await dispatch).ShouldBe(AgentTaskDispatcher.DispatchOneResult.Dispatched);
        (await db.AgentSessions.CountAsync()).ShouldBe(1);
        sink.Specs.Count.ShouldBe(1);
    }

    private static async Task<AgentTask> SeedAsync(AppDbContext db, string repo)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "Prepare", Goal = "Read the notes.",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Docs, AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Worktree, RepoPath = repo,
            WorkingDirectory = repo, Status = AgentTaskStatus.Queued, ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow, ConcurrencyToken = Guid.NewGuid(),
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private sealed class SlowCheckout(IWorktreeManager inner, TaskCompletionSource<WorktreeInfo> entered,
        Task release) : IWorktreeManager
    {
        public async Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef,
            RepositoryLease lease, string? branch, CancellationToken ct)
        {
            var info = await inner.CreateAsync(repoPath, cardId, baseRef, lease, branch, ct);
            entered.TrySetResult(info);
            await release.WaitAsync(ct);
            return info;
        }

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            inner.ListAsync(repoPath, ct);
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => throw new NotSupportedException();
        public Task TouchAsync(string worktreePath, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> PruneStaleAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}

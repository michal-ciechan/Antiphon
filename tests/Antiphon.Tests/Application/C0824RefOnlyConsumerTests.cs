using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-0824: provisional real Git/schema/auth and consumer budget.
public sealed class C0824RefOnlyConsumerTests
{
    [Test]
    public async Task Child_auth_uses_explicit_repo_ref_and_remote_execution()
    {
        await using var f = await RefOnlySyncFixture.CreateAsync();
        var (token, hash) = AgentTaskService.NewToken();
        f.Task.TokenHash = hash;
        f.Task.Kind = AgentTaskKind.Orchestrator;
        var session = new AgentSession { Id = Guid.NewGuid(), Cwd = f.Identity,
            RunnerId = f.Task.RunnerId, RunnerStoreId = Guid.NewGuid(), RunnerCwd = f.Task.RemoteWorktreePath,
            Status = SessionStatus.Running, StartedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow };
        f.Db.AgentSessions.Add(session); f.Task.AgentSessionId = session.Id;
        await f.Db.SaveChangesAsync();
        var source = await f.Git.RunnerPushAsync("parent.txt", "frozen parent S");
        (await f.Service().SyncAsync(f.Task, default)).Confirmed.ShouldBeTrue();
        var service = Service(f);
        var caller = await service.AuthenticateAsync(token, default);
        caller.WorkingDirectory.ShouldBe(f.Task.RemoteWorktreePath, "caller-remote-context");
        caller.MayDelegate.ShouldBeTrue("reached:U1:orchestrator:authenticated");
        var later = await f.Git.RunnerPushAsync("later.txt", "parent moved after authentication");
        (await f.Service().SyncAsync(f.Task, default)).Confirmed.ShouldBeTrue();
        (await f.TipAsync()).ShouldBe(later, "reached:U1:moved-parent:before-child");
        var child = await service.CreateAsync(new CreateAgentTaskRequest(Goal: "isolated child"), caller, default);
        var row = await f.Db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == child.Id);
        row.Workspace.ShouldBe(WorkspaceMode.Worktree, "child-own-worktree");
        row.RepoPath.ShouldBe(f.Git.Desktop);
        row.WorktreeBaseRequestedRef.ShouldBe(source, "child-own-worktree-from=S");
        row.RunnerId.ShouldBe(f.Task.RunnerId, "child-remote-runner");
        foreach (var mode in new[] { WorkspaceMode.Shared, WorkspaceMode.ReadOnly })
        {
            var refusal = await Should.ThrowAsync<ConflictException>(() => service.CreateAsync(
                new CreateAgentTaskRequest(Goal: "unsafe shared child", Workspace: mode,
                    WorkingDirectory: f.Git.Desktop), caller, default));
            refusal.Code.ShouldBe("ref_only_child_requires_worktree", "shared-main-refused");
        }
        (await service.CreateMergeTaskAsync(f.Task, ["conflict.cs"], default, "master"))
            .ShouldBeNull("merge-helper-no-identity");
        f.Task.Kind = AgentTaskKind.Worker; await f.Db.SaveChangesAsync();
        caller = await service.AuthenticateAsync(token, default);
        await Should.ThrowAsync<ForbiddenException>(() => service.CreateAsync(
            new CreateAgentTaskRequest(Goal: "worker cannot delegate"), caller, default));
        // A coherent local tuple passes the database's all-or-none constraint and reaches
        // the application refusal. A half tuple would fail setup before this guard.
        session.RunnerId = null; session.RunnerStoreId = null; session.RunnerCwd = null;
        await f.Db.SaveChangesAsync();
        (await Should.ThrowAsync<ConflictException>(() => service.AuthenticateAsync(token, default)))
            .Code.ShouldBe("ref_only_execution_binding_required");
        Directory.Exists(f.Identity).ShouldBeFalse("no-identity-materialization");
    }

    [Test]
    public async Task Decision_and_control_paths_do_not_grant_identity_file_access()
    {
        await RefOnlyDecisionWitness.VerifyAsync();
        await using var f = await RefOnlySyncFixture.CreateAsync();
        Directory.CreateDirectory(f.Identity);
        var session = new AgentSession { Id = Guid.NewGuid(), Cwd = f.Identity,
            RunnerId = f.Task.RunnerId, RunnerStoreId = Guid.NewGuid(), RunnerCwd = f.Task.RemoteWorktreePath,
            Status = SessionStatus.Running, StartedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow };
        f.Db.AgentSessions.Add(session); f.Task.AgentSessionId = session.Id; f.Task.Status = AgentTaskStatus.Working;
        var policy = InternalDecisionPolicy.Normalize(InternalDecisionFixtures.Sample(), AgentTaskRole.Code,
            WorkspaceMode.Worktree, InternalDecisionFixtures.ManualGrantor(), InternalDecisionFixtures.GrantedAt)!;
        f.Task.InternalDecisionPolicyJson = InternalDecisionPolicy.Serialize(policy);
        f.Task.InternalDecisionPolicyHash = InternalDecisionPolicy.Hash(f.Task.InternalDecisionPolicyJson);
        await f.Db.SaveChangesAsync();
        var caller = new AgentTaskService.Caller(f.Task, session.Id, f.Identity);
        var request = new InternalDecisionQuestionRequest(Guid.NewGuid(), f.Task.Attempt, "backup-transport",
            InternalDecisionCategory.ShellTransport, ["scripts/deploy-gym-stat.ps1"], null, null,
            InternalDecisionImpact.None, "Repair quoting?", "Preserve the command arguments.", "Exact bytes compared.");
        var result = await DecisionQuestionTestService.Create(f.Db).CheckAsync(f.Task.Id, request, caller, default);
        result.Disposition.ShouldBe(InternalDecisionDisposition.NeedsHuman, "identity-never-grants-files");
        result.Reason.ShouldBe("ref_only_remote_path_verification_required", "remote-proof-unavailable-is-explicit");
        (await File.ReadAllTextAsync(Path.Combine(f.Git.Desktop, "README.md"))).ShouldBe("base\n");
    }

    [Test]
    public async Task Same_repo_tasks_keep_distinct_ownership_and_display_mode()
    {
        await using var f = await RefOnlySyncFixture.CreateAsync();
        f.Task.Title = "recorded ref only";
        await f.Db.SaveChangesAsync();
        var items = await new HomeTaskService(new HomeTaskStore(f.Db), TimeProvider.System).GetAsync(default);
        var item = items.Items.Single(i => i.Id == f.Task.Id);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(item));
        json.RootElement.TryGetProperty("DesktopWorkspaceKind", out var mode)
            .ShouldBeTrue("display-recorded-mode");
        mode.GetInt32().ShouldBe((int)DesktopWorkspaceKind.RefOnly, "display-ref-only");
        var other = new AgentTask { Id = Guid.NewGuid(), RootTaskId = Guid.NewGuid(),
            RepoPath = f.Task.RepoPath, WorkingDirectory = f.Task.WorkingDirectory,
            WorktreePath = Path.Combine(f.Git.Root, ".ref-only", Guid.NewGuid().ToString("N")),
            WorktreeBaseSha = f.Git.Baseline, RunnerId = f.Task.RunnerId,
            RemoteWorktreePath = f.Task.RemoteWorktreePath + "-other", Workspace = WorkspaceMode.Worktree,
            Status = AgentTaskStatus.Queued };
        other.RootTaskId = other.Id;
        other.WorktreeBranch = RemoteWorkspaceService.OwnedBranch(other.Id);
        var baseline = TaskProgressJson.TryReadBaseline(f.Task.ProgressBaselineJson)!;
        other.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(baseline with
        { Primary = baseline.Primary with { OwnerTaskId = other.Id, FullRef = "refs/heads/" + other.WorktreeBranch } });
        f.Db.AgentTasks.Add(other); await f.Db.SaveChangesAsync();
        await RefOnlyWorkspaceTestSetup.RecordAsync(f.Db, other, f.Git.Git, f.Git.Root);
        await f.Git.RunAsync(f.Git.Desktop, "update-ref", "refs/heads/" + other.WorktreeBranch, f.Git.Baseline, new string('0', 40));
        var first = WorkspaceReservationKey.ForTask(f.Task.WorktreePath, f.Task.WorkingDirectory,
            f.Task.WorktreeBranch, f.Task.RepoPath);
        var second = WorkspaceReservationKey.ForTask(other.WorktreePath, other.WorkingDirectory,
            other.WorktreeBranch, other.RepoPath);
        first.ShouldNotBe(second, "owners-distinct");
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(f.Schema.ConnectionString)));
        await using var provider = services.BuildServiceProvider();
        var journal = new WorkspaceReservationJournal(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var admission = new WorkspaceUseAdmission(journal, new WorkspaceUseAdmissionStore(f.Db));
        var ownerOne = await admission.RequireConsumerAsync(new(first, WorkspaceReservationKind.Launch, f.Task.Id), default);
        var ownerTwo = await admission.RequireConsumerAsync(new(second, WorkspaceReservationKind.Launch, other.Id), default);
        ownerOne.TaskId.ShouldBe(f.Task.Id); ownerTwo.TaskId.ShouldBe(other.Id);
        (await journal.ReadActiveAsync(first, default)).ShouldHaveSingleItem().TaskId.ShouldBe(f.Task.Id, "owners-distinct:admission");
        (await journal.ReadActiveAsync(second, default)).ShouldHaveSingleItem().TaskId.ShouldBe(other.Id, "owners-distinct:second");
        // Journal reservations use an actual workspace coordinate. A fabricated different
        // path with another task's ref is not that task's reservation key.
        var refused = await journal.TryClaimRetirementAsync(new(first, WorkspaceReservationKind.Retirement,
            other.Id, RetirementId: Guid.NewGuid()), default);
        refused.Accepted.ShouldBeFalse("active-owner-fenced");
        refused.Reason.ShouldBe("workspace_in_use");
        var sameRef = WorkspaceReservationKey.For(other.WorktreePath, "refs/heads/" + f.Task.WorktreeBranch, other.RepoPath);
        var crossIdentity = await journal.TryClaimRetirementAsync(new(sameRef, WorkspaceReservationKind.Retirement,
            other.Id, RetirementId: Guid.NewGuid()), default);
        crossIdentity.Accepted.ShouldBeFalse("same-ref-fenced");
        crossIdentity.Reason.ShouldBe("workspace_in_use");
        (await journal.ReadActiveAsync(sameRef, default)).ShouldHaveSingleItem().TaskId
            .ShouldBe(f.Task.Id, "same-ref-owner-visible-across-identities");
        // Ref ownership is admitted by the real binding producer, before a second
        // identity can claim the first task's repository/ref coordinate.
        var collisionId = Guid.NewGuid();
        var collision = new AgentTask { Id = collisionId, RootTaskId = collisionId,
            Workspace = WorkspaceMode.Worktree, WorkingDirectory = f.Task.RepoPath!, RepoPath = f.Task.RepoPath,
            RunnerId = f.Task.RunnerId, WorktreeBranch = f.Task.WorktreeBranch,
            WorktreeBaseSha = f.Git.Baseline, WorktreeBaseRef = "refs/heads/master",
            WorktreeBaseSource = WorktreeBaseSource.Explicit };
        f.Db.AgentTasks.Add(collision); await f.Db.SaveChangesAsync();
        (await Should.ThrowAsync<ConflictException>(() => new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(f.Db), new EfUnitOfWork(f.Db), new EfRowLocks(f.Db))
            .RecordPlannedAsync(collision, f.Binding.CommonDirectory, f.Git.Root, default)))
            .Code.ShouldBe("ref_only_legacy_ref_owner_conflict", "same-ref-fenced");
        (await f.Db.TaskRefWorkspaceBindings.CountAsync(b => b.FullRef == f.Git.FullRef))
            .ShouldBe(1, "one-full-ref-owner");
        item.WorktreePath.ShouldBe(f.Identity, "identity-is-history");
        item.RunnerId.ShouldBe(f.Task.RunnerId);
        Directory.Exists(f.Identity).ShouldBeFalse();
    }

    private static AgentTaskService Service(RefOnlySyncFixture f) => new(new AgentTaskStore(f.Db),
        new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
        Options.Create(new DelegationSettings { MaxDepth = 5, MaxTasksPerRoot = 40 }),
        new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System,
        NullLogger<AgentTaskService>.Instance,
        landingGit: f.Git.Git,
        phoneHome: new PhoneHomeLaunchPolicy(Options.Create(new PhoneHomeRunnerSettings
        { Enabled = true, AllowDelegatedTasks = true, AllowedRunnerId = f.Task.RunnerId!, ClaudeAuthProbeEnabled = false })));
}

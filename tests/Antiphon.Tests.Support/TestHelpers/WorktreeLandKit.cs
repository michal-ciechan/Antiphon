using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>A finished worktree task in a <see cref="ScratchGitRepo"/> and a land service over the production git graph.</summary>
internal static class WorktreeLandKit
{
    internal static async Task<AgentTask> SeedSucceededWorktreeAsync(
        AppDbContext db, DelegationWorktreeService worktrees, ScratchGitRepo repo, Guid? cardId = null)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "land stage-outcome task",
            Goal = "Land me.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = repo.Path,
            RepoPath = repo.Path,
            CardId = cardId,
            Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
        };
        await worktrees.CreateForTaskAsync(task, CancellationToken.None);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    internal static (AgentTaskLandService Land, DelegationWorktreeService Worktrees) CreateLand(
        AppDbContext db, ScratchGitRepo repo, ILandingVerifier? verifier = null)
    {
        var graph = DelegationTestServices.CreateGitGraph(new GitSettings { WorktreeBasePath = repo.WorktreeRoot }, db);
        var worktrees = graph.Worktrees;
        var tasks = new AgentTaskService(
            new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(new DelegationSettings { MaxTasksPerRoot = 40, MaxDepth = 5 }),
            new MockEventBus(),
            new RecordingSessionStopper(),
            TimeProvider.System,
            NullLogger<AgentTaskService>.Instance);
        var land = new AgentTaskLandService(
            new AgentTaskLandStore(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfSetBasedWriter(db),
            worktrees,
            tasks,
            new AgentTaskLandQueue(),
            null!,
            new MockEventBus(),
            TimeProvider.System,
            Options.Create(new DelegationSettings()),
            NullLogger<AgentTaskLandService>.Instance,
            new AgentTaskLandingProtocol(new AgentTaskLandingProtocolStore(db), new LandingProtocolAdmissionReader(db), new EfUnitOfWork(db), new EfRowLocks(db), graph.Git, graph.Leases, graph.Manager, verifier ?? new LandingVerifier(), TimeProvider.System, graph.Journal,
                gitSettings: Options.Create(new GitSettings { WorktreeBasePath = repo.WorktreeRoot }),
                landWorkspace: new LandWorkspace(graph.Git,
                    Options.Create(new GitSettings { WorktreeBasePath = repo.WorktreeRoot }), TimeProvider.System)),
            graph.Leases, graph.Git,
            gitSettings: Options.Create(new GitSettings()));
        return (land, worktrees);
    }

    internal static async Task<LandRequestResult> RequestHeadAsync(AgentTaskLandService land, AgentTask task)
    {
        var sha = (await ScratchGitRepo.GitInAsync(task.WorktreePath!, "rev-parse", "HEAD")).StdOut.Trim();
        var branch = task.WorktreeBranch!.StartsWith("refs/", StringComparison.Ordinal)
            ? task.WorktreeBranch : "refs/heads/" + task.WorktreeBranch;
        var fetch = (await ScratchGitRepo.GitInAsync(task.WorktreePath!, "remote", "get-url", "origin")).StdOut.Trim();
        (await ScratchGitRepo.GitInAsync(task.WorktreePath!, "push", fetch, $"HEAD:{branch}")).Ok.ShouldBeTrue();
        return await land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: sha), CancellationToken.None);
    }

    internal static async Task SeedBuildableAsync(ScratchGitRepo repo)
    {
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "LandProbe.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "Marker.cs"),
            "namespace LandProbe; public static class Marker { public static int Value => 1; }\n");
        await repo.GitAsync("add", ".");
        await repo.GitAsync("commit", "-m", "buildable");
    }
}

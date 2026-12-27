using System.Runtime.InteropServices;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.WorktreeKillLoop.Probe;

/// <summary>The process that is killed: one CreateForTaskAsync, as the dispatcher calls it for a new row of the same task.</summary>
internal static class Worker
{
    public const string Argument = "--worker";
    public const string Started = "START";
    public const string Prepared = "OK|";
    public const string Refused = "REFUSED|";

    public static async Task<int> RunAsync(string repository, string root, Guid id)
    {
        // A process group of its own, so that one signal reaches the git child too.
        if (!OperatingSystem.IsWindows()) _ = SetProcessGroup(0, 0);
        var settings = Options.Create(new GitSettings { WorktreeBasePath = root, WorktreeAddTimeoutSeconds = 180, DefaultBranch = "master" });
        var git = new LandingGit();
        var leases = new RepositoryMutationLease(git);
        var worktrees = new WorktreeManager(settings, TimeProvider.System, NullLogger<WorktreeManager>.Instance, null, leases, git);
        var service = new DelegationWorktreeService(worktrees, new GitService(NullLogger<GitService>.Instance),
            NullLogger<DelegationWorktreeService>.Instance, new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance),
            leases, git, gitSettings: settings);
        var task = new AgentTask
        {
            Id = id, RootTaskId = Guid.NewGuid(), Title = "t", Goal = "g", Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = repository, RepoPath = repository, CreatedAt = DateTime.UtcNow,
        };
        Console.WriteLine(Started);
        Console.Out.Flush();
        try
        {
            await service.CreateForTaskAsync(task, CancellationToken.None);
            Console.WriteLine($"{Prepared}{task.WorktreePath}|{task.WorktreeBranch}|{task.WorktreeBaseSha}");
        }
        catch (ConflictException refusal) { Console.WriteLine(Refused + refusal.Message); }
        catch (Exception error) { Console.WriteLine($"ERROR|{error.GetType().Name}: {error.Message}"); }
        return 0;
    }

    [DllImport("libc", EntryPoint = "setpgid")]
    private static extern int SetProcessGroup(int pid, int group);
}

using System.Diagnostics;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

public partial class WorktreeManagerFilterChildTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel] // Other concurrent spawns can inherit the Linux journal lock.
    [Timeout(45_000)]
    public async Task Finished_git_root_joins_its_pipe_holder_on_cancel_or_timeout(bool timeLimit, CancellationToken ct)
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2858-worktree", "README.md", "seed");
        await using var owner = new FixtureHolderConnection();
        var staged = TestHelperOutput.PathOf("Antiphon.CustodyTestChild", "Antiphon.CustodyTestChild");
        static string Quote(string value) => "'" + value.Replace('\\', '/').Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var invocation = OperatingSystem.IsWindows()
            ? Quote(staged + ".exe")
            : Quote(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") + " " + Quote(staged + ".dll");
        await ScratchGitRepo.WriteExecutableHookAsync(Path.Combine(repo.Path, ".git", "hooks", "post-checkout"),
            "#!/bin/sh\n" + invocation + " " + FixtureHolderProtocol.Command + " " + owner.PipeName + " " + owner.Nonce + " &\nexit 0\n");

        var clock = new FakeTimeProvider();
        var settings = Options.Create(new GitSettings { WorktreeBasePath = repo.WorktreeRoot });
        var addStarted = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new WorktreeManager(settings, TimeProvider.System, NullLogger<WorktreeManager>.Instance)
        {
            GitDeadlineClock = clock,
            StartProcess = start =>
            {
                var process = Process.Start(start);
                if (process is not null && start.ArgumentList.Take(2).SequenceEqual(["worktree", "add"]))
                    addStarted.SetResult(process);
                return process;
            },
        };

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var creation = manager.CreateAsync(repo.Path, "task-deadbeef", "HEAD", cancel.Token);
        try
        {
            var root = await addStarted.Task.WaitAsync(ct);
            await root.WaitForExitAsync(ct);
            var holder = await owner.AcceptAsync(ct);
            holder.HasExited.ShouldBeFalse("the exact hook child still holds redirected output after Git exits");
            creation.IsCompleted.ShouldBeFalse();

            var children = Path.Combine(repo.Path, ".git", "antiphon", "children");
            var journal = Directory.GetFiles(children, "*.json").ShouldHaveSingleItem();
            if (timeLimit)
            {
                clock.Advance(TimeSpan.FromSeconds(settings.Value.WorktreeAddTimeoutSeconds));
                await Should.ThrowAsync<GitCommandTimeoutException>(() => creation);
            }
            else
            {
                cancel.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(() => creation);
            }

            if (OperatingSystem.IsLinux())
                holder.HasExited.ShouldBeTrue("the marker census reaches the reparented hook child");

            var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new FileSystemWatcher(children, Path.GetFileName(journal));
            watcher.Deleted += (_, _) => deleted.TrySetResult();
            watcher.EnableRaisingEvents = true;
            if (!holder.HasExited)
            {
                File.Exists(journal).ShouldBeTrue("an unconfirmed holder must keep the repository fenced");
                await using var fenced = await new RepositoryMutationLease(new LandingGit()).TryAcquireAsync(repo.Path, ct);
                fenced.ShouldBeNull();
                await owner.StopAsync();
            }

            if (File.Exists(journal)) await deleted.Task.WaitAsync(ct);
            await using var next = await new RepositoryMutationLease(new LandingGit()).TryAcquireAsync(repo.Path, ct);
            next.ShouldNotBeNull("the next mutation can proceed after the actual pipe holder exits");
        }
        finally
        {
            cancel.Cancel();
            await owner.StopAsync();
            try { await creation; }
            catch (Exception ex) when (ex is OperationCanceledException or GitCommandTimeoutException) { }
        }
    }
}

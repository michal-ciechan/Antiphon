using System.Diagnostics;
using System.Reflection;
using Antiphon.RepoCommands;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-2842: the throwaway checkouts of a reviewer and of a repo command, over real git and a real mount.</summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ScratchCheckoutTests
{
    /// <summary><c>git worktree remove --force</c> itself empties a mount before it finds the folder "busy".</summary>
    [Test]
    public async Task A_mount_in_a_reviewers_checkout_is_not_emptied()
    {
        using var repo = new Repo();
        var log = new RecordingLogger<GitReviewCheckout>();
        await new GitReviewCheckout(log, new ScratchFolders()).AddAsync(repo.Path, null, null, repo.Head, repo.Folder, CancellationToken.None);
        using var mount = TestMount.AttachOrSkip(repo.Root, "volume", Path.Combine(repo.Folder, "m"));

        await new GitReviewCheckout(log, new ScratchFolders()).RemoveAsync(repo.Path, repo.Folder, CancellationToken.None);

        File.ReadAllText(mount.Kept).ShouldBe("same");
        File.Exists(Path.Combine(repo.Folder, "a.txt")).ShouldBeTrue();
        log.Entries.ShouldContain(e => e.Message.Contains("no_follow_mount: ") && e.Message.Contains(mount.Target));
        repo.Registered().ShouldBeTrue();
        // The next reviewer of the run is told why it gets no checkout.
        (await Should.ThrowAsync<ReviewAgentRunnerException>(() => new GitReviewCheckout(log, new ScratchFolders())
            .AddAsync(repo.Path, null, null, repo.Head, repo.Folder, CancellationToken.None))).Message.ShouldContain("no_follow_mount: ");

        // The server was restarted, and the volume is gone.
        mount.Detach();
        await new GitReviewCheckout(log, new ScratchFolders()).RemoveAsync(repo.Path, repo.Folder, CancellationToken.None);
        Directory.GetFileSystemEntries(Path.GetDirectoryName(repo.Folder)!).ShouldBeEmpty();
        repo.Registered().ShouldBeFalse();
    }

    [Test]
    [Arguments("folder")]
    [Arguments("link")]
    [Arguments("never made here")]
    public async Task Another_folder_at_the_path_is_kept(string other)
    {
        // A folder link needs a privilege there.
        if (other == "link" && OperatingSystem.IsWindows()) return;
        using var repo = new Repo();
        var log = new RecordingLogger<GitReviewCheckout>();
        var checkout = new GitReviewCheckout(log, new ScratchFolders());
        if (other != "never made here")
        {
            await checkout.AddAsync(repo.Path, null, null, repo.Head, repo.Folder, CancellationToken.None);
            Directory.Move(repo.Folder, repo.Folder + "-moved");
        }
        var folder = other == "link" ? Path.Combine(repo.Root, "outside") : repo.Folder;
        Directory.CreateDirectory(folder);
        if (other == "link") Directory.CreateSymbolicLink(repo.Folder, folder);
        // With the .git file of the checkout, so that git takes it for the one it made.
        if (other != "never made here") File.Copy(Path.Combine(repo.Folder + "-moved", ".git"), Path.Combine(folder, ".git"));
        var work = Path.Combine(folder, "work.txt");
        File.WriteAllText(work, "precious");

        await checkout.RemoveAsync(repo.Path, repo.Folder, CancellationToken.None);

        File.ReadAllText(work).ShouldBe("precious");
        log.Entries.ShouldContain(e => e.Message.Contains(repo.Folder));
        (await Should.ThrowAsync<ReviewAgentRunnerException>(() =>
            checkout.AddAsync(repo.Path, null, null, repo.Head, repo.Folder, CancellationToken.None))).Message.ShouldContain(repo.Folder);
        File.ReadAllText(work).ShouldBe("precious");
    }

    /// <summary>Why git's own removal is not enough: it refuses a folder without its .git file, and nothing would delete it later.</summary>
    [Test]
    public async Task A_checkout_that_lost_its_git_file_is_removed()
    {
        using var repo = new Repo();
        var checkout = new GitReviewCheckout(NullLogger<GitReviewCheckout>.Instance, new ScratchFolders());
        await checkout.AddAsync(repo.Path, null, null, repo.Head, repo.Folder, CancellationToken.None);
        File.Delete(Path.Combine(repo.Folder, ".git"));

        await checkout.RemoveAsync(repo.Path, repo.Folder, CancellationToken.None);

        Directory.Exists(repo.Folder).ShouldBeFalse();
        repo.Registered().ShouldBeFalse();
    }

    /// <summary>
    /// A lost reviewer starts again at the same path, so whatever a stopped server left there must not refuse it for ever.
    /// git keeps a worktree locked while it is being added, and that lock outlives a killed git.
    /// </summary>
    [Test]
    [Arguments("inside Make")]
    [Arguments("between the walk and git")]
    [Arguments("inside git worktree add")]
    public async Task What_a_stopped_server_left_does_not_refuse_the_next_checkout(string stopped)
    {
        using var repo = new Repo();
        var checkout = new GitReviewCheckout(NullLogger<GitReviewCheckout>.Instance, new ScratchFolders());
        if (stopped == "inside Make") Directory.CreateDirectory(repo.Folder);
        else
        {
            await checkout.AddAsync(repo.Path, null, null, repo.Head, repo.Folder, CancellationToken.None);
            if (stopped == "inside git worktree add") repo.Git("worktree", "lock", "--reason", "initializing", repo.Folder);
            new ScratchFolders().Delete(repo.Folder).ShouldBeNull();
        }

        await checkout.AddAsync(repo.Path, null, null, repo.Head, repo.Folder, CancellationToken.None);

        File.Exists(Path.Combine(repo.Folder, "a.txt")).ShouldBeTrue();
        if (stopped == "inside git worktree add") repo.Git("worktree", "lock", repo.Folder);
        await checkout.RemoveAsync(repo.Path, repo.Folder, CancellationToken.None);
        Directory.GetFileSystemEntries(Path.GetDirectoryName(repo.Folder)!).ShouldBeEmpty();
        repo.Registered().ShouldBeFalse();
    }

    /// <summary>The same container started again reports another device number for the same folder.</summary>
    [Test]
    [Arguments("device", true)]
    [Arguments("birth", false)]
    public void A_folder_is_known_again_by_its_inode_and_birth(string changed, bool known)
    {
        using var repo = new Repo();
        var folders = new ScratchFolders();
        Directory.CreateDirectory(Path.GetDirectoryName(repo.Folder)!);
        folders.Make(repo.Folder);
        File.WriteAllText(Path.Combine(repo.Folder, "a.txt"), "a");
        var record = repo.Folder + ".made-here";
        var identity = File.ReadAllText(record).Split(':');
        // Windows, and a file system without birth times, keep the whole identity.
        if (identity.Length != 5) return;
        if (changed == "device") identity[2] += "7";
        else identity[4] += "7";
        File.WriteAllText(record, string.Join(':', identity));

        var left = folders.Delete(repo.Folder);

        (left is null).ShouldBe(known);
        File.Exists(Path.Combine(repo.Folder, "a.txt")).ShouldBe(!known);
        File.Exists(record).ShouldBe(!known);
    }

    [Test]
    public void A_link_to_an_empty_folder_is_kept()
    {
        // A folder link needs a privilege there.
        if (OperatingSystem.IsWindows()) return;
        using var repo = new Repo();
        var outside = Directory.CreateDirectory(Path.Combine(repo.Root, "outside")).FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(repo.Folder)!);
        Directory.CreateSymbolicLink(repo.Folder, outside);

        new ScratchFolders().Delete(repo.Folder)!.ShouldContain(repo.Folder);

        new DirectoryInfo(repo.Folder).LinkTarget.ShouldBe(outside);
        Directory.Exists(outside).ShouldBeTrue();
    }

    /// <summary>On Windows a deleted name stays until the last handle on it is closed, and the walk returns after a few tries.</summary>
    [Test]
    public void A_folder_that_outlives_its_delete_keeps_its_record()
    {
        using var repo = new Repo();
        Directory.CreateDirectory(Path.GetDirectoryName(repo.Folder)!);
        new ScratchFolders().Make(repo.Folder);
        File.WriteAllText(Path.Combine(repo.Folder, "a.txt"), "a");

        new ScratchFolders { Renames = WorktreeRenames.System with { DeleteTree = (_, _) => { } } }.Delete(repo.Folder)!.ShouldContain(repo.Folder);

        new ScratchFolders().Delete(repo.Folder).ShouldBeNull("the next pass still knows it");
        Directory.GetFileSystemEntries(Path.GetDirectoryName(repo.Folder)!).ShouldBeEmpty();
    }

    [Test]
    public async Task A_failed_checkout_leaves_nothing_behind()
    {
        using var repo = new Repo();
        // git cannot make its administrative entry there.
        File.WriteAllText(Path.Combine(repo.Path, ".git", "worktrees"), "");

        (await Should.ThrowAsync<ReviewAgentRunnerException>(() => new GitReviewCheckout(NullLogger<GitReviewCheckout>.Instance, new ScratchFolders())
            .AddAsync(repo.Path, null, null, repo.Head, repo.Folder, CancellationToken.None))).Message.ShouldContain("git worktree add at");

        Directory.GetFileSystemEntries(Path.GetDirectoryName(repo.Folder)!).ShouldBeEmpty();
    }

    /// <summary>The server's own way of running a command, and the executor alone as a runner uses it.</summary>
    [Test]
    [Arguments("server")]
    [Arguments("runner")]
    public async Task A_mount_in_a_commands_checkout_is_not_emptied(string where, CancellationToken ct)
    {
        using var repo = new Repo();
        TestMount.AttachOrSkip(repo.Root, "volume", Path.Combine(repo.Root, "probe")).Detach();
        var scratch = Path.Combine(repo.Root, "scratch");
        var running = where == "server" ? OnServerAsync(repo, scratch, ct)
            : RepoCommandExecutor.RunAsync(new RepoCommandJob("acme/tools", repo.Head, "wait", where, repo.Path, scratch, []), ct);
        string? folder;
        while ((folder = Directory.Exists(scratch) ? Directory.EnumerateDirectories(scratch).FirstOrDefault() : null) is null
            || !File.Exists(Path.Combine(folder, "started")))
        {
            running.IsCompleted.ShouldBeFalse();
            await Task.Delay(20, ct);
        }
        using var mount = TestMount.AttachOrSkip(repo.Root, "volume", Path.Combine(folder, "m"));
        File.WriteAllText(Path.Combine(folder, "go"), "");

        var run = await running;

        File.ReadAllText(mount.Kept).ShouldBe("same");
        File.Exists(Path.Combine(folder, "a.txt")).ShouldBeTrue();
        run.ExitCode.ShouldBe(0);
        run.LogTail!.ShouldContain("said something");
        run.LogTail!.ShouldContain("no_follow_mount: ");
        run.LogTail!.ShouldContain(mount.Target);
    }

    private static async Task<RepoCommandRun> OnServerAsync(Repo repo, string scratch, CancellationToken ct)
    {
        var store = DispatchProxy.Create<IChangeStore, LocalRepository>();
        ((LocalRepository)(object)store).Path = repo.Path;
        await using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var hosts = new RepoCommandHosts(null!, services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ScheduleSettings { CommandScratchRoot = scratch }), new ScratchFolders(), NullLogger<RepoCommandHosts>.Instance);
        var target = new RepoCommandTarget("server", RepoCommandPlatform.Current, [], true, true, null);
        var id = Guid.NewGuid();
        var progress = await hosts.StartAsync(target, id, "acme/tools", repo.Head, "wait", ct);
        while (progress.Running)
        {
            await Task.Delay(20, ct);
            progress = await hosts.ProgressAsync(target, id, "acme/tools", repo.Head, "wait", ct);
        }
        return progress.Run!;
    }

    public class LocalRepository : DispatchProxy
    {
        public string Path { get; set; } = "";

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == nameof(IChangeStore.LocalRepositoryPathAsync) ? Task.FromResult<string?>(Path) : throw new NotSupportedException(method?.Name);
    }

    private sealed class Repo : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("c2842-").FullName;
        public string Path => System.IO.Path.Combine(Root, "repo");
        public string Folder => System.IO.Path.Combine(Root, "folders", "run-1");
        public string Head { get; }

        public Repo()
        {
            Directory.CreateDirectory(System.IO.Path.Combine(Path, ".antiphon"));
            File.WriteAllText(System.IO.Path.Combine(Path, "a.txt"), "a");
            // It also ends when its folder goes: a test that fails before "go" would leave it running for ever.
            File.WriteAllText(System.IO.Path.Combine(Path, ".antiphon", "commands.yaml"),
                "commands:\n  wait:\n    run: [sh, -c, \"echo said something; touch started; while [ -e started ] && [ ! -e go ]; do sleep 0.1; done\"]\n");
            Git("init", "-q");
            Git("add", "-A");
            Git("-c", "user.name=t", "-c", "user.email=t@example.test", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "a");
            Head = Git("rev-parse", "HEAD").Trim();
        }

        public bool Registered() => Git("worktree", "list", "--porcelain").Contains("run-1");

        public string Git(params string[] arguments)
        {
            using var process = Process.Start(new ProcessStartInfo("git", ["-C", Path, .. arguments]) { RedirectStandardOutput = true })!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.ShouldBe(0, string.Join(' ', arguments));
            return output;
        }

        public void Dispose() => ReadOnlyDirectory.Delete(Root);
    }
}

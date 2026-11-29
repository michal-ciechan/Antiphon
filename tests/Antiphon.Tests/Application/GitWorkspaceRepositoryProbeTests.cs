using System.Runtime.ExceptionServices;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.ExternalChanges;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace Antiphon.Tests.Application;

[Category("GitIntegration")]
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class GitWorkspaceRepositoryProbeTests
{
    [Test]
    public async Task Plain_directory_is_probed_once_across_repository_queries()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-c2137-");
        try
        {
            var git = new NegativeGit();
            for (var i = 0; i < 10; i++)
            {
                (await git.IsRepositoryAsync(directory.FullName, CancellationToken.None)).ShouldBeFalse();
                (await git.GetRepoToplevelAsync(directory.FullName, CancellationToken.None)).ShouldBeNull();
                (await git.GetWorkspaceInfoAsync(directory.FullName, CancellationToken.None)).IsGitRepository.ShouldBeFalse();
            }

            git.Calls.ShouldBe(1);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public async Task Missing_and_plain_paths_raise_no_first_chance_git_or_metadata_errors()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-c2137-");
        try
        {
            var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance);
            var options = Options.Create(new GitSettings());
            var worktrees = new WorktreeManager(options, TimeProvider.System, NullLogger<WorktreeManager>.Instance);
            var cardFiles = new CardFileRepository(new GitProcessGate(1), options, NullLogger<CardFileRepository>.Instance);
            var missing = Path.Combine(directory.FullName, "missing");
            var child = directory.CreateSubdirectory("plain");
            var active = new AsyncLocal<bool>();
            var throws = 0;
            void Count(object? sender, FirstChanceExceptionEventArgs args)
            {
                if (active.Value && args.Exception is LibGit2Sharp.RepositoryNotFoundException
                    or Win32Exception or FileNotFoundException or DirectoryNotFoundException)
                    Interlocked.Increment(ref throws);
            }

            AppDomain.CurrentDomain.FirstChanceException += Count;
            active.Value = true;
            try
            {
                foreach (var path in new[] { child.FullName, missing })
                {
                    (await git.GetRepoToplevelAsync(path, CancellationToken.None)).ShouldBeNull();
                    (await git.IsRepositoryAsync(path, CancellationToken.None)).ShouldBeFalse();
                    (await worktrees.ScanDelegateWorktreesAsync(path, CancellationToken.None)).ShouldBeEmpty();
                    cardFiles.ValidatePath(directory.FullName, Path.Combine(path, "new.md"));
                }
                WorktreeNestedRepositories.Find(directory.FullName).ShouldBeEmpty();
            }
            finally
            {
                active.Value = false;
                AppDomain.CurrentDomain.FirstChanceException -= Count;
            }
            throws.ShouldBe(0);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public async Task Enclosing_init_is_recognized_when_the_negative_entry_expires()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-c2137-");
        try
        {
            var clock = new FakeTimeProvider();
            var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: clock);
            var child = directory.CreateSubdirectory("child").FullName;
            (await git.GetRepoToplevelAsync(child, CancellationToken.None)).ShouldBeNull();

            await InitAsync(directory.FullName, "init");
            // Init changed the parent directory, leaving the queried directory's mtime intact.
            (await git.GetRepoToplevelAsync(child, CancellationToken.None)).ShouldBeNull();
            clock.Advance(GitRepositoryProbeCache.Lifetime);
            (await git.GetRepoToplevelAsync(child, CancellationToken.None)).ShouldBe(directory.FullName, StringCompareShould.IgnoreCase);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public async Task Explicit_refresh_bypasses_an_unexpired_negative_entry()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-c2137-");
        try
        {
            var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: new FakeTimeProvider());
            var child = directory.CreateSubdirectory("child").FullName;
            (await git.GetRepoToplevelAsync(child, CancellationToken.None)).ShouldBeNull();

            await InitAsync(directory.FullName, "init");
            (await git.GetRepoToplevelAsync(child, refresh: true, CancellationToken.None))
                .ShouldBe(directory.FullName, StringCompareShould.IgnoreCase);
            (await git.IsRepositoryAsync(child, CancellationToken.None)).ShouldBeTrue();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public async Task Gitfile_at_the_probe_root_is_recognized_on_directory_mtime_change()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-c2137-");
        try
        {
            var checkout = directory.CreateSubdirectory("checkout").FullName;
            var admin = Path.Combine(directory.FullName, "admin");
            Directory.SetLastWriteTimeUtc(checkout, DateTime.UtcNow.AddDays(-1));
            var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: new FakeTimeProvider());
            (await git.IsRepositoryAsync(checkout, CancellationToken.None)).ShouldBeFalse();

            await InitAsync(checkout, "init", "--separate-git-dir", admin);
            (await git.IsRepositoryAsync(checkout, CancellationToken.None)).ShouldBeTrue();
            (await git.GetRepoToplevelAsync(checkout, CancellationToken.None)).ShouldBe(checkout, StringCompareShould.IgnoreCase);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public void Negative_cache_evicts_at_capacity()
    {
        var cache = new GitRepositoryProbeCache(new FakeTimeProvider());
        var stamp = new GitRepositoryProbeCache.Stamp(DateTime.UnixEpoch, 0);
        for (var i = 0; i <= GitRepositoryProbeCache.MaxEntries; i++)
            cache.Record($"repo-{i}", stamp);

        Enumerable.Range(0, GitRepositoryProbeCache.MaxEntries + 1)
            .Count(i => cache.IsKnownAbsent($"repo-{i}", stamp))
            .ShouldBe(GitRepositoryProbeCache.MaxEntries);
    }

    [Test]
    public async Task Workflow_poll_skips_missing_and_plain_directories_before_fetch()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-c2137-");
        try
        {
            var poller = new ChangeDetectionService(null!, Options.Create(new GitSettings()),
                NullLogger<ChangeDetectionService>.Instance);
            foreach (var path in new[] { directory.FullName, Path.Combine(directory.FullName, "missing") })
                await poller.DetectExternalChangesForWorkflowAsync(null!, null!, Guid.NewGuid(), "main", path, CancellationToken.None);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public void Git_filesystem_boundary_is_absence_but_other_fatal_errors_are_unavailable()
    {
        const string boundary = "fatal: not a git repository (or any parent up to mount point /tmp)\n"
            + "Stopping at filesystem boundary (GIT_DISCOVERY_ACROSS_FILESYSTEM not set).\n";
        GitRepositoryProbeCache.IsAbsent(128, boundary).ShouldBeTrue();
        GitRepositoryProbeCache.IsAbsent(128, "fatal: detected dubious ownership in repository").ShouldBeFalse();
        GitRepositoryProbeCache.IsAbsent(128, "fatal: not a git repository: /tmp/.git").ShouldBeFalse();
        GitRepositoryProbeCache.IsAbsent(127, boundary).ShouldBeFalse();
    }

    private static async Task InitAsync(string directory, params string[] args)
    {
        var result = await ScratchGitRepo.GitInAsync(directory, args);
        result.Ok.ShouldBeTrue(result.StdErr);
    }

    private sealed class NegativeGit() : GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance)
    {
        public int Calls { get; private set; }

        protected internal override Task<(int Code, string Stdout, string Stderr)> RunAsync(
            string workingDirectory, CancellationToken ct, params string[] args)
        {
            Calls++;
            return Task.FromResult((128, "", "fatal: not a git repository (or any of the parent directories): .git\n"));
        }
    }
}

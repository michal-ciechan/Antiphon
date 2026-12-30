using System.Collections.Concurrent;
using System.Diagnostics;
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
using TUnit.Core.Exceptions;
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
                (await git.DiscoverGitRepositoryAsync(directory.FullName, CancellationToken.None)).ShouldBeFalse();
                (await git.DiscoverGitRootAsync(directory.FullName, CancellationToken.None)).ShouldBeNull();
                (await git.DiscoverWorkspaceGitInfoAsync(directory.FullName, CancellationToken.None)).IsGitRepository.ShouldBeFalse();
            }

            git.Calls.ShouldBe(1);
        }
        finally { ReadOnlyDirectory.Delete(directory.FullName); }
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
            var throws = new ConcurrentQueue<(Exception Error, StackTrace Stack)>();
            void Count(object? sender, FirstChanceExceptionEventArgs args)
            {
                if (active.Value && args.Exception is LibGit2Sharp.RepositoryNotFoundException
                    or Win32Exception or FileNotFoundException or DirectoryNotFoundException)
                    throws.Enqueue((args.Exception, new StackTrace(skipFrames: 1)));
            }

            AppDomain.CurrentDomain.FirstChanceException += Count;
            active.Value = true;
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    // Git can exit before the worktree scan attaches. Exercise both outcomes
                    // of the procfs lookup regardless of how quickly this host runs Git.
                    LinuxProcOperations.ReadIdentityFile(int.MaxValue).ShouldBeNull();
                    LinuxProcOperations.ReadIdentityFile(Environment.ProcessId).ShouldNotBeNull().Alive.ShouldBeTrue();
                }

                for (var iteration = 0; iteration < 10; iteration++)
                {
                    foreach (var path in new[] { child.FullName, missing })
                    {
                        (await git.DiscoverGitRootAsync(path, CancellationToken.None)).ShouldBeNull();
                        (await git.DiscoverGitRepositoryAsync(path, CancellationToken.None)).ShouldBeFalse();
                        (await worktrees.ScanDelegateWorktreesAsync(path, CancellationToken.None)).ShouldBeEmpty();
                        cardFiles.ValidatePath(directory.FullName, Path.Combine(path, "new.md"));
                    }
                    WorktreeNestedRepositories.Find(directory.FullName).ShouldBeEmpty();
                }
            }
            finally
            {
                active.Value = false;
                AppDomain.CurrentDomain.FirstChanceException -= Count;
            }
            throws.Count.ShouldBe(0, string.Join(Environment.NewLine, throws.Select(item =>
                $"{item.Error.GetType().FullName}: {item.Error.Message}{Environment.NewLine}{item.Stack}")));
        }
        finally { ReadOnlyDirectory.Delete(directory.FullName); }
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
            (await git.DiscoverGitRootAsync(child, CancellationToken.None)).ShouldBeNull();

            await InitAsync(directory.FullName, "init");
            // Init changed the parent directory, leaving the queried directory's mtime intact.
            (await git.DiscoverGitRootAsync(child, CancellationToken.None)).ShouldBeNull();
            clock.Advance(GitRepositoryProbeCache.Lifetime);
            (await git.DiscoverGitRootAsync(child, CancellationToken.None)).ShouldBe(directory.FullName, StringCompareShould.IgnoreCase);
        }
        finally { ReadOnlyDirectory.Delete(directory.FullName); }
    }

    [Test]
    public async Task Explicit_refresh_bypasses_an_unexpired_negative_entry()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-c2137-");
        try
        {
            var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: new FakeTimeProvider());
            var child = directory.CreateSubdirectory("child").FullName;
            (await git.DiscoverGitRootAsync(child, CancellationToken.None)).ShouldBeNull();

            await InitAsync(directory.FullName, "init");
            (await git.DiscoverGitRootAsync(child, refresh: true, CancellationToken.None))
                .ShouldBe(directory.FullName, StringCompareShould.IgnoreCase);
            (await git.DiscoverGitRepositoryAsync(child, CancellationToken.None)).ShouldBeTrue();
        }
        finally { ReadOnlyDirectory.Delete(directory.FullName); }
    }

    [Test]
    public async Task C2137_Refresh_fences_a_probe_that_finishes_late()
    {
        using var fixture = new ProbeDirectory();
        var git = new DelayedNegativeGit(fixture.Directory.FullName);
        var stale = git.DiscoverGitRepositoryAsync(fixture.Directory.FullName, CancellationToken.None);
        try
        {
            await git.StaleStarted.WaitAsync(TimeSpan.FromSeconds(10));
            git.Calls.ShouldBe(1, "the stale probe reached Git before the refresh");
            (await git.DiscoverGitRootAsync(fixture.Directory.FullName, refresh: true, CancellationToken.None))
                .ShouldBe(fixture.Directory.FullName);
        }
        finally { git.CompleteStaleProbe(); }

        (await stale).ShouldBeFalse();
        (await git.DiscoverGitRepositoryAsync(fixture.Directory.FullName, CancellationToken.None)).ShouldBeTrue();
        git.Calls.ShouldBe(3);
    }

    [Test]
    public async Task C2137_Refresh_through_a_Windows_case_alias_clears_the_original_key()
    {
        if (!OperatingSystem.IsWindows())
            Skip.Test("CARD-2137: Windows case-insensitive directory aliases require native Windows.");

        using var fixture = new ProbeDirectory();
        var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: new FakeTimeProvider());
        var child = fixture.Directory.CreateSubdirectory("MixedCase");
        var alias = Path.Combine(fixture.Directory.FullName, "mixedcase");
        Directory.Exists(alias).ShouldBeTrue("this fixture requires a case-insensitive parent");
        (await git.DiscoverGitRepositoryAsync(child.FullName, CancellationToken.None)).ShouldBeFalse();

        await InitAsync(fixture.Directory.FullName, "init");
        (await git.DiscoverGitRootAsync(alias, refresh: true, CancellationToken.None))
            .ShouldBe(fixture.Directory.FullName, StringCompareShould.IgnoreCase);
        (await git.DiscoverGitRepositoryAsync(child.FullName, CancellationToken.None)).ShouldBeTrue();
    }

    [Test]
    public async Task C2137_Case_distinct_directories_do_not_share_misses()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;

        using var fixture = new ProbeDirectory();
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "fsutil.exe"))
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in new[] { "file", "setCaseSensitiveInfo", fixture.Directory.FullName, "enable" })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start).ShouldNotBeNull();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw;
            }
            process.ExitCode.ShouldBe(0, (await stdout) + (await stderr));
        }

        var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: new FakeTimeProvider());
        var miss = fixture.Directory.CreateSubdirectory("MixedCase");
        var root = fixture.Directory.CreateSubdirectory("mixedcase");
        var nested = root.CreateSubdirectory("child");
        var otherNested = miss.CreateSubdirectory("child");
        await InitAsync(root.FullName, "init");
        // Equal mtimes ensure a comparer that folds case would let a negative mask the real repo.
        var writeTime = DateTime.UtcNow.AddDays(-1);
        nested.LastWriteTimeUtc = otherNested.LastWriteTimeUtc = writeTime;
        (await git.DiscoverGitRootAsync(otherNested.FullName, CancellationToken.None)).ShouldBeNull();
        (await git.DiscoverGitRootAsync(nested.FullName, CancellationToken.None)).ShouldBe(root.FullName);
    }

    [Test]
    public async Task C2137_Windows_discovery_bypasses_a_stalled_cache_key()
    {
        using var fixture = new ProbeDirectory();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var git = new NegativeGit
        {
            WindowsProbeIdentityResolver = path =>
            {
                entered.TrySetResult();
                try { release.Task.GetAwaiter().GetResult(); }
                finally { exited.TrySetResult(); }
                return path;
            },
        };

        var probe = Task.Run(() => git.DiscoverGitRepositoryAsync(fixture.Directory.FullName, CancellationToken.None));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var first = await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(5)));
            first.ShouldBeSameAs(probe, "Git must finish while the Windows cache identity resolver is still blocked");
            (await probe).ShouldBeFalse();
            git.Calls.ShouldBe(1);
            exited.Task.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult();
            await probe.WaitAsync(TimeSpan.FromSeconds(10));
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task Direct_git_read_bypasses_an_unexpired_discovery_miss()
    {
        using var fixture = new ProbeDirectory();
        var clock = new FakeTimeProvider();
        var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: clock);
        var child = fixture.Directory.CreateSubdirectory("child").FullName;

        (await git.DiscoverGitRootAsync(child, CancellationToken.None)).ShouldBeNull();
        await InitAsync(fixture.Directory.FullName, "init");
        (await git.GetRepoToplevelAsync(child, CancellationToken.None))
            .ShouldBe(fixture.Directory.FullName, StringCompareShould.IgnoreCase);
        (await git.DiscoverGitRootAsync(child, CancellationToken.None)).ShouldBeNull();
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
            (await git.DiscoverGitRepositoryAsync(checkout, CancellationToken.None)).ShouldBeFalse();

            await InitAsync(checkout, "init", "--separate-git-dir", admin);
            (await git.DiscoverGitRepositoryAsync(checkout, CancellationToken.None)).ShouldBeTrue();
            (await git.DiscoverGitRootAsync(checkout, CancellationToken.None)).ShouldBe(checkout, StringCompareShould.IgnoreCase);
        }
        finally { ReadOnlyDirectory.Delete(directory.FullName); }
    }

    [Test]
    public async Task Negative_cache_evicts_at_capacity()
    {
        using var fixture = new ProbeDirectory();
        // This tests the entry bound independently of Windows worker admission and deadlines.
        var cache = new GitRepositoryProbeCache(new FakeTimeProvider()) { WindowsIdentityResolver = null };
        var stamps = new List<GitRepositoryProbeCache.Stamp?>();
        for (var i = 0; i <= GitRepositoryProbeCache.MaxEntries; i++)
        {
            var directory = fixture.Directory.CreateSubdirectory($"repo-{i}");
            var stamp = await cache.ObserveAsync(directory.FullName, CancellationToken.None);
            stamps.Add(stamp);
            cache.Record(stamp);
        }

        stamps.Count(cache.IsKnownAbsent).ShouldBe(GitRepositoryProbeCache.MaxEntries);
        cache.Record(stamps[0]);
        cache.IsKnownAbsent(stamps[0]).ShouldBeFalse("an evicted generation cannot revive its miss");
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
        finally { ReadOnlyDirectory.Delete(directory.FullName); }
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

    private sealed class ProbeDirectory : IDisposable
    {
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("antiphon-c2137-");
        public void Dispose() => Directory.Delete(recursive: true);
    }

    private sealed class DelayedNegativeGit(string repository)
        : GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: new FakeTimeProvider())
    {
        private readonly TaskCompletionSource<(int, string, string)> _stale =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public Task StaleStarted => _started.Task;

        public void CompleteStaleProbe() => _stale.SetResult((128, "", GitRepositoryProbeCache.AbsentMessage));

        internal override Task<(int Code, string Stdout, string Stderr)> RunDiscoveryGitAsync(
            string workingDirectory, CancellationToken ct, params string[] args)
        {
            if (++Calls == 1)
            {
                _started.TrySetResult();
                return _stale.Task;
            }
            return Task.FromResult((0, args[1] == "--show-toplevel" ? repository : "true", ""));
        }
    }

    private sealed class NegativeGit() : GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance)
    {
        public int Calls { get; private set; }

        internal override Task<(int Code, string Stdout, string Stderr)> RunDiscoveryGitAsync(
            string workingDirectory, CancellationToken ct, params string[] args)
        {
            Calls++;
            return Task.FromResult((128, "", "fatal: not a git repository (or any of the parent directories): .git\n"));
        }
    }
}

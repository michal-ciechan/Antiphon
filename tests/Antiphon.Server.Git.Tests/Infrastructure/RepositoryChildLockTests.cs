using System.Diagnostics;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RepositoryChildLockTests
{
    [Test]
    [Timeout(11_000)]
    public async Task C2784_Closing_the_server_copy_does_not_unlock_a_running_child(CancellationToken ct)
    {
        NativeLinuxGate.Require("CARD-2784: Linux flock survives exec and a close in the parent.");
        using var repo = new ScratchGitRepo("c2784-inherit");
        var entry = Path.Combine(repo.Path, "children", "one.json");
        var other = Path.Combine(repo.Path, "children", "two.json");
        using var owner = RepositoryChildLock.Create(entry);
        using var second = RepositoryChildLock.Create(other);
        RepositoryChildLock.Read(entry).ShouldBe(ChildLockState.Held);
        await using var neighbour = new Neighbour();
        using var child = owner.Start(Cat());
        try
        {
            owner.Dispose();
            second.Dispose();
            child.StandardInput.WriteLine("inherited");
            (await child.StandardOutput.ReadLineAsync(ct)).ShouldBe("inherited");
            RepositoryChildLock.Read(entry).ShouldBe(ChildLockState.Held);
            RepositoryChildLock.Read(other).ShouldBe(ChildLockState.Free);
        }
        finally
        {
            child.StandardInput.Close();
            if (ct.IsCancellationRequested && !child.HasExited) child.Kill();
            await child.WaitForExitAsync();
        }
        RepositoryChildLock.Read(entry).ShouldBe(ChildLockState.Free);
        neighbour.AssertRunning();
        RepositoryChildLock.Delete(entry);
        RepositoryChildLock.Read(entry).ShouldBe(ChildLockState.Missing);

        // A delayed gate cannot start a writer if recovery could already have
        // observed a free lock, even when the lock file is still present.
        var delayed = new ProcessStartInfo("/usr/bin/touch") { ArgumentList = { Path.Combine(repo.Path, "ran") } };
        using (var lost = RepositoryChildLock.Create(entry)) lost.PrepareLinuxStart(delayed);
        using var refused = Process.Start(delayed)!;
        await refused.WaitForExitAsync(ct);
        refused.ExitCode.ShouldBe(125);
        File.Exists(Path.Combine(repo.Path, "ran")).ShouldBeFalse();
        RepositoryChildLock.Delete(entry);

        var legacy = Path.Combine(repo.Path, "child-locks", "one.lock");
        using (File.Open(legacy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            RepositoryChildLock.Read(entry).ShouldBe(ChildLockState.Held);
        RepositoryChildLock.Read(entry).ShouldBe(ChildLockState.Free);
        RepositoryChildLock.Delete(entry);
        File.Exists(legacy).ShouldBeFalse();
    }

    [Test]
    [Timeout(11_000)]
    public async Task C2784_The_lock_is_held_before_the_entry_is_visible_and_closed_after_a_failed_delete(CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("c2784-order");
        string? entry = null;
        using var journal = await RepositoryChildJournal.BeginAsync(repo.Path, null,
            path =>
            {
                RepositoryChildLock.Read(path).ShouldBe(ChildLockState.Held);
                throw new InvalidOperationException("delete denied");
            },
            (temp, path) =>
            {
                entry = path;
                File.Exists(path).ShouldBeFalse();
                RepositoryChildLock.Read(path).ShouldBe(ChildLockState.Held);
                File.Move(temp, path);
            }, ct);
        entry.ShouldNotBeNull();
        File.Exists(entry).ShouldBeTrue();
        await using var neighbour = OperatingSystem.IsLinux() ? new Neighbour() : null;
        Should.Throw<InvalidOperationException>(journal.NotStarted).Message.ShouldBe("delete denied");
        File.Exists(entry).ShouldBeTrue();
        RepositoryChildLock.Read(entry).ShouldBe(ChildLockState.Free);
        await using var lease = await new RepositoryMutationLease(new LandingGit()).TryAcquireAsync(repo.Path, ct);
        File.Exists(entry).ShouldBe(!OperatingSystem.IsLinux());
        (lease is not null).ShouldBe(OperatingSystem.IsLinux());
        neighbour?.AssertRunning();
    }

    private static ProcessStartInfo Cat() => new("cat")
    {
        RedirectStandardInput = true, RedirectStandardOutput = true
    };

    // A second, unrelated launch while the journal is open. Keep it blocked on stdin
    // until after recovery, so the failure does not depend on test scheduling.
    private sealed class Neighbour : IAsyncDisposable
    {
        private readonly Process _child = Process.Start(Cat())!;

        public void AssertRunning() => _child.HasExited.ShouldBeFalse();

        public async ValueTask DisposeAsync()
        {
            using (_child)
            {
                _child.StandardInput.Close();
                await _child.WaitForExitAsync();
            }
        }
    }
}

using System.Diagnostics;
using System.Globalization;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

public sealed partial class LinuxOwnedGitProcessTests
{
    [Test]
    [Arguments("landing", "closed")]
    [Arguments("landing", "pipe")]
    [Arguments("landing", "after-exit")]
    [Arguments("landing", "ignore-term")]
    [Arguments("landing", "unconfirmed")]
    [Arguments("card", "closed")]
    [Arguments("worktree", "closed")]
    [NotInParallel] // Other concurrent spawns inherit the lock whose last close we assert.
    [Timeout(30_000)]
    [NativeLinuxOnly("Linux Git hooks can leave a reparented process with or without redirected output.")]
    public async Task Cancelled_git_joins_the_double_forked_hook(string caller, string mode, CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("c1852");
        using var safety = DescendantLeakScope.Create();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hook = caller == "worktree" ? "post-checkout" : "pre-commit";
        var ready = Path.Combine(repo.Path, "orphan.pid");
        if (caller != "landing") await repo.CommitFileAsync("seed", "seed");
        // The intermediate exits before the outer hook reports the orphan's PID.
        // Keep the hook and the orphan independently bounded even on a failed assertion.
        var redirect = mode is "pipe" or "after-exit" ? "" : " >/dev/null 2>&1";
        var trap = mode == "ignore-term" ? "trap \"\" TERM; " : "";
        await ScratchGitRepo.WriteExecutableHookAsync(Path.Combine(repo.Path, ".git/hooks", hook),
            "#!/bin/sh\nexport " + DescendantLeakScope.Variable + "=" + safety.Token + "\n" +
            "sh -c '" + trap + "sleep 45 </dev/null" + redirect + " & echo $! > \"$1.tmp\"' hook '" + ready + "'\n" +
            "mv '" + ready + ".tmp' '" + ready + "'\n" + (mode == "after-exit" ? "exit 0\n" : "exec sleep 45\n"));

        var settings = Options.Create(new GitSettings { WorktreeBasePath = repo.WorktreeRoot });
        Task call;
        if (caller == "card")
        {
            var cards = new CardFileRepository(new GitProcessGate(), settings, NullLogger<CardFileRepository>.Instance);
            const string relative = "cards/card.md";
            var directory = Directory.CreateDirectory(Path.Combine(repo.Path, "cards")).FullName;
            await File.WriteAllTextAsync(Path.Combine(repo.Path, relative), "one", ct);
            call = cards.CommitAsync(repo.Path, directory, new Dictionary<string, string?> { [relative] = "one" },
                "sync", cancel.Token);
        }
        else if (caller == "worktree")
        {
            var manager = new WorktreeManager(settings, TimeProvider.System, NullLogger<WorktreeManager>.Instance);
            call = manager.CreateAsync(repo.Path, "task-deadbeef", "HEAD", cancel.Token);
        }
        else if (mode == "unconfirmed")
            call = new UnconfirmedGit(ready).RunAsync(repo.Path, ["commit", "--allow-empty", "-m", "hook"], cancel.Token);
        else
            call = new LandingGit().RunAsync(repo.Path, ["commit", "--allow-empty", "-m", "hook"], cancel.Token);

        try
        {
            var text = await LiveFixtureText.WaitForTextAsync(ready, value =>
                int.TryParse(value, out var pid) && File.Exists("/proc/" + pid + "/comm")
                && File.ReadAllText("/proc/" + pid + "/comm").Trim() == "sleep",
                TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(10), cancellationToken: ct);
            var orphan = int.Parse(text, CultureInfo.InvariantCulture);
            OwnedProcessContainmentFixture.IsAlive(orphan).ShouldBeTrue();
            if (mode == "ignore-term")
            {
                var ignored = File.ReadLines("/proc/" + orphan + "/status").Single(line => line.StartsWith("SigIgn:"));
                (Convert.ToUInt64(ignored.Split(':')[1].Trim(), 16) & (1UL << 14)).ShouldNotBe(0UL);
            }
            var children = Path.Combine(repo.Path, ".git/antiphon/children");
            if (caller != "card") Directory.GetFiles(children).Length.ShouldBe(1);
            if (mode == "after-exit")
            {
                var entry = Directory.GetFiles(children).Single();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                while ((await RepositoryChildJournalReader.ReadAsync(entry, limit.Token))?.ProcessId is not int root
                    || OwnedProcessContainmentFixture.IsAlive(root))
                    await Task.Delay(10, limit.Token);
                call.IsCompleted.ShouldBeFalse("only the orphan still holds the redirected pipe");
            }
            cancel.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => call);
            if (mode == "unconfirmed")
            {
                OwnedProcessContainmentFixture.IsAlive(orphan).ShouldBeTrue();
                var records = Directory.GetFiles(children);
                records.Length.ShouldBe(1, "an unconfirmed join retains the record after EOF");
                var record = records.Single();
                RepositoryChildLock.Read(record).ShouldBe(ChildLockState.Held);
                foreach (var options in new[] { Array.Empty<string>(), new[] { "--execute" } })
                {
                    var result = RepositoryRecoveryCommand.Run(repo.Path, options);
                    result.Exit.ShouldBe(3, result.Output);
                    result.Output.ShouldContain("retained (");
                    result.Output.ShouldNotContain("recovered (");
                    File.Exists(record).ShouldBeTrue();
                }
                using var child = Process.GetProcessById(orphan);
                safety.KillAll();
                await child.WaitForExitAsync(ct);
                await safety.AssertNoneAliveAsync(TimeSpan.FromSeconds(2), "fixture rescue");
                RepositoryChildLock.Read(record).ShouldBe(ChildLockState.Free, "the parent closed its copy");
                return;
            }
            OwnedProcessContainmentFixture.IsAlive(orphan).ShouldBeFalse("before fixture rescue");
            if (caller != "card") Directory.GetFiles(children).ShouldBeEmpty();
        }
        finally
        {
            cancel.Cancel();
            try { await call; } catch (OperationCanceledException) { }
        }
    }

    // A member was seen and then became unreadable before it could be signalled.
    private sealed class UnconfirmedGit(string ready) : LandingGit
    {
        internal override OwnedChildMarker CreateOwnedMarker(Action<string> log)
        {
            var marker = base.CreateOwnedMarker(log);
            var read = marker.ReadEnviron;
            var seen = false;
            string? target = null;
            marker.ReadEnviron = path =>
            {
                target ??= "/proc/" + File.ReadAllText(ready).Trim() + "/environ";
                if (path == target)
                {
                    if (seen) throw new UnauthorizedAccessException();
                    seen = true;
                }
                return read(path);
            };
            return marker;
        }
    }

    [Test]
    [Arguments("git-credential-cache--daemon")]
    [Arguments("git-fsmonitor--daemon")]
    [Arguments("git credential-cache--daemon")]
    [Arguments("git fsmonitor--daemon")]
    [Arguments("ssh")]
    [Timeout(10_000)]
    [NativeLinuxOnly("Marked processes with shared Git and SSH helper names outlive the Git command.")]
    public async Task Shared_helpers_survive_cancellation(string helper, CancellationToken ct)
    {
        using var safety = DescendantLeakScope.Create();
        using var marker = OwnedChildMarker.Create(_ => { });
        var start = new ProcessStartInfo("/bin/bash") { UseShellExecute = false, RedirectStandardInput = true };
        start.ArgumentList.Add("-c");
        var parts = helper.Split(' ');
        start.ArgumentList.Add(parts.Length == 1 ? "exec -a " + helper + " /bin/sleep 30"
            : "exec -a git /bin/bash -c 'read -t 30 line' " + parts[1]);
        safety.Apply(start);
        marker.Apply(start);
        using var child = Process.Start(start).ShouldNotBeNull();
        try
        {
            marker.Attach(child, _ => { });
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(5));
            while (!File.ReadAllText("/proc/" + child.Id + "/cmdline").StartsWith(parts[0] + "\0", StringComparison.Ordinal))
                await Task.Delay(10, ready.Token);
            var privateStart = new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false };
            safety.Apply(privateStart);
            marker.Apply(privateStart);
            using var owned = Process.Start(privateStart).ShouldNotBeNull();
            await marker.TerminateLinuxMembersAsync(child.Id, _ => { });
            owned.HasExited.ShouldBeTrue("the same sweep must end a private child");
            child.HasExited.ShouldBeFalse("a shared helper may inherit the invocation marker");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync(ct);
        }
    }

    [Test]
    public async Task A_readable_exact_marker_cannot_authorize_a_foreign_user()
    {
        var io = new FakeProc { DisjointUserIds = _ => true };
        using var members = new LinuxOwnedGitMembers(io, markerOnly: true);
        members.SetMarker("mine");
        await members.SignalAsync(new(0, null, 50), Deadline(), default);
        io.Signals.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Marker_sweep_spares_a_reused_pid_and_an_unmarked_direct_child(bool reused)
    {
        var io = new FakeProc { Entries = ["100", "101"] };
        var ticks = 100L;
        io.Stat = pid => pid == 100 ? new(pid, 1, ticks, 'S') : new(pid, 100, 110, 'S');
        io.EnvironmentRead = read =>
        {
            if (read == 2) return []; // still a child, but without the marker
            if (read == 3 && reused) ticks = 200; // PID recycled during the final marker read
            return io.EnvironmentBytes;
        };
        using var members = new LinuxOwnedGitMembers(io, markerOnly: true);
        members.SetMarker("mine");
        await members.SignalAsync(new(100, null, 100), Deadline(), default);
        io.EnvironmentReads.ShouldBe(3);
        if (reused) io.Signals.ShouldBeEmpty();
        else io.Signals.ShouldBe([100]);
    }
}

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
    [Arguments("landing", "unseen")]
    [Arguments("card", "closed")]
    [Arguments("worktree", "closed")]
    [Arguments("worktree", "stranger")]
    [Arguments("worktree", "hidden")]
    [Timeout(30_000)]
    [NativeLinuxOnly("Linux Git hooks can leave a reparented process with or without redirected output.")]
    public async Task Cancelled_git_joins_the_double_forked_hook(string caller, string mode, CancellationToken ct)
    {
        if (mode is "stranger" or "hidden")
        {
            await CancelledWorktreeIsRolledBackOnlyWithoutAFenceAsync(mode == "stranger", ct);
            return;
        }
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
        else if (mode is "unconfirmed" or "unseen")
            call = new UnconfirmedGit(ready, mode == "unseen").RunAsync(repo.Path, ["commit", "--allow-empty", "-m", "hook"], cancel.Token);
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
            if (mode is "unconfirmed" or "unseen")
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

    private static async Task CancelledWorktreeIsRolledBackOnlyWithoutAFenceAsync(bool stranger, CancellationToken ct)
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2858-rollback", "README.md", "seed");
        using var safety = DescendantLeakScope.Create();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ready = Path.Combine(repo.Path, ".git", "holder.pid");
        var token = DescendantLeakScope.Variable + "=" + safety.Token;
        // The stranger has lost Git's marker. The other holder keeps it but hides its environment,
        // so nobody can say whose it is. Both keep the redirected output open after Git exits.
        var holder = stranger
            ? "env -i " + token + " sleep 45"
            : token + " perl -e 'syscall(157, 4, 0, 0, 0, 0); sleep 45'";
        await ScratchGitRepo.WriteExecutableHookAsync(Path.Combine(repo.Path, ".git", "hooks", "post-checkout"),
            "#!/bin/sh\n" + holder + " &\necho $! > '" + ready + ".tmp'\nsleep 0.3\nmv '" + ready + ".tmp' '" + ready + "'\nexit 0\n");

        var settings = Options.Create(new GitSettings { WorktreeBasePath = repo.WorktreeRoot });
        var root = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new WorktreeManager(settings, TimeProvider.System, NullLogger<WorktreeManager>.Instance)
        {
            StartProcess = (start, launch) =>
            {
                var adding = start.ArgumentList.Take(2).SequenceEqual(["worktree", "add"]);
                var process = launch(start);
                if (process is not null && adding) root.TrySetResult(process);
                return process;
            },
        };
        const string branch = "feat/card-task-deadbeef";
        var path = Path.Combine(repo.WorktreeRoot, "card-task-deadbeef");
        var children = Path.Combine(repo.Path, ".git", "antiphon", "children");
        var creation = manager.CreateAsync(repo.Path, "task-deadbeef", "HEAD", cancel.Token);
        try
        {
            await (await root.Task.WaitAsync(ct)).WaitForExitAsync(ct);
            var pid = int.Parse(await File.ReadAllTextAsync(ready, ct), CultureInfo.InvariantCulture);
            creation.IsCompleted.ShouldBeFalse("only the holder still has the redirected pipe");
            cancel.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => creation);
            OwnedProcessContainmentFixture.IsAlive(pid).ShouldBeTrue("neither holder is proven to be Git's own");

            var branches = await new LandingGit().RunAsync(repo.Path, ["branch", "--list", branch], ct);
            if (stranger)
            {
                Directory.GetFiles(children).ShouldBeEmpty("a stranger's pipe does not fence the repository");
                Directory.Exists(path).ShouldBeFalse("without a fence nobody else would undo this creation");
                branches.Output.ShouldBeEmpty();
                return;
            }
            Directory.GetFiles(children).Length.ShouldBe(1);
            Directory.Exists(path).ShouldBeTrue("a possible writer is still alive");
            branches.Output.ShouldContain(branch);
            await using (var fenced = await new RepositoryMutationLease(new LandingGit()).TryAcquireAsync(repo.Path, ct))
                fenced.ShouldBeNull();

            // Its hidden environment also hides it from the leak scope.
            using var child = Process.GetProcessById(pid);
            child.Kill();
            await child.WaitForExitAsync(ct);
            var again = await new WorktreeManager(settings, TimeProvider.System, NullLogger<WorktreeManager>.Instance)
                .CreateAsync(repo.Path, "task-deadbeef", "HEAD", branch, ct);
            again.Reattached.ShouldBeTrue("the next creation of the same task finishes the one that was left");
            Directory.GetFiles(children).ShouldBeEmpty();
        }
        finally
        {
            cancel.Cancel();
            safety.KillAll();
            try { await creation; } catch (OperationCanceledException) { }
        }
    }

    // The orphan is unreadable either from the first scan or after being seen once.
    private sealed class UnconfirmedGit(string ready, bool unseen) : LandingGit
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
                    if (unseen || seen) throw new UnauthorizedAccessException();
                    seen = true;
                }
                return read(path);
            };
            return marker;
        }
    }

    [Test]
    [NotInParallel]
    [Timeout(30_000)]
    [NativeLinuxOnly("A Linux SSH transport can retain a complete push until after cancellation.")]
    public async Task Cancelled_push_cannot_send_its_buffered_pack(CancellationToken ct)
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c1852", "seed", "one");
        using var safety = DescendantLeakScope.Create();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ssh = Path.Combine(repo.Path, "ssh");
        var remote = repo.BareOrigin!;
        await repo.CommitFileAsync("seed", "two");
        var target = Path.Combine(remote, "refs/heads/delayed");
        var wire = Path.Combine(repo.Path, "wire");
        var release = Path.Combine(repo.Path, "release");
        // Advertise the local receiver, then buffer a real send-pack request in the
        // foreground ssh process. The parent closing stdin must not release the data.
        await ScratchGitRepo.WriteExecutableHookAsync(ssh, "#!/bin/bash\nexec -a ssh /usr/bin/perl transport\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "transport"),
            "alarm 25;\n" +
            "system('git', 'receive-pack', '--advertise-refs', $ENV{TEST_REMOTE}) == 0 or die;\n" +
            "open my $pid, '>', 'transport.pid' or die; print $pid \"$$\\n\"; close $pid;\n" +
            "open my $out, '>', 'wire' or die;\n" +
            "while (sysread(STDIN, my $part, 8192)) { syswrite($out, $part); } close $out;\n" +
            "until (-e 'release') { select undef, undef, undef, 0.01; }\n" +
            "open STDIN, '<', 'wire' or die; open STDOUT, '>', '/dev/null' or die;\n" +
            "exec 'git', 'receive-pack', '--stateless-rpc', $ENV{TEST_REMOTE};\n", ct);
        var git = new BufferedTransport(ssh, remote, safety);
        var push = git.RunAsync(repo.Path, ["push", "ssh://fixture.invalid/test", "HEAD:refs/heads/delayed"], cancel.Token);
        try
        {
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(10));
            while (!File.Exists(wire) || File.ReadAllBytes(wire).AsSpan().IndexOf("PACK"u8) < 0)
                await Task.Delay(10, ready.Token);
            var pid = int.Parse(File.ReadAllText(Path.Combine(repo.Path, "transport.pid")), CultureInfo.InvariantCulture);
            OwnedProcessContainmentFixture.IsAlive(pid).ShouldBeTrue();
            File.Exists(target).ShouldBeFalse();
            var elapsed = Stopwatch.StartNew();
            cancel.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => push);
            var alive = OwnedProcessContainmentFixture.IsAlive(pid);
            var records = Directory.GetFiles(Path.Combine(repo.Path, ".git/antiphon/children"));
            Console.WriteLine("buffered push cancel={0} sshAlive={1} records={2}", elapsed.Elapsed, alive, records.Length);
            File.WriteAllText(release, "");
            while (OwnedProcessContainmentFixture.IsAlive(pid)) await Task.Delay(10, ct);
            File.Exists(target).ShouldBeFalse("the buffered request must not move the ref after cancellation");
            alive.ShouldBeFalse();
            records.ShouldBeEmpty();

            // Prove the withheld bytes alone are sufficient to create the ref.
            var replay = new ProcessStartInfo("git") { RedirectStandardInput = true, RedirectStandardOutput = true };
            replay.ArgumentList.Add("receive-pack");
            replay.ArgumentList.Add("--stateless-rpc");
            replay.ArgumentList.Add(remote);
            using var receiver = Process.Start(replay).ShouldNotBeNull();
            await receiver.StandardInput.BaseStream.WriteAsync(File.ReadAllBytes(wire), ct);
            receiver.StandardInput.Close();
            await receiver.WaitForExitAsync(ct);
            receiver.ExitCode.ShouldBe(0);
            File.ReadAllText(target).Trim().ShouldBe(File.ReadAllText(Path.Combine(repo.Path, ".git/refs/heads/master")).Trim());
        }
        finally
        {
            cancel.Cancel();
            try { await push; } catch (OperationCanceledException) { }
        }
    }

    private sealed class BufferedTransport(string ssh, string remote, DescendantLeakScope safety) : LandingGit
    {
        protected override void ConfigureProcess(ProcessStartInfo start)
        {
            safety.Apply(start);
            start.Environment["GIT_SSH_COMMAND"] = ssh;
            start.Environment["GIT_SSH_VARIANT"] = "ssh";
            start.Environment["TEST_REMOTE"] = remote;
        }
    }

    [Test]
    [Arguments("env-i")]
    [Arguments("agent-hook")]
    [Arguments("agent-unrelated")]
    [NotInParallel]
    [Timeout(30_000)]
    [NativeLinuxOnly("Linux ownership distinguishes a cleared environment from a detached ssh-agent.")]
    public async Task Cancellation_distinguishes_foreground_children_from_agents(string mode, CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("c1852");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pidFile = Path.Combine(repo.Path, "child.pid");
        var socket = Path.Combine(repo.Path, "agent.sock");
        var agent = "eval \"$(ssh-agent -a '" + socket + "' -s)\" >/dev/null\necho $SSH_AGENT_PID > child.pid\n";
        var script = mode switch
        {
            "env-i" => "env -i /bin/sleep 35 & echo $! > child.pid\nwait\n",
            "agent-hook" => agent + "exec sleep 35\n",
            _ => "echo $$ > hook.pid\nexec sleep 35\n"
        };
        await ScratchGitRepo.WriteExecutableHookAsync(Path.Combine(repo.Path, ".git/hooks/pre-commit"), "#!/bin/sh\n" + script);
        var call = new LandingGit().RunAsync(repo.Path, ["commit", "--allow-empty", "-m", "hook"], cancel.Token);
        LinuxProcIdentity? child = null;
        try
        {
            if (mode == "agent-unrelated")
            {
                await ReadyPidAsync(Path.Combine(repo.Path, "hook.pid"), "sleep", ct);
                var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = repo.Path };
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(agent);
                using var launcher = Process.Start(start).ShouldNotBeNull();
                await launcher.WaitForExitAsync(ct);
                launcher.ExitCode.ShouldBe(0);
            }
            var pid = await ReadyPidAsync(pidFile, mode == "env-i" ? "sleep" : "ssh-agent", ct);
            child = LinuxProcOperations.ReadIdentityFile(pid).ShouldNotBeNull();
            child.Alive.ShouldBeTrue();
            if (mode == "env-i") File.ReadAllBytes("/proc/" + pid + "/environ").ShouldBeEmpty();
            else
            {
                while (!File.Exists(socket)) await Task.Delay(10, ct);
                new LinuxProcOperations().IsSameUser(pid).ShouldBeTrue();
            }
            var elapsed = Stopwatch.StartNew();
            cancel.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => call);
            var alive = OwnedProcessContainmentFixture.IsAlive(pid);
            var records = Directory.GetFiles(Path.Combine(repo.Path, ".git/antiphon/children"));
            Console.WriteLine("{0} cancel={1} alive={2} records={3}", mode, elapsed.Elapsed, alive, records.Length);
            alive.ShouldBe(mode != "env-i");
            records.ShouldBeEmpty();
        }
        finally
        {
            cancel.Cancel();
            if (child is not null && LinuxProcOperations.ReadIdentityFile(child.Pid) is { Alive: true } current
                && current.StartTicks == child.StartTicks)
            {
                using var process = Process.GetProcessById(child.Pid);
                process.Kill();
                await process.WaitForExitAsync(ct);
            }
            try { await call; } catch (OperationCanceledException) { }
        }
    }

    private static async Task<int> ReadyPidAsync(string file, string image, CancellationToken ct)
    {
        var text = await LiveFixtureText.WaitForTextAsync(file, value => int.TryParse(value, out var pid)
            && File.Exists("/proc/" + pid + "/comm") && File.ReadAllText("/proc/" + pid + "/comm").Trim() == image,
            TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(10), cancellationToken: ct);
        return int.Parse(text, CultureInfo.InvariantCulture);
    }

    [Test]
    [Timeout(30_000)]
    [NotInParallel]
    [NativeLinuxOnly("Linux cancellation must reap git before admitting a queued card-file command.")]
    public async Task Card_gate_waits_for_the_cancelled_root(CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("c1852");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var executable = Path.Combine(repo.Path, "hold");
        await ScratchGitRepo.WriteExecutableHookAsync(executable, "#!/bin/sh\necho $$ > root.pid\nexec sleep 35\n");
        var gate = new GitProcessGate(1);
        var cards = new CardFileRepository(gate, Options.Create(new GitSettings { ExecutableName = executable }),
            NullLogger<CardFileRepository>.Instance);
        var call = cards.HashAsync(repo.Path, "card.md", "one", cancel.Token);
        try
        {
            var root = await ReadyPidAsync(Path.Combine(repo.Path, "root.pid"), "sleep", ct);
            var next = gate.EnterAsync(ct);
            gate.Waiting.ShouldBe(1);
            cancel.Cancel();
            using var admitted = await next;
            OwnedProcessContainmentFixture.IsAlive(root).ShouldBeFalse("the previous command still owns the gate until exit");
            await Should.ThrowAsync<OperationCanceledException>(() => call);
        }
        finally
        {
            cancel.Cancel();
            try { await call; } catch (OperationCanceledException) { }
        }
    }

    [Test]
    public async Task Interrupted_census_signals_members_already_found()
    {
        var clock = new TestClock();
        var io = new FakeProc();
        io.Entries = Entries();
        IEnumerable<string> Entries()
        {
            yield return "100";
            clock.Advance();
            yield return "101";
        }
        using var members = new LinuxOwnedGitMembers(io, markerOnly: true);
        members.SetMarker("mine");
        await members.SignalAsync(null, new(clock, TimeSpan.FromSeconds(1)), default);
        io.Signals.ShouldContain(100);
    }

    [Test]
    [Timeout(30_000)]
    [NotInParallel]
    [NativeLinuxOnly("Simultaneous Linux Git cancellations share a busy procfs.")]
    public async Task Concurrent_cancellation_stops_all_git_roots(CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("c1852");
        using var safety = DescendantLeakScope.Create();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var git = new WaitingGit(safety);
        var roots = new List<int>();
        var calls = new List<Task>();
        try
        {
            for (var i = 0; i < 150; i++)
                calls.Add(git.RunOwnedAsync(repo.Path, ["hash-object", "--stdin"], (pid, _, _) =>
                {
                    roots.Add(pid);
                    return Task.CompletedTask;
                }, cancel.Token));
            roots.Count.ShouldBe(150);
            roots.Count(OwnedProcessContainmentFixture.IsAlive).ShouldBe(150);
            var elapsed = Stopwatch.StartNew();
            cancel.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => Task.WhenAll(calls));
            calls.Count(c => c.IsCanceled).ShouldBe(150);
            var live = roots.Count(OwnedProcessContainmentFixture.IsAlive);
            Console.WriteLine("150 cancels cpus={0} elapsed={1} live={2}", Environment.ProcessorCount, elapsed.Elapsed, live);
            live.ShouldBe(0, "all Git roots must have ended before cancellation returns");
        }
        finally
        {
            cancel.Cancel();
            safety.KillAll();
            foreach (var stream in git.Inputs) stream.Dispose();
            try { await Task.WhenAll(calls); } catch (OperationCanceledException) { }
        }
    }

    private sealed class WaitingGit(DescendantLeakScope safety) : LandingGit
    {
        public List<StreamWriter> Inputs { get; } = [];

        protected override Process? StartProcess(ProcessStartInfo start)
        {
            start.RedirectStandardInput = true;
            safety.Apply(start);
            var child = base.StartProcess(start).ShouldNotBeNull();
            Inputs.Add(child.StandardInput);
            return child;
        }
    }

    [Test]
    [Arguments("git-credential-cache--daemon")]
    [Arguments("git-fsmonitor--daemon")]
    [Arguments("git credential-cache--daemon")]
    [Arguments("git fsmonitor--daemon")]
    [Arguments("ssh")]
    [Timeout(10_000)]
    [NativeLinuxOnly("Shared Git daemons outside the Git tree may outlive the command.")]
    public async Task Shared_helpers_survive_cancellation(string helper, CancellationToken ct)
    {
        using var safety = DescendantLeakScope.Create();
        using var marker = OwnedChildMarker.Create(_ => { });
        var start = new ProcessStartInfo("/bin/bash") { UseShellExecute = false, RedirectStandardInput = true };
        start.ArgumentList.Add("-c");
        var parts = helper.Split(' ');
        // Hold a real session leader at the SSH banner exchange on private loopback.
        using var listener = helper == "ssh"
            ? new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0) : null;
        listener?.Start();
        start.ArgumentList.Add(helper == "ssh"
            ? "exec setsid ssh -F /dev/null -p " + ((System.Net.IPEndPoint)listener!.LocalEndpoint).Port + " 127.0.0.1"
            : parts.Length == 1 ? "exec -a " + helper + " /bin/sleep 30"
            : "exec -a git /bin/bash -c 'read -t 30 line' " + parts[1]);
        safety.Apply(start);
        marker.Apply(start);
        using var child = Process.Start(start).ShouldNotBeNull();
        try
        {
            marker.Attach(child, _ => { });
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(5));
            using var connection = listener is null ? null : await listener.AcceptTcpClientAsync(ready.Token);
            while (!File.ReadAllText("/proc/" + child.Id + "/cmdline").StartsWith(parts[0] + "\0", StringComparison.Ordinal))
                await Task.Delay(10, ready.Token);
            var privateStart = new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false };
            safety.Apply(privateStart);
            marker.Apply(privateStart);
            using var owned = Process.Start(privateStart).ShouldNotBeNull();
            await marker.SweepLinuxOrphansAsync(child.Id, _ => { });
            owned.HasExited.ShouldBeTrue("the same sweep must end a private child");
            child.HasExited.ShouldBeFalse("a shared helper may inherit the invocation marker");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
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
        var currentPid = 0;
        io.Stat = pid =>
        {
            currentPid = pid;
            return pid == 100 ? new(pid, 1, ticks, 'S') : new(pid, 100, 110, 'S');
        };
        var markedReads = 0;
        io.EnvironmentRead = _ =>
        {
            if (currentPid == 101) return []; // outside the handle kill, marker authority only
            if (++markedReads == 2 && reused) ticks = 200; // recycled during the last marker read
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

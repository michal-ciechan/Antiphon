using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RepositoryChildAdmissionTests
{
    private readonly LandingGit _git = new();

    [Test]
    public async Task C648_Admission_requires_exclusion_and_proof_even_before_the_pid_save()
    {
        using var repo = new ScratchGitRepo("antiphon-c452-admit");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = budget.Token;
        var common = await _git.CommonDirectoryAsync(repo.Path, ct);
        var leases = new RepositoryMutationLease(_git);
        var children = Path.Combine(common, "antiphon", "children");
        var indexLock = Path.Combine(common, "index.lock");
        await File.WriteAllTextAsync(indexLock, "unrelated", ct);
        await using (var held = await leases.TryAcquireAsync(repo.Path, ct))
        {
            held.ShouldNotBeNull();
            await LeaveJournalsAsync(repo, ct);
            Directory.GetFiles(children).Length.ShouldBe(2);
            (await leases.DescribeUnavailableAsync(repo.Path, ct)).ShouldNotBeNull();
            (await leases.TryAcquireAsync(repo.Path, ct)).ShouldBeNull();
            Directory.GetFiles(children).Length.ShouldBe(2);
        }

        var files = Directory.GetFiles(children);
        var original = files.Select(File.ReadAllText).ToArray();
        original.Count(json => JsonNode.Parse(json)!["ProcessId"] is null).ShouldBe(1);
        if (OperatingSystem.IsLinux())
        {
            await using var acquired = await leases.TryAcquireAsync(repo.Path, ct);
            acquired.ShouldNotBeNull();
            Directory.GetFiles(children).ShouldBeEmpty();
        }
        else
        {
            (await leases.TryAcquireAsync(repo.Path, ct)).ShouldBeNull();
            await leases.RecoverAtStartupAsync([repo.Path], ct);
            files.Select(File.ReadAllText).ShouldBe(original);
        }
        File.ReadAllText(indexLock).ShouldBe("unrelated");
    }

    [Test]
    [Arguments("cleared-environment")]
    [Arguments("handover")]
    [Arguments("main-thread-ended")]
    [Arguments("unreadable")]
    [Timeout(11_000)]
    public async Task C2784_A_helper_that_outlives_the_server_keeps_the_entry(string kind, CancellationToken ct)
    {
        NativeLinuxGate.Require("CARD-2784: inherited flock, subreaper and detached Linux writers.");
        using var repo = new ScratchGitRepo("antiphon-c452-helper");
        var common = await _git.CommonDirectoryAsync(repo.Path, ct);
        var start = JournalWorker(repo, kind);
        start.RedirectStandardInput = start.RedirectStandardOutput = true;
        using var reaper = Process.Start(start)!;
        var error = reaper.StandardError.ReadToEndAsync();
        async Task<string> ReplyAsync() => await reaper.StandardOutput.ReadLineAsync(ct)
            ?? throw new InvalidOperationException(await error);
        try
        {
            var pid = int.Parse(await ReplyAsync());
            using var owner = Process.GetProcessById(pid);
            int helper;
            try
            {
                helper = int.Parse(await ReplyAsync());
                if (kind == "main-thread-ended")
                    while (LinuxProcOperations.ReadIdentityFile(helper).ShouldNotBeNull().State != 'Z')
                        await Task.Delay(10, ct);
            }
            finally
            {
                if (!owner.HasExited) owner.Kill();
            }
            (await ReplyAsync()).ShouldBe("adopted");
            if (kind == "unreadable")
            {
                LinuxProcOperations.ReadIdentityFile(helper).ShouldNotBeNull().ParentPid.ShouldBe(reaper.Id);
                Should.Throw<UnauthorizedAccessException>(() => File.ReadAllBytes("/proc/" + helper + "/environ"));
            }
            var entry = Directory.GetFiles(Path.Combine(common, "antiphon", "children")).Single();
            var bytes = File.ReadAllBytes(entry);
            reaper.StandardInput.WriteLine("before");
            (await ReplyAsync()).ShouldBe("before");
            var leases = new RepositoryMutationLease(_git);
            var finding = (await new RepositoryChildJournalInspector(_git)
                .InspectCommonAsync(common, TimeSpan.Zero, DateTimeOffset.UtcNow, ct)).Findings.Single();
            finding.State.ShouldBe(JournalRecordState.Alive);
            finding.Stale.ShouldBeFalse();
            await leases.RecoverAtStartupAsync([repo.Path], ct);
            await using var refused = await leases.TryAcquireAsync(repo.Path, ct);
            reaper.StandardInput.WriteLine("after");
            (await ReplyAsync()).ShouldBe("after");
            File.ReadAllText(Path.Combine(repo.WorktreeRoot, "ready")).ShouldBe("beforeafter");
            File.Exists(entry).ShouldBeTrue("the helper is still writing");
            File.ReadAllBytes(entry).ShouldBe(bytes);
            refused.ShouldBeNull();
        }
        finally
        {
            reaper.StandardInput.Close();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await reaper.WaitForExitAsync(cleanup.Token); }
            finally
            {
                if (!reaper.HasExited) reaper.Kill(true);
                await reaper.WaitForExitAsync();
            }
        }
        reaper.ExitCode.ShouldBe(0, await error);
        await using var admitted = await new RepositoryMutationLease(_git).TryAcquireAsync(repo.Path, ct);
        admitted.ShouldNotBeNull();
        Directory.GetFiles(Path.Combine(common, "antiphon", "children")).ShouldBeEmpty();
    }

    [Test]
    [Timeout(11_000)]
    public async Task C2784_A_restart_in_another_namespace_frees_every_entry(CancellationToken ct)
    {
        NativeLinuxGate.Require("CARD-2784: automatic release after a Linux namespace change.");
        using var repo = new ScratchGitRepo("antiphon-c452-restart");
        var common = await _git.CommonDirectoryAsync(repo.Path, ct);
        var children = Path.Combine(common, "antiphon", "children");
        var leases = new RepositoryMutationLease(_git);
        await using (var held = await leases.TryAcquireAsync(repo.Path, ct))
        {
            held.ShouldNotBeNull();
            await LeaveJournalsAsync(repo, ct, "restart");
            var entries = Directory.GetFiles(children);
            entries.Length.ShouldBe(4);
            foreach (var entry in entries)
            {
                var record = JsonNode.Parse(File.ReadAllText(entry))!;
                record["Custody"] = new JsonObject { ["Scope"] = "foreign/pid:[9]/0" };
                if (record["StartTicks"] is not null)
                {
                    var live = RepositoryRecoveryCommand.CurrentChild(common);
                    record["ProcessId"] = live.ProcessId;
                    record["StartTicks"] = live.StartTicks;
                    record["KernelIdentity"] = live.KernelIdentity;
                }
                File.WriteAllText(entry, record.ToJsonString());
            }
            await leases.RecoverAtStartupAsync([repo.Path], ct);
            Directory.GetFiles(children).Length.ShouldBe(4);
            (await leases.DescribeUnavailableAsync(repo.Path, ct)).ShouldNotBeNull();
        }
        await using var admitted = await leases.TryAcquireAsync(repo.Path, ct);
        admitted.ShouldNotBeNull();
        Directory.GetFiles(children).ShouldBeEmpty();
        Directory.GetFiles(Path.Combine(common, "antiphon", "child-locks")).ShouldBeEmpty();
    }

    internal static ProcessStartInfo JournalWorker(ScratchGitRepo repo, string cut)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsLinux() ? "setsid" : "dotnet")
        {
            UseShellExecute = false, RedirectStandardError = true
        };
        if (OperatingSystem.IsLinux()) start.ArgumentList.Add("dotnet");
        start.ArgumentList.Add(typeof(RepositoryChildAdmissionTests).Assembly.Location);
        start.Environment[StartupHook.Variable] = typeof(StartupHook).Assembly.Location;
        start.Environment[RepositoryJournalCrashWorker.Marker] = JsonSerializer.Serialize(
            new RepositoryJournalCrashWorker.Request(repo.Path, Path.Combine(repo.WorktreeRoot, "ready"), cut));
        return start;
    }

    // A real isolated journal writer exercises the same pre-start and started saves as git.
    private static async Task LeaveJournalsAsync(ScratchGitRepo repo, CancellationToken ct, string cut = "admit")
    {
        using var child = Process.Start(JournalWorker(repo, cut))!;
        var error = child.StandardError.ReadToEndAsync(ct);
        try { await child.WaitForExitAsync(ct); }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync();
        }
        child.ExitCode.ShouldBe(0, await error);
    }
}

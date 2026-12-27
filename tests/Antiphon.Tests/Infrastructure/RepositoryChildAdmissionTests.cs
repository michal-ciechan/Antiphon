using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RepositoryChildAdmissionTests
{
    [Test]
    public async Task C648_Admission_requires_exclusion_and_proof_even_before_the_pid_save()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        using var repo = new ScratchGitRepo("antiphon-c452-admit");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = budget.Token;
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, ct);
        var clock = new FakeTimeProvider();
        var leases = new RepositoryMutationLease(git, clock: clock);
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
        await using (var acquired = await leases.TryAcquireAsync(repo.Path, ct))
            acquired.ShouldNotBeNull("the worker and its whole process group exited");
        Directory.GetFiles(children).ShouldBeEmpty();
        File.ReadAllText(indexLock).ShouldBe("unrelated");

        // A second crash in the same repository does not start a second recovery pass inside 30s.
        var started = original.Single(json => JsonNode.Parse(json)!["ProcessId"] is not null);
        var path = files[Array.IndexOf(original, started)];
        await File.WriteAllTextAsync(path, started, ct);
        clock.Advance(TimeSpan.FromSeconds(29));
        (await leases.TryAcquireAsync(repo.Path, ct)).ShouldBeNull();
        File.ReadAllText(path).ShouldBe(started);
        clock.Advance(TimeSpan.FromSeconds(1));
        await using (var acquired = await leases.TryAcquireAsync(repo.Path, ct))
            acquired.ShouldNotBeNull();

        if (OperatingSystem.IsLinux())
        {
            // The PID has been reused by this test host. Only the old generation owned the command.
            var reused = RepositoryRecoveryCommand.CurrentChild(common, reused: true);
            var prior = JsonSerializer.Deserialize<RepositoryChildJournal.ChildRecord>(started)!;
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(reused with { Custody = prior.Custody }), ct);
            clock.Advance(TimeSpan.FromSeconds(30));
            await leases.RecoverAtStartupAsync([repo.Path], ct);
            File.Exists(path).ShouldBeFalse();
        }

        var record = JsonNode.Parse(started)!.AsObject();
        var live = RepositoryRecoveryCommand.CurrentChild(common);
        record["ProcessId"] = live.ProcessId;
        record["StartTicks"] = live.StartTicks;
        record["KernelIdentity"] = live.KernelIdentity;
        await RetainedAsync(record);
        (await leases.DescribeUnavailableAsync(repo.Path, ct)).ShouldNotBeNull().ShouldContain("wait");
        if (OperatingSystem.IsLinux())
        {
            record["KernelIdentity"] = "unreadable";
            await RetainedAsync(record);
        }
        if (OperatingSystem.IsLinux())
        {
            // Even without a marker holder, an occupied group is independent evidence.
            var occupied = JsonNode.Parse(started)!.AsObject();
            occupied["Custody"]!["Group"] = RepositoryChildCustody.Capture(Guid.NewGuid().ToString("N")).ShouldNotBeNull().Group;
            await RetainedAsync(occupied);
        }
        var foreign = JsonNode.Parse(started)!.AsObject();
        foreign["Custody"]!["Scope"] = "foreign";
        await RetainedAsync(foreign);
        foreign.Remove("Custody");
        await RetainedAsync(foreign);
        (await leases.DescribeUnavailableAsync(repo.Path, ct)).ShouldNotBeNull().ShouldContain("recover-repository-children");

        async Task RetainedAsync(JsonObject entry)
        {
            var bytes = entry.ToJsonString();
            await File.WriteAllTextAsync(path, bytes, ct);
            clock.Advance(TimeSpan.FromSeconds(30));
            (await leases.TryAcquireAsync(repo.Path, ct)).ShouldBeNull();
            File.ReadAllText(path).ShouldBe(bytes);
        }
    }

    [Test]
    public async Task C648_A_survivor_outside_the_group_keeps_the_intent_until_it_exits()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var repo = new ScratchGitRepo("antiphon-c452-survivor");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = budget.Token;
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, ct);
        await LeaveJournalsAsync(repo, ct);
        var directory = Path.Combine(common, "antiphon", "children");
        var intent = Directory.GetFiles(directory).Single(path => JsonNode.Parse(File.ReadAllText(path))!["ProcessId"] is null);
        var bytes = File.ReadAllText(intent);
        var marker = JsonNode.Parse(bytes)!["Custody"]!["Marker"]!.GetValue<string>();
        var start = new ProcessStartInfo("cat") { UseShellExecute = false, RedirectStandardInput = true };
        start.Environment[OwnedChildMarker.Variable] = marker;
        using var survivor = Process.Start(start)!;
        var leases = new RepositoryMutationLease(git);
        try
        {
            await leases.RecoverAtStartupAsync([repo.Path], ct);
            survivor.HasExited.ShouldBeFalse();
            File.ReadAllText(intent).ShouldBe(bytes);
            Directory.GetFiles(directory).ShouldBe([intent], "startup still clears the separate dead child");
            (await leases.TryAcquireAsync(repo.Path, ct)).ShouldBeNull();
        }
        finally
        {
            survivor.StandardInput.Close();
            await survivor.WaitForExitAsync(ct);
        }
        await using var after = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, ct);
        after.ShouldNotBeNull();
    }

    [Test]
    public void C648_Denied_environment_requires_exit_or_an_intact_older_tree()
    {
        var custody = new RepositoryChildCustody("local", 12, 30, 12, "unit");
        var candidate = new LinuxProcIdentity(21, 20, 42, 'R');
        var table = new Dictionary<int, LinuxProcIdentity> { [21] = candidate };
        bool Outside() => custody.OutsideTree(candidate, pid => table.GetValueOrDefault(pid));
        Outside().ShouldBeFalse("missing parent");
        table[20] = new(20, 1, 41, 'R');
        Outside().ShouldBeFalse("adopted by init");
        table[20] = new(20, 0, 41, 'R');
        Outside().ShouldBeTrue("container exec with a parent outside the PID namespace");
        table[20] = new(20, 18, 41, 'R');
        table[18] = new(18, 1, 19, 'S');
        Outside().ShouldBeTrue("unrelated older tree");
        table[20] = new(20, 18, 43, 'R');
        Outside().ShouldBeFalse("reused parent PID");
        table.Remove(21);
        Outside().ShouldBeTrue("candidate exited");
    }

    [Test]
    public void C648_Windows_creator_chain_must_reach_an_older_process()
    {
        var table = new Dictionary<int, WindowsRepositoryChildren.Entry>
        {
            [1] = new(0, 1), [9] = new(1, 10), [10] = new(9, 11)
        };
        WindowsRepositoryChildren.NoPossibleSurvivor(table, 9, 10).ShouldBeFalse("writer still present");
        table.Remove(9);
        WindowsRepositoryChildren.NoPossibleSurvivor(table, 9, 10).ShouldBeFalse("orphaned git");
        table[9] = new(1, 12);
        WindowsRepositoryChildren.NoPossibleSurvivor(table, 9, 10).ShouldBeFalse("parent PID reused after child birth");
        table.Remove(10);
        WindowsRepositoryChildren.NoPossibleSurvivor(table, 9, 10).ShouldBeTrue("only an unrelated tree remains");
    }

    // A real isolated journal writer exercises the same pre-start and started saves as git.
    private static async Task LeaveJournalsAsync(ScratchGitRepo repo, CancellationToken ct)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsLinux() ? "setsid" : "dotnet")
        {
            UseShellExecute = false, RedirectStandardError = true
        };
        if (OperatingSystem.IsLinux()) start.ArgumentList.Add("dotnet");
        start.ArgumentList.Add(typeof(RepositoryChildAdmissionTests).Assembly.Location);
        start.Environment[StartupHook.Variable] = typeof(StartupHook).Assembly.Location;
        start.Environment[RepositoryJournalCrashWorker.Marker] = JsonSerializer.Serialize(
            new RepositoryJournalCrashWorker.Request(repo.Path, Path.Combine(repo.WorktreeRoot, "ready"), "admit"));
        using var child = Process.Start(start)!;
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

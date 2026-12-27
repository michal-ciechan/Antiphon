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
    private readonly LandingGit _git = new();

    [Test]
    public async Task C648_Admission_requires_exclusion_and_proof_even_before_the_pid_save()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        using var repo = new ScratchGitRepo("antiphon-c452-admit");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = budget.Token;
        var common = await _git.CommonDirectoryAsync(repo.Path, ct);
        var clock = new FakeTimeProvider();
        var log = new ListLogger<RepositoryMutationLease>();
        var leases = new RepositoryMutationLease(_git, clock: clock, logger: log);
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
        if (OperatingSystem.IsWindows())
        {
            (await leases.TryAcquireAsync(repo.Path, ct)).ShouldBeNull();
            var reports = log.Entries.Where(e => e.Message.Contains("would release")).ToArray();
            clock.Advance(TimeSpan.FromSeconds(30));
            await leases.RecoverAtStartupAsync([repo.Path], ct);
            files.Select(File.ReadAllText).ShouldBe(original);
            log.Entries.Count(e => e.Message.Contains("would release")).ShouldBe(reports.Length);
            reports.Select(e => e.Message).Distinct().Count().ShouldBe(reports.Length);
            return;
        }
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

        // The PID has been reused by this test host. Only the old generation owned the command.
        var reused = RepositoryRecoveryCommand.CurrentChild(common, reused: true);
        var prior = JsonSerializer.Deserialize<RepositoryChildJournal.ChildRecord>(started)!;
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(reused with { Custody = prior.Custody }), ct);
        clock.Advance(TimeSpan.FromSeconds(30));
        await leases.RecoverAtStartupAsync([repo.Path], ct);
        File.Exists(path).ShouldBeFalse();

        var record = JsonNode.Parse(started)!.AsObject();
        var live = RepositoryRecoveryCommand.CurrentChild(common);
        record["ProcessId"] = live.ProcessId;
        record["StartTicks"] = live.StartTicks;
        record["KernelIdentity"] = live.KernelIdentity;
        await RetainedAsync(record);
        (await leases.DescribeUnavailableAsync(repo.Path, ct)).ShouldNotBeNull().ShouldContain("wait");
        record["KernelIdentity"] = "unreadable";
        await RetainedAsync(record);
        // Even without a marker holder, an occupied group is independent evidence.
        var occupied = JsonNode.Parse(started)!.AsObject();
        occupied["Custody"]!["Group"] = RepositoryChildCustody.Capture(Guid.NewGuid().ToString("N")).ShouldNotBeNull().Group;
        await RetainedAsync(occupied);
        var legacy = JsonNode.Parse(started)!.AsObject();
        legacy["Custody"]!.AsObject().Remove("InitStartTicks").ShouldBeTrue();
        await RetainedAsync(legacy);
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task C648_A_survivor_outside_the_group_keeps_the_intent_until_it_exits(bool mainThreadExited)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var repo = new ScratchGitRepo("antiphon-c452-survivor");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = budget.Token;
        var common = await _git.CommonDirectoryAsync(repo.Path, ct);
        await LeaveJournalsAsync(repo, ct);
        var directory = Path.Combine(common, "antiphon", "children");
        var intent = Directory.GetFiles(directory).Single(path => JsonNode.Parse(File.ReadAllText(path))!["ProcessId"] is null);
        var bytes = File.ReadAllText(intent);
        var marker = JsonNode.Parse(bytes)!["Custody"]!["Marker"]!.GetValue<string>();
        var start = mainThreadExited ? JournalWorker(repo, "writer") : new ProcessStartInfo("cat");
        start.RedirectStandardInput = start.RedirectStandardOutput = true;
        start.Environment[OwnedChildMarker.Variable] = marker;
        using var survivor = Process.Start(start)!;
        var leases = new RepositoryMutationLease(_git);
        try
        {
            if (mainThreadExited)
                while (LinuxProcOperations.ReadIdentityFile(survivor.Id).ShouldNotBeNull().State != 'Z')
                    await Task.Delay(10, ct);
            survivor.StandardInput.WriteLine("before");
            (await survivor.StandardOutput.ReadLineAsync(ct)).ShouldBe("before");
            await leases.RecoverAtStartupAsync([repo.Path], ct);
            survivor.StandardInput.WriteLine("after");
            (await survivor.StandardOutput.ReadLineAsync(ct)).ShouldBe("after");
            survivor.HasExited.ShouldBeFalse();
            File.Exists(intent).ShouldBeTrue("the marked helper is still writing");
            File.ReadAllText(intent).ShouldBe(bytes);
            if (!mainThreadExited)
                Directory.GetFiles(directory).ShouldBe([intent], "startup still clears the separate dead child");
            (await leases.TryAcquireAsync(repo.Path, ct)).ShouldBeNull();
        }
        finally
        {
            survivor.StandardInput.Close();
            await survivor.WaitForExitAsync(ct);
        }
        await using var after = await new RepositoryMutationLease(_git).TryAcquireAsync(repo.Path, ct);
        after.ShouldNotBeNull();
        Directory.GetFiles(directory).ShouldBeEmpty();
    }

    [Test]
    public async Task C648_Only_a_changed_init_in_the_same_namespace_supersedes_an_occupied_group()
    {
        if (!OperatingSystem.IsLinux()) return;
        var custody = RepositoryChildCustody.Capture(Guid.NewGuid().ToString("N")).ShouldNotBeNull();
        var init = LinuxProcOperations.ReadIdentityFile(1).ShouldNotBeNull();
        var json = JsonSerializer.SerializeToNode(custody)!.AsObject();
        var prior = init.StartTicks - 1;
        prior.ShouldBeGreaterThan(0);
        json["InitStartTicks"] = prior;
        var restarted = json.Deserialize<RepositoryChildCustody>()!;
        var completed = new RepositoryChildJournal.ChildRecord(1, "/repo", Environment.ProcessId, null, Completed: true);
        (await restarted.GoneAsync(completed, null, default)).ShouldBeTrue("PID and group numbers can repeat on restart");
        (await custody.GoneAsync(completed, null, default)).ShouldBeFalse();
        // The child can exit between reading its UTC start and saving its Linux kernel identity.
        var started = completed with { Completed = false, StartTicks = DateTime.UtcNow.Ticks };
        var alive = await started.IsAliveAsync(_git, default);
        alive.ShouldBeNull("the new namespace already uses that PID");
        (await restarted.GoneAsync(started, alive, default)).ShouldBeTrue();
        (await custody.GoneAsync(started, alive, default)).ShouldBeFalse();
        JsonSerializer.SerializeToNode(custody)!["InitStartTicks"]!.GetValue<long>().ShouldBe(init.StartTicks);
        var foreign = restarted with { Scope = restarted.Scope.Replace("/pid:[", "/pid:[9", StringComparison.Ordinal) };
        (await foreign.GoneAsync(completed, null, default)).ShouldBeFalse();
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

        var log = new ListLogger<RepositoryMutationLease>();
        var leases = new RepositoryMutationLease(_git, logger: log);
        leases.ReportWindowsCandidate("first.json");
        leases.ReportWindowsCandidate("first.json");
        leases.ReportWindowsCandidate("second.json");
        log.Entries.Count.ShouldBe(2);
        log.Entries[0].Message.ShouldContain("would release repository child journal first.json");
        log.Entries[1].Message.ShouldContain("would release repository child journal second.json");
        log.Entries.ShouldAllBe(e => e.Message.Contains("no possible descendant"));
    }

    [Test]
    [Arguments("cleared-environment")]
    [Arguments("handover")]
    [Arguments("main-thread-ended")]
    [Arguments("unreadable")]
    [Timeout(15_000)]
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
                Should.Throw<UnauthorizedAccessException>(() => File.ReadAllBytes($"/proc/{helper}/environ"));
            }
            var entry = Directory.GetFiles(Path.Combine(common, "antiphon", "children")).Single();
            var bytes = File.ReadAllBytes(entry);
            reaper.StandardInput.WriteLine("before");
            (await ReplyAsync()).ShouldBe("before");
            var leases = new RepositoryMutationLease(_git);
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
    [Timeout(15_000)]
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

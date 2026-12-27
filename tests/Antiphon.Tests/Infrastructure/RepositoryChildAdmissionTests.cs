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

        var record = JsonNode.Parse(started)!.AsObject();
        var live = RepositoryRecoveryCommand.CurrentChild(common);
        record["ProcessId"] = live.ProcessId;
        record["StartTicks"] = live.StartTicks;
        record["KernelIdentity"] = live.KernelIdentity;
        await RetainedAsync(record);
        (await leases.DescribeUnavailableAsync(repo.Path, ct)).ShouldContain("wait");
        if (OperatingSystem.IsLinux())
        {
            record["KernelIdentity"] = "unreadable";
            await RetainedAsync(record);
        }
        var foreign = JsonNode.Parse(started)!.AsObject();
        foreign["Custody"]!["Scope"] = "foreign";
        await RetainedAsync(foreign);
        foreign.Remove("Custody");
        await RetainedAsync(foreign);
        (await leases.DescribeUnavailableAsync(repo.Path, ct)).ShouldContain("recover-repository-children");

        async Task RetainedAsync(JsonObject entry)
        {
            var bytes = entry.ToJsonString();
            await File.WriteAllTextAsync(path, bytes, ct);
            clock.Advance(TimeSpan.FromSeconds(30));
            (await leases.TryAcquireAsync(repo.Path, ct)).ShouldBeNull();
            File.ReadAllText(path).ShouldBe(bytes);
        }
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

using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[Category("Slow")]
public sealed class AgentTaskLandConcurrencyTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C448_V36_SettlementLeasePrecedesItsFirstMutation(bool localMerge)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await using var scope = h.Services.CreateAsyncScope();
        await using var db = h.CreateContext();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == h.Fixture.TaskId);
        if (!localMerge) task.MergeTargetRef = null;
        // Force a settlement commit as the first prohibited mutation in both variants.
        var sentinel = Path.Combine(h.Fixture.Source, "keep.txt");
        await File.WriteAllTextAsync(sentinel, "uncommitted settlement bytes");
        var originalHead = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim();
        var service = scope.ServiceProvider.GetRequiredService<DelegationWorktreeService>();
        await using var lease = await h.Services.GetRequiredService<IRepositoryMutationLease>()
            .TryAcquireAsync(h.Fixture.Repository, CancellationToken.None);
        lease.ShouldNotBeNull();
        h.Fixture.Git.Trace.Clear();
        DelegationWorktreeService.MergeOutcome? result = null;
        Exception? failure = null;
        try { result = await service.TryMergeBackAsync(task, CancellationToken.None); }
        catch (Exception ex) { failure = ex; }
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim().ShouldBe(originalHead,
            "no settlement commit may occur while another caller owns the repository lease");
        h.Fixture.Git.Trace.ShouldNotContain(a => a[0] == "add" || a[0] == "commit"
            || a.Contains("rebase") || a.Contains("--ff-only") || a.Contains("remove") || a[0] == "update-ref",
            "settlement and merge-back must acquire the lease before their first mutation");
        File.ReadAllText(sentinel).ShouldBe("uncommitted settlement bytes");
        failure.ShouldBeNull();
        result.ShouldNotBeNull().Detail.ShouldBe("repository_busy");
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task C448_V36_SettlementAndChildMergeExcludeLandingInBothOrders(bool landFirst, bool localMerge)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await using (var db = h.CreateContext())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            row.LandVerifyFilter = "/*/*/Fixture/*";
            await db.SaveChangesAsync();
        }
        await using var scope = h.Services.CreateAsyncScope();
        await using var observer = h.CreateContext();
        var task = await observer.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == h.Fixture.TaskId);
        if (!localMerge) task.MergeTargetRef = null; // Settlement commits and keeps a root deliverable.
        var service = scope.ServiceProvider.GetRequiredService<DelegationWorktreeService>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (landFirst)
        {
            h.Verifier.Barrier = async () => { entered.TrySetResult(); await release.Task; };
            var running = h.RunAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
                var held = await service.TryMergeBackAsync(task, CancellationToken.None);
                held.Result.ShouldBe(DelegationWorktreeService.MergeResult.Failed);
                held.Detail.ShouldBe("repository_busy");
                Directory.Exists(h.Fixture.Source).ShouldBeTrue();
            }
            finally { release.TrySetResult(); await running; }
            (await h.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Complete);
        }
        else
        {
            var fired = false;
            h.Fixture.Git.BeforeCommand = async (repo, args) =>
            {
                if (!fired && repo == h.Fixture.Source && args[0] == "symbolic-ref")
                { fired = true; entered.TrySetResult(); await release.Task; }
                return null;
            };
            var running = service.TryMergeBackAsync(task, CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
                (await h.RunAsync()).ShouldBe(LandRunResult.Held);
                (await h.OperationAsync()).ShouldBeNull();
                await using var fresh = h.CreateContext();
                var pending = await fresh.AgentTasks.SingleAsync(t => t.Id == task.Id);
                pending.LandAttempt.ShouldBe(0);
                pending.LandRequestedAt.ShouldNotBeNull();
                Directory.Exists(h.Fixture.Source).ShouldBeTrue();
            }
            finally { release.TrySetResult(); }
            var merged = await running;
            merged.Result.ShouldBe(localMerge ? DelegationWorktreeService.MergeResult.Merged : DelegationWorktreeService.MergeResult.LeftForHuman);
            h.Fixture.Git.BeforeCommand = null;
        }
        await h.Fixture.AssertRemoteSourceAsync();
    }
}

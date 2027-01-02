using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2463 (found by Review 422333fc, CARD-2445 family). SourceLanding admission asks the bound
/// runner for verification custody after the claim. A capability read the server's own limiter,
/// circuit or deadline refused is not an answer: before the fix it read as "the runner does not
/// support custody" and the dispatcher failed the task. The claim must instead be abandoned with
/// nothing launched and the task held Queued for a later tick; a runner that definitely answered
/// without the capability still fails it.
/// </summary>
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class SourceLandingCapabilityDeferTests
{
    /// <summary>V-2. Red before the fix: the task was Failed with verification_custody_unsupported_backend.</summary>
    [Test]
    [Timeout(180_000)]
    public async Task C2463_limiter_refused_read_at_admission_leaves_the_task_queued()
    {
        await using var world = await PostLandMutationWorld.CreateAsync(provision: false);
        var taskId = await CreateTaskAsync(world);
        var runner = (FakeSessionRunnerClient)world.Runner;
        runner.CapabilityFailure = new RunnerCapabilitiesProbe(null, "limiter", Definite: false);
        await using var provider = Provider(world);

        var tick = await TickAsync(provider);

        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.Status.ShouldBe(AgentTaskStatus.Queued, task.FailureReason);
            task.FailureReason.ShouldBeNull();
            task.CompletedAt.ShouldBeNull();
            task.AgentSessionId.ShouldBeNull();
            task.WorktreePath.ShouldBeNull("the claim was abandoned before any snapshot was cut");
            task.DispatchNotBeforeAt.ShouldNotBeNull("the hold backs off rather than spinning on the limiter");
            (await db.AgentSessions.CountAsync()).ShouldBe(0, "nothing was launched, so nothing can need a kill");
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Held
                && e.Detail == RunnerLaunchDeferredException.ProblemCode)).ShouldBe(1);
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Failed))
                .ShouldBe(0);
        }
        tick.Dispatched.ShouldBe(0);
        tick.Failures.ShouldBe(0);

        // The hold is retryable: once the read answers and the back-off has passed, the same task
        // dispatches. The test clears the back-off instead of waiting it out.
        runner.CapabilityFailure = null;
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.DispatchNotBeforeAt = null;
            await db.SaveChangesAsync();
        }
        (await TickAsync(provider)).Dispatched.ShouldBe(1);
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
            task.WorktreeBaseSha.ShouldBe(task.SourceLandingSha);
        }
    }

    /// <summary>
    /// V-3 (Review f6f28f14 D-2). The worktree creation read answers and the snapshot is cut; the
    /// reservation read (<c>VerificationExecutionService.ReserveAsync</c>) is refused. The claim is
    /// abandoned with nothing launched, the cut snapshot stays on disk, and the retried claim
    /// reuses that same snapshot instead of failing with verification_creation_identity_mismatch.
    /// Without the ReserveAsync catch the refused read fails the task.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task C2463_refused_reservation_read_holds_and_the_retry_reuses_the_snapshot()
    {
        await using var world = await PostLandMutationWorld.CreateAsync(provision: false);
        var taskId = await CreateTaskAsync(world);
        var runner = (FakeSessionRunnerClient)world.Runner;
        runner.CapabilityFailure = new RunnerCapabilitiesProbe(null, "limiter", Definite: false);
        runner.CapabilityFailureAfterReads = runner.CapabilityReads + 1;
        await using var provider = Provider(world);
        var trees = TreesRoot(world);

        var tick = await TickAsync(provider);

        runner.CapabilityReads.ShouldBeGreaterThan(runner.CapabilityFailureAfterReads.Value,
            "the reservation read must have been the refused one");
        var cut = Directory.Exists(trees) ? Directory.GetDirectories(trees, "*", SearchOption.AllDirectories) : [];
        cut.ShouldNotBeEmpty("the creation read answered, so the snapshot was cut before the refused reservation read");
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.Status.ShouldBe(AgentTaskStatus.Queued, task.FailureReason);
            task.FailureReason.ShouldBeNull();
            task.AgentSessionId.ShouldBeNull();
            task.DispatchNotBeforeAt.ShouldNotBeNull();
            (await db.AgentSessions.CountAsync()).ShouldBe(0);
            (await db.VerificationExecutions.CountAsync(e => e.TaskId == taskId)).ShouldBe(0);
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Held
                && e.Detail == RunnerLaunchDeferredException.ProblemCode)).ShouldBe(1);
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Failed))
                .ShouldBe(0);
        }
        tick.Dispatched.ShouldBe(0);
        tick.Failures.ShouldBe(0);

        runner.CapabilityFailure = null;
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.DispatchNotBeforeAt = null;
            await db.SaveChangesAsync();
        }
        (await TickAsync(provider)).Dispatched.ShouldBe(1);
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
            task.FailureReason.ShouldBeNull();
            task.WorktreeBaseSha.ShouldBe(task.SourceLandingSha);
            task.WorktreePath.ShouldNotBeNull();
            cut.Select(Path.GetFullPath).ShouldContain(Path.GetFullPath(task.WorktreePath),
                "the retry reuses the snapshot the held claim cut");
            (await db.VerificationExecutions.CountAsync(e => e.TaskId == taskId)).ShouldBe(1);
        }
    }

    /// <summary>R-2. Green before and after: a definite answer without the capability still fails the task.</summary>
    [Test]
    [Timeout(180_000)]
    public async Task C2463_runner_that_answers_without_custody_still_fails_admission()
    {
        await using var world = await PostLandMutationWorld.CreateAsync(provision: false);
        var taskId = await CreateTaskAsync(world);
        ((FakeSessionRunnerClient)world.Runner).VerificationStoreId = null;
        await using var provider = Provider(world);

        await TickAsync(provider);

        await using var db = world.Host.CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Failed);
        task.FailureReason.ShouldNotBeNull();
        task.FailureReason.ShouldContain("verification custody");
        (await db.AgentSessions.CountAsync()).ShouldBe(0);
    }

    private static async Task<Guid> CreateTaskAsync(PostLandMutationWorld world)
    {
        await using var scope = world.Host.Services.CreateAsyncScope();
        return (await world.TaskService(scope.ServiceProvider)
            .CreateAsync(world.Request(world.Companion), world.Caller, default)).Id;
    }

    private static string TreesRoot(PostLandMutationWorld world) => Path.Combine(world.Host.Fixture.Root, "trees");

    // The same registrations DispatcherLeaseSpanTests uses to tick a SourceLanding Mutation.
    private static ServiceProvider Provider(PostLandMutationWorld world) => DispatchBaseGuardFixture.CreateProvider(
        world.Host.Schema.ConnectionString, TreesRoot(world),
        git: world.Host.Fixture.Git, runners: new SingleRunnerDirectory(world.Runner),
        configure: services =>
        {
            services.AddSingleton(world.Runner);
            services.AddScoped<VerificationExecutionService>();
            services.AddScoped<IVerificationExecutionStore, VerificationExecutionStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
        });

    private static async Task<AgentTaskDispatcher.TickResult> TickAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(default);
    }
}

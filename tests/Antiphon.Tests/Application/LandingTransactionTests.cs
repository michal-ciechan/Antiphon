using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class LandingTransactionTests
{
    [Test]
    public async Task Source_admission_holds_the_legacy_advisory_lock_until_the_caller_ends_its_transaction()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var unit = new EfUnitOfWork(db);
        var admission = new SourceLandingAdmission(new SourceLandingAdmissionStore(db), unit, new EfAdvisoryLocks(db), null!, null!);
        var operationId = Guid.NewGuid();
        var key = "antiphon.verification.source:" + operationId.ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;

        await Should.ThrowAsync<InvalidOperationException>(() => admission.RequireUniqueOpenAsync(operationId, ct));
        await using var owner = await db.Database.BeginTransactionAsync(ct);
        await admission.RequireUniqueOpenAsync(operationId, ct);
        db.Database.CurrentTransaction.ShouldBeSameAs(owner);
        (await TryLegacyLockAsync()).ShouldBeFalse();

        await owner.RollbackAsync(ct);
        (await TryLegacyLockAsync()).ShouldBeTrue();

        async Task<bool> TryLegacyLockAsync() =>
            (await observer.Database.SqlQuery<bool>(
                $"SELECT pg_try_advisory_xact_lock(hashtext({key})) AS \"Value\"").ToListAsync(ct)).Single();
    }

    [Test]
    public async Task Reconciler_waits_for_the_task_row_and_rechecks_the_committed_task_status()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var holder = new AppDbContext(options);
        await using var worker = new AppDbContext(options);
        var now = new DateTimeOffset(2026, 10, 22, 10, 0, 0, TimeSpan.Zero);
        var old = now.UtcDateTime.AddDays(-8);
        var taskId = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "C1446", Goal = "C1446",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = "/repo", RepoPath = "/repo", Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = old, CompletedAt = old,
        };
        var landing = AbandonedLandingReconcilerTests.Landing(taskId, LandPhase.PushStarted, old, "push_rejected", pushExitCode: 1);
        holder.AddRange(task, landing);
        await holder.SaveChangesAsync();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await worker.Database.OpenConnectionAsync(ct);
        var workerPid = (await worker.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").ToListAsync(ct)).Single();
        await using var owner = await holder.Database.BeginTransactionAsync(ct);
        task.Status = AgentTaskStatus.Working;
        await holder.SaveChangesAsync(ct);
        var reconciler = new AbandonedLandingReconciler(
            new AbandonedLandingStore(worker), new EfUnitOfWork(worker), new EfRowLocks(worker),
            Options.Create(new WorktreeResidueSettings { AbandonedLandingDays = 7 }),
            new FakeTimeProvider(now), NullLogger<AbandonedLandingReconciler>.Instance);
        var run = reconciler.RunAsync(ct);
        try
        {
            while (!run.IsCompleted && !(await holder.Database.SqlQuery<bool>(
                       $"SELECT pg_backend_pid() = ANY(pg_blocking_pids({workerPid})) AS \"Value\"").ToListAsync(ct)).Single())
                await Task.Delay(20, ct);
            run.IsCompleted.ShouldBeFalse("the reconciler must wait for the transaction holding the task row");
            await owner.CommitAsync(ct);
        }
        finally
        {
            await owner.DisposeAsync();
            await run;
        }

        (await run).ShouldBe(0);
        (await worker.AgentTaskLandings.AsNoTracking().SingleAsync(ct)).Phase.ShouldBe(LandPhase.PushStarted);
        (await worker.AgentTaskEvents.AnyAsync(ct)).ShouldBeFalse();

        task.Status = AgentTaskStatus.Succeeded;
        await holder.SaveChangesAsync(ct);
        (await reconciler.RunAsync(ct)).ShouldBe(1);
        (await holder.AgentTaskLandings.AsNoTracking().SingleAsync(ct)).Phase.ShouldBe(LandPhase.Refused);
        (await holder.AgentTaskEvents.AsNoTracking().SingleAsync(ct)).LandingOperationId.ShouldBe(landing.Id);
    }
}

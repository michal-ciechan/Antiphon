using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class DelegationDispatchRecoveryBoundaryTests
{
    // CARD-2400 S3. One shared gate on the sweep clock. The fourth spaced sweep blocks;
    // a sweep one second after an admit does not, and neither does the reconciler.
    [Test]
    public async Task C2400_Recovery_handoff_backs_off_and_caps()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seeded = await SeedCurrentAsync(schema.ConnectionString, "Cap the undelivered handoff.");
        await AgeDispatchAsync(schema.ConnectionString, seeded.TaskId, 11);
        var aged = await ReadDispatchedAtAsync(schema.ConnectionString, seeded.TaskId);
        var runner = new CountingRunner();
        runner.Sessions.Add(Listed(
            seeded.SessionId, "Running", seeded.StartedAt, pending: null, accepted: seeded.StartedAt));
        var stopper = new RecordingSessionStopper();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var admission = new DispatchBriefRecoveryAdmission();
        await using var host = OpenSweep(
            schema.ConnectionString, runner, stopper, clock, new DeadSessionFirstSeenState(), admission: admission);

        var listsBefore = runner.Lists;
        (await host.NeverStartedAsync()).ShouldBe(0, "sweepReturnsZero");
        runner.Lists.ShouldBeGreaterThan(listsBefore, "listsIncreased");
        stopper.Killed.ShouldBeEmpty("killCountStaysZero");
        await AssertCapRowAsync(schema.ConnectionString, seeded, AgentTaskStatus.Dispatched, "customRoleStaysDispatched");
        admission.AdmitCount.ShouldBe(1, "spacingStaysOne");

        clock.Advance(TimeSpan.FromSeconds(1));
        (await host.NeverStartedAsync()).ShouldBe(0, "spacingSweepReturnsZero");
        await AssertCapRowAsync(schema.ConnectionString, seeded, AgentTaskStatus.Dispatched, "spacingSweepStaysDispatched");
        admission.AdmitCount.ShouldBe(1, "spacingStaysOne");
        await ScanCapAsync(schema.ConnectionString, runner, clock, host.Queue, admission);
        admission.AdmitCount.ShouldBe(1, "reconcilerAdmitUnchanged");
        await AssertCapRowAsync(schema.ConnectionString, seeded, AgentTaskStatus.Dispatched, "reconcilerStaysDispatched");
        (await ReadFailureReasonAsync(schema.ConnectionString, seeded.TaskId)).ShouldBeNull("reconcilerReasonStaysNull");

        clock.Advance(TimeSpan.FromSeconds(60));
        (await host.NeverStartedAsync()).ShouldBe(0, "secondSweepReturnsZero");
        await AssertCapRowAsync(schema.ConnectionString, seeded, AgentTaskStatus.Dispatched, "secondSweepStaysDispatched");
        admission.AdmitCount.ShouldBe(2, "secondAdmit");

        clock.Advance(TimeSpan.FromSeconds(61));
        (await host.NeverStartedAsync()).ShouldBe(0, "thirdSweepReturnsZero");
        await AssertCapRowAsync(schema.ConnectionString, seeded, AgentTaskStatus.Dispatched, "thirdSweepStaysDispatched");
        admission.AdmitCount.ShouldBe(3, "thirdAdmit");

        clock.Advance(TimeSpan.FromSeconds(61));
        (await host.NeverStartedAsync()).ShouldBe(0, "fourthSweepReturnsZero");
        await AssertCapRowAsync(schema.ConnectionString, seeded, AgentTaskStatus.Blocked, "fourthSweepBlocked");
        admission.AdmitCount.ShouldBe(3, "cappedAdmitStaysThree");
        stopper.Killed.ShouldBeEmpty("cappedKillCountStaysZero");
        (await ReadFailureReasonAsync(schema.ConnectionString, seeded.TaskId))
            .ShouldBe(AgentTaskDispatcher.DispatchBriefRecoveryHeldReason, "heldReason");

        await ScanCapAsync(schema.ConnectionString, runner, clock, host.Queue, admission);
        await AssertCapRowAsync(schema.ConnectionString, seeded, AgentTaskStatus.Blocked, "reconcilerLeavesBlocked");
        (await ReadFailureReasonAsync(schema.ConnectionString, seeded.TaskId))
            .ShouldBe(AgentTaskDispatcher.DispatchBriefRecoveryHeldReason, "reconcilerLeavesHeldReason");
        admission.AdmitCount.ShouldBe(3, "reconcilerLeavesAdmitCount");

        await ResetDispatchedAsync(schema.ConnectionString, seeded.TaskId, aged);
        (await host.NeverStartedAsync()).ShouldBe(0, "stillCappedSweepReturnsZero");
        admission.AdmitCount.ShouldBe(3, "stillCappedAdmitStaysThree");

        admission.RecordDelivered(seeded.SessionId, seeded.TaskId, aged);
        await ResetDispatchedAsync(schema.ConnectionString, seeded.TaskId, aged);
        (await host.NeverStartedAsync()).ShouldBe(0, "deliveredSweepReturnsZero");
        admission.AdmitCount.ShouldBe(4, "deliveredAdmit");
        await AssertCapRowAsync(schema.ConnectionString, seeded, AgentTaskStatus.Dispatched, "deliveredStaysDispatched");
    }

    // CARD-2400 S3. One method, three settled subject statuses. The watchdog cancel is the
    // first failing assertion; the reconciler attach oracle is next.
    [Test]
    public async Task C2400_Settled_subject_check_is_not_recovered()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        foreach (var subjectStatus in new[]
        {
            AgentTaskStatus.Succeeded,
            AgentTaskStatus.Failed,
            AgentTaskStatus.Canceled,
        })
        {
            var label = subjectStatus.ToString();
            var seeded = await SeedCurrentAsync(schema.ConnectionString, "Do not recover a settled " + label + " subject.");
            await AgeDispatchAsync(schema.ConnectionString, seeded.TaskId, 11);
            var rows = await MarkSettledSubjectCheckAsync(schema.ConnectionString, seeded, subjectStatus, secondOpenAttempt: false);
            var runner = new CountingRunner();
            runner.Sessions.Add(Listed(
                seeded.SessionId, "Running", seeded.StartedAt, pending: null, accepted: seeded.StartedAt));
            var stopper = new RecordingSessionStopper();
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            await using var host = OpenSweep(
                schema.ConnectionString, runner, stopper, clock, new DeadSessionFirstSeenState());

            (await host.NeverStartedAsync()).ShouldBe(0, "sweepReturnsZero");
            stopper.Killed.ShouldBeEmpty("killCountStaysZero");
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                (await db.AgentSessions.SingleAsync(s => s.Id == seeded.SessionId)).Status
                    .ShouldBe(SessionStatus.Running, "sessionStaysRunning");
                var task = await db.AgentTasks.SingleAsync(t => t.Id == seeded.TaskId);
                task.Status.ShouldBe(AgentTaskStatus.Canceled, "settledCheckCanceled");
                AssertSettledCheckWrites(task, await LoadAttemptAsync(db, rows.AttemptId), await LoadRequestAsync(db, rows.RequestId), label);
                (await db.TranscriptEntries.CountAsync(t =>
                        t.AgentSessionId == seeded.SessionId && t.Kind == TranscriptKinds.UserPrompt))
                    .ShouldBe(0, "noUserPrompt");
            }

            var fresh = await SeedCurrentAsync(schema.ConnectionString, "Reconciler skips a settled " + label + " subject.");
            await AgeDispatchAsync(schema.ConnectionString, fresh.TaskId, 11);
            var freshRows = await MarkSettledSubjectCheckAsync(schema.ConnectionString, fresh, subjectStatus, secondOpenAttempt: false);
            var adapter = new FakeAgentProtocolAdapter();
            var recoveryRunner = new RecoveryRunner(fresh.SessionId) { AcceptedStartedAt = fresh.StartedAt };
            await using var world = await OpenRecoveryAsync(schema.ConnectionString, adapter, recoveryRunner, interceptor: null);
            world.Harness.Runtime.SetTestAcceptedStartedAt(fresh.SessionId, fresh.StartedAt);
            await world.DiscoverAsync(fresh);

            adapter.Attached.ShouldBeFalse("reconcilerDoesNotAttach");
            adapter.KillCount.ShouldBe(0, "killCountStaysZero");
            await using (var db = world.Read())
            {
                (await db.AgentSessions.SingleAsync(s => s.Id == fresh.SessionId)).Status
                    .ShouldBe(SessionStatus.Running, "reconcilerSessionStaysRunning");
                var task = await db.AgentTasks.SingleAsync(t => t.Id == fresh.TaskId);
                task.Status.ShouldBe(AgentTaskStatus.Canceled, "reconcilerCheckCanceled");
                AssertSettledCheckWrites(
                    task,
                    await LoadAttemptAsync(db, freshRows.AttemptId),
                    await LoadRequestAsync(db, freshRows.RequestId),
                    label);
                (await db.TranscriptEntries.CountAsync(t =>
                        t.AgentSessionId == fresh.SessionId && t.Kind == TranscriptKinds.UserPrompt))
                    .ShouldBe(0, "reconcilerNoUserPrompt");
            }
        }

        var paired = await SeedCurrentAsync(schema.ConnectionString, "A second open attempt keeps the request running.");
        await AgeDispatchAsync(schema.ConnectionString, paired.TaskId, 11);
        var pairRows = await MarkSettledSubjectCheckAsync(
            schema.ConnectionString, paired, AgentTaskStatus.Succeeded, secondOpenAttempt: true);
        var pairRunner = new CountingRunner();
        pairRunner.Sessions.Add(Listed(
            paired.SessionId, "Running", paired.StartedAt, pending: null, accepted: paired.StartedAt));
        var pairStopper = new RecordingSessionStopper();
        await using var pairHost = OpenSweep(
            schema.ConnectionString,
            pairRunner,
            pairStopper,
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            new DeadSessionFirstSeenState());
        (await pairHost.NeverStartedAsync()).ShouldBe(0, "pairSweepReturnsZero");
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var swept = await LoadAttemptAsync(verify, pairRows.AttemptId);
        swept.Outcome.ShouldBe(SpecialistAttemptOutcome.CallerCanceled, "sweptAttemptCanceled");
        swept.CompletedAt.ShouldNotBeNull("sweptAttemptCompleted");
        var request = await LoadRequestAsync(verify, pairRows.RequestId);
        request.Status.ShouldBe(SpecialistRequestStatus.Running, "requestStaysRunning");
        request.Outcome.ShouldBeNull("requestOutcomeStaysNull");
        pairStopper.Killed.ShouldBeEmpty("pairKillCountStaysZero");
    }

    private static async Task ScanCapAsync(
        string connection,
        CountingRunner runner,
        FakeTimeProvider clock,
        AgentSessionLaunchQueue queue,
        DispatchBriefRecoveryAdmission admission)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var service = SessionReconciliationServiceTests.BuildService(
            db, runner, new MockEventBus(), ownership: queue, time: clock, admission: admission);
        await service.ScanAsync(CancellationToken.None);
    }

    private static async Task<DateTime> ReadDispatchedAtAsync(string connection, Guid taskId)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        return (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).DispatchedAt!.Value;
    }

    private static async Task<string?> ReadFailureReasonAsync(string connection, Guid taskId)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        return (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).FailureReason;
    }

    private static async Task ResetDispatchedAsync(string connection, Guid taskId, DateTime dispatchedAt)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var updated = await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.Status, AgentTaskStatus.Dispatched)
            .SetProperty(t => t.DispatchedAt, dispatchedAt)
            .SetProperty(t => t.FailureReason, (string?)null)
            .SetProperty(t => t.CompletedAt, (DateTime?)null));
        updated.ShouldBe(1, "resetDispatched");
    }

    private static async Task AssertCapRowAsync(
        string connection, CurrentBrief seeded, AgentTaskStatus expected, string message)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == seeded.TaskId);
        task.Status.ShouldBe(expected, message);
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == seeded.SessionId)).Status
            .ShouldBe(SessionStatus.Running, "sessionStaysRunning");
    }

    private static void AssertSettledCheckWrites(
        AgentTask task, SpecialistAttempt attempt, SpecialistRequest request, string subjectStatus)
    {
        task.FailureReason.ShouldNotBeNull("settledReason");
        task.FailureReason!.Contains("checked subject is already settled", StringComparison.Ordinal)
            .ShouldBeTrue("settledReason");
        task.FailureReason.Contains(subjectStatus, StringComparison.Ordinal).ShouldBeTrue("settledStatusNamed");
        task.FailureReason.ShouldNotBe(AgentTaskDispatcher.DispatchBriefRecoveryHeldReason, "notHeldReason");
        attempt.Outcome.ShouldBe(SpecialistAttemptOutcome.CallerCanceled, "attemptCallerCanceled");
        attempt.CompletedAt.ShouldNotBeNull("attemptCompleted");
        request.Status.ShouldBe(SpecialistRequestStatus.Canceled, "requestCanceled");
        request.Outcome.ShouldBe(SpecialistAttemptOutcome.CallerCanceled, "requestCallerCanceled");
        request.CompletedAt.ShouldNotBeNull("requestCompleted");
    }

    private static Task<SpecialistAttempt> LoadAttemptAsync(AppDbContext db, Guid attemptId) =>
        db.SpecialistAttempts.AsNoTracking().SingleAsync(a => a.Id == attemptId);

    private static Task<SpecialistRequest> LoadRequestAsync(AppDbContext db, Guid requestId) =>
        db.SpecialistRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);

    private static async Task<SettledCheckRows> MarkSettledSubjectCheckAsync(
        string connection,
        CurrentBrief seeded,
        AgentTaskStatus subjectStatus,
        bool secondOpenAttempt)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var check = await db.AgentTasks.SingleAsync(t => t.Id == seeded.TaskId);
        check.Role = AgentTaskRole.Check;
        var when = seeded.StartedAt;
        var subjectId = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = subjectId,
            RootTaskId = subjectId,
            Title = "Settled subject",
            Goal = "The subject is already " + subjectStatus,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Frontier,
            Role = AgentTaskRole.Code,
            Workspace = WorkspaceMode.Shared,
            ReplyTo = AgentTaskReplyTo.None,
            WorkingDirectory = seeded.Directory,
            AgentId = seeded.AgentId,
            Status = subjectStatus,
            Attempt = 1,
            CreatedAt = when,
            DispatchedAt = when,
            CompletedAt = when,
            ExecutionDeadlineAt = when.AddHours(1),
        });
        var requestId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        db.SpecialistRequests.Add(new SpecialistRequest
        {
            Id = requestId,
            AgentId = seeded.AgentId,
            CheckedTaskId = subjectId,
            CheckNumber = 1,
            Purpose = SpecialistRequestPurpose.Check,
            Status = SpecialistRequestStatus.Running,
            Outcome = null,
            StartedAt = when,
            DeadlineAt = when.AddMinutes(10),
            Title = "Check the settled subject",
            Facts = "{}",
        });
        db.SpecialistAttempts.Add(OpenAttempt(attemptId, requestId, seeded, when, ordinal: 1, taskId: seeded.TaskId));
        if (secondOpenAttempt)
        {
            db.SpecialistAttempts.Add(OpenAttempt(
                Guid.NewGuid(), requestId, seeded, when, ordinal: 2, taskId: Guid.NewGuid()));
        }

        await db.SaveChangesAsync();
        return new SettledCheckRows(subjectId, requestId, attemptId);
    }

    private static SpecialistAttempt OpenAttempt(
        Guid attemptId, Guid requestId, CurrentBrief seeded, DateTime when, int ordinal, Guid taskId) =>
        new()
        {
            Id = attemptId,
            RequestId = requestId,
            CandidateId = seeded.AgentId,
            PhysicalAgentId = seeded.AgentId,
            TaskId = taskId,
            Ordinal = ordinal,
            SessionId = seeded.SessionId,
            SessionStartedAt = when,
            Fingerprint = "c2400-fingerprint",
            CapabilityFingerprint = "c2400-capability",
            StartedAt = when,
            DeadlineAt = when.AddMinutes(10),
            CostUsd = 0m,
            Outcome = null,
            CompletedAt = null,
        };

    private sealed record SettledCheckRows(Guid SubjectId, Guid RequestId, Guid AttemptId);
}

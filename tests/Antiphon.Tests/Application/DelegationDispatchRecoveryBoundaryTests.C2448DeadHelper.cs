using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2448 D-6 (V-6, R-8): the dead-session sweep fails a Merge helper through
/// <c>FailAndNotifyAsync</c>, which writes the same land warning the reply and cancel paths write.
/// The owner stays Blocked, its request stays NeedsResolution, and one Conflict notification is
/// staged for that request. The request's ReplyTo is Session with no parent session, so the note is
/// DestinationUnavailable and no UserPrompt is owed.
/// </summary>
public partial class DelegationDispatchRecoveryBoundaryTests
{
    [Test]
    [Timeout(30_000)]
    public async Task C2448_dead_session_merge_helper_writes_the_owner_land_warning()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var ownerId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var seeded = await SeedAsync(schema.ConnectionString, new AbsentShape
        {
            SessionReason = "process vanished",
            Brief = false,
        });
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            db.AgentTasks.Add(new AgentTask
            {
                Id = ownerId, RootTaskId = ownerId, Title = "C2448 conflicted owner", Goal = "land the reviewed work",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = seeded.Cwd, WorktreePath = seeded.Cwd, WorktreeBranch = "feat/card-task-c2448",
                MergeTargetRef = "master", Status = AgentTaskStatus.Blocked, FailureReason = "Landing rebase conflicted.",
                CurrentLandRequestId = requestId, LandRequestedAt = DateTime.UtcNow.AddMinutes(-5),
                LandStartedAt = DateTime.UtcNow.AddMinutes(-4), LandAttempt = 1, CreatedAt = DateTime.UtcNow,
            });
            db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = requestId, TaskId = ownerId, RequestedAt = DateTime.UtcNow.AddMinutes(-5),
                LastEvaluatedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow,
                State = LandRequestState.NeedsResolution, IsPending = true, RecoveryMode = LandRecoveryMode.None,
                ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = null,
                ExpectedSourceSha = new string('a', 40),
            });
            var helper = await db.AgentTasks.SingleAsync(t => t.Id == seeded.TaskId);
            helper.Role = AgentTaskRole.Merge;
            helper.ParentTaskId = ownerId;
            helper.RootTaskId = ownerId;
            helper.Depth = 1;
            helper.ReplyTo = AgentTaskReplyTo.None;
            await db.SaveChangesAsync();
        }

        var runner = new CountingRunner();
        var stopper = new RecordingSessionStopper();
        await using (var host = OpenSweep(schema.ConnectionString, runner, stopper, clock, new DeadSessionFirstSeenState()))
        {
            await host.DueAsync();
            // Already eligible: a later sweep skips the Failed helper, so the warning is not written twice.
            await host.SweepAsync();
        }

        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == seeded.TaskId)).Status
            .ShouldBe(AgentTaskStatus.Failed, "the dead-session sweep fails the helper");
        var warnings = await verify.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == ownerId && e.Type == AgentTaskEventType.Warning).ToListAsync();
        warnings.Count.ShouldBe(1, "the dead helper writes one owner land warning");
        var detail = warnings[0].Detail;
        detail.ShouldContain("Merge helper");
        detail.ShouldContain(DelegationReportFormatter.Short(seeded.TaskId));
        detail.ShouldContain("ended Failed");
        detail.ShouldContain("stays NeedsResolution");
        var request = await verify.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        request.State.ShouldBe(LandRequestState.NeedsResolution);
        request.IsPending.ShouldBeTrue();
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == ownerId)).Status
            .ShouldBe(AgentTaskStatus.Blocked, "a dead helper does not fail its owner");
        var note = (await verify.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.RequestId == requestId).ToListAsync()).ShouldHaveSingleItem();
        note.Kind.ShouldBe(LandNotificationKind.Conflict);
        note.ParentSessionId.ShouldBeNull();
        Quiet(runner, stopper, "c2448");
    }
}

using static Antiphon.Tests.TestHelpers.LandMonitorTestServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0331 S1: a land request is a row. Isolated schema, no git — the columns, the
/// in-process active set, and the honest 409 are the thing under test.
/// </summary>
[Category("Integration")]
public class AgentTaskLandRequestTests
{
    [Test]
    public async Task C603_PlainFailedCodeOwnerRefusalNamesReviewedRecovery()
    {
        var cases = new (AgentTaskStatus Status, AgentTaskRole Role, WorkspaceMode Workspace, bool Guided, string Code)[]
        {
            (AgentTaskStatus.Failed, AgentTaskRole.Code, WorkspaceMode.Worktree, true, "conflict"),
            (AgentTaskStatus.Blocked, AgentTaskRole.Code, WorkspaceMode.Worktree, true, "conflict"),
            (AgentTaskStatus.Canceled, AgentTaskRole.Code, WorkspaceMode.Worktree, false, "conflict"),
            (AgentTaskStatus.Queued, AgentTaskRole.Code, WorkspaceMode.Worktree, false, "conflict"),
            (AgentTaskStatus.Dispatched, AgentTaskRole.Code, WorkspaceMode.Worktree, false, "conflict"),
            (AgentTaskStatus.Working, AgentTaskRole.Code, WorkspaceMode.Worktree, false, "conflict"),
            (AgentTaskStatus.Failed, AgentTaskRole.Review, WorkspaceMode.Worktree, false, "conflict"),
            (AgentTaskStatus.Failed, AgentTaskRole.Code, WorkspaceMode.Shared, false, "conflict"),
            (AgentTaskStatus.Failed, AgentTaskRole.Mutation, WorkspaceMode.Worktree, false, "verification_publication_forbidden"),
        };
        foreach (var scenario in cases)
        {
            await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            await using var db = CreateContext(schema);
            var owner = await SeedSucceededWorktreeAsync(db);
            owner.Status = scenario.Status;
            owner.Role = scenario.Role;
            owner.Workspace = scenario.Workspace;
            owner.FailureCode = AgentTaskFailureCode.CompletedWithoutProgress;
            owner.FailureReason = "historical failure";
            await db.SaveChangesAsync();
            await db.Entry(owner).ReloadAsync();
            var originalCompleted = owner.CompletedAt;
            var queue = new AgentTaskLandQueue();
            var land = CreateLand(db, queue, Frozen(DateTime.UtcNow));
            var beforeEvents = await db.AgentTaskEvents.CountAsync();
            var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(owner.Id,
                new LandAgentTaskRequest(ExpectedSourceSha: new string('a', 40)), default));
            error.Code.ShouldBe(scenario.Code);
            error.StatusCode.ShouldBe(409);
            if (scenario.Guided)
            {
                error.Message.ShouldContain("must have succeeded before it can land");
                error.Message.ShouldContain("scripts/antiphon delegate land " + owner.Id.ToString("D"));
                error.Message.ShouldContain("subjectTaskId");
                error.Message.ShouldContain("Clean Final/Full Review");
                error.Message.ShouldContain("reuse an unsuperseded Clean Final/Full Review of the exact pushed tip");
                error.Message.ShouldContain("--expected-source-sha <full-sha>");
                error.Message.ShouldContain("--review-evidence-id <review-evidence-id>");
                error.Message.ShouldContain("--recover-reviewed-source");
            }
            else error.Message.ShouldNotContain("--recover-reviewed-source");
            (await db.AgentTaskLandRequests.CountAsync()).ShouldBe(0);
            (await db.AgentTaskLandings.CountAsync()).ShouldBe(0);
            (await db.AgentTaskEvents.CountAsync()).ShouldBe(beforeEvents);
            queue.PendingCount.ShouldBe(0);
            await db.Entry(owner).ReloadAsync();
            owner.Status.ShouldBe(scenario.Status);
            owner.FailureCode.ShouldBe(AgentTaskFailureCode.CompletedWithoutProgress);
            owner.FailureReason.ShouldBe("historical failure");
            owner.CompletedAt.ShouldBe(originalCompleted);
        }
        await using var resumeSchema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var resumeDb = CreateContext(resumeSchema);
        var resumedOwner = await SeedSucceededWorktreeAsync(resumeDb);
        var resumeQueue = new AgentTaskLandQueue();
        var resumeLand = CreateLand(resumeDb, resumeQueue, Frozen(DateTime.UtcNow));
        var first = await resumeLand.RequestAsync(resumedOwner.Id, Approve(), default);
        resumeQueue.Release(resumedOwner.Id);
        var prior = await resumeDb.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId);
        prior.State = LandRequestState.NeedsResolution;
        resumedOwner.Status = AgentTaskStatus.Blocked;
        await resumeDb.SaveChangesAsync();
        var retry = await resumeLand.RequestAsync(resumedOwner.Id, Approve(), default);
        retry.RequestId.ShouldBe(first.RequestId);
        resumeQueue.PendingCount.ShouldBe(1);
    }

    [Test]
    [Arguments("canceled", "recovery_owner_ineligible")]
    [Arguments("missing", "review_evidence_missing")]
    [Arguments("interim", "review_verification_scope_ineligible")]
    [Arguments("scope-none", "review_verification_scope_ineligible")]
    [Arguments("scope-unknown", "review_verification_scope_ineligible")]
    [Arguments("scope-null", "review_verification_scope_ineligible")]
    [Arguments("wrong-ref", "review_evidence_ref_mismatch")]
    [Arguments("wrong-sha", "review_evidence_sha_mismatch")]
    [Arguments("superseded", "review_evidence_superseded")]
    public async Task C753_RecoveryRefusesIneligibleOwnerOrReviewWithoutRequest(string caseName, string code)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var task = await SeedSucceededWorktreeAsync(db);
        task.Status = caseName == "canceled" ? AgentTaskStatus.Canceled : AgentTaskStatus.Failed;
        var sha = new string('a', 40);
        var review = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Delegate, SubjectTaskId = task.Id, StageTaskId = Guid.NewGuid(),
            ReviewedSourceSha = caseName == "wrong-sha" ? new string('b', 40) : sha,
            ReviewedSourceClean = true,
            ReviewedSourceRef = caseName == "wrong-ref" ? "refs/heads/other" : "refs/heads/" + task.WorktreeBranch,
            ReviewedRepositoryPath = task.RepoPath,
            CommissionedRound = caseName == "interim" ? VerificationRound.Interim : VerificationRound.Final,
            OrdinaryScopeCompleted = caseName switch
            {
                "interim" => VerificationScope.Interim,
                "scope-none" => VerificationScope.None,
                "scope-unknown" => VerificationScope.Unknown,
                "scope-null" => null,
                _ => VerificationScope.Full,
            },
            RecordedAt = DateTime.UtcNow,
        };
        db.StageOutcomes.Add(review);
        if (caseName == "superseded") db.StageOutcomes.Add(new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Delegate, SubjectTaskId = task.Id, StageTaskId = Guid.NewGuid(),
            SupersedesId = review.Id, RecordedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));

        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: sha,
                ReviewEvidenceId: caseName == "missing" ? Guid.NewGuid() : review.Id,
                RecoverReviewedSource: true), CancellationToken.None));

        error.Code.ShouldBe(code);
        (await db.AgentTaskLandRequests.CountAsync(r => r.TaskId == task.Id)).ShouldBe(0);
    }

    [Test]
    [Arguments(AgentTaskStatus.Blocked)]
    [Arguments(AgentTaskStatus.Failed)]
    public async Task C753_ExplicitReviewedRecoveryKeepsTerminalOwnerStatus(AgentTaskStatus status)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var task = await SeedSucceededWorktreeAsync(db);
        task.Status = status;
        var sha = new string('a', 40);
        var review = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Delegate, SubjectTaskId = task.Id, StageTaskId = Guid.NewGuid(),
            ReviewedSourceSha = sha, ReviewedSourceClean = true,
            ReviewedSourceRef = "refs/heads/" + task.WorktreeBranch,
            ReviewedRepositoryPath = task.RepoPath, CommissionedRound = VerificationRound.Final,
            OrdinaryScopeCompleted = VerificationScope.Full, RecordedAt = DateTime.UtcNow,
        };
        db.StageOutcomes.Add(review);
        await db.SaveChangesAsync();
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));

        await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: sha, ReviewEvidenceId: review.Id), CancellationToken.None));
        var accepted = await land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: sha, ReviewEvidenceId: review.Id,
                RecoverReviewedSource: true), CancellationToken.None);

        accepted.Status.ShouldBe("queued");
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId))
            .RecoveryMode.ShouldBe(LandRecoveryMode.OwnerReviewedSource);
        (await db.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(status);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C753_RecoverySupersedesOnlyAfterMergeHelperIsInactive(bool liveHelper)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var task = await SeedSucceededWorktreeAsync(db);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var first = await land.RequestAsync(task.Id, Approve(), CancellationToken.None);
        var old = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId);
        old.State = LandRequestState.NeedsResolution;
        task.Status = AgentTaskStatus.Blocked;
        var conflicted = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SchemaVersion = 3,
            Phase = LandPhase.Refused, Publication = LandPublicationOutcome.Unconfirmed,
            LastReason = "rebase_conflict",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            RepositoryPath = task.RepoPath!, WorktreePath = task.WorktreePath!,
            SourceFullRef = "refs/heads/" + task.WorktreeBranch,
            OriginalSourceSha = old.ExpectedSourceSha!,
            TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
        };
        db.AgentTaskLandings.Add(conflicted);
        task.ActiveLandingId = conflicted.Id;
        old.LandingOperationId = conflicted.Id;
        await db.SaveChangesAsync();
        var sha = new string('b', 40);
        var review = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Delegate, SubjectTaskId = task.Id, StageTaskId = Guid.NewGuid(),
            ReviewedSourceSha = sha, ReviewedSourceClean = true,
            ReviewedSourceRef = "refs/heads/" + task.WorktreeBranch,
            ReviewedRepositoryPath = task.RepoPath, CommissionedRound = VerificationRound.Final,
            OrdinaryScopeCompleted = VerificationScope.Full, RecordedAt = DateTime.UtcNow,
        };
        db.StageOutcomes.Add(review);
        var helperId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = helperId, RootTaskId = task.RootTaskId, ParentTaskId = task.Id,
            Title = "resolve landing conflict", Goal = "resolve", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Merge, Workspace = WorkspaceMode.Shared,
            WorkingDirectory = task.WorktreePath!, RepoPath = task.RepoPath,
            Status = liveHelper ? AgentTaskStatus.Dispatched : AgentTaskStatus.Queued,
            AgentSessionId = liveHelper ? sessionId : null,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow,
        });
        if (liveHelper) db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId, DefinitionName = "merge", Status = SessionStatus.Running,
            Cwd = task.WorktreePath!, CreatedAt = DateTime.UtcNow,
            StartedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        if (liveHelper)
        {
            var conflict = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
                new LandAgentTaskRequest(ExpectedSourceSha: sha, ReviewEvidenceId: review.Id,
                    RecoverReviewedSource: true), CancellationToken.None));
            conflict.Code.ShouldBe("merge_helper_active");
            (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId)).State
                .ShouldBe(LandRequestState.NeedsResolution);
            (await db.AgentTasks.SingleAsync(t => t.Id == helperId)).Status.ShouldBe(AgentTaskStatus.Dispatched);
            (await db.AgentTaskLandings.SingleAsync(o => o.Id == conflicted.Id)).Active.ShouldBeTrue();
            return;
        }
        var accepted = await land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: sha, ReviewEvidenceId: review.Id,
                RecoverReviewedSource: true), CancellationToken.None);

        accepted.RequestId.ShouldNotBe(first.RequestId);
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId)).State.ShouldBe(LandRequestState.Superseded);
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId)).SupersedesRequestId.ShouldBe(first.RequestId);
        (await db.AgentTasks.SingleAsync(t => t.Id == helperId)).Status.ShouldBe(AgentTaskStatus.Canceled);
        (await db.AgentTaskLandings.SingleAsync(o => o.Id == conflicted.Id)).Active.ShouldBeTrue();
    }

    [Test]
    public async Task C753_FailedMergeHelperReissuesConflictAndOwnerWarning()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var owner = await SeedSucceededWorktreeAsync(db);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var accepted = await land.RequestAsync(owner.Id, Approve(), CancellationToken.None);
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
        request.State = LandRequestState.NeedsResolution;
        owner.Status = AgentTaskStatus.Blocked;
        var helper = new AgentTask
        {
            Id = Guid.NewGuid(), RootTaskId = owner.RootTaskId, ParentTaskId = owner.Id,
            Title = "merge helper", Goal = "resolve", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Merge, Workspace = WorkspaceMode.Shared,
            WorkingDirectory = owner.WorktreePath!, RepoPath = owner.RepoPath,
            Status = AgentTaskStatus.Failed, ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
        };
        db.AgentTasks.Add(helper);
        await db.SaveChangesAsync();

        await MergeHelperOutcome.RecordUnresolvedAsync(new MergeHelperOutcomeStore(db), helper, DateTime.UtcNow, CancellationToken.None);
        await db.SaveChangesAsync();

        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == owner.Id
            && e.Type == AgentTaskEventType.Warning)).ShouldBe(1);
        (await db.AgentTaskLandNotifications.CountAsync(n => n.RequestId == request.Id
            && n.Kind == LandNotificationKind.Conflict)).ShouldBe(1);
        request.State.ShouldBe(LandRequestState.NeedsResolution);
    }

    [Test]
    public async Task C467_V01_TerminalRetryPreservesSnapshotAndCancellationDebt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync(); await using var db = CreateContext(schema);
        var clock = Frozen(DateTime.UtcNow); var queue = new AgentTaskLandQueue(); var land = CreateLand(db, queue, clock);
        var task = await SeedSucceededWorktreeAsync(db);
        var originalCaller = Guid.NewGuid(); task.ReplyTo = AgentTaskReplyTo.Session; task.ParentSessionId = originalCaller;
        await db.SaveChangesAsync();
        var first = await land.RequestAsync(task.Id, Approve("first"), CancellationToken.None); queue.Release(task.Id);
        await land.FailAsync(task.Id, new IOException("owned pre-operation failure"), CancellationToken.None);
        var owed = await db.AgentTaskLandNotifications.SingleAsync(n => n.RequestId == first.RequestId);
        owed.ParentSessionId.ShouldBe(originalCaller); owed.ConfirmedAt.ShouldBeNull();
        task = await db.AgentTasks.SingleAsync(t => t.Id == task.Id); task.ParentSessionId = Guid.NewGuid(); await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromHours(1));
        var second = await land.RequestAsync(task.Id, Approve("second"), CancellationToken.None); second.RequestId.ShouldNotBe(first.RequestId);
        var retry = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == second.RequestId);
        retry.Attempt.ShouldBe(0); retry.RequestedAt.ShouldBe(clock.GetUtcNow().UtcDateTime);
        retry.ParentSessionId.ShouldBe(task.ParentSessionId); owed.ParentSessionId.ShouldBe(originalCaller);
        var terminalEvents = await db.AgentTaskEvents.CountAsync(e => e.IsLandTerminal && e.AgentTaskId == task.Id);
        await land.RunRequestAsync(task.Id, first.RequestId, null, CancellationToken.None);
        (await db.AgentTaskEvents.CountAsync(e => e.IsLandTerminal && e.AgentTaskId == task.Id)).ShouldBe(terminalEvents);
        task.Status = AgentTaskStatus.Canceled; await db.SaveChangesAsync(); await land.SweepAsync(CancellationToken.None);
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == owed.Id)).ConfirmedAt.ShouldBeNull();
        (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == first.RequestId)).State.ShouldBe(LandRequestState.Completed);
        (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == second.RequestId)).State.ShouldBe(LandRequestState.Canceled);
    }

    [Test]
    public async Task C467_V01_ConcurrentAcceptanceKeepsOneRequest()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var seed = CreateContext(schema);
        var task = await SeedSucceededWorktreeAsync(seed);
        await using var first = CreateContext(schema); await using var second = CreateContext(schema);
        var a = CreateLand(first, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var b = CreateLand(second, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow.AddHours(1)));
        var accepted = await Task.WhenAll(a.RequestAsync(task.Id, Approve("same"), CancellationToken.None), b.RequestAsync(task.Id, Approve("same"), CancellationToken.None));
        accepted[0].RequestId.ShouldBe(accepted[1].RequestId);
        (await seed.AgentTaskLandRequests.CountAsync(r => r.TaskId == task.Id && r.IsPending)).ShouldBe(1);
    }

    [Test]
    public async Task C467_V01_ExplicitPostResumesResolvedConflictWithoutResettingAge()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync(); await using var db = CreateContext(schema);
        var clock = Frozen(DateTime.UtcNow); var queue = new AgentTaskLandQueue(); var land = CreateLand(db, queue, clock);
        var task = await SeedSucceededWorktreeAsync(db); var accepted = await land.RequestAsync(task.Id, Approve(), CancellationToken.None);
        queue.Release(task.Id);
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
        request.State = LandRequestState.NeedsResolution;
        task.Status = AgentTaskStatus.Blocked;
        task.FailureReason = "merge conflict";
        await db.SaveChangesAsync(); var age = request.RequestedAt;
        await land.SweepAsync(CancellationToken.None); queue.PendingCount.ShouldBe(0);
        clock.Advance(TimeSpan.FromHours(1));
        (await land.RequestAsync(task.Id, Approve(), CancellationToken.None)).RequestId.ShouldBe(accepted.RequestId);
        request.State.ShouldBe(LandRequestState.Queued); request.RequestedAt.ShouldBe(age); queue.PendingCount.ShouldBe(1);
        task.Status.ShouldBe(AgentTaskStatus.Succeeded); task.FailureReason.ShouldBeNull();
    }

    /// <summary>
    /// CARD-2630 V-1 (round 2, Review 88c319d6 B-1): a plain re-POST of a NeedsResolution merge-role
    /// request whose landing already refused with merge_branch_needs_merge_role is a 409 that names the
    /// Merge-role route, and it closes the request as LandRefused land_needs_merge_role (owner Succeeded,
    /// nothing pending), so a later fresh POST is a new request that can replace the refusal.
    /// </summary>
    [Test]
    public async Task C2630_MergeRoleNeedsResolutionRepostRefuses409()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var task = await SeedSucceededWorktreeAsync(db);
        var land = CreateLand(db, queue, Frozen(DateTime.UtcNow));
        var first = await land.RequestAsync(task.Id, Approve(), CancellationToken.None);
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId);
        request.State = LandRequestState.NeedsResolution;
        task.Status = AgentTaskStatus.Blocked;
        task.FailureReason = "merge_branch_needs_merge_role";
        var refused = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SchemaVersion = 3,
            Phase = LandPhase.Refused, Publication = LandPublicationOutcome.Unconfirmed,
            LastReason = "merge_branch_needs_merge_role",
            ApprovalLandRequestId = request.Id,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            RepositoryPath = task.RepoPath!, WorktreePath = task.WorktreePath!,
            SourceFullRef = "refs/heads/" + task.WorktreeBranch,
            ReviewedSourceSha = request.ExpectedSourceSha!, OriginalSourceSha = request.ExpectedSourceSha!,
            TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
        };
        db.AgentTaskLandings.Add(refused);
        task.ActiveLandingId = refused.Id;
        request.LandingOperationId = refused.Id;
        await db.SaveChangesAsync();
        var events = await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id);

        var conflict = await Should.ThrowAsync<ConflictException>(() =>
            land.RequestAsync(task.Id, Approve(), CancellationToken.None));

        conflict.Code.ShouldBe("land_needs_merge_role");
        conflict.StatusCode.ShouldBe(409);
        conflict.Message.ShouldContain("Merge-role");
        conflict.Message.ShouldContain("docs/release-gates.md");
        conflict.Message.ShouldContain("--expected-source-sha " + request.ExpectedSourceSha);
        conflict.Message.ShouldContain("AlreadyPresent");
        conflict.Message.ShouldContain(request.ExpectedSourceSha!);
        conflict.Message.ShouldContain($"scripts/antiphon delegate land {task.Id:D}");
        conflict.Message.ShouldNotContain("closes when");
        var after = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == first.RequestId);
        after.State.ShouldBe(LandRequestState.Completed);
        after.IsPending.ShouldBeFalse();
        after.LastWriterOperation.ShouldBe("terminal");
        var owner = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        owner.Status.ShouldBe(AgentTaskStatus.Succeeded);
        owner.FailureReason.ShouldBeNull();
        owner.LandRequestedAt.ShouldBeNull();
        owner.LandStartedAt.ShouldBeNull();
        var terminal = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == task.Id && e.IsLandTerminal);
        terminal.Id.ShouldBe(after.TerminalEventId!.Value);
        terminal.Type.ShouldBe(AgentTaskEventType.LandRefused);
        terminal.Detail.ShouldContain("land_needs_merge_role");
        terminal.LandingOperationId.ShouldBe(refused.Id);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBeGreaterThan(events);
        queue.PendingCount.ShouldBe(0);
    }

    /// <summary>
    /// CARD-2630 V-2: admission-resume clears the finished attempt's LandStartedAt, so the sweep
    /// queues the resumed request without claiming a server restart interrupted it.
    /// </summary>
    [Test]
    public async Task C2630_ResumeClearsStartSoSweepClaimsNoRestart()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync(); await using var db = CreateContext(schema);
        var clock = Frozen(DateTime.UtcNow); var queue = new AgentTaskLandQueue(); var land = CreateLand(db, queue, clock);
        var task = await SeedSucceededWorktreeAsync(db); var accepted = await land.RequestAsync(task.Id, Approve(), CancellationToken.None);
        queue.Release(task.Id);
        var t0 = clock.GetUtcNow().UtcDateTime;
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
        request.State = LandRequestState.NeedsResolution;
        request.Attempt = 1;
        request.StartedAt = t0;
        task.Status = AgentTaskStatus.Blocked;
        task.FailureReason = "merge conflict";
        task.LandStartedAt = t0;
        task.LandAttempt = 1;
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromMinutes(30));

        (await land.RequestAsync(task.Id, Approve(), CancellationToken.None)).Status.ShouldBe("requeued");

        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id)).LandStartedAt.ShouldBeNull();
        queue.Release(task.Id);
        await land.SweepAsync(CancellationToken.None);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("server restarted"))).ShouldBe(0);
        queue.PendingCount.ShouldBe(1);
    }

    [Test]
    [Arguments("stale")]
    [Arguments("canceled")]
    [Arguments("superseded")]
    [Arguments("needs-resolution")]
    [Arguments("mirror")]
    public async Task C467_V02_RejectStaleWorkAndExposeMirrorDrift(string state)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync(); await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue(); var clock = Frozen(DateTime.UtcNow); var land = CreateLand(db, queue, clock);
        var task = await SeedSucceededWorktreeAsync(db); var accepted = await land.RequestAsync(task.Id, Approve(), CancellationToken.None);
        queue.Release(task.Id);
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
        var token = task.ConcurrencyToken;
        if (state is "canceled" or "superseded")
        { request.IsPending = false; request.State = state == "canceled" ? LandRequestState.Canceled : LandRequestState.Superseded; await db.SaveChangesAsync(); }
        if (state == "needs-resolution")
        { request.State = LandRequestState.NeedsResolution; await db.SaveChangesAsync(); await land.SweepAsync(CancellationToken.None); queue.PendingCount.ShouldBe(0); }
        else if (state == "mirror")
        {
            task.LandAttempt = 7; await db.SaveChangesAsync();
            await CreateLandMonitor(db, clock, Options.Create(new DelegationSettings()), new MockEventBus()).SweepAsync(CancellationToken.None);
            (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id)).ReconciliationError.ShouldBe("land_request_mirror_disagreement");
        }
        else await land.RunRequestAsync(task.Id, state == "stale" ? Guid.NewGuid() : request.Id, null, CancellationToken.None);
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == task.Id)).ShouldBe(0);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBe(1);
        (await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == task.Id)).ShouldBe(0);
        task.ConcurrencyToken.ShouldBe(token);
    }
    [Test]
    public async Task request_sets_columns_writes_the_event_and_enqueues()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var clock = Frozen(new DateTime(2026, 9, 3, 12, 0, 0, DateTimeKind.Utc));
        var land = CreateLand(db, queue, clock);
        var task = await SeedSucceededWorktreeAsync(db);

        var result = await land.RequestAsync(task.Id, Approve(" /*/Antiphon.Tests.Application/*/* "), CancellationToken.None);

        result.Status.ShouldBe("queued");
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldBe(clock.GetUtcNow().UtcDateTime);
        stored.LandVerifyFilter.ShouldBe("/*/Antiphon.Tests.Application/*/*");
        stored.LandStartedAt.ShouldBeNull();
        stored.LandAttempt.ShouldBe(0);
        queue.IsActive(task.Id).ShouldBeTrue();
        queue.PendingCount.ShouldBe(1);
        queue.TryDequeue(out var request).ShouldBeTrue();
        request.TaskId.ShouldBe(task.Id);
        request.VerifyFilter.ShouldBe(stored.LandVerifyFilter);
        var requested = await db.AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.LandRequested);
        requested.Detail.ShouldContain("/*/Antiphon.Tests.Application/*/*");
    }

    [Test]
    public async Task a_second_request_while_active_is_409_naming_running_and_the_requested_time()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var clock = Frozen(new DateTime(2026, 9, 3, 12, 30, 0, DateTimeKind.Utc));
        var land = CreateLand(db, queue, clock);
        var task = await SeedSucceededWorktreeAsync(db);

        await land.RequestAsync(task.Id, Approve(), CancellationToken.None);

        var error = await Should.ThrowAsync<ConflictException>(
            () => land.RequestAsync(task.Id, Approve(), CancellationToken.None));
        error.Message.ShouldContain("running");
        error.Message.ShouldContain(clock.GetUtcNow().UtcDateTime.ToString("u"));
        error.Message.ShouldContain("queued");
        (await db.AgentTaskEvents.CountAsync(e =>
            e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.LandRequested)).ShouldBe(1);
    }

    [Test]
    public async Task C467_V01_AcceptRequeueSerializeRequest()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var clock = Frozen(new DateTime(2026, 9, 3, 13, 0, 0, DateTimeKind.Utc));
        var land = CreateLand(db, queue, clock);
        var previous = new DateTime(2026, 9, 3, 1, 3, 21, DateTimeKind.Utc);
        var task = await SeedSucceededWorktreeAsync(db, requestedAt: previous, attempt: 2);

        var result = await land.RequestAsync(task.Id, new LandAgentTaskRequest(), CancellationToken.None);

        result.Status.ShouldBe("requeued");
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldBe(previous);
        stored.LandAttempt.ShouldBe(2);
        stored.LandStartedAt.ShouldBeNull();
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == result.RequestId);
        request.RequestedAt.ShouldBe(previous);
        request.Attempt.ShouldBe(2);
        queue.Release(task.Id);
        clock.Advance(TimeSpan.FromHours(1));
        var again = await land.RequestAsync(task.Id, new LandAgentTaskRequest(), CancellationToken.None);
        again.RequestId.ShouldBe(result.RequestId);
        (await db.AgentTaskLandRequests.CountAsync(r => r.TaskId == task.Id)).ShouldBe(1);
        queue.IsActive(task.Id).ShouldBeTrue();
        queue.Release(task.Id);
        var conflict = await Should.ThrowAsync<ConflictException>(
            () => land.RequestAsync(task.Id, new LandAgentTaskRequest("updated-filter"), CancellationToken.None));
        conflict.Code.ShouldBe("land_request_identity_conflict");
        (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == result.RequestId)).VerifyFilter.ShouldBeNull();
        queue.IsActive(task.Id).ShouldBeFalse();
    }

    [Test]
    public async Task a_request_after_landed_queues_again_and_resets_the_attempt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue, Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db, attempt: 1);
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Landed,
            Detail = "landed",
            At = DateTime.UtcNow.AddMinutes(-1),
        });
        await db.SaveChangesAsync();

        var result = await land.RequestAsync(task.Id, Approve(), CancellationToken.None);

        result.Status.ShouldBe("queued");
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldNotBeNull();
        stored.LandAttempt.ShouldBe(0);
        queue.IsActive(task.Id).ShouldBeTrue();
    }

    [Test]
    public void try_enqueue_twice_returns_false_the_second_time()
    {
        var queue = new AgentTaskLandQueue();
        var id = Guid.NewGuid();
        queue.TryEnqueue(id, null).ShouldBeTrue();
        queue.TryEnqueue(id, "later").ShouldBeFalse();
        queue.PendingCount.ShouldBe(1);
        queue.IsActive(id).ShouldBeTrue();
        queue.Release(id);
        queue.IsActive(id).ShouldBeFalse();
        queue.TryEnqueue(id, null).ShouldBeTrue();
    }

    [Test]
    public async Task run_async_with_a_null_column_is_a_noop()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);

        var result = await land.RunAsync(task.Id, null, CancellationToken.None);

        result.ShouldBe(LandRunResult.Complete);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldBeNull();
        stored.LandAttempt.ShouldBe(0);
        stored.Status.ShouldBe(AgentTaskStatus.Succeeded);
    }

    [Test]
    public async Task fail_async_writes_land_failed_and_clears_the_pending_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db, requestedAt: DateTime.UtcNow, attempt: 1);

        await land.FailAsync(task.Id, new InvalidOperationException("git launch failed"), CancellationToken.None);

        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldBeNull();
        stored.LandStartedAt.ShouldBeNull();
        stored.LandAttempt.ShouldBe(1);
        var refused = await db.AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.LandRefused);
        refused.Detail.ShouldStartWith("land unconfirmed: landing_unexpected_exception; diagnostic=");
        refused.Detail.ShouldNotContain("git launch failed");
        (await db.AgentTaskEvents.CountAsync(e =>
            e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning)).ShouldBe(1);
    }

    private static async Task<AgentTask> SeedSucceededWorktreeAsync(
        AppDbContext db, DateTime? requestedAt = null, int attempt = 0)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "land request task",
            Goal = "Land me.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = "C:/tmp/land-request",
            RepoPath = "C:/tmp/land-request",
            WorktreePath = "C:/tmp/land-request-tree",
            WorktreeBranch = $"feat/card-task-{DelegationReportFormatter.Short(id)}",
            Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            LandRequestedAt = requestedAt,
            LandAttempt = attempt,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static AgentTaskLandService CreateLand(AppDbContext db, AgentTaskLandQueue queue, TimeProvider clock)
    {
        var manager = new WorktreeManager(
            Options.Create(new GitSettings
            {
                WorktreeBasePath = Path.GetTempPath(),
                WorktreeStaleAfterDays = 7,
                WorktreeJanitorIntervalHours = 24,
            }),
            clock,
            NullLogger<WorktreeManager>.Instance);
        var worktrees = new DelegationWorktreeService(
            manager,
            new GitService(NullLogger<GitService>.Instance),
            NullLogger<DelegationWorktreeService>.Instance,
            new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance));
        var tasks = new AgentTaskService(
            new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(new DelegationSettings { MaxTasksPerRoot = 40, MaxDepth = 5 }),
            new MockEventBus(),
            new RecordingSessionStopper(),
            clock,
            NullLogger<AgentTaskService>.Instance);
        return new AgentTaskLandService(
            new AgentTaskLandStore(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfSetBasedWriter(db),
            worktrees,
            tasks,
            queue,
            null!,
            new MockEventBus(),
            clock,
            Options.Create(new DelegationSettings()),
            NullLogger<AgentTaskLandService>.Instance,
            gitSettings: Options.Create(new GitSettings()));
    }

    private static FakeTimeProvider Frozen(DateTime utc) =>
        new(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)));

    private static LandAgentTaskRequest Approve(string? filter = null) =>
        new(filter, new string('a', 40));

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
}

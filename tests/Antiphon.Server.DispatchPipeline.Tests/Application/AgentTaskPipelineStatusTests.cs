using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0304 pipeline read model. Isolated schema so empty-stage and fleet-wide assertions do
/// not collide with other suites writing the shared Postgres container.
/// </summary>
[Category("Integration")]
[ParallelLimiter<PipelineStatusLoadLimit>]
// Above the 30s wall cap. Width-4 Linux row max was 2.81s. ceil(69/4)*120s = 2160s,
// under the 3600s chunk cap.
[Timeout(120_000)]
public partial class AgentTaskPipelineStatusTests
{
    // 30s is above the width-4 Linux row max of 2.81s (review 968eb849). The
    // 10.58s cost-file mean (730s/69) is not the basis. It raises the 15s and 20s bounds.
    private static readonly TimeSpan LoadWallCap = TimeSpan.FromSeconds(30);

    [Test]
    [Arguments(LandPublicationOutcome.Landed, false)]
    [Arguments(LandPublicationOutcome.Landed, true)]
    [Arguments(LandPublicationOutcome.AlreadyPresent, false)]
    [Arguments(LandPublicationOutcome.AlreadyPresent, true)]
    [Arguments(LandPublicationOutcome.Unconfirmed, false)]
    [Arguments(LandPublicationOutcome.Unconfirmed, true)]
    public async Task C448_V33_PipelineUsesLandingEvidence(LandPublicationOutcome publication, bool pending)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.InProgress, "CARD-0448");
        var source = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "landing evidence", cardId: card.Id, workspace: WorkspaceMode.Worktree, repoPath: workspace.Path,
            worktreeBranch: "source", landRequestedAt: pending ? DateTime.UtcNow : null, completedAt: DateTime.UtcNow.AddMinutes(-3));
        var waiting = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Queued,
            title: "waiting code", cardId: card.Id, workspace: WorkspaceMode.Worktree, repoPath: workspace.Path);
        var op = new AgentTaskLanding { Id = Guid.NewGuid(), TaskId = source.Id, Publication = publication,
            Phase = publication == LandPublicationOutcome.Unconfirmed ? LandPhase.PushStarted : LandPhase.CleanupStarted,
            Mode = publication == LandPublicationOutcome.Unconfirmed ? LandOperationMode.ResumePublication : LandOperationMode.CleanupRetry,
            Cleanup = LandCleanupStatus.Refused, OriginalSourceSha = new string('a', 40), VerifiedSourceSha = new string('a', 40),
            TargetBeforeSha = new string('a', 40), TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
            SourceFullRef = "refs/heads/source", RepositoryPath = workspace.Path, CommonDirectory = workspace.Path,
            WorktreePath = workspace.Path, GitDirectory = workspace.Path, SourcePinned = true, TargetPinned = true,
            VerificationSkipReason = "exact_remote_containment", VerifiedAt = DateTime.UtcNow,
            RemoteFingerprint = new string('a', 64), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        op.RecoveryRefPrefix = $"refs/antiphon/land/{source.Id:N}/{op.Id:N}";
        if (publication != LandPublicationOutcome.Unconfirmed)
        {
            op.RemoteConfirmedAt = DateTime.UtcNow;
            op.ObservedRemoteTargetSha = op.VerifiedSourceSha;
            op.ConfirmationMethod = "push-endpoint-read-fetch-ancestry";
        }
        db.AgentTaskLandings.Add(op);
        await db.SaveChangesAsync();
        source.ActiveLandingId = op.Id;
        db.AgentTaskEvents.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = source.Id,
            Type = pending ? AgentTaskEventType.Landed : AgentTaskEventType.LandRequested,
            Detail = pending ? "landed pushed cleanup complete" : "landing still running", At = DateTime.UtcNow });
        await db.SaveChangesAsync();
        new AgentTaskLandingState().HasPublication(op).ShouldBe(publication != LandPublicationOutcome.Unconfirmed);
        var row = (await CreateService(db).GetAsync(CancellationToken.None)).Stages.Single(s => s.Role == AgentTaskRole.Code)
            .Queued.Single(t => t.TaskId == waiting.Id);
        row.QueueReason.ShouldBe(pending ? AgentTaskPipelineStatusService.QueueReasonSiblingLandInFlight
            : AgentTaskPipelineStatusService.QueueReasonAwaitingDispatch);
        row.HeldBy.Count.ShouldBe(pending ? 1 : 0);
        LandingEvidenceDto.From(op).Publication.ShouldBe(publication);
        LandingEvidenceDto.From(op).Cleanup.ShouldBe(LandCleanupStatus.Refused);
        card.Status.ShouldBe(CardStatus.InProgress);
    }

    [Test]
    public async Task empty_fleet_returns_every_visible_stage_and_omits_check()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var pipeline = CreateService(db);

        var dto = await pipeline.GetAsync(CancellationToken.None);

        dto.RecommendationsAreAdvisory.ShouldBeTrue();
        dto.MaxConcurrentTasks.ShouldBe(2);
        dto.InFlightAgainstCap.ShouldBe(0);
        dto.InvestigateBacklog.Total.ShouldBe(0);
        dto.InvestigateBacklog.Items.ShouldBeEmpty();
        dto.Stages.Select(s => s.Role).ShouldBe([
            AgentTaskRole.Custom, AgentTaskRole.Plan, AgentTaskRole.Code, AgentTaskRole.Review,
            AgentTaskRole.Debug, AgentTaskRole.Coverage, AgentTaskRole.Docs, AgentTaskRole.Commit,
            AgentTaskRole.Test, AgentTaskRole.Deploy, AgentTaskRole.Merge,
            AgentTaskRole.Investigate, AgentTaskRole.TestDesign, AgentTaskRole.Mutation,
        ]);
        dto.Stages.ShouldNotContain(s => s.Role == AgentTaskRole.Check);
        dto.Stages.ShouldNotContain(s => s.Role == AgentTaskRole.Distill);
        dto.Stages.ShouldNotContain(s => s.Role == AgentTaskRole.Diagnose);
        foreach (var stage in dto.Stages)
        {
            stage.InFlight.ShouldBeEmpty();
            stage.Queued.ShouldBeEmpty();
            stage.Blocked.ShouldBeEmpty();
            stage.Ready.ShouldBeEmpty();
            stage.InFlightCount.ShouldBe(0);
            stage.AtOrAboveRecommendation.ShouldBeFalse();
            stage.RoutingPin.ShouldBeNull();
        }
    }

    [Test]
    public async Task shipped_limits_match_role_policy_and_custom_is_unbounded()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var pipeline = CreateService(db);

        var dto = await pipeline.GetAsync(CancellationToken.None);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Plan).RecommendedInFlight.ShouldBe(1);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Code).RecommendedInFlight.ShouldBe(2);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Review).RecommendedInFlight.ShouldBe(2);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Investigate).RecommendedInFlight.ShouldBe(1);
        dto.Stages.Single(s => s.Role == AgentTaskRole.TestDesign).RecommendedInFlight.ShouldBe(1);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Mutation).RecommendedInFlight.ShouldBe(1);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Custom).RecommendedInFlight.ShouldBeNull();
    }

    [Test]
    public async Task a_configured_limit_and_absent_limit_are_reflected()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var settings = new DelegationSettings();
        settings.RolePolicy["Code"].RecommendedInFlight = 4;
        settings.RolePolicy["Plan"].RecommendedInFlight = null;
        var pipeline = CreateService(db, settings);

        var dto = await pipeline.GetAsync(CancellationToken.None);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Code).RecommendedInFlight.ShouldBe(4);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Plan).RecommendedInFlight.ShouldBeNull();
    }

    [Test]
    public async Task working_and_dispatched_are_in_flight_and_blocked_is_separate()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var dispatchedAt = DateTime.UtcNow.AddMinutes(-10);
        var working = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Working,
            dispatchedAt: dispatchedAt, createdAt: dispatchedAt.AddMinutes(-2), title: "working code");
        var dispatched = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Dispatched,
            dispatchedAt: dispatchedAt.AddMinutes(1), createdAt: dispatchedAt.AddMinutes(-1),
            title: "dispatched code");
        var blocked = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Blocked,
            title: "blocked code");
        var check = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Check, AgentTaskStatus.Working,
            dispatchedAt: dispatchedAt, title: "check");

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        var code = dto.Stages.Single(s => s.Role == AgentTaskRole.Code);
        code.InFlight.Select(t => t.TaskId).ShouldBe([working.Id, dispatched.Id], ignoreOrder: false);
        code.InFlightCount.ShouldBe(2);
        code.AtOrAboveRecommendation.ShouldBeTrue();
        code.Blocked.Select(t => t.TaskId).ShouldBe([blocked.Id]);
        code.InFlight.ShouldNotContain(t => t.TaskId == blocked.Id);
        dto.Stages.SelectMany(s => s.InFlight).ShouldNotContain(t => t.TaskId == check.Id);
        foreach (var row in code.InFlight)
            row.LastActivityAt.ShouldBe(row.DispatchedAt!.Value);
    }

    [Test]
    public async Task last_activity_uses_transcript_after_dispatch_and_falls_back_otherwise()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var dispatchedAt = DateTime.UtcNow.AddMinutes(-30);
        var sessionId = Guid.NewGuid();
        await SeedSessionAsync(db, sessionId, workspace.Path);
        var task = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Debug, AgentTaskStatus.Working,
            dispatchedAt: dispatchedAt, sessionId: sessionId, title: "debug");
        // Npgsql timestamptz stores microseconds; DateTime has 100 ns ticks. Seed at the stored
        // precision so LastActivityAt compares equal instead of 200 ns off (CARD-0336).
        var tooEarly = Truncate(dispatchedAt.AddMinutes(-5))!.Value;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = 1,
            Kind = "assistant",
            Timestamp = tooEarly,
            CreatedAt = tooEarly,
        });
        var later = Truncate(dispatchedAt.AddMinutes(12))!.Value;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = 2,
            Kind = "assistant",
            Timestamp = later,
            CreatedAt = Truncate(later.AddSeconds(1))!.Value,
        });
        await db.SaveChangesAsync();

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        var row = dto.Stages.Single(s => s.Role == AgentTaskRole.Debug).InFlight.Single(t => t.TaskId == task.Id);
        row.LastActivityAt.ShouldBe(later);

        var silentId = Guid.NewGuid();
        await SeedSessionAsync(db, silentId, workspace.Path);
        var silent = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Debug, AgentTaskStatus.Working,
            dispatchedAt: dispatchedAt, sessionId: silentId, title: "nothing said since");
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = silentId, Sequence = 1, Kind = "assistant", Timestamp = tooEarly, CreatedAt = tooEarly,
        });
        await db.SaveChangesAsync();
        row = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Debug).InFlight.Single(t => t.TaskId == silent.Id);
        row.LastActivityAt.ShouldBe(row.DispatchedAt!.Value, "an entry from before the dispatch is no activity");
    }

    [Test]
    public async Task queued_work_is_awaiting_dispatch_unless_a_live_lease_holds_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var heldDir = new TempWorkspace();
        using var freeDir = new TempWorkspace();
        var holder = await SeedTaskAsync(db, heldDir.Path, AgentTaskRole.Docs, AgentTaskStatus.Working,
            dispatchedAt: DateTime.UtcNow.AddMinutes(-2), title: "the holder",
            workspace: WorkspaceMode.Shared, repoPath: heldDir.Path);
        var waiting = await SeedTaskAsync(db, heldDir.Path, AgentTaskRole.Docs, AgentTaskStatus.Queued,
            title: "waiting", workspace: WorkspaceMode.Shared, repoPath: heldDir.Path,
            createdAt: DateTime.UtcNow.AddMinutes(-1));
        var ordinary = await SeedTaskAsync(db, freeDir.Path, AgentTaskRole.Docs, AgentTaskStatus.Queued,
            title: "ordinary", workspace: WorkspaceMode.Shared, repoPath: freeDir.Path);
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = ordinary.Id,
            Type = AgentTaskEventType.Held,
            Detail = "historical hold that has released",
            At = DateTime.UtcNow.AddHours(-1),
        });
        await db.SaveChangesAsync();

        var docs = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Docs);
        var heldRow = docs.Queued.Single(t => t.TaskId == waiting.Id);
        heldRow.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonSharedCheckoutLease);
        heldRow.HeldBy.Select(h => h.TaskId).ShouldBe([holder.Id]);
        var ordinaryRow = docs.Queued.Single(t => t.TaskId == ordinary.Id);
        ordinaryRow.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonAwaitingDispatch);
        ordinaryRow.HeldBy.ShouldBeEmpty();
    }

    [Test]
    public async Task queued_work_is_concurrency_cap_when_in_flight_fills_the_cap()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var flyingDir = new TempWorkspace();
        using var queuedDir = new TempWorkspace();
        var flying = await SeedTaskAsync(db, flyingDir.Path, AgentTaskRole.Code, AgentTaskStatus.Working,
            dispatchedAt: DateTime.UtcNow.AddMinutes(-2), title: "own flying",
            workspace: WorkspaceMode.Shared, repoPath: flyingDir.Path);
        var waiting = await SeedTaskAsync(db, queuedDir.Path, AgentTaskRole.Docs, AgentTaskStatus.Queued,
            title: "own waiting", workspace: WorkspaceMode.Shared, repoPath: queuedDir.Path);

        var settings = new DelegationSettings { MaxConcurrentTasks = 1 };
        var dto = await CreateService(db, settings).GetAsync(CancellationToken.None);

        dto.MaxConcurrentTasks.ShouldBe(1);
        dto.InFlightAgainstCap.ShouldBe(1);
        dto.Stages.SelectMany(s => s.InFlight).ShouldContain(t => t.TaskId == flying.Id);
        var row = dto.Stages.SelectMany(s => s.Queued).Single(t => t.TaskId == waiting.Id);
        row.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonConcurrencyCap);
        row.HeldBy.ShouldBeEmpty();
    }

    [Test]
    public async Task a_lease_hold_outranks_the_concurrency_cap()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var heldDir = new TempWorkspace();
        var holder = await SeedTaskAsync(db, heldDir.Path, AgentTaskRole.Code, AgentTaskStatus.Working,
            dispatchedAt: DateTime.UtcNow.AddMinutes(-2), title: "own holder",
            workspace: WorkspaceMode.Shared, repoPath: heldDir.Path);
        var waiting = await SeedTaskAsync(db, heldDir.Path, AgentTaskRole.Docs, AgentTaskStatus.Queued,
            title: "own waiting on lease", workspace: WorkspaceMode.Shared, repoPath: heldDir.Path);

        var settings = new DelegationSettings { MaxConcurrentTasks = 1 };
        var dto = await CreateService(db, settings).GetAsync(CancellationToken.None);

        dto.InFlightAgainstCap.ShouldBe(1);
        var row = dto.Stages.SelectMany(s => s.Queued).Single(t => t.TaskId == waiting.Id);
        row.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonSharedCheckoutLease);
        row.HeldBy.Select(h => h.TaskId).ShouldBe([holder.Id]);
    }

    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    public async Task a_specialist_role_working_task_does_not_count_against_the_cap(AgentTaskRole role)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var checkDir = new TempWorkspace();
        using var queuedDir = new TempWorkspace();
        var check = await SeedTaskAsync(db, checkDir.Path, role, AgentTaskStatus.Working,
            dispatchedAt: DateTime.UtcNow.AddMinutes(-2), title: "own check",
            workspace: WorkspaceMode.Shared, repoPath: checkDir.Path);
        var waiting = await SeedTaskAsync(db, queuedDir.Path, AgentTaskRole.Docs, AgentTaskStatus.Queued,
            title: "own waiting beside a check", workspace: WorkspaceMode.Shared,
            repoPath: queuedDir.Path);

        var settings = new DelegationSettings { MaxConcurrentTasks = 1 };
        var dto = await CreateService(db, settings).GetAsync(CancellationToken.None);

        dto.InFlightAgainstCap.ShouldBe(0);
        dto.Stages.SelectMany(s => s.InFlight).ShouldNotContain(t => t.TaskId == check.Id);
        var row = dto.Stages.SelectMany(s => s.Queued).Single(t => t.TaskId == waiting.Id);
        row.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonAwaitingDispatch);
    }

    [Test]
    public async Task a_ready_plan_appears_on_the_code_stage()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.Review, "CARD-9304");
        var completedAt = DateTime.UtcNow.AddMinutes(-8);
        var plan = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan CARD-9304", cardId: card.Id, completedAt: completedAt,
            createdAt: completedAt.AddMinutes(-20),
            deliverablePath: "docs/superpowers/plans/2026-09-01-card-9304.md");

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        var ready = dto.Stages.Single(s => s.Role == AgentTaskRole.Code).Ready.ShouldHaveSingleItem();
        ready.Card.Identifier.ShouldBe("CARD-9304");
        ready.SourcePlanTaskId.ShouldBe(plan.Id);
        ready.SourceRole.ShouldBe(AgentTaskRole.Plan);
        ready.Handoff.ShouldBeNull();
        ready.ReadySince.ShouldBe(completedAt, TimeSpan.FromMilliseconds(1));
        ready.DeliverablePath.ShouldBe("docs/superpowers/plans/2026-09-01-card-9304.md");
        dto.Stages.Where(s => s.Role != AgentTaskRole.Code).ShouldAllBe(s => s.Ready.Count == 0);
        ready.RoutingPin.ShouldBeNull();
    }

    [Test]
    public async Task an_investigate_settled_next_plan_is_ready_on_plan()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.InProgress, "CARD-0146");
        var completedAt = DateTime.UtcNow.AddMinutes(-8);
        var investigate = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Investigate,
            AgentTaskStatus.Succeeded, title: "investigate CARD-0146", cardId: card.Id,
            completedAt: completedAt, createdAt: completedAt.AddMinutes(-20),
            deliverablePath: "docs/investigations/2026-09-05-card-0146.md",
            nextStage: PipelineHandoffKind.Plan,
            nextHandoff: "root cause confirmed - fix belongs in the probe");

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        var ready = dto.Stages.Single(s => s.Role == AgentTaskRole.Plan).Ready.ShouldHaveSingleItem();
        ready.SourcePlanTaskId.ShouldBe(investigate.Id);
        ready.SourceRole.ShouldBe(AgentTaskRole.Investigate);
        ready.Handoff.ShouldBe("root cause confirmed - fix belongs in the probe");
        ready.DeliverablePath.ShouldBe("docs/investigations/2026-09-05-card-0146.md");
        dto.Stages.Single(s => s.Role == AgentTaskRole.Code).Ready.ShouldBeEmpty();
    }

    [Test]
    public async Task a_plan_settled_next_test_design_is_ready_on_test_design_not_code()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.Review, "CARD-0146");
        var completedAt = DateTime.UtcNow.AddMinutes(-8);
        var plan = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan CARD-0146", cardId: card.Id, completedAt: completedAt,
            createdAt: completedAt.AddMinutes(-20),
            deliverablePath: "docs/superpowers/plans/2026-09-03-card-0146-stage-pipeline-handoff-plan.md",
            nextStage: PipelineHandoffKind.TestDesign,
            nextHandoff: "hard card - verification section is a separate dispatch");

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        var ready = dto.Stages.Single(s => s.Role == AgentTaskRole.TestDesign).Ready.ShouldHaveSingleItem();
        ready.SourcePlanTaskId.ShouldBe(plan.Id);
        ready.SourceRole.ShouldBe(AgentTaskRole.Plan);
        ready.Handoff.ShouldBe("hard card - verification section is a separate dispatch");
        dto.Stages.Single(s => s.Role == AgentTaskRole.Code).Ready.ShouldBeEmpty(
            "NextStage=TestDesign suppresses the legacy Plan→Code artifact bridge");
    }

    [Test]
    public async Task a_plan_settled_next_code_is_ready_on_code()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.Review, "CARD-0146");
        var completedAt = DateTime.UtcNow.AddMinutes(-8);
        var plan = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan CARD-0146 easy fold", cardId: card.Id, completedAt: completedAt,
            createdAt: completedAt.AddMinutes(-20),
            deliverablePath: "docs/superpowers/plans/2026-09-03-card-0146.md",
            nextStage: PipelineHandoffKind.Code,
            nextHandoff: "verification section is in the plan; build it");

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        var ready = dto.Stages.Single(s => s.Role == AgentTaskRole.Code).Ready.ShouldHaveSingleItem();
        ready.SourcePlanTaskId.ShouldBe(plan.Id);
        ready.SourceRole.ShouldBe(AgentTaskRole.Plan);
        ready.Handoff.ShouldBe("verification section is in the plan; build it");
        dto.Stages.Single(s => s.Role == AgentTaskRole.TestDesign).Ready.ShouldBeEmpty();
    }

    [Test]
    [Arguments(PipelineHandoffKind.Land)]
    [Arguments(PipelineHandoffKind.Decide)]
    [Arguments(PipelineHandoffKind.None)]
    public async Task next_land_decide_none_yield_no_ready_even_with_a_plan_doc(PipelineHandoffKind next)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.Review, "CARD-0146");
        var completedAt = DateTime.UtcNow.AddMinutes(-8);
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan CARD-0146", cardId: card.Id, completedAt: completedAt,
            createdAt: completedAt.AddMinutes(-20),
            deliverablePath: "docs/superpowers/plans/2026-09-03-card-0146.md",
            nextStage: next, nextHandoff: "not a stage dispatch");

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        dto.Stages.SelectMany(s => s.Ready).ShouldBeEmpty();
    }

    [Test]
    public async Task a_newer_open_task_in_the_target_role_consumes_readiness()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.InProgress, "CARD-0146");
        var completedAt = DateTime.UtcNow.AddMinutes(-8);
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Investigate, AgentTaskStatus.Succeeded,
            title: "investigate CARD-0146", cardId: card.Id, completedAt: completedAt,
            createdAt: completedAt.AddMinutes(-20),
            deliverablePath: "docs/investigations/2026-09-05-card-0146.md",
            nextStage: PipelineHandoffKind.Plan, nextHandoff: "root cause confirmed");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Queued,
            title: "plan already queued", cardId: card.Id, createdAt: completedAt.AddMinutes(1));

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Plan).Ready.ShouldBeEmpty();
        dto.Stages.SelectMany(s => s.Ready).ShouldBeEmpty();
    }

    [Test]
    public async Task a_ready_row_carries_the_card_code_pin_when_one_is_set()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.Review, "CARD-0305");
        var completedAt = DateTime.UtcNow.AddMinutes(-8);
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan CARD-0305", cardId: card.Id, completedAt: completedAt,
            createdAt: completedAt.AddMinutes(-20),
            deliverablePath: "docs/superpowers/plans/2026-09-01-card-0305.md");
        db.RoutingPins.Add(new RoutingPin
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            Role = AgentTaskRole.Code,
            Provenance = RoutingPinProvenance.Human,
            Strength = RoutingPinStrength.Required,
            AgentKind = AgentKind.Grok,
            Reason = "operator: execute CARD-0305 on Grok",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var ready = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Code).Ready.ShouldHaveSingleItem();
        var pin = ready.RoutingPin.ShouldNotBeNull();
        pin.CardIdentifier.ShouldBe("CARD-0305");
        pin.AgentKind.ShouldBe(AgentKind.Grok);
        pin.Provenance.ShouldBe(RoutingPinProvenance.Human);
    }

    [Test]
    public async Task a_dated_pin_is_the_queued_reason_when_nothing_else_holds_the_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.InProgress, "CARD-0301");
        var task = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Queued,
            title: "dated plan", cardId: card.Id);
        db.RoutingPins.Add(new RoutingPin
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            Role = AgentTaskRole.Plan,
            Provenance = RoutingPinProvenance.Human,
            Strength = RoutingPinStrength.Required,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Frontier,
            NotBefore = DateTime.UtcNow.AddHours(6),
            Reason = "operator: plan on fable after the weekly cap",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var plan = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Plan);
        plan.Queued.Single(t => t.TaskId == task.Id).QueueReason
            .ShouldBe(AgentTaskPipelineStatusService.QueueReasonRoutingPinNotBefore);
        plan.RoutingPin.ShouldBeNull("the dated pin is on the card, not stage-wide");
    }

    [Test]
    public async Task later_or_open_code_and_a_canceled_never_dispatched_code_are_classified()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var readyCard = await SeedCardAsync(db, CardStatus.Review, "CARD-9401");
        var openCard = await SeedCardAsync(db, CardStatus.InProgress, "CARD-9402");
        var laterCard = await SeedCardAsync(db, CardStatus.Review, "CARD-9403");
        var planDone = DateTime.UtcNow.AddHours(-2);

        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "ready plan", cardId: readyCard.Id, completedAt: planDone,
            createdAt: planDone.AddHours(-1),
            deliverablePath: "docs/superpowers/plans/ready.md");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Canceled,
            title: "never dispatched", cardId: readyCard.Id, createdAt: planDone.AddMinutes(1));

        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "open plan", cardId: openCard.Id, completedAt: planDone,
            createdAt: planDone.AddHours(-1),
            deliverablePath: "docs/superpowers/plans/open.md");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Queued,
            title: "open code", cardId: openCard.Id, createdAt: planDone.AddMinutes(2));

        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "later plan", cardId: laterCard.Id, completedAt: planDone,
            createdAt: planDone.AddHours(-1),
            deliverablePath: "docs/superpowers/plans/later.md");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Succeeded,
            title: "later code", cardId: laterCard.Id, createdAt: planDone.AddMinutes(3),
            dispatchedAt: planDone.AddMinutes(4), completedAt: planDone.AddMinutes(30));

        var ready = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Code).Ready;
        ready.Select(r => r.Card.Identifier).ShouldBe(["CARD-9401"]);
    }

    [Test]
    public async Task non_success_latest_plan_wrong_deliverable_and_card_state_suppress_ready()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var failed = await SeedCardAsync(db, CardStatus.Review, "CARD-9501");
        var missing = await SeedCardAsync(db, CardStatus.Review, "CARD-9502");
        var wrong = await SeedCardAsync(db, CardStatus.Review, "CARD-9503");
        var terminal = await SeedCardAsync(db, CardStatus.Done, "CARD-9504");
        var decision = await SeedCardAsync(db, CardStatus.NeedsDecision, "CARD-9505");
        var archived = await SeedCardAsync(db, CardStatus.Review, "CARD-9506", archived: true);
        var done = DateTime.UtcNow.AddHours(-1);

        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Failed,
            title: "failed plan", cardId: failed.Id, completedAt: done, createdAt: done.AddHours(-1),
            deliverablePath: "docs/superpowers/plans/failed.md");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "missing path", cardId: missing.Id, completedAt: done, createdAt: done.AddHours(-1));
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "wrong path", cardId: wrong.Id, completedAt: done, createdAt: done.AddHours(-1),
            deliverablePath: "docs/other.md");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "done card", cardId: terminal.Id, completedAt: done, createdAt: done.AddHours(-1),
            deliverablePath: "docs/superpowers/plans/done.md");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "decision card", cardId: decision.Id, completedAt: done, createdAt: done.AddHours(-1),
            deliverablePath: "docs/superpowers/plans/decision.md");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "archived card", cardId: archived.Id, completedAt: done, createdAt: done.AddHours(-1),
            deliverablePath: "docs/superpowers/plans/archived.md");

        (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Code).Ready.ShouldBeEmpty();
    }

    [Test]
    public async Task collections_sort_by_created_then_id_and_ready_by_card_priority()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var t0 = DateTime.UtcNow.AddHours(-3);
        var older = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Review, AgentTaskStatus.Working,
            dispatchedAt: t0, createdAt: t0, title: "older");
        var newer = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Review, AgentTaskStatus.Working,
            dispatchedAt: t0.AddHours(1), createdAt: t0.AddHours(1), title: "newer");
        var cardB = await SeedCardAsync(db, CardStatus.Review, "CARD-9602");
        var cardA = await SeedCardAsync(db, CardStatus.Review, "CARD-9601");
        cardB.Importance = CardImportance.Critical;
        cardA.Importance = CardImportance.Low;
        await db.SaveChangesAsync();
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan b", cardId: cardB.Id, completedAt: t0.AddMinutes(10), createdAt: t0,
            deliverablePath: "docs/superpowers/plans/b.md");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan a", cardId: cardA.Id, completedAt: t0.AddMinutes(10), createdAt: t0.AddMinutes(1),
            deliverablePath: "docs/superpowers/plans/a.md");

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Review).InFlight.Select(t => t.TaskId)
            .ShouldBe([older.Id, newer.Id]);
        dto.Stages.Single(s => s.Role == AgentTaskRole.Code).Ready.Select(r => r.Card.Identifier)
            .ShouldBe(["CARD-9602", "CARD-9601"]);
    }

    [Test]
    public async Task rows_carry_agent_kind_model_level_and_workspace()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var flying = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Working,
            title: "grok execute", dispatchedAt: DateTime.UtcNow.AddMinutes(-4),
            agentKind: AgentKind.Grok, modelLevel: AgentModelLevel.Frontier,
            workspace: WorkspaceMode.Worktree);
        var waiting = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Docs, AgentTaskStatus.Queued,
            title: "codex docs", agentKind: AgentKind.Codex, modelLevel: AgentModelLevel.High,
            workspace: WorkspaceMode.Shared, repoPath: workspace.Path);
        var blocked = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Deploy, AgentTaskStatus.Blocked,
            title: "claude deploy", agentKind: AgentKind.ClaudeCode, modelLevel: AgentModelLevel.Medium);

        var dto = await CreateService(db).GetAsync(CancellationToken.None);
        var inFlight = dto.Stages.Single(s => s.Role == AgentTaskRole.Code).InFlight
            .Single(t => t.TaskId == flying.Id);
        inFlight.AgentKind.ShouldBe(AgentKind.Grok);
        inFlight.ModelLevel.ShouldBe(AgentModelLevel.Frontier);
        inFlight.Workspace.ShouldBe(WorkspaceMode.Worktree);

        var queued = dto.Stages.Single(s => s.Role == AgentTaskRole.Docs).Queued
            .Single(t => t.TaskId == waiting.Id);
        queued.AgentKind.ShouldBe(AgentKind.Codex);
        queued.ModelLevel.ShouldBe(AgentModelLevel.High);
        queued.Workspace.ShouldBe(WorkspaceMode.Shared);

        var blockedRow = dto.Stages.Single(s => s.Role == AgentTaskRole.Deploy).Blocked
            .Single(t => t.TaskId == blocked.Id);
        blockedRow.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        blockedRow.ModelLevel.ShouldBe(AgentModelLevel.Medium);
    }

    [Test]
    public async Task a_sibling_land_in_flight_is_the_queued_reason_after_the_lease()
    {
        // CARD-0331: the dispatcher holds on AgentTasks.LandRequestedAt, not the latest
        // LandRequested / Landed / LandRefused event. The projection matches that column.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.InProgress, "CARD-0301");
        var sibling = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan sibling landing", cardId: card.Id, workspace: WorkspaceMode.Worktree,
            repoPath: workspace.Path, worktreeBranch: "card-0301-plan",
            landRequestedAt: DateTime.UtcNow.AddMinutes(-2), completedAt: DateTime.UtcNow.AddMinutes(-5));
        var waiting = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Queued,
            title: "execute behind land", cardId: card.Id, workspace: WorkspaceMode.Worktree,
            repoPath: workspace.Path);
        db.RoutingPins.Add(new RoutingPin
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            Role = AgentTaskRole.Code,
            Provenance = RoutingPinProvenance.Human,
            Strength = RoutingPinStrength.Required,
            AgentKind = AgentKind.Grok,
            NotBefore = DateTime.UtcNow.AddHours(6),
            Reason = "dated pin must lose to sibling land",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var code = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Code);
        var row = code.Queued.Single(t => t.TaskId == waiting.Id);
        row.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonSiblingLandInFlight);
        row.HeldBy.Select(h => h.TaskId).ShouldBe([sibling.Id]);
        row.HeldBy.Single().Title.ShouldBe("plan sibling landing");

        sibling.LandRequestedAt = null;
        await db.SaveChangesAsync();

        var afterLand = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Code).Queued.Single(t => t.TaskId == waiting.Id);
        afterLand.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonRoutingPinNotBefore);
        afterLand.HeldBy.ShouldBeEmpty();

        using var heldDir = new TempWorkspace();
        var holder = await SeedTaskAsync(db, heldDir.Path, AgentTaskRole.Docs, AgentTaskStatus.Working,
            dispatchedAt: DateTime.UtcNow.AddMinutes(-2), title: "shared holder",
            workspace: WorkspaceMode.Shared, repoPath: heldDir.Path);
        var sharedWaiting = await SeedTaskAsync(db, heldDir.Path, AgentTaskRole.Docs, AgentTaskStatus.Queued,
            title: "shared waiting on lease", cardId: card.Id, workspace: WorkspaceMode.Shared,
            repoPath: heldDir.Path);
        sibling.LandRequestedAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var leaseRow = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Docs).Queued.Single(t => t.TaskId == sharedWaiting.Id);
        leaseRow.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonSharedCheckoutLease);
        leaseRow.HeldBy.Select(h => h.TaskId).ShouldBe([holder.Id]);
    }

    [Test]
    public async Task a_queued_test_design_reports_sibling_land_while_its_card_plan_is_landing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.InProgress, "CARD-0146");
        var sibling = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "plan sibling landing", cardId: card.Id, workspace: WorkspaceMode.Worktree,
            repoPath: workspace.Path, worktreeBranch: "card-0146-plan",
            landRequestedAt: DateTime.UtcNow.AddMinutes(-2), completedAt: DateTime.UtcNow.AddMinutes(-5));
        var waiting = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.TestDesign, AgentTaskStatus.Queued,
            title: "test-design behind land", cardId: card.Id, workspace: WorkspaceMode.Worktree,
            repoPath: workspace.Path);

        var testDesign = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.TestDesign);
        var row = testDesign.Queued.Single(t => t.TaskId == waiting.Id);
        row.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonSiblingLandInFlight);
        row.HeldBy.Select(h => h.TaskId).ShouldBe([sibling.Id]);
    }

    [Test]
    public async Task a_shared_task_never_reports_a_sibling_land()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.InProgress, "CARD-0215");
        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Plan, AgentTaskStatus.Succeeded,
            title: "landing sibling", cardId: card.Id, workspace: WorkspaceMode.Worktree,
            repoPath: workspace.Path, worktreeBranch: "card-0215-plan",
            landRequestedAt: DateTime.UtcNow.AddMinutes(-2), completedAt: DateTime.UtcNow.AddMinutes(-5));
        var shared = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Queued,
            title: "shared execute", cardId: card.Id, workspace: WorkspaceMode.Shared,
            repoPath: workspace.Path);

        var row = (await CreateService(db).GetAsync(CancellationToken.None))
            .Stages.Single(s => s.Role == AgentTaskRole.Code).Queued.Single(t => t.TaskId == shared.Id);
        row.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonAwaitingDispatch);
        row.HeldBy.ShouldBeEmpty();
    }

    [Test]
    public void verified_plan_deliverable_accepts_only_the_plans_folder()
    {
        AgentTaskPipelineStatusService.IsVerifiedPlanDeliverable(
            "docs/superpowers/plans/2026-09-01-card-0304.md").ShouldBeTrue();
        AgentTaskPipelineStatusService.IsVerifiedPlanDeliverable(
            @"docs\superpowers\plans\x.md").ShouldBeTrue();
        AgentTaskPipelineStatusService.IsVerifiedPlanDeliverable("docs/other.md").ShouldBeFalse();
        AgentTaskPipelineStatusService.IsVerifiedPlanDeliverable("docs/superpowers/plans.md").ShouldBeFalse();
        AgentTaskPipelineStatusService.IsVerifiedPlanDeliverable("docs/superpowers/plans/.md").ShouldBeFalse();
        AgentTaskPipelineStatusService.IsVerifiedPlanDeliverable(null).ShouldBeFalse();
    }

    private static AgentTaskPipelineStatusService CreateService(
        AppDbContext db, DelegationSettings? settings = null, TimeProvider? time = null,
        HostBudgetService? budgets = null, RemoteWorkspacePreparer? remotePrep = null)
    {
        var resolved = settings ?? new DelegationSettings();
        var options = Options.Create(resolved);
        return new AgentTaskPipelineStatusService(
            new AgentTaskPipelineStatusStore(db),
            options,
            new AreaMapLoader(options, NullLogger<AreaMapLoader>.Instance),
            time ?? TimeProvider.System,
            budgets,
            remotePrep);
    }

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private static DateTime? Truncate(DateTime? value) =>
        value is DateTime utc
            ? DateTime.SpecifyKind(new DateTime(utc.Ticks / 10 * 10, DateTimeKind.Utc), DateTimeKind.Utc)
            : null;

    private static async Task<AgentTask> SeedTaskAsync(
        AppDbContext db,
        string directory,
        AgentTaskRole role,
        AgentTaskStatus status,
        string title,
        DateTime? createdAt = null,
        DateTime? dispatchedAt = null,
        DateTime? completedAt = null,
        Guid? cardId = null,
        Guid? sessionId = null,
        WorkspaceMode workspace = WorkspaceMode.Shared,
        string? repoPath = null,
        string? deliverablePath = null,
        string? scope = null,
        AgentKind agentKind = AgentKind.ClaudeCode,
        AgentModelLevel modelLevel = AgentModelLevel.High,
        string? worktreeBranch = null,
        DateTime? landRequestedAt = null,
        PipelineHandoffKind? nextStage = null,
        string? nextHandoff = null)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = title,
            Goal = title,
            Role = role,
            Status = status,
            Workspace = workspace,
            WorkingDirectory = directory,
            RepoPath = repoPath,
            Scope = scope,
            CardId = cardId,
            AgentSessionId = sessionId,
            AgentKind = agentKind,
            ModelLevel = modelLevel,
            WorktreeBranch = worktreeBranch,
            LandRequestedAt = Truncate(landRequestedAt),
            AgentName = status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working ? "delegate" : null,
            DispatchedAt = Truncate(dispatchedAt),
            CompletedAt = Truncate(completedAt),
            DeliverablePath = deliverablePath,
            NextStage = nextStage,
            NextHandoff = nextHandoff,
            CreatedAt = Truncate(createdAt ?? now)!.Value,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static async Task SeedSessionAsync(AppDbContext db, Guid sessionId, string cwd)
    {
        var now = DateTime.UtcNow;
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = cwd,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Card> SeedCardAsync(
        AppDbContext db, CardStatus status, string identifier, bool archived = false)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"pipe-{Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/pipe.git",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = $"Pipe {identifier}",
            MaxConcurrentSessions = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = status.ToString().ToLowerInvariant(),
            Name = status.ToString(),
            ColumnOrder = 0,
            CardStatus = status,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var card = new Card
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            BoardColumnId = column.Id,
            Identifier = identifier,
            Title = $"{identifier} title",
            Description = "Pipeline test.",
            Status = status,
            ArchivedAt = archived ? now : null,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AddRange(project, board, column, card);
        await db.SaveChangesAsync();
        return card;
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-pipe").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}

/// <summary>
/// HTTP contract for <c>GET /api/agent-tasks/pipeline</c>. Shares one dedicated factory for the
/// session so fleet-wide assertions cannot see rows left by unrelated HTTP fixtures.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<AgentTaskPipelineWebAppFactory>(Shared = SharedType.PerTestSession)]
public class AgentTaskPipelineEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    private readonly AgentTaskPipelineWebAppFactory _factory;

    public AgentTaskPipelineEndpointTests(AgentTaskPipelineWebAppFactory factory) => _factory = factory;

    [Before(Test)]
    public Task ResetAsync() => _factory.ResetAsync();

    [Test]
    public async Task pipeline_route_is_literal_and_returns_the_advisory_contract()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/agent-tasks/pipeline");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var json = await response.Content.ReadAsStringAsync();
        json.ShouldContain("\"asOf\"");
        json.ShouldContain("\"recommendationsAreAdvisory\"");
        json.ShouldContain("\"maxConcurrentTasks\"");
        json.ShouldContain("\"inFlightAgainstCap\"");
        json.ShouldContain("\"stages\"");
        json.ShouldContain("\"investigateBacklog\"");
        json.ShouldContain("\"recommendedInFlight\"");
        json.ShouldContain("\"inFlightCount\"");
        json.ShouldContain("\"atOrAboveRecommendation\"");
        json.ShouldNotContain("\"AsOf\"", Case.Sensitive);

        var dto = JsonSerializer.Deserialize<AgentTaskPipelineDto>(json, Json);
        dto.ShouldNotBeNull();
        dto.RecommendationsAreAdvisory.ShouldBeTrue();
        dto.MaxConcurrentTasks.ShouldBe(2);
        dto.InFlightAgainstCap.ShouldBe(0);
        dto.InvestigateBacklog.Total.ShouldBe(0);
        dto.InvestigateBacklog.Items.ShouldBeEmpty();
        dto.Stages.Count.ShouldBe(14);
        dto.Stages.ShouldNotContain(s => s.Role == AgentTaskRole.Check);
        dto.Stages.ShouldNotContain(s => s.Role == AgentTaskRole.Distill);
        dto.Stages.ShouldNotContain(s => s.Role == AgentTaskRole.Diagnose);
        dto.Stages.ShouldContain(s => s.Role == AgentTaskRole.Plan && s.RecommendedInFlight == 1);
        dto.Stages.ShouldContain(s => s.Role == AgentTaskRole.Code && s.RecommendedInFlight == 2);
        dto.Stages.ShouldContain(s => s.Role == AgentTaskRole.Review && s.RecommendedInFlight == 2);
        foreach (var stage in dto.Stages)
        {
            stage.InFlight.ShouldBeEmpty();
            stage.Queued.ShouldBeEmpty();
            stage.Blocked.ShouldBeEmpty();
            stage.Ready.ShouldBeEmpty();
        }
    }

    [Test]
    public async Task pipeline_json_includes_agent_kind_on_a_row()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "kind row",
            Goal = "kind row",
            Role = AgentTaskRole.Docs,
            Status = AgentTaskStatus.Working,
            AgentKind = AgentKind.Grok,
            ModelLevel = AgentModelLevel.Frontier,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = @"C:\tmp\pipe-kind",
            AgentName = "kind-row",
            DispatchedAt = DateTime.UtcNow.AddMinutes(-1),
            CreatedAt = DateTime.UtcNow.AddMinutes(-2),
        });
        await db.SaveChangesAsync();

        try
        {
            using var client = _factory.CreateClient();
            var json = await client.GetStringAsync("/api/agent-tasks/pipeline");
            json.ShouldContain("\"agentKind\"");
            json.ShouldContain("\"Grok\"");
            json.ShouldContain("\"modelLevel\"");
            json.ShouldContain("\"workspace\"");
        }
        finally
        {
            using var cleanup = _factory.Services.CreateScope();
            var cleanupDb = cleanup.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await cleanupDb.AgentTasks.SingleOrDefaultAsync(task => task.Id == id);
            if (row is not null)
            {
                cleanupDb.AgentTasks.Remove(row);
                await cleanupDb.SaveChangesAsync();
            }
        }
    }

    [Test]
    public async Task existing_agent_task_routes_are_unchanged()
    {
        using var client = _factory.CreateClient();
        (await client.GetAsync("/api/agent-tasks/summary")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/api/agent-tasks")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task C557_pipeline_includes_ranked_backlog_contract()
    {
        var now = new DateTime(2026, 9, 27, 12, 0, 0, DateTimeKind.Utc);
        var projectId = Guid.NewGuid();
        var boardIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var cardIds = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToArray();
        var readyId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Projects.Add(new Project
            {
                Id = projectId, Name = "pipeline endpoint", GitRepositoryUrl = "https://example.test/pipeline.git",
                CreatedAt = now, UpdatedAt = now,
            });
            foreach (var (boardId, index) in boardIds.Select((id, i) => (id, i)))
            {
                db.Boards.Add(new Board
                {
                    Id = boardId, ProjectId = projectId, Name = $"Board {index}", CreatedAt = now, UpdatedAt = now,
                });
                db.BoardColumns.Add(new BoardColumn
                {
                    Id = Guid.NewGuid(), BoardId = boardId, StateKey = "backlog", Name = "Backlog",
                    ColumnOrder = 0, CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now,
                });
            }
            await db.SaveChangesAsync();
            var columns = await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId))
                .ToDictionaryAsync(c => c.BoardId, c => c.Id);
            for (var i = 0; i < cardIds.Length; i++)
            {
                var boardId = boardIds[i % 2];
                db.Cards.Add(new Card
                {
                    Id = cardIds[i], BoardId = boardId, BoardColumnId = columns[boardId],
                    Identifier = $"CARD-{i + 1:0000}", Title = $"Candidate {i + 1}",
                    Status = CardStatus.Backlog, Importance = i == 0 ? CardImportance.Critical : CardImportance.Normal,
                    Position = i + 1, CreatedAt = now.AddDays(-20), UpdatedAt = now,
                });
            }
            db.Cards.Add(new Card
            {
                Id = readyId, BoardId = boardIds[0], BoardColumnId = columns[boardIds[0]],
                Identifier = "CARD-9000", Title = "Ready source", Status = CardStatus.Review,
                Importance = CardImportance.High, CreatedAt = now.AddDays(-20), UpdatedAt = now,
            });
            var taskId = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, Title = "ready source", Goal = "ready source",
                Role = AgentTaskRole.Plan, Status = AgentTaskStatus.Succeeded,
                CardId = readyId, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = "/tmp/c557", CreatedAt = now.AddDays(-2),
                DispatchedAt = now.AddDays(-2), CompletedAt = now.AddDays(-1),
                NextStage = PipelineHandoffKind.Code,
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        var json = await client.GetStringAsync("/api/agent-tasks/pipeline");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("recommendationsAreAdvisory").GetBoolean().ShouldBeTrue();
        var backlog = root.GetProperty("investigateBacklog");
        backlog.GetProperty("total").GetInt32().ShouldBe(7);
        var items = backlog.GetProperty("items").EnumerateArray().ToArray();
        items.Length.ShouldBe(5);
        items.Select(item => item.GetProperty("cardId").GetGuid())
            .ShouldBe(cardIds.Take(5));
        for (var i = 0; i < items.Length; i++)
        {
            items[i].GetProperty("boardId").GetGuid().ShouldBe(boardIds[i % 2]);
            items[i].GetProperty("identifier").GetString().ShouldBe($"CARD-{i + 1:0000}");
            items[i].GetProperty("title").GetString().ShouldBe($"Candidate {i + 1}");
            items[i].GetProperty("rank").GetInt32().ShouldBe(i == 0 ? 4 : 10);
            items[i].GetProperty("position").GetInt32().ShouldBe(i + 1);
        }
        var stages = root.GetProperty("stages").EnumerateArray().ToArray();
        stages.Length.ShouldBe(14);
        var code = stages.Single(s => s.GetProperty("role").GetString() == "Code");
        code.GetProperty("ready").EnumerateArray().Single().GetProperty("rank").GetInt32().ShouldBe(7);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Cards.CountAsync(c => cardIds.Contains(c.Id))).ShouldBe(7);
            (await db.Cards.CountAsync(c => cardIds.Contains(c.Id) && c.Status == CardStatus.Backlog)).ShouldBe(7);
            db.AgentTasks.RemoveRange(db.AgentTasks.Where(t => t.CardId == readyId));
            db.Cards.RemoveRange(db.Cards.Where(c => cardIds.Contains(c.Id) || c.Id == readyId));
            await db.SaveChangesAsync();
            db.BoardColumns.RemoveRange(db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)));
            db.Boards.RemoveRange(db.Boards.Where(b => boardIds.Contains(b.Id)));
            db.Projects.RemoveRange(db.Projects.Where(p => p.Id == projectId));
            await db.SaveChangesAsync();
        }
        await _factory.ResetAsync();
        using var empty = JsonDocument.Parse(await client.GetStringAsync("/api/agent-tasks/pipeline"));
        empty.RootElement.GetProperty("investigateBacklog").GetProperty("total").GetInt32().ShouldBe(0);
        empty.RootElement.GetProperty("investigateBacklog").GetProperty("items").GetArrayLength().ShouldBe(0);
    }
}

public sealed class AgentTaskPipelineWebAppFactory : AntiphonWebAppFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var defaults = new DelegationSettings();
            var policy = defaults.RolePolicy.ToDictionary(
                p => $"Delegation:RolePolicy:{p.Key}:RecommendedInFlight",
                p => p.Value.RecommendedInFlight?.ToString(System.Globalization.CultureInfo.InvariantCulture));
            policy["Delegation:MaxOpenTasks"] = defaults.MaxOpenTasks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(configuration, policy);
        });
    }
}

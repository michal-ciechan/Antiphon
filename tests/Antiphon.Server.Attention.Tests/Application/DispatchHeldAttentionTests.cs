using Antiphon.Server.Application.Dtos;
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

/// <summary>CARD-0535 V-12: DispatchHeld attention from stored Held/HeldAged/Dispatched events.</summary>
[Category("Integration")]
public sealed class DispatchHeldAttentionTests
{
    [Test]
    public async Task a_queued_hold_past_warning_is_a_dispatch_held_warning_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var heldAt = now.AddSeconds(-301);
        var (task, cardId) = await SeedQueuedHeldAsync(schema, now, heldAt);
        var items = await ReadAsync(schema, now);
        var item = items.ShouldHaveSingleItem();
        item.Kind.ShouldBe(AttentionKind.DispatchHeld);
        ((int)item.Kind).ShouldBe(42);
        ((int)AgentTaskEventType.HeldAged).ShouldBe(37);
        item.Severity.ShouldBe(AlertSeverity.Warning);
        item.ConditionKey.ShouldBe($"dispatch-held:{task.Id:N}");
        item.SinceUtc.ShouldBe(heldAt);
        item.Actions.ShouldBe([AttentionAction.OpenDrawer]);
        item.TaskId.ShouldBe(task.Id);
        item.CardId.ShouldBe(cardId);
        item.Title.ShouldBe(task.Title);
        item.Headline.ShouldContain("Queued and held for 301s");
        item.Headline.ShouldContain(DispatchHoldDetails.ConcurrencyCap(1));
        item.Evidence.ShouldContain($"task={task.Id:N}");
        item.Evidence.ShouldContain($"heldSince={heldAt:O}");
    }

    [Test]
    public async Task past_error_threshold_is_error()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var (task, _) = await SeedQueuedHeldAsync(schema, now, now.AddSeconds(-901));
        var item = (await ReadAsync(schema, now)).ShouldHaveSingleItem();
        item.Kind.ShouldBe(AttentionKind.DispatchHeld);
        item.Severity.ShouldBe(AlertSeverity.Error);
        item.TaskId.ShouldBe(task.Id);
    }

    [Test]
    public async Task younger_than_warning_is_absent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        await SeedQueuedHeldAsync(schema, now, now.AddSeconds(-100));
        (await ReadAsync(schema, now)).ShouldBeEmpty();
    }

    [Test]
    public async Task routing_pin_held_is_absent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        await SeedQueuedHeldAsync(
            schema, now, now.AddSeconds(-2000),
            detail: $"{DispatchHoldDetails.RoutingPinPrefix} 2099-01-01T00:00:00Z; dispatch paused (wait).");
        (await ReadAsync(schema, now)).ShouldBeEmpty();
    }

    [Test]
    public async Task dispatched_task_is_absent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var (task, _) = await SeedQueuedHeldAsync(schema, now, now.AddSeconds(-2000));
        await using (var db = CreateContext(schema))
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            row.Status = AgentTaskStatus.Dispatched;
            row.DispatchedAt = now.AddSeconds(-1000);
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Dispatched,
                Detail = "dispatched", At = now.AddSeconds(-1000),
            });
            await db.SaveChangesAsync();
        }

        (await ReadAsync(schema, now)).ShouldBeEmpty();
    }

    [Test]
    public async Task requeue_stint_uses_the_new_held()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var (task, _) = await SeedQueuedHeldAsync(schema, now, now.AddSeconds(-2000));
        await using (var db = CreateContext(schema))
        {
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Dispatched,
                Detail = "prior", At = now.AddSeconds(-1000),
            });
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Held,
                Detail = DispatchHoldDetails.ConcurrencyCap(1), At = now.AddSeconds(-100),
            });
            await db.SaveChangesAsync();
        }

        (await ReadAsync(schema, now)).ShouldBeEmpty();

        var freshHeld = now.AddSeconds(-400);
        await using (var db = CreateContext(schema))
        {
            var recent = await db.AgentTaskEvents.SingleAsync(e =>
                e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Held && e.At == now.AddSeconds(-100));
            recent.At = freshHeld;
            await db.SaveChangesAsync();
        }

        var item = (await ReadAsync(schema, now)).ShouldHaveSingleItem();
        item.Severity.ShouldBe(AlertSeverity.Warning);
        item.SinceUtc.ShouldBe(freshHeld);
    }

    [Test]
    public async Task a_pinned_agent_parked_hold_is_a_dispatch_held_warning_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        const string agentName = "pool-alpha";
        var detail = DispatchHoldDetails.PinnedAgentParkedOn(
            agentName, "abcd1234", AgentTaskStatus.Blocked);
        var (task, _) = await SeedQueuedHeldAsync(schema, now, now.AddSeconds(-301), detail: detail);
        var item = (await ReadAsync(schema, now)).ShouldHaveSingleItem();
        item.Kind.ShouldBe(AttentionKind.DispatchHeld);
        item.Severity.ShouldBe(AlertSeverity.Warning);
        item.Headline.ShouldContain(agentName);
        item.ConditionKey.ShouldBe($"dispatch-held:{task.Id:N}");
    }

    [Test]
    public async Task two_reads_share_the_condition_key()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var (task, _) = await SeedQueuedHeldAsync(schema, now, now.AddSeconds(-400));
        var first = (await ReadAsync(schema, now)).ShouldHaveSingleItem().ConditionKey;
        var second = (await ReadAsync(schema, now)).ShouldHaveSingleItem().ConditionKey;
        first.ShouldBe($"dispatch-held:{task.Id:N}");
        second.ShouldBe(first);
    }

    [Test]
    public async Task C2779_healthy_verification_names_the_landing_without_asking_to_inspect()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var since = now.AddMinutes(-2);
        var detail = DispatchHoldDetails.LeaseFenced(
            DispatchHoldDetails.VerificationRunningLead + "abcd1234 " + DispatchHoldDetails.VerificationRunningMarker
            + since.ToString("O") + " (verification_window_active_or_recovery_required; "
            + DispatchHoldDetails.VerificationNoRecovery + ")");
        var (task, _) = await SeedQueuedHeldAsync(schema, now.AddMinutes(-6), now.AddSeconds(-301), detail);
        var item = (await ReadAsync(schema, now)).ShouldHaveSingleItem();
        item.TaskId.ShouldBe(task.Id);
        item.HoldClass.ShouldBe("lease");
        item.Headline.ShouldContain("Queued and held for");
        item.Headline.ShouldContain("the landing of task abcd1234");
        item.Headline.Split("the landing of task abcd1234").Length.ShouldBe(2);
        item.Headline.ShouldContain(since.ToString("O"));
        item.Headline.Contains("inspect", StringComparison.OrdinalIgnoreCase).ShouldBeFalse(item.Headline);
        item.Headline.Contains("fenced", StringComparison.OrdinalIgnoreCase).ShouldBeFalse(item.Headline);
        item.Evidence.ShouldContain("class=lease");
        item.Evidence.ShouldNotContain(nameof(ExpectationHoldClass.RepositoryVerification));
    }

    [Test]
    public async Task C2779_owner_dead_and_a_real_fence_keep_the_recorded_message()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var ownerDead = DispatchHoldDetails.LeaseFenced(
            "verification_window_active_or_recovery_required; inspect /repo/antiphon/verification-window.json");
        await SeedQueuedHeldAsync(schema, now.AddMinutes(-6), now.AddSeconds(-301), ownerDead);
        var dead = (await ReadAsync(schema, now)).ShouldHaveSingleItem();
        dead.HoldClass.ShouldBe("lease");
        dead.Headline.ShouldContain("inspect /repo/antiphon/verification-window.json");

        await using var fenced = await TestDbFixture.CreateIsolatedSchemaAsync();
        var journal = DispatchHoldDetails.LeaseFenced(
            "unfinished repository child journal under /repo/antiphon/children; run scripts/antiphon recover-repository-children");
        await SeedQueuedHeldAsync(fenced, now.AddMinutes(-6), now.AddSeconds(-301), journal);
        var fence = (await ReadAsync(fenced, now)).ShouldHaveSingleItem();
        fence.Headline.ShouldContain("unfinished repository child journal");
        fence.Headline.ShouldContain("recover-repository-children");
    }

    [Test]
    public async Task C2779_a_two_hour_verification_keeps_the_recorded_fence()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var since = now.AddHours(-2);
        var detail = DispatchHoldDetails.LeaseFenced(
            DispatchHoldDetails.VerificationRunningLead + "abcd1234 " + DispatchHoldDetails.VerificationRunningMarker
            + since.ToString("O") + " (verification_window_active_or_recovery_required; "
            + DispatchHoldDetails.VerificationNoRecovery + ")");
        await SeedQueuedHeldAsync(schema, now.AddMinutes(-6), now.AddSeconds(-301), detail);
        var item = (await ReadAsync(schema, now)).ShouldHaveSingleItem();
        item.Headline.ShouldContain("Queued and held for");
        item.Headline.ShouldContain("repository mutation lease is fenced");
        item.HoldClass.ShouldBe("lease");
    }

    [Test]
    public async Task C2779_a_short_slot_wait_fences_a_verification_past_that_limit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var since = now.AddMinutes(-70);
        var detail = DispatchHoldDetails.LeaseFenced(
            DispatchHoldDetails.VerificationRunningLead + "abcd1234 " + DispatchHoldDetails.VerificationRunningMarker
            + since.ToString("O") + " (verification_window_active_or_recovery_required; "
            + DispatchHoldDetails.VerificationNoRecovery + ")");
        var landing = new LandingSettings { BuildSlotWaitMinutes = 5 };
        await SeedQueuedHeldAsync(schema, now.AddMinutes(-6), now.AddSeconds(-301), detail);
        var item = (await ReadAsync(schema, now, landing)).ShouldHaveSingleItem();
        item.Headline.ShouldContain("repository mutation lease is fenced");
        item.Headline.ShouldContain("Queued and held for");
    }

    [Test]
    public async Task C672_dispatch_held_item_names_the_dominant_hold_class()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var leaseAt = now.AddSeconds(-350);
        var (task, _) = await SeedQueuedHeldAsync(schema, now.AddSeconds(-400), leaseAt,
            detail: DispatchHoldDetails.LeaseOccupiedUnknown);
        await using (var db = CreateContext(schema))
        {
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Held,
                Detail = DispatchHoldDetails.RunnerAtCapacity("server2", 1, 1), At = leaseAt.AddSeconds(200),
            });
            await db.SaveChangesAsync();
        }

        var item = (await ReadAsync(schema, now)).ShouldHaveSingleItem();
        item.HoldClass.ShouldBe("lease");
        item.Evidence.ShouldContain("leaseWait=200s");
        item.Evidence.ShouldContain("runnerWait=150s");
        item.Evidence.ShouldContain("class=lease");
        item.Headline.ShouldContain(DispatchHoldDetails.RunnerAtCapacity("server2", 1, 1));
    }

    [Test]
    [Arguments(20, false)]
    [Arguments(301, true)]
    public async Task C672_land_yield_hold_is_not_an_attention_item_before_the_warning_age(int ageSeconds, bool expected)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var now = UtcMs();
        var since = now.AddSeconds(-ageSeconds);
        await using (var db = CreateContext(schema))
        {
            var id = Guid.NewGuid();
            var request = new AgentTaskLandRequest
            {
                Id = Guid.NewGuid(), TaskId = id, RequestedAt = since, LastEvaluatedAt = now, LastProgressAt = since,
                State = LandRequestState.Held, IsPending = true, HeldSince = since,
                HoldReasonCode = AgentTaskLandService.LeaseYieldedToDispatchCode,
                HoldDetail = "Land yields the repository mutation lease to 1 queued dispatch(es): abcd1234 (dispatch); resumes within Delegation:LandSweepSeconds.",
            };
            var task = new AgentTask
            {
                Id = id, RootTaskId = id, Title = "yielding land", Goal = "land", Role = AgentTaskRole.Code,
                AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = Path.GetTempPath(), Status = AgentTaskStatus.Succeeded, CreatedAt = since.AddMinutes(-10),
                CompletedAt = since,
            };
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            task.LandRequestedAt = since;
            task.CurrentLandRequestId = request.Id;
            db.AgentTaskLandRequests.Add(request);
            await db.SaveChangesAsync();
        }

        var items = await ReadAllAsync(schema, now);
        items.Count(i => i.Kind == AttentionKind.LandHeld).ShouldBe(expected ? 1 : 0);
    }

    private static async Task<(AgentTask Task, Guid CardId)> SeedQueuedHeldAsync(
        IsolatedTestSchema schema, DateTime createdAt, DateTime heldAt, string? detail = null)
    {
        await using var db = CreateContext(schema);
        var card = await RoutingPinFixture.SeedCardAsync(db, "CARD-0535");
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "held queue",
            Goal = "held queue",
            Role = AgentTaskRole.Docs,
            CardId = card.Id,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = Path.GetTempPath(),
            Status = AgentTaskStatus.Queued,
            CreatedAt = createdAt,
        };
        db.AgentTasks.Add(task);
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = id,
            Type = AgentTaskEventType.Held,
            Detail = detail ?? DispatchHoldDetails.ConcurrencyCap(1),
            At = heldAt,
        });
        await db.SaveChangesAsync();
        return (task, card.Id);
    }

    private static async Task<List<AttentionItemDto>> ReadAsync(
        IsolatedTestSchema schema, DateTime now, LandingSettings? landing = null) =>
        (await ReadAllAsync(schema, now, landing)).Where(i => i.Kind == AttentionKind.DispatchHeld).ToList();

    private static async Task<List<AttentionItemDto>> ReadAllAsync(
        IsolatedTestSchema schema, DateTime now, LandingSettings? landing = null)
    {
        await using var db = CreateContext(schema);
        var clock = new FakeTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
        var result = await new AttentionService(new AttentionStore(db),
            new AttentionServiceFixture.FakeRunnerClient(),
            Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()),
            clock,
            NullLogger<AttentionService>.Instance,
            landing: landing is null ? null : Options.Create(landing))
            .GetAsync(CancellationToken.None, includeProgressProbe: false);
        return result.Items.ToList();
    }

    private static DateTime UtcMs()
    {
        var now = DateTime.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
    }

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
}

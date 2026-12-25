using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class SchedulePolicyTests
{
    private static CreateScheduleRequest DelegateSchedule(bool acceptSpend, bool skipIfPreviousOpen = false) => new(
        Name: "weekly review",
        Kind: ScheduleKind.Delegate,
        Repeat: ScheduleRepeat.Interval,
        EveryMinutes: 10_080,
        AnchorAt: DateTime.UtcNow.AddDays(1),
        CreatedBy: "operator",
        AcceptSpend: acceptSpend,
        Delegate: new CreateAgentTaskRequest("Review last week's merged changes.", Title: "Weekly review", Role: AgentTaskRole.Review,
            WorkingDirectory: Path.GetTempPath()),
        SkipIfPreviousOpen: skipIfPreviousOpen);

    [Test]
    public async Task delegate_schedule_needs_accept_spend_and_previews_an_immediate_task()
    {
        // GitHub #98.
        var world = new PolicyWorld();
        var ex = await Should.ThrowAsync<SpendUnacknowledgedException>(() =>
            world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: false), CancellationToken.None));
        ex.Preview.Spend.ShouldBe("immediate task");
        ex.Preview.Effect.ShouldContain("will create a Review task");

        var created = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None);
        created.SpendAcceptedAt.ShouldNotBeNull();
        created.Delegate.ShouldNotBeNull().Goal.ShouldBe("Review last week's merged changes.");
        created.Delegate.Role.ShouldBe(AgentTaskRole.Review);
    }

    [Test]
    public async Task delegate_schedule_without_a_working_directory_is_refused_at_create_and_patch()
    {
        // GitHub #98 (CARD-2192): a fire creates the task as a caller with no directory of its own, so a request without
        // workingDirectory could never create a task; it is refused when the schedule is made or changed instead.
        var world = new PolicyWorld();
        var noDirectory = DelegateSchedule(acceptSpend: true) with
        {
            Delegate = new CreateAgentTaskRequest("Review last week's merged changes.", Role: AgentTaskRole.Review),
        };
        var refused = await Should.ThrowAsync<ValidationException>(() => world.Schedules.CreateAsync(noDirectory, CancellationToken.None));
        refused.Errors.Values.SelectMany(e => e).ShouldContain(e => e.Contains("workingDirectory"));

        var created = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None);
        var patch = await Should.ThrowAsync<ValidationException>(() => world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(created.ConcurrencyToken, Delegate: created.Delegate! with { WorkingDirectory = "  " }, AcceptSpend: true),
            CancellationToken.None));
        patch.Errors.Values.SelectMany(e => e).ShouldContain(e => e.Contains("workingDirectory"));
        world.Rows.FirstOrDefault(s => s.Id == created.Id).ShouldNotBeNull().DelegateRequestJson!.ShouldContain(Path.GetTempPath().Replace("\\", "\\\\"));
    }

    [Test]
    public async Task patching_a_delegate_request_onto_a_card_schedule_is_a_validation_error()
    {
        // GitHub #98 (CARD-2193).
        var world = new PolicyWorld();
        var schedule = new Schedule { Id = Guid.NewGuid(), Kind = ScheduleKind.Card };
        world.Rows.Insert(schedule);

        var ex = await Should.ThrowAsync<ValidationException>(() => world.Schedules.PatchAsync(schedule.Id,
            new PatchScheduleRequest(schedule.ConcurrencyToken, Delegate: DelegateSchedule(acceptSpend: true).Delegate, AcceptSpend: true),
            CancellationToken.None));
        ex.Errors.Values.SelectMany(e => e).ShouldContain(e => e.Contains("Only a Delegate schedule"));
    }

    [Test]
    public async Task a_byoa_key_needs_a_spend_scope_for_a_delegate_schedule_and_is_recorded_as_its_creator()
    {
        // GitHub #185: schedules.write opens Prompt and Card schedules only; a schedule that spends needs schedules.spend
        // (or experiments.run), whatever the key's owner may do.
        var world = new PolicyWorld();
        var keyId = Guid.NewGuid();
        var writeOnly = new Antiphon.Server.Application.Core.SchedulePrincipal(ScheduleCreatorKind.ByoaKey, "alice", IsAdmin: true,
            ByoaKeyId: keyId, Scopes: ["schedules.write"], KeyName: "ci");
        var refused = await Should.ThrowAsync<ForbiddenException>(() =>
            world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None, writeOnly));
        refused.Code.ShouldBe("byoa_scope_required");
        refused.Message.ShouldContain("schedules.spend");

        var created = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None,
            writeOnly with { Scopes = ["schedules.spend"] });
        created.CreatorKind.ShouldBe(ScheduleCreatorKind.ByoaKey);
        created.CreatorByoaKeyId.ShouldBe(keyId);
        created.CreatorLogin.ShouldBe("alice");
        created.CreatedBy.ShouldBe("operator", "the request's own createdBy label is kept");

        // Only an orchestrator token may schedule delegate tasks.
        var worker = new Antiphon.Server.Application.Core.SchedulePrincipal(ScheduleCreatorKind.Task, null, IsAdmin: false,
            TaskId: Guid.NewGuid(), MayDelegate: false);
        (await Should.ThrowAsync<ForbiddenException>(() => world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None, worker)))
            .Message.ShouldContain("Only an orchestrator");
    }

    [Test]
    public async Task in_minutes_makes_a_one_off_and_the_name_is_optional()
    {
        // GitHub #185: `schedule new --in 30m` without --name.
        var world = new PolicyWorld();
        var before = DateTime.UtcNow;
        var created = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true) with
        {
            Name = "", Repeat = ScheduleRepeat.Once, EveryMinutes = null, AnchorAt = null, InMinutes = 30,
        }, CancellationToken.None);
        created.Repeat.ShouldBe(ScheduleRepeat.Once);
        created.FireAt.ShouldNotBeNull().ShouldBeInRange(before.AddMinutes(30), DateTime.UtcNow.AddMinutes(30));
        created.NextFireAt.ShouldBe(created.FireAt);
        created.Name.ShouldBe("in 30m: Weekly review");

        (await Should.ThrowAsync<ValidationException>(() => world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true) with { InMinutes = 30 },
            CancellationToken.None))).Errors.Values.SelectMany(e => e).ShouldContain(e => e.Contains("inMinutes is a one-off"));
    }

    private sealed class PolicyWorld
    {
        public InMemoryRows<Schedule> Rows { get; } = new(s => s.Id);

        public ScheduleService Schedules { get; }

        public PolicyWorld()
        {
            var database = new InMemoryDatabase();
            database.Table(Rows, s => s.Id);
            var unitOfWork = database.OpenUnitOfWork();
            Schedules = new ScheduleService(
                new PolicyStore(Rows, unitOfWork), unitOfWork, new ScheduleFireQueue(),
                null!, null!, null!, new MockEventBus(), new OrchestratorControlState(),
                TimeProvider.System, Options.Create(new ScheduleSettings()),
                Options.Create(new DigestSettings { TimeZone = "UTC" }),
                NullLogger<ScheduleService>.Instance, delegates: new UnusedDelegates());
        }
    }

    private sealed class UnusedDelegates : IScheduledDelegates
    {
        public Task<Guid> CreateAsync(CreateAgentTaskRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> IsOpenAsync(Guid taskId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    // The policy cases use one writer and only schedule rows.
    private sealed class PolicyStore : IScheduleStore
    {
        private readonly InMemoryRows<Schedule> _rows;
        private readonly List<Schedule> _added = [];
        private Schedule? _tracked;

        public PolicyStore(InMemoryRows<Schedule> rows, InMemoryUnitOfWork unitOfWork)
        {
            _rows = rows;
            unitOfWork.Participate(() =>
            {
                foreach (var row in _added)
                    _rows.Insert(row);
                _added.Clear();
                if (_tracked is not null)
                    _rows.Update(_tracked);
            }, () =>
            {
                _added.Clear();
                _tracked = null;
            });
        }

        public Task<List<Schedule>> ListDueAsync(DateTime now, CancellationToken ct) => throw new NotSupportedException();

        public Task<Schedule?> FindDetachedAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> ClaimAsync(Guid id, int seenCount, DateTime? seenNext, int fireNumber, DateTime? next, DateTime now, bool manual, CancellationToken ct) => throw new NotSupportedException();

        public void Add(Schedule row) => _added.Add(row);

        public void Add(ScheduleFire row) => throw new NotSupportedException();

        public Task<Schedule?> FindTrackedAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_tracked = _rows.FirstOrDefault(s => s.Id == id));

        public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<SessionQueuedMessage?> FindMessageAsync(Guid qid, CancellationToken ct) => throw new NotSupportedException();

        public Task<Card?> FindFireCardAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Card?> FindCardActionTargetAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Card?> FindPreviewCardAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();

        public Task<SchedulePreviousFire?> FindPreviousTaskAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();

        public Task<SchedulePreviousFire?> FindPreviousReviewRunAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();

        public Task<ScheduleFire?> FindFireAsync(Guid scheduleId, int fireNumber, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<Guid>> ListIdsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<List<Guid>> FindExtraFireIdsAsync(Guid id, int keep, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> DeleteFiresAsync(List<Guid> extra, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<Schedule>> ListAsync(Guid? agentId, Guid? cardId, Guid? boardId, bool? enabled, CancellationToken ct) => throw new NotSupportedException();

        public Task<Schedule?> FindWithTargetsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ScheduleFire>> ListRecentFiresAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<ScheduleTargets?> FindTargetsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> DeleteAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task ReloadAsync(Schedule row, CancellationToken ct) => throw new NotSupportedException();

        public Task<AgentKind?> FindAgentKindAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsKeepSixAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> CountActiveBoardSessionsAsync(Guid boardId, SessionStatus[] activeStatuses, CancellationToken ct) => throw new NotSupportedException();

        public Task<ModelAvailabilityHold?> FindActiveHoldAsync(AgentKind k, DateTime now, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsSessionWorkingAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Agent> ResolveStandingAgentAsync(string reference, string field, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<Schedule>> ListEventSchedulesAsync(IReadOnlyCollection<ScheduleTriggerEvent> kinds, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> ArmAsync(Guid id, DateTime now, string eventJson, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> HadActivitySinceAsync(Guid sessionId, DateTime since, CancellationToken ct) => throw new NotSupportedException();

        public Task<DateTime?> FindPreviousClaimedAtAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();

        public Task<SchedulePreviousFire?> FindPreviousMessageAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsMessagePendingAsync(Guid messageId, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ScheduleCreatorEnd>> ListEndedCreatorsAsync(DateTime now, CancellationToken ct) => throw new NotSupportedException();

        public Task<Agent?> FindAgentBySessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<HashSet<Guid>> ListDelegateAgentIdsAsync(Guid? taskId, Guid? sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ScheduleFire?> FindPreviousFireAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ScheduleCommandNotice>> ListCommandNoticesAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> FailRunningCommandsAsync(DateTime now, string detail, CancellationToken ct) => throw new NotSupportedException();
    }
}

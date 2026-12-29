using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Runner retirement decisions over an in-memory <see cref="IRunnerRetireStore"/> (CARD-1729 Phase 9). The phone-home
/// retire cycles (live client, inventory, lease) stay on PostgreSQL in RunnerRetireJobTests and
/// PhoneHomeRunnerRetirementCycleTests; Phase9RunnerRetireStoreTests covers the reads.
/// </summary>
[Category("Unit")]
public sealed class RunnerRetireServiceUnitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task C2883_A_silent_idle_retire_is_not_stamped_and_the_next_runner_is_checked()
    {
        var store = new Store();
        foreach (var id in new[] { "east", "west" })
            store.States.Add(new SessionRunnerState
            {
                RunnerId = id, Draining = true, RetireWhenIdle = true, DrainedAt = T0,
                IdleObservedAt = id == "east" ? T0 : null,
            });
        var directory = new PhoneHomeDirectory
        {
            RetireException = new PhoneHomeTransportException(PhoneHomeProblemTypes.RequestTimeout, "silent"),
        };
        var clock = new FakeTimeProvider(T0.AddDays(1));
        var service = new RunnerRetireService(store, new Work(), directory, new PhoneHomeRunnerSettings(), clock, NullLogger.Instance);

        (await service.RunAsync(default)).ShouldBe(0);
        store.States[0].RetiredAt.ShouldBeNull();
        store.States[1].IdleObservedAt.ShouldBe(clock.GetUtcNow());
    }

    [Test]
    public async Task Force_refuses_a_runner_that_is_not_draining_and_leaves_a_retired_one_alone()
    {
        var store = new Store();
        var work = new Work();
        var service = Build(store, work);

        var refused = await Should.ThrowAsync<ConflictException>(() => service.ForceAsync("server2", "why", default));
        refused.Code.ShouldBe(PhoneHomeProblemTypes.RunnerNotDraining);
        store.States.Add(new SessionRunnerState { RunnerId = "server2", Draining = true, RetiredAt = T0, RetireReason = "idle" });
        await service.ForceAsync("server2", "why", default);

        store.States[0].RetireReason.ShouldBe("idle");
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task Force_fails_the_bound_sessions_records_one_incident_and_stamps_the_row()
    {
        var store = new Store();
        var work = new Work();
        var clock = new FakeTimeProvider(T0);
        var first = new AgentSession { Id = Guid.NewGuid(), RunnerId = "server2", Status = SessionStatus.Running };
        var second = new AgentSession { Id = Guid.NewGuid(), RunnerId = "server2", Status = SessionStatus.Starting };
        store.Sessions.AddRange([first, second]);
        store.States.Add(new SessionRunnerState { RunnerId = "server2", Draining = true, DrainedAt = T0 });

        await Build(store, work, clock).ForceAsync("server2", "host lost", default);

        foreach (var session in new[] { first, second })
        {
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldBe("runner server2 retired by operator: host lost");
            session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            session.EndedAt.ShouldBe(T0.UtcDateTime);
        }
        var incident = store.Incidents.ShouldHaveSingleItem();
        (incident.Kind, incident.SessionId, incident.Message)
            .ShouldBe((AgentIncidentKind.RunnerForceRetired, (Guid?)first.Id, "Runner server2 retired by operator: host lost"));
        store.States[0].RetiredAt.ShouldBe(T0);
        store.States[0].RetireReason.ShouldBe("forced:host lost");
        work.Saves.ShouldBe(2, "the failed sessions and the incident, then the stamp");
    }

    [Test]
    public async Task C2438_force_on_an_already_retired_runner_settles_its_stuck_Stopping_row_and_keeps_the_stamp()
    {
        var store = new Store();
        var work = new Work();
        var clock = new FakeTimeProvider(T0.AddHours(1));
        var stuck = new AgentSession { Id = Guid.NewGuid(), RunnerId = "server2-temp", Status = SessionStatus.Stopping };
        var finished = new AgentSession
        {
            Id = Guid.NewGuid(), RunnerId = "server2-temp", Status = SessionStatus.Stopped, EndedAt = T0.UtcDateTime,
        };
        store.Sessions.AddRange([stuck, finished]);
        store.States.Add(new SessionRunnerState
        {
            RunnerId = "server2-temp", Draining = true, DrainedAt = T0, RetiredAt = T0, RetireReason = "idle_disconnected",
        });

        await Build(store, work, clock).ForceAsync("server2-temp", "container exited", default);

        stuck.Status.ShouldBe(SessionStatus.Failed, "the retired runner can never confirm the kill");
        stuck.FailureReason.ShouldBe("runner server2-temp retired by operator: container exited");
        stuck.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        stuck.EndedAt.ShouldBe(T0.AddHours(1).UtcDateTime);
        (await store.HasBoundSessionAsync("server2-temp", default)).ShouldBeFalse("no bound work is left to count");
        finished.Status.ShouldBe(SessionStatus.Stopped);
        finished.EndedAt.ShouldBe(T0.UtcDateTime);
        var incident = store.Incidents.ShouldHaveSingleItem();
        (incident.Kind, incident.SessionId).ShouldBe((AgentIncidentKind.RunnerForceRetired, (Guid?)stuck.Id));
        store.States[0].RetiredAt.ShouldBe(T0, "the original retirement stamp stands");
        store.States[0].RetireReason.ShouldBe("idle_disconnected");
        work.Saves.ShouldBe(1, "the settled session and its incident only");
    }

    [Test]
    public async Task An_idle_retire_waits_for_the_minimum_drain_and_a_bound_session_clears_the_idle_observation()
    {
        var store = new Store();
        var work = new Work();
        var clock = new FakeTimeProvider(T0);
        var settings = new PhoneHomeRunnerSettings { RetireMinDrainSeconds = 60 };
        var row = new SessionRunnerState
        {
            RunnerId = "server2", Draining = true, RetireWhenIdle = true, DrainedAt = T0, IdleObservedAt = T0,
        };
        store.States.Add(row);
        store.Sessions.Add(new AgentSession { Id = Guid.NewGuid(), RunnerId = "server2", Status = SessionStatus.Running });
        var service = Build(store, work, clock, settings);

        (await service.RunAsync(default)).ShouldBe(0);
        row.IdleObservedAt.ShouldBe(T0, "inside the minimum drain nothing is read or changed");
        work.Saves.ShouldBe(0);

        clock.Advance(TimeSpan.FromSeconds(60));
        (await service.RunAsync(default)).ShouldBe(0);
        row.IdleObservedAt.ShouldBeNull();
        row.UpdatedAt.ShouldBe(T0.AddSeconds(60));
        row.RetiredAt.ShouldBeNull();
        work.Saves.ShouldBe(1);
    }

    // CARD-2436 S1. A reset world: a draining phone-home runner whose inventory the test writes, an in-memory store, and the
    // process singleton preview store. Nothing here starts a process or opens a database.
    private sealed class ResetWorld
    {
        public Store Store { get; } = new();
        public Work Work { get; } = new();
        public FakeTimeProvider Clock { get; } = new(T0);
        public PhoneHomeDirectory Directory { get; } = new();
        public RunnerResetPreviewStore Previews { get; } = new();
        public SessionRunnerState State { get; }

        public ResetWorld(string runnerId = "server2")
        {
            State = new SessionRunnerState { RunnerId = runnerId, Draining = true, DrainedAt = T0 };
            Store.States.Add(State);
        }

        public RunnerRetireService Service => new(Store, Work, Directory, new PhoneHomeRunnerSettings(), Clock, NullLogger.Instance,
            previews: Previews);

        public Guid Live(TimeSpan age, string? agentStatus = "idle", string runnerId = "server2")
        {
            var id = Guid.NewGuid();
            Directory.Inventory(runnerId).Add(new SessionRunnerSessionDto(
                id, 4242, (T0 - age).UtcDateTime, "Running", null, AgentExitReason.Unknown, 0, AgentStatus: agentStatus));
            return id;
        }

        public AgentSession Known(Guid id, string runnerId = "server2")
        {
            var session = new AgentSession { Id = id, RunnerId = runnerId, Status = SessionStatus.Running, StartedAt = T0.UtcDateTime };
            Store.Sessions.Add(session);
            return session;
        }

        public AgentTask Task(Guid? sessionId, AgentTaskStatus status, string runnerId = "server2")
        {
            var task = new AgentTask { Id = Guid.NewGuid(), RunnerId = runnerId, Status = status, AgentSessionId = sessionId };
            Store.Tasks.Add(task);
            return task;
        }

        public bool Running(Guid id, string runnerId = "server2") =>
            Directory.Inventory(runnerId).Any(session => session.SessionId == id && session.Status != "Exited");

        public Task<RunnerResetPreview> PreviewAsync(RunnerResetAdmission admission = RunnerResetAdmission.Stale,
            bool allowYounger = false, string runnerId = "server2") =>
            Service.PreviewAsync(runnerId, admission, allowYounger, "leftovers", "ops@desk", default);
    }

    [Test]
    public async Task Preview_names_a_server_absent_session_and_kills_nothing()
    {
        var world = new ResetWorld();
        var absent = world.Live(TimeSpan.FromHours(30));

        var preview = await world.PreviewAsync();

        var session = preview.Sessions.ShouldHaveSingleItem();
        (session.SessionId, session.Server, session.AgeHours, session.Refusal).ShouldBe((absent, "absent", 30d, (string?)null));
        preview.Admitted.ShouldBeTrue();
        preview.OperationId.ShouldStartWith(RunnerResetPreviewStore.Prefix);
        preview.OperationId.Length.ShouldBe(RunnerResetPreviewStore.Prefix.Length + 32);
        preview.ExpiresAtUtc.ShouldBe(T0.AddSeconds(900));
        world.Running(absent).ShouldBeTrue("a preview kills nothing");
        world.Directory.Retires.ShouldBeEmpty("a preview sends no retire");
        world.State.RetiredAt.ShouldBeNull("a preview does not stamp RetiredAt");
        world.Store.Incidents.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0, "a preview writes nothing durable");
    }

    [Test]
    public async Task Apply_kills_an_old_server_absent_session_and_records_the_audit()
    {
        var world = new ResetWorld();
        var absent = world.Live(TimeSpan.FromHours(30));
        var preview = await world.PreviewAsync();

        var applied = await world.Service.ApplyAsync("server2", preview.OperationId, false, default);

        applied.Killed.ShouldContain(absent, "the server=absent session is in the killed set");
        world.Directory.Retires.ShouldBe([true], "apply sends the existing forced retire");
        world.Running(absent).ShouldBeFalse("the forced retire's kill-all stopped the unknown session");
        var incident = world.Store.Incidents.ShouldHaveSingleItem();
        incident.Kind.ShouldBe(AgentIncidentKind.RunnerForceRetired);
        incident.Message.ShouldContain(absent.ToString("D"));
        incident.Message.ShouldContain("server=absent");
        incident.Message.ShouldContain("age=30.0h");
        incident.Message.ShouldContain("ops@desk");
        incident.Message.ShouldContain("leftovers");
        var row = RunnerRetireService.ResetAttention(world.Store.Incidents, (T0 - TimeSpan.FromHours(24)).UtcDateTime).ShouldHaveSingleItem();
        row.Kind.ToString().ShouldBe("OperatorRunnerReset");
        row.Evidence.ShouldContain(absent.ToString("D"));
        world.State.RetiredAt.ShouldNotBeNull();
        world.State.RetireReason.ShouldBe("forced:leftovers");
    }

    [Test]
    public async Task Apply_refuses_a_session_younger_than_one_day_without_allow_younger()
    {
        var world = new ResetWorld();
        var young = world.Live(TimeSpan.FromHours(2));

        var plain = await world.PreviewAsync();
        plain.Admitted.ShouldBeFalse();
        plain.Sessions.ShouldHaveSingleItem().Young.ShouldBeTrue();
        (await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", plain.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.NotAdmitted);
        world.Running(young).ShouldBeTrue("a session under 24 hours is not killed without allowYounger");
        world.Directory.Retires.ShouldBeEmpty();

        var omitted = await world.PreviewAsync();
        (await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", omitted.OperationId, true, default)))
            .Code.ShouldBe(RunnerRetireService.AllowYoungerNotPreviewed);
        world.Running(young).ShouldBeTrue("apply cannot add allowYounger");
        world.Directory.Retires.ShouldBeEmpty();

        var allowed = await world.PreviewAsync(allowYounger: true);
        allowed.Admitted.ShouldBeTrue();
        (await world.Service.ApplyAsync("server2", allowed.OperationId, false, default)).Killed.ShouldContain(young);
        world.Running(young).ShouldBeFalse();
        world.Store.Incidents.ShouldHaveSingleItem().Message.ShouldContain("allowYounger");
    }

    [Test]
    public async Task Apply_refuses_a_foreign_or_stale_operation_id()
    {
        var world = new ResetWorld();
        world.Store.States.Add(new SessionRunnerState { RunnerId = "server2-temp", Draining = true, DrainedAt = T0 });
        var old = world.Live(TimeSpan.FromHours(30));

        var never = RunnerResetPreviewStore.Prefix + new string('0', 32);
        (await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", never, false, default)))
            .Code.ShouldBe(RunnerRetireService.OperationUnknown);
        var other = await world.PreviewAsync(runnerId: "server2-temp");
        (await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", other.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.OperationForeign);
        world.Directory.Retires.ShouldBeEmpty("an id the store does not hold for this runner applies nothing");

        var expiring = await world.PreviewAsync();
        world.Clock.Advance(RunnerResetPreviewStore.Lifetime);
        (await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", expiring.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.OperationExpired);
        world.Directory.Retires.ShouldBeEmpty("an expired id applies nothing");

        var once = await world.PreviewAsync();
        await world.Service.ApplyAsync("server2", once.OperationId, false, default);
        world.Directory.Retires.ShouldBe([true]);
        world.Running(old).ShouldBeFalse();
        (await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", once.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.OperationUnknown);

        foreach (var missing in new[] { null, "", "  " })
            (await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", missing, false, default)))
                .Code.ShouldBe(RunnerRetireService.PreviewRequired);
        world.Directory.Retires.ShouldBe([true], "the consumed and missing ids sent nothing more");

        var changing = new ResetWorld();
        changing.Live(TimeSpan.FromHours(30));
        var before = await changing.PreviewAsync();
        changing.Live(TimeSpan.FromHours(40));
        (await Should.ThrowAsync<ConflictException>(() => changing.Service.ApplyAsync("server2", before.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.CensusChanged);
        changing.Directory.Retires.ShouldBeEmpty("a changed census applies nothing");
    }

    [Test]
    public async Task Apply_refuses_a_working_or_blocked_session()
    {
        foreach (var status in new[] { AgentTaskStatus.Working, AgentTaskStatus.Blocked })
        {
            var world = new ResetWorld();
            var id = world.Live(TimeSpan.FromHours(30));
            world.Known(id);
            world.Task(id, status);
            var preview = await world.PreviewAsync();
            preview.Admitted.ShouldBeFalse($"{status} refuses the stale admission");
            preview.Refusals.ShouldHaveSingleItem().ShouldContain(status.ToString());
            (await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", preview.OperationId, false, default)))
                .Code.ShouldBe(RunnerRetireService.NotAdmitted);
            world.Running(id).ShouldBeTrue();
        }

        var absent = new ResetWorld();
        var blocked = absent.Live(TimeSpan.FromHours(30), agentStatus: "blocked");
        var absentPreview = await absent.PreviewAsync();
        absentPreview.Admitted.ShouldBeFalse("an absent session the runner reports blocked is not idle");
        (await Should.ThrowAsync<ConflictException>(() => absent.Service.ApplyAsync("server2", absentPreview.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.NotAdmitted);
        absent.Running(blocked).ShouldBeTrue();

        var expendable = new ResetWorld();
        var leftover = expendable.Live(TimeSpan.FromHours(30));
        expendable.Known(leftover);
        var task = expendable.Task(leftover, AgentTaskStatus.Blocked);
        var expendablePreview = await expendable.PreviewAsync(RunnerResetAdmission.Expendable);
        expendablePreview.Admitted.ShouldBeTrue("an old Blocked leftover stays admitted on the expendable admission");
        var applied = await expendable.Service.ApplyAsync("server2", expendablePreview.OperationId, false, default);
        applied.FailedTasks.ShouldBe([task.Id]);
        task.Status.ShouldBe(AgentTaskStatus.Failed, "the leftover Blocked task no longer holds the volume census");
        expendable.Running(leftover).ShouldBeFalse();
    }

    [Test]
    public async Task Apply_refuses_an_in_flight_land()
    {
        foreach (var stamp in new[] { "requested", "started" })
        {
            var world = new ResetWorld();
            var id = world.Live(TimeSpan.FromHours(30));
            world.Known(id);
            var task = world.Task(id, AgentTaskStatus.Dispatched);
            if (stamp == "requested") task.LandRequestedAt = T0.UtcDateTime;
            else task.LandStartedAt = T0.UtcDateTime;
            foreach (var admission in new[] { RunnerResetAdmission.Stale, RunnerResetAdmission.Expendable })
                (await Should.ThrowAsync<ConflictException>(() => world.PreviewAsync(admission)))
                    .Code.ShouldBe(RunnerRetireService.LandInFlight, $"land {stamp} refuses the {admission} preview");
            world.Running(id).ShouldBeTrue();
            world.Directory.Retires.ShouldBeEmpty();
        }
    }

    [Test]
    public async Task Preview_refuses_a_queued_unbound_task_and_leaves_it_queued()
    {
        var world = new ResetWorld();
        var id = world.Live(TimeSpan.FromHours(30));
        var queued = world.Task(null, AgentTaskStatus.Queued);

        var refused = await Should.ThrowAsync<ConflictException>(() => world.PreviewAsync(RunnerResetAdmission.Expendable));

        refused.Code.ShouldBe(RunnerRetireService.QueuedTask);
        refused.Message.ShouldContain(queued.Id.ToString());
        queued.Status.ShouldBe(AgentTaskStatus.Queued, "a reset preview never cancels queued work");
        world.Running(id).ShouldBeTrue();
        world.Directory.Retires.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task Expendable_preview_refuses_always_on_unless_the_operator_ticket_allows_it()
    {
        var world = new ResetWorld();
        var id = world.Live(TimeSpan.FromHours(30));
        world.Known(id);
        world.Store.Agents.Add(new Agent { Id = Guid.NewGuid(), AlwaysOn = true, PersistentSessionId = id.ToString("D") });

        (await Should.ThrowAsync<ConflictException>(() => world.PreviewAsync(RunnerResetAdmission.Expendable)))
            .Code.ShouldBe(RunnerRetireService.AlwaysOnRefused);

        var operatorPreview = await world.PreviewAsync(RunnerResetAdmission.OperatorExpendable);
        operatorPreview.Admitted.ShouldBeTrue("the operator's expendable ticket may include an AlwaysOn seat");
        operatorPreview.Sessions.ShouldHaveSingleItem().AlwaysOn.ShouldBeTrue();
    }

    [Test]
    public async Task Unavailable_inventory_issues_no_ticket_and_kills_nothing()
    {
        var world = new ResetWorld();
        world.Directory.InventoryAvailable = false;
        var blocked = world.Live(TimeSpan.FromHours(30), agentStatus: "blocked");
        var known = world.Known(Guid.NewGuid());
        known.StartedAt = (T0 - TimeSpan.FromHours(30)).UtcDateTime;

        var refused = await Should.ThrowAsync<ConflictException>(() => world.PreviewAsync());

        refused.Code.ShouldBe(RunnerRetireService.InventoryUnavailable);
        world.Running(blocked).ShouldBeTrue("an unread inventory does not kill the session the census never classified");
        world.Directory.Retires.ShouldBeEmpty();
        world.Store.Incidents.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);
        world.State.RetiredAt.ShouldBeNull();
    }

    [Test]
    public async Task Apply_refuses_when_the_inventory_is_unavailable()
    {
        var world = new ResetWorld();
        var session = world.Live(TimeSpan.FromHours(30));
        var ticket = world.Previews.Issue("server2", new string('a', 64), RunnerResetAdmission.Stale, false, T0, "leftovers", "ops@desk");
        world.Directory.InventoryAvailable = false;

        var refused = await Should.ThrowAsync<ConflictException>(() => world.Service.ApplyAsync("server2", ticket.OperationId, false, default));

        refused.Code.ShouldBe(RunnerRetireService.InventoryUnavailable);
        world.Directory.Retires.ShouldBeEmpty("apply calls no ForceAsync when the inventory is not available");
        world.Running(session).ShouldBeTrue();
        world.Store.Incidents.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);
        world.State.RetiredAt.ShouldBeNull();
    }

    [Test]
    public async Task Apply_refuses_when_the_forced_retire_is_not_sent()
    {
        var retired = new ResetWorld();
        var old = retired.Live(TimeSpan.FromHours(30));
        var retiredPreview = await retired.PreviewAsync();
        retired.State.RetiredAt = T0;
        retired.State.RetireReason = "idle";
        (await Should.ThrowAsync<ConflictException>(() => retired.Service.ApplyAsync("server2", retiredPreview.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.RetireNotSent);
        retired.Directory.Retires.ShouldBeEmpty();
        retired.Running(old).ShouldBeTrue();
        retired.Store.Incidents.ShouldBeEmpty();
        retired.Work.Saves.ShouldBe(0);
        retired.State.RetireReason.ShouldBe("idle");

        var offline = new ResetWorld();
        var live = offline.Live(TimeSpan.FromHours(30));
        var offlinePreview = await offline.PreviewAsync();
        offline.Directory.PhoneHomeAvailable = false;
        (await Should.ThrowAsync<ConflictException>(() => offline.Service.ApplyAsync("server2", offlinePreview.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.RetireNotSent);
        offline.Directory.Retires.ShouldBeEmpty();
        offline.Running(live).ShouldBeTrue();
        offline.Store.Incidents.ShouldBeEmpty();
        offline.Work.Saves.ShouldBe(0);
        offline.State.RetiredAt.ShouldBeNull("a retire that was not sent does not stamp the row");

        var broken = new ResetWorld();
        var session = broken.Live(TimeSpan.FromHours(30));
        var brokenPreview = await broken.PreviewAsync();
        broken.Directory.RetireException = new ServiceUnavailableException("runner disconnected", "runner_unavailable");
        (await Should.ThrowAsync<ConflictException>(() => broken.Service.ApplyAsync("server2", brokenPreview.OperationId, false, default)))
            .Code.ShouldBe(RunnerRetireService.RetireNotSent);
        broken.Running(session).ShouldBeTrue();
        broken.Store.Incidents.ShouldBeEmpty();
        broken.Work.Saves.ShouldBe(0);
        broken.State.RetiredAt.ShouldBeNull();
    }

    [Test]
    public async Task Apply_reports_only_the_sessions_the_retire_covered()
    {
        var world = new ResetWorld();
        var serverOnly = world.Known(Guid.NewGuid());
        serverOnly.StartedAt = (T0 - TimeSpan.FromHours(30)).UtcDateTime;
        var listed = world.Live(TimeSpan.FromHours(30));
        var preview = await world.PreviewAsync();

        var applied = await world.Service.ApplyAsync("server2", preview.OperationId, false, default);

        world.Directory.Retires.ShouldBe([true]);
        applied.Killed.ShouldBe([listed]);
        applied.Killed.ShouldNotContain(serverOnly.Id);
        world.Running(listed).ShouldBeFalse();
    }

    private static RunnerRetireService Build(Store store, Work work, TimeProvider? clock = null, PhoneHomeRunnerSettings? settings = null) =>
        new(store, work, new Directory(), settings ?? new PhoneHomeRunnerSettings(), clock ?? new FakeTimeProvider(T0),
            NullLogger.Instance);

    private sealed class Store : IRunnerRetireStore
    {
        public List<SessionRunnerState> States { get; } = [];
        public List<AgentSession> Sessions { get; } = [];
        public List<AgentTask> Tasks { get; } = [];
        public List<AgentIncident> Incidents { get; } = [];
        public List<Agent> Agents { get; } = [];

        public Task<List<SessionRunnerState>> ListRetiringAsync(CancellationToken ct) =>
            Task.FromResult(States.Where(row => row.Draining && row.RetireWhenIdle && row.RetiredAt == null).ToList());

        public Task<bool> HasBoundSessionAsync(string runnerId, CancellationToken ct) =>
            Task.FromResult(Bound(runnerId).Any());

        public Task<List<Guid>> ListQueuedUnboundTaskIdsAsync(string runnerId, CancellationToken ct) =>
            Task.FromResult(Tasks.Where(t => t.RunnerId == runnerId && t.Status == AgentTaskStatus.Queued && t.AgentSessionId == null)
                .Select(t => t.Id).ToList());

        public Task<SessionRunnerState?> FindStateAsync(string runnerId, CancellationToken ct) =>
            Task.FromResult(States.SingleOrDefault(s => s.RunnerId == runnerId));

        public Task<List<AgentSession>> ListBoundSessionsAsync(string runnerId, CancellationToken ct) =>
            Task.FromResult(Bound(runnerId).ToList());

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);

        public Task<List<RunnerResetSessionRow>> ListResetSessionsAsync(string runnerId, IReadOnlyCollection<Guid> listedIds, CancellationToken ct) =>
            Task.FromResult(Sessions
                .Where(s => (s.RunnerId == runnerId || listedIds.Contains(s.Id)) && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed)
                .Select(s => new RunnerResetSessionRow(s.Id, s.Status, s.StartedAt,
                    Tasks.Where(t => t.AgentSessionId == s.Id && t.Status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched
                            or AgentTaskStatus.Working or AgentTaskStatus.Blocked)
                        .Select(t => new RunnerResetTaskRow(t.Id, t.Status, t.LandRequestedAt != null || t.LandStartedAt != null)).ToList(),
                    Agents.Any(a => a.AlwaysOn && (a.PersistentSessionId == s.Id.ToString("D") || a.Id == s.StandingAgentId)))
                { Attempts = Tasks.Where(t => t.AgentSessionId == s.Id).ToDictionary(t => t.Id, t => t.Attempt) })
                .ToList());

        public Task<(List<AgentTask> Tasks, List<AgentSession> Sessions)> LockResetRowsAsync(
            SessionRunnerState state, Guid[] taskIds, Guid[] sessionIds, CancellationToken ct) =>
            Task.FromResult((Tasks.Where(t => taskIds.Contains(t.Id)).ToList(),
                Sessions.Where(s => sessionIds.Contains(s.Id)).ToList()));

        private IEnumerable<AgentSession> Bound(string runnerId) =>
            Sessions.Where(s => s.RunnerId == runnerId && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed);
    }

    private sealed class Work : IUnitOfWork
    {
        public int Saves { get; private set; }
        private readonly InMemoryUnitOfWork _work = new InMemoryDatabase().OpenUnitOfWork();
        public bool InTransaction => _work.InTransaction;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            _work.BeginAsync(ct, isolation, joinExisting);
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() => _work.Discard();
    }

    /// <summary>
    /// CARD-2436: a phone-home directory whose inventory the test writes. Its live client answers a forced retire the way the
    /// runner does (KillAllAsync: every non-exited listed session exits) and records each retire's force flag.
    /// </summary>
    internal sealed class PhoneHomeDirectory : IPhoneHomeRunnerDirectory
    {
        private readonly Dictionary<string, List<SessionRunnerSessionDto>> _inventory = new(StringComparer.Ordinal);
        public List<bool> Retires { get; } = [];
        public bool InventoryAvailable { get; set; } = true;
        public bool PhoneHomeAvailable { get; set; } = true;
        public Exception? RetireException { get; set; }
        public List<SessionRunnerSessionDto> Inventory(string runnerId) =>
            _inventory.TryGetValue(runnerId, out var list) ? list : _inventory[runnerId] = [];

        public IReadOnlyList<string> KnownRunnerIds => [.. _inventory.Keys];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(InventoryAvailable
                ? new RunnerInventory.Available([.. Inventory(runnerId!)])
                : new RunnerInventory.Unavailable("session list failed"));
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
        public DateTimeOffset CodexCliEvidenceNow => T0;
        public PhoneHomeRunnerStatusDto Status(string runnerId) =>
            new(runnerId, null, null, 1, PhoneHomeAvailable, true, T0, "linux", null, null);
        public void ApplyState(string runnerId, RunnerState state) { }
        public int? KnownLiveSessionCount(string runnerId) => Inventory(runnerId).Count(s => s.Status != "Exited");

        public IPhoneHomeRunnerClient? TryGetLiveClient(string runnerId)
        {
            var client = System.Reflection.DispatchProxy.Create<IPhoneHomeRunnerClient, RetireProxy>();
            ((RetireProxy)(object)client).OnRetire = force =>
            {
                if (RetireException is not null)
                    throw RetireException;
                Retires.Add(force);
                var sessions = Inventory(runnerId);
                var killed = 0;
                for (var i = 0; force && i < sessions.Count; i++)
                {
                    if (sessions[i].Status == "Exited")
                        continue;
                    sessions[i] = sessions[i] with { Status = "Exited" };
                    killed++;
                }
                return new RunnerRetireResult(Guid.NewGuid(), killed, T0.UtcDateTime.AddMilliseconds(250));
            };
            return client;
        }
    }

    /// <summary>The live client of <see cref="PhoneHomeDirectory"/>: RetireAsync only.</summary>
    public class RetireProxy : System.Reflection.DispatchProxy
    {
        public Func<bool, RunnerRetireResult>? OnRetire { get; set; }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IPhoneHomeRunnerClient.RetireAsync)
                ? Task.FromResult(OnRetire!((bool)args![0]!))
                : throw new NotSupportedException(targetMethod?.Name);
    }

    /// <summary>A directory with no phone-home side: no live client, no status, no mirroring.</summary>
    private sealed class Directory : ISessionRunnerDirectory
    {
        public IReadOnlyList<string> KnownRunnerIds => ["server2"];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
    }
}

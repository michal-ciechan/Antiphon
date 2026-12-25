using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #185: the event-trigger matcher and prompt template, and who may schedule into which agent and card. Pure.
/// </summary>
[Category("Unit")]
public sealed class ScheduleTriggerAccessTests
{
    private static readonly DateTime At = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);

    private static Schedule OnEvent(ScheduleTriggerEvent kind, string? subject = null, string? filter = null) => new()
    {
        Repeat = ScheduleRepeat.Event, TriggerEvent = kind, TriggerSubject = subject, TriggerFilter = filter,
    };

    private static ScheduleEvent Event(ScheduleTriggerEvent kind, string subject, params (string Key, string? Value)[] fields) =>
        new(kind, subject, fields.ToDictionary(f => f.Key, f => f.Value), At);

    [Test]
    public void An_event_matches_its_kind_subject_and_filter()
    {
        var task = Guid.NewGuid().ToString("D");
        var finished = Event(ScheduleTriggerEvent.TaskFinished, task, ("task.status", "Succeeded"), ("task.result", "all green"));

        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.TaskFinished, task), finished).ShouldBeTrue();
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.TaskFinished, task.ToUpperInvariant()), finished).ShouldBeTrue("ids match whatever their case");
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.TaskFinished), finished).ShouldBeTrue("no subject is any subject");
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.TaskFailed, task), finished).ShouldBeFalse("another kind");
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.TaskFinished, Guid.NewGuid().ToString("D")), finished).ShouldBeFalse("another task");
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.TaskFinished, task, "Failed"), finished).ShouldBeFalse("a bare filter is the status");
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.TaskFinished, task, "succeeded"), finished).ShouldBeTrue();
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.TaskFinished, task, "task.result=all green"), finished).ShouldBeTrue("field=value");
        ScheduleTriggers.Matches(new Schedule { Repeat = ScheduleRepeat.Daily, TriggerEvent = ScheduleTriggerEvent.TaskFinished }, finished)
            .ShouldBeFalse("only an event schedule waits for events");

        var card = Event(ScheduleTriggerEvent.CardStatusChanged, "c1", ("card.status", "Done"));
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.CardStatusChanged, "c1", "Done"), card).ShouldBeTrue();
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.CardStatusChanged, "c1", "Review"), card).ShouldBeFalse();
    }

    [Test]
    public void A_pull_request_push_matches_the_pr_or_its_whole_repo()
    {
        var push = Event(ScheduleTriggerEvent.PrPushed, "acme/widgets#42", ("pr.head", "abc"));
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.PrPushed, "acme/widgets#42"), push).ShouldBeTrue();
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.PrPushed, "acme/widgets"), push).ShouldBeTrue();
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.PrPushed, "acme/widgets#4"), push).ShouldBeFalse();
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.PrPushed, "acme/widget"), push).ShouldBeFalse();
    }

    [Test]
    public void An_ask_event_is_live_in_the_catalogue_and_matches_by_subject_and_kind()
    {
        // GitHub #183 raises ask events (ScheduleEventTriggerTests fires one from a real ask): both kinds are live.
        ScheduleTriggers.Catalogue.Single(t => t.Event == ScheduleTriggerEvent.AskAnswered).Live.ShouldBeTrue();
        ScheduleTriggers.Catalogue.Single(t => t.Event == ScheduleTriggerEvent.AskExpired).Live.ShouldBeTrue();
        ScheduleTriggers.Catalogue.Select(t => t.Event).ShouldBe(Enum.GetValues<ScheduleTriggerEvent>());
        var answered = Event(ScheduleTriggerEvent.AskAnswered, "ask-7", ("ask.answer", "ship it"), ("ask.kind", "review-gate"));
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.AskAnswered, "ask-7"), answered).ShouldBeTrue();
        ScheduleTriggers.Matches(OnEvent(ScheduleTriggerEvent.AskExpired, "ask-7"), answered).ShouldBeFalse();
    }

    [Test]
    public void The_template_fills_the_event_fields_and_leaves_unknown_ones()
    {
        var evt = Event(ScheduleTriggerEvent.TaskFinished, "t1", ("task.title", "Build"), ("task.result", "3 tests failed"));
        var json = ScheduleTriggers.Serialize(evt);
        var fields = ScheduleTriggers.Deserialize(json).ShouldNotBeNull();
        fields["event.kind"].ShouldBe("TaskFinished");
        fields["event.subject"].ShouldBe("t1");

        ScheduleTriggers.Render("{{task.title}} finished: {{ task.result }} ({{card.title}})", fields)
            .ShouldBe("Build finished: 3 tests failed ({{card.title}})");
        ScheduleTriggers.Render("no event {{task.result}}", null).ShouldBe("no event {{task.result}}");
        ScheduleTriggers.Deserialize("not json").ShouldBeNull();

        var huge = ScheduleTriggers.Deserialize(ScheduleTriggers.Serialize(Event(ScheduleTriggerEvent.TaskFinished, "t1", ("task.result", new string('x', 9000)))))!;
        huge["task.result"]!.Length.ShouldBe(ScheduleTriggers.MaxFieldLength + 3);
    }

    [Test]
    public void A_person_or_key_schedules_only_into_their_own_agents_and_an_admin_into_any()
    {
        var mine = Guid.NewGuid();
        var alice = new SchedulePrincipal(ScheduleCreatorKind.ByoaKey, "alice", IsAdmin: false, ByoaKeyId: Guid.NewGuid(), KeyName: "ci");
        ScheduleAccess.RefuseAgent(alice, mine, "alice-bot", "alice").ShouldBeNull();
        ScheduleAccess.RefuseAgent(alice, mine, "alice-bot", "Alice").ShouldBeNull("logins compare without case");
        ScheduleAccess.RefuseAgent(alice, Guid.NewGuid(), "bob-bot", "bob").ShouldNotBeNull().ShouldContain("bob-bot belongs to bob");
        ScheduleAccess.RefuseAgent(alice, Guid.NewGuid(), "family", null).ShouldNotBeNull().ShouldContain("belongs to the instance");
        ScheduleAccess.RefuseAgent(alice with { IsAdmin = true }, Guid.NewGuid(), "bob-bot", "bob").ShouldBeNull();
        ScheduleAccess.RefuseAgent(SchedulePrincipal.Operator, Guid.NewGuid(), "bob-bot", "bob").ShouldBeNull();

        ScheduleAccess.RefuseCard(alice, "CARD-0001", null, null, null).ShouldBeNull("an unassigned card is open to a card editor");
        ScheduleAccess.RefuseCard(alice, "CARD-0002", Guid.NewGuid(), "bob-bot", "bob").ShouldNotBeNull().ShouldContain("CARD-0002 is assigned to bob-bot");
    }

    [Test]
    public void An_orchestrator_schedules_into_itself_its_delegates_and_agents_of_its_owner()
    {
        var self = Guid.NewGuid();
        var delegateAgent = Guid.NewGuid();
        var orchestrator = new SchedulePrincipal(ScheduleCreatorKind.Task, null, IsAdmin: false, SessionId: Guid.NewGuid(), AgentId: self);

        ScheduleAccess.RefuseAgent(orchestrator, self, "me", "alice").ShouldBeNull("its own agent");
        ScheduleAccess.RefuseAgent(orchestrator, Guid.NewGuid(), "family", null).ShouldBeNull("both the instance's own: today's reach");
        ScheduleAccess.RefuseAgent(orchestrator, delegateAgent, "worker", "bob", new HashSet<Guid> { delegateAgent }).ShouldBeNull("its delegate");
        ScheduleAccess.RefuseAgent(orchestrator, Guid.NewGuid(), "bob-bot", "bob").ShouldNotBeNull();

        var alices = orchestrator with { AgentOwnerLogin = "alice" };
        ScheduleAccess.RefuseAgent(alices, Guid.NewGuid(), "alice-2", "alice").ShouldBeNull("same owner");
        ScheduleAccess.RefuseAgent(alices, Guid.NewGuid(), "family", null).ShouldNotBeNull("an owned orchestrator does not reach the instance's agents");
    }

    [Test]
    public void Spending_shapes_and_creators_are_recognised()
    {
        ScheduleAccess.Spends(ScheduleKind.Delegate, ScheduleStart.None).ShouldBeTrue();
        ScheduleAccess.Spends(ScheduleKind.ReviewRun, ScheduleStart.None).ShouldBeTrue();
        ScheduleAccess.Spends(ScheduleKind.Card, ScheduleStart.Spawn).ShouldBeTrue();
        ScheduleAccess.Spends(ScheduleKind.Card, ScheduleStart.None).ShouldBeFalse();
        ScheduleAccess.Spends(ScheduleKind.Prompt, ScheduleStart.None).ShouldBeFalse();

        var key = Guid.NewGuid();
        var task = Guid.NewGuid();
        var row = new Schedule { CreatorKind = ScheduleCreatorKind.ByoaKey, CreatorByoaKeyId = key, CreatorLogin = "alice" };
        ScheduleAccess.IsCreator(new SchedulePrincipal(ScheduleCreatorKind.ByoaKey, "alice", false, ByoaKeyId: key), row).ShouldBeTrue();
        ScheduleAccess.IsCreator(new SchedulePrincipal(ScheduleCreatorKind.ByoaKey, "bob", false, ByoaKeyId: Guid.NewGuid()), row).ShouldBeFalse();
        ScheduleAccess.IsCreator(new SchedulePrincipal(ScheduleCreatorKind.Task, null, false, TaskId: task),
            new Schedule { CreatorKind = ScheduleCreatorKind.Task, CreatorTaskId = task }).ShouldBeTrue();
    }

    [Test]
    public void The_schedule_routes_need_the_schedule_scopes()
    {
        ByoaRouteScopes.Resolve("GET", "/api/schedules").Scope.ShouldBe(ByoaScopes.SchedulesRead);
        ByoaRouteScopes.Resolve("GET", "/api/schedules/triggers").Scope.ShouldBe(ByoaScopes.SchedulesRead);
        ByoaRouteScopes.Resolve("POST", "/api/schedules/preview").Scope.ShouldBe(ByoaScopes.SchedulesRead);
        ByoaRouteScopes.Resolve("POST", "/api/schedules").Scope.ShouldBe(ByoaScopes.SchedulesWrite);
        ByoaRouteScopes.Resolve("PATCH", $"/api/schedules/{Guid.NewGuid()}").Scope.ShouldBe(ByoaScopes.SchedulesWrite);
        ByoaRouteScopes.Resolve("DELETE", $"/api/schedules/{Guid.NewGuid()}").Scope.ShouldBe(ByoaScopes.SchedulesWrite);
        ByoaRouteScopes.Resolve("POST", $"/api/schedules/{Guid.NewGuid()}/fire-now").Scope.ShouldBe(ByoaScopes.SchedulesWrite);
        ByoaRouteScopes.Resolve("POST", "/api/schedules").Allows([ByoaScopes.SchedulesSpend]).ShouldBeTrue("spend implies write");
        ByoaRouteScopes.Resolve("GET", "/api/schedules").Allows([ByoaScopes.SchedulesWrite]).ShouldBeTrue("write implies read");
        ByoaRouteScopes.Resolve("POST", "/api/schedules").Allows([ByoaScopes.SchedulesRead]).ShouldBeFalse();
        ByoaRouteScopes.Resolve("POST", "/api/schedules").Allows([ByoaScopes.AgentsWrite]).ShouldBeFalse();
    }
}

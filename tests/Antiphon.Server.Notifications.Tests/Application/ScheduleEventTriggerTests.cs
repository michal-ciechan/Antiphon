using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #185 on Postgres, each case in its own cloned database so the global sweep sees only its rows: an event trigger
/// (a task finishing, seen by the save interceptor) prompts the orchestrator with the task's result; a BYOA key schedules
/// into its owner's agent and is refused another user's; a relative one-off fires once, 30 minutes later; "next time the
/// agent is idle" waits for the turn to end; "remind me if nothing happened" skips after activity; a finished creating
/// task disables its schedules or hands them over.
/// </summary>
[Category("Integration")]
public sealed class ScheduleEventTriggerTests
{
    [Test]
    public async Task A_task_finishing_prompts_the_orchestrator_with_its_result()
    {
        await using var world = await World.CreateAsync();
        var (agent, sessionId) = await world.SeedAgentAsync("orchestrator", owner: null);
        world.RegisterIdle(sessionId);
        var task = await world.SeedTaskAsync(AgentTaskStatus.Working);

        var created = await world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "", Kind: ScheduleKind.Prompt, Repeat: ScheduleRepeat.Event, Agent: agent.Id.ToString("D"),
            PromptText: "Task {{task.title}} finished ({{task.status}}): {{task.result}}",
            TriggerEvent: ScheduleTriggerEvent.TaskFinished, TriggerSubject: task.Id.ToString("N"), TriggerOnce: true), CancellationToken.None);
        created.NextFireAt.ShouldBeNull("an event schedule waits for its event");
        created.TriggerSubject.ShouldBe(task.Id.ToString("D"));
        created.Name.ShouldBe("on TaskFinished: Task {{task.title}} finished ({{task.status}}): {{task.result}}");

        // The task finishes through an ordinary tracked save: the interceptor raises the event after the save.
        await using (var db = world.Context())
        {
            var tracked = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            tracked.Status = AgentTaskStatus.Succeeded;
            tracked.Result = "all 12 tests pass";
            await db.SaveChangesAsync();
        }

        (await world.Schedules().DispatchEventsAsync(CancellationToken.None)).ShouldBe(1);
        await world.ClaimAndFireAsync(created.Id);

        var fire = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBeOneOf([ScheduleFireOutcome.Delivered, ScheduleFireOutcome.Enqueued], fire.Detail);
        fire.EventJson.ShouldNotBeNull().ShouldContain("all 12 tests pass");
        var message = (await world.QueuedForAsync(sessionId)).ShouldHaveSingleItem();
        message.Body.ShouldContain($"Task {task.Title} finished (Succeeded): all 12 tests pass");
        message.Body.ShouldContain("on TaskFinished of");

        var after = await world.ReloadAsync(created.Id);
        after.Enabled.ShouldBeFalse("triggerOnce is spent by the first event fire");
        after.NextFireAt.ShouldBeNull();

        // Another event for the same task arms nothing now.
        world.Events.Raise(new ScheduleEvent(ScheduleTriggerEvent.TaskFinished, task.Id.ToString("D"), new Dictionary<string, string?>(), DateTime.UtcNow));
        (await world.Schedules().DispatchEventsAsync(CancellationToken.None)).ShouldBe(0);
    }

    /// <summary>
    /// GitHub #183 meets #185: an 'ask answered' trigger fires from a real ask event. An agent asks alice a question, a schedule
    /// waits for its answer, alice answers through the ask service, and the save's AskAnswered event prompts the orchestrator
    /// with who answered what.
    /// </summary>
    [Test]
    public async Task An_ask_answered_trigger_fires_from_a_real_ask_and_prompts_with_the_answer()
    {
        await using var world = await World.CreateAsync();
        var (agent, sessionId) = await world.SeedAgentAsync("orchestrator", owner: null);
        world.RegisterIdle(sessionId);
        var ask = await world.Asks().CreateAsync(new CreateAskRequest("Ship the release today?", ["alice"],
            Options: [new CreateAskOption("yes", "Ship it"), new CreateAskOption("no", "Wait")]), "release-bot", CancellationToken.None);
        ScheduleTriggers.Catalogue.Single(t => t.Event == ScheduleTriggerEvent.AskAnswered).Live.ShouldBeTrue();

        var created = await world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "", Kind: ScheduleKind.Prompt, Repeat: ScheduleRepeat.Event, Agent: agent.Id.ToString("D"),
            PromptText: "{{ask.answeredBy}} answered \"{{ask.question}}\": {{ask.answer}}",
            TriggerEvent: ScheduleTriggerEvent.AskAnswered, TriggerSubject: ask.Id.ToString("N"), TriggerOnce: true), CancellationToken.None);
        created.TriggerSubject.ShouldBe(ask.Id.ToString("D"));

        var answered = await world.Asks().ActAsync(ask.Id, "alice", new AskActRequest("/no CI is red"), null, CancellationToken.None);
        answered.Applied.ShouldBeTrue();
        answered.Ask.State.ShouldBe(AskState.Answered);

        (await world.Schedules().DispatchEventsAsync(CancellationToken.None)).ShouldBe(1);
        await world.ClaimAndFireAsync(created.Id);
        var message = (await world.QueuedForAsync(sessionId)).ShouldHaveSingleItem();
        message.Body.ShouldContain("alice answered \"Ship the release today?\": no: CI is red");
    }

    [Test]
    public async Task A_byoa_key_schedules_into_its_owners_agent_and_is_refused_another_users()
    {
        await using var world = await World.CreateAsync();
        var (alices, aliceSession) = await world.SeedAgentAsync("alice-bot", owner: "alice");
        var (bobs, _) = await world.SeedAgentAsync("bob-bot", owner: "bob");
        world.RegisterIdle(aliceSession);
        var key = new SchedulePrincipal(ScheduleCreatorKind.ByoaKey, "alice", IsAdmin: false, ByoaKeyId: Guid.NewGuid(),
            Scopes: [ByoaScopes.SchedulesWrite], KeyName: "laptop");

        var mine = await world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "check in", Agent: alices.Id.ToString("D"), PromptText: "how is it going?", InMinutes: 5), CancellationToken.None, key);
        mine.CreatorKind.ShouldBe(ScheduleCreatorKind.ByoaKey);
        mine.CreatorLogin.ShouldBe("alice");
        mine.AgentOwnerLogin.ShouldBeNull("the create answer carries no target navigation");

        var refused = await Should.ThrowAsync<ForbiddenException>(() => world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "poke", Agent: bobs.Id.ToString("D"), PromptText: "hi", InMinutes: 5), CancellationToken.None, key));
        refused.Code.ShouldBe("schedule_target_forbidden");
        refused.Message.ShouldContain("bob-bot belongs to bob");

        // The key sees only its own schedules; an admin sees both owners' agents' schedules.
        await world.Schedules().CreateAsync(new CreateScheduleRequest(Name: "bob's", Agent: bobs.Id.ToString("D"), PromptText: "hi", InMinutes: 5),
            CancellationToken.None);
        (await world.Schedules().ListAsync(null, null, null, null, CancellationToken.None, key)).Select(s => s.Id).ShouldBe([mine.Id]);
        (await world.Schedules().ListAsync(null, null, null, null, CancellationToken.None, SchedulePrincipal.Operator, owner: "bob"))
            .ShouldHaveSingleItem().AgentOwnerLogin.ShouldBe("bob");

        // Delivered when the agent is idle: the fire queues the prompt WhenIdle and the idle session takes it.
        world.Clock.Advance(TimeSpan.FromMinutes(6));
        await world.ClaimAndFireAsync(mine.Id);
        (await world.FiresAsync(mine.Id)).ShouldHaveSingleItem().Outcome.ShouldBe(ScheduleFireOutcome.Delivered);
        (await world.QueuedForAsync(aliceSession)).ShouldHaveSingleItem().Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task A_relative_one_off_from_self_fires_once_thirty_minutes_later()
    {
        await using var world = await World.CreateAsync();
        var (agent, sessionId) = await world.SeedAgentAsync("orchestrator", owner: null);
        world.RegisterIdle(sessionId);
        var orchestrator = new SchedulePrincipal(ScheduleCreatorKind.Task, null, IsAdmin: false, SessionId: sessionId, AgentId: agent.Id);

        var created = await world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "", Agent: "self", PromptText: "check the build", InMinutes: 30), CancellationToken.None, orchestrator);
        created.AgentId.ShouldBe(agent.Id);
        created.CreatorKind.ShouldBe(ScheduleCreatorKind.Task);
        created.CreatorSessionId.ShouldBe(sessionId);
        created.Name.ShouldBe("in 30m: check the build");

        (await world.Schedules().ClaimDueAsync(CancellationToken.None)).ShouldBe(0);
        world.Clock.Advance(TimeSpan.FromMinutes(29));
        (await world.Schedules().ClaimDueAsync(CancellationToken.None)).ShouldBe(0);
        world.Clock.Advance(TimeSpan.FromMinutes(2));
        await world.ClaimAndFireAsync(created.Id);
        (await world.FiresAsync(created.Id)).ShouldHaveSingleItem().Outcome.ShouldBeOneOf([ScheduleFireOutcome.Delivered, ScheduleFireOutcome.Enqueued]);
        world.Clock.Advance(TimeSpan.FromMinutes(60));
        (await world.Schedules().ClaimDueAsync(CancellationToken.None)).ShouldBe(0, "a one-off fires once");
        (await world.QueuedForAsync(sessionId)).ShouldHaveSingleItem().Body.ShouldContain("check the build");
    }

    [Test]
    public async Task Wait_for_idle_holds_the_fire_until_the_turn_ends_and_skip_if_active_skips_after_work()
    {
        await using var world = await World.CreateAsync();
        var (agent, sessionId) = await world.SeedAgentAsync("worker", owner: null);
        world.RegisterIdle(sessionId);
        var idle = await world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "when idle", Agent: agent.Id.ToString("D"), PromptText: "next step", InMinutes: 1, WaitForIdle: true), CancellationToken.None);
        await world.AddTranscriptAsync(sessionId, TranscriptKinds.AssistantText, "working on it");

        world.Clock.Advance(TimeSpan.FromMinutes(5));
        (await world.Schedules().ClaimDueAsync(CancellationToken.None)).ShouldBe(0, "the agent is mid-turn");
        await world.AddTranscriptAsync(sessionId, TranscriptKinds.TurnEnd, null);
        await world.ClaimAndFireAsync(idle.Id);
        (await world.FiresAsync(idle.Id)).ShouldHaveSingleItem().Outcome.ShouldBe(ScheduleFireOutcome.Delivered, "claimed at the idle moment, so delivered at once");

        var quiet = await world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "if nothing happened", Agent: agent.Id.ToString("D"), PromptText: "are you stuck?", InMinutes: 1, SkipIfActive: true), CancellationToken.None);
        await world.AddTranscriptAsync(sessionId, TranscriptKinds.AssistantText, "still going", at: world.Clock.GetUtcNow().UtcDateTime.AddSeconds(5));
        world.Clock.Advance(TimeSpan.FromMinutes(2));
        await world.ClaimAndFireAsync(quiet.Id);
        var skipped = (await world.FiresAsync(quiet.Id)).ShouldHaveSingleItem();
        skipped.Outcome.ShouldBe(ScheduleFireOutcome.SkippedActive);
        skipped.Detail.ShouldNotBeNull().ShouldContain("had activity since");
    }

    [Test]
    public async Task A_finished_creating_task_disables_its_schedules_or_hands_them_over()
    {
        await using var world = await World.CreateAsync();
        var (agent, _) = await world.SeedAgentAsync("orchestrator", owner: null);
        var parent = await world.SeedTaskAsync(AgentTaskStatus.Working);
        var child = await world.SeedTaskAsync(AgentTaskStatus.Working, parent.Id);
        var asChild = new SchedulePrincipal(ScheduleCreatorKind.Task, null, IsAdmin: false, TaskId: child.Id);

        var disable = await world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "disable me", Agent: agent.Id.ToString("D"), PromptText: "x", Repeat: ScheduleRepeat.Interval, EveryMinutes: 60), CancellationToken.None, asChild);
        var handOver = await world.Schedules().CreateAsync(new CreateScheduleRequest(
            Name: "hand me over", Agent: agent.Id.ToString("D"), PromptText: "x", Repeat: ScheduleRepeat.Interval, EveryMinutes: 60,
            OnCreatorEnd: ScheduleCreatorEndPolicy.HandOver), CancellationToken.None, asChild);
        (await world.Schedules().ReconcileCreatorsAsync(CancellationToken.None)).ShouldBe(0, "the task is still working");

        await using (var db = world.Context())
        {
            await db.AgentTasks.Where(t => t.Id == child.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Succeeded));
        }

        (await world.Schedules().ReconcileCreatorsAsync(CancellationToken.None)).ShouldBe(2);
        var disabled = await world.ReloadAsync(disable.Id);
        disabled.Enabled.ShouldBeFalse();
        disabled.CreatorEndNote.ShouldBe($"disabled: creating task {child.Id:D} finished (Succeeded)");
        var passed = await world.ReloadAsync(handOver.Id);
        passed.Enabled.ShouldBeTrue();
        passed.CreatorTaskId.ShouldBe(parent.Id);
        passed.CreatorEndNote.ShouldBe($"handed over to parent task {parent.Id:D}: creating task {child.Id:D} finished (Succeeded)");
        (await world.Schedules().ReconcileCreatorsAsync(CancellationToken.None)).ShouldBe(0, "each end is handled once");
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly IAsyncDisposable _database;
        private readonly ServiceProvider _provider;
        private readonly string _connection;

        private World(IAsyncDisposable database, string connection)
        {
            _database = database;
            _connection = connection;
            Events = new ScheduleEventQueue();
            var capture = new ScheduleEventCapture(Events, TimeProvider.System);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connection, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }).AddInterceptors(capture));
            services.AddSingleton<IEventBus>(new MockEventBus());
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(Options.Create(new SupervisionSettings
            {
                DeliveryVerification = new DeliveryVerificationSettings
                {
                    Enabled = true, EvidenceTimeoutSeconds = 1, PollIntervalMs = 50, PostSubmitAdvanceTimeoutSeconds = 1,
                    TranscriptConfirmTimeoutSeconds = 3, ReEnterIntervalSeconds = 1,
                },
            }));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new DelegationSettings()));
            services.AddSingleton(Options.Create(new AgentSessionSettings()));
            services.AddSingleton(Options.Create(new ScheduleSettings()));
            services.AddSingleton(Options.Create(new DigestSettings { TimeZone = "Europe/London" }));
            services.AddSingleton<AgentSessionRuntime>();
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddSingleton<ScheduleFireQueue>();
            services.AddSingleton(Events);
            services.AddSingleton<OrchestratorControlState>();
            services.AddSingleton<IScheduledCardActions>(new NoCardActions());
            services.AddScoped<IScheduleStore, ScheduleStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<ScheduleService>();
            // GitHub #183: asks, so an ask's answer raises the AskAnswered event through the same save interceptor.
            services.AddSingleton(Options.Create(new AskSettings()));
            services.AddSingleton(Options.Create(new ReviewSettings()));
            services.AddScoped<IAskStore, AskStore>();
            services.AddScoped<AskService>();
            _provider = services.BuildServiceProvider();
            Queue = _provider.GetRequiredService<ScheduleFireQueue>();
            _capture = capture;
        }

        private readonly ScheduleEventCapture _capture;

        public OffsetClock Clock { get; } = new();
        public ScheduleEventQueue Events { get; }
        public ScheduleFireQueue Queue { get; }

        public static async Task<World> CreateAsync()
        {
            var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
            return new World(isolated, isolated.ConnectionString);
        }

        public ScheduleService Schedules() => _provider.CreateScope().ServiceProvider.GetRequiredService<ScheduleService>();

        public AskService Asks() => _provider.CreateScope().ServiceProvider.GetRequiredService<AskService>();

        /// <summary>The session is live and idle: a submitted prompt lands in its transcript and the turn ends (ScheduleSweepTests' RegisterIdle).</summary>
        public void RegisterIdle(Guid sessionId)
        {
            var adapter = new FakeAgentProtocolAdapter();
            adapter.EnableClaudeDialogObservation(_connection, sessionId);
            adapter.OnSubmitted = async submitted =>
            {
                await AddTranscriptAsync(sessionId, TranscriptKinds.UserPrompt, submitted);
                await AddTranscriptAsync(sessionId, TranscriptKinds.TurnEnd, null);
            };
            _provider.GetRequiredService<AgentSessionRuntime>().Register(sessionId, adapter);
        }

        public AppDbContext Context() => new(TestDbFixture.CreateDbContextOptions(_connection, _capture));

        public async Task ClaimAndFireAsync(Guid scheduleId)
        {
            await Schedules().ClaimDueAsync(CancellationToken.None);
            while (Queue.TryDequeue(out var claim))
            {
                if (claim.ScheduleId == scheduleId)
                    await Schedules().FireAsync(claim, CancellationToken.None);
            }
        }

        public async Task<(Agent Agent, Guid SessionId)> SeedAgentAsync(string name, string? owner)
        {
            await using var db = Context();
            var now = DateTime.UtcNow;
            var sessionId = Guid.NewGuid();
            var workspace = Path.Combine(Path.GetTempPath(), $"sched-185-{Guid.NewGuid():N}");
            var agent = new Agent
            {
                Id = Guid.NewGuid(), Name = name, Slug = $"{name}-{Guid.NewGuid():N}"[..20], WorkingDirectory = workspace, Details = "",
                Status = AgentStatus.Idle, Kind = AgentKind.ClaudeCode, AlwaysOn = true, OwnerLogin = owner,
                PersistentSessionId = sessionId.ToString("D"), CreatedAt = now, UpdatedAt = now,
            };
            db.Agents.Add(agent);
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running, Cwd = workspace,
                Cols = 120, Rows = 30, CreatedAt = now, StartedAt = now, LastSeenAt = now,
            });
            await db.SaveChangesAsync();
            return (agent, sessionId);
        }

        public async Task<AgentTask> SeedTaskAsync(AgentTaskStatus status, Guid? parent = null)
        {
            await using var db = Context();
            var id = Guid.NewGuid();
            var task = new AgentTask
            {
                Id = id, RootTaskId = parent ?? id, ParentTaskId = parent, Title = $"build-{id:N}"[..12], Goal = "run the build",
                Kind = parent is null ? AgentTaskKind.Orchestrator : AgentTaskKind.Worker, Role = AgentTaskRole.Custom, Status = status,
                Workspace = WorkspaceMode.Shared, WorkingDirectory = Path.GetTempPath(), CreatedAt = DateTime.UtcNow,
            };
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            return task;
        }

        public async Task AddTranscriptAsync(Guid sessionId, string kind, string? text, DateTime? at = null)
        {
            await using var db = Context();
            var seq = (await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).MaxAsync(t => (long?)t.Sequence)) ?? 0;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = seq + 1, Kind = kind, Text = text,
                Timestamp = at, CreatedAt = at ?? DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        public async Task<Schedule> ReloadAsync(Guid id)
        {
            await using var db = Context();
            return await db.Schedules.AsNoTracking().SingleAsync(s => s.Id == id);
        }

        public async Task<List<ScheduleFire>> FiresAsync(Guid id)
        {
            await using var db = Context();
            return await db.ScheduleFires.AsNoTracking().Where(f => f.ScheduleId == id).OrderBy(f => f.FireNumber).ToListAsync();
        }

        public async Task<List<SessionQueuedMessage>> QueuedForAsync(Guid sessionId)
        {
            await using var db = Context();
            return await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == sessionId).OrderBy(m => m.Sequence).ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _database.DisposeAsync();
        }
    }

    internal sealed class OffsetClock : TimeProvider
    {
        private TimeSpan _offset;
        public void Advance(TimeSpan delta) => _offset += delta;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
    }

    private sealed class NoCardActions : IScheduledCardActions
    {
        public Task<bool> ApplyAutomatedMoveAsync(Guid cardId, CardStatus target, string reason, string movedBy, CancellationToken ct) =>
            throw new InvalidOperationException("No card schedules here.");

        public Task<bool> ReleaseAutoDispatchHoldAsync(Guid cardId, string reason, string actor, CancellationToken ct) =>
            throw new InvalidOperationException("No card schedules here.");

        public Task<SpawnCardResult> SpawnAsync(Guid cardId, SpawnCardRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("No card schedules here.");
    }
}
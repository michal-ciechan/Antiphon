using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="OrchestratorInstructionsService"/>'s reads over an in-memory <see cref="IOrchestratorInstructionsStore"/>
/// (CARD-1729 Phase 9): the SQL literals, the recipient population, the published row and the compaction note.
/// OrchestratorInstructionsRefreshTests keeps the reconcile, write and notice cases on PostgreSQL;
/// Phase9OrchestratorInstructionsStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class OrchestratorInstructionsServiceUnitTests
{
    [Test]
    public async Task The_store_literals_are_the_service_note_header_and_the_orchestrator_bundle()
    {
        await Task.CompletedTask;
        IOrchestratorInstructionsStore.NoteHeader.ShouldBe(OrchestratorInstructionsService.NoteHeader);
        IOrchestratorInstructionsStore.NoteHeader.ShouldBe("[orchestrator-instructions]");
        IOrchestratorInstructionsStore.OrchestratorBundleKey.ShouldBe(InstructionBundles.Orchestrator);
    }

    [Test]
    public async Task The_population_marks_bundles_and_specialists_and_reads_only_named_sessions()
    {
        var store = new FakeStore();
        var standing = Guid.NewGuid();
        var standingSession = Guid.NewGuid();
        var check = Guid.NewGuid();
        var taskSession = Guid.NewGuid();
        store.BundleAgents.Add(standing);
        store.Agents.Add(new OrchestratorInstructionsAgentRow(standing, false, null, standingSession.ToString("D"), PolicyRefreshMode.Auto));
        store.Agents.Add(new OrchestratorInstructionsAgentRow(check, true, StandingSpecialistSeatPolicy.Role, "not-a-guid", null));
        store.Tasks.Add(new OrchestratorInstructionsTask(AgentTaskKind.Orchestrator, AgentTaskStatus.Working, taskSession));
        store.Tasks.Add(new OrchestratorInstructionsTask(AgentTaskKind.Worker, AgentTaskStatus.Dispatched, standingSession));

        var (agents, _, tasks) = await OrchestratorInstructionsService.LoadPopulationAsync(store, OrchestratorInstructionsNotify.All, default);

        agents.ShouldBe([
            new OrchestratorInstructionsAgent(standing, true, false, false, standingSession, PolicyRefreshMode.Auto),
            new OrchestratorInstructionsAgent(check, false, true, true, null, null),
        ]);
        tasks.Count.ShouldBe(2);
        store.SessionReads.ShouldHaveSingleItem().ShouldBe([standingSession, taskSession]);

        var empty = new FakeStore();
        (await OrchestratorInstructionsService.LoadPopulationAsync(empty, OrchestratorInstructionsNotify.All, default)).Sessions.ShouldBeEmpty();
        empty.SessionReads.ShouldBeEmpty("no session is named, so none is read");
    }

    [Test]
    public async Task Only_possible_recipients_need_transcript_activity_but_all_agents_can_veto_a_session()
    {
        var store = new FakeStore();
        var task = Guid.NewGuid();
        var standing = Guid.NewGuid();
        void AddAgent(Guid session, bool bundle = true, bool pool = false, AgentTaskRole? role = null,
            PolicyRefreshMode? mode = null)
        {
            var id = Guid.NewGuid();
            if (bundle) store.BundleAgents.Add(id);
            store.Agents.Add(new OrchestratorInstructionsAgentRow(id, pool, role, session.ToString("D"), mode));
        }
        AddAgent(Guid.NewGuid(), bundle: false);
        AddAgent(Guid.NewGuid(), pool: true);
        AddAgent(Guid.NewGuid(), role: AgentTaskRole.Check);
        AddAgent(Guid.NewGuid(), mode: PolicyRefreshMode.Off);
        AddAgent(standing);
        store.Tasks.Add(new(AgentTaskKind.Worker, AgentTaskStatus.Working, Guid.NewGuid()));
        store.Tasks.Add(new(AgentTaskKind.Orchestrator, AgentTaskStatus.Dispatched, task));
        store.Tasks.Add(new(AgentTaskKind.Orchestrator, AgentTaskStatus.Working, standing));

        var population = await OrchestratorInstructionsService.LoadPopulationAsync(store, OrchestratorInstructionsNotify.All, default);
        population.Agents.Count.ShouldBe(5);
        store.SessionReads.ShouldHaveSingleItem().ShouldBe([standing, task]);

        store.SessionReads.Clear();
        await OrchestratorInstructionsService.LoadPopulationAsync(store, OrchestratorInstructionsNotify.Standing, default);
        store.SessionReads.ShouldHaveSingleItem().ShouldBe([standing]);
    }

    [Test]
    public async Task Read_publishes_the_fleet_row_from_a_scope_or_nothing()
    {
        var store = new FakeStore();
        var service = new OrchestratorInstructionsService(Scopes(store, new DelegationSettings()));
        (await service.ReadAsync()).ShouldBeNull();

        store.State = new OrchestratorInstructionsState { Version = "abcd1234", Revision = 3, Body = "body", WrittenPath = "/x" };
        (await service.ReadAsync()).ShouldBe(new OrchestratorInstructionsPublication("abcd1234", 3,
            OrchestratorInstructionsService.FileText("abcd1234", 3, "body"), "/x"));
    }

    [Test]
    public async Task The_compaction_note_goes_only_to_a_chosen_session_and_a_disabled_feature_reads_nothing()
    {
        var store = new FakeStore();
        var agent = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        store.BundleAgents.Add(agent);
        store.Agents.Add(new OrchestratorInstructionsAgentRow(agent, false, null, sessionId.ToString("D"), null));
        store.Sessions.Add(new OrchestratorInstructionsSession(sessionId, agent, SessionStatus.Running, SessionBackend.PtyHost, null, "v1"));
        var settings = new DelegationSettings();
        await using var provider = Provider(store, settings);

        var note = await OrchestratorInstructionsService.ReadCompactionInstructionsNoteAsync(provider, new AgentSession { Id = sessionId }, default);
        note.ShouldNotBeNull().ShouldContain("/api/orchestrator-instructions");
        (await OrchestratorInstructionsService.ReadCompactionInstructionsNoteAsync(provider, new AgentSession { Id = Guid.NewGuid() }, default))
            .ShouldBeNull();

        settings.OrchestratorInstructions.Enabled = false;
        var reads = store.AgentReads;
        (await OrchestratorInstructionsService.ReadCompactionInstructionsNoteAsync(provider, new AgentSession { Id = sessionId }, default))
            .ShouldBeNull();
        store.AgentReads.ShouldBe(reads);
    }

    private static ServiceProvider Provider(FakeStore store, DelegationSettings settings) => new ServiceCollection()
        .AddSingleton<IOrchestratorInstructionsStore>(store)
        .AddSingleton<IOptions<DelegationSettings>>(Options.Create(settings))
        .BuildServiceProvider();

    private static IServiceScopeFactory Scopes(FakeStore store, DelegationSettings settings) =>
        Provider(store, settings).GetRequiredService<IServiceScopeFactory>();

    private sealed class FakeStore : IOrchestratorInstructionsStore
    {
        public OrchestratorInstructionsState? State { get; set; }
        public List<Guid> BundleAgents { get; } = [];
        public List<OrchestratorInstructionsAgentRow> Agents { get; } = [];
        public List<OrchestratorInstructionsTask> Tasks { get; } = [];
        public List<OrchestratorInstructionsSession> Sessions { get; } = [];
        public List<Guid[]> SessionReads { get; } = [];
        public int AgentReads { get; private set; }

        public Task<OrchestratorInstructionsState?> ReadStateAsync(CancellationToken ct) => Task.FromResult(State);

        public Task<OrchestratorInstructionsState?> FindStateAsync(CancellationToken ct) => Task.FromResult(State);

        public void AddState(OrchestratorInstructionsState row) => State = row;

        public void AddIncident(AgentIncident incident) => throw new NotSupportedException();

        public Task<List<Guid>> ListOrchestratorBundleAgentIdsAsync(CancellationToken ct) => Task.FromResult(BundleAgents.ToList());

        public Task<List<OrchestratorInstructionsAgentRow>> ListAgentsAsync(CancellationToken ct)
        {
            AgentReads++;
            return Task.FromResult(Agents.ToList());
        }

        public Task<List<OrchestratorInstructionsTask>> ListActiveTasksAsync(CancellationToken ct) => Task.FromResult(Tasks.ToList());

        public Task<List<OrchestratorInstructionsSession>> ListSessionsAsync(Guid[] sessionIds, CancellationToken ct)
        {
            SessionReads.Add(sessionIds);
            return Task.FromResult(Sessions.Where(s => sessionIds.Contains(s.Id)).ToList());
        }

        public Task<List<AgentSession>> ListTrackedSessionsAsync(IReadOnlyList<Guid> sessionIds, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<SessionQueuedMessage>> ListPendingNoticesAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Guid?> FindAgentIdBySessionTextAsync(string sessionText, CancellationToken ct) => throw new NotSupportedException();
    }
}

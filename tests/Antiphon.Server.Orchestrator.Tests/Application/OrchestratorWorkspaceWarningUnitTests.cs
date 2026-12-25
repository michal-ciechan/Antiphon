using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="OrchestratorWorkspaceWarningService"/> over an in-memory <see cref="IOrchestratorWorkspaceWarningStore"/>
/// (CARD-1729 Phase 9): the bundle gate, the board and working-directory project resolution, the once-per-fingerprint
/// incident and the swallowed failure. OrchestratorWorkspaceWarningTests keeps the real-checkout cases;
/// Phase9OrchestratorWorkspaceWarningStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class OrchestratorWorkspaceWarningUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 11, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_standing_agent_without_the_orchestrator_bundle_reads_nothing_else_and_unknown_keys_do_not_count()
    {
        var world = new World();
        var agent = world.Agent(boardId: null);
        world.Store.Attachments.Add(new AgentBundleKey(agent.Id, InstructionBundles.BoardApi));
        world.Store.Attachments.Add(new AgentBundleKey(agent.Id, "no-such-bundle"));

        await world.Service.MaybeRaiseForStandingAgentAsync(agent, Guid.NewGuid(), default);

        world.Store.ProjectReads.ShouldBe(0);
        world.Store.Incidents.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_declared_orchestrator_raises_one_incident_per_fingerprint_and_saves_once()
    {
        var world = new World();
        var agent = world.Agent(boardId: null);
        world.Store.Attachments.Add(new AgentBundleKey(agent.Id, InstructionBundles.Orchestrator));
        var sessionId = Guid.NewGuid();

        await world.Service.MaybeRaiseForStandingAgentAsync(agent, sessionId, default);
        await world.Service.MaybeRaiseForOrchestratorTaskAsync(agent, Guid.NewGuid(), default);

        var incident = world.Store.Incidents.ShouldHaveSingleItem();
        incident.AgentId.ShouldBe(agent.Id);
        incident.SessionId.ShouldBe(sessionId);
        incident.Kind.ShouldBe(AgentIncidentKind.OrchestratorWorkspaceUnconfigured);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.CreatedAt.ShouldBe(Now.UtcDateTime);
        incident.FailureReason.ShouldStartWith(OrchestratorWorkspaceWarningService.FingerprintPrefix);
        incident.Message.ShouldEndWith(incident.FailureReason!);
        world.Work.Saves.ShouldBe(1);
        world.Store.WarningChecks.ShouldBe([(agent.Id, incident.FailureReason!), (agent.Id, incident.FailureReason!)]);
    }

    [Test]
    public async Task The_board_project_decides_and_a_missing_board_falls_back_to_the_working_directory()
    {
        var world = new World();
        var acknowledged = world.Project(@"C:\elsewhere", acknowledged: true);
        var board = Guid.NewGuid();
        world.Store.Boards[board] = acknowledged.Id;
        var boarded = world.Agent(boardId: board);
        await world.Service.MaybeRaiseForOrchestratorTaskAsync(boarded, null, default);
        world.Store.Incidents.ShouldBeEmpty("the board's project acknowledged the workspace");
        world.Store.Patterns.ShouldBeEmpty("a found board never reads by working directory");

        var orphan = world.Agent(boardId: Guid.NewGuid());
        world.Project(orphan.WorkingDirectory.ToUpperInvariant() + "/", acknowledged: true);
        world.Project(orphan.WorkingDirectory + "-sibling", acknowledged: true);
        await world.Service.MaybeRaiseForOrchestratorTaskAsync(orphan, null, default);
        world.Store.Patterns.ShouldBe([WorkingDirectoryIdentity.CandidatePattern(orphan.WorkingDirectory)]);
        world.Store.Incidents.ShouldBeEmpty("the same-path project acknowledged it");

        var unmatched = world.Agent(boardId: null, workingDirectory: @"C:\repos\unmatched");
        await world.Service.MaybeRaiseForOrchestratorTaskAsync(unmatched, null, default);
        world.Store.Incidents.ShouldHaveSingleItem().AgentId.ShouldBe(unmatched.Id);
    }

    [Test]
    public async Task A_store_failure_is_logged_and_never_fails_the_launch()
    {
        var world = new World();
        world.Store.Throw = true;
        var agent = world.Agent(boardId: null);

        await world.Service.MaybeRaiseForOrchestratorTaskAsync(agent, null, default);

        world.Work.Saves.ShouldBe(0);
    }

    private sealed class World
    {
        public FakeStore Store { get; } = new();
        public CountingWork Work { get; } = new();
        public OrchestratorWorkspaceWarningService Service { get; }

        public World() => Service = new OrchestratorWorkspaceWarningService(
            Store, Work, new UnconfiguredWorkspaceProbe(), new FakeTimeProvider(Now),
            NullLogger<OrchestratorWorkspaceWarningService>.Instance);

        public Agent Agent(Guid? boardId, string? workingDirectory = null)
        {
            var id = Guid.NewGuid();
            return new Agent
            {
                Id = id, Name = $"oww-{id:N}"[..12], Slug = $"oww-{id:N}"[..12], BoardId = boardId,
                WorkingDirectory = workingDirectory ?? $@"C:\repos\oww-{id:N}", Details = "unit",
                Kind = AgentKind.ClaudeCode, CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime,
            };
        }

        public Project Project(string path, bool acknowledged)
        {
            var project = new Project
            {
                Id = Guid.NewGuid(), Name = path, GitRepositoryUrl = "https://example.test/x.git", LocalRepositoryPath = path,
                OrchestratorWorkspaceAcknowledgedAt = acknowledged ? Now.UtcDateTime : null,
            };
            Store.Projects.Add(project);
            return project;
        }
    }

    private sealed class FakeStore : IOrchestratorWorkspaceWarningStore
    {
        public List<AgentBundleKey> Attachments { get; } = [];
        public Dictionary<Guid, Guid> Boards { get; } = [];
        public List<Project> Projects { get; } = [];
        public List<AgentIncident> Incidents { get; } = [];
        public List<string> Patterns { get; } = [];
        public List<(Guid AgentId, string Key)> WarningChecks { get; } = [];
        public int ProjectReads { get; private set; }
        public bool Throw { get; set; }

        public Task<List<AgentBundleKey>> ReadBundleAttachmentsAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult(Attachments.Where(a => a.AgentId == agentId).ToList());

        public Task<(bool Found, Guid ProjectId)> ReadBoardProjectAsync(Guid boardId, CancellationToken ct)
        {
            ProjectReads++;
            if (Throw)
                throw new InvalidOperationException("store down");
            return Task.FromResult(Boards.TryGetValue(boardId, out var project) ? (true, project) : (false, Guid.Empty));
        }

        public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct) =>
            Task.FromResult(Projects.FirstOrDefault(p => p.Id == projectId));

        public Task<List<Project>> ListRepositoryPathCandidatesAsync(string pattern, CancellationToken ct)
        {
            ProjectReads++;
            if (Throw)
                throw new InvalidOperationException("store down");
            Patterns.Add(pattern);
            // A superset, as the SQL prefilter is: the service must refine it.
            return Task.FromResult(Projects.ToList());
        }

        public Task<bool> HasWarningAsync(Guid agentId, string key, CancellationToken ct)
        {
            WarningChecks.Add((agentId, key));
            return Task.FromResult(Incidents.Any(i => i.AgentId == agentId && i.FailureReason == key));
        }

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);
    }

    private sealed class UnconfiguredWorkspaceProbe : IOrchestratorWorkspaceProbe
    {
        public Task<OrchestratorWorkspaceDirectoryFacts> GatherAsync(
            string directory, OrchestratorWorkspaceCli cli, CancellationToken cancellationToken) =>
            Task.FromResult(new OrchestratorWorkspaceDirectoryFacts(
                directory, Marker: null, ResolvedCheckout: null, CheckoutExists: false,
                DirectoryGitToplevel: directory, CheckoutGitToplevel: null, ContextFileExists: false,
                ContextFileNamesCheckoutAgents: false, GitRootHasInstructionArtifacts: false));

        public OrchestratorWorkspaceHomeState ReadHomeFromProfile(string directory) =>
            OrchestratorWorkspaceHomeState.None;
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();

        public void Discard() => throw new NotSupportedException();
    }
}

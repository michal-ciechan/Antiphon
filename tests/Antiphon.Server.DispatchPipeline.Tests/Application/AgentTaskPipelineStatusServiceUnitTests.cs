using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentTaskPipelineStatusService"/> over an in-memory <see cref="IAgentTaskPipelineStatusStore"/>
/// (CARD-1729 Phase 9): an unknown project is refused before any other read, and a queued worktree task whose
/// card has a sibling with a pending land reports that sibling, read through the store's sibling and hold reads.
/// AgentTaskPipelineStatusTests and the other pipeline classes cover the projection on PostgreSQL and
/// Phase9AgentTaskPipelineStatusStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentTaskPipelineStatusServiceUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task An_unknown_project_is_refused_before_any_other_read()
    {
        var store = new FakeStore { ProjectExists = false };
        var projectId = Guid.NewGuid();

        await Should.ThrowAsync<NotFoundException>(() =>
            Service(store).GetAsync(new PipelineScope(PipelineScopeKind.Project, projectId), default));

        store.Reads.ShouldBe([$"project {projectId}"]);
    }

    [Test]
    public async Task A_queued_worktree_task_names_the_card_sibling_whose_land_is_pending()
    {
        var cardId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var queued = Row(AgentTaskRole.Code, AgentTaskStatus.Queued, cardId);
        var sibling = new AgentTaskPipelineSiblingLandRow(Guid.NewGuid(), "sibling plan", cardId, Now.AddMinutes(-5));
        var store = new FakeStore
        {
            Open = [queued],
            BoundStages = [queued],
            Cards = new()
            {
                [cardId] = new AgentTaskPipelineCardRow(cardId, boardId, "CARD-0001", "card", CardStatus.InProgress,
                    null, CardImportance.Normal, CardUrgency.Normal, null, 1, Now),
            },
            SiblingLands = [sibling],
        };

        var dto = await Service(store).GetAsync(default);

        var row = dto.Stages.Single(s => s.Role == AgentTaskRole.Code).Queued.Single();
        row.TaskId.ShouldBe(queued.Id);
        row.QueueReason.ShouldBe(AgentTaskPipelineStatusService.QueueReasonSiblingLandInFlight);
        row.HeldBy.Single().ShouldBe(new Antiphon.Server.Application.Dtos.AgentTaskPipelineHolderDto(
            sibling.Id, DelegationReportFormatter.Short(sibling.Id), "sibling plan"));
        store.Reads.ShouldContain($"siblings {cardId}");
        store.Reads.ShouldContain($"holds {queued.Id}");
        store.Reads.ShouldNotContain(r => r.StartsWith("project", StringComparison.Ordinal));
        store.Reads.ShouldNotContain(r => r.StartsWith("count", StringComparison.Ordinal));
    }

    private static AgentTaskPipelineStatusService Service(FakeStore store)
    {
        var options = Options.Create(new DelegationSettings());
        return new AgentTaskPipelineStatusService(
            store, options, new AreaMapLoader(options, NullLogger<AreaMapLoader>.Instance), TimeProvider.System);
    }

    private static AgentTaskPipelineTaskRow Row(AgentTaskRole role, AgentTaskStatus status, Guid cardId) => new(
        Guid.NewGuid(), "queued code", role, status, cardId, null, AgentKind.ClaudeCode, AgentModelLevel.Medium,
        Now.AddMinutes(-10), null, null, null, Path.GetTempPath(), Path.GetTempPath(), null, WorkspaceMode.Worktree,
        null, null, null);

    private sealed class FakeStore : IAgentTaskPipelineStatusStore
    {
        public bool ProjectExists { get; init; } = true;
        public List<AgentTaskPipelineTaskRow> Open { get; init; } = [];
        public List<AgentTaskPipelineTaskRow> BoundStages { get; init; } = [];
        public Dictionary<Guid, AgentTaskPipelineCardRow> Cards { get; init; } = [];
        public List<AgentTaskPipelineSiblingLandRow> SiblingLands { get; init; } = [];
        public List<string> Reads { get; } = [];

        public ISessionRunnerCatalogueStore Catalogue => throw new InvalidOperationException("no runner directory");

        public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct)
        {
            Reads.Add($"project {projectId}");
            return Task.FromResult(ProjectExists);
        }

        public Task<List<AgentTaskPipelineTaskRow>> ListOpenTasksAsync(CancellationToken ct)
        {
            Reads.Add("open");
            return Task.FromResult(Open.ToList());
        }

        public Task<List<Guid>> ListStageProjectIdsAsync(CancellationToken ct)
        {
            Reads.Add("stage projects");
            return Task.FromResult(new List<Guid>());
        }

        public Task<List<AgentTaskPipelineTaskRow>> ListStagesOfOpenCardsAsync(CancellationToken ct)
        {
            Reads.Add("stages");
            return Task.FromResult(BoundStages.ToList());
        }

        public Task<Dictionary<Guid, AgentTaskPipelineCardRow>> LoadCardsAsync(List<Guid> cardIds, CancellationToken ct)
        {
            Reads.Add("cards");
            return Task.FromResult(Cards.Where(c => cardIds.Contains(c.Key)).ToDictionary());
        }

        public Task<AgentTaskPipelineBacklog> SelectBacklogAsync(
            PipelineScope scope, DateTime asOf, CancellationToken ct)
        {
            Reads.Add("backlog");
            return Task.FromResult(new AgentTaskPipelineBacklog(
                [], [], new Dictionary<Guid, IReadOnlyList<string>>(), []));
        }

        public Task<Dictionary<Guid, Guid>> LoadBoardProjectsAsync(List<Guid> boardIds, CancellationToken ct)
        {
            Reads.Add("boards");
            return Task.FromResult(new Dictionary<Guid, Guid>());
        }

        public Task<List<RoutingPin>> ListActivePinsAsync(DateTime asOf, CancellationToken ct)
        {
            Reads.Add("pins");
            return Task.FromResult(new List<RoutingPin>());
        }

        public Task<int> CountLiveSessionsAsync(string host, CancellationToken ct)
        {
            Reads.Add($"count sessions {host}");
            return Task.FromResult(0);
        }

        public Task<int> CountPendingLaunchesAsync(string host, CancellationToken ct)
        {
            Reads.Add($"count pending {host}");
            return Task.FromResult(0);
        }

        public Task<List<AgentTaskPipelineHoldEventRow>> ListHoldEventsAsync(List<Guid> ids, CancellationToken ct)
        {
            Reads.Add($"holds {string.Join(",", ids)}");
            return Task.FromResult(new List<AgentTaskPipelineHoldEventRow>());
        }

        public Task<List<AgentTaskPipelineRunningLandRow>> ListRunningLandsAsync(CancellationToken ct)
        {
            Reads.Add("lands");
            return Task.FromResult(new List<AgentTaskPipelineRunningLandRow>());
        }

        public Task<Dictionary<Guid, string>> LoadTitlesAsync(List<Guid> distinct, CancellationToken ct)
        {
            Reads.Add("titles");
            return Task.FromResult(new Dictionary<Guid, string>());
        }

        public Task<List<AgentTaskPipelineSiblingLandRow>> ListSiblingLandsAsync(List<Guid> cardIds, CancellationToken ct)
        {
            Reads.Add($"siblings {string.Join(",", cardIds)}");
            return Task.FromResult(SiblingLands.Where(s => cardIds.Contains(s.CardId)).ToList());
        }

        public Task<List<AgentTaskPipelineActivityRow>> ListActivityAsync(List<Guid> sessionIds, CancellationToken ct)
        {
            Reads.Add("activity");
            return Task.FromResult(new List<AgentTaskPipelineActivityRow>());
        }
    }
}

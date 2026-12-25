using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ProjectCascade"/>'s statement order and conditions over a recording <see cref="IProjectCascadeStore"/>
/// (CARD-1729 Phase 9), and the current-generation expectation-hold refusal before and after the nudge delete. The
/// project and board delete classes keep the end-to-end cascades; Phase9ProjectCascadeStoreTests covers the statements.
/// </summary>
[Category("Unit")]
public sealed class ProjectCascadeUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Generation = new(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task No_boards_runs_nothing()
    {
        var store = new RecordingStore();
        await ProjectCascade.DeleteBoardsAsync(store, [], Now, default);
        store.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task Boards_with_cards_run_every_statement_leaf_first()
    {
        var store = new RecordingStore { CardIds = [Guid.NewGuid()], RunIds = [Guid.NewGuid()], AttemptIds = [Guid.NewGuid()] };
        await ProjectCascade.DeleteBoardsAsync(store, [Guid.NewGuid()], Now, default);

        store.Calls.ShouldBe([
            "cards", "lock-nudges", "runs", "attempts", "detach-cards", "clear-run-stages", "unpin-agents",
            "board-evidence", "card-leaves", "delete-nudges", "card-sessions-and-cards", "revoke-board-capabilities", "board-rows",
        ]);
    }

    [Test]
    public async Task Boards_without_cards_or_runs_skip_the_card_statements()
    {
        var store = new RecordingStore();
        await ProjectCascade.DeleteBoardsAsync(store, [Guid.NewGuid()], Now, default);
        store.Calls.ShouldBe(["cards", "lock-nudges", "runs", "attempts", "unpin-agents", "board-evidence", "revoke-board-capabilities", "board-rows"]);

        var noRuns = new RecordingStore { CardIds = [Guid.NewGuid()] };
        await ProjectCascade.DeleteBoardsAsync(noRuns, [Guid.NewGuid()], Now, default);
        noRuns.Calls.ShouldNotContain("clear-run-stages");
        noRuns.Calls.ShouldContain("detach-cards");
    }

    [Test]
    public async Task A_current_generation_hold_refuses_before_anything_changes_and_a_raced_one_after_the_delete()
    {
        var session = Guid.NewGuid();
        var locked = new RecordingStore { CardIds = [Guid.NewGuid()], Locked = [Holding(session, Generation)] };
        locked.Generations[session] = Generation;
        var refused = await Should.ThrowAsync<ConflictException>(() => ProjectCascade.DeleteBoardsAsync(locked, [Guid.NewGuid()], Now, default));
        refused.Code.ShouldBe("project_delete_blocked_by_expectation_hold");
        refused.Message.ShouldContain(ExpectationHoldAudit.ReleaseRoute(session));
        locked.Calls.ShouldBe(["cards", "lock-nudges", "generations"]);

        var raced = new RecordingStore { CardIds = [Guid.NewGuid()], Deleted = [Holding(session, Generation)] };
        raced.Generations[session] = Generation;
        await Should.ThrowAsync<ConflictException>(() => ProjectCascade.DeleteBoardsAsync(raced, [Guid.NewGuid()], Now, default));
        raced.Calls[^1].ShouldBe("generations");
        raced.Calls.ShouldNotContain("card-sessions-and-cards");

        var stale = new RecordingStore { CardIds = [Guid.NewGuid()], Locked = [Holding(session, Generation.AddHours(-1))] };
        stale.Generations[session] = Generation;
        await ProjectCascade.DeleteBoardsAsync(stale, [Guid.NewGuid()], Now, default);
        stale.Calls[^1].ShouldBe("board-rows", "an earlier generation holds nothing");
    }

    [Test]
    public async Task Measure_and_project_evidence_delegate_to_the_store()
    {
        var store = new RecordingStore();
        var projectId = Guid.NewGuid();
        (await ProjectCascade.MeasureAsync(store, projectId, default)).ShouldBe(new ProjectImpactCounts(1, 2, 3, 4, 5, 6));
        await ProjectCascade.DeleteProjectEvidenceAsync(store, projectId, Now, default);
        store.Calls.ShouldBe(["measure", "revoke-project-capabilities", "project-evidence"]);
    }

    private static ExpectationNudge Holding(Guid session, DateTime generation) => new()
    {
        Id = Guid.NewGuid(), DestinationSessionId = session, DestinationGeneration = generation,
        AttemptState = ExpectationAttemptState.Unconfirmed,
    };

    private sealed class RecordingStore : IProjectCascadeStore
    {
        public List<string> Calls { get; } = [];
        public List<Guid> CardIds { get; init; } = [];
        public List<Guid> RunIds { get; init; } = [];
        public List<Guid> AttemptIds { get; init; } = [];
        public List<ExpectationNudge> Locked { get; init; } = [];
        public List<ExpectationNudge> Deleted { get; init; } = [];
        public Dictionary<Guid, DateTime> Generations { get; } = [];

        private Task Call(string name)
        {
            Calls.Add(name);
            return Task.CompletedTask;
        }

        private Task<T> Call<T>(string name, T value)
        {
            Calls.Add(name);
            return Task.FromResult(value);
        }

        public Task<ProjectImpactCounts> MeasureAsync(Guid projectId, CancellationToken ct) =>
            Call("measure", new ProjectImpactCounts(1, 2, 3, 4, 5, 6));
        public Task<List<Guid>> ReadCardIdsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct) => Call("cards", CardIds);
        public Task<List<ExpectationNudge>> LockAuditNudgesAsync(List<Guid> cardIds, CancellationToken ct) => Call("lock-nudges", Locked);
        public Task<Dictionary<Guid, DateTime>> ReadSessionGenerationsAsync(Guid[] sessionIds, CancellationToken ct) =>
            Call("generations", Generations);
        public Task<List<Guid>> ReadRunIdsAsync(List<Guid> cardIds, CancellationToken ct) => Call("runs", RunIds);
        public Task<List<Guid>> ReadAttemptIdsAsync(List<Guid> cardIds, CancellationToken ct) => Call("attempts", AttemptIds);
        public Task DetachCardsAsync(List<Guid> cardIds, CancellationToken ct) => Call("detach-cards");
        public Task ClearRunStagesAsync(List<Guid> runIds, CancellationToken ct) => Call("clear-run-stages");
        public Task UnpinAgentsAsync(IReadOnlyList<Guid> boardIds, List<Guid> cardIds, CancellationToken ct) => Call("unpin-agents");
        public Task DeleteBoardPipelineEvidenceAsync(IReadOnlyList<Guid> boardIds, List<Guid> cardIds, CancellationToken ct) =>
            Call("board-evidence");
        public Task DeleteCardLeavesAsync(List<Guid> cardIds, List<Guid> runIds, List<Guid> attemptIds, CancellationToken ct) =>
            Call("card-leaves");
        public Task<List<ExpectationNudge>> DeleteAuditNudgesAsync(List<Guid> cardIds, CancellationToken ct) =>
            Call("delete-nudges", Deleted);
        public Task DeleteCardSessionsAndCardsAsync(List<Guid> cardIds, CancellationToken ct) => Call("card-sessions-and-cards");
        public Task DeleteBoardRowsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct) => Call("board-rows");
        public Task<int> RevokeBoardCapabilitiesAsync(IReadOnlyList<Guid> boardIds, DateTime now, CancellationToken ct) =>
            Call("revoke-board-capabilities", 0);
        public Task<int> RevokeProjectCapabilitiesAsync(Guid projectId, DateTime now, CancellationToken ct) =>
            Call("revoke-project-capabilities", 0);
        public Task DeleteProjectPipelineEvidenceAsync(Guid projectId, CancellationToken ct) => Call("project-evidence");
    }
}

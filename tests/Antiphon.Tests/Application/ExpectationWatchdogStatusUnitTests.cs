using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ExpectationWatchdogStatusService"/> over an in-memory <see cref="IExpectationWatchdogStatusStore"/>
/// (CARD-1729 Phase 9): a missing board is a 404 after one read, and a board without a directive is a disabled status
/// that reads nothing more (the observation adapter is never reached, so none is supplied). ExpectationStatusTests keeps
/// the directive cases on PostgreSQL (the adapter reads the database); Phase9ExpectationWatchdogStatusStoreTests covers
/// the queries.
/// </summary>
[Category("Unit")]
public sealed class ExpectationWatchdogStatusUnitTests
{
    [Test]
    public async Task A_missing_board_is_not_found_after_one_read()
    {
        var store = new FakeStore();
        var board = Guid.NewGuid();

        await Should.ThrowAsync<NotFoundException>(() => Service(store).GetAsync(board, 0, 20, default));

        store.Calls.ShouldBe(["board:" + board]);
    }

    [Test]
    public async Task A_board_without_a_directive_is_disabled_and_reads_nothing_more()
    {
        var board = Guid.NewGuid();
        var store = new FakeStore { Board = board };

        var status = await Service(store, new ExpectationDirectiveSettings { Id = "other", BoardId = Guid.NewGuid() })
            .GetAsync(board, 5, 7, default);

        status.BoardId.ShouldBe(board);
        status.Enabled.ShouldBeFalse();
        status.DirectiveId.ShouldBeNull();
        status.ConfigDigest.ShouldBeNull();
        status.ConfigurationFaults.ShouldBeEmpty();
        status.Lanes.ShouldBeEmpty();
        status.Episodes.ShouldBeEmpty();
        status.Nudges.ShouldBeEmpty();
        (status.Skip, status.Take, status.HasMore).ShouldBe((5, 7, false));
        store.Calls.ShouldBe(["board:" + board]);
    }

    private static ExpectationWatchdogStatusService Service(FakeStore store, params ExpectationDirectiveSettings[] directives) =>
        new(store, null!, Options.Create(new ExpectationWatchdogSettings { Enabled = true, Directives = [.. directives] }),
            new FakeTimeProvider());

    private sealed class FakeStore : IExpectationWatchdogStatusStore
    {
        public Guid Board { get; init; }
        public List<string> Calls { get; } = [];

        public Task<Guid> FindBoardIdAsync(Guid boardId, CancellationToken ct)
        {
            Calls.Add("board:" + boardId);
            return Task.FromResult(boardId == Board ? Board : Guid.Empty);
        }

        public Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing,
            CancellationToken ct) => throw Unexpected();

        public Task<ExpectationWatchState?> FindWatchStateAsync(string directiveId, CancellationToken ct) => throw Unexpected();

        public Task<List<ExpectationStatusEpisode>> ListEpisodesAsync(string directiveId, int skip, int take, CancellationToken ct) =>
            throw Unexpected();

        public Task<List<ExpectationStatusNudge>> ListNudgesAsync(string directiveId, int skip, int take, CancellationToken ct) =>
            throw Unexpected();

        public Task<List<Guid>> ListBoardCardIdsAsync(Guid boardId, CancellationToken ct) => throw Unexpected();

        public Task<List<ExpectationStatusTaskRow>> ListCardTasksAsync(List<Guid> cardIds, CancellationToken ct) =>
            throw Unexpected();

        private static InvalidOperationException Unexpected() => new("The status read must stop after the board read.");
    }
}

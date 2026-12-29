using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.ApiKeys;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0347 S1: per-card GitHub state push over the in-memory card store (CARD-1729 Phase 9). The card load and the
/// end-to-end save stay on PostgreSQL in <see cref="TrackerCardStatePushServiceTests"/> and the Persistence store test.
/// </summary>
[Category("Unit")]
public class TrackerCardStatePushServiceUnitTests
{
    [Test]
    public async Task Canceled_closes_as_not_planned()
    {
        var clock = NewClock();
        var world = new World();
        var graph = world.SeedLinked(clock);
        graph.Card.BoardColumnId = graph.DoneColumn.Id;
        graph.Card.BoardColumn = graph.DoneColumn;
        graph.Card.Status = CardStatus.Canceled;
        graph.Card.CompletedAt = clock.GetUtcNow().UtcDateTime;

        var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
        {
            Candidates = [Issue("acme/app#1", "open", "Title", "Body", [])]
        };
        var result = await world.NewSut(fake, clock).PushForCardAsync(graph.Card.Id, CancellationToken.None);

        result!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Closed);
        fake.SetStateCalls.Single().StateReason.ShouldBe("not_planned");
        fake.PostCommentCalls.Single().Body.ShouldStartWith(
            $"Card {graph.Card.Identifier} closed as **Canceled** on Antiphon.");
    }

    /// <summary>CARD-2879: moving a card back ends an earlier refusal; a refusal here is for the next full sync to write down.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_move_clears_an_earlier_refusal_and_writes_none(bool finished)
    {
        var clock = NewClock();
        var world = new World();
        var graph = world.SeedLinked(clock);
        var issueRef = graph.Card.ExternalIssueRef!;
        var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues) { Candidates = [Issue("acme/app#1", "open", "Title", "Body", [])] };
        if (finished)
        {
            graph.Card.BoardColumnId = graph.DoneColumn.Id;
            graph.Card.BoardColumn = graph.DoneColumn;
            graph.Card.Status = CardStatus.Done;
            fake.Fault = _ => new HttpRequestException("no", null, System.Net.HttpStatusCode.Forbidden);
        }
        else
        {
            issueRef.PushRefusedAt = clock.GetUtcNow().UtcDateTime;
            issueRef.PushRefusal = "no permission";
        }

        var result = await world.NewSut(fake, clock).PushForCardAsync(graph.Card.Id, CancellationToken.None);

        result!.Outcome.ShouldBe(finished ? TrackerCardStatePushOutcome.Failed : TrackerCardStatePushOutcome.InSync);
        (issueRef.PushRefusedAt, issueRef.PushRefusal).ShouldBe((null, null));
    }

    [Test]
    public async Task Cursor_already_closed_is_InSync_with_zero_writes()
    {
        var clock = NewClock();
        var world = new World();
        var graph = world.SeedLinked(clock);
        graph.Card.BoardColumnId = graph.DoneColumn.Id;
        graph.Card.BoardColumn = graph.DoneColumn;
        graph.Card.Status = CardStatus.Done;
        graph.Card.ExternalIssueRef!.LastKnownExternalState = "closed";

        var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
        {
            Candidates = [Issue("acme/app#1", "closed", "Title", "Body", ["status:done"])]
        };
        var result = await world.NewSut(fake, clock).PushForCardAsync(graph.Card.Id, CancellationToken.None);

        result!.Outcome.ShouldBe(TrackerCardStatePushOutcome.InSync);
        fake.WriteCallCount.ShouldBe(0);
    }

    [Test]
    public async Task Fresh_reopen_revision_reopens_then_second_call_is_InSync()
    {
        var clock = NewClock();
        var world = new World();
        var graph = world.SeedLinked(clock);
        graph.Card.ExternalIssueRef!.LastKnownExternalState = "closed";
        graph.Card.Revisions.Add(new CardRevision
        {
            Id = Guid.NewGuid(),
            CardId = graph.Card.Id,
            RevisionNumber = ++graph.Card.RevisionCount,
            Kind = CardRevisionKind.Reopen,
            Reason = "continue work",
            EditedBy = "operator",
            CreatedAt = clock.GetUtcNow().UtcDateTime,
            Card = graph.Card
        });

        var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
        {
            Candidates = [Issue("acme/app#1", "closed", "Title", "Body", ["status:done"])]
        };
        var sut = world.NewSut(fake, clock);
        var first = await sut.PushForCardAsync(graph.Card.Id, CancellationToken.None);

        first!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Reopened);
        fake.PostCommentCalls.Single().Body.ShouldStartWith(
            $"Card {graph.Card.Identifier} reopened on Antiphon.");
        fake.SetStateCalls.Single().State.ShouldBe("open");
        fake.SetStateCalls.Single().StateReason.ShouldBe("reopened");

        fake.ClearWriteCounters();
        var second = await sut.PushForCardAsync(graph.Card.Id, CancellationToken.None);
        second!.Outcome.ShouldBe(TrackerCardStatePushOutcome.InSync);
        fake.WriteCallCount.ShouldBe(0);
    }

    [Test]
    public async Task ThrowOnPostComment_is_Failed_without_SetState_and_cursor_stays_open()
    {
        var clock = NewClock();
        var world = new World();
        var graph = world.SeedLinked(clock);
        graph.Card.BoardColumnId = graph.DoneColumn.Id;
        graph.Card.BoardColumn = graph.DoneColumn;
        graph.Card.Status = CardStatus.Done;

        var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
        {
            Candidates = [Issue("acme/app#1", "open", "Title", "Body", [])],
            ThrowOnPostComment = true
        };
        var result = await world.NewSut(fake, clock).PushForCardAsync(graph.Card.Id, CancellationToken.None);

        result!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Failed);
        result.Reason.ShouldNotBeNullOrWhiteSpace();
        fake.SetStateCalls.ShouldBeEmpty();

        world.Store.Saves.ShouldBe(0);
        world.Store.Committed(graph.Card.Id)!.LastKnownExternalState.ShouldBe("open");
    }

    [Test]
    public async Task HangOnSetState_times_out_and_leaves_the_card_row_untouched()
    {
        var clock = NewClock();
        var world = new World();
        var graph = world.SeedLinked(clock);
        graph.Card.BoardColumnId = graph.DoneColumn.Id;
        graph.Card.BoardColumn = graph.DoneColumn;
        graph.Card.Status = CardStatus.Done;

        var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
        {
            Candidates = [Issue("acme/app#1", "open", "Title", "Body", [])],
            HangOnSetState = true
        };
        var sut = world.NewSut(fake, clock, new TrackerSettings { CardStatePushTimeoutSeconds = 1 });
        var sw = Stopwatch.StartNew();
        var result = await sut.PushForCardAsync(graph.Card.Id, CancellationToken.None);
        sw.Stop();

        result!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Failed);
        result.Reason.ShouldBe("timeout");
        sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3));
        fake.SetStateCalls.ShouldBeEmpty();

        world.Store.Saves.ShouldBe(0);
        var committed = world.Store.Committed(graph.Card.Id)!;
        committed.LastKnownExternalState.ShouldBe("open");
        committed.LastOutboundSyncedAt.ShouldBeNull();
    }

    [Test]
    public async Task Guards_unlinked_read_only_inactive_and_unresolved_token()
    {
        var clock = NewClock();
        var world = new World();

        var unlinked = world.SeedLinked(clock, linked: false);
        var github = new FakeBidirectionalTracker(TrackerKind.GitHubIssues);
        (await world.NewSut(github, clock).PushForCardAsync(unlinked.Card.Id, CancellationToken.None))
            .ShouldBeNull();
        github.WriteCallCount.ShouldBe(0);

        var jiraGraph = world.SeedLinked(clock, externalId: "acme/app#2");
        jiraGraph.Board.TrackerKind = TrackerKind.Jira;
        jiraGraph.Board.WorkflowDefinitions.Single().Content = """
            ---
            tracker:
              kind: jira
              project: TEST
            ---
            Work.
            """;
        jiraGraph.Card.BoardColumnId = jiraGraph.DoneColumn.Id;
        jiraGraph.Card.BoardColumn = jiraGraph.DoneColumn;
        jiraGraph.Card.Status = CardStatus.Done;
        var jira = new ReadOnlyTracker(TrackerKind.Jira);
        var jiraResult = await world.NewSut(jira, clock).PushForCardAsync(jiraGraph.Card.Id, CancellationToken.None);
        jiraResult!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Skipped);
        jiraResult.Reason.ShouldBe("tracker_read_only");

        var internalGraph = world.SeedLinked(clock, externalId: "acme/app#3");
        internalGraph.Board.TrackerKind = TrackerKind.Internal;
        internalGraph.Card.BoardColumnId = internalGraph.DoneColumn.Id;
        internalGraph.Card.BoardColumn = internalGraph.DoneColumn;
        internalGraph.Card.Status = CardStatus.Done;
        var internalFake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues);
        var internalResult = await world.NewSut(internalFake, clock)
            .PushForCardAsync(internalGraph.Card.Id, CancellationToken.None);
        internalResult!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Skipped);
        internalResult.Reason.ShouldBe("tracker_inactive");
        internalFake.WriteCallCount.ShouldBe(0);

        var tokenGraph = world.SeedLinked(clock, externalId: "acme/app#4");
        tokenGraph.Board.WorkflowDefinitions.Single().Content = """
            ---
            tracker:
              kind: github_issues
              repository: acme/app
              token_key: missing-c0347-key
              active_states: [open]
            ---
            Work.
            """;
        tokenGraph.Card.BoardColumnId = tokenGraph.DoneColumn.Id;
        tokenGraph.Card.BoardColumn = tokenGraph.DoneColumn;
        tokenGraph.Card.Status = CardStatus.Done;
        var tokenFake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
        {
            Candidates = [Issue("acme/app#1", "open", "Title", "Body", [])]
        };
        var tokenResult = await world.NewSut(tokenFake, clock)
            .PushForCardAsync(tokenGraph.Card.Id, CancellationToken.None);
        tokenResult!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Skipped);
        tokenResult.Reason.ShouldBe("token_unresolved");
        tokenFake.WriteCallCount.ShouldBe(0);
        world.Store.Saves.ShouldBe(0);
    }

    [Test]
    public async Task Switch_off_is_disabled_with_zero_writes()
    {
        var clock = NewClock();
        var world = new World();
        var graph = world.SeedLinked(clock);
        graph.Card.BoardColumnId = graph.DoneColumn.Id;
        graph.Card.BoardColumn = graph.DoneColumn;
        graph.Card.Status = CardStatus.Done;

        var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
        {
            Candidates = [Issue("acme/app#1", "open", "Title", "Body", [])]
        };
        var result = await world.NewSut(
                fake, clock, new TrackerSettings { PushStateOnCardTransition = false })
            .PushForCardAsync(graph.Card.Id, CancellationToken.None);

        result!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Skipped);
        result.Reason.ShouldBe("disabled");
        fake.WriteCallCount.ShouldBe(0);
    }

    [Test]
    public async Task Running_board_is_sync_running_with_zero_writes()
    {
        var clock = NewClock();
        var world = new World();
        var graph = world.SeedLinked(clock);
        graph.Card.BoardColumnId = graph.DoneColumn.Id;
        graph.Card.BoardColumn = graph.DoneColumn;
        graph.Card.Status = CardStatus.Done;

        TrackerBidirectionalSyncService.TryHoldRunning(graph.Board.Id).ShouldBeTrue();
        try
        {
            var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
            {
                Candidates = [Issue("acme/app#1", "open", "Title", "Body", [])]
            };
            var result = await world.NewSut(fake, clock)
                .PushForCardAsync(graph.Card.Id, CancellationToken.None);

            result!.Outcome.ShouldBe(TrackerCardStatePushOutcome.Skipped);
            result.Reason.ShouldBe("sync_running");
            fake.WriteCallCount.ShouldBe(0);
        }
        finally
        {
            TrackerBidirectionalSyncService.ReleaseRunning(graph.Board.Id);
        }
    }

    private static FakeTimeProvider NewClock() => new(new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero));

    /// <summary>One unit of work over the in-memory card store, as one scoped context is in production.</summary>
    private sealed class World
    {
        public World()
        {
            UnitOfWork = new InMemoryDatabase().OpenUnitOfWork();
            Store = new InMemoryTrackerCardStatePushStore(UnitOfWork);
        }

        public InMemoryUnitOfWork UnitOfWork { get; }
        public InMemoryTrackerCardStatePushStore Store { get; }

        /// <summary>The API key table the token resolver reads; empty, so a named token_key does not resolve.</summary>
        public InMemoryApiKeyEnvironmentReader Keys { get; } = new();

        public TrackerCardStatePushService NewSut(IIssueTracker tracker, TimeProvider clock, TrackerSettings? settings = null)
        {
            var tokens = new TrackerTokenResolver(
                Keys, new FakeApiKeyProtector(), NullLogger<TrackerTokenResolver>.Instance);
            return new TrackerCardStatePushService(
                Store,
                UnitOfWork,
                tokens,
                [tracker],
                Options.Create(settings ?? new TrackerSettings()),
                NullLogger<TrackerCardStatePushService>.Instance,
                clock);
        }

        /// <summary>
        /// A linked import-origin card on a GitHub-tracked board, committed with an open cursor (or, with
        /// <paramref name="linked"/> false, the same card without an external issue ref).
        /// </summary>
        public Graph SeedLinked(FakeTimeProvider clock, string externalId = "acme/app#1", bool linked = true)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var project = new Project
            {
                Id = Guid.NewGuid(),
                Name = $"Push Project {Guid.NewGuid():N}",
                GitRepositoryUrl = "https://example.test/repo.git",
                BaseBranch = "main",
                CreatedAt = now,
                UpdatedAt = now
            };
            var board = new Board
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                Name = $"Push Board {Guid.NewGuid():N}",
                TrackerKind = TrackerKind.GitHubIssues,
                TrackerActivatedAt = now,
                MaxConcurrentSessions = 1,
                CreatedAt = now,
                UpdatedAt = now,
                Project = project
            };
            project.Boards.Add(board);

            var backlog = Col(board, "backlog", "Backlog", 0, CardStatus.Backlog, active: false, terminal: false, now);
            var active = Col(board, "in_progress", "In Progress", 1, CardStatus.InProgress, active: true, terminal: false, now);
            var done = Col(board, "done", "Done", 2, CardStatus.Done, active: false, terminal: true, now);
            board.Columns.Add(backlog);
            board.Columns.Add(active);
            board.Columns.Add(done);

            board.WorkflowDefinitions.Add(new BoardWorkflowDefinition
            {
                Id = Guid.NewGuid(),
                BoardId = board.Id,
                Version = 1,
                Name = "Tracked",
                Content = string.Join('\n',
                    "---",
                    "tracker:",
                    "  kind: github_issues",
                    "  repository: acme/app",
                    "  active_states: [open]",
                    "  sync_out_create: false",
                    "---",
                    "Work on {{ issue.identifier }}."),
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
                Board = board
            });

            var card = new Card
            {
                Id = Guid.NewGuid(),
                BoardId = board.Id,
                BoardColumnId = backlog.Id,
                Identifier = $"CARD-{Random.Shared.Next(1000, 9999)}",
                Title = $"Card {Guid.NewGuid():N}"[..20],
                Description = "desc",
                Importance = CardImportance.Normal,
                LabelsJson = "[]",
                Status = CardStatus.Backlog,
                ConcurrencyToken = Guid.NewGuid(),
                CreatedAt = now,
                UpdatedAt = now,
                Board = board,
                BoardColumn = backlog
            };
            board.Cards.Add(card);
            if (linked)
            {
                card.ExternalIssueRef = new ExternalIssueRef
                {
                    Id = Guid.NewGuid(),
                    CardId = card.Id,
                    TrackerKind = TrackerKind.GitHubIssues,
                    ExternalId = externalId,
                    ExternalKey = "#" + externalId.Split('#')[^1],
                    Url = $"https://github.test/{externalId.Replace('#', '/')}",
                    RawPayloadJson = "{}",
                    LastSyncedAt = now,
                    Origin = ExternalIssueOrigin.ExternalImport,
                    LastKnownExternalState = "open",
                    LastRevisionSynced = 0,
                    Card = card
                };
            }
            Store.Seed(card);
            return new Graph(board, done, card);
        }
    }

    private static BoardColumn Col(
        Board board, string key, string name, int order, CardStatus status,
        bool active, bool terminal, DateTime now) =>
        new()
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = key,
            Name = name,
            ColumnOrder = order,
            CardStatus = status,
            IsActive = active,
            IsTerminal = terminal,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };

    private static TrackedIssue Issue(
        string externalId, string state, string title, string body, IReadOnlyList<string> labels) =>
        new(externalId, "#" + externalId.Split('#')[^1], title, body, state, 0, labels, [],
            $"https://github.test/{externalId.Replace('#', '/')}", "{}");

    private sealed record Graph(Board Board, BoardColumn DoneColumn, Card Card);

    private sealed class ReadOnlyTracker(TrackerKind kind) : IIssueTracker
    {
        public TrackerKind Kind { get; } = kind;

        public Task<IReadOnlyList<TrackedIssue>> FetchCandidatesAsync(
            IssueTrackerConfig config, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TrackedIssue>>([]);

        public Task<IReadOnlyList<TrackedIssue>> FetchByStatesAsync(
            IssueTrackerConfig config, IReadOnlyList<string> states, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TrackedIssue>>([]);

        public Task<IReadOnlyList<TrackedIssue>> FetchByIdsAsync(
            IssueTrackerConfig config, IReadOnlyList<string> externalIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TrackedIssue>>([]);
    }
}

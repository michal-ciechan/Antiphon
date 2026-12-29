using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.ApiKeys;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0347 S1: per-card GitHub state push, shared with the bidirectional run. The end-to-end close and save stay
/// here on PostgreSQL; the push and guard logic runs in memory in <see cref="TrackerCardStatePushServiceUnitTests"/>.
/// </summary>
[Category("Integration")]
[NotInParallel]
public class TrackerCardStatePushServiceTests
{
    [Test]
    public async Task Linked_Done_open_cursor_closes_with_completed_and_status_label()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var graph = await SeedLinkedBoardAsync(db, tempRoot, clock);
            graph.Card.BoardColumnId = graph.DoneColumn.Id;
            graph.Card.BoardColumn = graph.DoneColumn;
            graph.Card.Status = CardStatus.Done;
            graph.Card.CompletedAt = clock.GetUtcNow().UtcDateTime;
            graph.Card.TerminalReason = "Shipped the close push.";
            graph.Card.ExternalIssueRef!.LastKnownExternalState = "open";
            await db.SaveChangesAsync();

            var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
            {
                Candidates = [Issue("acme/app#1", "open", "Title", "Body", ["status:backlog"])]
            };
            var sut = NewSut(db, fake, clock);
            var result = await sut.PushForCardAsync(graph.Card.Id, CancellationToken.None);

            result.ShouldNotBeNull();
            result.Outcome.ShouldBe(TrackerCardStatePushOutcome.Closed);
            result.ExternalKey.ShouldBe("#1");
            fake.PostCommentCalls.Count.ShouldBe(1);
            fake.PostCommentCalls[0].Body.ShouldStartWith(
                $"Card {graph.Card.Identifier} closed as **Done** on Antiphon.");
            fake.PostCommentCalls[0].Body.ShouldEndWith(
                $"<!-- antiphon:system-comment={graph.Card.Id:N} -->");
            fake.SetStateCalls.ShouldHaveSingleItem();
            fake.SetStateCalls[0].State.ShouldBe("closed");
            fake.SetStateCalls[0].StateReason.ShouldBe("completed");
            fake.FetchByIdsCalls.ShouldBe(1);
            fake.RepositoryCommentListings.ShouldBe(0, "an earlier comment is looked for on the issue, not in the whole repository");
            fake.Candidates.Single().Labels.ShouldContain("status:done");

            await using var verify = CreateContext();
            var issueRef = await verify.ExternalIssueRefs.SingleAsync(r => r.CardId == graph.Card.Id);
            issueRef.LastKnownExternalState.ShouldBe("closed");
            issueRef.LastOutboundSyncedAt.ShouldBe(clock.GetUtcNow().UtcDateTime);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    /// <summary>The close comment is public when the label refresh runs into the push timeout. The next push must know.</summary>
    [Test]
    public async Task A_close_is_not_commented_again_after_the_label_refresh_timed_out()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var tempRoot = NewTempRoot();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero));
        AppDbContext Open() => new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        try
        {
            Guid cardId;
            await using (var seed = Open())
            {
                var graph = await SeedLinkedBoardAsync(seed, tempRoot, clock);
                cardId = graph.Card.Id;
                graph.Card.BoardColumn = graph.DoneColumn;
                graph.Card.BoardColumnId = graph.DoneColumn.Id;
                graph.Card.Status = CardStatus.Done;
                await seed.SaveChangesAsync();
            }

            var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
            {
                Candidates = [Issue("acme/app#1", "open", "Title", "Body", ["status:backlog"])],
                Fault = call => call == "label" ? new TaskCanceledException("timeout") : null,
            };
            for (var push = 0; push < 2; push++)
                await using (var db = Open())
                    await NewSut(db, fake, clock).PushForCardAsync(cardId, CancellationToken.None);

            fake.PostCommentCalls.ShouldHaveSingleItem();
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch (IOException) { }
        }
    }

    /// <summary>CARD-2870: the search for our own comment allows 60 seconds for two clocks. A real second closing inside
    /// them is still told: only our newest state comment can be the one that this push already posted.</summary>
    [Test]
    [Arguments(10, 20)]
    [Arguments(30, 45)]
    [Arguments(60, 120)]
    public async Task A_second_closing_soon_after_a_reopen_is_commented_too(int reopenAfter, int closeAfter)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var tempRoot = NewTempRoot();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero));
        var start = clock.GetUtcNow().UtcDateTime;
        AppDbContext Open() => new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        try
        {
            Guid cardId, done, backlog;
            await using (var seed = Open())
            {
                var graph = await SeedLinkedBoardAsync(seed, tempRoot, clock);
                (cardId, done, backlog) = (graph.Card.Id, graph.DoneColumn.Id, graph.Card.BoardColumnId);
            }

            var fake = new FakeBidirectionalTracker(TrackerKind.GitHubIssues)
            {
                Clock = clock,
                EchoPostedComments = true,
                Candidates = [Issue("acme/app#1", "open", "Title", "Body", ["status:backlog"])],
            };
            async Task Step(bool close, string reason)
            {
                await using (var db = Open())
                {
                    var card = await db.Cards.SingleAsync(c => c.Id == cardId);
                    var now = clock.GetUtcNow().UtcDateTime;
                    card.BoardColumnId = close ? done : backlog;
                    card.Status = close ? CardStatus.Done : CardStatus.Backlog;
                    card.CompletedAt = close ? now : null;
                    card.TerminalReason = close ? reason : null;
                    card.UpdatedAt = now;
                    db.CardRevisions.Add(new CardRevision
                    {
                        Id = Guid.NewGuid(), CardId = cardId, RevisionNumber = ++card.RevisionCount,
                        Kind = close ? CardRevisionKind.Move : CardRevisionKind.Reopen, EditedBy = "op", Reason = reason, CreatedAt = now,
                    });
                    await db.SaveChangesAsync();
                }

                await using var push = Open();
                clock.Advance(TimeSpan.FromSeconds(1));
                (await NewSut(push, fake, clock).PushForCardAsync(cardId, CancellationToken.None))!.Outcome
                    .ShouldBe(close ? TrackerCardStatePushOutcome.Closed : TrackerCardStatePushOutcome.Reopened);
            }

            await Step(true, "first close");
            clock.Advance(start.AddSeconds(reopenAfter) - clock.GetUtcNow().UtcDateTime);
            await Step(false, "reopen");
            clock.Advance(start.AddSeconds(closeAfter) - clock.GetUtcNow().UtcDateTime);
            await Step(true, "second close");

            fake.PostCommentCalls.Count.ShouldBe(3);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch (IOException) { }
        }
    }

    private static TrackerCardStatePushService NewSut(
        AppDbContext db,
        IIssueTracker tracker,
        TimeProvider clock,
        TrackerSettings? settings = null)
    {
        var tokens = new TrackerTokenResolver(
            new ApiKeyEnvironmentReader(db), new FakeApiKeyProtector(), NullLogger<TrackerTokenResolver>.Instance);
        return new TrackerCardStatePushService(
            new TrackerCardStatePushStore(db),
            new EfUnitOfWork(db),
            tokens,
            [tracker],
            Options.Create(settings ?? new TrackerSettings()),
            NullLogger<TrackerCardStatePushService>.Instance,
            clock);
    }

    private static async Task<Graph> SeedLinkedBoardAsync(
        AppDbContext db,
        string tempRoot,
        FakeTimeProvider clock,
        ExternalIssueOrigin origin = ExternalIssueOrigin.ExternalImport,
        string externalId = "acme/app#1")
    {
        var graph = await SeedBoardAsync(db, tempRoot, clock, syncOutCreate: false);
        var card = NewCard(graph, clock.GetUtcNow().UtcDateTime);
        var issueRef = new ExternalIssueRef
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            TrackerKind = TrackerKind.GitHubIssues,
            ExternalId = externalId,
            ExternalKey = "#" + externalId.Split('#')[^1],
            Url = $"https://github.test/{externalId.Replace('#', '/')}",
            RawPayloadJson = "{}",
            LastSyncedAt = clock.GetUtcNow().UtcDateTime,
            Origin = origin,
            LastKnownExternalState = "open",
            LastRevisionSynced = 0,
            Card = card
        };
        card.ExternalIssueRef = issueRef;
        db.Cards.Add(card);
        db.ExternalIssueRefs.Add(issueRef);
        await db.SaveChangesAsync();
        return graph with { Card = card };
    }

    private static async Task<Graph> SeedBoardAsync(
        AppDbContext db,
        string tempRoot,
        FakeTimeProvider clock,
        bool syncOutCreate)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Push Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = Path.Combine(tempRoot, "repo-" + Guid.NewGuid().ToString("N")[..8]),
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now
        };
        Directory.CreateDirectory(project.LocalRepositoryPath!);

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
                $"  sync_out_create: {syncOutCreate.ToString().ToLowerInvariant()}",
                "---",
                "Work on {{ issue.identifier }}."),
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        });

        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return new Graph(project, board, backlog, active, done, Card: null!);
    }

    private static Card NewCard(Graph graph, DateTime createdAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            BoardId = graph.Board.Id,
            BoardColumnId = graph.BacklogColumn.Id,
            Identifier = $"CARD-{Random.Shared.Next(1000, 9999)}",
            Title = $"Card {Guid.NewGuid():N}"[..20],
            Description = "desc",
            Importance = CardImportance.Normal,
            LabelsJson = "[]",
            Status = CardStatus.Backlog,
            ConcurrencyToken = Guid.NewGuid(),
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            Board = graph.Board,
            BoardColumn = graph.BacklogColumn
        };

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

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-card-push-{Guid.NewGuid():N}");

    private static async Task CleanupAsync(string tempRoot)
    {
        await using var db = CreateContext();
        var projectIds = await db.Projects
            .Where(p => p.LocalRepositoryPath != null && p.LocalRepositoryPath.StartsWith(tempRoot))
            .Select(p => p.Id)
            .ToListAsync();
        if (projectIds.Count == 0)
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { /* best effort */ }
            return;
        }

        var boardIds = await db.Boards.Where(b => projectIds.Contains(b.ProjectId)).Select(b => b.Id).ToListAsync();
        var cardIds = await db.Cards.Where(c => boardIds.Contains(c.BoardId)).Select(c => c.Id).ToListAsync();
        await db.CardComments.Where(c => cardIds.Contains(c.CardId)).ExecuteDeleteAsync();
        await db.CardRevisions.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync();
        await db.ExternalIssueRefs.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync();
        await db.Cards.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.BoardWorkflowDefinitions.Where(d => boardIds.Contains(d.BoardId)).ExecuteDeleteAsync();
        await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync();
        await db.Projects.Where(p => projectIds.Contains(p.Id)).ExecuteDeleteAsync();
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { /* best effort */ }
    }

    private sealed record Graph(
        Project Project,
        Board Board,
        BoardColumn BacklogColumn,
        BoardColumn ActiveColumn,
        BoardColumn DoneColumn,
        Card Card);
}

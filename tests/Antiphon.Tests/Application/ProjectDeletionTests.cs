using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Data.Seeding;
using Antiphon.Tests.TestHelpers;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Deleting a project used to hit the <c>Board -&gt; Project</c> FK, which is
/// <see cref="DeleteBehavior.Restrict"/>: EF raised a <c>DbUpdateException</c> that no handler
/// mapped, so the API answered 500 with a Postgres error string (GitHub issue #2).
///
/// These tests pin the replacement contract: a project that owns things refuses politely and says
/// what it owns, a forced delete takes the whole board subtree with it, and deleting the last
/// board takes the now-empty project with it.
/// </summary>
[Category("Integration")]
[NotInParallel("Board")]
public class ProjectDeletionTests
{
    // ---------------------------------------------------------------------
    // Refusing, rather than exploding
    // ---------------------------------------------------------------------

    [Test]
    public async Task Deleting_a_project_that_owns_a_board_is_refused_instead_of_exploding()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            await harness.Boards.CreateAsync(new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);

            // The bug: this used to surface as DbUpdateException -> HTTP 500.
            await Should.ThrowAsync<ConflictException>(() =>
                harness.Projects.DeleteAsync(project.Id, force: false, CancellationToken.None));

            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == project.Id)).ShouldBeTrue();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task The_refusal_names_what_is_attached_so_the_dialog_can_warn()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            await SeedCardAsync(board, "CARD-1", CardStatus.Backlog);
            await SeedCardAsync(board, "CARD-2", CardStatus.InProgress);

            var ex = await Should.ThrowAsync<ConflictException>(() =>
                harness.Projects.DeleteAsync(project.Id, force: false, CancellationToken.None));

            ex.Message.ShouldContain("1 board");
            ex.Message.ShouldContain("2 card");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task An_empty_project_deletes_without_force()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();

            await harness.Projects.DeleteAsync(project.Id, force: false, CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == project.Id)).ShouldBeFalse();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    // ---------------------------------------------------------------------
    // What a forced delete actually takes with it
    // ---------------------------------------------------------------------

    [Test]
    public async Task Force_delete_removes_the_whole_board_subtree()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            var card = await SeedCardAsync(board, "CARD-1", CardStatus.InProgress);
            var session = await SeedSessionAsync(card.Id, SessionStatus.Stopped);

            await harness.Projects.DeleteAsync(project.Id, force: true, CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == project.Id)).ShouldBeFalse();
            (await verify.Boards.AnyAsync(b => b.Id == board.Id)).ShouldBeFalse();
            (await verify.BoardColumns.AnyAsync(c => c.BoardId == board.Id)).ShouldBeFalse();
            (await verify.Cards.AnyAsync(c => c.Id == card.Id)).ShouldBeFalse();
            (await verify.AgentSessions.AnyAsync(s => s.Id == session.Id)).ShouldBeFalse();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Force_delete_removes_card_workflow_runs_and_stages()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            var card = await SeedCardAsync(board, "CARD-1", CardStatus.InProgress);
            var now = DateTime.UtcNow;
            var runId = Guid.NewGuid();
            var stageId = Guid.NewGuid();
            await using (var seed = CreateContext())
            {
                await DatabaseSeeder.SeedPipelineDefinitionsAsync(
                    seed, PipelineDefinitions.StandardPipeline, CancellationToken.None);
                var revisionId = (await seed.PipelineDefinitions.SingleAsync(
                    d => d.Id == PipelineDefinitions.StandardPipelineId)).ActiveRevisionId!.Value;
                seed.CardWorkflowRuns.Add(new CardWorkflowRun
                {
                    Id = runId, CardId = card.Id,
                    PipelineDefinitionId = PipelineDefinitions.StandardPipelineId,
                    PipelineDefinitionRevisionId = revisionId,
                    WorkflowName = PipelineDefinitions.StandardPipelineName,
                    Status = CardWorkflowRunStatus.Running,
                    CreatedAt = now, UpdatedAt = now
                });
                seed.CardWorkflowStages.Add(new CardWorkflowStage
                {
                    Id = stageId, CardWorkflowRunId = runId, StageOrder = 0,
                    Name = "Code", Role = AgentTaskRole.Code, BundleKey = "stage-code",
                    AllowedNextJson = "[\"review\"]", CreatedAt = now, UpdatedAt = now
                });
                await seed.SaveChangesAsync();
                await seed.Cards.Where(c => c.Id == card.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.ActiveWorkflowRunId, runId));
                await seed.CardWorkflowRuns.Where(r => r.Id == runId)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.CurrentStageId, stageId));
            }

            await harness.Projects.DeleteAsync(project.Id, force: true, CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.CardWorkflowRuns.AnyAsync(r => r.Id == runId)).ShouldBeFalse();
            (await verify.CardWorkflowStages.AnyAsync(s => s.Id == stageId)).ShouldBeFalse();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    /// <summary>
    /// Agents outlive the boards they were working: <c>Agent.BoardId</c> is SetNull for a reason.
    /// The issue asks for a warning about them, not for their destruction.
    /// </summary>
    [Test]
    public async Task Force_delete_detaches_agents_rather_than_deleting_them()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            var card = await SeedCardAsync(board, "CARD-1", CardStatus.InProgress);
            var agent = await SeedAgentAsync(tempRoot, board.Id, card.Id);

            await harness.Projects.DeleteAsync(project.Id, force: true, CancellationToken.None);

            await using var verify = CreateContext();
            var stored = await verify.Agents.SingleAsync(a => a.Id == agent.Id);
            stored.BoardId.ShouldBeNull();
            stored.CurrentCardId.ShouldBeNull();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Force_delete_leaves_other_projects_untouched()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var doomed = await SeedProjectAsync(tempRoot);
            var keeper = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            await harness.Boards.CreateAsync(new CreateBoardRequest(doomed.Id, "Doomed"), CancellationToken.None);
            var keptBoard = await harness.Boards.CreateAsync(
                new CreateBoardRequest(keeper.Id, "Kept"), CancellationToken.None);
            var keptCard = await SeedCardAsync(keptBoard, "KEEP-1", CardStatus.Backlog);

            await harness.Projects.DeleteAsync(doomed.Id, force: true, CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == keeper.Id)).ShouldBeTrue();
            (await verify.Boards.AnyAsync(b => b.Id == keptBoard.Id)).ShouldBeTrue();
            (await verify.Cards.AnyAsync(c => c.Id == keptCard.Id)).ShouldBeTrue();
            (await verify.BoardColumns.CountAsync(c => c.BoardId == keptBoard.Id)).ShouldBe(5);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    // ---------------------------------------------------------------------
    // CARD-1244: a Done move leaves worktree-cleanup rows whose FKs to the card and its Done
    // revision are Restrict, so the cascade has to clear them before the cards.
    // ---------------------------------------------------------------------

    [Test]
    public async Task C1244_force_delete_removes_the_worktree_cleanup_rows_of_done_cards()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var doomed = await SeedProjectAsync(tempRoot);
            var keeper = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(doomed.Id, "Delivery"), CancellationToken.None);
            var keptBoard = await harness.Boards.CreateAsync(
                new CreateBoardRequest(keeper.Id, "Kept"), CancellationToken.None);
            var card = await SeedCardAsync(board, "CARD-1", CardStatus.Done);
            var keptCard = await SeedCardAsync(keptBoard, "KEEP-1", CardStatus.Done);
            var chain = await SeedDoneCleanupAsync(tempRoot, card.Id);
            var keptChain = await SeedDoneCleanupAsync(tempRoot, keptCard.Id);

            await harness.Projects.DeleteAsync(doomed.Id, force: true, CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == doomed.Id)).ShouldBeFalse();
            (await verify.Boards.AnyAsync(b => b.Id == board.Id)).ShouldBeFalse();
            (await verify.Cards.AnyAsync(c => c.Id == card.Id)).ShouldBeFalse();
            (await ChainRowsAsync(verify, chain)).ShouldBe([0, 0, 0, 0]);
            // The task is history, not part of the card: its FK is SetNull, so it outlives the card.
            (await verify.AgentTasks.SingleAsync(t => t.Id == chain.TaskId)).CardId.ShouldBeNull();

            (await verify.Projects.AnyAsync(p => p.Id == keeper.Id)).ShouldBeTrue();
            (await verify.Cards.AnyAsync(c => c.Id == keptCard.Id)).ShouldBeTrue();
            (await ChainRowsAsync(verify, keptChain)).ShouldBe([1, 1, 1, 1]);
            (await verify.AgentTasks.SingleAsync(t => t.Id == keptChain.TaskId)).CardId.ShouldBe(keptCard.Id);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task C1244_board_delete_removes_only_its_own_cards_worktree_cleanup_rows()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            var sibling = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Sibling"), CancellationToken.None);
            var card = await SeedCardAsync(board, "CARD-1", CardStatus.Done);
            var siblingCard = await SeedCardAsync(sibling, "SIB-1", CardStatus.Done);
            var chain = await SeedDoneCleanupAsync(tempRoot, card.Id);
            var siblingChain = await SeedDoneCleanupAsync(tempRoot, siblingCard.Id);

            var result = await harness.Boards.DeleteAsync(board.Id, CancellationToken.None);

            result.ProjectDeleted.ShouldBeFalse();
            await using var verify = CreateContext();
            (await verify.Boards.AnyAsync(b => b.Id == board.Id)).ShouldBeFalse();
            (await verify.Cards.AnyAsync(c => c.Id == card.Id)).ShouldBeFalse();
            (await ChainRowsAsync(verify, chain)).ShouldBe([0, 0, 0, 0]);
            (await verify.Cards.AnyAsync(c => c.Id == siblingCard.Id)).ShouldBeTrue();
            (await ChainRowsAsync(verify, siblingChain)).ShouldBe([1, 1, 1, 1]);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    /// <summary>
    /// Fail closed: the cleanup rows go in the cascade's own transaction, so a failure on a later
    /// statement brings them back with everything else rather than leaving cards without them.
    /// </summary>
    [Test]
    public async Task C1244_a_failed_force_delete_rolls_the_worktree_cleanup_rows_back()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness(new FailCardsDelete());
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            var card = await SeedCardAsync(board, "CARD-1", CardStatus.Done);
            var chain = await SeedDoneCleanupAsync(tempRoot, card.Id);

            var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
                harness.Projects.DeleteAsync(project.Id, force: true, CancellationToken.None));

            ex.Message.ShouldBe(FailCardsDelete.Message);
            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == project.Id)).ShouldBeTrue();
            (await verify.Boards.AnyAsync(b => b.Id == board.Id)).ShouldBeTrue();
            (await verify.Cards.AnyAsync(c => c.Id == card.Id)).ShouldBeTrue();
            (await ChainRowsAsync(verify, chain)).ShouldBe([1, 1, 1, 1]);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    // ---------------------------------------------------------------------
    // The impact report the confirm dialog reads
    // ---------------------------------------------------------------------

    [Test]
    public async Task Deletion_impact_counts_boards_cards_open_cards_agents_and_live_sessions()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            var open = await SeedCardAsync(board, "CARD-1", CardStatus.InProgress);
            await SeedCardAsync(board, "CARD-2", CardStatus.Done);
            await SeedCardAsync(board, "CARD-3", CardStatus.Canceled);
            await SeedSessionAsync(open.Id, SessionStatus.Running);
            await SeedSessionAsync(open.Id, SessionStatus.Stopped);
            await SeedAgentAsync(tempRoot, board.Id, open.Id);

            var impact = await harness.Projects.GetDeletionImpactAsync(project.Id, CancellationToken.None);

            impact.BoardCount.ShouldBe(1);
            impact.CardCount.ShouldBe(3);
            // Done and Canceled are settled; only the in-progress card is still outstanding.
            impact.OpenCardCount.ShouldBe(1);
            impact.RunningSessionCount.ShouldBe(1);
            impact.DetachedAgentCount.ShouldBe(1);
            impact.RequiresConfirmation.ShouldBeTrue();
            impact.CanDelete.ShouldBeTrue();
            impact.Blockers.ShouldBeEmpty();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Deletion_impact_of_an_empty_project_asks_for_no_confirmation()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();

            var impact = await harness.Projects.GetDeletionImpactAsync(project.Id, CancellationToken.None);

            impact.ProjectName.ShouldBe(project.Name);
            impact.BoardCount.ShouldBe(0);
            impact.CardCount.ShouldBe(0);
            impact.RequiresConfirmation.ShouldBeFalse();
            impact.CanDelete.ShouldBeTrue();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Deletion_impact_of_a_missing_project_is_not_found()
    {
        await using var harness = BuildHarness();

        await Should.ThrowAsync<NotFoundException>(() =>
            harness.Projects.GetDeletionImpactAsync(Guid.NewGuid(), CancellationToken.None));
    }

    // ---------------------------------------------------------------------
    // Orchestrator workflows block the delete outright
    // ---------------------------------------------------------------------

    /// <summary>
    /// Workflows hang cost-ledger entries off themselves via a Restrict FK — financial records that
    /// must not vanish behind a checkbox. They are reported as a blocker and force does not
    /// override them; the workflow has to be deleted through its own screen first.
    /// </summary>
    [Test]
    public async Task A_project_with_orchestrator_workflows_cannot_be_deleted_even_with_force()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await SeedWorkflowAsync(project.Id, tempRoot);
            await using var harness = BuildHarness();

            var impact = await harness.Projects.GetDeletionImpactAsync(project.Id, CancellationToken.None);
            impact.WorkflowCount.ShouldBe(1);
            impact.CanDelete.ShouldBeFalse();
            impact.Blockers.ShouldNotBeEmpty();

            var ex = await Should.ThrowAsync<ConflictException>(() =>
                harness.Projects.DeleteAsync(project.Id, force: true, CancellationToken.None));
            ex.Message.ShouldContain("workflow");

            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == project.Id)).ShouldBeTrue();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    // ---------------------------------------------------------------------
    // Deleting a board, and the reverse cascade the issue asks for
    // ---------------------------------------------------------------------

    [Test]
    public async Task Deleting_a_board_removes_its_columns_and_cards()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            var keeper = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Keeper"), CancellationToken.None);
            var card = await SeedCardAsync(board, "CARD-1", CardStatus.Backlog);

            await harness.Boards.DeleteAsync(board.Id, CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.Boards.AnyAsync(b => b.Id == board.Id)).ShouldBeFalse();
            (await verify.BoardColumns.AnyAsync(c => c.BoardId == board.Id)).ShouldBeFalse();
            (await verify.Cards.AnyAsync(c => c.Id == card.Id)).ShouldBeFalse();
            (await verify.Boards.AnyAsync(b => b.Id == keeper.Id)).ShouldBeTrue();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Deleting_the_last_board_deletes_its_now_empty_project()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Only Board"), CancellationToken.None);

            var result = await harness.Boards.DeleteAsync(board.Id, CancellationToken.None);

            result.ProjectDeleted.ShouldBeTrue();
            result.ProjectId.ShouldBe(project.Id);
            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == project.Id)).ShouldBeFalse();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Deleting_one_of_two_boards_keeps_the_project()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var first = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "First"), CancellationToken.None);
            await harness.Boards.CreateAsync(new CreateBoardRequest(project.Id, "Second"), CancellationToken.None);

            var result = await harness.Boards.DeleteAsync(first.Id, CancellationToken.None);

            result.ProjectDeleted.ShouldBeFalse();
            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == project.Id)).ShouldBeTrue();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    /// <summary>
    /// "Last thing attached to it" means last thing — a workflow still pinned to the project keeps
    /// the project alive even once its final board is gone.
    /// </summary>
    [Test]
    public async Task Deleting_the_last_board_keeps_a_project_that_still_has_workflows()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await SeedWorkflowAsync(project.Id, tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Only Board"), CancellationToken.None);

            var result = await harness.Boards.DeleteAsync(board.Id, CancellationToken.None);

            result.ProjectDeleted.ShouldBeFalse();
            await using var verify = CreateContext();
            (await verify.Projects.AnyAsync(p => p.Id == project.Id)).ShouldBeTrue();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Deleting_a_missing_board_is_not_found()
    {
        await using var harness = BuildHarness();

        await Should.ThrowAsync<NotFoundException>(() =>
            harness.Boards.DeleteAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Test]
    public async Task Deleting_a_board_announces_the_change()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var project = await SeedProjectAsync(tempRoot);
            await using var harness = BuildHarness();
            var board = await harness.Boards.CreateAsync(
                new CreateBoardRequest(project.Id, "Delivery"), CancellationToken.None);
            harness.EventBus.Clear();

            await harness.Boards.DeleteAsync(board.Id, CancellationToken.None);

            harness.EventBus.PublishedEvents
                .Count(e => e.EventName == "BoardChanged")
                .ShouldBeGreaterThanOrEqualTo(1);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    // ---------------------------------------------------------------------
    // Harness
    // ---------------------------------------------------------------------

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static Harness BuildHarness(params IInterceptor[] interceptors)
    {
        var db = interceptors.Length == 0
            ? CreateContext()
            : new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions())
                .AddInterceptors(interceptors).Options);
        var eventBus = new MockEventBus();
        var boards = new BoardService(new BoardStore(db), new BoardRuntimeStore(db), new EfUnitOfWork(db), eventBus, TimeProvider.System);
        var projects = new ProjectService(
            new ProjectStore(db), new ProjectRuntimeStore(db), new EfUnitOfWork(db),
            new StubHttpClientFactory(),
            Options.Create(new GithubSettings()),
            NullLogger<ProjectService>.Instance);
        return new Harness(db, projects, boards, eventBus);
    }

    private static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-project-delete-{Guid.NewGuid():N}");

    private static async Task<Project> SeedProjectAsync(string tempRoot)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            // Cleanup keys off this prefix, so every row a test makes is reachable afterwards.
            LocalRepositoryPath = Path.Combine(tempRoot, "repo"),
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now
        };
        await using var db = CreateContext();
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private static async Task<Card> SeedCardAsync(BoardDetailDto board, string identifier, CardStatus status)
    {
        var column = board.Columns.First(c => c.StateKey == "backlog");
        var now = DateTime.UtcNow;
        var card = new Card
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            BoardColumnId = column.Id,
            Identifier = identifier,
            Title = $"Card {identifier}",
            Status = status,
            CreatedAt = now,
            UpdatedAt = now
        };
        await using var db = CreateContext();
        db.Cards.Add(card);
        await db.SaveChangesAsync();
        return card;
    }

    private static async Task<AgentSession> SeedSessionAsync(Guid cardId, SessionStatus status)
    {
        var now = DateTime.UtcNow;
        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            CardId = cardId,
            DefinitionName = "fake",
            AgentKind = AgentKind.Raw,
            Status = status,
            Cwd = Path.GetTempPath(),
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now
        };
        await using var db = CreateContext();
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        return session;
    }

    /// <summary>
    /// What a Done move and its discovery leave behind (CARD-1017): the Done revision, the
    /// cleanup generation, one target for the card's task and its pending local endpoint.
    /// </summary>
    private static async Task<CleanupChain> SeedDoneCleanupAsync(string tempRoot, Guid cardId)
    {
        var now = DateTime.UtcNow;
        var revision = new CardRevision
        {
            Id = Guid.NewGuid(), CardId = cardId, RevisionNumber = 1, Kind = CardRevisionKind.Move,
            FromStatus = CardStatus.InProgress, ToStatus = CardStatus.Done, CreatedAt = now
        };
        var taskId = Guid.NewGuid();
        var task = new AgentTask
        {
            // Cleanup finds the task by this marker.
            Id = taskId, RootTaskId = taskId, CardId = cardId, Title = tempRoot, Goal = "CARD-1244 fixture",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            Status = AgentTaskStatus.Succeeded, Attempt = 1, CreatedAt = now
        };
        var cleanup = new CardWorktreeCleanup
        {
            Id = Guid.NewGuid(), CardId = cardId, DoneRevisionId = revision.Id, DoneAt = now, CreatedAt = now
        };
        var target = new CardWorktreeCleanupTarget
        {
            Id = Guid.NewGuid(), CleanupId = cleanup.Id, TaskId = taskId, TaskAttempt = 1,
            WorkspaceIdentity = taskId.ToString("N"), RepositoryPath = Path.Combine(tempRoot, "repo"),
            WorktreePath = Path.Combine(tempRoot, "tree"), SourceFullRef = "refs/heads/feat/c1244", CreatedAt = now
        };
        var endpoint = new CardWorktreeCleanupEndpoint
        {
            Id = Guid.NewGuid(), TargetId = target.Id, EndpointIdentity = "local",
            RepositoryPath = target.RepositoryPath, WorktreePath = target.WorktreePath,
            SourceFullRef = target.SourceFullRef, State = CardWorktreeCleanupEndpointState.Pending, UpdatedAt = now
        };
        await using var db = CreateContext();
        db.CardRevisions.Add(revision);
        db.AgentTasks.Add(task);
        db.CardWorktreeCleanups.Add(cleanup);
        db.CardWorktreeCleanupTargets.Add(target);
        db.CardWorktreeCleanupEndpoints.Add(endpoint);
        await db.SaveChangesAsync();
        return new CleanupChain(revision.Id, taskId, cleanup.Id, target.Id, endpoint.Id);
    }

    /// <summary>How many of the chain's revision, cleanup, target and endpoint rows still exist.</summary>
    private static async Task<int[]> ChainRowsAsync(AppDbContext db, CleanupChain chain) =>
    [
        await db.CardRevisions.CountAsync(r => r.Id == chain.RevisionId),
        await db.CardWorktreeCleanups.CountAsync(c => c.Id == chain.CleanupId),
        await db.CardWorktreeCleanupTargets.CountAsync(t => t.Id == chain.TargetId),
        await db.CardWorktreeCleanupEndpoints.CountAsync(e => e.Id == chain.EndpointId)
    ];

    private static async Task<Agent> SeedAgentAsync(string tempRoot, Guid boardId, Guid cardId)
    {
        var now = DateTime.UtcNow;
        var slug = Guid.NewGuid().ToString("N");
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = $"Agent {slug}",
            Slug = $"agent-{slug}",
            WorkingDirectory = Path.Combine(tempRoot, "agent"),
            BoardId = boardId,
            CurrentCardId = cardId,
            CreatedAt = now,
            UpdatedAt = now
        };
        await using var db = CreateContext();
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        return agent;
    }

    private static async Task<Workflow> SeedWorkflowAsync(Guid projectId, string tempRoot)
    {
        var now = DateTime.UtcNow;
        var template = new WorkflowTemplate
        {
            Id = Guid.NewGuid(),
            Name = $"Template {Guid.NewGuid():N}",
            // Cleanup finds the template by this marker.
            Description = tempRoot,
            YamlDefinition = "name: Noop\nstages: []\n",
            IsBuiltIn = false,
            CreatedAt = now,
            UpdatedAt = now
        };
        var workflow = new Workflow
        {
            Id = Guid.NewGuid(),
            Name = $"Workflow {Guid.NewGuid():N}",
            TemplateId = template.Id,
            ProjectId = projectId,
            Status = WorkflowStatus.Completed,
            InitialContext = "{}",
            GitBranchName = "feature/noop",
            CreatedAt = now,
            UpdatedAt = now
        };
        await using var db = CreateContext();
        db.WorkflowTemplates.Add(template);
        db.Workflows.Add(workflow);
        await db.SaveChangesAsync();
        return workflow;
    }

    /// <summary>
    /// Most tests here delete what they made; this is the safety net for the ones that assert a
    /// refusal, so a failing run cannot poison the shared database for the next one.
    /// </summary>
    private static async Task CleanupAsync(string tempRoot)
    {
        await using var db = CreateContext();
        var projectIds = await db.Projects
            .Where(p => p.LocalRepositoryPath != null && p.LocalRepositoryPath.StartsWith(tempRoot))
            .Select(p => p.Id)
            .ToListAsync();
        var boardIds = await db.Boards
            .Where(b => projectIds.Contains(b.ProjectId))
            .Select(b => b.Id)
            .ToListAsync();
        var cardIds = await db.Cards
            .Where(c => boardIds.Contains(c.BoardId))
            .Select(c => c.Id)
            .ToListAsync();

        await db.Cards
            .Where(c => cardIds.Contains(c.Id))
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.CurrentWorktreeId, (Guid?)null)
                .SetProperty(c => c.AssignedAgentId, (Guid?)null)
                .SetProperty(c => c.ActiveWorkflowRunId, (Guid?)null));
        await db.Agents
            .Where(a => a.WorkingDirectory.StartsWith(tempRoot))
            .ExecuteUpdateAsync(u => u
                .SetProperty(a => a.CurrentCardId, (Guid?)null)
                .SetProperty(a => a.BoardId, (Guid?)null));

        var runIds = await db.CardWorkflowRuns.Where(r => cardIds.Contains(r.CardId))
            .Select(r => r.Id).ToListAsync();
        await db.CardWorkflowRuns.Where(r => runIds.Contains(r.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.CurrentStageId, (Guid?)null));
        await db.CardWorkflowStages.Where(s => runIds.Contains(s.CardWorkflowRunId)).ExecuteDeleteAsync();
        await db.CardWorkflowRuns.Where(r => runIds.Contains(r.Id)).ExecuteDeleteAsync();

        await db.AgentSessions.Where(s => s.CardId != null && cardIds.Contains(s.CardId.Value)).ExecuteDeleteAsync();
        await db.CardWorktreeCleanupEndpoints.Where(e => cardIds.Contains(e.Target.Cleanup.CardId)).ExecuteDeleteAsync();
        await db.CardWorktreeCleanupTargets.Where(t => cardIds.Contains(t.Cleanup.CardId)).ExecuteDeleteAsync();
        await db.CardWorktreeCleanups.Where(c => cardIds.Contains(c.CardId)).ExecuteDeleteAsync();
        await db.Cards.Where(c => cardIds.Contains(c.Id)).ExecuteDeleteAsync();
        await db.AgentTasks.Where(t => t.Title == tempRoot).ExecuteDeleteAsync();
        await db.BoardWorkflowDefinitions.Where(d => boardIds.Contains(d.BoardId)).ExecuteDeleteAsync();
        await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync();
        await db.Agents.Where(a => a.WorkingDirectory.StartsWith(tempRoot)).ExecuteDeleteAsync();
        await db.Workflows.Where(w => projectIds.Contains(w.ProjectId)).ExecuteDeleteAsync();
        await db.WorkflowTemplates.Where(t => t.Description == tempRoot).ExecuteDeleteAsync();
        await db.Projects.Where(p => projectIds.Contains(p.Id)).ExecuteDeleteAsync();
    }

    private sealed record Harness(
        AppDbContext Db,
        ProjectService Projects,
        BoardService Boards,
        MockEventBus EventBus) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await Db.DisposeAsync();
    }

    private sealed record CleanupChain(Guid RevisionId, Guid TaskId, Guid CleanupId, Guid TargetId, Guid EndpointId);

    /// <summary>Fails the cascade at its card delete, after everything that must precede it.</summary>
    private sealed class FailCardsDelete : DbCommandInterceptor
    {
        public const string Message = "CARD-1244: injected failure at the card delete";

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("DELETE FROM \"Cards\"", StringComparison.Ordinal)
                ? throw new InvalidOperationException(Message)
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        // No test here exercises git connectivity; the dependency just has to be satisfiable.
        public HttpClient CreateClient(string name) => new();
    }
}

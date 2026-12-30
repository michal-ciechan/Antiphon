using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.WorkflowDefinitions;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Workflow definition parsing and versioning. The board and definition rows live in in-memory tables per test
/// (CARD-1729 Phase 9); the EF board store has its own Postgres test.
/// </summary>
[Category("Unit")]
public class WorkflowDefinitionLoaderTests
{
    private static string WorkflowAtDepth(int depth) =>
        $"---\nname: Deep\nmetadata: {new string('[', depth - 1)}{new string(']', depth - 1)}\n---\nPrompt";

    [Test]
    [Arguments(101)]
    [Arguments(128)]
    public void C2860_Workflow_allows_nested_metadata(int depth)
    {
        var parsed = WorkflowDefinitionLoader.Parse(WorkflowAtDepth(depth));
        parsed.Name.ShouldBe("Deep");
        parsed.PromptMarkdown.ShouldBe("Prompt");
    }

    [Test]
    public async Task C2860_Reload_keeps_the_last_good_definition_after_depth_129()
    {
        var tables = new InMemoryBoardWorkflowTables();
        var graph = NewGraph(NewTempRoot(), localRepositoryPath: null);
        tables.Seed(graph.Project);
        var file = new FakeWorkflowFileStore { Content = WorkflowAtDepth(128) };
        var loader = new WorkflowDefinitionLoader(tables.Open(), file, new FakeFileSystemWatcher(),
            new MockEventBus(), new WorkflowDefinitionVersionGate(), TimeProvider.System);

        var good = (await loader.ReloadFromFileAsync(graph.Board.Id, CancellationToken.None)).ShouldNotBeNull();
        good.Content.ShouldBe(file.Content);
        file.Content = WorkflowAtDepth(129);
        Should.Throw<ValidationException>(() => WorkflowDefinitionLoader.Parse(file.Content))
            .Errors["yaml"].Single().ShouldContain("nests deeper than 128");

        var retained = (await loader.ReloadFromFileAsync(graph.Board.Id, CancellationToken.None)).ShouldNotBeNull();
        retained.DefinitionId.ShouldBe(good.DefinitionId);
        retained.Content.ShouldBe(good.Content);
        tables.DefinitionsOf(graph.Board.Id).ShouldHaveSingleItem().IsActive.ShouldBeTrue();
    }

    [Test]
    public void Loader_parses_front_matter_and_body_separately()
    {
        var parsed = WorkflowDefinitionLoader.Parse("""
            ---
            name: E09 Workflow
            hooks:
              before_run:
                command: npm test
                timeout_seconds: 5
            ---
            # Prompt

            Work on {{ issue.identifier }}.
            """);

        parsed.Name.ShouldBe("E09 Workflow");
        parsed.FrontMatter.ShouldContain("hooks:");
        parsed.PromptMarkdown.ShouldContain("# Prompt");
        parsed.PromptMarkdown.ShouldContain("{{ issue.identifier }}");
        parsed.Hooks.BeforeRun.ShouldNotBeNull();
        parsed.Hooks.BeforeRun!.Command.ShouldBe("npm test");
        parsed.Hooks.BeforeRun.Timeout.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Loader_accepts_indented_front_matter_delimiters()
    {
        var parsed = WorkflowDefinitionLoader.Parse("""
              ---
            name: E09 Workflow
              ---
            Work on {{ issue.identifier }}.
            """);

        parsed.Name.ShouldBe("E09 Workflow");
        parsed.PromptMarkdown.ShouldContain("{{ issue.identifier }}");
    }

    [Test]
    public void BuildPromptVariables_linked_card_binds_external_key_and_url()
    {
        var card = new Card
        {
            Identifier = "CARD-0176",
            Title = "Imported",
            Description = "body",
            Importance = CardImportance.Normal,
            BoardId = Guid.NewGuid(),
            ExternalIssueRef = new ExternalIssueRef
            {
                TrackerKind = TrackerKind.GitHubIssues,
                ExternalKey = "#3",
                Url = "https://github.test/acme/app/issues/3"
            }
        };

        var vars = WorkflowDefinitionLoader.BuildPromptVariables(card, worktree: null);

        vars["issue.identifier"].ShouldBe("#3");
        vars["issue.url"].ShouldBe("https://github.test/acme/app/issues/3");
        vars["issue.tracker"].ShouldBe("GitHub");
        vars["card.identifier"].ShouldBe("CARD-0176");
        vars["issue.citation"].ShouldBe(" (GitHub issue #3, https://github.test/acme/app/issues/3)");

        var rendered = WorkflowDefinitionLoader.RenderPrompt(
            "Work on card {{ card.identifier }}{{ issue.citation }}: {{ issue.title }}",
            vars);
        rendered.ShouldBe("Work on card CARD-0176 (GitHub issue #3, https://github.test/acme/app/issues/3): Imported");
    }

    [Test]
    public void BuildPromptVariables_unlinked_card_uses_the_card_identifier_for_both()
    {
        var card = new Card
        {
            Identifier = "CARD-0004",
            Title = "Manual",
            Description = "body",
            Importance = CardImportance.High,
            BoardId = Guid.NewGuid()
        };

        var vars = WorkflowDefinitionLoader.BuildPromptVariables(card, worktree: null);

        vars["issue.identifier"].ShouldBe("CARD-0004");
        vars["card.identifier"].ShouldBe("CARD-0004");
        vars["issue.url"].ShouldBeNull();
        vars["issue.citation"].ShouldBe("");
        vars["card.importance"].ShouldBe("High");
        vars["card.urgency"].ShouldBe("Normal");
        vars["card.effective_urgency"].ShouldBe("Normal");
        vars["card.quadrant"].ShouldBe("Schedule");
        vars["card.priority"].ShouldBe("7");
        vars["issue.priority"].ShouldBe("7");
        vars["card.position"].ShouldBeNull();

        card.Position = 3;
        var placed = WorkflowDefinitionLoader.BuildPromptVariables(card, worktree: null);
        placed["card.position"].ShouldBe("3");
        WorkflowDefinitionLoader.RenderPrompt("you are card {{ card.position }} of 44", placed)
            .ShouldBe("you are card 3 of 44");
        WorkflowDefinitionLoader.RenderPrompt("you are card {{ card.position }} of 44", vars)
            .ShouldBe("you are card  of 44");
    }

    [Test]
    public void CreateDefaultContent_uses_importance_and_urgency_names()
    {
        var board = new Board { Name = "Antiphon", MaxConcurrentSessions = 2 };
        var content = WorkflowDefinitionLoader.CreateDefaultContent(board);
        content.ShouldContain("Importance: {{ card.importance }}");
        content.ShouldContain("Urgency: {{ card.urgency }}");
        content.ShouldNotContain("Priority: {{ issue.priority }}");
    }

    [Test]
    public void PromptRenderer_unknown_variable_throws()
    {
        var ex = Should.Throw<ValidationException>(() =>
            WorkflowDefinitionLoader.RenderPrompt(
                "Work on {{ issue.title }} in {{ workspace.unknown }}.",
                new Dictionary<string, string?>
                {
                    ["issue.title"] = "Pinned workflow"
                }));

        ex.Errors["prompt"].Single().ShouldBe("Unknown workflow prompt variable 'workspace.unknown'.");
    }

    [Test]
    public async Task Loader_invalid_reload_keeps_last_good()
    {
        var tables = new InMemoryBoardWorkflowTables();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = NewGraph(tempRoot);
            var activeContent = """
                ---
                name: Last Good
                ---
                Work on {{ issue.title }}.
                """;
            var active = NewDefinition(graph.Board, version: 1, activeContent, isActive: true);
            tables.Seed(graph.Project);

            var fileStore = new FakeWorkflowFileStore { Content = "---\nname: Broken\nWork on {{ issue.title }}" };
            var eventBus = new MockEventBus();
            var loader = new WorkflowDefinitionLoader(
                tables.Open(),
                fileStore,
                new FakeFileSystemWatcher(),
                eventBus,
                new WorkflowDefinitionVersionGate(),
                TimeProvider.System);

            var result = await loader.ReloadFromFileAsync(graph.Board.Id, CancellationToken.None);

            result.ShouldNotBeNull();
            result!.DefinitionId.ShouldBe(active.Id);
            result.Version.ShouldBe(1);
            var definitions = tables.DefinitionsOf(graph.Board.Id);
            definitions.Count.ShouldBe(1);
            definitions.Single().IsActive.ShouldBeTrue();
            definitions.Single().Content.ShouldBe(activeContent);
            eventBus.PublishedEvents.Single(e => e.EventName == "WorkflowReloaded")
                .Payload
                .GetType()
                .GetProperty("ok")!
                .GetValue(eventBus.PublishedEvents.Single(e => e.EventName == "WorkflowReloaded").Payload)
                .ShouldBe(false);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Loader_get_reconciles_file_changes_against_active_definition()
    {
        var tables = new InMemoryBoardWorkflowTables();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = NewGraph(tempRoot);
            var activeContent = """
                ---
                name: Last Good
                ---
                Work on {{ issue.title }}.
                """;
            var fileContent = """
                ---
                name: From Disk
                ---
                Work on {{ workspace.branch }}.
                """;
            NewDefinition(graph.Board, version: 1, activeContent, isActive: true);
            tables.Seed(graph.Project);

            var loader = new WorkflowDefinitionLoader(
                tables.Open(),
                new FakeWorkflowFileStore { Content = fileContent },
                new FakeFileSystemWatcher(),
                new MockEventBus(),
                new WorkflowDefinitionVersionGate(),
                TimeProvider.System);

            var result = await loader.GetAsync(graph.Board.Id, CancellationToken.None);

            result.Version.ShouldBe(2);
            result.Name.ShouldBe("From Disk");
            result.Content.ShouldBe(fileContent);

            var definitions = tables.DefinitionsOf(graph.Board.Id);
            definitions.Count.ShouldBe(2);
            definitions[0].IsActive.ShouldBeFalse();
            definitions[1].IsActive.ShouldBeTrue();
            definitions[1].Content.ShouldBe(fileContent);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Loader_concurrent_reload_deduplicates_same_file_content()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var graph = NewGraph(tempRoot);
            var activeContent = """
                ---
                name: Last Good
                ---
                Work on {{ issue.title }}.
                """;
            var fileContent = """
                ---
                name: From Disk
                ---
                Work on {{ workspace.branch }}.
                """;

            var tables = new InMemoryBoardWorkflowTables();
            NewDefinition(graph.Board, version: 1, activeContent, isActive: true);
            tables.Seed(graph.Project);

            var gate = new WorkflowDefinitionVersionGate();
            var fileStore = new FakeWorkflowFileStore { Content = fileContent };
            var firstLoader = new WorkflowDefinitionLoader(
                tables.Open(),
                fileStore,
                new FakeFileSystemWatcher(),
                new MockEventBus(),
                gate,
                TimeProvider.System);
            var secondLoader = new WorkflowDefinitionLoader(
                tables.Open(),
                fileStore,
                new FakeFileSystemWatcher(),
                new MockEventBus(),
                gate,
                TimeProvider.System);

            var results = await Task.WhenAll(
                firstLoader.GetAsync(graph.Board.Id, CancellationToken.None),
                secondLoader.GetAsync(graph.Board.Id, CancellationToken.None));

            results.Select(r => r.Version).ShouldAllBe(version => version == 2);
            var definitions = tables.DefinitionsOf(graph.Board.Id);
            definitions.Count.ShouldBe(2);
            definitions[0].IsActive.ShouldBeFalse();
            definitions[1].IsActive.ShouldBeTrue();
            definitions[1].Content.ShouldBe(fileContent);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Loader_update_requires_local_repository_path_to_write_file()
    {
        var tables = new InMemoryBoardWorkflowTables();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = NewGraph(tempRoot, localRepositoryPath: null);
            tables.Seed(graph.Project);

            var loader = new WorkflowDefinitionLoader(
                tables.Open(),
                new WorkflowFileStore(),
                new FakeFileSystemWatcher(),
                new MockEventBus(),
                new WorkflowDefinitionVersionGate(),
                TimeProvider.System);

            var ex = await Should.ThrowAsync<ValidationException>(() =>
                loader.UpdateAsync(
                    graph.Board.Id,
                    new UpdateBoardWorkflowRequest("""
                        ---
                        name: No Repo
                        ---
                        Work on {{ issue.title }}.
                        """),
                    CancellationToken.None));

            ex.Errors[nameof(Project.LocalRepositoryPath)].Single()
                .ShouldBe("Project local repository path is required to save WORKFLOW.md.");

            var definitions = tables.DefinitionsOf(graph.Board.Id);
            definitions.ShouldBeEmpty();
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public void Workflow_file_store_uses_board_scoped_paths()
    {
        var tempRoot = NewTempRoot();
        try
        {
            var graph = NewGraph(tempRoot);
            var secondBoard = new Board
            {
                Id = Guid.NewGuid(),
                ProjectId = graph.Project.Id,
                Name = "Second Board",
                TrackerKind = TrackerKind.Internal,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Project = graph.Project
            };
            graph.Project.Boards.Add(secondBoard);
            var store = new WorkflowFileStore();

            var firstPath = store.GetWorkflowFilePath(graph.Board);
            var secondPath = store.GetWorkflowFilePath(secondBoard);

            firstPath.ShouldNotBeNull();
            secondPath.ShouldNotBeNull();
            firstPath.ShouldNotBe(secondPath);
            firstPath.ShouldContain(graph.Board.Id.ToString("N"));
            secondPath.ShouldContain(secondBoard.Id.ToString("N"));
            Path.GetFileName(firstPath).ShouldBe(WorkflowDefinitionLoader.WorkflowFileName);
            Path.GetFileName(secondPath).ShouldBe(WorkflowDefinitionLoader.WorkflowFileName);
        }
        finally
        {
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    private static Graph NewGraph(string tempRoot) =>
        NewGraph(tempRoot, Path.Combine(tempRoot, "repo"));

    private static Graph NewGraph(string tempRoot, string? localRepositoryPath)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Workflow Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = localRepositoryPath,
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now
        };
        if (!string.IsNullOrWhiteSpace(project.LocalRepositoryPath))
            Directory.CreateDirectory(project.LocalRepositoryPath);

        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = $"Workflow Board {Guid.NewGuid():N}",
            TrackerKind = TrackerKind.Internal,
            CreatedAt = now,
            UpdatedAt = now,
            Project = project
        };
        project.Boards.Add(board);
        return new Graph(project, board);
    }

    private static BoardWorkflowDefinition NewDefinition(
        Board board,
        int version,
        string content,
        bool isActive)
    {
        var now = DateTime.UtcNow;
        var definition = new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            Version = version,
            Name = $"Definition {version}",
            Content = content,
            IsActive = isActive,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };
        board.WorkflowDefinitions.Add(definition);
        return definition;
    }

    private static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-workflow-loader-tests-{Guid.NewGuid():N}");

    private static void DeleteDirectoryBestEffort(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);

            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for temp directories.
        }
    }

    private sealed record Graph(Project Project, Board Board);

    private sealed class FakeWorkflowFileStore : IWorkflowFileStore
    {
        public string? Content { get; set; }

        public string? GetWorkflowFilePath(Board board) =>
            string.IsNullOrWhiteSpace(board.Project.LocalRepositoryPath)
                ? null
                : Path.Combine(
                    board.Project.LocalRepositoryPath,
                    ".antiphon",
                    "boards",
                    board.Id.ToString("N"),
                    WorkflowDefinitionLoader.WorkflowFileName);

        public Task<string?> ReadAsync(Board board, CancellationToken ct) => Task.FromResult(Content);

        public Task WriteAsync(Board board, string content, CancellationToken ct)
        {
            Content = content;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeFileSystemWatcher : IFileSystemWatcher
    {
        public event EventHandler<WorkflowFileChangedEventArgs>? Changed;

        public void Watch(Guid boardId, string directoryPath, string fileName)
        {
        }

        public void Unwatch(Guid boardId)
        {
        }

        public void Dispose()
        {
        }

        public void RaiseChanged(Guid boardId, string path)
        {
            Changed?.Invoke(this, new WorkflowFileChangedEventArgs(boardId, path));
        }
    }
}

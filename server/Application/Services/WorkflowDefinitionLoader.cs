using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.ValueObjects;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Services;

public sealed partial class WorkflowDefinitionLoader
{
    public const string WorkflowFileName = "WORKFLOW.md";

    private static readonly Regex TemplateVariableRegex = CreateTemplateVariableRegex();

    private readonly IBoardWorkflowStore _store;
    private readonly IWorkflowFileStore _fileStore;
    private readonly IFileSystemWatcher _fileWatcher;
    private readonly IEventBus _eventBus;
    private readonly WorkflowDefinitionVersionGate _versionGate;
    private readonly TimeProvider _timeProvider;

    public WorkflowDefinitionLoader(
        IBoardWorkflowStore store,
        IWorkflowFileStore fileStore,
        IFileSystemWatcher fileWatcher,
        IEventBus eventBus,
        WorkflowDefinitionVersionGate versionGate,
        TimeProvider timeProvider)
    {
        _store = store;
        _fileStore = fileStore;
        _fileWatcher = fileWatcher;
        _eventBus = eventBus;
        _versionGate = versionGate;
        _timeProvider = timeProvider;
    }

    public async Task<BoardWorkflowDto> GetAsync(Guid boardId, CancellationToken ct)
    {
        var board = await LoadBoardAsync(boardId, ct);
        WatchBoard(board);
        var active = GetActiveDefinition(board);
        var fileContent = await _fileStore.ReadAsync(board, ct);
        if (!string.IsNullOrWhiteSpace(fileContent))
        {
            try
            {
                var reloaded = await ReloadContentAsync(board, fileContent, publish: false, ct);
                if (reloaded is not null)
                    return ToDto(board, reloaded);
            }
            catch (ValidationException) when (active is not null)
            {
                return ToDto(board, active);
            }
        }

        if (active is not null)
            return ToDto(board, active);

        return new BoardWorkflowDto(
            board.Id,
            DefinitionId: null,
            Version: 0,
            Name: WorkflowFileName,
            Content: CreateDefaultContent(board),
            FilePath: _fileStore.GetWorkflowFilePath(board),
            UpdatedAt: null);
    }

    public async Task<BoardWorkflowDto> UpdateAsync(Guid boardId, UpdateBoardWorkflowRequest request, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Content))
            throw new ValidationException(nameof(UpdateBoardWorkflowRequest.Content), "Workflow content is required.");

        var board = await LoadBoardAsync(boardId, ct);
        WatchBoard(board);
        ParsedWorkflowDefinition parsed;
        try
        {
            parsed = Parse(request.Content);
            // Fail before writing the file when tracker.kind is present but unparseable.
            ApplyTrackerKindFromContent(board, request.Content, UtcNow());
        }
        catch (ValidationException ex)
        {
            await PublishReloadedAsync(board.Id, ok: false, version: null, error: FlattenValidationErrors(ex), ct);
            throw;
        }

        await _fileStore.WriteAsync(board, request.Content, ct);
        WatchBoard(board);
        var definition = await SaveNewVersionAsync(board, request.Content, parsed.Name, ct);

        await PublishReloadedAsync(board.Id, ok: true, definition.Version, error: null, ct);
        await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = board.Id }, ct);
        return ToDto(board, definition);
    }

    public async Task<BoardWorkflowDto?> ReloadFromFileAsync(Guid boardId, CancellationToken ct)
    {
        var board = await LoadBoardAsync(boardId, ct);
        WatchBoard(board);
        var content = await _fileStore.ReadAsync(board, ct);
        if (string.IsNullOrWhiteSpace(content))
            return GetActiveDefinition(board) is { } active ? ToDto(board, active) : null;

        try
        {
            var definition = await ReloadContentAsync(board, content, publish: true, ct);
            return definition is not null ? ToDto(board, definition) : null;
        }
        catch (ValidationException ex)
        {
            await PublishReloadedAsync(board.Id, ok: false, version: null, FlattenValidationErrors(ex), ct);
            return GetActiveDefinition(board) is { } active ? ToDto(board, active) : null;
        }
    }

    public static ParsedWorkflowDefinition Parse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ValidationException(nameof(content), "Workflow content is required.");

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
            throw new ValidationException("workflow", "WORKFLOW.md must start with YAML front matter delimited by '---'.");

        var closingIndex = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---")
            {
                closingIndex = i;
                break;
            }
        }

        if (closingIndex < 0)
            throw new ValidationException("workflow", "WORKFLOW.md front matter must end with a closing '---' line.");

        var frontMatter = string.Join(Environment.NewLine, lines.Skip(1).Take(closingIndex - 1));
        var prompt = string.Join(Environment.NewLine, lines.Skip(closingIndex + 1));
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ValidationException("workflow", "WORKFLOW.md must include a Markdown prompt body.");

        try
        {
            var hooks = WorkflowDefinitionParser.ParseYamlHooks(frontMatter);
            var name = ParseName(frontMatter) ?? WorkflowFileName;
            return new ParsedWorkflowDefinition(name, frontMatter, prompt, hooks);
        }
        catch (YamlException ex)
        {
            throw new ValidationException("yaml", ex.Message);
        }
    }

    public static bool TryParseContent(
        string? content,
        out ParsedWorkflowDefinition? definition,
        out string? error)
    {
        definition = null;
        error = null;
        if (string.IsNullOrWhiteSpace(content))
            return false;

        try
        {
            definition = Parse(content);
            return true;
        }
        catch (ValidationException ex)
        {
            error = FlattenValidationErrors(ex);
            return false;
        }
    }

    public static string RenderPrompt(
        string prompt,
        IReadOnlyDictionary<string, string?> variables)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ValidationException(nameof(prompt), "Prompt template must not be empty.");

        var rendered = TemplateVariableRegex.Replace(prompt, match =>
        {
            var key = match.Groups["name"].Value;
            if (!variables.TryGetValue(key, out var value))
                throw new ValidationException("prompt", $"Unknown workflow prompt variable '{key}'.");

            return value ?? string.Empty;
        });

        if (rendered.Contains("{{", StringComparison.Ordinal) || rendered.Contains("}}", StringComparison.Ordinal))
            throw new ValidationException("prompt", "Workflow prompt contains a malformed template expression.");

        return rendered;
    }

    public static IReadOnlyDictionary<string, string?> BuildPromptVariables(Card card, Worktree? worktree)
    {
        var now = DateTime.UtcNow;
        var effective = CardRanking.EffectiveUrgency(card, now);
        var rank = CardRanking.Rank(card, now).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["issue.identifier"] = card.ExternalIssueRef?.ExternalKey ?? card.Identifier,
            ["issue.title"] = card.Title,
            ["issue.description"] = card.Description,
            ["issue.priority"] = rank,
            ["issue.url"] = card.ExternalIssueRef?.Url,
            ["issue.tracker"] = card.ExternalIssueRef is { } ext
                ? TrackerIssueCitation.DisplayName(ext.TrackerKind)
                : null,
            ["issue.citation"] = TrackerIssueCitation.Suffix(card),
            ["card.identifier"] = card.Identifier,
            ["card.title"] = card.Title,
            ["card.description"] = card.Description,
            ["card.priority"] = rank,
            ["card.importance"] = card.Importance.ToString(),
            ["card.urgency"] = card.Urgency.ToString(),
            ["card.effective_urgency"] = effective.ToString(),
            ["card.quadrant"] = CardRanking.Quadrant(card.Importance, effective).ToString(),
            ["card.due_at"] = card.DueAt?.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            ["card.position"] = card.Position?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["board.id"] = card.BoardId.ToString(),
            ["workspace.path"] = worktree?.Path,
            ["workspace.branch"] = worktree?.Branch,
            ["workspace.repo_path"] = worktree?.RepoPath,
            ["workspace.base_ref"] = worktree?.BaseRef
        };
    }

    public static string CreateDefaultContent(Board board) =>
        $$$"""
        ---
        name: {{{EscapeYamlScalar(board.Name)}}}
        agent:
          max_concurrent: {{{Math.Max(1, board.MaxConcurrentSessions)}}}
        ---
        Work on card {{ card.identifier }}{{ issue.citation }}: {{ issue.title }}

        Importance: {{ card.importance }}
        Urgency: {{ card.urgency }}

        {{ issue.description }}
        """;

    private async Task<Board> LoadBoardAsync(Guid boardId, CancellationToken ct)
    {
        return await _store.FindBoardAsync(boardId, ct)
            ?? throw new NotFoundException(nameof(Board), boardId);
    }

    private void WatchBoard(Board board)
    {
        var path = _fileStore.GetWorkflowFilePath(board);
        if (path is null)
            return;

        var directory = Path.GetDirectoryName(path);
        var fileName = Path.GetFileName(path);
        if (!string.IsNullOrWhiteSpace(directory) && !string.IsNullOrWhiteSpace(fileName))
            _fileWatcher.Watch(board.Id, directory, fileName);
    }

    private async Task<BoardWorkflowDefinition?> ReloadContentAsync(
        Board board,
        string content,
        bool publish,
        CancellationToken ct)
    {
        var active = GetActiveDefinition(board);
        if (active is not null && active.Content == content)
        {
            if (publish)
                await PublishReloadedAsync(board.Id, ok: true, active.Version, error: null, ct);

            return active;
        }

        var parsed = Parse(content);
        // Same activation path as UpdateAsync — file reload must flip TrackerKind too.
        ApplyTrackerKindFromContent(board, content, UtcNow());
        var definition = await SaveNewVersionAsync(board, content, parsed.Name, ct);
        if (publish)
            await PublishReloadedAsync(board.Id, ok: true, definition.Version, error: null, ct);

        return definition;
    }

    private async Task<BoardWorkflowDefinition> SaveNewVersionAsync(
        Board board,
        string content,
        string name,
        CancellationToken ct)
    {
        using var lease = await _versionGate.EnterAsync(board.Id, ct);
        var now = UtcNow();

        // Derive TrackerKind from the workflow YAML before the version write so an unparseable
        // kind fails the save (ValidationException) and leaves the board unchanged.
        ApplyTrackerKindFromContent(board, content, now);

        var definitions = await _store.DefinitionsAsync(board.Id, ct);
        var active = definitions
            .Where(d => d.IsActive)
            .OrderByDescending(d => d.Version)
            .FirstOrDefault();
        var repo = IssueTrackerConfigParser.PickupRepository(content);
        if (repo is null || board.TrackerKind != TrackerKind.GitHubIssues)
            board.ReviewPickupEnabledAtUtc = null;
        else if (board.ReviewPickupEnabledAtUtc is null || repo != IssueTrackerConfigParser.PickupRepository(active?.Content))
            board.ReviewPickupEnabledAtUtc = now;


        if (active is not null && active.Content == content)
        {
            // Content unchanged, but TrackerKind may still need persisting (e.g. DB was hand-edited
            // out of lockstep with the YAML — keep the derived index honest on every save).
            await _store.SaveAsync(ct);
            return active;
        }

        foreach (var activeDefinition in definitions.Where(d => d.IsActive))
            activeDefinition.IsActive = false;

        var nextVersion = definitions.Count == 0
            ? 1
            : definitions.Max(d => d.Version) + 1;
        var definition = new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            Version = nextVersion,
            Name = name,
            Content = content,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };
        board.WorkflowDefinitions.Add(definition);
        board.UpdatedAt = now;
        _store.AddDefinition(definition);
        await _store.SaveAsync(ct);
        return definition;
    }

    /// <summary>
    /// CARD-0166: Board.TrackerKind is a derived index of the active workflow's tracker.kind.
    /// Block removal deactivates to Internal; first Internal→external flip stamps TrackerActivatedAt
    /// once (never moved on reactivation — it is the OUT-create watermark).
    /// </summary>
    private static void ApplyTrackerKindFromContent(Board board, string content, DateTime utcNow)
    {
        if (!TryParseContent(content, out var parsed, out _) || parsed is null)
            return;

        if (!IssueTrackerConfigParser.TryResolveBoardTrackerKind(
                parsed.FrontMatter,
                out var kind,
                out var error))
        {
            var field = error is not null
                && error.Contains("import_column", StringComparison.OrdinalIgnoreCase)
                ? "tracker.import_column"
                : error?.StartsWith("Review pickup", StringComparison.Ordinal) == true
                    ? "tracker.review_pickup" : "tracker.kind";
            throw new ValidationException(field, error ?? "Tracker kind is invalid.");
        }

        var wasInternal = board.TrackerKind == TrackerKind.Internal;
        board.TrackerKind = kind;
        if (wasInternal
            && kind != TrackerKind.Internal
            && board.TrackerActivatedAt is null)
        {
            board.TrackerActivatedAt = utcNow;
        }
    }

    private BoardWorkflowDto ToDto(Board board, BoardWorkflowDefinition definition) =>
        new(
            board.Id,
            definition.Id,
            definition.Version,
            definition.Name,
            definition.Content,
            _fileStore.GetWorkflowFilePath(board),
            definition.UpdatedAt);

    private static BoardWorkflowDefinition? GetActiveDefinition(Board board) =>
        board.WorkflowDefinitions
            .Where(d => d.IsActive)
            .OrderByDescending(d => d.Version)
            .FirstOrDefault();

    private async Task PublishReloadedAsync(
        Guid boardId,
        bool ok,
        int? version,
        string? error,
        CancellationToken ct)
    {
        await _eventBus.PublishToAllAsync(
            "WorkflowReloaded",
            new { boardId, ok, version, error },
            ct);
    }

    private static string FlattenValidationErrors(ValidationException ex) =>
        string.Join(" ", ex.Errors.SelectMany(kvp => kvp.Value.Select(v => $"{kvp.Key}: {v}")));

    private static string? ParseName(string yaml)
    {
        var yamlStream = SafeYaml.Load(yaml);
        if (yamlStream.Documents.Count == 0
            || yamlStream.Documents[0].RootNode is not YamlMappingNode rootMapping)
        {
            return null;
        }

        var key = new YamlScalarNode("name");
        return rootMapping.Children.TryGetValue(key, out var value)
            && value is YamlScalarNode scalar
            && !string.IsNullOrWhiteSpace(scalar.Value)
                ? scalar.Value.Trim()
                : null;
    }

    private static string EscapeYamlScalar(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? "WORKFLOW"
            : value.Replace(":", "-", StringComparison.Ordinal).Trim();

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    [GeneratedRegex(@"\{\{\s*(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)\s*\}\}", RegexOptions.Compiled)]
    private static partial Regex CreateTemplateVariableRegex();
}

public sealed record ParsedWorkflowDefinition(
    string Name,
    string FrontMatter,
    string PromptMarkdown,
    WorkflowHooks Hooks);

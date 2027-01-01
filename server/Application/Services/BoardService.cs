using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class BoardService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IBoardStore _store;
    private readonly IBoardRuntimeStore _runtime;
    private readonly IUnitOfWork _unitOfWork;
    private readonly CardTaskFileService? _cardFiles;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly ContextWindowSettings _contextWindow;
    private readonly CardsSettings _cards;
    private readonly ILogger<BoardService>? _logger;

    public BoardService(
        IBoardStore store,
        IBoardRuntimeStore runtime,
        IUnitOfWork unitOfWork,
        IEventBus eventBus,
        TimeProvider timeProvider,
        IOptions<ContextWindowSettings>? contextWindow = null,
        ILogger<BoardService>? logger = null,
        IOptions<CardsSettings>? cards = null,
        CardTaskFileService? cardFiles = null)
    {
        _store = store;
        _runtime = runtime;
        _unitOfWork = unitOfWork;
        _cardFiles = cardFiles;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _contextWindow = contextWindow?.Value ?? new ContextWindowSettings();
        _logger = logger;
        _cards = cards?.Value ?? new CardsSettings();
    }

    public async Task<IReadOnlyList<BoardSummaryDto>> GetAllAsync(CancellationToken ct) =>
        await GetAllAsync(includeArchived: false, ct);

    public Task<IReadOnlyList<BoardSummaryDto>> GetAllAsync(bool includeArchived, CancellationToken ct) =>
        _store.ListAsync(includeArchived, ct);

    public async Task<BoardDetailDto> GetByIdAsync(Guid id, CancellationToken ct) =>
        await GetByIdAsync(id, includeArchived: false, summary: false, ct);

    public async Task<BoardDetailDto> GetByIdAsync(Guid id, bool includeArchived, CancellationToken ct)
        => await GetByIdAsync(id, includeArchived, summary: false, ct);

    public async Task<BoardDetailDto> GetByIdAsync(
        Guid id, bool includeArchived, bool summary, CancellationToken ct)
    {
        if (summary)
            return await GetSummaryAsync(id, includeArchived, ct);

        var board = await LoadBoardAsync(id, ct);
        var detail = ToDetailDto(board, includeArchived) with
        {
            Pipeline = await _runtime.ResolvePipelineAsync(board, ct)
        };
        detail = await WithBlockersAsync(detail, ct);
        return await _runtime.AttachSessionContextAsync(detail, _contextWindow, _logger, ct);
    }

    // The summary view reads the board without tracking, sends only the newest Cards:SummaryTerminalCards of each terminal
    // column and says every column's card count. The Antiphon board's Done column held 2,582 of its 2,915 cards
    // (4.9 MB of JSON, about 3 s) in January 2027.
    private async Task<BoardDetailDto> GetSummaryAsync(Guid id, bool includeArchived, CancellationToken ct)
    {
        var terminalCards = _cards.SummaryTerminalCards > 0 ? _cards.SummaryTerminalCards : int.MaxValue;
        var graph = await _store.LoadSummaryGraphAsync(id, includeArchived, terminalCards, ct)
            ?? throw new NotFoundException(nameof(Board), id);
        var detail = ToDetailDto(graph.Board, includeArchived) with
        {
            Pipeline = await _runtime.ResolvePipelineAsync(graph.Board, ct)
        };
        detail = detail with
        {
            Columns = detail.Columns
                .Select(column => column with
                {
                    CardCount = graph.ColumnCardCounts.GetValueOrDefault(column.Id),
                    OlderBefore = graph.OlderBefore.GetValueOrDefault(column.Id)?.Token,
                    OlderVersion = graph.OlderVersion.GetValueOrDefault(column.Id),
                })
                .ToList(),
        };
        detail = await WithBlockersAsync(detail, ct);
        return ToSummaryBoardDto(detail, _cards.SummaryPreviewChars);
    }

    /// <summary>
    /// One column's cards newest first, in the summary projection: what the board page's "Show older" asks for after the
    /// summary view sent a terminal column's newest cards.
    /// </summary>
    /// <remarks>CARD-2931: paged by cursor, not offset: <paramref name="before"/> is the <c>Next</c> of the previous page
    /// (or the column's <c>OlderBefore</c> from the summary), so a card finishing or reopening meanwhile never shifts a page.
    /// Without <paramref name="take"/> the page is <see cref="DefaultColumnPage"/> capped at <c>Cards:MaxListResults</c>,
    /// and the answer says the size it used.</remarks>
    public async Task<BoardColumnCardsDto> GetColumnCardsAsync(
        Guid boardId, Guid columnId, string? before, int? take, bool includeArchived, CancellationToken ct)
    {
        ColumnCursor? cursor = null;
        if (before is not null && !ColumnCursor.TryParse(before, out cursor))
            throw new ValidationException("before", "before must be a cursor this route returned.");
        var limit = Math.Max(1, _cards.MaxListResults);
        var size = take ?? Math.Min(DefaultColumnPage, limit);
        if (size <= 0 || size > limit) throw new ValidationException("take", $"take must be between 1 and {limit}.");
        var columns = await _store.ListColumnsAsync(boardId, ct);
        if (columns.Count == 0 && !await _store.ExistsAsync(boardId, ct)) throw new NotFoundException(nameof(Board), boardId);
        if (columns.All(c => c.Id != columnId)) throw new NotFoundException(nameof(BoardColumn), columnId);

        var (cards, total, version, nextCursor) = await _store.ListColumnCardsAsync(boardId, columnId, includeArchived, cursor, size, ct);
        var now = DateTime.UtcNow;
        var dtos = cards.Select(card => ToCardDto(card, now)).ToList();
        var blockers = await _runtime.LoadBlockersAsync(dtos.Select(card => card.Id).ToList(), ct);
        var page = dtos
            .Select(card => ToSummaryDto(CardBlockers.AttachSummaries(card, blockers), _cards.SummaryPreviewChars))
            .ToList();
        return new BoardColumnCardsDto(page, total, nextCursor?.Token, size, version);
    }

    /// <summary>The "Show older" page size when the caller names none; <c>Cards:MaxListResults</c> caps it.</summary>
    public const int DefaultColumnPage = 200;

    private async Task<BoardDetailDto> WithBlockersAsync(BoardDetailDto detail, CancellationToken ct)
    {
        var blockers = await _runtime.LoadBlockersAsync(
            detail.Columns.SelectMany(column => column.Cards).Select(card => card.Id).ToList(), ct);
        return detail with
        {
            Columns = detail.Columns.Select(column => column with
            {
                Cards = column.Cards.Select(card => CardBlockers.AttachSummaries(card, blockers)).ToList(),
            }).ToList(),
        };
    }

    /// <summary>
    /// The board's columns and nothing else — every column carries the <c>IsActive</c> /
    /// <c>IsTerminal</c> / <c>Name</c> a caller needs to pick a move target, and no cards.
    /// </summary>
    /// <remarks>
    /// <see cref="GetByIdAsync(Guid, CancellationToken)"/> is the only way to learn a column id
    /// today, and it carries every card on the board with it — 252 KB measured on the Antiphon
    /// board. A script resolving "which column is Done" should not have to download the board to
    /// find out, and neither should anything else that only wants the shape.
    /// </remarks>
    public async Task<IReadOnlyList<BoardColumnDto>> GetColumnsAsync(Guid id, CancellationToken ct)
    {
        if (!await _store.ExistsAsync(id, ct))
            throw new NotFoundException(nameof(Board), id);

        var columns = await _store.ListColumnsAsync(id, ct);

        return columns
            .Select(c => new BoardColumnDto(
                c.Id,
                c.StateKey,
                c.Name,
                c.ColumnOrder,
                c.CardStatus,
                c.IsActive,
                c.IsTerminal,
                c.MaxConcurrentSessions,
                []))
            .ToList();
    }

    public async Task<BoardDetailDto> SetPipelineAsync(Guid id, Guid? definitionId, CancellationToken ct)
    {
        var board = await _store.FindAsync(id, ct)
            ?? throw new NotFoundException(nameof(Board), id);
        if (definitionId is { } selected)
        {
            var definition = await _store.FindPipelineAsync(selected, ct)
                ?? throw new NotFoundException(nameof(PipelineDefinition), selected);
            if (definition.ArchivedAt is not null)
                throw new ConflictException($"Pipeline definition '{definition.Name}' is archived.", "pipeline_definition_archived");
        }
        board.PipelineDefinitionId = definitionId;
        board.UpdatedAt = _timeProvider.GetUtcNow().UtcDateTime;
        await _unitOfWork.SaveAsync(ct);
        return await GetByIdAsync(id, ct);
    }

    public async Task<BoardDetailDto> CreateAsync(CreateBoardRequest request, CancellationToken ct)
    {
        ValidateBoardRequest(request);
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterProjectAsync(request.ProjectId, true, null, ct);

        var project = await _store.FindProjectAsync(request.ProjectId, ct)
            ?? throw new NotFoundException(nameof(Project), request.ProjectId);
        await _store.ReloadProjectAsync(project, ct);
        if (project.ArchivedAt is not null)
            throw new ConflictException($"Project '{project.Name}' is archived; unarchive it before adding a board.");

        var duplicate = await _store.NameExistsAsync(request.ProjectId, request.Name.Trim(), ct);
        if (duplicate)
            throw new ConflictException($"Board '{request.Name}' already exists for project '{project.Name}'.");

        var now = UtcNow();
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = request.Name.Trim(),
            SyncCardFiles = request.SyncCardFiles ?? false,
            Description = request.Description?.Trim() ?? string.Empty,
            TrackerKind = TrackerKind.Internal,
            MaxConcurrentSessions = request.MaxConcurrentSessions,
            CreatedAt = now,
            UpdatedAt = now,
            Project = project
        };
        foreach (var column in CreateDefaultColumns(board, now))
            board.Columns.Add(column);

        if (_cardFiles is not null) await _cardFiles.ValidateCandidateTargetAsync(board, ct);
        if (board.SyncCardFiles)
        {
            if (_cardFiles is null) throw new ConflictException("Card-file policy service is unavailable.", "card_file_policy_refused");
            await _cardFiles.ValidateEnableAsync(board, ct);
        }
        _store.Add(board);
        await _unitOfWork.SaveAsync(ct);
        _cardFiles?.InvalidateBoardLookups();
        await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = board.Id }, ct);

        return await GetByIdAsync(board.Id, ct);
    }

    /// <summary>
    /// Deletes a board and everything beneath it. If that leaves its project with nothing at all —
    /// no other boards, no workflows — the project goes too: a board and its project are usually
    /// created together and named the same, so an empty project left behind is just litter.
    /// </summary>
    public async Task<DeleteBoardResultDto> DeleteAsync(Guid id, CancellationToken ct)
    {
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterBoardAsync(id, true, ct);
        var board = await _store.FindSnapshotAsync(id, ct)
            ?? throw new NotFoundException(nameof(Board), id);

        if (_cardFiles is not null) await _cardFiles.EnsureDrainedAsync(board.ProjectId, id, ct);

        var projectIsEmpty = await _runtime.DeleteCascadeAsync(board, _timeProvider.GetUtcNow().UtcDateTime, ct);
        _cardFiles?.InvalidateBoardLookups();

        await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = id, deleted = true }, ct);

        return new DeleteBoardResultDto(id, board.ProjectId, projectIsEmpty);
    }

    public async Task<BoardSummaryDto> ArchiveAsync(
        Guid id, ArchiveBoardRequest request, CancellationToken ct)
    {
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterBoardAsync(id, true, ct);
        EntityArchive.Validate(request.Reason, request.ArchivedBy);

        var board = await _store.FindForArchiveAsync(id, ct)
            ?? throw new NotFoundException(nameof(Board), id);
        await _store.ReloadBoardAsync(board, ct);
        if (board.ArchivedAt is not null)
            throw new ConflictException($"Board '{board.Name}' is already archived.");

        await _runtime.EnsureArchiveableAsync(board, ct);

        var now = UtcNow();
        board.ArchivedAt = now;
        board.ArchivedReason = request.Reason.Trim();
        board.ArchivedBy = string.IsNullOrWhiteSpace(request.ArchivedBy) ? null : request.ArchivedBy.Trim();
        board.UpdatedAt = now;
        await _unitOfWork.SaveAsync(ct);
        _cardFiles?.InvalidateBoardLookups();
        await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = board.Id, archived = true }, ct);
        return ToSummaryDto(board);
    }

    public async Task<BoardSummaryDto> UnarchiveAsync(
        Guid id, UnarchiveBoardRequest request, CancellationToken ct)
    {
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterBoardAsync(id, true, ct);
        EntityArchive.Validate(request.Reason, request.UnarchivedBy);

        var board = await _store.FindForArchiveAsync(id, ct)
            ?? throw new NotFoundException(nameof(Board), id);
        await _store.ReloadBoardAsync(board, ct);
        if (board.ArchivedAt is null)
            throw new ConflictException($"Board '{board.Name}' is not archived.");

        board.ArchivedAt = null;
        board.ArchivedReason = null;
        board.ArchivedBy = null;
        board.UpdatedAt = UtcNow();
        await _unitOfWork.SaveAsync(ct);
        _cardFiles?.InvalidateBoardLookups();
        await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = board.Id, archived = false }, ct);
        return ToSummaryDto(board);
    }

    internal static BoardDetailDto ToDetailDto(Board board) => ToDetailDto(board, includeArchived: false);

    /// <remarks>
    /// Archived cards are filtered HERE, not by a global EF query filter. A global filter would
    /// also shrink <c>CardService.NextIdentifierAsync</c>'s view of the board, which is how the
    /// identifier allocator learns a number is taken — and resurrect CARD-0005 (an archived
    /// CARD-0007's number handed out again to a new card) for every card ever archived. A test
    /// pins that.
    /// </remarks>
    internal static BoardDetailDto ToDetailDto(Board board, bool includeArchived)
    {
        var now = DateTime.UtcNow;
        var cardsByColumn = board.Cards
            .Where(c => includeArchived || c.ArchivedAt == null)
            .GroupBy(c => c.BoardColumnId)
            .ToDictionary(g => g.Key, g => g
                .OrderBy(c => CardRanking.OrderKey(c, now))
                .ToList());

        var columns = board.Columns
            .OrderBy(c => c.ColumnOrder)
            .Select(column => new BoardColumnDto(
                column.Id,
                column.StateKey,
                column.Name,
                column.ColumnOrder,
                column.CardStatus,
                column.IsActive,
                column.IsTerminal,
                column.MaxConcurrentSessions,
                cardsByColumn.GetValueOrDefault(column.Id, [])
                    .Select(c => ToCardDto(c, now))
                    .ToList()))
            .ToList();

        return new BoardDetailDto(
            board.Id,
            board.ProjectId,
            board.Project.Name,
            board.Name,
            board.Description,
            board.TrackerKind,
            board.MaxConcurrentSessions,
            columns,
            board.CreatedAt,
            board.UpdatedAt,
            board.ArchivedAt,
            board.ArchivedReason,
            board.ArchivedBy) { SyncCardFiles = board.SyncCardFiles, PipelineDefinitionId = board.PipelineDefinitionId };
    }

    internal static BoardSummaryDto ToSummaryDto(Board board) =>
        new(
            board.Id,
            board.ProjectId,
            board.Project.Name,
            board.Name,
            board.Description,
            board.TrackerKind,
            board.MaxConcurrentSessions,
            board.Cards.Count(c => c.ArchivedAt == null),
            board.CreatedAt,
            board.UpdatedAt,
            board.ArchivedAt,
            board.ArchivedReason,
            board.ArchivedBy) { SyncCardFiles = board.SyncCardFiles };

    internal static CardDto ToCardDto(Card card, DateTime? now = null)
    {
        var utc = now ?? DateTime.UtcNow;
        var effective = CardRanking.EffectiveUrgency(card, utc);
        return new CardDto(
            card.Id,
            card.BoardId,
            card.BoardColumnId,
            card.OwnerSessionId,
            card.CurrentWorktreeId,
            card.AssignedAgentId,
            card.AssignedAgent?.Name,
            card.AgentQueuePosition,
            card.ActiveWorkflowRunId,
            card.ActiveWorkflowRun?.Status,
            card.ActiveWorkflowRun?.CurrentStage?.Name,
            card.Identifier,
            card.Title,
            card.Description,
            card.Importance,
            card.ImportanceProvenance,
            card.Urgency,
            card.DueAt,
            card.UrgentSince,
            effective,
            CardRanking.Quadrant(card.Importance, effective),
            CardRanking.Rank(card, utc),
            card.Position,
            ParseLabels(card.LabelsJson),
            card.Status,
            card.ConcurrencyToken,
            card.CreatedAt,
            card.UpdatedAt,
            card.StartedAt,
            card.CompletedAt,
            card.TerminalReason,
            card.AgentSessions
                .OrderByDescending(s => s.CreatedAt)
                .Select(s => new AgentSessionSummaryDto(
                    s.Id,
                    s.DefinitionName,
                    s.AgentKind,
                    s.Status,
                    s.Cwd,
                    s.CreatedAt,
                    s.StartedAt,
                    s.LastSeenAt,
                    s.EndedAt,
                    s.ExitCode,
                    s.FailureReason,
                    s.TuiProfileRevisionId,
                    s.EffectiveModelId,
                    TerminationSource: s.TerminationSource, ExitSignal: s.ExitSignal,
                    ExitStopIntent: SessionExitEvidence.ReadIntent(s.ExitStopIntentJson)))
                .ToList(),
            card.RevisionCount,
            card.ArchivedAt,
            card.ArchivedReason,
            card.ArchivedBy,
            card.AutoDispatchHeldAt,
            card.ExternalIssueRef is { } ext
                ? new ExternalIssueDto(
                    ext.TrackerKind,
                    ext.ExternalKey,
                    ext.Url,
                    ext.Author,
                    ext.AuthorIsOperator,
                    NeedsHumanReview(card))
                : null,
            card.Alias) { CardFileVisibility = card.CardFileVisibility, HasPrivateNotes = card.PrivateNotes.Length > 0,
                CodeVerificationPolicy = card.CodeVerificationPolicy, ReviewVerificationPolicy = card.ReviewVerificationPolicy,
                RequiredPlatform = card.RequiredPlatform, EstimateDays = card.EstimateDays,
                OwnerLogin = card.OwnerLogin, CreatedByLogin = card.CreatedByLogin };
    }

    /// <summary>
    /// Derived at read time (CARD-0327 decision 7): an import-origin card from a non-operator
    /// author that nobody has rated, still in Backlog. Rating, moving, or archiving clears it.
    /// </summary>
    internal static bool NeedsHumanReview(Card card)
    {
        var ext = card.ExternalIssueRef;
        return ext is not null
            && ext.Origin == ExternalIssueOrigin.ExternalImport
            && ext.AuthorIsOperator == false
            && card.ImportanceProvenance == CardImportanceProvenance.Auto
            && card.Status == CardStatus.Backlog
            && card.ArchivedAt is null;
    }

    /// <summary>Reuses the full-card projection, then removes data list surfaces never render.</summary>
    internal static CardDto ToSummaryDto(CardDto card, int previewChars)
    {
        var description = Preview(card.Description, previewChars);
        var terminalReason = card.TerminalReason is null
            ? new TextPreview(null, false)
            : Preview(card.TerminalReason, previewChars);

        return card with
        {
            Description = description.Text ?? string.Empty,
            TerminalReason = terminalReason.Text,
            Sessions = [],
            HasMore = description.HasMore || terminalReason.HasMore,
        };
    }

    private static BoardDetailDto ToSummaryBoardDto(BoardDetailDto board, int previewChars) => board with
    {
        Columns = board.Columns
            .Select(column => column with
            {
                Cards = column.Cards.Select(card => ToSummaryDto(card, previewChars)).ToList(),
            })
            .ToList(),
    };

    private static TextPreview Preview(string? value, int previewChars)
    {
        if (value is null || value.Length <= previewChars)
            return new TextPreview(value, false);

        var limit = Math.Max(1, previewChars);
        var boundary = value.LastIndexOfAny([' ', '\t', '\r', '\n'], Math.Min(limit - 1, value.Length - 1));
        if (boundary <= 0)
        {
            // A single word longer than the limit has no earlier legal cut point. Keep the word
            // intact rather than producing a misleading fragment, then mark it as a preview.
            boundary = value.IndexOfAny([' ', '\t', '\r', '\n'], limit);
            if (boundary < 0)
                return new TextPreview(value, false);
        }

        return new TextPreview(value[..boundary].TrimEnd() + "…", true);
    }

    private sealed record TextPreview(string? Text, bool HasMore);

    internal static CardRevisionDto ToRevisionDto(CardRevision revision)
    {
        return new CardRevisionDto(
            revision.Id,
            revision.CardId,
            revision.RevisionNumber,
            revision.Kind,
            revision.Title,
            revision.Description,
            revision.Importance,
            revision.Urgency,
            revision.DueAt,
            revision.Position,
            revision.LabelsJson is null ? null : ParseLabels(revision.LabelsJson),
            revision.FromColumnId,
            revision.ToColumnId,
            revision.FromStatus,
            revision.ToStatus,
            revision.Reason,
            revision.EditedBy,
            revision.CreatedAt,
            revision.TerminalReason,
            revision.CompletedAt,
            revision.Alias) { EditedByKind = revision.EditedByKind, CardFileVisibility = revision.Kind == CardRevisionKind.ContentEdit ? revision.CardFileVisibility : null,
                HasPrivateNotes = revision.Kind != CardRevisionKind.ContentEdit || revision.PrivateNotes is null ? null : revision.PrivateNotes.Length > 0,
                CodeVerificationPolicy = revision.Kind == CardRevisionKind.ContentEdit ? revision.CodeVerificationPolicy : null,
                ReviewVerificationPolicy = revision.Kind == CardRevisionKind.ContentEdit ? revision.ReviewVerificationPolicy : null,
                RequiredPlatform = revision.Kind == CardRevisionKind.ContentEdit ? revision.RequiredPlatform : null,
                EstimateDays = revision.Kind == CardRevisionKind.ContentEdit ? revision.EstimateDays : null,
                RelatedCardId = revision.RelatedCardId,
                RelatedCardIdentifier = revision.RelatedCardIdentifier,
                RelationshipKind = revision.RelationshipKind };
    }

    internal async Task<Board> LoadBoardAsync(Guid id, CancellationToken ct) =>
        await _store.LoadGraphAsync(id, ct) ?? throw new NotFoundException(nameof(Board), id);

    internal static IReadOnlyList<BoardColumn> CreateDefaultColumns(Board board, DateTime utcNow)
    {
        return
        [
            NewColumn(board, "backlog", "Backlog", 0, CardStatus.Backlog, isActive: false, isTerminal: false, utcNow),
            NewColumn(board, "in-progress", "In Progress", 1, CardStatus.InProgress, isActive: true, isTerminal: false, utcNow),
            NewColumn(board, "review", "Review", 2, CardStatus.Review, isActive: false, isTerminal: false, utcNow),
            NewColumn(board, "done", "Done", 3, CardStatus.Done, isActive: false, isTerminal: true, utcNow),
            NewColumn(board, "needs-decision", "Needs decision", 4, CardStatus.NeedsDecision, isActive: false, isTerminal: false, utcNow)
        ];
    }

    private static BoardColumn NewColumn(
        Board board,
        string stateKey,
        string name,
        int order,
        CardStatus status,
        bool isActive,
        bool isTerminal,
        DateTime utcNow)
    {
        return new BoardColumn
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = stateKey,
            Name = name,
            ColumnOrder = order,
            CardStatus = status,
            IsActive = isActive,
            IsTerminal = isTerminal,
            CreatedAt = utcNow,
            UpdatedAt = utcNow,
            Board = board
        };
    }

    internal static IReadOnlyList<string> ParseLabels(string labelsJson) =>
        CardLabels.ParseLabels(labelsJson);

    internal static string SerializeLabels(IReadOnlyList<string>? labels) =>
        JsonSerializer.Serialize(labels ?? [], JsonOptions);

    private static void ValidateBoardRequest(CreateBoardRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.ProjectId == Guid.Empty)
            errors[nameof(request.ProjectId)] = ["Project id is required."];
        if (string.IsNullOrWhiteSpace(request.Name))
            errors[nameof(request.Name)] = ["Board name is required."];
        if (request.MaxConcurrentSessions <= 0)
            errors[nameof(request.MaxConcurrentSessions)] = ["Max concurrent sessions must be positive."];

        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;
}

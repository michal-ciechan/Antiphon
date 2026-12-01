using System.Data;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Antiphon.Server.Application.Services;

public sealed class CardService : IScheduledCardActions
{
    /// <summary>The <c>Cards.Title</c> column is varchar(300); anything longer is a 400, not a 500.</summary>
    public const int MaxTitleLength = 300;

    /// <summary>
    /// The description ceiling, in CHARACTERS. Deliberately an application constant rather than a
    /// schema fact — the column is <c>text</c>, so raising this is a one-line change with no
    /// migration. 4,000 (the old <c>varchar</c>) was already too small for the house style, where
    /// the detail is the point and a correction only makes a description grow.
    /// </summary>
    /// <remarks>
    /// Callers composing corrections programmatically need a deterministic pre-check, so the limit
    /// and the actual length are both named in the validation error.
    ///
    /// <para><see cref="BuildPrompt"/> still embeds the description verbatim. CARD-0025's
    /// <c>TypedBodySpill</c> then measures the composed spawn prompt against
    /// <c>BriefInlineMaxBytes</c> (inbox 900 B, modern 43 200 B) and writes an oversize body to
    /// <c>{cwd}/.antiphon/inbox/spawn-{{id}}.md</c> so the pty is typed a pointer, not 20 k
    /// characters. A filesystem failure falls back to typing the original.</para>
    /// </remarks>
    public const int MaxDescriptionLength = 20_000;
    public const int MaxPrivateNotesLength = 20_000;

    /// <summary>
    /// The ceiling for every free-text reason: a move reason, <c>Card.TerminalReason</c>, an
    /// archive reason, a revision reason. 1,000 was measurably too small — a review verdict had to
    /// be hand-trimmed to exactly 1,000 characters to fit, and two close-outs 500'd on it.
    /// </summary>
    public const int MaxReasonLength = 4_000;

    /// <summary>The <c>EditedBy</c>/<c>ArchivedBy</c> columns are varchar(200).</summary>
    public const int MaxActorLength = 200;

    /// <summary>
    /// CARD-0350: absolute character cap on a card alias after trim-and-collapse. Short enough
    /// to sit in a check header; the five-word cap is the tighter everyday bound.
    /// </summary>
    public const int MaxAliasLength = 64;

    /// <summary>CARD-0350: an alias is at most five words. Rejected, never truncated.</summary>
    public const int MaxAliasWords = 5;
    public const int MaxSearchQueryLength = 500;

    /// <summary>
    /// The author recorded on a revision nothing human asked for. Self-reported like every other
    /// actor here — the server has no principals — but distinguishable from a name a caller chose.
    /// </summary>
    internal const string SystemActor = "system";

    /// <summary>
    /// The author recorded on a move the CARD-0040 sweep made from delegated-task evidence.
    /// Deliberately NOT <see cref="SystemActor"/>: that name already means the RunAttempt /
    /// card-spawn path, and a history line has to say which automation moved the card.
    /// </summary>
    internal const string TransitionActor = "card-transitions";

    /// <summary>
    /// The author recorded on a CARD-0057 scheduled card action. Distinct from
    /// <see cref="SystemActor"/> (the spawn path) and <see cref="TransitionActor"/>
    /// (the evidence sweep), so a history line says which automation moved the card.
    /// </summary>
    internal const string SchedulerActor = "scheduler";

    private readonly AppDbContext _db;
    private readonly CardTaskFileService? _cardFiles;
    private readonly AgentRegistry _agentRegistry;
    private readonly AgentTuiLaunchResolver? _launchResolver;
    private readonly AgentSessionLaunchComposer? _launchComposer;
    private readonly OrchestratorService _orchestrator;
    private readonly AgentSessionLaunchQueue _launchQueue;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly AgentReviewCheckpointService _reviewCheckpoints;
    private readonly ContextWindowSettings _contextWindow;
    private readonly ILogger<CardService>? _logger;
    // CARD-0106 S2. Optional like the launch resolver beside it: absent, placeholders go
    // unresolved and the launch tripwire refuses them by name. Production always registers it.
    private readonly ApiKeyEnvResolver? _apiKeyEnvResolver;
    private readonly DelegationSettings _delegationSettings;
    private readonly CardsSettings _cards;
    private readonly GrokRulesSettings _grokRulesSettings;
    // CARD-0347: optional like the launch resolver. Production always registers it; a fixture
    // that omits it gets no GitHub push on close/reopen.
    private readonly TrackerCardStatePushService? _trackerStatePush;
    private readonly WorkspaceUseAdmission? _workspaceUse;
    // CARD-0738. Null in harnesses that never close a card; production DI always supplies it.
    private readonly CardTaskSettlement? _taskSettlement;

    public CardService(
        AppDbContext db,
        AgentRegistry agentRegistry,
        OrchestratorService orchestrator,
        AgentSessionLaunchQueue launchQueue,
        IEventBus eventBus,
        TimeProvider timeProvider,
        AgentReviewCheckpointService reviewCheckpoints,
        AgentTuiLaunchResolver? launchResolver = null,
        IOptions<ContextWindowSettings>? contextWindow = null,
        ILogger<CardService>? logger = null,
        ApiKeyEnvResolver? apiKeyEnvResolver = null,
        IOptions<DelegationSettings>? delegationSettings = null,
        AgentSessionLaunchComposer? launchComposer = null,
        IOptions<CardsSettings>? cards = null,
        TrackerCardStatePushService? trackerStatePush = null,
        IOptions<GrokRulesSettings>? grokRulesSettings = null,
        CardTaskFileService? cardFiles = null,
        WorkspaceUseAdmission? workspaceUse = null,
        CardTaskSettlement? taskSettlement = null)
    {
        _taskSettlement = taskSettlement;
        _workspaceUse = workspaceUse;
        _db = db;
        _cardFiles = cardFiles;
        _agentRegistry = agentRegistry;
        _launchResolver = launchResolver;
        _launchComposer = launchComposer;
        _orchestrator = orchestrator;
        _launchQueue = launchQueue;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _reviewCheckpoints = reviewCheckpoints;
        _contextWindow = contextWindow?.Value ?? new ContextWindowSettings();
        _logger = logger;
        _apiKeyEnvResolver = apiKeyEnvResolver;
        _delegationSettings = delegationSettings?.Value ?? new DelegationSettings();
        _cards = cards?.Value ?? new CardsSettings();
        _trackerStatePush = trackerStatePush;
        _grokRulesSettings = grokRulesSettings?.Value ?? new();
    }

    public async Task<CardDto> CreateAsync(Guid boardId, CreateCardRequest request, CancellationToken ct)
    {
        ValidateCreateRequest(request);
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterBoardAsync(boardId, true, ct);
        if (_cardFiles is not null) await _cardFiles.ValidateMutationTargetAsync(boardId, ct);

        var board = await _db.Boards
            .Include(b => b.Columns)
            .Include(b => b.Cards)
            .FirstOrDefaultAsync(b => b.Id == boardId, ct)
            ?? throw new NotFoundException(nameof(Board), boardId);

        var column = request.BoardColumnId is Guid columnId
            ? board.Columns.FirstOrDefault(c => c.Id == columnId)
            : board.Columns.OrderBy(c => c.ColumnOrder).FirstOrDefault(c => c.CardStatus == CardStatus.Backlog)
                ?? board.Columns.OrderBy(c => c.ColumnOrder).FirstOrDefault();
        if (column is null)
            throw new ValidationException(nameof(request.BoardColumnId), "Board must have at least one column.");

        var now = UtcNow();
        var card = new Card
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            BoardColumnId = column.Id,
            Identifier = await NextIdentifierAsync(board.Id, ct),
            Title = request.Title.Trim(),
            Alias = MustNormalizeAlias(request.Alias),
            Description = request.Description?.Trim() ?? string.Empty,
            PrivateNotes = request.PrivateNotes ?? string.Empty,
            CardFileVisibility = request.CardFileVisibility ?? CardFileVisibility.Inherit,
            Importance = request.Importance ?? CardImportance.Normal,
            ImportanceProvenance = request.Importance is null
                ? CardImportanceProvenance.Auto
                : CardImportanceProvenance.Human,
            Urgency = request.Urgency,
            DueAt = request.DueAt,
            EstimateDays = request.EstimateDays,
            UrgentSince = request.Urgency > CardUrgency.Normal ? now : null,
            LabelsJson = BoardService.SerializeLabels(request.Labels),
            Status = column.CardStatus,
            RequiredPlatform = RequirePlatform(request.RequiredPlatform),
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Cards.Add(card);
        await _db.SaveChangesAsync(ct);
        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = board.Id, cardId = card.Id }, ct);

        fileLease?.Dispose();
        return await GetByIdAsync(card.Id, ct);
    }

    public async Task<CardDto> GetByIdAsync(Guid id, CancellationToken ct)
    {
        var card = await LoadCardAsync(id, ct);
        var dto = await SessionContextUsage.AttachToCardAsync(
            _db, BoardService.ToCardDto(card), _contextWindow, _logger, ct);
        dto = CardBlockerSummaries.Attach(dto, await CardBlockerSummaries.LoadAsync(_db, [card.Id], ct));
        if (_cardFiles is null) return dto;
        try { return dto with { CardFileStatus = await _cardFiles.GetCardStatusAsync(id, ct) }; }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return dto with { CardFileStatus = new CardFileCardStatusDto { BoardId = card.BoardId,
                CardFileVisibility = card.CardFileVisibility, Reason = "status_unavailable", Warnings = ["status_unavailable"] } };
        }
    }

    public async Task<CardListDto> GetSummaryAsync(
        DateTime? updatedSince,
        CardStatus? status,
        Guid? boardId,
        CancellationToken ct,
        int? limit = null,
        string? pageToken = null,
        bool includeArchived = false)
    {
        if (updatedSince is DateTime since)
            updatedSince = since.Kind == DateTimeKind.Utc ? since : since.ToUniversalTime();
        var page = await ReadPageAsync("list", updatedSince, status, boardId, null,
            limit, pageToken, includeArchived, ct);
        return new CardListDto(page.Cards, page.Truncated, page.NextPageToken);
    }

    public async Task<CardSearchDto> SearchAsync(string? q, CardStatus? status, Guid? boardId,
        int? limit, string? pageToken, bool includeArchived, CancellationToken ct)
    {
        var term = q?.Trim();
        if (string.IsNullOrWhiteSpace(term) || term.Length > MaxSearchQueryLength)
            throw new ValidationException("q", $"q must contain 1 to {MaxSearchQueryLength} characters after trimming.");
        var page = await ReadPageAsync("search", null, status, boardId, term,
            limit, pageToken, includeArchived, ct);
        return new CardSearchDto(page.Cards, page.Total, page.Truncated, page.NextPageToken);
    }

    private async Task<(IReadOnlyList<CardDto> Cards, long Total, bool Truncated, string? NextPageToken)>
        ReadPageAsync(string kind, DateTime? updatedSince, CardStatus? status, Guid? boardId,
            string? queryText, int? requestedLimit, string? pageToken, bool includeArchived, CancellationToken ct)
    {
        if (requestedLimit <= 0)
            throw new ValidationException("limit", "limit must be positive.");
        var effectiveLimit = Math.Min(requestedLimit ?? Math.Max(1, _cards.MaxListResults),
            Math.Max(1, _cards.MaxListResults));
        CardPageToken? token = null;
        if (pageToken is not null)
        {
            token = CardPageToken.Decode(pageToken);
            token.RequireScope(kind, boardId, status, updatedSince, queryText, includeArchived, effectiveLimit);
        }

        IQueryable<Card> query = CardReadQuery.Create(_db, queryText);
        if (!includeArchived)
            query = query.Where(card => card.ArchivedAt == null);
        if (updatedSince is DateTime since)
            query = query.Where(card => card.UpdatedAt >= since);
        if (status is CardStatus requestedStatus)
            query = query.Where(card => card.Status == requestedStatus);
        if (boardId is Guid requestedBoardId)
            query = query.Where(card => card.BoardId == requestedBoardId);

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Include a version byte, then fixed-width UUID and UTC ticks for every matching row.
        hash.AppendData([1]);
        long total = 0;
        await foreach (var row in query.OrderBy(card => card.Id)
            .Select(card => new { card.Id, card.UpdatedAt }).AsAsyncEnumerable().WithCancellation(ct))
        {
            var encoded = new byte[24];
            row.Id.TryWriteBytes(encoded.AsSpan(0, 16));
            BinaryPrimitives.WriteInt64BigEndian(encoded.AsSpan(16), row.UpdatedAt.ToUniversalTime().Ticks);
            hash.AppendData(encoded);
            total++;
        }
        var fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        if (token is not null && !string.Equals(token.Fingerprint, fingerprint, StringComparison.Ordinal))
            throw new ConflictException("Matching cards changed during pagination; restart without pageToken.",
                "card_page_changed");

        var pageQuery = query;
        if (token is not null)
            pageQuery = pageQuery.Where(card => card.UpdatedAt < token.AfterUpdatedAt ||
                (card.UpdatedAt == token.AfterUpdatedAt && card.Id.CompareTo(token.AfterId) > 0));
        var cards = await pageQuery
            .Include(card => card.AssignedAgent)
            .Include(card => card.ActiveWorkflowRun)!.ThenInclude(run => run!.CurrentStage)
            .Include(card => card.ExternalIssueRef)
            .OrderByDescending(card => card.UpdatedAt)
            .ThenBy(card => card.Id)
            .Take(effectiveLimit + 1)
            .ToListAsync(ct);

        var truncated = cards.Count > effectiveLimit;
        if (truncated)
            cards.RemoveAt(cards.Count - 1);
        string? next = null;
        if (truncated)
        {
            var last = cards[^1];
            next = new CardPageToken(CardPageToken.CurrentVersion, kind, boardId, status, updatedSince,
                CardPageToken.HashQuery(queryText), includeArchived, effectiveLimit,
                last.UpdatedAt.ToUniversalTime(), last.Id,
                fingerprint).Encode();
        }
        var blockers = await CardBlockerSummaries.LoadAsync(_db, cards.Select(card => card.Id).ToList(), ct);
        var summaries = cards.Select(card => CardBlockerSummaries.Attach(BoardService.ToSummaryDto(
            BoardService.ToCardDto(card), _cards.SummaryPreviewChars), blockers)).ToList();
        await transaction.CommitAsync(ct);
        return (summaries, total, truncated, next);
    }

    /// <summary>
    /// A card id as the caller ALREADY KNOWS it: the guid, or the identifier in any form that gets
    /// written down — <c>CARD-0051</c>, <c>card-51</c>, <c>#51</c>, <c>51</c> — plus a foreign
    /// tracker's own exact form (<c>PROJ-12</c>). Modeled on
    /// <see cref="AgentTaskService.ResolveTaskIdAsync"/>: 0 matches is a 404, 1 is the id, more is
    /// a 409.
    /// </summary>
    /// <remarks>
    /// The match is EXACT, never a prefix. <c>client/src/shared/cardIdentifier.ts</c> deliberately
    /// matches identifier prefixes so incremental typing in the search box narrows (<c>4</c> finds
    /// #4, #40, #41); an API where <c>5</c> could mean CARD-0005 or CARD-0051 would be a footgun on
    /// a route that writes.
    ///
    /// <para><c>Identifier</c> is unique PER BOARD (<c>IX_Cards_BoardId_Identifier</c>), not
    /// globally, so two boards can each hold a CARD-0001. Resolution walks
    /// <see cref="CardIdentifierScope"/> — explicit board, then caller boards, then repository
    /// boards by checkout, then everywhere — and demands uniqueness inside the scope that answers.
    /// A collision that survives that walk is <c>409 card_identifier_ambiguous</c> listing every
    /// candidate; a fenced board that lacks the identifier is a 404 naming where it does live.</para>
    ///
    /// <para>An input that is neither a guid nor identifier-SHAPED is a 422 rather than a 404: it
    /// is a caller mistake, not a missing card, and the message can say so. The shape is narrow on
    /// purpose (digits, or <c>PREFIX-digits</c>) — it is what makes a literal route segment that
    /// ever stopped outranking <c>{id}</c> fail loudly instead of reporting "no such card".</para>
    /// </remarks>
    public Task<Guid> ResolveCardIdAsync(string idOrIdentifier, CancellationToken ct)
        => ResolveCardIdAsync(idOrIdentifier, CardScopeContext.None, ct);

    internal async Task<Guid> ResolveCardIdAsync(
        string idOrIdentifier, CardScopeContext scope, CancellationToken ct)
    {
        var raw = (idOrIdentifier ?? string.Empty).Trim();
        if (Guid.TryParse(raw, out var cardId))
        {
            // A guid is exact; scope is ignored. -Board beside a guid is not a contradiction.
            if (!await _db.Cards.AsNoTracking().AnyAsync(c => c.Id == cardId, ct))
                throw new NotFoundException(nameof(Card), cardId);
            return cardId;
        }

        var canonical = TryCanonicalIdentifier(raw);
        if (canonical is null && !ForeignIdentifier.IsMatch(raw))
        {
            throw new ValidationException(
                nameof(idOrIdentifier),
                $"'{raw}' is neither a card id nor a card identifier. "
                + "Use the card's guid, or its identifier (CARD-0051, card-51, #51, 51).");
        }

        if (canonical is not null)
        {
            var result = await CardIdentifierScope.ResolveAsync(_db, canonical, scope, ct);
            if (result.Match is { } match)
                return match.Id;
            if (result.Candidates.Count > 0 && result.ScopeName == "board")
                throw await MissingOnFencedBoardAsync(canonical, scope.ExplicitBoardId, result.Candidates, ct);
            if (result.Candidates.Count > 0)
                throw AmbiguousIdentifier(canonical, result.Candidates);
            throw new NotFoundException(nameof(Card), canonical);
        }

        // Foreign tracker key (ANT-12): unique per tracker, so scopes A/B are not applied. An
        // explicit-board fence still is — the caller named the board.
        var lowered = raw.ToLowerInvariant();
        IQueryable<Card> query = _db.Cards.AsNoTracking()
            .Where(c => c.Identifier == raw || c.Identifier.ToLower() == lowered);
        query = query.Union(
            _db.Cards.AsNoTracking()
                .Where(c => c.ExternalIssueRef != null
                    && (c.ExternalIssueRef.ExternalKey == raw
                        || c.ExternalIssueRef.ExternalKey.ToLower() == lowered)));
        if (scope.ExplicitBoardId is Guid boardId)
            query = query.Where(c => c.BoardId == boardId);

        var matches = await query
            .Select(c => c.Id)
            .Distinct()
            .Take(2)
            .ToListAsync(ct);

        return matches.Count switch
        {
            0 => throw new NotFoundException(nameof(Card), raw),
            1 => matches[0],
            _ => throw new ConflictException(
                $"Card identifier '{raw}' matches more than one card "
                + "— use the card's guid."),
        };
    }

    private async Task<NotFoundException> MissingOnFencedBoardAsync(
        string canonical,
        Guid? explicitBoardId,
        IReadOnlyList<CardMatch> candidates,
        CancellationToken ct)
    {
        var boardName = explicitBoardId is Guid boardId
            ? await _db.Boards.AsNoTracking()
                .Where(b => b.Id == boardId)
                .Select(b => (string?)b.Name)
                .FirstOrDefaultAsync(ct) ?? boardId.ToString()
            : "unknown";
        var holders = string.Join(
            ", ",
            candidates
                .OrderBy(c => c.BoardName, StringComparer.OrdinalIgnoreCase)
                .Select(c => $"{c.BoardName} ({c.Id})"));
        return new NotFoundException(
            nameof(Card),
            canonical,
            $"No {canonical} on board '{boardName}'. It exists on: {holders}.");
    }

    private static ConflictException AmbiguousIdentifier(
        string canonical, IReadOnlyList<CardMatch> candidates)
    {
        var payload = candidates
            .OrderBy(m => m.BoardName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Identifier, StringComparer.OrdinalIgnoreCase)
            .Select(m => new Dictionary<string, object?>
            {
                ["id"] = m.Id,
                ["identifier"] = m.Identifier,
                ["title"] = m.Title,
                ["status"] = m.Status.ToString(),
                ["boardId"] = m.BoardId,
                ["boardName"] = m.BoardName,
            })
            .ToList();

        return new ConflictException(
            CardIdentifierScope.DescribeCandidates(canonical, candidates),
            CardIdentifierScope.AmbiguousCode,
            new Dictionary<string, object?> { ["candidates"] = payload });
    }

    /// <summary>
    /// The forms <c>cardIdentifier.ts</c> accepts, normalized to the stored canonical identifier:
    /// trim, drop a leading <c>#</c>, drop a <c>card-</c>/<c>card </c> prefix, drop leading zeros.
    /// Null when what is left is not all digits — i.e. not one of OUR identifiers.
    ///
    /// <para>Internal rather than private so <see cref="AgentTaskCardBinder"/> (CARD-0040) resolves
    /// a delegate's <c>-Card</c> argument through exactly the same normalisation the card API does.
    /// Two spellings of "which card is CARD-51" would eventually disagree.</para>
    /// </summary>
    internal static string? TryCanonicalIdentifier(string raw)
    {
        var value = raw.StartsWith('#') ? raw[1..].Trim() : raw;
        if (value.StartsWith("card", StringComparison.OrdinalIgnoreCase)
            && value.Length > 5
            && (value[4] == '-' || value[4] == ' '))
        {
            value = value[5..].Trim();
        }

        if (value.Length == 0 || !value.All(char.IsAsciiDigit))
            return null;

        // TryParse rather than Parse: a 40-digit "identifier" is not one of ours, and overflowing
        // here would be a 500 on input a caller typed.
        return int.TryParse(value, out var number) ? $"CARD-{number:0000}" : null;
    }

    /// <summary>
    /// <c>PREFIX-123</c>: the shape every tracker worth syncing from uses. Anything else is told to
    /// use the guid rather than being reported as a missing card.
    /// </summary>
    private static readonly Regex ForeignIdentifier =
        new(@"^[A-Za-z][A-Za-z0-9_]*-\d+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Moves a card, and starts an agent on it only if the caller asked for that.
    /// </summary>
    /// <remarks>
    /// A move into an active, unowned column used to spawn unconditionally and discard the
    /// <see cref="SpawnCardResult"/>, returning a bare <see cref="CardDto"/> — so a scripted move
    /// could start an agent and the response said nothing at all. Now the spawn is opt-in and the
    /// result reports both halves: which session started, or that one deliberately did not.
    /// </remarks>
    public async Task<MoveCardResult> MoveAsync(Guid id, MoveCardRequest request, CancellationToken ct)
    {
        ValidateMoveRequest(request);

        var card = await LoadCardForUpdateAsync(id, ct);
        if (request.ConcurrencyToken == Guid.Empty)
            throw new ValidationException(nameof(request.ConcurrencyToken), "Card concurrency token is required.");
        if (request.ConcurrencyToken != card.ConcurrencyToken)
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.");
        // An archived card is out of play: moving it into an active column would spawn an agent on
        // a record the operator has taken off the board. Unarchive first — that is one call.
        if (card.ArchivedAt is not null)
            throw new ConflictException($"Card '{card.Identifier}' is archived; unarchive it before moving it.");

        var targetColumn = await _db.BoardColumns
            .FirstOrDefaultAsync(c => c.Id == request.BoardColumnId, ct)
            ?? throw new NotFoundException(nameof(BoardColumn), request.BoardColumnId);
        if (targetColumn.BoardId != card.BoardId)
            throw new ValidationException(nameof(request.BoardColumnId), "Target column belongs to a different board.");
        if (targetColumn.CardStatus == CardStatus.NeedsDecision && string.IsNullOrWhiteSpace(request.Reason))
            throw new ValidationException(nameof(request.Reason), "A move into Needs decision must say what decision is needed.");

        var wasTerminal = card.BoardColumn.IsTerminal;
        // The dequeue below clears AssignedAgentId — capture it first so the completion
        // checkpoint still knows whose workspace to snapshot.
        var assignedAgentId = card.AssignedAgentId;
        ApplyColumnMove(card, targetColumn, reason: request.Reason);
        var queueRemoval = await CardLifecycleTransitions.DequeueFinishedCardAsync(_db, card, UtcNow(), ct);

        // Hold/clear in the SAME write as the move. A tick between two saves can still claim
        // (CARD-0087). Spawn knowledge stays here, not in ApplyColumnMove (CARD-0051).
        if (!targetColumn.IsActive)
            card.AutoDispatchHeldAt = null;
        else if (card.OwnerSessionId is null && !request.Spawn)
            card.AutoDispatchHeldAt = UtcNow();

        await SaveCardWriteAsync(card, ct);

        // Completing a card is the "work is done" sign-off — checkpoint the assigned agent's
        // workspace (HEAD sha + timestamp) so the Files review surface can show changes since
        // this point next time.
        if (targetColumn.IsTerminal && !wasTerminal && assignedAgentId is { } checkpointAgentId)
            await _reviewCheckpoints.CaptureAsync(checkpointAgentId, $"Card {card.Identifier} completed", ct);

        // The card write has already committed. A task that cannot be settled stays for the sweep.
        CardTaskSettlementResult? settlement = null;
        if (targetColumn.IsTerminal && !wasTerminal && _taskSettlement is not null && card.CompletedAt is { } closedAt)
        {
            settlement = await _taskSettlement.SettleClosedCardAsync(
                new CardClosure(
                    card.Id,
                    card.Identifier,
                    card.BoardId,
                    CardClosureKind.Closed,
                    card.Status,
                    card.TerminalReason ?? string.Empty,
                    closedAt),
                ct);
        }

        TrackerCardStatePushResult? push = null;
        if (targetColumn.IsTerminal && !wasTerminal && card.ExternalIssueRef is not null && _trackerStatePush is not null)
            push = await _trackerStatePush.PushForCardAsync(card.Id, ct);

        Guid? spawnedSessionId = null;
        var spawnSuppressed = false;
        if (targetColumn.IsActive && card.OwnerSessionId is null)
        {
            if (request.Spawn)
                spawnedSessionId = (await SpawnAsync(card.Id, new SpawnCardRequest(), ct)).SessionId;
            else
                spawnSuppressed = true;
        }

        if (queueRemoval is not null)
            await CardLifecycleTransitions.PublishQueueRemovalAsync(_eventBus, queueRemoval, ct);
        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return new MoveCardResult(
            await GetByIdAsync(card.Id, ct), spawnedSessionId, spawnSuppressed, push, ToSettlementDto(settlement));
    }

    /// <summary>
    /// Corrects a card's text. The card SURFACE is correctable; the card RECORD is append-only —
    /// the superseded values are archived as a revision, with a mandatory reason, before anything
    /// is overwritten. Allowed in any column, including terminal ones: correcting the record of
    /// work already done is the case that motivated this (CARD-0026's known-wrong closing note).
    /// </summary>
    public async Task<CardDto> UpdateContentAsync(
        Guid id, UpdateCardContentRequest request, CancellationToken ct)
    {
        ValidateUpdateContentRequest(request);
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterCardAsync(id, ct);

        var card = await LoadCardForUpdateAsync(id, ct);
        await _db.Entry(card).ReloadAsync(ct);
        if (_cardFiles is not null) await _cardFiles.ValidateMutationTargetAsync(card.BoardId, ct);
        if (request.ConcurrencyToken == Guid.Empty)
            throw new ValidationException(nameof(request.ConcurrencyToken), "Card concurrency token is required.");
        if (request.ConcurrencyToken != card.ConcurrencyToken)
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.");

        var now = UtcNow();
        // Snapshot BEFORE the overwrite — the revision holds what is being superseded.
        CardRevisionLog.AppendContentEdit(card, request.Reason, request.EditedBy, now);

        var cellChanged = (request.Importance is { } nextImportance && nextImportance != card.Importance)
            || (request.Urgency is { } nextUrgency && nextUrgency != card.Urgency);

        if (request.PrivateNotes is not null) card.PrivateNotes = request.PrivateNotes;
        if (request.CardFileVisibility is { } visibility) card.CardFileVisibility = visibility;
        if (request.CodeVerificationPolicy is { } codePolicy) card.CodeVerificationPolicy = codePolicy;
        if (request.ReviewVerificationPolicy is { } reviewPolicy) card.ReviewVerificationPolicy = reviewPolicy;
        if (request.RequiredPlatform is { } requiredPlatform) card.RequiredPlatform = requiredPlatform;
        if (request.Title is not null)
            card.Title = request.Title.Trim();
        if (request.Description is not null)
            card.Description = request.Description.Trim();
        if (request.Importance is { } importance)
        {
            card.Importance = importance;
            card.ImportanceProvenance = CardImportanceProvenance.Human;
        }
        if (request.ImportanceProvenance is { } provenance)
            card.ImportanceProvenance = provenance;
        if (request.Urgency is { } urgency)
        {
            if (urgency > CardUrgency.Normal && card.Urgency == CardUrgency.Normal)
                card.UrgentSince = now;
            else if (urgency == CardUrgency.Normal)
                card.UrgentSince = null;
            card.Urgency = urgency;
        }
        if (cellChanged)
            card.Position = null;
        if (request.ClearDueAt)
            card.DueAt = null;
        else if (request.DueAt is { } dueAt)
            card.DueAt = dueAt;
        if (request.ClearEstimate)
            card.EstimateDays = null;
        else if (request.EstimateDays is { } estimateDays)
            card.EstimateDays = estimateDays;
        if (request.Labels is not null)
            card.LabelsJson = BoardService.SerializeLabels(request.Labels);
        if (request.Alias is not null)
            card.Alias = MustNormalizeAlias(request.Alias);
        card.UpdatedAt = now;
        card.ConcurrencyToken = Guid.NewGuid();

        await SaveCardWriteAsync(card, ct);
        if (request.CardFileVisibility is not null) _cardFiles?.InvalidateBoardLookups();

        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        fileLease?.Dispose();
        return await GetByIdAsync(card.Id, ct);
    }

    public const string CardOrderStaleCode = "card_order_stale";
    public const string CardPositionUnreachableCode = "card_position_unreachable";

    /// <summary>
    /// Places a card relative to a neighbour or at the top/bottom of its current rank cell
    /// (CARD-0098). Dense-renumbers that cell; does not rotate neighbours' concurrency tokens.
    /// </summary>
    public async Task<CardDto> PlaceAsync(Guid id, PlaceCardRequest request, CancellationToken ct)
    {
        ValidatePlaceRequest(request);

        var card = await LoadCardForUpdateAsync(id, ct);
        if (request.ConcurrencyToken == Guid.Empty)
            throw new ValidationException(nameof(request.ConcurrencyToken), "Card concurrency token is required.");
        if (request.ConcurrencyToken != card.ConcurrencyToken)
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.");
        if (card.ArchivedAt is not null)
            throw new ConflictException($"Card '{card.Identifier}' is archived; unarchive it before reordering it.");

        var now = UtcNow();
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var columnCards = await _db.Cards
            .Where(c => c.BoardColumnId == card.BoardColumnId && c.ArchivedAt == null)
            .ToListAsync(ct);

        var ordered = columnCards
            .OrderBy(c => CardRanking.OrderKey(c, now))
            .Where(c => c.Id != card.Id)
            .ToList();

        var beforeCard = await ResolvePlacementNeighbourAsync(
            request.Before, nameof(request.Before), card, columnCards, ct);
        var afterCard = await ResolvePlacementNeighbourAsync(
            request.After, nameof(request.After), card, columnCards, ct);

        if (beforeCard is not null && !ordered.Exists(c => c.Id == beforeCard.Id))
            throw new ConflictException(
                "The named neighbour is no longer next to this card in the column; refetch and retry.",
                CardOrderStaleCode);
        if (afterCard is not null && !ordered.Exists(c => c.Id == afterCard.Id))
            throw new ConflictException(
                "The named neighbour is no longer next to this card in the column; refetch and retry.",
                CardOrderStaleCode);

        if (beforeCard is not null && afterCard is not null)
        {
            var afterIndex = ordered.FindIndex(c => c.Id == afterCard.Id);
            var beforeIndex = ordered.FindIndex(c => c.Id == beforeCard.Id);
            if (afterIndex < 0 || beforeIndex != afterIndex + 1)
            {
                throw new ConflictException(
                    "The named neighbours are no longer adjacent; refetch and retry.",
                    CardOrderStaleCode);
            }
        }

        var ownRank = CardRanking.Rank(card, now);
        var afterMatches = afterCard is not null && CardRanking.Rank(afterCard, now) == ownRank;
        var beforeMatches = beforeCard is not null && CardRanking.Rank(beforeCard, now) == ownRank;
        var keepAxes = request.Placement is not null || afterMatches || beforeMatches;
        if (request.Importance is not null || request.Urgency is not null)
            keepAxes = false;

        // Matching neighbour wins so an own-cell edge drag keeps the cell; otherwise the card
        // below (the `before` neighbour) so a drop on a boundary from elsewhere never inflates
        // importance. A sole `after` that does not match is not adopted.
        Card cellSource = keepAxes
            ? card
            : beforeCard ?? card;

        var targetImportance = request.Importance ?? cellSource.Importance;
        var targetUrgency = request.Urgency
            ?? (ReferenceEquals(cellSource, card)
                ? card.Urgency
                : CardRanking.EffectiveUrgency(cellSource, now));
        var targetEffective = CardRanking.EffectiveUrgency(targetUrgency, card.DueAt, now);
        var targetCellEffective = CardRanking.EffectiveUrgency(targetUrgency, cellSource.DueAt, now);
        if (request.Urgency is { } overriddenUrgency)
            targetCellEffective = CardRanking.EffectiveUrgency(overriddenUrgency, null, now);
        else if (!keepAxes)
            targetCellEffective = CardRanking.EffectiveUrgency(cellSource, now);

        if (targetEffective > targetCellEffective)
        {
            throw new ValidationException(
                nameof(request.Before),
                UnreachablePlacementMessage(card, beforeCard ?? afterCard, now),
                CardPositionUnreachableCode);
        }

        var axesChanged = card.Importance != targetImportance || card.Urgency != targetUrgency;
        var fact = PlacementFact(request.Placement, beforeCard, afterCard);
        var reason = string.IsNullOrWhiteSpace(request.Reason)
            ? fact
            : $"{request.Reason.Trim()} ({fact})";

        CardRevisionLog.AppendReorder(card, reason, request.EditedBy, now, axesChanged);
        if (axesChanged)
            ApplyPlacementAxes(card, targetImportance, targetUrgency, now);

        var destinationRank = CardRanking.Rank(card, now);
        var cell = ordered.Where(c => CardRanking.Rank(c, now) == destinationRank).ToList();
        var insertAt = request.Placement switch
        {
            CardPlacement.Top => 0,
            CardPlacement.Bottom => cell.Count,
            _ => IndexInCell(cell, beforeCard, afterCard)
        };
        cell.Insert(insertAt, card);
        RenumberCell(cell, now);

        card.UpdatedAt = now;
        card.ConcurrencyToken = Guid.NewGuid();

        await SaveCardWriteAsync(card, ct);
        await transaction.CommitAsync(ct);

        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return await GetByIdAsync(card.Id, ct);
    }

    /// <summary>
    /// Dense 1..n inside one rank cell. Does not rotate concurrency tokens — a 44-row renumber
    /// must not 409 an operator mid-edit on an unrelated card.
    /// </summary>
    internal static void RenumberCell(IReadOnlyList<Card> cellInOrder, DateTime now)
    {
        for (var index = 0; index < cellInOrder.Count; index++)
        {
            var item = cellInOrder[index];
            var position = index + 1;
            if (item.Position == position)
                continue;

            item.Position = position;
            item.UpdatedAt = now;
        }
    }

    /// <summary>
    /// Bulk order for a board (CARD-0098 S4). Listed cards come first in each rank cell, in
    /// list order; unlisted cards keep their existing relative order. Axis changes on a
    /// Human-rated card are skipped unless <see cref="ReorderBoardCardsRequest.OverrideHumanRatings"/>.
    /// </summary>
    public async Task<ReorderBoardCardsResult> ReorderBoardCardsAsync(
        Guid boardId, ReorderBoardCardsRequest request, CancellationToken ct)
    {
        ValidateReorderBoardRequest(request);

        var boardExists = await _db.Boards.AnyAsync(b => b.Id == boardId, ct);
        if (!boardExists)
            throw new NotFoundException(nameof(Board), boardId);

        var now = UtcNow();
        var scope = new CardScopeContext(boardId, null, null, null);
        var resolved = new List<(ReorderBoardCardEntry Entry, Guid Id)>();
        foreach (var entry in request.Cards)
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                throw new ValidationException(
                    nameof(request.Cards),
                    "Each order entry needs a card id.");
            }

            Guid cardId;
            try
            {
                cardId = await ResolveCardIdAsync(entry.Id, scope, ct);
            }
            catch (NotFoundException ex)
            {
                throw new ValidationException(nameof(request.Cards), ex.Message);
            }

            resolved.Add((entry, cardId));
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var boardCards = await _db.Cards
            .Where(c => c.BoardId == boardId && c.ArchivedAt == null)
            .ToListAsync(ct);
        var byId = boardCards.ToDictionary(c => c.Id);

        var listed = new List<Card>();
        var seen = new HashSet<Guid>();
        foreach (var (entry, cardId) in resolved)
        {
            if (!byId.TryGetValue(cardId, out var card))
            {
                throw new ValidationException(
                    nameof(request.Cards),
                    $"'{entry.Id}' is not a live card on this board.");
            }

            if (!seen.Add(cardId))
                continue;
            listed.Add(card);
        }

        var skipped = new List<SkippedHumanRatedDto>();
        var entryById = resolved.ToDictionary(r => r.Id, r => r.Entry);
        var willChangeAxes = new HashSet<Guid>();
        foreach (var card in listed)
        {
            var entry = entryById[card.Id];
            var wantsAxes = entry.Importance is not null || entry.Urgency is not null;
            if (!wantsAxes)
                continue;

            if (card.ImportanceProvenance == CardImportanceProvenance.Human
                && !request.OverrideHumanRatings)
            {
                skipped.Add(new SkippedHumanRatedDto(card.Id, card.Identifier, card.Importance));
                continue;
            }

            willChangeAxes.Add(card.Id);
        }

        var beforeCells = listed
            .Select(c => (c.BoardColumnId, Rank: CardRanking.Rank(c, now)))
            .ToList();
        var reason = request.Reason.Trim();
        foreach (var card in listed)
        {
            CardRevisionLog.AppendReorder(
                card,
                $"{reason} (board order)",
                request.EditedBy,
                now,
                willChangeAxes.Contains(card.Id));
            if (willChangeAxes.Contains(card.Id))
            {
                var entry = entryById[card.Id];
                ApplyPlacementAxes(
                    card,
                    entry.Importance ?? card.Importance,
                    entry.Urgency ?? card.Urgency,
                    now);
            }

            card.UpdatedAt = now;
            card.ConcurrencyToken = Guid.NewGuid();
        }

        var afterCells = listed
            .Select(c => (c.BoardColumnId, Rank: CardRanking.Rank(c, now)))
            .ToList();
        var touched = beforeCells.Concat(afterCells).Distinct().ToList();
        var listedSet = listed.Select(c => c.Id).ToHashSet();

        foreach (var (columnId, rank) in touched)
        {
            var cell = boardCards
                .Where(c => c.BoardColumnId == columnId && CardRanking.Rank(c, now) == rank)
                .OrderBy(c => CardRanking.OrderKey(c, now))
                .ToList();
            var listedInCell = listed
                .Where(c => c.BoardColumnId == columnId && CardRanking.Rank(c, now) == rank)
                .ToList();
            var unlisted = cell.Where(c => !listedSet.Contains(c.Id)).ToList();
            RenumberCell([.. listedInCell, .. unlisted], now);
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConflictException("Board card order was modified by another operation.", ex);
        }

        await transaction.CommitAsync(ct);

        foreach (var card in listed)
            await _eventBus.PublishToAllAsync("CardChanged", new { boardId, cardId = card.Id }, ct);

        var dtos = new List<CardDto>();
        foreach (var card in listed)
            dtos.Add(await GetByIdAsync(card.Id, ct));

        return new ReorderBoardCardsResult(dtos, skipped);
    }

    /// <summary>
    /// Write a diagnose-seat label pair onto a card (CARD-0352 D4). There is no caller token —
    /// the writer handles its own conflict. Non-forced keeps a family a human already set;
    /// forced replaces diagnosis-prefixed labels only. Topic tags are never touched.
    /// </summary>
    public async Task<CardDiagnosisApplyResult> ApplyDiagnosisAsync(
        Guid cardId,
        TaskComplexity complexity,
        bool ui,
        string reason,
        bool forced,
        CancellationToken ct)
    {
        var card = await _db.Cards.FirstOrDefaultAsync(c => c.Id == cardId, ct)
            ?? throw new NotFoundException(nameof(Card), cardId);

        var existing = BoardService.ParseLabels(card.LabelsJson);
        var merge = CardDiagnosisLabels.Merge(existing, complexity, ui, forced);
        var labelsJson = BoardService.SerializeLabels(merge.Labels);
        if (!merge.Wrote)
        {
            return new CardDiagnosisApplyResult(
                false, merge.AlreadyLabelled, merge.Applied, card.LabelsJson);
        }

        var now = UtcNow();
        CardRevisionLog.AppendContentEdit(
            card,
            reason,
            CardDiagnosisLabels.DiagnoseActor,
            now);
        card.LabelsJson = labelsJson;
        card.UpdatedAt = now;
        card.ConcurrencyToken = Guid.NewGuid();
        await SaveCardWriteAsync(card, ct);
        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return new CardDiagnosisApplyResult(true, false, merge.Applied, labelsJson);
    }

    /// <summary>
    /// Archives a card. This is what "delete" means here — the row stays, so every reference to its
    /// identifier (commit messages, docs, other cards' terminal reasons) keeps resolving, and the
    /// identifier allocator keeps seeing the number as taken.
    /// </summary>
    /// <remarks>
    /// Refused while an agent is actually working the card: archiving the record out from under a
    /// live session is the one genuinely destructive shape here, and unlike everything else on this
    /// card it cannot be undone by reading the history.
    /// </remarks>
    public async Task<CardDto> ArchiveAsync(Guid id, ArchiveCardRequest request, CancellationToken ct)
    {
        ValidateArchiveRequest(request.Reason, nameof(request.Reason), request.ArchivedBy, nameof(request.ArchivedBy));

        var card = await LoadCardForArchiveAsync(id, request.ConcurrencyToken, ct);
        if (card.ArchivedAt is not null)
            throw new ConflictException($"Card '{card.Identifier}' is already archived.");

        if (card.OwnerSessionId is Guid ownerSessionId)
        {
            var liveSession = await _db.AgentSessions.AnyAsync(
                s => s.Id == ownerSessionId
                    && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running),
                ct);
            if (liveSession)
            {
                throw new ConflictException(
                    $"Card '{card.Identifier}' has a live owner session; stop it before archiving.");
            }
        }

        if (card.ActiveWorkflowRunId is Guid runId)
        {
            var runningWorkflow = await _db.CardWorkflowRuns.AnyAsync(
                r => r.Id == runId
                    && r.Status != CardWorkflowRunStatus.Completed
                    && r.Status != CardWorkflowRunStatus.Failed
                    && r.Status != CardWorkflowRunStatus.Canceled,
                ct);
            if (runningWorkflow)
            {
                throw new ConflictException(
                    $"Card '{card.Identifier}' has an active workflow run; cancel it before archiving.");
            }
        }

        var now = UtcNow();
        CardRevisionLog.AppendArchiveChange(
            card, CardRevisionKind.Archive, request.Reason, request.ArchivedBy, now);
        card.ArchivedAt = now;
        card.ArchivedReason = request.Reason.Trim();
        card.ArchivedBy = string.IsNullOrWhiteSpace(request.ArchivedBy) ? null : request.ArchivedBy.Trim();

        var archived = await SaveArchiveChangeAsync(card, now, ct);
        if (_taskSettlement is not null && card.ArchivedAt is { } archivedAt)
        {
            await _taskSettlement.SettleClosedCardAsync(
                new CardClosure(
                    card.Id,
                    card.Identifier,
                    card.BoardId,
                    CardClosureKind.Archived,
                    card.Status,
                    card.ArchivedReason ?? string.Empty,
                    archivedAt),
                ct);
        }

        return archived;
    }

    /// <summary>Undoes an archive. Mistakes in archiving need correcting too.</summary>
    public async Task<CardDto> UnarchiveAsync(Guid id, UnarchiveCardRequest request, CancellationToken ct)
    {
        ValidateArchiveRequest(
            request.Reason, nameof(request.Reason), request.UnarchivedBy, nameof(request.UnarchivedBy));

        var card = await LoadCardForArchiveAsync(id, request.ConcurrencyToken, ct);
        if (card.ArchivedAt is null)
            throw new ConflictException($"Card '{card.Identifier}' is not archived.");

        var now = UtcNow();
        // The Unarchive revision is why clearing these three fields is not a loss: the archive, its
        // reason and its undoing all stay readable in the history.
        CardRevisionLog.AppendArchiveChange(
            card, CardRevisionKind.Unarchive, request.Reason, request.UnarchivedBy, now);
        card.ArchivedAt = null;
        card.ArchivedReason = null;
        card.ArchivedBy = null;

        return await SaveArchiveChangeAsync(card, now, ct);
    }

    /// <summary>
    /// Undoes a terminal close. Dedicated verb, not a move-table edge: <c>Done</c>/<c>Canceled</c>
    /// stay unreachable via <see cref="MoveAsync"/>. Calls <see cref="ApplyColumnMove"/> directly
    /// so a reopen is structurally incapable of spawning (CARD-0051's opt-in lives only in
    /// <see cref="MoveAsync"/>).
    /// </summary>
    public async Task<ReopenCardResult> ReopenAsync(Guid id, ReopenCardRequest request, CancellationToken ct)
    {
        ValidateArchiveRequest(
            request.Reason, nameof(request.Reason), request.ReopenedBy, nameof(request.ReopenedBy));

        var card = await LoadCardForUpdateAsync(id, ct);
        if (request.ConcurrencyToken == Guid.Empty)
            throw new ValidationException(nameof(request.ConcurrencyToken), "Card concurrency token is required.");
        if (request.ConcurrencyToken != card.ConcurrencyToken)
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.");

        if (card.ArchivedAt is not null)
            throw new ConflictException($"Card '{card.Identifier}' is archived; unarchive it before reopening it.");

        if (!CardStateMachine.CanReopenFrom(card.Status))
            throw new ConflictException($"Card '{card.Identifier}' is not closed.");

        var target = ResolveReopenTarget(card, request.BoardColumnId);

        // Snapshot BEFORE ApplyColumnMove clears CompletedAt/TerminalReason on the non-terminal landing.
        CardRevisionLog.AppendReopen(card, target, request.Reason, request.ReopenedBy, UtcNow());
        ApplyColumnMove(
            card,
            target,
            enforceStateMachine: false,
            recordRevision: false,
            reason: request.Reason,
            movedBy: request.ReopenedBy);

        // Same hole as a Spawn=false move: reopen cannot spawn (CARD-0054), so land in an
        // active column and the tick would otherwise pick the card up (CARD-0087).
        if (target.IsActive && card.OwnerSessionId is null)
            card.AutoDispatchHeldAt = UtcNow();

        await SaveCardWriteAsync(card, ct);
        if (_workspaceUse is not null)
        {
            var related = await _db.AgentTasks.AsNoTracking().Where(t => t.CardId == card.Id).Select(t => t.Id).ToListAsync(ct);
            foreach (var taskId in related)
                await _workspaceUse.InvalidateReleaseAsync(taskId, ct);
        }

        TrackerCardStatePushResult? push = null;
        if (card.ExternalIssueRef is not null && _trackerStatePush is not null)
            push = await _trackerStatePush.PushForCardAsync(card.Id, ct);

        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return new ReopenCardResult(await GetByIdAsync(card.Id, ct), push);
    }

    /// <summary>Commit a publication-bound terminal move and its receipt under the original proposal fence.</summary>
    public async Task<CompletePublishedCardResult> CompletePublishedAsync(
        PublishedCardCompletionProposal proposal, PublishedCardCompletion completion, string actor, CancellationToken ct)
    {
        CardCompletionAcceptanceService.RequireActor(actor);
        if (!ReferenceEquals(_db, completion.Database)) throw new InvalidOperationException("Completion must use the card transaction's context.");
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        await CardCompletionAcceptanceService.LockCardAsync(_db, proposal.CardId, ct);
        await completion.Boundary.ReachedAsync("completion-card-locked", proposal.CardId, proposal.AcceptanceId, ct);
        var card = await LoadCardForUpdateAsync(proposal.CardId, ct);
        await _db.Entry(card).ReloadAsync(ct);
        completion.RequirePolicy(proposal);
        var prior = await _db.CardCompletionReceipts.AsNoTracking()
            .SingleOrDefaultAsync(r => r.CardId == card.Id && r.AcceptanceId == proposal.AcceptanceId, ct);
        if (prior is not null)
        {
            var latest = await CardCompletionAcceptanceService.LatestAsync(_db, card.Id, ct);
            if (prior.OriginalCardToken != proposal.CardToken || prior.AcceptanceRevision != proposal.AcceptanceRevision
                || latest?.Id != proposal.AcceptanceId || card.Status != CardStatus.Done || card.ConcurrencyToken != prior.ResultCardToken)
                throw CardCompletionAcceptanceService.Refuse("replayed_card_changed");
            await transaction.CommitAsync(ct);
            return new("already-completed", prior);
        }
        var acceptance = await completion.ValidateAsync(card, proposal, ct);
        var mode = await completion.ModeAsync(ct);
        if (mode == PublishedCloseMode.Shadow)
            await completion.RecordShadowProposalAsync(acceptance, actor, ct);
        if (mode != PublishedCloseMode.Enabled)
        {
            await transaction.CommitAsync(ct);
            return new(mode == PublishedCloseMode.Shadow ? "shadow" : "disabled", null);
        }
        var done = card.Board.Columns.OrderBy(c => c.ColumnOrder).FirstOrDefault(c => c.CardStatus == CardStatus.Done && c.IsTerminal)
            ?? throw CardCompletionAcceptanceService.Refuse("done_column_missing");
        var reason = $"Published implementation {acceptance.ImplementationTaskId:D}; C={acceptance.ReviewedSourceSha}; "
            + $"O={acceptance.OperationId:D}; L={acceptance.LandedSha}; Review={acceptance.ReviewEvidenceId:D}; "
            + $"acceptance revision {acceptance.Revision}. Companion={acceptance.CompanionObligationJson}; Mutation/PCs remain pending.";
        ApplyColumnMove(card, done, reason: reason, movedBy: actor);
        var move = card.Revisions.Single(r => r.RevisionNumber == card.RevisionCount);
        // Navigation-created revisions receive their key when EF starts tracking them.
        // Track explicitly before copying that key into the durable close receipt.
        _db.CardRevisions.Add(move);
        await completion.Boundary.ReachedAsync("completion-after-move", card.Id, acceptance.Id, ct);
        // Dequeue clears AssignedAgentId. Capture it first, matching MoveAsync.
        var checkpointAgentId = card.AssignedAgentId;
        var queueRemoval = await CardLifecycleTransitions.DequeueFinishedCardAsync(_db, card, UtcNow(), ct);
        card.AutoDispatchHeldAt = null;
        await completion.Boundary.ReachedAsync("completion-after-dequeue", card.Id, acceptance.Id, ct);
        if (card.ActiveWorkflowRunId is Guid runId)
        {
            var run = await _db.CardWorkflowRuns.SingleAsync(r => r.Id == runId, ct);
            await _db.Entry(run).ReloadAsync(ct);
            run.Status = CardWorkflowRunStatus.Completed; run.CompletedAt = UtcNow(); run.UpdatedAt = UtcNow();
            card.ActiveWorkflowRunId = null;
        }
        var receipt = new CardCompletionReceipt
        {
            Id = Guid.NewGuid(), CardId = card.Id, OperationId = acceptance.OperationId!.Value,
            AcceptanceId = acceptance.Id, AcceptanceRevision = acceptance.Revision, ImplementationTaskId = acceptance.ImplementationTaskId,
            ReviewEvidenceId = acceptance.ReviewEvidenceId, ReviewedSourceSha = acceptance.ReviewedSourceSha,
            LandedSha = acceptance.LandedSha!, OriginalCardToken = proposal.CardToken, ResultCardToken = card.ConcurrencyToken,
            MoveRevisionId = move.Id, Actor = actor, RecordedAt = UtcNow(),
        };
        _db.CardCompletionReceipts.Add(receipt);
        await completion.Boundary.ReachedAsync("completion-before-save", card.Id, receipt.Id, ct);
        completion.RequirePolicy(proposal);
        await SaveCardWriteAsync(card, ct);
        await completion.Boundary.ReachedAsync("completion-before-commit", card.Id, receipt.Id, ct);
        await transaction.CommitAsync(ct);
        await completion.Boundary.ReachedAsync("completion-committed", card.Id, receipt.Id, ct);
        if (checkpointAgentId is Guid agentId && _reviewCheckpoints is not null)
            await _reviewCheckpoints.CaptureAsync(agentId, $"Card {card.Identifier} completed", ct);
        if (card.ExternalIssueRef is not null && _trackerStatePush is not null)
            await _trackerStatePush.PushForCardAsync(card.Id, ct);
        if (queueRemoval is not null) await CardLifecycleTransitions.PublishQueueRemovalAsync(_eventBus, queueRemoval, ct);
        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return new("completed", receipt);
    }

    /// <summary>
    /// Moves a card because DELEGATED WORK said so (CARD-0040) — the sweep's only writer.
    /// </summary>
    /// <remarks>
    /// Shaped like <see cref="ReopenAsync"/> and deliberately NOT like <see cref="MoveAsync"/>:
    /// spawn knowledge lives only in <c>MoveAsync</c> (CARD-0051), so calling
    /// <see cref="ApplyColumnMove"/> directly makes an automated move structurally incapable of
    /// starting an agent. It takes no concurrency token — the sweep is the writer, and a human
    /// racing it loses or wins on <c>DbUpdateConcurrencyException</c> exactly as two humans do,
    /// after which the next sweep re-evaluates from the rows.
    ///
    /// <para>The guards here are the SECOND lock. <see cref="CardWorkTransitionService"/> has
    /// already filtered archived, owned, terminal and NeedsDecision cards; this refuses them again
    /// so a future caller cannot route around the rule by not knowing about it.</para>
    /// </remarks>
    /// <returns>True when a row was written; false when there was nothing to do or the card was ineligible.</returns>
    internal async Task<bool> ApplyAutomatedMoveAsync(
        Guid cardId, CardStatus target, string reason, string movedBy, CancellationToken ct)
    {
        var card = await LoadCardForUpdateAsync(cardId, ct);

        if (card.ArchivedAt is not null)
            return false;
        // A card a human parked on a decision, or already closed, is not the automation's to move.
        if (card.Status is CardStatus.NeedsDecision or CardStatus.Done or CardStatus.Canceled)
            return false;
        // The RunAttempt / card-spawn path owns a card session's card. Two writers on one card is
        // how flapping starts.
        if (card.OwnerSessionId is not null)
            return false;
        // Already where the evidence says it should be. Compared by STATUS, not column id: a board
        // with two columns of the same status must not have its cards shuffled between them.
        if (card.Status == target)
            return false;

        var targetColumn = card.Board.Columns
            .OrderBy(c => c.ColumnOrder)
            .FirstOrDefault(c => c.CardStatus == target);
        if (targetColumn is null)
        {
            _logger?.LogWarning(
                "Card {Identifier}'s board has no {Status} column, so the automated move was skipped.",
                card.Identifier, target);
            return false;
        }

        ApplyColumnMove(card, targetColumn, enforceStateMachine: true, reason: reason, movedBy: movedBy);
        var queueRemoval = await CardLifecycleTransitions.DequeueFinishedCardAsync(_db, card, UtcNow(), ct);

        // Hold in the SAME write as the move (CARD-0087): an automated landing in an active column
        // spawns nothing, so without the hold the orchestrator tick would start a card session on
        // top of the delegate that caused the move.
        if (!targetColumn.IsActive)
            card.AutoDispatchHeldAt = null;
        else if (card.OwnerSessionId is null)
            card.AutoDispatchHeldAt = UtcNow();

        await SaveCardWriteAsync(card, ct);

        if (queueRemoval is not null)
            await CardLifecycleTransitions.PublishQueueRemovalAsync(_eventBus, queueRemoval, ct);
        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return true;
    }

    /// <summary>
    /// Lifts <see cref="Card.AutoDispatchHeldAt"/> so the orchestrator tick may start a card
    /// session under its caps (CARD-0057 D6 <c>Start=Release</c>). Same eligibility guards as
    /// <see cref="ApplyAutomatedMoveAsync"/>. Records the reason as a <c>Kind.Move</c> row with
    /// unchanged columns — <see cref="CardRevisionLog"/> already supports that without a new kind.
    /// </summary>
    internal async Task<bool> ReleaseAutoDispatchHoldAsync(
        Guid cardId, string reason, string actor, CancellationToken ct)
    {
        var card = await LoadCardForUpdateAsync(cardId, ct);

        if (card.ArchivedAt is not null)
            return false;
        if (card.Status is CardStatus.NeedsDecision or CardStatus.Done or CardStatus.Canceled)
            return false;
        if (card.OwnerSessionId is not null)
            return false;
        if (card.AutoDispatchHeldAt is null)
            return false;

        var now = UtcNow();
        CardRevisionLog.AppendMove(
            card,
            card.BoardColumnId,
            card.Status,
            card.BoardColumn,
            reason,
            actor,
            now);
        card.AutoDispatchHeldAt = null;
        card.UpdatedAt = now;
        card.ConcurrencyToken = Guid.NewGuid();

        await SaveCardWriteAsync(card, ct);
        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return true;
    }

    Task<bool> IScheduledCardActions.ApplyAutomatedMoveAsync(
        Guid cardId, CardStatus target, string reason, string movedBy, CancellationToken ct) =>
        ApplyAutomatedMoveAsync(cardId, target, reason, movedBy, ct);

    Task<bool> IScheduledCardActions.ReleaseAutoDispatchHoldAsync(
        Guid cardId, string reason, string actor, CancellationToken ct) =>
        ReleaseAutoDispatchHoldAsync(cardId, reason, actor, ct);

    private static BoardColumn ResolveReopenTarget(Card card, Guid? requestedColumnId)
    {
        if (requestedColumnId is Guid columnId)
        {
            var column = card.Board.Columns.FirstOrDefault(c => c.Id == columnId)
                ?? throw new ValidationException(
                    nameof(ReopenCardRequest.BoardColumnId),
                    "Target column belongs to a different board.");
            if (column.IsTerminal)
            {
                throw new ValidationException(
                    nameof(ReopenCardRequest.BoardColumnId),
                    "A closed card cannot be reopened into a terminal column.");
            }

            return column;
        }

        return card.Board.Columns
                .Where(c => c.CardStatus == CardStatus.Backlog)
                .OrderBy(c => c.ColumnOrder)
                .FirstOrDefault()
            ?? card.Board.Columns
                .Where(c => !c.IsTerminal)
                .OrderBy(c => c.ColumnOrder)
                .FirstOrDefault()
            ?? throw new ConflictException(
                $"Board '{card.Board.Name}' has no live column to reopen into.");
    }

    private async Task<Card> LoadCardForArchiveAsync(Guid id, Guid concurrencyToken, CancellationToken ct)
    {
        var card = await LoadCardForUpdateAsync(id, ct);
        if (concurrencyToken == Guid.Empty)
            throw new ValidationException("ConcurrencyToken", "Card concurrency token is required.");
        if (concurrencyToken != card.ConcurrencyToken)
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.");

        return card;
    }

    private async Task<CardDto> SaveArchiveChangeAsync(Card card, DateTime now, CancellationToken ct)
    {
        card.UpdatedAt = now;
        card.ConcurrencyToken = Guid.NewGuid();

        await SaveCardWriteAsync(card, ct);

        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return await GetByIdAsync(card.Id, ct);
    }

    /// <summary>The card's history, newest first. One interleaved sequence across every kind.</summary>
    public async Task<CardPrivateNotesDto> GetPrivateNotesAsync(Guid id, int? revisionNumber, CancellationToken ct)
    {
        var card = await _db.Cards.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new { c.Id, c.PrivateNotes, c.ConcurrencyToken }).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException(nameof(Card), id);
        if (revisionNumber is null) return new(card.Id, card.PrivateNotes, card.ConcurrencyToken, null);
        if (revisionNumber <= 0) throw new ValidationException("revisionNumber", "revisionNumber must be positive.");
        var revision = await _db.CardRevisions.AsNoTracking().Where(r => r.CardId == id
            && r.RevisionNumber == revisionNumber && r.Kind == CardRevisionKind.ContentEdit)
            .Select(r => new { r.PrivateNotes }).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("CardRevision", revisionNumber);
        return new(card.Id, revision.PrivateNotes, card.ConcurrencyToken, revisionNumber);
    }

    public async Task<IReadOnlyList<CardRevisionDto>> GetRevisionsAsync(Guid id, CancellationToken ct)
    {
        if (!await _db.Cards.AnyAsync(c => c.Id == id, ct))
            throw new NotFoundException(nameof(Card), id);

        var revisions = await _db.CardRevisions
            .AsNoTracking()
            .Where(r => r.CardId == id)
            .OrderByDescending(r => r.RevisionNumber)
            .ToListAsync(ct);

        return revisions.Select(BoardService.ToRevisionDto).ToList();
    }

    public const string CardRelationshipCycleCode = "card_relationship_cycle";
    public const string CardRelationshipExistsCode = "card_relationship_exists";
    private const string RelationshipGraphLockSql =
        "SELECT pg_advisory_xact_lock(hashtext('antiphon.card-relationships.graph'))";

    private static readonly string[] RelationshipKindNames = [nameof(CardRelationshipKind.BlockedBy)];

    /// <summary>
    /// CARD-0100. The rows this card owns (<c>blockedBy</c>) and the rows naming it as the blocker
    /// (<c>blocks</c>). <c>Resolved</c> is computed on the blocker end at read time.
    /// </summary>
    public async Task<CardRelationshipsDto> GetRelationshipsAsync(Guid id, CancellationToken ct)
    {
        var self = await _db.Cards.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new { c.Status, c.ArchivedAt }).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException(nameof(Card), id);

        var blockedBy = await _db.CardRelationships.AsNoTracking()
            .Where(r => r.CardId == id)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new CardRelationshipDto(
                r.Id, r.Kind, r.CardId, r.RelatedCardId, r.RelatedCard.Identifier, r.RelatedCard.Title,
                r.RelatedCard.BoardId, r.RelatedCard.Status, r.RelatedCard.ArchivedAt, false,
                r.Reason, r.CreatedBy, r.CreatedAt))
            .ToListAsync(ct);
        var blocks = await _db.CardRelationships.AsNoTracking()
            .Where(r => r.RelatedCardId == id)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new CardRelationshipDto(
                r.Id, r.Kind, r.CardId, r.CardId, r.Card.Identifier, r.Card.Title,
                r.Card.BoardId, r.Card.Status, r.Card.ArchivedAt, false,
                r.Reason, r.CreatedBy, r.CreatedAt))
            .ToListAsync(ct);

        var selfResolved = CardBlockers.IsResolved(self.Status, self.ArchivedAt);
        return new CardRelationshipsDto(
            blockedBy.Select(r => r with { Resolved = CardBlockers.IsResolved(r.RelatedStatus, r.RelatedArchivedAt) }).ToList(),
            blocks.Select(r => r with { Resolved = selfResolved }).ToList());
    }

    /// <summary>
    /// CARD-0100. Marks this card as blocked by <c>request.RelatedCard</c>. The blocked card owns the
    /// write (token, revision, <c>UpdatedAt</c>); the blocker is only read
    /// (CardRelationshipApiTests.Adding_a_blocker_leaves_the_blockers_token_and_revisions_untouched).
    /// </summary>
    public async Task<CardRelationshipDto> AddRelationshipAsync(
        Guid id, AddCardRelationshipRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.Kind is null || !RelationshipKindNames.Contains(request.Kind, StringComparer.Ordinal))
            errors["kind"] = [$"kind must be one of: {string.Join(", ", RelationshipKindNames)}."];
        if (string.IsNullOrWhiteSpace(request.RelatedCard))
            errors["relatedCard"] = ["relatedCard is required: the blocker's guid or identifier."];
        RequireWithinLimit(errors, "reason", request.Reason?.Trim(), MaxReasonLength);
        RequireWithinLimit(errors, "createdBy", request.CreatedBy?.Trim(), MaxActorLength);
        if (errors.Count > 0)
            throw new ValidationException(errors);
        var kind = Enum.Parse<CardRelationshipKind>(request.Kind!);

        var card = await _db.Cards.FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException(nameof(Card), id);
        RequireRelationshipWrite(card, request.ConcurrencyToken);

        var relatedId = await ResolveCardIdAsync(
            request.RelatedCard!, new CardScopeContext(request.RelatedBoardId, card.Id, null, null), ct);
        if (relatedId == card.Id)
            throw new ValidationException("relatedCard", $"Card '{card.Identifier}' cannot block itself.");
        var related = await _db.Cards.AsNoTracking().FirstAsync(c => c.Id == relatedId, ct);
        if (related.ArchivedAt is not null)
            throw new ConflictException(
                $"Card '{related.Identifier}' is archived; unarchive it before naming it as a blocker.");

        // One graph-wide lock, taken before the reads below and held until the insert commits, so
        // two adds cannot each walk a graph that lacks the other's edge. Edges cross boards, so a
        // per-board key would not serialise a cross-board ring
        // (CardRelationshipApiTests.Concurrent_adds_closing_a_ring_commit_all_but_one_and_refuse_one_as_a_cycle).
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlRawAsync(RelationshipGraphLockSql, ct);

        if (await _db.CardRelationships.AnyAsync(
                r => r.CardId == card.Id && r.RelatedCardId == related.Id && r.Kind == kind, ct))
        {
            throw new ConflictException(
                $"Card '{card.Identifier}' is already blocked by '{related.Identifier}'.",
                CardRelationshipExistsCode);
        }

        if (await FindBlockerPathAsync(related.Id, card.Id, ct) is { } path)
        {
            var identifiers = await _db.Cards.AsNoTracking().Where(c => path.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Identifier, ct);
            var chain = string.Join(" <- ", new[] { card.Id }.Concat(path).Select(p => identifiers[p]));
            throw new ConflictException(
                $"Blocking '{card.Identifier}' by '{related.Identifier}' would make a cycle: {chain}.",
                CardRelationshipCycleCode);
        }

        var now = UtcNow();
        var row = new CardRelationship
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            RelatedCardId = related.Id,
            Kind = kind,
            Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            CreatedBy = string.IsNullOrWhiteSpace(request.CreatedBy) ? null : request.CreatedBy.Trim(),
            CreatedAt = now,
        };
        _db.CardRelationships.Add(row);
        CardRevisionLog.AppendRelationship(card, CardRevisionKind.RelationshipAdded, related.Id,
            related.Identifier, kind, request.Reason, request.CreatedBy, now);
        card.UpdatedAt = now;
        card.ConcurrencyToken = Guid.NewGuid();
        await SaveCardWriteAsync(card, ct);
        await tx.CommitAsync(ct);

        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return new CardRelationshipDto(
            row.Id, row.Kind, row.CardId, related.Id, related.Identifier, related.Title, related.BoardId,
            related.Status, related.ArchivedAt, CardBlockers.IsResolved(related.Status, related.ArchivedAt),
            row.Reason, row.CreatedBy, row.CreatedAt) { CardConcurrencyToken = card.ConcurrencyToken };
    }

    /// <summary>CARD-0100. Removes one BlockedBy row this card owns and records it in the card's history.</summary>
    public async Task<CardDto> RemoveRelationshipAsync(
        Guid id, Guid relationshipId, RemoveCardRelationshipRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        RequireWithinLimit(errors, "reason", request.Reason?.Trim(), MaxReasonLength);
        RequireWithinLimit(errors, "removedBy", request.RemovedBy?.Trim(), MaxActorLength);
        if (errors.Count > 0)
            throw new ValidationException(errors);

        var card = await _db.Cards.FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException(nameof(Card), id);
        RequireRelationshipWrite(card, request.ConcurrencyToken);
        var row = await _db.CardRelationships.Include(r => r.RelatedCard)
            .FirstOrDefaultAsync(r => r.Id == relationshipId && r.CardId == card.Id
                && r.Kind == CardRelationshipKind.BlockedBy, ct)
            ?? throw new NotFoundException(nameof(CardRelationship), relationshipId);

        var now = UtcNow();
        _db.CardRelationships.Remove(row);
        CardRevisionLog.AppendRelationship(card, CardRevisionKind.RelationshipRemoved, row.RelatedCardId,
            row.RelatedCard.Identifier, row.Kind, request.Reason, request.RemovedBy, now);
        card.UpdatedAt = now;
        card.ConcurrencyToken = Guid.NewGuid();
        await SaveCardWriteAsync(card, ct);

        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return await GetByIdAsync(card.Id, ct);
    }

    private static void RequireRelationshipWrite(Card card, Guid concurrencyToken)
    {
        if (concurrencyToken == Guid.Empty)
            throw new ValidationException("concurrencyToken", "Card concurrency token is required.");
        if (concurrencyToken != card.ConcurrencyToken)
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.");
        if (card.ArchivedAt is not null)
            throw new ConflictException(
                $"Card '{card.Identifier}' is archived; unarchive it before changing its relationships.");
    }

    /// <summary>
    /// Breadth-first over BlockedBy edges from <paramref name="start"/>, one query per level, with a
    /// visited set. Returns the chain from <paramref name="start"/> to <paramref name="target"/>, both
    /// included, each card blocked by the next, when <paramref name="target"/> is reachable, else null
    /// (CardRelationshipApiTests.Relationship_write_refusal_table: two_cycle, three_cycle, diamond).
    /// </summary>
    private async Task<List<Guid>?> FindBlockerPathAsync(Guid start, Guid target, CancellationToken ct)
    {
        var reachedFrom = new Dictionary<Guid, Guid?> { [start] = null };
        var frontier = new List<Guid> { start };
        while (frontier.Count > 0)
        {
            var edges = await _db.CardRelationships.AsNoTracking()
                .Where(r => frontier.Contains(r.CardId) && r.Kind == CardRelationshipKind.BlockedBy)
                .Select(r => new { r.CardId, r.RelatedCardId })
                .ToListAsync(ct);
            var next = new List<Guid>();
            foreach (var edge in edges)
            {
                if (edge.RelatedCardId == target)
                {
                    var path = new List<Guid>();
                    for (Guid? node = edge.CardId; node is Guid current; node = reachedFrom[current])
                        path.Insert(0, current);
                    path.Add(target);
                    return path;
                }

                if (reachedFrom.TryAdd(edge.RelatedCardId, edge.CardId))
                    next.Add(edge.RelatedCardId);
            }

            frontier = next;
        }

        return null;
    }

    public async Task<SpawnCardResult> SpawnAsync(Guid id, SpawnCardRequest request, CancellationToken ct)
    {
        ValidateSpawnRequest(request);

        var card = await LoadCardForUpdateAsync(id, ct);
        if (request.ConcurrencyToken is Guid requestedToken && requestedToken != card.ConcurrencyToken)
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.");

        if (card.ArchivedAt is not null)
            throw new ConflictException($"Card '{card.Identifier}' is archived; unarchive it before spawning.");

        if (card.BoardColumn.IsTerminal)
            throw new ConflictException($"Card '{card.Identifier}' is already in a terminal column.");

        // Explicit start always lifts the hold, including the backlog path that moves into
        // active itself. Persist before TryClaimCardAsync so a later tick does not still see it.
        var hadHold = card.AutoDispatchHeldAt is not null;
        card.AutoDispatchHeldAt = null;

        if (!card.BoardColumn.IsActive)
        {
            var activeColumn = card.Board.Columns
                .OrderBy(c => c.ColumnOrder)
                .FirstOrDefault(c => c.IsActive && !c.IsTerminal)
                ?? throw new ConflictException($"Board '{card.Board.Name}' has no active column for spawning.");
            ApplyColumnMove(
                card,
                activeColumn,
                enforceStateMachine: false,
                reason: "Moved into an active column to spawn an agent session.",
                movedBy: SystemActor);
            await SaveCardWriteAsync(card, ct);
        }
        else if (hadHold)
        {
            await SaveCardWriteAsync(card, ct);
        }

        string definitionName;
        AgentLaunchSpec spec;
        Guid? tuiProfileRevisionId = null;
        string? effectiveModelId = null;
        string? delegationTokenHash;
        string? composedStamp = null;
        if (!string.IsNullOrWhiteSpace(request.DefinitionName))
        {
            var credential = MintCardDelegationCredential();
            delegationTokenHash = credential.DelegationTokenHash;
            definitionName = request.DefinitionName.Trim();
            spec = _agentRegistry.Resolve(definitionName, new AgentLaunchOptions(
                Cwd: null,
                Cols: request.Cols,
                Rows: request.Rows,
                ExtraArgs: null,
                ExtraEnv: credential.ExtraEnv,
                ApiKeyProjectId: card.Board.ProjectId,
                LaunchEnvOverride: request.LaunchEnvOverride,
                ProjectDefaultEnv: _apiKeyEnvResolver is not null
                    ? await _apiKeyEnvResolver.GetProjectDefaultEnvAsync(card.Board.ProjectId, ct)
                    : null,
                // CARD-0167 S3: the card's project names the endpoint map too (rank 3b). No agent is
                // in hand here, so the agent ranks stay at their Inherit default.
                ProjectProviderEndpoints: _apiKeyEnvResolver is not null
                    ? await _apiKeyEnvResolver.GetProjectProviderEndpointsAsync(card.Board.ProjectId, ct)
                    : null));
            // This is a direct registry resolve with no agent, so it is where the spec is finalized
            // and where API keys have to be resolved (CARD-0106 S2). The card's board names the
            // project, so an explicitly-named definition spawned onto a project's card still gets
            // that project's keys (and, CARD-0106 gap 2, its default env).
            if (_apiKeyEnvResolver is not null)
            {
                spec = await _apiKeyEnvResolver.ResolveSpecAsync(
                    spec,
                    card.Board.ProjectId,
                    $"card {card.Identifier}",
                    ct);
            }
        }
        else if (card.AssignedAgent is { } assignedAgent)
        {
            var composition = await (_launchComposer
                ?? throw new InvalidOperationException("Agent session launch composition is not configured."))
                .ComposeForAgentAsync(assignedAgent, ct);
            delegationTokenHash = composition.DelegationTokenHash;
            composedStamp = composition.ComposedStamp;
            var resolved = await AgentLaunchResolution.ResolveForAgentAsync(
                assignedAgent,
                _agentRegistry,
                _launchResolver,
                new AgentLaunchOptions(
                    Cwd: null,
                    Cols: request.Cols,
                    Rows: request.Rows,
                    ExtraArgs: composition.ExtraArgs,
                    GrokRulesPayload: composition.GrokRulesPayload,
                    CommandLineBudgetChars: composition.CommandLineBudgetChars,
                    ExtraEnv: composition.ExtraEnv,
                    // The CARD's board names the project for a card spawn (plan section 4), whether
                    // or not the agent that runs it happens to sit on the same board.
                    ApiKeyProjectId: card.Board.ProjectId,
                    LaunchEnvOverride: request.LaunchEnvOverride),
                ct,
                _apiKeyEnvResolver);
            definitionName = resolved.Spec.DefinitionName;
            spec = resolved.Spec;
            tuiProfileRevisionId = resolved.ProfileRevisionId;
            effectiveModelId = resolved.EffectiveModelId;
        }
        else
        {
            var credential = MintCardDelegationCredential();
            delegationTokenHash = credential.DelegationTokenHash;
            var resolved = await AgentLaunchResolution.ResolveDefaultAsync(
                _agentRegistry,
                _launchResolver,
                new AgentLaunchOptions(
                    Cwd: null,
                    Cols: request.Cols,
                    Rows: request.Rows,
                    ExtraArgs: null,
                    ExtraEnv: credential.ExtraEnv,
                    // The CARD's board names the project for a card spawn (plan section 4), whether
                    // or not the agent that runs it happens to sit on the same board.
                    ApiKeyProjectId: card.Board.ProjectId,
                    LaunchEnvOverride: request.LaunchEnvOverride),
                ct,
                _apiKeyEnvResolver);
            definitionName = resolved.Spec.DefinitionName;
            spec = resolved.Spec;
            tuiProfileRevisionId = resolved.ProfileRevisionId;
            effectiveModelId = resolved.EffectiveModelId;
        }

        // Validate the final profile argv and typed rules before claiming a card/session.
        // Composition alone cannot see unsafe rules supplied by the selected profile.
        GrokRulesLaunchValidation.Validate(spec with
        {
            Backend = card.AssignedAgent?.SessionBackend ?? spec.Backend
        }, _grokRulesSettings);

        // CARD-0212: refuse an explicit remote-control name on a kind that cannot take it
        // before claiming a session row, so a 409 leaves no session behind.
        RemoteControlPolicy.Require(
            spec.Kind,
            !string.IsNullOrWhiteSpace(request.RemoteControlName),
            $"spawn of card {card.Identifier}");

        var sessionId = await _orchestrator.TryClaimCardAsync(
            card.Id,
            card.ConcurrencyToken,
            definitionName,
            spec.Kind,
            request.Cols,
            request.Rows,
            UtcNow(),
            ct,
            tuiProfileRevisionId,
            effectiveModelId,
            delegationTokenHash,
            composedStamp);
        if (sessionId is null)
            throw new ConflictException($"Card '{card.Identifier}' is already claimed by another session.");

        var activeDefinition = card.Board.WorkflowDefinitions
            .Where(d => d.IsActive)
            .OrderByDescending(d => d.Version)
            .FirstOrDefault();
        var useWorkflowPrompt = string.IsNullOrWhiteSpace(request.Prompt)
            && IsMarkdownWorkflow(activeDefinition?.Content);
        var prompt = string.IsNullOrWhiteSpace(request.Prompt)
            ? BuildPrompt(card, activeDefinition)
            : request.Prompt.Trim();
        _launchQueue.EnqueueInteractive(
            new StartAgentSessionRequest(
                card.Id,
                definitionName,
                spec.Kind,
                prompt,
                request.Cols,
                request.Rows,
                PreclaimedSessionId: sessionId,
                BoardWorkflowDefinitionId: activeDefinition?.Id,
                UseWorkflowPrompt: useWorkflowPrompt,
                RemoteControlName: request.RemoteControlName),
            spec);

        await _eventBus.PublishToAllAsync("CardChanged", new { boardId = card.BoardId, cardId = card.Id }, ct);
        return new SpawnCardResult(card.Id, sessionId.Value);
    }

    private AgentLaunchComposition MintCardDelegationCredential()
    {
        var (token, hash) = AgentTaskService.NewToken();
        return new AgentLaunchComposition(
            new Dictionary<string, string>
            {
                ["ANTIPHON_API"] = _delegationSettings.ApiBaseUrl,
                ["ANTIPHON_TASK_TOKEN"] = token,
            },
            [],
            hash,
            null);
    }

    /// <summary>
    /// Saves a card write, turning "somebody else got there first" into a 409 rather than a 500.
    /// </summary>
    /// <remarks>
    /// Two shapes mean the same thing. The card's concurrency token catches the ordinary race. The
    /// revision sequence catches the rest: two writers who both read <c>RevisionCount = n</c> both
    /// allocate n + 1, and the unique <c>(CardId, RevisionNumber)</c> index rejects the loser — as
    /// a <see cref="DbUpdateException"/>, which is NOT a concurrency exception and would otherwise
    /// escape as an unexplained 500. Two concurrent channel delegations of one card did exactly
    /// that. The database's own message is attached rather than paraphrased, so a 409 that turns
    /// out to be a misdiagnosis still has something to debug from.
    /// </remarks>
    private static CardTaskSettlementDto? ToSettlementDto(CardTaskSettlementResult? settlement)
    {
        if (settlement is null || (settlement.Canceled.Count == 0 && settlement.LeftOpen.Count == 0))
            return null;
        return new CardTaskSettlementDto(
            settlement.Canceled.Select(t => t.ShortId).ToArray(),
            settlement.LeftOpen.Select(t => t.ShortId).ToArray());
    }

    private async Task SaveCardWriteAsync(Card card, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.", ex);
        }
        catch (DbUpdateException ex) when (IsDuplicateRevisionNumber(ex))
        {
            throw new ConflictException(
                $"Card '{card.Identifier}' was modified by another operation "
                + $"({AgentService.DescribeDbFailure(ex)}).",
                ex);
        }
    }

    private static bool IsDuplicateRevisionNumber(DbUpdateException ex) =>
        ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "IX_CardRevisions_CardId_RevisionNumber"
        };

    private async Task<Card> LoadCardAsync(Guid id, CancellationToken ct)
    {
        return await _db.Cards
            .AsNoTracking()
            .Include(c => c.AgentSessions)
            .Include(c => c.AssignedAgent)
            .Include(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .Include(c => c.ExternalIssueRef)
            .FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException(nameof(Card), id);
    }

    private async Task<Card> LoadCardForUpdateAsync(Guid id, CancellationToken ct)
    {
        return await _db.Cards
            .Include(c => c.Board).ThenInclude(b => b.Columns)
            .Include(c => c.Board).ThenInclude(b => b.WorkflowDefinitions)
            .Include(c => c.BoardColumn)
            .Include(c => c.AgentSessions)
            .Include(c => c.AssignedAgent)
            .Include(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .Include(c => c.ExternalIssueRef)
            .FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException(nameof(Card), id);
    }

    /// <param name="reason">
    /// Why the card is moving, from the caller. It now PERSISTS on every move, as the reason on the
    /// card's <c>Move</c> revision — before CARD-0019 there was nowhere to put it and a non-terminal
    /// move's reason was accepted and silently dropped. A move into a terminal column additionally
    /// keeps stamping <see cref="Card.TerminalReason"/>, which stays as the cheap-to-read summary
    /// it is today.
    /// </param>
    /// <param name="recordRevision">
    /// When false, skip the automatic <c>Move</c> row. Reopen writes its own <c>Kind.Reopen</c>
    /// row first (the transition AND the superseded terminal facts) and must not also get a
    /// sibling Move. Every other caller keeps the default.
    /// </param>
    private void ApplyColumnMove(
        Card card,
        BoardColumn targetColumn,
        bool enforceStateMachine = true,
        bool recordRevision = true,
        string? reason = null,
        string? movedBy = null)
    {
        if (card.BoardColumnId == targetColumn.Id)
            return;

        if (enforceStateMachine
            && card.Status != targetColumn.CardStatus
            && !CardStateMachine.CanTransition(card.Status, targetColumn.CardStatus))
        {
            var detail = $"Cannot move card from {card.Status} to {targetColumn.CardStatus}";
            if (CardStateMachine.CanReopenFrom(card.Status))
                detail += ", a closed card is reopened via POST /cards/{id}/reopen";
            throw new ValidationException(nameof(targetColumn.CardStatus), detail + ".");
        }

        var now = UtcNow();
        if (recordRevision)
        {
            CardRevisionLog.AppendMove(
                card, card.BoardColumnId, card.Status, targetColumn, reason, movedBy, now);
        }
        card.BoardColumnId = targetColumn.Id;
        card.BoardColumn = targetColumn;
        card.Status = targetColumn.CardStatus;
        card.Position = null;
        card.UpdatedAt = now;
        card.ConcurrencyToken = Guid.NewGuid();

        if (targetColumn.IsActive)
            card.StartedAt ??= now;
        if (targetColumn.IsTerminal)
        {
            card.CompletedAt ??= now;
            // A supplied reason WINS over an existing one: a card re-closed with a better
            // explanation ("fixed by CARD-0041") should not keep the generic note it got first.
            var supplied = reason?.Trim();
            card.TerminalReason = !string.IsNullOrEmpty(supplied)
                ? supplied
                : card.TerminalReason ?? "Moved to terminal column.";
        }
        else
        {
            card.CompletedAt = null;
            card.TerminalReason = null;
        }
    }

    private async Task<string> NextIdentifierAsync(Guid boardId, CancellationToken ct)
    {
        var allocator = await CardIdentifierAllocator.ForBoardAsync(new CardIdentifierReader(_db), boardId, ct);
        return allocator.Next();
    }

    private static string BuildPrompt(Card card, BoardWorkflowDefinition? activeDefinition)
    {
        var prompt = $"""
            Work on card {card.Identifier}{TrackerIssueCitation.Suffix(card)}: {card.Title}

            Description:
            {card.Description}
            """;

        if (activeDefinition is null
            || string.IsNullOrWhiteSpace(activeDefinition.Content)
            || IsMarkdownWorkflow(activeDefinition.Content))
        {
            return prompt;
        }

        var workflow = WorkflowDefinitionParser.ParseYamlDefinition(activeDefinition.Content);
        var stages = string.Join(
            Environment.NewLine,
            workflow.Stages.Select(stage => $"- {stage.Name} ({stage.ExecutorType})"));
        return string.IsNullOrWhiteSpace(stages)
            ? prompt
            : $"""
                {prompt}

                Workflow: {workflow.Name}
                {stages}
                """;
    }

    private static bool IsMarkdownWorkflow(string? content) =>
        !string.IsNullOrWhiteSpace(content)
        && content.TrimStart().StartsWith("---", StringComparison.Ordinal)
        && WorkflowDefinitionLoader.TryParseContent(content, out _, out _);

    private static void ValidateCreateRequest(CreateCardRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        RequireEstimate(errors, request.EstimateDays);
        RequireWithinLimit(errors, "privateNotes", request.PrivateNotes, MaxPrivateNotesLength);
        if (request.CardFileVisibility is { } visibility && !Enum.IsDefined(visibility))
            errors["cardFileVisibility"] = ["cardFileVisibility must be Inherit, Private or Public."];
        if (string.IsNullOrWhiteSpace(request.Title))
            errors[nameof(request.Title)] = ["Card title is required."];
        RequireWithinLimit(errors, nameof(request.Title), request.Title?.Trim(), MaxTitleLength);
        RequireWithinLimit(errors, nameof(request.Description), request.Description?.Trim(), MaxDescriptionLength);
        RequireAlias(errors, nameof(request.Alias), request.Alias);
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    /// <summary>
    /// Records an over-length field as a validation error instead of letting it reach Postgres.
    /// A value past its column width comes back as <c>22001: value too long</c> inside a
    /// <see cref="DbUpdateException"/>, which is not an <c>HttpException</c>, so the middleware
    /// answers a raw 500 that names nothing — the failure this method exists to prevent. Both the
    /// limit and the actual length are in the message: callers composing corrections
    /// programmatically need a deterministic pre-check.
    /// </summary>
    private static void RequireWithinLimit(
        Dictionary<string, string[]> errors, string field, string? value, int limit)
    {
        if (value is null || value.Length <= limit)
            return;

        errors[field] = [$"{field} must be at most {limit:N0} characters; got {value.Length:N0}."];
    }

    private static void RequireAlias(Dictionary<string, string[]> errors, string field, string? value)
    {
        if (!TryNormalizeAlias(value, out _, out var error) && error is not null)
            errors[field] = [error];
    }

    /// <summary>
    /// CARD-0350: trim, collapse internal whitespace, reject a newline / sixth word / over-cap
    /// value. Blank input is "no alias" (null), never an empty string.
    /// </summary>
    internal static bool TryNormalizeAlias(string? value, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        if (value.Contains('\n') || value.Contains('\r'))
        {
            error = "Alias must be a single line.";
            return false;
        }

        var words = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length > MaxAliasWords)
        {
            error = $"Alias must be at most {MaxAliasWords} words; got {words.Length}.";
            return false;
        }

        normalized = string.Join(' ', words);
        if (normalized.Length > MaxAliasLength)
        {
            error = $"Alias must be at most {MaxAliasLength:N0} characters; got {normalized.Length:N0}.";
            normalized = null;
            return false;
        }

        return true;
    }

    private static string? MustNormalizeAlias(string? value)
    {
        if (!TryNormalizeAlias(value, out var normalized, out var error))
            throw new ValidationException("Alias", error ?? "Alias is invalid.");
        return normalized;
    }

    private static RequiredPlatform RequirePlatform(RequiredPlatform? value)
    {
        if (value is not { } platform)
            return RequiredPlatform.Any;
        if (!Enum.IsDefined(platform))
            throw new ValidationException(nameof(CreateCardRequest.RequiredPlatform),
                "requiredPlatform must be Any, Windows or Linux.");
        return platform;
    }

    private static void ValidateUpdateContentRequest(UpdateCardContentRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        RequireEstimate(errors, request.EstimateDays);
        if (request.ClearEstimate && request.EstimateDays is not null)
            errors["clearEstimate"] = ["ClearEstimate cannot be combined with EstimateDays."];
        RequireWithinLimit(errors, "privateNotes", request.PrivateNotes, MaxPrivateNotesLength);
        if (request.CardFileVisibility is { } visibility && !Enum.IsDefined(visibility))
            errors["cardFileVisibility"] = ["cardFileVisibility must be Inherit, Private or Public."];
        if (request.CodeVerificationPolicy is { } codePolicy && !Enum.IsDefined(codePolicy))
            errors["codeVerificationPolicy"] = ["codeVerificationPolicy must be FullOnly or AllowInterim."];
        if (request.ReviewVerificationPolicy is { } reviewPolicy && !Enum.IsDefined(reviewPolicy))
            errors["reviewVerificationPolicy"] = ["reviewVerificationPolicy must be FullOnly or AllowInterim."];
        if (request.RequiredPlatform is { } requiredPlatform && !Enum.IsDefined(requiredPlatform))
            errors["requiredPlatform"] = ["requiredPlatform must be Any, Windows or Linux."];
        if (string.IsNullOrWhiteSpace(request.Reason))
            errors[nameof(request.Reason)] = ["A reason is required for a card correction."];
        RequireWithinLimit(errors, nameof(request.Reason), request.Reason?.Trim(), MaxReasonLength);

        if (request.ConcurrencyToken == Guid.Empty) errors[nameof(request.ConcurrencyToken)] = ["Card concurrency token is required."];
        var hasContent = request.PrivateNotes is not null || request.CardFileVisibility is not null || request.Title is not null
            || request.Description is not null
            || request.Importance is not null
            || request.Urgency is not null
            || request.DueAt is not null
            || request.ClearDueAt
            || request.EstimateDays is not null
            || request.ClearEstimate
            || request.Labels is not null
            || request.ImportanceProvenance is not null
            || request.Alias is not null
            || request.CodeVerificationPolicy is not null
            || request.ReviewVerificationPolicy is not null
            || request.RequiredPlatform is not null;
        if (!hasContent)
        {
            errors[nameof(request.Title)] =
                ["At least one of Title, Description, Alias, Importance, Urgency, DueAt, ClearDueAt, EstimateDays, ClearEstimate, Labels or ImportanceProvenance must be provided."];
        }

        if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title))
            errors[nameof(request.Title)] = ["Card title must not be blank."];
        if (request.ClearDueAt && request.DueAt is not null)
            errors[nameof(request.ClearDueAt)] = ["ClearDueAt cannot be combined with DueAt."];

        RequireWithinLimit(errors, nameof(request.Title), request.Title?.Trim(), MaxTitleLength);
        RequireWithinLimit(errors, nameof(request.Description), request.Description?.Trim(), MaxDescriptionLength);
        RequireWithinLimit(errors, nameof(request.EditedBy), request.EditedBy?.Trim(), MaxActorLength);
        RequireAlias(errors, nameof(request.Alias), request.Alias);

        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void RequireEstimate(Dictionary<string, string[]> errors, decimal? value)
    {
        if (value is { } estimate && (estimate <= 0 || estimate > 365 || decimal.Round(estimate, 2) != estimate))
            errors["estimateDays"] = ["EstimateDays must be greater than 0 and at most 365, with at most two decimal places."];
    }

    private static void ValidateArchiveRequest(
        string reason, string reasonField, string? actor, string actorField)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(reason))
            errors[reasonField] = ["A reason is required."];
        RequireWithinLimit(errors, reasonField, reason?.Trim(), MaxReasonLength);
        RequireWithinLimit(errors, actorField, actor?.Trim(), MaxActorLength);
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void ValidateMoveRequest(MoveCardRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        RequireWithinLimit(errors, nameof(request.Reason), request.Reason?.Trim(), MaxReasonLength);
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void ValidateReorderBoardRequest(ReorderBoardCardsRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Reason))
            errors[nameof(request.Reason)] = ["A reason is required for a bulk reorder."];
        RequireWithinLimit(errors, nameof(request.Reason), request.Reason?.Trim(), MaxReasonLength);
        RequireWithinLimit(errors, nameof(request.EditedBy), request.EditedBy?.Trim(), MaxActorLength);
        if (request.Cards is null || request.Cards.Count == 0)
            errors[nameof(request.Cards)] = ["At least one card is required."];
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void ValidatePlaceRequest(PlaceCardRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        var hasBefore = !string.IsNullOrWhiteSpace(request.Before);
        var hasAfter = !string.IsNullOrWhiteSpace(request.After);
        var hasPlacement = request.Placement is not null;
        if (hasPlacement)
        {
            if (hasBefore || hasAfter)
            {
                errors[nameof(request.Placement)] =
                    ["Placement cannot be combined with Before or After."];
            }
        }
        else if (!hasBefore && !hasAfter)
        {
            errors[nameof(request.Placement)] =
                ["Exactly one of Before, After, or Placement is required (Before and After may be sent together)."];
        }

        RequireWithinLimit(errors, nameof(request.Reason), request.Reason?.Trim(), MaxReasonLength);
        RequireWithinLimit(errors, nameof(request.EditedBy), request.EditedBy?.Trim(), MaxActorLength);
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private async Task<Card?> ResolvePlacementNeighbourAsync(
        string? raw,
        string field,
        Card moved,
        List<Card> columnCards,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        Guid neighbourId;
        try
        {
            neighbourId = await ResolveCardIdAsync(
                raw,
                new CardScopeContext(moved.BoardId, null, null, null),
                ct);
        }
        catch (NotFoundException ex)
        {
            throw new ValidationException(field, ex.Message);
        }

        if (neighbourId == moved.Id)
        {
            throw new ValidationException(
                field,
                $"Card '{moved.Identifier}' cannot be placed relative to itself.");
        }

        var inColumn = columnCards.Find(c => c.Id == neighbourId);
        var neighbour = inColumn
            ?? await _db.Cards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == neighbourId, ct);
        if (neighbour is null)
            throw new ValidationException(field, $"No card matches '{raw.Trim()}'.");
        if (neighbour.BoardId != moved.BoardId)
        {
            throw new ValidationException(
                field,
                $"'{raw.Trim()}' is not on the same board as {moved.Identifier}.");
        }

        if (neighbour.ArchivedAt is not null)
        {
            throw new ValidationException(
                field,
                $"Card '{neighbour.Identifier}' is archived and cannot be a placement neighbour.");
        }

        return inColumn ?? neighbour;
    }

    private static void ApplyPlacementAxes(
        Card card, CardImportance importance, CardUrgency urgency, DateTime now)
    {
        if (card.Importance != importance)
        {
            card.Importance = importance;
            card.ImportanceProvenance = CardImportanceProvenance.Human;
        }

        if (card.Urgency == urgency)
            return;

        if (urgency > CardUrgency.Normal && card.Urgency == CardUrgency.Normal)
            card.UrgentSince = now;
        else if (urgency == CardUrgency.Normal)
            card.UrgentSince = null;
        card.Urgency = urgency;
    }

    private static string PlacementFact(
        CardPlacement? placement, Card? beforeCard, Card? afterCard) =>
        placement switch
        {
            CardPlacement.Top => "top of cell",
            CardPlacement.Bottom => "bottom of cell",
            _ when beforeCard is not null => $"placed before {beforeCard.Identifier}",
            _ when afterCard is not null => $"placed after {afterCard.Identifier}",
            _ => "reordered"
        };

    private static string UnreachablePlacementMessage(Card moved, Card? neighbour, DateTime now)
    {
        var due = moved.DueAt!.Value;
        var days = (int)Math.Ceiling((due - now).TotalDays);
        var duePhrase = days <= 0
            ? "is already due"
            : days == 1
                ? "is due in 1 day"
                : $"is due in {days} days";
        if (neighbour is not null)
        {
            return $"{moved.Identifier} {duePhrase} and cannot sort below {neighbour.Identifier}; "
                + "clear or move its due date first.";
        }

        return $"{moved.Identifier} {duePhrase} and cannot sort into that cell; "
            + "clear or move its due date first.";
    }

    private static int IndexInCell(List<Card> cell, Card? beforeCard, Card? afterCard)
    {
        if (beforeCard is not null)
        {
            var beforeIndex = cell.FindIndex(c => c.Id == beforeCard.Id);
            if (beforeIndex >= 0)
                return beforeIndex;
        }

        if (afterCard is not null)
        {
            var afterIndex = cell.FindIndex(c => c.Id == afterCard.Id);
            if (afterIndex >= 0)
                return afterIndex + 1;
        }

        return cell.Count;
    }

    private static void ValidateSpawnRequest(SpawnCardRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.Cols <= 0)
            errors[nameof(request.Cols)] = ["Terminal cols must be positive."];
        if (request.Rows <= 0)
            errors[nameof(request.Rows)] = ["Terminal rows must be positive."];
        if (errors.Count > 0)
            throw new ValidationException(errors);

        AgentLaunchEnv.ValidateOverride(request.LaunchEnvOverride, "launchEnvOverride");
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;
}

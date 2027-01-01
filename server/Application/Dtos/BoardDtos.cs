using System.Text.Json.Serialization;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

public sealed record BoardSummaryDto(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    string Name,
    string Description,
    TrackerKind TrackerKind,
    int MaxConcurrentSessions,
    int CardCount,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? ArchivedAt = null,
    string? ArchivedReason = null,
    string? ArchivedBy = null)
{
    public bool SyncCardFiles { get; init; }
}

public sealed record BoardDetailDto(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    string Name,
    string Description,
    TrackerKind TrackerKind,
    int MaxConcurrentSessions,
    IReadOnlyList<BoardColumnDto> Columns,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? ArchivedAt = null,
    string? ArchivedReason = null,
    string? ArchivedBy = null)
{
    public bool SyncCardFiles { get; init; }
    public Guid? PipelineDefinitionId { get; init; }
    public PipelineResolutionDto? Pipeline { get; init; }
}

public sealed record BoardColumnDto(
    Guid Id,
    string StateKey,
    string Name,
    int ColumnOrder,
    CardStatus CardStatus,
    bool IsActive,
    bool IsTerminal,
    int? MaxConcurrentSessions,
    IReadOnlyList<CardDto> Cards)
{
    /// <summary>
    /// The summary view's count of the column's cards, including those it did not send (a terminal column sends its newest
    /// <c>Cards:SummaryTerminalCards</c>). Null, and omitted, on every other route: there <see cref="Cards"/> is the whole column.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CardCount { get; init; }

    /// <summary>
    /// CARD-2931: summary view only, on a terminal column with cards left out: the cursor after its last sent card, the
    /// <c>before</c> of the first "Show older" page.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OlderBefore { get; init; }

    /// <summary>
    /// CARD-2931 review round 2: with <see cref="OlderBefore"/>, the column's membership version in the summary's snapshot.
    /// A "Show older" page answers with its own <see cref="BoardColumnCardsDto.Version"/>; a page under another version was
    /// read against a different column than the one shown and is not merged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OlderVersion { get; init; }
}

/// <summary>
/// A page of one column's cards, newest first, in the summary projection. <c>Next</c> is the cursor after its last card, the
/// next page's <c>before</c>, null exactly when no older card is left; <c>PageSize</c> is the size the server used;
/// <c>Total</c> and <c>Version</c> are the column's count and membership version, read in the same snapshot as the cards.
/// </summary>
public sealed record BoardColumnCardsDto(IReadOnlyList<CardDto> Cards, int Total, string? Next, int PageSize, string Version);

public sealed record CardDto(
    Guid Id,
    Guid BoardId,
    Guid BoardColumnId,
    Guid? OwnerSessionId,
    Guid? CurrentWorktreeId,
    Guid? AssignedAgentId,
    string? AssignedAgentName,
    int? AgentQueuePosition,
    Guid? ActiveWorkflowRunId,
    CardWorkflowRunStatus? WorkflowRunStatus,
    string? CurrentWorkflowStageName,
    string Identifier,
    string Title,
    string Description,
    CardImportance Importance,
    CardImportanceProvenance ImportanceProvenance,
    CardUrgency Urgency,
    DateTime? DueAt,
    DateTime? UrgentSince,
    CardUrgency EffectiveUrgency,
    CardQuadrant Quadrant,
    int Rank,
    int? Position,
    IReadOnlyList<string> Labels,
    CardStatus Status,
    Guid ConcurrencyToken,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    string? TerminalReason,
    IReadOnlyList<AgentSessionSummaryDto> Sessions,
    // How many revisions this card has, so a UI can show an "edited" affordance without a second
    // query. Non-zero on any card that has ever moved — moves are revisions too.
    int RevisionCount = 0,
    DateTime? ArchivedAt = null,
    string? ArchivedReason = null,
    string? ArchivedBy = null,
    DateTime? AutoDispatchHeldAt = null,
    ExternalIssueDto? ExternalIssue = null,
    // CARD-0350: optional human-authored short label. Null/omitted means the card has none.
    string? Alias = null,
    // Full card routes predate summary views. Omitting false preserves that wire contract byte for
    // byte; summary consumers deserialize an omitted value as false.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasMore = false)
{
    public CardFileVisibility CardFileVisibility { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? EstimateDays { get; init; }
    public bool HasPrivateNotes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardFileCardStatusDto? CardFileStatus { get; init; }

    /// <summary>GitHub #235: the person who owns the card (code-host login); null for cards created before #235.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerLogin { get; init; }

    /// <summary>GitHub #235: the person who created the card; null for cards created before #235.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedByLogin { get; init; }

    /// <summary>CARD-0544 D-1. Per-role permission to request Interim; FullOnly unless explicitly edited.</summary>
    public CardVerificationPolicy CodeVerificationPolicy { get; init; }
    public CardVerificationPolicy ReviewVerificationPolicy { get; init; }

    /// <summary>CARD-0710. Default task platform. Any unless edited.</summary>
    public RequiredPlatform RequiredPlatform { get; init; } = RequiredPlatform.Any;

    /// <summary>
    /// CARD-0100 / CARD-1255. Blockers that are not resolved; omitted at zero. Filled by card, board and list
    /// routes (CardRelationshipApiTests.Card_and_list_views_carry_open_blocker_count_and_blockers_excluding_resolved;
    /// CardRelationshipApiTests.Board_views_return_blockers_using_live_resolution_state;
    /// CardRelationshipApiTests.Board_without_relationships_omits_blocker_fields;
    /// CardRelationshipApiTests.Board_loads_all_blocker_summaries_in_one_query).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int OpenBlockerCount { get; init; }

    /// <summary>
    /// CARD-0100. The BlockedBy rows, resolved ones included; null (omitted) when the card has none
    /// (CardRelationshipApiTests.Card_and_list_views_carry_open_blocker_count_and_blockers_excluding_resolved).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CardBlockerSummaryDto>? Blockers { get; init; }
}

/// <summary>CARD-0100 / CARD-1255. One blocker of a card, as the board, list and card routes carry it.</summary>
public sealed record CardBlockerSummaryDto(string Identifier, CardStatus Status, bool Resolved);

/// <summary>
/// CARD-0100. One relationship row seen from the requested card: <c>Related*</c> describes the OTHER
/// card (the blocker in <c>blockedBy</c>, the blocked card in <c>blocks</c>). <c>Resolved</c> is
/// computed on the blocker end.
/// </summary>
public sealed record CardRelationshipDto(
    Guid Id,
    CardRelationshipKind Kind,
    Guid CardId,
    Guid RelatedCardId,
    string RelatedIdentifier,
    string RelatedTitle,
    Guid RelatedBoardId,
    CardStatus RelatedStatus,
    DateTime? RelatedArchivedAt,
    bool Resolved,
    string? Reason,
    string? CreatedBy,
    DateTime CreatedAt)
{
    /// <summary>Set only on the 201 of an add: the blocked card's rotated token.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CardConcurrencyToken { get; init; }
}

public sealed record CardRelationshipsDto(
    IReadOnlyList<CardRelationshipDto> BlockedBy,
    IReadOnlyList<CardRelationshipDto> Blocks);

/// <summary>
/// CARD-0100. <c>Kind</c> binds as a string and is checked against the known names, so an unknown
/// kind is a 422, not a body-bind 400. <c>RelatedCard</c> is a guid or identifier;
/// <c>RelatedBoardId</c> fences its resolution.
/// </summary>
public sealed record AddCardRelationshipRequest(
    Guid ConcurrencyToken,
    string? RelatedCard,
    string? Kind,
    Guid? RelatedBoardId = null,
    string? Reason = null,
    string? CreatedBy = null);

public sealed record RemoveCardRelationshipRequest(
    Guid ConcurrencyToken,
    string? Reason = null,
    string? RemovedBy = null);

public sealed record CardListDto(IReadOnlyList<CardDto> Cards, bool Truncated, string? NextPageToken = null);

public sealed record CardSearchDto(IReadOnlyList<CardDto> Cards, long Total, bool Truncated, string? NextPageToken);

public sealed record ExternalIssueDto(
    TrackerKind TrackerKind,
    string Key,
    string Url,
    string? Author = null,
    bool? AuthorIsOperator = null,
    bool NeedsHumanReview = false);

public sealed record AgentSessionSummaryDto(
    Guid Id,
    string DefinitionName,
    AgentKind AgentKind,
    SessionStatus Status,
    string Cwd,
    DateTime CreatedAt,
    DateTime StartedAt,
    DateTime LastSeenAt,
    DateTime? EndedAt,
    int? ExitCode,
    string? FailureReason,
    Guid? TuiProfileRevisionId = null,
    string? EffectiveModelId = null,
    // Newest-usage-row fullness (tokens / ceiling). Null = unknown: no usage yet, or a
    // CompactBoundary / /clear landed after the last usage-bearing row (CARD-0082). Computed
    // on read; never persisted.
    double? ContextFullness = null,
    // Why ContextFullness is a number or null (CARD-0178). Additive; older servers omit it.
    ContextFullnessState? ContextFullnessState = null,
    // CARD-0180 S4 / CARD-0190: "bound" | "unbound" | "awaiting-input" when the runner
    // answered; null = unknown (older runner / unreachable / no tailer).
    string? TranscriptBinding = null,
    // CARD-0163: Herdr's screen-derived status, overlaid from the runner. Null means no Herdr
    // session or an older/unreachable runner; it is intentionally not guessed from transcript state.
    string? HerdrAgentStatus = null,
    DateTime? HerdrAgentStatusSinceUtc = null,
    // CARD-0213: HerdrPaneOrigins mirrored from the runner sidecar. Null for pty / older runners.
    string? HerdrOrigin = null,
    // CARD-0316: who ended the session. Additive; older clients omit it. Unknown on a row
    // closed after this card ships is a bug to file, not a state.
    SessionTerminationSource? TerminationSource = null,
    int? ExitSignal = null,
    Antiphon.SessionRunner.Contracts.ProcessStopIntentDto? ExitStopIntent = null);

public sealed record CreateBoardRequest(
    Guid ProjectId,
    string Name,
    string? Description = null,
    int MaxConcurrentSessions = 1,
    bool? SyncCardFiles = null);

/// <summary>
/// Archive is what "delete" means for a board: the row stays, so cards and agents never dangle.
/// Boards have no concurrency token (unlike cards); the reason is the whole request.
/// </summary>
public sealed record ArchiveBoardRequest(string Reason, string? ArchivedBy = null);

/// <summary>Undoing a board archive — same reason contract; mistakes need correcting too.</summary>
public sealed record UnarchiveBoardRequest(string Reason, string? UnarchivedBy = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateCardRequest(
    Guid? BoardColumnId,
    string Title,
    string? Description = null,
    CardImportance? Importance = null,
    CardUrgency Urgency = CardUrgency.Normal,
    DateTime? DueAt = null,
    IReadOnlyList<string>? Labels = null,
    string? Alias = null,
    string? PrivateNotes = null,
    [property: JsonConverter(typeof(CardFileVisibilityConverter))] CardFileVisibility? CardFileVisibility = null,
    RequiredPlatform? RequiredPlatform = null,
    decimal? EstimateDays = null,
    string? OwnerLogin = null);

/// <summary>GitHub #235: <c>PUT /api/cards/{id}/owner</c>; null or blank clears the owner.</summary>
public sealed record SetCardOwnerRequest(string? OwnerLogin);

/// <param name="Reason">
/// Why this card is moving. Optional, and deliberately NOT named for the close case: "no longer
/// wanted" and "fixed as part of CARD-nnnn" are what motivated it, but "moved back because the
/// spec changed" or "started early to unblock CARD-nnnn" are the same kind of fact, and a field
/// named for one use is how a second one ends up as a second field.
///
/// <para>It PERSISTS on every move, as the reason on the card's <c>Move</c> revision. A move into
/// a terminal column additionally becomes <c>Card.TerminalReason</c>, the cheap-to-read summary.
/// (Until CARD-0019 there was no per-card history and a non-terminal move's reason was accepted
/// and then dropped.)</para>
/// </param>
/// <param name="Spawn">
/// Whether a move into an ACTIVE column may start an agent session on the card. Defaults to FALSE,
/// which is a behaviour change: the move used to spawn unconditionally and say nothing about it,
/// so a scripted PATCH that only meant to file a card where it belongs would start work and the
/// caller would find out later, or never. The measured accidents were all scripted moves; the UI,
/// which asks first and warns in the dialog, passes true.
/// </param>
/// <param name="MovedBy">
/// GitHub #376: the mover's own name, for an agent or a script. Recorded as self-reported, and ignored when the
/// caller is signed in: the history then names the signed-in person.
/// </param>
public sealed record MoveCardRequest(
    Guid BoardColumnId, Guid ConcurrencyToken, string? Reason = null, bool Spawn = false, string? MovedBy = null);

/// <summary>
/// What a move DID, not just what the card looks like afterwards.
/// </summary>
/// <param name="SpawnedSessionId">
/// The session this move started, or null. Previously <c>MoveAsync</c> called <c>SpawnAsync</c> and
/// threw the <c>SpawnCardResult</c> away, so the one caller who most needed to know a session had
/// been launched — a script — had no way to learn it.
/// </param>
/// <param name="SpawnSuppressed">
/// True when the target column was active and unowned and <c>Spawn</c> was false: the card moved
/// into a column where work happens and NO work started. Saying so is the point — the alternative
/// is a caller discovering a card sitting in In Progress with nobody on it, days later.
/// </param>
/// <summary>
/// Short ids of bound tasks a terminal move settled or left running (CARD-0738).
/// Omitted when the move settled nothing, so an unaffected move's JSON is unchanged.
/// </summary>
public sealed record CardTaskSettlementDto(
    IReadOnlyList<string> Canceled,
    IReadOnlyList<string> LeftOpen,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, string>? CancelFailures = null);

public sealed record MoveCardResult(
    CardDto Card,
    Guid? SpawnedSessionId,
    bool SpawnSuppressed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    TrackerCardStatePushResult? TrackerPush = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CardTaskSettlementDto? TaskSettlement = null);

/// <summary>
/// CARD-0347: what a reopen DID, including the optional tracker push on a linked card.
/// <see cref="TrackerPush"/> is omitted when the card has no external issue, so an unlinked
/// reopen's JSON is the card nested under <c>card</c> with no extra property.
/// </summary>
public sealed record ReopenCardResult(
    CardDto Card,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    TrackerCardStatePushResult? TrackerPush = null);

/// <summary>
/// A correction to a card's text. Deliberately not an overload of <c>PATCH /cards/{id}</c>, which
/// is move-only: mixing "move" and "rewrite" into one verb invites partial-intent bugs.
/// </summary>
/// <param name="Reason">
/// REQUIRED. A correction that does not say why is how a record silently rots — the whole point of
/// the endpoint is that the surface can change without the history being lost.
/// </param>
/// <param name="Title">Null means unchanged. Same for every other content field.</param>
/// <param name="EditedBy">
/// Self-reported author (agent name, "operator"): free text, ignored when the caller is signed in.
/// </param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateCardContentRequest(
    Guid ConcurrencyToken,
    string Reason,
    string? Title = null,
    string? Description = null,
    CardImportance? Importance = null,
    CardUrgency? Urgency = null,
    DateTime? DueAt = null,
    bool ClearDueAt = false,
    IReadOnlyList<string>? Labels = null,
    string? EditedBy = null,
    CardImportanceProvenance? ImportanceProvenance = null,
    string? Alias = null,
    string? PrivateNotes = null,
    [property: JsonConverter(typeof(CardFileVisibilityConverter))] CardFileVisibility? CardFileVisibility = null,
    // CARD-0544 D-1. Omitted preserves the stored value; unknown values are 422.
    [property: JsonConverter(typeof(CardVerificationPolicyConverter))] CardVerificationPolicy? CodeVerificationPolicy = null,
    [property: JsonConverter(typeof(CardVerificationPolicyConverter))] CardVerificationPolicy? ReviewVerificationPolicy = null,
    /// <summary>CARD-0710. Omitted preserves the stored default. Explicit Any resets it.</summary>
    RequiredPlatform? RequiredPlatform = null,
    decimal? EstimateDays = null,
    bool ClearEstimate = false);

/// <summary>
/// Relative placement of one card inside its board column (CARD-0098). Absolute positions never
/// cross the wire: <see cref="Before"/> / <see cref="After"/> name a neighbour, or
/// <see cref="Placement"/> is the top or bottom of the card's current rank cell.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PlaceCardRequest(
    Guid ConcurrencyToken,
    string? Before = null,
    string? After = null,
    CardPlacement? Placement = null,
    CardImportance? Importance = null,
    CardUrgency? Urgency = null,
    string? Reason = null,
    string? EditedBy = null);

/// <summary>
/// Bulk order for a board (CARD-0098). Listed cards come first in each rank cell, in list order;
/// unlisted cards keep their existing relative order. <see cref="Reason"/> is required.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReorderBoardCardsRequest(
    IReadOnlyList<ReorderBoardCardEntry> Cards,
    string Reason,
    string? EditedBy = null,
    bool OverrideHumanRatings = false);

public sealed record ReorderBoardCardEntry(
    string Id,
    CardImportance? Importance = null,
    CardUrgency? Urgency = null);

public sealed record ReorderBoardCardsResult(
    IReadOnlyList<CardDto> Cards,
    IReadOnlyList<SkippedHumanRatedDto> SkippedHumanRated);

public sealed record SkippedHumanRatedDto(Guid Id, string Identifier, CardImportance Importance);

/// <summary>
/// Archive is what "delete" means for a card: the row stays, so references to its identifier never
/// dangle and the identifier allocator never hands the number out again.
/// </summary>
public sealed record ArchiveCardRequest(
    Guid ConcurrencyToken, string Reason, string? ArchivedBy = null);

/// <summary>Undoing an archive — same token/reason contract; mistakes need correcting too.</summary>
public sealed record UnarchiveCardRequest(
    Guid ConcurrencyToken, string Reason, string? UnarchivedBy = null);

/// <summary>
/// Undo a terminal close. Dedicated verb, not a move: <c>Done</c>/<c>Canceled</c> stay
/// unreachable via <c>PATCH /cards/{id}</c>. Reopen never spawns — want an agent afterwards,
/// <c>POST /spawn</c>.
/// </summary>
public sealed record ReopenCardRequest(
    Guid ConcurrencyToken,
    string Reason,
    Guid? BoardColumnId = null,
    string? ReopenedBy = null);

/// <summary>
/// One entry of a card's immutable history, newest first. A <c>ContentEdit</c> carries the values
/// it SUPERSEDED (so entry n plus the current card is the whole history); a <c>Move</c> carries the
/// transition and no text; a <c>Reopen</c> carries the transition AND the superseded
/// <c>TerminalReason</c>/<c>CompletedAt</c>; <c>Archive</c>/<c>Unarchive</c> carry only their reason.
/// </summary>
public sealed record CardRevisionDto(
    Guid Id,
    Guid CardId,
    int RevisionNumber,
    CardRevisionKind Kind,
    string? Title,
    string? Description,
    CardImportance? Importance,
    CardUrgency? Urgency,
    DateTime? DueAt,
    int? Position,
    IReadOnlyList<string>? Labels,
    Guid? FromColumnId,
    Guid? ToColumnId,
    CardStatus? FromStatus,
    CardStatus? ToStatus,
    string? Reason,
    string? EditedBy,
    DateTime CreatedAt,
    string? TerminalReason = null,
    DateTime? CompletedAt = null,
    string? Alias = null)
{
    /// <summary>GitHub #376: how <see cref="EditedBy"/> is known. Null on older rows: treat the name as self-reported.</summary>
    public CardActorKind? EditedByKind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? EstimateDays { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public CardFileVisibility? CardFileVisibility { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool? HasPrivateNotes { get; init; }
    /// <summary>CARD-0544. Superseded policies on a content edit; null on other kinds and older rows.</summary>
    public CardVerificationPolicy? CodeVerificationPolicy { get; init; }
    public CardVerificationPolicy? ReviewVerificationPolicy { get; init; }

    /// <summary>CARD-0710. Superseded default. Null on older revisions and non-content rows.</summary>
    public RequiredPlatform? RequiredPlatform { get; init; }

    /// <summary>CARD-0100. Relationship rows only; omitted otherwise so older kinds keep their wire shape.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RelatedCardId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RelatedCardIdentifier { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CardRelationshipKind? RelationshipKind { get; init; }
}

/// <summary>
/// What a card's text may weigh, in characters, straight from the <c>CardService</c> constants that
/// enforce it.
/// </summary>
/// <remarks>
/// The 422 side has been self-describing since CARD-0019 — an over-limit value comes back naming
/// both the limit and the actual length. What was missing is asking BEFORE composing: a caller
/// assembling a 20 KB description from a file has no way to find out that it will not fit except by
/// sending it. Every field here is the constant itself, so the endpoint cannot drift from the
/// enforcement; a test asserts that equality rather than the numbers.
/// </remarks>
public sealed record CardLimitsDto(
    int MaxTitleLength,
    int MaxDescriptionLength,
    int MaxReasonLength,
    int MaxActorLength,
    IReadOnlyList<string> ImportanceValues,
    IReadOnlyList<string> UrgencyValues,
    int MaxAliasLength,
    int MaxAliasWords)
{
    public int MaxPrivateNotesLength { get; init; } = 20_000;
    public string[] CardFileVisibilityValues { get; init; } = ["Inherit", "Private", "Public"];
}

public sealed record SpawnCardRequest(
    string? DefinitionName = null,
    int Cols = 120,
    int Rows = 30,
    string? Prompt = null,
    Guid? ConcurrencyToken = null,
    // When set, the launched agent is renamed to this and put into remote-control mode
    // (via /rename + /remote-control) before the work prompt is sent.
    string? RemoteControlName = null,
    /// <summary>
    /// Overlay on this spawn only (CARD-0106). Same contract as
    /// <c>StartAgentRequest.LaunchEnvOverride</c>: ephemeral, ANTIPHON_* refused 422,
    /// no cascade to child tasks.
    /// </summary>
    IReadOnlyDictionary<string, string>? LaunchEnvOverride = null);

public sealed record SpawnCardResult(Guid CardId, Guid SessionId);

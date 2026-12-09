using System.Text.Json.Nodes;
using Antiphon.Server.Application.Core;

namespace Antiphon.Server.Application.Dtos;

// GitHub #182: grilling questionnaires on cards (docs/features/016-card-grill/design.md).

/// <summary>
/// Start a grill on a card. <see cref="Patch"/> is an optional first patch (round 1, as SKILL.md's Start step 2); without one,
/// the card's agent is asked to draft round 1 from the card (send #1, action <c>draft</c>). <see cref="People"/> limits who may
/// open and answer it (empty: anyone signed in); the owner (default: the starter) and <see cref="Decider"/> settle disagreements.
/// </summary>
public sealed record StartCardGrillRequest(
    string Topic,
    string? Intent = null,
    string? Doc = null,
    IReadOnlyList<string>? People = null,
    string? Decider = null,
    string? Owner = null,
    JsonObject? Patch = null);

public sealed record CardGrillStartedDto(
    Guid SessionId,
    Guid CardId,
    string CardIdentifier,
    string PageUrl,
    string StatusUrl,
    bool AgentNotified,
    GrillPatchSummary Summary);

/// <summary>One answer in upstream's shape, plus Antiphon's ranking and a note.</summary>
public sealed record CardGrillAnswerRequest(
    string Question,
    string? Kind = null,
    string? Option = null,
    IReadOnlyList<string>? Options = null,
    string? Text = null,
    IReadOnlyList<string>? Ranking = null,
    string? Note = null);

public sealed record CardGrillSettleRequest(
    string? Kind = null,
    string? Option = null,
    IReadOnlyList<string>? Options = null,
    string? Text = null,
    IReadOnlyList<string>? Ranking = null,
    string? Reason = null);

public sealed record CardGrillThreadRequest(string Text, bool AskAgent = true);

/// <summary>A follow-up question a person adds (Wanted 4); the agent adds its own through a patch.</summary>
public sealed record CardGrillQuestionRequest(
    string Title,
    string? Body = null,
    IReadOnlyList<string>? Options = null,
    bool? Multi = null,
    string? FollowUpTo = null,
    JsonNode? ShowIf = null);

public sealed record CardGrillOptionRequest(string Text);

public sealed record CardGrillSendResultDto(bool Ok, int Seq, bool Delivered);

public sealed record CardGrillSummaryDto(
    Guid Id,
    Guid CardId,
    string Topic,
    string Owner,
    string? Decider,
    IReadOnlyList<string> People,
    int Questions,
    int Open,
    int Answered,
    int Disputed,
    int Handled,
    int LastSeq,
    int Queued,
    bool Finished,
    string UpstreamCommit,
    DateTime CreatedAt,
    string PageUrl);

public sealed record CardGrillPersonAnswerDto(string By, DateTime At, JsonObject Answer, string Label, string? Note, string Kind);

public sealed record CardGrillThreadMessageDto(string Who, string? By, string Text, string? At);

public sealed record CardGrillQuestionDto(
    string Id,
    string Title,
    string Status,
    double Round,
    string? Kind,
    JsonObject? Decision,
    string? DecisionLabel,
    string? SettledBy,
    bool Disputed,
    string? Removed,
    JsonNode? ShowIf,
    JsonNode? SkipIf,
    IReadOnlyList<CardGrillPersonAnswerDto> Answers,
    IReadOnlyList<CardGrillPersonAnswerDto> History,
    IReadOnlyList<CardGrillThreadMessageDto> Thread);

public sealed record CardGrillEventDto(int Seq, string By, DateTime At, bool Delivered, JsonNode? Line);

public sealed record CardGrillStatusDto(
    CardGrillSummaryDto Session,
    bool AgentAttached,
    JsonObject State,
    IReadOnlyList<CardGrillQuestionDto> Questions,
    IReadOnlyList<CardGrillEventDto> Events,
    IReadOnlyList<CardAgentPageDto> Pages,
    IReadOnlyList<CardChangeProposalDto> Proposals,
    string SkillUrl);

public sealed record CardAgentPageRequest(string Name, string Kind, string Content, string? Title = null, Guid? SessionId = null);

public sealed record CardAgentPageDto(
    string Name,
    int Version,
    string Kind,
    string? Title,
    Guid? SessionId,
    string CreatedBy,
    DateTime CreatedAt,
    string Url,
    IReadOnlyList<int> Versions);

/// <summary>What the sandboxed page's bridge relays: an answer, a thread post or a request for more information.</summary>
public sealed record CardAgentPageBridgeRequest(string Type, int? Version = null, string? Question = null, string? Text = null, JsonObject? Answer = null);

public sealed record CardAgentPageBridgeResultDto(bool Ok, bool Delivered, int? Seq);

public sealed record CardChangeProposalRequest(
    string Description,
    string? Title = null,
    string? Reason = null,
    string? Checkpoint = null,
    Guid? SessionId = null,
    string? DesignDoc = null,
    bool? Final = null,
    Guid? Revises = null);

public sealed record CardChangeProposalDecisionRequest(string? Description = null, string? Reason = null);

public sealed record CardChangeProposalDto(
    Guid Id,
    Guid CardId,
    Guid? SessionId,
    string Status,
    string Checkpoint,
    string? ProposedTitle,
    string BaseDescription,
    string ProposedDescription,
    string Diff,
    int Added,
    int Removed,
    bool Stale,
    string? Reason,
    string? DesignDoc,
    string ProposedBy,
    DateTime CreatedAt,
    string? ResolvedBy,
    DateTime? ResolvedAt,
    string? ResolutionNote,
    int? RevisionNumber);

public sealed record CardDecisionDto(
    Guid SessionId,
    string Topic,
    string QuestionId,
    string Title,
    string Answer,
    string? Reason,
    string? DecidedBy,
    bool Durable);

/// <summary>The card's Decisions section: every settled question of its grills, with its answer and reasons.</summary>
public sealed record CardDecisionsDto(string Markdown, IReadOnlyList<CardDecisionDto> Items);

public sealed record InboxItemDto(
    Guid Id,
    string Kind,
    string Title,
    string? Body,
    string? Link,
    Guid? CardId,
    Guid? SourceId,
    DateTime CreatedAt,
    DateTime? ReadAt);

/// <summary>
/// The upstream skill as the watcher last saw it: the pin, the tip, what changed (page, skill, schema, tests) and the proposed
/// pin bump (the new pin.json and the files to refresh), with the steps to take it.
/// </summary>
public sealed record CardGrillUpstreamDto(
    string Name,
    string Repo,
    string Ref,
    string PinnedCommit,
    string State,
    string? UpstreamSha,
    int AheadBy,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Changed,
    IReadOnlyList<string> VendoredChanged,
    string? ProposedPin,
    IReadOnlyList<string> Steps,
    string? Detail,
    IReadOnlyList<string> KnownSendActions,
    IReadOnlyList<string> KnownStateKeys)
{
    /// <summary>The upstream diff under the watched path, as the source watcher keeps it.</summary>
    public string? Diff { get; init; }
}

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #182: one grill-with-ui interview on a card. <see cref="StateJson"/> is upstream's state.json, unchanged in shape and
/// written only through the patch rules (GrillPatch). Everything multi-person lives beside it: the people asked, the owner and
/// decider who settle disagreements, the per-person answers (<see cref="CardGrillAnswer"/>) and the sends
/// (<see cref="CardGrillEvent"/>, upstream's events.jsonl).
/// </summary>
public sealed class CardGrillSession
{
    public Guid Id { get; set; }

    public Guid CardId { get; set; }

    public string Topic { get; set; } = "";

    /// <summary>Upstream's state.json (jsonb).</summary>
    public string StateJson { get; set; } = "{}";

    /// <summary>Bumped on every write; a write that finds another version retries (optimistic concurrency).</summary>
    public int Version { get; set; }

    /// <summary>The seq of the last send (upstream's events.jsonl line count).</summary>
    public int LastSeq { get; set; }

    /// <summary>Who owns the grill (settles disagreements and accepts proposed card changes): the starter unless named.</summary>
    public string Owner { get; set; } = "";

    /// <summary>A named decider who may also settle; null for the owner alone.</summary>
    public string? Decider { get; set; }

    /// <summary>The people asked (logins, jsonb array). Empty: anyone signed in may answer.</summary>
    public string PeopleJson { get; set; } = "[]";

    /// <summary>Per person, the skipped questions they reopened (jsonb object: login to question ids).</summary>
    public string ReopenedJson { get; set; } = "{}";

    /// <summary>The checkpoints (settled-question counts) already announced to the agent (jsonb array).</summary>
    public string FiredCheckpointsJson { get; set; } = "[]";

    /// <summary>The grill-with-ui commit the session started on (pin.json).</summary>
    public string UpstreamCommit { get; set; } = "";

    public string CreatedBy { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// GitHub #182: one Send from the page (or an answer, thread post or bridge message through the API), upstream's events.jsonl
/// line. Delivered to the card's agent session through Antiphon's message queue; while no agent is attached it waits here
/// (<see cref="DeliveredAt"/> null) and is replayed when one is.
/// </summary>
public sealed class CardGrillEvent
{
    public Guid Id { get; set; }

    public Guid SessionId { get; set; }

    public int Seq { get; set; }

    /// <summary>Who sent it (the signed-in login).</summary>
    public string By { get; set; } = "";

    /// <summary>The send line exactly as the agent reads it (<c>{"type":"send","seq",...,"actions":[...]}</c>, kept as text).</summary>
    public string LineJson { get; set; } = "{}";

    public DateTime At { get; set; }

    public DateTime? DeliveredAt { get; set; }

    /// <summary>The agent session it was delivered to.</summary>
    public Guid? DeliveredTo { get; set; }
}

/// <summary>
/// GitHub #182, Wanted 3: one person's answer to one question, or a settlement by the owner or decider. Append-only, so the
/// answer history is kept; a person's current answer is their newest row.
/// </summary>
public sealed class CardGrillAnswer
{
    public const string AnswerKind = "answer";
    public const string SettleKind = "settle";

    public Guid Id { get; set; }

    public Guid SessionId { get; set; }

    public string QuestionId { get; set; } = "";

    public string By { get; set; } = "";

    /// <summary><see cref="AnswerKind"/> or <see cref="SettleKind"/>.</summary>
    public string Kind { get; set; } = AnswerKind;

    /// <summary>The answer in upstream's shape (<c>{"kind":"accept|option|text","option","options","text"}</c>, jsonb).</summary>
    public string AnswerJson { get; set; } = "{}";

    public string? Note { get; set; }

    public DateTime At { get; set; }
}

/// <summary>
/// GitHub #182, Wanted 7: one version of a page an agent handed back for a card (a question schema, markdown or HTML), hosted
/// by Antiphon behind sign-in and served sandboxed. Versions of one <see cref="Name"/> count up from 1.
/// </summary>
public sealed class CardAgentPage
{
    public Guid Id { get; set; }

    public Guid CardId { get; set; }

    /// <summary>The grill session the page belongs to (its visual, or a questionnaire for it); null for a page of its own.</summary>
    public Guid? SessionId { get; set; }

    public string Name { get; set; } = "";

    public int Version { get; set; }

    /// <summary><c>schema</c>, <c>markdown</c> or <c>html</c>.</summary>
    public string Kind { get; set; } = "";

    public string? Title { get; set; }

    public string Content { get; set; } = "";

    public string CreatedBy { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// GitHub #182, Wanted 6: a change to the card's description (requirements and plan) an agent proposed from a grill, midway or
/// at the end, as a diff against the text it read. The owner accepts it (as is or edited), which saves a card revision, or
/// rejects it.
/// </summary>
public sealed class CardChangeProposal
{
    public const string Proposed = "proposed";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";

    /// <summary>#182 follow-up: replaced by the agent's revised proposal on the same review question (kept in the history).</summary>
    public const string Superseded = "superseded";

    public Guid Id { get; set; }

    public Guid CardId { get; set; }

    public Guid? SessionId { get; set; }

    public string Status { get; set; } = Proposed;

    /// <summary><c>midway</c>, <c>checkpoint</c>, <c>requested</c> or <c>final</c>.</summary>
    public string Checkpoint { get; set; } = "midway";

    public string? ProposedTitle { get; set; }

    public string BaseDescription { get; set; } = "";

    public string ProposedDescription { get; set; } = "";

    public string Diff { get; set; } = "";

    public string? Reason { get; set; }

    /// <summary>Finish's design doc (upstream SKILL.md Finish), when the proposal came from it.</summary>
    public string? DesignDoc { get; set; }

    public string ProposedBy { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public string? ResolvedBy { get; set; }

    public DateTime? ResolvedAt { get; set; }

    public string? ResolutionNote { get; set; }

    /// <summary>The card revision the accepted change was saved as.</summary>
    public int? RevisionNumber { get; set; }
}

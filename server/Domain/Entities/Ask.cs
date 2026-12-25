using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #183: one request for a person's input or decision about one subject (a review gate, a card's grill questions, an
/// agent's question), docs/features/015-actionable-asks/design.md. Producers create it through <c>IAskService</c> and never
/// talk to channels. <see cref="Version"/> bumps on every change (a concurrency token), so channels can edit in place and a
/// second answer loses the race. An ask is answered once.
/// </summary>
public sealed class Ask
{
    public Guid Id { get; set; }

    public int Version { get; set; } = 1;

    /// <summary>The kind, which names its actions catalogue: <c>review-gate</c>, <c>card-question</c>, <c>agent-question</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>What the ask is about: <c>review-gate</c>, <c>card-grill</c>, <c>agent-session</c>.</summary>
    public string SubjectKind { get; set; } = "";

    /// <summary>The subject's id as text (a gate id, a grill session id).</summary>
    public string SubjectId { get; set; } = "";

    /// <summary>Where the subject is shown (the run page, the grill page).</summary>
    public string? SubjectLink { get; set; }

    public string Title { get; set; } = "";

    /// <summary>Markdown: the context needed to decide.</summary>
    public string Body { get; set; } = "";

    /// <summary>The actions offered, as JSON (<c>AskActionDto[]</c>), from the kind's catalogue.</summary>
    public string ActionsJson { get; set; } = "[]";

    /// <summary>Whether free text goes to an agent (<c>/explain</c> always does).</summary>
    public bool AllowsPrompt { get; set; }

    public AskState State { get; set; } = AskState.Open;

    public string? AnsweredBy { get; set; }

    public DateTime? AnsweredAt { get; set; }

    /// <summary>The action that answered it (<c>accept</c>, <c>reject</c>, <c>q1:A</c>, ...).</summary>
    public string? AnswerActionId { get; set; }

    /// <summary>The reason or text given with the answer.</summary>
    public string? AnswerText { get; set; }

    public DateTime? ExpiresAt { get; set; }

    /// <summary>What happens when nobody answers: <c>remind</c>, <c>widen</c>, <c>default:&lt;actionId&gt;</c> or <c>none</c>.</summary>
    public string Escalation { get; set; } = "remind";

    /// <summary>When the recipients were widened (the grill's Q7: gates and agent questions after 24h); it runs once.</summary>
    public DateTime? EscalatedAt { get; set; }

    /// <summary>GitHub #183 grill Q7: when the one reminder went out (gates and agent questions after 4h; the rest once).</summary>
    public DateTime? RemindedAt { get; set; }

    /// <summary>GitHub #183 grill Q7: when the sweep next looks at the ask (the next reminder, widening or expiry).</summary>
    public DateTime? NextDueAt { get; set; }

    /// <summary>A <c>/defer</c>: the ask comes back (with a reminder) at this time.</summary>
    public DateTime? DeferredUntil { get; set; }

    /// <summary>Why it was closed when it was not answered here (decided elsewhere, superseded, expired).</summary>
    public string? ClosedReason { get; set; }

    /// <summary>One ask per producer request: <c>review-gate:&lt;gateId&gt;</c>, <c>card-question:&lt;session&gt;:&lt;round&gt;:&lt;login&gt;</c>. Unique.</summary>
    public string DedupeKey { get; set; } = "";

    /// <summary>Subject data the kind's handler needs, as JSON (the run and gate, the card and grill session, the reply session).</summary>
    public string DataJson { get; set; } = "{}";

    public string CreatedBy { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public List<AskRecipient> Recipients { get; set; } = [];

    public List<AskThreadEntry> Thread { get; set; } = [];
}

/// <summary>GitHub #183: a person an ask is sent to, with why they were chosen.</summary>
public sealed class AskRecipient
{
    public Guid Id { get; set; }

    public Guid AskId { get; set; }

    public string Login { get; set; } = "";

    public string Reason { get; set; } = "";

    public DateTime AddedAt { get; set; }
}

/// <summary>
/// GitHub #183: one line of an ask's thread: an action, a refusal, a prompt, an agent's reply, a reminder. A prompt waits for its
/// agent while <see cref="Pending"/>.
/// </summary>
public sealed class AskThreadEntry
{
    public Guid Id { get; set; }

    public Guid AskId { get; set; }

    public int Seq { get; set; }

    public DateTime At { get; set; }

    public string Author { get; set; } = "";

    /// <summary>Where it came from: <c>inbox</c>, <c>api</c>, <c>cli</c>, <c>agent</c>, <c>antiphon</c>.</summary>
    public string Channel { get; set; } = "";

    /// <summary><c>action</c>, <c>refusal</c>, <c>prompt</c>, <c>reply</c>, <c>note</c>.</summary>
    public string Kind { get; set; } = "";

    public string Text { get; set; } = "";

    public string? ActionId { get; set; }

    /// <summary>A prompt not yet handed to (or answered by) its agent.</summary>
    public bool Pending { get; set; }
}

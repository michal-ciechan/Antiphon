using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #237: the flow a change follows (docs/features/017-team-home/design.md D5, D16), one row per change: a PR
/// (<see cref="Repo"/> + <see cref="PrNumber"/>) or a card with no PR yet (<see cref="CardId"/>). <see cref="DefinitionJson"/> pins the
/// flow revision the change started on, so later edits to the flow file do not move it; an override (label, PR command, card field)
/// re-pins to the named flow's current revision and records why. The position columns (<see cref="CurrentStage"/> and the rest) are
/// the sweep's latest strip, for the Team flow counts and Needs me.
/// </summary>
public sealed class ChangeFlow
{
    public Guid Id { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;

    /// <summary><c>owner/name</c>; empty for a card whose project names no repo.</summary>
    public string Repo { get; set; } = "";

    public int? PrNumber { get; set; }
    public Guid? CardId { get; set; }
    public string Title { get; set; } = "";
    public string? Url { get; set; }

    /// <summary>The person who owns the change: the PR's author, or the card's owner (or whoever's agent built it).</summary>
    public string? OwnerLogin { get; set; }

    public string FlowName { get; set; } = "";

    /// <summary><c>builtin</c>, <c>instance</c>, <c>org</c>, <c>team</c> or <c>repo</c>.</summary>
    public string Layer { get; set; } = "";

    public string Location { get; set; } = "";
    public string Revision { get; set; } = "";

    /// <summary>The commit the flow file was read at, when it came from a repo.</summary>
    public string? Sha { get; set; }

    /// <summary>The pinned flow as JSON (the whole definition).</summary>
    public string DefinitionJson { get; set; } = "{}";

    /// <summary><c>label</c>, <c>command</c>, <c>card</c>, <c>inherited</c>, <c>agent</c>, <c>rules</c> or <c>default</c>.</summary>
    public string Source { get; set; } = "";

    public string Reason { get; set; } = "";
    public bool Unsure { get; set; }

    /// <summary>A stored override (the PR command or the card field): the flow it names, which a later classification keeps.</summary>
    public string? OverrideFlow { get; set; }

    public string? OverrideBy { get; set; }

    /// <summary>
    /// What the stage rules read of the change, as JSON (<c>FlowFacts</c>: title, labels, branch, changed or planned paths, size),
    /// captured when it was classified or last re-read, so a strip never needs a code host call.
    /// </summary>
    public string? FactsJson { get; set; }

    /// <summary>The flow files that did not validate when the change was classified, one per line.</summary>
    public string? Problems { get; set; }

    /// <summary>The PR's state when last read: <c>open</c>, <c>closed</c> or <c>merged</c> (null for a card).</summary>
    public string? PrState { get; set; }

    /// <summary>False once the change is merged, closed or its card done; the sweep stops refreshing it.</summary>
    public bool Active { get; set; } = true;

    public string? CurrentStage { get; set; }
    public string? CurrentState { get; set; }
    public bool WaitingOnPerson { get; set; }
    public string? WaitingOn { get; set; }

    /// <summary>The architecture stage waits for a person (its require-person rule matched and nobody has decided).</summary>
    public bool ArchitecturePending { get; set; }

    public string? StripJson { get; set; }
    public DateTime? StripAt { get; set; }

    /// <summary>When the PR's labels and files were last read (a <c>flow:</c> label added later re-classifies).</summary>
    public DateTime? CheckedAt { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// GitHub #237 (D6): an architecture review on a change. A person's approval (or request for changes) pins the plan revision read
/// (<see cref="PlanRevision"/>, the plan file's commit, and <see cref="PlanContent"/>, its text then), and code review later checks
/// the code against that text. When no require-person rule matches, the agent's review (or, with no completion chain configured, the
/// rule's record) lets the change proceed.
/// </summary>
public sealed class ArchitectureReview
{
    public Guid Id { get; set; }
    public string Repo { get; set; } = "";
    public int? PrNumber { get; set; }
    public Guid? CardId { get; set; }
    public string StageId { get; set; } = "";

    /// <summary><c>person</c>, <c>agent</c> or <c>rules</c>.</summary>
    public string Reviewer { get; set; } = "";

    public string Actor { get; set; } = "";

    /// <summary><c>approved</c> or <c>changes-requested</c>.</summary>
    public string Decision { get; set; } = "";

    public bool RequirePerson { get; set; }
    public string Reason { get; set; } = "";
    public string? Summary { get; set; }
    public string? PlanPath { get; set; }
    public string? PlanRevision { get; set; }
    public string? PlanContent { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// GitHub #237: a comment on one section of a plan file. Sent to an agent, it revises the plan and commits it; the plan reader then
/// shows the revision's diff. Plans stay files in git: comments are the only thing stored here.
/// </summary>
public sealed class PlanComment
{
    public const string Open = "open";
    public const string Sent = "sent";
    public const string Resolved = "resolved";

    public Guid Id { get; set; }

    /// <summary>The repo root the plan reader resolved (where the file lives).</summary>
    public string Root { get; set; } = "";

    public string File { get; set; } = "";
    public string Section { get; set; } = "";

    /// <summary>The plan commit the commenter read, when known.</summary>
    public string? Revision { get; set; }

    public string Body { get; set; } = "";
    public string Author { get; set; } = "";
    public string State { get; set; } = Open;
    public Guid? TaskId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

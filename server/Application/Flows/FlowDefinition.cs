using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Flows;

/// <summary>
/// GitHub #237 (docs/features/017-team-home/design.md D5, D6, D7, D16): the review lanes a flow stage can be. Architecture is on the
/// plan (a person approves only when the stage's <c>require-person</c> rule matches, D6), UI is advisory and never blocks (D7), and
/// code is the review engine as before.
/// </summary>
public static class FlowReviewKinds
{
    public const string Architecture = "architecture";
    public const string Ui = "ui";
    public const string Code = "code";

    public static readonly IReadOnlyList<string> All = [Architecture, Ui, Code];
}

/// <summary>GitHub #237: where a flow came from, lowest first. A higher layer's flow replaces a lower one of the same name.</summary>
public static class FlowLayers
{
    /// <summary>The one flow every change gets when no layer declares any: build, code, merge.</summary>
    public const string Builtin = "builtin";

    /// <summary>The instance's own folder, <c>TeamHome:Flows:Directory</c>.</summary>
    public const string Instance = "instance";

    /// <summary>The org bundle's <c>flows/</c> folder (<c>Review:Layers:Org</c>).</summary>
    public const string Org = "org";

    /// <summary>The repo's layer team's bundle <c>flows/</c> folder (<c>Review:Layers:Teams</c>).</summary>
    public const string Team = "team";

    /// <summary>The repo's <c>.antiphon/flows/</c> at the base SHA.</summary>
    public const string Repo = "repo";

    public static readonly IReadOnlyList<string> Order = [Builtin, Instance, Org, Team, Repo];

    public const string RepoFolder = ".antiphon/flows";

    /// <summary>The folder inside an org or team review bundle that holds its flows.</summary>
    public const string BundleFolder = "flows";
}

/// <summary>A line count bound: <c>&gt;600 lines</c>, <c>&lt;=50 lines</c>. A bare number means at least that many.</summary>
public sealed record FlowSize(string Op, int Lines)
{
    public bool Matches(int lines) => Op switch
    {
        ">" => lines > Lines,
        ">=" => lines >= Lines,
        "<" => lines < Lines,
        "<=" => lines <= Lines,
        _ => lines == Lines,
    };

    public override string ToString() => $"{Op}{Lines} lines";
}

/// <summary>
/// A stage's <c>when</c> or <c>require-person</c> rule: it matches when any of its parts does (a path glob matching a changed or planned
/// path, a label, a branch glob, the size). An empty rule never matches.
/// </summary>
public sealed record FlowRule(IReadOnlyList<string> Paths, IReadOnlyList<string> Labels, IReadOnlyList<string> Branches, FlowSize? Size)
{
    public bool IsEmpty => Paths.Count == 0 && Labels.Count == 0 && Branches.Count == 0 && Size is null;
}

/// <summary>Who approves a stage: teams (<c>org/team</c> or a slug) and logins.</summary>
public sealed record FlowApprovers(IReadOnlyList<string> Teams, IReadOnlyList<string> Users)
{
    public bool IsEmpty => Teams.Count == 0 && Users.Count == 0;
}

/// <summary>
/// One stage. <see cref="Extras"/> keeps the phase 4 and 5 fields (<c>environment</c>, <c>promote</c>, <c>rollback</c>, <c>preview</c>)
/// as written, so a flow that declares them validates today and later phases read them from the pinned revision.
/// </summary>
public sealed record FlowStage(
    string Id,
    string? Name,
    string? Review,
    FlowRule? When,
    FlowRule? RequirePerson,
    string? Otherwise,
    FlowApprovers? Approvers,
    TimeSpan? Sla,
    bool Advisory,
    JsonObject? Extras)
{
    public string Label => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

/// <summary>The classifier's hints (D16): labels, branch globs, path globs and title words.</summary>
public sealed record FlowMatch(IReadOnlyList<string> Labels, IReadOnlyList<string> Branches, IReadOnlyList<string> Paths, IReadOnlyList<string> Title)
{
    public static readonly FlowMatch None = new([], [], [], []);

    public bool IsEmpty => Labels.Count == 0 && Branches.Count == 0 && Paths.Count == 0 && Title.Count == 0;
}

/// <summary>
/// GitHub #237: one named flow (<c>.antiphon/flows/&lt;name&gt;.yaml</c>): a work type's stage list from shaping to production.
/// <see cref="Layer"/>, <see cref="Location"/>, <see cref="Sha"/> and <see cref="Revision"/> say which file it is; a change pins the
/// whole definition when it is classified, so later edits to the file do not move it.
/// </summary>
public sealed record FlowDefinition(string Name, bool Default, string? Description, FlowMatch Match, IReadOnlyList<FlowStage> Stages, JsonObject? Fix)
{
    public string Layer { get; init; } = FlowLayers.Builtin;

    /// <summary>The file it was read from (<c>.antiphon/flows/feature.yaml</c>, <c>acme/config:review/flows/feature.yaml</c>).</summary>
    public string Location { get; init; } = "";

    /// <summary>The commit the file was read at, when it came from a repo.</summary>
    public string? Sha { get; init; }

    /// <summary>The first 12 hex characters of the SHA-256 of the file's text: the flow revision a change keeps.</summary>
    public string Revision { get; init; } = "";

    public FlowStage? Stage(string id) => Stages.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
}

/// <summary>A flow file that could not be read or did not validate. Shown, never ignored.</summary>
public sealed record FlowProblem(string Layer, string Location, string Message)
{
    public override string ToString() => $"{Layer} {Location}: {Message}";
}

/// <summary>One layer as it was read: where, at which commit and how many flow files it held.</summary>
public sealed record FlowLayerRead(string Layer, string Location, string? Sha, int Files);

/// <summary>The effective flows for one repo at one commit, the default, every problem and the layers read.</summary>
public sealed record FlowSet(IReadOnlyList<FlowDefinition> Flows, string DefaultFlow, IReadOnlyList<FlowProblem> Problems, IReadOnlyList<FlowLayerRead> Layers)
{
    public FlowDefinition? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : Flows.FirstOrDefault(f => string.Equals(f.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    public FlowDefinition Default => Find(DefaultFlow) ?? Flows[0];
}

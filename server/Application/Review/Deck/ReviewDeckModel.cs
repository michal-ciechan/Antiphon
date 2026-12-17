using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Review.Execution;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #217: the PR explainer deck's story JSON (schema <see cref="ReviewDeckSchema"/>, version 1): the <c>pr</c> block and the
/// slides. Each slide has a kicker, a title, a layout (<c>single</c>, <c>two</c>, <c>two-even</c>) and columns of typed blocks.
/// Prose carries a provenance label (<see cref="DeckText.Label"/>): <c>verified</c> (checked in the code), <c>documented</c>
/// (claimed in the PR body only), <c>inferred</c> (the model's reading) or <c>missing</c> (no evidence).
/// </summary>
public sealed record DeckStory(int Version, DeckPr Pr, IReadOnlyList<DeckSlide> Slides)
{
    /// <summary>The immutable graph used for this deck's iteration. A later round can replace the run's pin.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? WorkflowRevisionId { get; init; }

    /// <summary>Publication and eligible findings used for this story. Unstamped decks are history only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FindingEvidence { get; init; }

    /// <summary>GitHub #219: the deck kind (<c>release</c>, <c>summary</c>, <c>linked</c>, <c>release-range</c>); null for a reviewer deck.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }

    /// <summary>
    /// GitHub #219: a deck over several pull requests: each one at the head SHA the deck pinned. A <see cref="DeckRef.Repo"/> names which
    /// one a file:line reference belongs to, so its deep link goes to that repo at that head.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DeckPr>? Prs { get; init; }

    /// <summary>GitHub #220: the prompt version and the layer that supplied the style and the slide text. Null on a deck written before that.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReviewDeckPromptStamp? Prompts { get; init; }

    /// <summary>
    /// GitHub #218 (reopened): the 0-based indexes of slides an outline-first deck has not written yet. Such a slide holds a placeholder
    /// from the outline; opening it writes it (one slide call) and drops it from this list. Null or empty: every slide is written.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<int>? Pending { get; init; }

    /// <summary>GitHub #311: the whole-deck or outline call's deck.diff. Absent on older decks and updates that omit this input.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DeckDiffFile>? DiffCoverage { get; init; }

    internal static DeckStory? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<DeckStory>(json, ReviewWalk.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Leave cache metadata and potentially large per-file provenance out of the model context.
    internal DeckStory WithoutCoverage() => this with
    {
        FindingEvidence = null,
        DiffCoverage = null,
        Slides = Slides.Select(s => s.WithoutCoverage()).ToList(),
    };
}

/// <summary>How much of a changed file the model saw in deck.diff (full, headers, summarised or noText).</summary>
public sealed record DeckDiffFile(string Path, string State);

/// <summary>The PR a deck explains, at its pinned SHAs. <see cref="Url"/> is the code host's PR page, the root of every deep link.</summary>
public sealed record DeckPr(string Host, string Repo, int? Number, string Title, string BaseSha, string HeadSha, string? Author,
    string? Url, string? FocusFile, IReadOnlyList<DeckChip> Chips);

/// <summary>A status chip on the title slide; <see cref="Tone"/> is <c>ok</c>, <c>info</c>, <c>warn</c> or <c>risk</c>.</summary>
public sealed record DeckChip(string Label, string Tone);

public sealed record DeckSlide(string Kicker, string Title, string Layout, IReadOnlyList<IReadOnlyList<DeckBlock>> Columns)
{
    /// <summary>Individual slide calls can see a different selection from the original deck.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DeckDiffFile>? DiffCoverage { get; init; }

    internal DeckSlide WithoutCoverage() => DiffCoverage is null ? this : this with { DiffCoverage = null };
}

/// <summary>A prose field and where its claim comes from.</summary>
public sealed record DeckText(string Text, string Label);

/// <summary>A file:line reference. <see cref="InDiff"/>: the line is a new-side line of the diff at the head SHA.</summary>
public sealed record DeckRef(string Path, int Line, bool InDiff)
{
    /// <summary>GitHub #219: in a deck over several pull requests, the repo the path is in (one of the story's <c>prs</c>); null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repo { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(DeckSummaryBlock), "summary")]
[JsonDerivedType(typeof(DeckFilesBlock), "files")]
[JsonDerivedType(typeof(DeckFlowBlock), "flow")]
[JsonDerivedType(typeof(DeckHunkBlock), "hunk")]
[JsonDerivedType(typeof(DeckQuestionBlock), "question")]
[JsonDerivedType(typeof(DeckTestsBlock), "tests")]
[JsonDerivedType(typeof(DeckPlanBlock), "plan")]
[JsonDerivedType(typeof(DeckCardBlock), "card")]
[JsonDerivedType(typeof(DeckPrsBlock), "prs")]
[JsonDerivedType(typeof(DeckImageBlock), "image")]
public abstract record DeckBlock;

/// <summary>Production and test +/- totals, counted by code from the diff.</summary>
public sealed record DeckTotals(int Files, int ProductionAdded, int ProductionRemoved, int TestAdded, int TestRemoved);

/// <summary><see cref="Level"/> is <c>low</c>, <c>medium</c> or <c>high</c>.</summary>
public sealed record DeckRisk(string Level, DeckText Reason);

public sealed record DeckSummaryBlock(DeckText Headline, DeckText Why, IReadOnlyList<DeckText> Points, DeckTotals Totals, DeckRisk Risk) : DeckBlock;

public sealed record DeckFilesBlock(IReadOnlyList<string> Paths) : DeckBlock;

/// <summary>
/// A flow node. <see cref="State"/> is <c>added</c> (after only), <c>removed</c> (before only), <c>changed</c> or <c>same</c> (both).
/// <see cref="Hunks"/> are hunk ids of the hunks JSON; <see cref="Symbol"/> an identifier the engine found in the diff (null when none was
/// named or it was not found, and then the node is labelled <c>inferred</c>).
/// </summary>
public sealed record DeckFlowNode(string Id, string Label, string State, IReadOnlyList<string> Hunks, DeckRef? Ref, string? Symbol, string Provenance);

public sealed record DeckFlowEdge(string From, string To, string State);

public sealed record DeckFlowBlock(string Id, string Title, IReadOnlyList<DeckFlowNode> Nodes, IReadOnlyList<DeckFlowEdge> Edges) : DeckBlock;

public sealed record DeckHunkBlock(string Hunk, DeckText? Note) : DeckBlock
{
    /// <summary>
    /// GitHub #318: the first new-side line to show; the lines above it are folded (a "show" control opens them). Read first sets it
    /// on a long hunk at the top of a file (a new file) to the declaration the change is about, not its usings.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? From { get; init; }
}

/// <summary>
/// A reviewer question. <see cref="Level"/> is a severity (<c>blocker</c>, <c>major</c>, <c>minor</c>, <c>nit</c>) or <c>check</c> for a
/// high-risk selected check no finding answers; <see cref="Source"/> is <c>finding</c>, <c>check</c> or <c>model</c>.
/// </summary>
public sealed record DeckQuestionBlock(string Level, DeckText Body, string Ask, IReadOnlyList<DeckRef> Refs, string Source, string? CheckId) : DeckBlock;

/// <summary>
/// One test-plan row. <see cref="Layer"/> is <c>unit</c>, <c>integration</c>, <c>manual</c> or <c>post-release</c>; <see cref="Status"/> is
/// <c>in-pr</c> (in the diff), <c>documented</c> (claimed in the PR body only), <c>inferred</c> or <c>missing</c>.
/// </summary>
public sealed record DeckTestRow(string Layer, string Status, string Name, string? Detail, DeckRef? Ref);

public sealed record DeckTestsBlock(IReadOnlyList<DeckTestRow> Rows) : DeckBlock;

public sealed record DeckPlanBlock(IReadOnlyList<DeckText> Steps) : DeckBlock;

public sealed record DeckCardBlock(string Title, DeckText Body) : DeckBlock;

/// <summary>
/// GitHub #315: a screenshot from the pull request's body, written by code: <see cref="Src"/> as the body gives it (a file of the PR's
/// repository; the server reads it through the code host, never from the address as such), its alt text, a caption and its pair
/// (<c>before</c>, <c>after</c> or null). The deck shows it from <c>GET .../decks/{deckId}/images/{id}</c>; a download inlines it.
/// </summary>
public sealed record DeckImageBlock(string Id, string Src, string Alt, string Caption, string? Pair) : DeckBlock;

/// <summary>
/// GitHub #219: one pull request of a deck over several: where it is, the head SHA the deck pinned, its area, its risk badge
/// (<c>low</c>, <c>medium</c>, <c>high</c> or <c>unknown</c> with no review run), its test status and tone (<c>ok</c>, <c>warn</c>,
/// <c>risk</c>, <c>info</c>) and, in a linked change, its step in the rollout.
/// </summary>
public sealed record DeckPrRow(string Repo, int? Number, string Title, string? HeadSha, string? Url, string? Area, string Risk, string Tests,
    string TestsTone, string? Step, Guid? RunId);

/// <summary>GitHub #219: a table of pull requests (a deck over several); <see cref="Title"/> is the area they are grouped under, or null.</summary>
public sealed record DeckPrsBlock(string? Title, IReadOnlyList<DeckPrRow> Rows) : DeckBlock;

/// <summary>
/// GitHub #217: the hunks JSON: the changed files with +/- counts and their code-host anchor (<c>diff-</c> + sha256 of the path, the
/// anchor the code host's Files tab uses), and every hunk with its old and new line numbers.
/// </summary>
public sealed record DeckHunks(int Version, string HeadSha, IReadOnlyList<DeckFile> Files, IReadOnlyList<DeckHunk> Hunks);

/// <summary><see cref="Kind"/> is <c>production</c>, <c>test</c>, <c>config</c>, <c>docs</c>, <c>snapshot</c> or <c>generated</c>.</summary>
public sealed record DeckFile(string Path, string? OldPath, string Status, int Additions, int Deletions, string Anchor, string Kind)
{
    /// <summary>GitHub #219: the repo of the file in a deck over several pull requests; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repo { get; init; }
}

public sealed record DeckHunk(string Id, string Path, string Header, int OldStart, int OldLines, int NewStart, int NewLines, IReadOnlyList<DeckLine> Lines)
{
    /// <summary>GitHub #219: the repo of the hunk in a deck over several pull requests; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repo { get; init; }
}

/// <summary><see cref="Kind"/> is <c>add</c>, <c>del</c> or <c>ctx</c>; <see cref="Old"/> and <see cref="New"/> are the line numbers on each side.</summary>
public sealed record DeckLine(string Kind, int? Old, int? New, string Text);

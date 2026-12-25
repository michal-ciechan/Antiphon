using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Checks;

/// <summary>A <c># @&lt;audience&gt;: &lt;name&gt;</c> section of a check file (design 9).</summary>
public sealed record ReviewCheckSection(string Audience, string Name, string Body);

/// <summary>What makes a check a candidate before any model call (design 4.4 step 1). Empty: always a candidate.</summary>
public sealed record ReviewCheckTriggers(
    IReadOnlyList<string> Globs,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Symbols)
{
    public static readonly ReviewCheckTriggers None = new([], [], [], []);

    public bool IsEmpty => Globs.Count == 0 && Languages.Count == 0 && Tags.Count == 0 && Symbols.Count == 0;
}

/// <summary>
/// One check (design 9): front matter plus audience sections. <see cref="PromptHash"/> covers the
/// <c>@model</c> sections only, so editing rationale or revision notes changes nothing a model saw.
/// </summary>
public sealed record ReviewCheck(
    string Id,
    string Title,
    string Category,
    ReviewSeverity Severity,
    IReadOnlyList<string> Flags,
    string Status,
    bool RequiresHuman,
    ReviewCheckTriggers Triggers,
    IReadOnlyList<string> RelatedFiles,
    IReadOnlyList<ReviewCheckSection> Sections,
    string PromptHash,
    string Source,
    bool OwnGroup = false)
{
    /// <summary>
    /// GitHub #119: the external source this check was converted from (<c>Review:Sources</c> <c>Outputs:Checks</c>), as
    /// <c>name@sha12</c>, with <c>; upstream moved to ...</c> while the source has moved; null for a check no source claims.
    /// </summary>
    public string? DerivedFrom { get; init; }

    /// <summary>
    /// GitHub #143: the reviewer model the check's front matter asks for (<c>model: { tier | chain | profile }</c>); null when it
    /// names none, so the folder, category or severity rule decides (<c>ReviewModelRouting</c>).
    /// </summary>
    public ReviewModelChoice? Model { get; init; }

    /// <summary>CARD-2280: a check a model answers. The default, including a check that names no <c>kind</c>.</summary>
    public const string ModelKind = "model";

    /// <summary>CARD-2280: a check matched in code over the raw added lines of the diff. No model call.</summary>
    public const string RegexKind = "regex";

    /// <summary>
    /// CARD-2280: <c>kind</c> from the check front matter, stored lowercase. Absent or <c>model</c> is <see cref="ModelKind"/>.
    /// </summary>
    public string Kind { get; init; } = ModelKind;

    /// <summary>CARD-2280: the .NET pattern for <see cref="RegexKind"/>; null for a model check.</summary>
    public string? Pattern { get; init; }

    /// <summary>GitHub #365: <c>lines: added</c> (the default), the diff's added lines are matched.</summary>
    public const string LinesAdded = "added";

    /// <summary>GitHub #365: <c>lines: removed</c>, the diff's removed lines are matched (a removed setting, say).</summary>
    public const string LinesRemoved = "removed";

    /// <summary>GitHub #365: <c>lines: both</c>, added and removed lines are matched.</summary>
    public const string LinesBoth = "both";

    /// <summary>
    /// GitHub #365: which changed lines a <see cref="RegexKind"/> check matches: <see cref="LinesAdded"/> (the default and the value of
    /// every model check), <see cref="LinesRemoved"/> or <see cref="LinesBoth"/>. Stored lowercase.
    /// </summary>
    public string Lines { get; init; } = LinesAdded;

    /// <summary>CARD-2280: <see cref="Pattern"/> compiled at catalogue load. Not part of the positional record and not serialized.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Text.RegularExpressions.Regex? CompiledPattern { get; init; }

    /// <summary>
    /// GitHub #174: the layers whose <c>checks.patch.yaml</c> disabled this check or changed its fields (<c>changed by team x@sha</c>);
    /// null for a check no layer patched.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? PatchedBy { get; init; }

    /// <summary>
    /// GitHub #176: the check file's text with its anchors (comment markers and the <c># @audience: name</c> headings), which a
    /// layer's anchored patch (<c>check:&lt;id&gt;</c>) changes before the check is parsed again; never serialized.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Text { get; init; }

    /// <summary>GitHub #174: the source prefix of a check read from a layer bundle (<c>layer:&lt;bundle label&gt;:&lt;path&gt;</c>).</summary>
    public const string BundlePrefix = "layer:";

    /// <summary>
    /// Where the check came from (GitHub #73): <c>seed</c>, <c>instance</c> or <c>repo</c>, from <see cref="Source"/>; GitHub #174: a
    /// layer bundle's label (<c>team acme/payments@sha12</c>).
    /// </summary>
    public string Layer => Source.StartsWith("seed:", StringComparison.Ordinal) ? "seed"
        : Source.StartsWith("instance:", StringComparison.Ordinal) ? "instance"
        : Source.StartsWith(ReviewSources.SourcePrefix, StringComparison.Ordinal) ? "source " + Source[ReviewSources.SourcePrefix.Length..Source.LastIndexOf(':')]
        : Source.StartsWith(BundlePrefix, StringComparison.Ordinal) ? Source[BundlePrefix.Length..Source.LastIndexOf(':')]
        : "repo";

    public const string ModelAudience = "model";
    public const string HumansAudience = "humans";

    public ReviewCheckSection? Section(string audience, string name) =>
        Sections.FirstOrDefault(s => s.Audience == audience && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<ReviewCheckSection> ModelSections => Sections.Where(s => s.Audience == ModelAudience);

    /// <summary>The <c>@model: Selector</c> text, the instructions of the Jev <c>applies</c> question; the title when absent.</summary>
    public string Selector => Section(ModelAudience, "Selector")?.Body is { Length: > 0 } body ? body : Title;

    /// <summary>The first <c>@humans</c> section: shown next to a finding from this check.</summary>
    public string? HumansWhy => Sections.FirstOrDefault(s => s.Audience == HumansAudience)?.Body;

    public bool IsActive => string.Equals(Status, "active", StringComparison.OrdinalIgnoreCase);

    /// <summary>GitHub #210: <c>status: shadow</c>: selected and reviewed apart from the real review, never posted or counted.</summary>
    public bool IsShadow => string.Equals(Status, "shadow", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// GitHub #143: one reviewer model choice: a named tier (<c>cheap</c>, <c>standard</c>, <c>deep</c>, or any tier listed in
/// <c>Review:Agents:Tiers</c>), a completion chain (<c>Review:Completions:Chains</c>), or a CLI reviewer profile
/// (<c>claude-code</c>, <c>codex</c>). <see cref="Kind"/> is one of <see cref="TierKind"/>, <see cref="ChainKind"/> or
/// <see cref="ProfileKind"/>.
/// </summary>
public sealed record ReviewModelChoice(string Kind, string Name)
{
    public const string TierKind = "tier";
    public const string ChainKind = "chain";
    public const string ProfileKind = "profile";

    public static readonly IReadOnlyList<string> Kinds = [TierKind, ChainKind, ProfileKind];

    /// <summary>GitHub #153: the front-matter key of a chain's fallback tier (<c>model: { chain: completions-cheap, fallback: deep }</c>).</summary>
    public const string FallbackKey = "fallback";

    /// <summary>
    /// GitHub #153: for a chain only, the tier whose reviewer agent answers when the chain gives no usable answer; null when none
    /// was named (<c>Review:Reviewers:ChainFallback</c> may still give one).
    /// </summary>
    public string? Fallback { get; init; }

    public static ReviewModelChoice Tier(string name) => new(TierKind, name);
    public static ReviewModelChoice Chain(string name) => new(ChainKind, name);
    public static ReviewModelChoice Profile(string name) => new(ProfileKind, name);

    public override string ToString() => $"{Kind} {Name}";
}

/// <summary>A parsed check file, or why it is not one.</summary>
public sealed record ReviewCheckParseResult(ReviewCheck? Check, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

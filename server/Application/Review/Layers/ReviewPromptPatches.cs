using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Settings;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #176: the prompts a layer can patch by anchor instead of copying: the built-in reviewer brief (<c>reviewer-brief</c>), the
/// reviewer instructions every pack ends with (<c>reviewer</c>, also <c>reviewer-instructions</c>), a check's text
/// (<c>check:&lt;id&gt;</c>) and a state template (<c>template:&lt;name&gt;</c>, for example <c>template:packs</c>).
/// </summary>
public static class ReviewPromptTargets
{
    public const string ReviewerBrief = "reviewer-brief";
    public const string Reviewer = "reviewer";
    public const string ReviewerAlias = "reviewer-instructions";
    public const string CheckPrefix = "check:";
    public const string TemplatePrefix = "template:";

    /// <summary>The target of a patch file whose front matter could not be read.</summary>
    public const string Unknown = "unknown";

    public static string Check(string id) => CheckPrefix + id;

    public static string Template(string name) => TemplatePrefix + name;

    /// <summary>The canonical target <paramref name="target"/> names, or null with why it names none.</summary>
    public static string? Normalize(string? target, out string? problem)
    {
        problem = null;
        var text = (target ?? "").Trim();
        if (text == ReviewerBrief)
            return text;
        if (text is Reviewer or ReviewerAlias)
            return Reviewer;
        if (text.StartsWith(CheckPrefix, StringComparison.OrdinalIgnoreCase) && Name(text[CheckPrefix.Length..]) is { } id)
            return CheckPrefix + id;
        if (text.StartsWith(TemplatePrefix, StringComparison.OrdinalIgnoreCase) && Name(text[TemplatePrefix.Length..]) is { } name)
            return TemplatePrefix + name;
        if (ReviewDeckPrompts.CanonicalTarget(text) is { } deck)
            return deck;
        problem = $"'{target}' is not a prompt a patch can name: use {ReviewerBrief}, {Reviewer}, {CheckPrefix}<id>, {TemplatePrefix}<name>, "
            + $"{ReviewDeckPrompts.StyleTarget} or {ReviewDeckPrompts.SlidePrefix}<kind>.";
        return null;

        static string? Name(string value) => value.Trim() is { Length: > 0 and <= 128 } name
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? name : null;
    }

    /// <summary>Two targets are the same prompt (a check id is matched case-insensitively, as the catalogue matches ids).</summary>
    public static bool Same(string a, string b) =>
        a.StartsWith(CheckPrefix, StringComparison.Ordinal) && b.StartsWith(CheckPrefix, StringComparison.Ordinal)
            ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a, b, StringComparison.Ordinal);
}

/// <summary>
/// GitHub #176: named section anchors in a prompt's text. A marker is a line of its own: <c>&lt;!-- @section: do-not-flag --&gt;</c>
/// in markdown, or the template comment tag <c>{{!-- @section: do-not-flag --}}</c>; the section runs to the next marker or to an end
/// marker (<c>&lt;!-- @end --&gt;</c>). Anchors are ids, so they survive rewording. Markers are never rendered: a prompt with anchors
/// and no patch renders exactly as the same text without them, and a prompt without markers is returned unchanged.
/// </summary>
public static partial class ReviewPromptAnchors
{
    [GeneratedRegex(@"^[ \t]*(?:<!--|\{\{!--)[ \t]*@(?<kind>section|end)(?:[ \t]*:[ \t]*(?<id>[A-Za-z0-9][A-Za-z0-9._-]{0,63}))?[ \t]*(?:-->|--\}\})[ \t]*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    /// <summary>The layer name of a built-in text (the reviewer brief).</summary>
    public const string BuiltIn = "built-in";

    public static bool IsAnchorId(string? id) =>
        id is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>Whether <paramref name="line"/> is a marker, and the anchor it opens (null for an end marker).</summary>
    internal static (bool IsMarker, string? Anchor) Read(string line)
    {
        var match = Marker().Match(line.TrimEnd('\r', '\n'));
        if (!match.Success)
            return (false, null);
        if (match.Groups["kind"].Value == "section")
            return match.Groups["id"].Success ? (true, match.Groups["id"].Value) : (false, null);
        return (true, null);
    }

    public static bool HasMarkers(string? text) =>
        text is not null && text.Contains('@') && Lines(text).Any(line => Read(line).IsMarker);

    /// <summary>The text with its marker lines taken out; <paramref name="text"/> itself when it has none.</summary>
    public static string Strip(string text) => HasMarkers(text) ? Parse(text, "").Render() : text;

    /// <summary>
    /// The text as sections: the text before the first marker (no anchor), then one section per marker. <paramref name="heading"/>
    /// may name lines that open a section and stay in the text (a check's <c># @model: Prompt</c> heading is the anchor <c>prompt</c>).
    /// </summary>
    public static ReviewPromptDocument Parse(string text, string layer, Func<string, string?>? heading = null)
    {
        var sections = new List<ReviewPromptSection>();
        string? anchor = null;
        var marker = "";
        var keep = false;
        var body = new StringBuilder();
        foreach (var line in Lines(text))
        {
            var (isMarker, opened) = Read(line);
            var named = isMarker ? null : heading?.Invoke(line.TrimEnd('\r', '\n'));
            if (!isMarker && named is null)
            {
                body.Append(line);
                continue;
            }

            Flush();
            anchor = isMarker ? opened : named;
            marker = line;
            keep = !isMarker;
        }

        Flush();
        return new ReviewPromptDocument(sections);

        void Flush()
        {
            if (anchor is not null || marker.Length > 0 || body.Length > 0)
                sections.Add(ReviewPromptSection.Of(anchor, marker, keep, body.ToString(), layer));
            body.Clear();
        }
    }

    /// <summary>The lines of <paramref name="text"/>, each with its line break.</summary>
    internal static IEnumerable<string> Lines(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0)
            {
                yield return text[start..];
                yield break;
            }

            yield return text[start..(end + 1)];
            start = end + 1;
        }
    }

    /// <summary>SHA-256 of a section's text (line endings normalised, outer whitespace trimmed): what a patch was applied to.</summary>
    public static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n").Trim())));

    /// <summary>A check's <c># @&lt;audience&gt;: &lt;name&gt;</c> heading as an anchor: the name in lower case, words joined by <c>-</c>.</summary>
    public static string? CheckHeading(string line)
    {
        if (!line.StartsWith("# @", StringComparison.Ordinal) || line.IndexOf(": ", StringComparison.Ordinal) is not (> 3 and var colon))
            return null;
        var audience = line[3..colon];
        if (audience.Length == 0 || !char.IsAsciiLetterLower(audience[0]) || !audience.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            return null;
        var slug = new StringBuilder();
        foreach (var c in line[(colon + 2)..].Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
                slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }

        var id = slug.ToString().Trim('-');
        return IsAnchorId(id) ? id : null;
    }

    /// <summary>The section text after one operation (<c>append</c>, <c>prepend</c>, <c>replace</c>, <c>remove</c>), keeping its spacing.</summary>
    internal static string ApplyOp(string op, string content, string body)
    {
        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        body = body.ReplaceLineEndings(newline).Trim('\r', '\n');
        if (op == "remove")
            return "";
        var core = content.TrimEnd('\r', '\n');
        var trailing = content[core.Length..];
        if (core.Trim().Length == 0)
            return body + newline + newline;
        return op switch
        {
            "append" => core + newline + body + (trailing.Length > 0 ? trailing : newline),
            "prepend" => content[..(content.Length - content.TrimStart('\r', '\n').Length)] + body + newline + content.TrimStart('\r', '\n'),
            _ => body + (trailing.Length > 0 ? trailing : newline),
        };
    }
}

/// <summary>
/// GitHub #176: one section of a prompt: its anchor (null for text outside any), the marker line that opened it, whether that line is
/// rendered (a check heading) or not (a comment marker), its text, the layer that wrote it and the layers that patched it since.
/// <see cref="UpstreamHash"/> is the hash of the text as its layer wrote it, before any patch.
/// </summary>
public sealed record ReviewPromptSection(string? Anchor, string Marker, bool KeepMarker, string Text, string Layer, string UpstreamHash)
{
    public IReadOnlyList<string> PatchedBy { get; init; } = [];

    public string Rendered => (KeepMarker ? Marker : "") + Text;

    public static ReviewPromptSection Of(string? anchor, string marker, bool keep, string text, string layer) =>
        new(anchor, marker, keep, text, layer, ReviewPromptAnchors.Hash(text));
}

/// <summary>GitHub #176: a prompt as anchored sections; rendering drops comment markers.</summary>
public sealed class ReviewPromptDocument(List<ReviewPromptSection> sections)
{
    public List<ReviewPromptSection> Sections { get; } = sections;

    public bool HasAnchors => Sections.Any(s => s.Anchor is not null);

    /// <summary>The prompt as the model reads it: no comment markers.</summary>
    public string Render() => string.Concat(Sections.Select(s => s.Rendered));

    /// <summary>The prompt with its markers, as it parses again (a patched check is parsed again from this).</summary>
    public string RenderMarked() => string.Concat(Sections.Select(s => s.Marker + s.Text));

    public int Find(string anchor) => Sections.FindLastIndex(s => s.Anchor == anchor);

    public ReviewPromptDocument Clone() => new([.. Sections]);
}

/// <summary>
/// GitHub #176: a patch file in a layer's <c>prompts/</c> folder (<c>*.patch.md</c>): front matter naming the prompt, then operations.
/// <code>
/// ---
/// patches: reviewer-brief        # or reviewer, check:&lt;id&gt;, template:&lt;name&gt;
/// ---
/// @append do-not-flag
/// - Generated client code under `**/Generated/**`.
///
/// @replace severity-rubric
/// Blocker only for data loss or a security boundary crossed.
///
/// @remove legacy-hints
/// </code>
/// <c>extends: &lt;prompt&gt;</c> in place of <c>patches</c> adds the whole body at the end of a prompt that has no anchors.
/// </summary>
public static partial class ReviewPromptPatchFile
{
    public const string Suffix = ".patch.md";

    public static readonly IReadOnlyList<string> Ops = ["append", "prepend", "replace", "remove"];

    [GeneratedRegex(@"^@(?<op>append|prepend|replace|remove)[ \t]+(?<anchor>\S+)[ \t]*$", RegexOptions.CultureInvariant)]
    private static partial Regex OpLine();

    public static bool IsPatch(string relative) =>
        relative.StartsWith(ReviewBundleLayout.PromptsFolder, StringComparison.Ordinal) && relative.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The patch, or one whose <see cref="ReviewPromptPatch.Problem"/> says why it cannot apply (never silently ignored).</summary>
    public static ReviewPromptPatch Parse(string text, string layer, int layerIndex, string file)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length == 0 || lines[0].TrimEnd() != "---" || Array.FindIndex(lines, 1, l => l.TrimEnd() == "---") is not (> 0 and var close))
            return Invalid(ReviewPromptTargets.Unknown, "a patch starts with front matter between '---' lines naming 'patches: <prompt>' or 'extends: <prompt>'.");

        YamlMappingNode? front;
        try
        {
            front = ReviewBundleYaml.Root(string.Join('\n', lines[1..close]));
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            return Invalid(ReviewPromptTargets.Unknown, $"the front matter is not valid YAML: {ex.Message}");
        }

        var patches = front is null ? null : ReviewBundleYaml.Scalar(front, "patches");
        var extends = front is null ? null : ReviewBundleYaml.Scalar(front, "extends");
        if ((patches is null) == (extends is null))
            return Invalid(ReviewPromptTargets.Unknown, "the front matter names exactly one of 'patches: <prompt>' or 'extends: <prompt>'.");
        if (ReviewPromptTargets.Normalize(patches ?? extends, out var targetProblem) is not { } target)
            return Invalid(ReviewPromptTargets.Unknown, targetProblem!);
        // GitHub #191: a learn proposal's patch records its provenance (threads, classifier answers, model, prompt version) in the front matter;
        // GitHub #204: and, in a shared bundle, its scope (ReviewFileScope: the runs that read it).
        var unknown = front!.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? "")
            .Where(k => k is not ("patches" or "extends" or "provenance" or ReviewFileScope.Key)).ToList();
        if (unknown.Count > 0)
            return Invalid(target, $"unknown front matter key(s) {string.Join(", ", unknown.Select(k => $"'{k}'"))}.");

        var body = lines[(close + 1)..];
        if (extends is not null)
        {
            var whole = string.Join('\n', body).Trim('\n');
            return whole.Trim().Length == 0
                ? Invalid(target, "an 'extends' patch adds its body at the end of the prompt, and the body is empty.")
                : new ReviewPromptPatch(layer, layerIndex, file, target, []) { Extends = true, ExtendsBody = whole };
        }

        var ops = new List<ReviewPromptPatchOp>();
        var problems = new List<string>();
        (string Op, string Anchor)? current = null;
        var text0 = new StringBuilder();
        var fence = false;
        foreach (var line in body)
        {
            if (!fence && OpLine().Match(line.TrimEnd()) is { Success: true } match)
            {
                Close();
                current = (match.Groups["op"].Value, match.Groups["anchor"].Value);
                continue;
            }

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                fence = !fence;
            if (current is null)
            {
                if (line.Trim().Length > 0)
                    problems.Add("text before the first operation (@append, @prepend, @replace or @remove <anchor>) is not part of any.");
                continue;
            }

            text0.Append(line).Append('\n');
        }

        Close();
        if (ops.Count == 0 && problems.Count == 0)
            problems.Add("the patch has no operation (@append, @prepend, @replace or @remove <anchor>).");
        return problems.Count > 0 ? Invalid(target, string.Join(" ", problems.Distinct())) : new ReviewPromptPatch(layer, layerIndex, file, target, ops);

        void Close()
        {
            if (current is { } open)
            {
                var opBody = text0.ToString().Trim('\n');
                if (!ReviewPromptAnchors.IsAnchorId(open.Anchor))
                    problems.Add($"'@{open.Op} {open.Anchor}': an anchor is letters, digits, '-', '_' or '.'.");
                else if (open.Op == "remove" && opBody.Trim().Length > 0)
                    problems.Add($"'@remove {open.Anchor}' takes no text.");
                else if (open.Op != "remove" && opBody.Trim().Length == 0)
                    problems.Add($"'@{open.Op} {open.Anchor}' has no text (use @remove to remove a section).");
                else
                    ops.Add(new ReviewPromptPatchOp(open.Op, open.Anchor, open.Op == "remove" ? "" : opBody));
            }

            text0.Clear();
            current = null;
        }

        ReviewPromptPatch Invalid(string target, string problem) =>
            new(layer, layerIndex, file, target, []) { Problem = $"{layer}: {file}: {problem}" };
    }
}

/// <summary>
/// GitHub #176 point 6: a guard that locks an anchor: layers after <see cref="Layer"/> may append or prepend to it, never replace or
/// remove it. <see cref="Target"/> null locks the anchor in every prompt. Declared in a bundle's <c>layer.yaml</c>
/// (<c>guards: { lockAnchors: [do-not-flag, "reviewer-brief#answer-format"] }</c>), in <c>Review:Layers:LockAnchors</c> for the
/// instance, and built in for the reviewer brief's <c>task</c> and <c>answer-format</c> (the run's identity and the answer contract).
/// </summary>
public sealed record ReviewAnchorLock(string? Target, string Anchor, string Layer, int LayerIndex)
{
    /// <summary>GitHub #179: the guard behind the lock (<c>lockAnchors do-not-flag</c>, <c>lockChecks SEC-*</c>); null for a built-in lock.</summary>
    public string? Guard { get; init; }

    /// <summary>An entry <c>anchor</c> or <c>target#anchor</c>, or null with why it is not one.</summary>
    public static ReviewAnchorLock? Parse(string entry, string layer, int layerIndex, out string? problem)
    {
        problem = null;
        var text = entry.Trim();
        var hash = text.LastIndexOf('#');
        string? target = null;
        if (hash >= 0)
        {
            target = ReviewPromptTargets.Normalize(text[..hash], out problem);
            if (target is null)
                return null;
        }

        var anchor = text[(hash + 1)..];
        if (!ReviewPromptAnchors.IsAnchorId(anchor))
        {
            problem = $"'{entry}' is not an anchor ('anchor' or '<prompt>#anchor').";
            return null;
        }

        return new ReviewAnchorLock(target, anchor, layer, layerIndex) { Guard = $"{ReviewGuardRules.LockAnchors} {text}" };
    }
}

/// <summary>
/// GitHub #176: what one patch operation did: <see cref="Outcome"/> is <c>applied</c>, <c>conflict</c> (its anchor is missing or
/// locked), <c>skipped</c> (an earlier patch of the prompt, or another operation of the same file, conflicted: the run keeps the
/// prompt resolved before it) or <c>invalid</c> (the file could not be read). <see cref="AnchorLayer"/> and <see cref="AnchorHash"/>
/// are the layer that wrote the anchored section and the hash of that section as it wrote it: what the patch was applied to, per
/// anchor (GitHub #177 builds drift on this). <see cref="LockedHash"/> is the hash the patching layer's <c>sources.lock</c> recorded
/// for the anchor; <see cref="Drifted"/> says whether the section changed upstream since then (null with no recorded hash).
/// </summary>
public sealed record ReviewPromptPatchRecord(string Target, string Layer, string File, string Op, string? Anchor, string Outcome)
{
    public const string Applied = "applied";
    public const string Conflict = "conflict";
    public const string Skipped = "skipped";
    public const string Invalid = "invalid";

    /// <summary>
    /// GitHub #179: a guard refused this one operation (a replace or remove of a locked anchor): the run keeps the section as the layers
    /// above left it, and the patch's other operations and later patches still apply.
    /// </summary>
    public const string Refused = "refused";

    /// <summary>GitHub #179: for a refused operation, the guard (<c>lockAnchors do-not-flag</c>) and the layer that set it.</summary>
    public string? Guard { get; init; }

    public string? GuardLayer { get; init; }

    public string? AnchorLayer { get; init; }
    public string? AnchorHash { get; init; }
    public string? LockedHash { get; init; }
    public bool? Drifted { get; init; }
    public string? Problem { get; init; }

    /// <summary>
    /// GitHub #177 point 4: the section changed upstream since the lock (<c>drifted-touched</c>), so the operation applied to the
    /// section's text as last merged (the lock's <c>texts</c>), not to the new upstream; null when it applied to the upstream as it is.
    /// </summary>
    public bool? KeptLastMerged { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsConflict => Outcome is Conflict or Invalid;
}

/// <summary>GitHub #176 point 4: who wrote one section of a resolved prompt (and who patched it since), and the hash of its text now.</summary>
public sealed record ReviewPromptSectionProvenance(string? Anchor, string Layer, IReadOnlyList<string> PatchedBy, string Hash);

/// <summary>GitHub #176: one resolved prompt on the run's stamp: its sections' provenance and what each patch did.</summary>
public sealed record ReviewPromptStampEntry(string Target, IReadOnlyList<ReviewPromptSectionProvenance> Sections, IReadOnlyList<ReviewPromptPatchRecord> Patches)
{
    public bool Conflict { get; init; }

    /// <summary>GitHub #177: each patch file's lock state for this prompt; carried to the stamp's items (<see cref="ReviewConfigBundleStamp.Items"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ReviewLayerItemState> Items { get; init; } = [];

    /// <summary>One line per conflict: the prompt, the patch and why; the run used the prompt resolved before it.</summary>
    public IEnumerable<string> Conflicts() => Patches.Where(p => p.IsConflict)
        .Select(p => $"{Target}: {(p.Problem is { } why ? why : $"{p.Layer}: {p.File}: @{p.Op} {p.Anchor}")}");

    /// <summary>GitHub #179: each operation a guard refused, as a guard decision naming the guard, the layer that set it and the layer that tried.</summary>
    public IEnumerable<ReviewGuardDecision> GuardDecisions() => Patches.Where(p => p.Outcome == ReviewPromptPatchRecord.Refused)
        .Select(p => new ReviewGuardDecision(ReviewGuardKinds.Prompts, p.Guard ?? $"{ReviewGuardRules.LockAnchors} {p.Anchor}", p.GuardLayer ?? "",
            p.Layer, $"{Target}#{p.Anchor}", $"{p.Op} ({p.File})", ReviewGuardDecision.Refused) { Message = $"{Target}: {p.Problem}" });
}

/// <summary>
/// GitHub #176: the patches and anchor locks of a run's layer bundles, in layer order (org, team, facets, repo), with each layer's
/// recorded anchor hashes (<c>sources.lock</c> <c>anchors</c>). Built from the bundles the run read; empty with none.
/// </summary>
public sealed class ReviewPromptPatchSet
{
    /// <summary>The built-in locks: the reviewer brief's run identity and answer contract can be added to, never replaced.</summary>
    public static readonly IReadOnlyList<ReviewAnchorLock> BuiltInLocks =
    [
        new(ReviewPromptTargets.ReviewerBrief, ReviewBriefAnchors.Task, ReviewPromptAnchors.BuiltIn, -2),
        new(ReviewPromptTargets.ReviewerBrief, ReviewBriefAnchors.AnswerFormat, ReviewPromptAnchors.BuiltIn, -2),
    ];

    // Declared after BuiltInLocks: static fields initialise in order.
    public static readonly ReviewPromptPatchSet Empty = new([], BuiltInLocks, new Dictionary<string, IReadOnlyDictionary<string, string>>());

    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _lockHashes;

    public ReviewPromptPatchSet(IReadOnlyList<ReviewPromptPatch> patches, IReadOnlyList<ReviewAnchorLock> locks,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> lockHashes)
    {
        Patches = patches;
        Locks = locks;
        _lockHashes = lockHashes;
    }

    /// <summary>GitHub #177: each layer's <c>sources.lock</c> (per-item hashes and last merged texts), by layer label.</summary>
    public IReadOnlyDictionary<string, ReviewLayerLock> LayerLocks { get; init; } = new Dictionary<string, ReviewLayerLock>(StringComparer.Ordinal);

    /// <summary>GitHub #177: <paramref name="layer"/>'s lock; empty when it has none.</summary>
    public ReviewLayerLock LayerLock(string layer) => LayerLocks.TryGetValue(layer, out var found) ? found : ReviewLayerLock.Empty;

    public IReadOnlyList<ReviewPromptPatch> Patches { get; }

    public IReadOnlyList<ReviewAnchorLock> Locks { get; }

    /// <summary>Lock entries that do not read (a <c>layer.yaml</c> <c>lockAnchors</c> entry that names no anchor): reported, never ignored.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    public bool IsEmpty => Patches.Count == 0;

    /// <summary>The set of <paramref name="bundles"/> (in layer order) and the instance's <c>Review:Layers:LockAnchors</c>.</summary>
    public static ReviewPromptPatchSet From(IReadOnlyList<ReviewBundle> bundles, IEnumerable<string>? instanceLocks = null) =>
        From(bundles, new ReviewLayerSettings { LockAnchors = instanceLocks?.ToList() ?? [] });

    /// <summary>
    /// GitHub #179: the set of <paramref name="bundles"/> under the run's guards (<see cref="ReviewGuardSet"/>): every <c>lockAnchors</c>
    /// guard (the instance's <c>Review:Layers:LockAnchors</c> and each layer's <c>layer.yaml</c>) locks its anchor, and a check a
    /// <c>lockChecks</c> guard locks takes appends and prepends only.
    /// </summary>
    public static ReviewPromptPatchSet From(IReadOnlyList<ReviewBundle> bundles, ReviewLayerSettings? layers)
    {
        var guards = ReviewGuardSet.From(layers, bundles);
        var locks = new List<ReviewAnchorLock>(BuiltInLocks);
        locks.AddRange(guards.AnchorLocks);

        var patches = new List<ReviewPromptPatch>();
        var problems = new List<string>(guards.Problems.Where(p => p.Contains("guards.lockAnchors", StringComparison.Ordinal)));
        var hashes = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var layerLocks = new Dictionary<string, ReviewLayerLock>(StringComparer.Ordinal);
        for (var index = 0; index < bundles.Count; index++)
        {
            var bundle = bundles[index];
            var recorded = ReviewBundleLock.Anchors(bundle.File(ReviewBundleLayout.LockFile));
            if (recorded.Count > 0)
                hashes[bundle.Label] = recorded;
            // GitHub #177: the per-item lock (each patch file's anchors, base hash and last merged texts).
            if (!bundle.Lock.IsEmpty)
                layerLocks[bundle.Label] = bundle.Lock;
            foreach (var (relative, text) in bundle.PatchFiles)
                patches.Add(ReviewPromptPatchFile.Parse(text, bundle.Label, index, relative));
        }

        return patches.Count == 0 && locks.Count == BuiltInLocks.Count && problems.Count == 0
            ? Empty
            : new ReviewPromptPatchSet(patches, locks, hashes) { Problems = problems, LayerLocks = layerLocks, Guards = guards };
    }

    /// <summary>GitHub #179: the run's guards; a <c>lockChecks</c> guard locks every section of the checks it names.</summary>
    public ReviewGuardSet? Guards { get; init; }

    /// <summary>A set of already-resolved patches (the brief's, carried on the reviewer request) under the built-in locks.</summary>
    public static ReviewPromptPatchSet Of(IReadOnlyList<ReviewPromptPatch> patches) =>
        new(patches, BuiltInLocks, new Dictionary<string, IReadOnlyDictionary<string, string>>());

    /// <summary>The patches of <paramref name="target"/>, in layer order (file order within a layer).</summary>
    public IEnumerable<ReviewPromptPatch> For(string target) => Patches
        .Where(p => ReviewPromptTargets.Same(p.Target, target))
        .Select((p, i) => (p, i)).OrderBy(x => x.p.LayerIndex).ThenBy(x => x.i).Select(x => x.p);

    /// <summary>The targets of the check patches, in layer order.</summary>
    public IReadOnlyList<string> CheckTargets() => Patches.Where(p => p.Target.StartsWith(ReviewPromptTargets.CheckPrefix, StringComparison.Ordinal))
        .Select(p => p.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The lock a layer at <paramref name="layerIndex"/> is under for <paramref name="anchor"/>: one a layer above it declared.</summary>
    public ReviewAnchorLock? LockOf(string target, string anchor, int layerIndex) =>
        Locks.FirstOrDefault(l => l.LayerIndex < layerIndex && l.Anchor == anchor && (l.Target is null || ReviewPromptTargets.Same(l.Target, target)))
        // GitHub #179: a locked check's sections take appends and prepends only.
        ?? (target.StartsWith(ReviewPromptTargets.CheckPrefix, StringComparison.Ordinal)
            && Guards?.LockedCheck(target[ReviewPromptTargets.CheckPrefix.Length..], layerIndex) is { } rule
                ? new ReviewAnchorLock(target, anchor, rule.Layer, rule.LayerIndex) { Guard = rule.Describe() }
                : null);

    /// <summary>The hash <paramref name="layer"/>'s <c>sources.lock</c> recorded for the anchor, or null.</summary>
    public string? LockedHash(string layer, string target, string anchor) =>
        _lockHashes.TryGetValue(layer, out var recorded) && recorded.TryGetValue($"{target}#{anchor}", out var hash) ? hash : null;
}

/// <summary>
/// GitHub #176: one prompt being resolved: the upstream texts in layer order and the patches applied over them, layer by layer. A patch
/// applies whole or not at all: an anchor that is missing, or locked against a replace or remove, is a conflict that is recorded,
/// never ignored; the prompt then stays as it was resolved before that patch (the last good prompt) and later patches of it are not
/// applied. An anchor is looked up in the latest text that defines it.
/// </summary>
public sealed class ReviewPromptResolution(string target, ReviewPromptPatchSet set)
{
    private List<(string Name, ReviewPromptDocument Doc)> _documents = [];
    private readonly HashSet<string> _appliedLayers = new(StringComparer.Ordinal);

    public string Target { get; } = target;

    public IReadOnlyList<(string Name, ReviewPromptDocument Doc)> Documents => _documents;

    public List<ReviewPromptPatchRecord> Records { get; } = [];

    public bool Conflicted { get; private set; }

    /// <summary>At least one patch applied.</summary>
    public bool Patched => Records.Any(r => r.Outcome == ReviewPromptPatchRecord.Applied);

    /// <summary>Whether anything is worth recording on the run: a patch was tried, or an upstream text declares anchors.</summary>
    public bool Touched => Records.Count > 0 || _documents.Any(d => d.Doc.HasAnchors);

    public void Add(string name, ReviewPromptDocument doc) => _documents.Add((name, doc));

    /// <summary>A whole copy replaces everything below it (a layer's own template): earlier patches no longer apply to it.</summary>
    public void Replace(string name, ReviewPromptDocument doc) => _documents = [(name, doc)];

    /// <summary>Applies <paramref name="layer"/>'s patches of this prompt (once per layer).</summary>
    public void ApplyLayer(string? layer)
    {
        if (layer is null || !_appliedLayers.Add(layer))
            return;
        foreach (var patch in set.For(Target).Where(p => p.Layer == layer))
            Apply(patch);
    }

    /// <summary>Applies every layer's patches not applied yet, in layer order.</summary>
    public void ApplyRemaining()
    {
        foreach (var layer in set.For(Target).Select(p => p.Layer).Distinct(StringComparer.Ordinal).ToList())
            ApplyLayer(layer);
    }

    /// <summary>Records a patch that cannot apply for a reason outside the text (its check is not defined), as a conflict.</summary>
    public void Refuse(ReviewPromptPatch patch, string problem)
    {
        Conflicted = true;
        Records.Add(new ReviewPromptPatchRecord(Target, patch.Layer, patch.File, "patch", null, ReviewPromptPatchRecord.Conflict)
            { Problem = $"{patch.Layer}: {patch.File}: {problem}" });
        // GitHub #177: the prompt it patches is gone (a check no layer defines now): a conflict; the run uses the last good result.
        var item = new ReviewLayerItemState(patch.Layer, patch.File, ReviewLockItem.PromptKind, ReviewDriftStates.Conflict)
        {
            Target = Target, Parts = [ReviewLayerItemPart.Of(Target, null, null)], Action = ReviewDriftStates.LastGood,
        };
        _items[item.Key] = item;
    }

    public void Apply(ReviewPromptPatch patch)
    {
        if (patch.Problem is { } invalid)
        {
            Conflicted = true;
            Records.Add(new ReviewPromptPatchRecord(Target, patch.Layer, patch.File, "patch", null, ReviewPromptPatchRecord.Invalid) { Problem = invalid });
            return;
        }

        // GitHub #177: the patch file's lock state against the upstream it is applied to, before anything changes.
        var lockFile = set.LayerLock(patch.Layer);
        var item = Track(patch, lockFile);
        if (Conflicted)
        {
            foreach (var op in Ops(patch))
                Records.Add(new ReviewPromptPatchRecord(Target, patch.Layer, patch.File, op.Op, op.Anchor, ReviewPromptPatchRecord.Skipped)
                    { Problem = "not applied: an earlier patch of this prompt conflicted, so the run uses the prompt resolved before it." });
            _items[item.Key] = item with { Action = "left out: an earlier patch of this prompt conflicted; the run uses the last good prompt" };
            return;
        }

        if (patch.Extends)
        {
            if (_documents.Count == 0)
            {
                Refuse(patch, $"'extends: {Target}' has no prompt to extend.");
                return;
            }

            var (name, doc) = _documents[^1];
            var copy = doc.Clone();
            var rendered = copy.Render();
            var gap = rendered.EndsWith("\n\n", StringComparison.Ordinal) || rendered.Length == 0 ? "" : rendered.EndsWith('\n') ? "\n" : "\n\n";
            copy.Sections.Add(ReviewPromptSection.Of(null, "", false, gap + patch.ExtendsBody!.Trim('\n') + "\n", patch.Layer)
                with { PatchedBy = [$"extends by {patch.Layer}"] });
            _documents[^1] = (name, copy);
            Records.Add(new ReviewPromptPatchRecord(Target, patch.Layer, patch.File, "extends", null, ReviewPromptPatchRecord.Applied));
            _items[item.Key] = item with { Action = ReviewLayerDrift.ActionOf(item.State) };
            return;
        }

        var working = _documents.Select(d => (d.Name, Doc: d.Doc.Clone())).ToList();
        var records = new List<ReviewPromptPatchRecord>();
        var conflict = false;
        var kept = new List<string>();
        foreach (var op in patch.Ops)
        {
            var locked = item.Parts.FirstOrDefault(p => p.Name == op.Anchor)?.Locked;
            var (document, index) = Locate(working, op.Anchor);
            if (document < 0)
            {
                conflict = true;
                records.Add(new ReviewPromptPatchRecord(Target, patch.Layer, patch.File, op.Op, op.Anchor, ReviewPromptPatchRecord.Conflict)
                {
                    LockedHash = locked, Drifted = locked is null ? null : true,
                    Problem = $"{patch.Layer}: {patch.File}: anchor '{op.Anchor}' is not in {Target} (the upstream removed or renamed it).",
                });
                continue;
            }

            var section = working[document].Doc.Sections[index];
            if (op.Op is "replace" or "remove" && set.LockOf(Target, op.Anchor, patch.LayerIndex) is { } guard)
            {
                // GitHub #179: a guard refuses this one operation; the section stays as the layers above left it and the patch's other
                // operations (and later patches) still apply.
                records.Add(new ReviewPromptPatchRecord(Target, patch.Layer, patch.File, op.Op, op.Anchor, ReviewPromptPatchRecord.Refused)
                {
                    AnchorLayer = section.Layer, AnchorHash = section.UpstreamHash, LockedHash = locked,
                    Guard = guard.Guard ?? $"{ReviewGuardRules.LockAnchors} {op.Anchor} (built in)", GuardLayer = guard.Layer,
                    Problem = $"{patch.Layer}: {patch.File}: anchor '{op.Anchor}' is locked by {guard.Layer}"
                        + (guard.Guard is { } rule ? $" ({rule})" : "") + $": a lower layer may append or prepend to it, not {op.Op} it; the guard refused this operation.",
                });
                continue;
            }

            // GitHub #177 point 4: the upstream changed a section this patch touches (drifted-touched): the operation applies to the
            // section as last merged (the lock's text) until a merge is accepted; the rest of the prompt follows the new upstream.
            var baseText = section.Text;
            var drifted = locked is not null && !string.Equals(locked, section.UpstreamHash, StringComparison.OrdinalIgnoreCase);
            if (drifted && lockFile.Text(locked) is { } lastMerged)
            {
                baseText = lastMerged;
                kept.Add(op.Anchor);
            }

            var marker = section.Marker.Length > 0 && !section.Marker.EndsWith('\n') ? section.Marker + "\n" : section.Marker;
            working[document].Doc.Sections[index] = section with
            {
                Marker = marker,
                Text = ReviewPromptAnchors.ApplyOp(op.Op, baseText, op.Body),
                PatchedBy = [.. section.PatchedBy, $"{op.Op} by {patch.Layer}"],
            };
            records.Add(new ReviewPromptPatchRecord(Target, patch.Layer, patch.File, op.Op, op.Anchor, ReviewPromptPatchRecord.Applied)
            {
                AnchorLayer = section.Layer, AnchorHash = section.UpstreamHash, LockedHash = locked,
                Drifted = locked is null ? null : drifted,
                KeptLastMerged = kept.Contains(op.Anchor) ? true : null,
            });
        }

        if (conflict)
        {
            Conflicted = true;
            Records.AddRange(records.Select(r => r.Outcome == ReviewPromptPatchRecord.Applied
                ? r with { Outcome = ReviewPromptPatchRecord.Skipped, Problem = "not applied: another operation of this patch conflicted.", KeptLastMerged = null }
                : r));
            _items[item.Key] = item with { Action = ReviewDriftStates.LastGood };
            return;
        }

        _documents = working;
        Records.AddRange(records);
        var refused = records.Where(r => r.Outcome == ReviewPromptPatchRecord.Refused).Select(r => $"{r.Op} {r.Anchor}").ToList();
        _items[item.Key] = item with
        {
            Action = (item.State == ReviewDriftStates.DriftedTouched && kept.Count > 0
                ? $"{ReviewDriftStates.KeptLastMerged} ({string.Join(", ", kept)})"
                : ReviewLayerDrift.ActionOf(item.State))
                + (refused.Count > 0 ? $"; guards refused {string.Join(", ", refused)}" : ""),
        };
    }

    private readonly Dictionary<string, ReviewLayerItemState> _items = new(StringComparer.Ordinal);

    /// <summary>GitHub #177: each patch file's lock state for this prompt, in the order the patches were applied.</summary>
    public IReadOnlyList<ReviewLayerItemState> Items => _items.Values.ToList();

    /// <summary>
    /// GitHub #177: a patch file's lock state: each anchor it names against the section that defines it now (the latest text that
    /// defines it), the document's identity against the lock's base hash, and the layer that wrote it.
    /// </summary>
    private ReviewLayerItemState Track(ReviewPromptPatch patch, ReviewLayerLock lockFile)
    {
        var item = lockFile.Item(patch.File);
        var parts = new List<ReviewLayerItemPart>();
        ReviewPromptDocument? located = null;
        string? layer = null;
        foreach (var op in patch.Ops)
        {
            var locked = item?.Part(op.Anchor) ?? lockFile.AnchorHash(Target, op.Anchor) ?? set.LockedHash(patch.Layer, Target, op.Anchor);
            var (document, index) = Locate(_documents, op.Anchor);
            if (document >= 0)
            {
                located ??= _documents[document].Doc;
                layer ??= _documents[document].Doc.Sections[index].Layer;
            }

            parts.Add(ReviewLayerItemPart.Of(op.Anchor, locked, document < 0 ? null : _documents[document].Doc.Sections[index].UpstreamHash));
        }

        located ??= patch.Extends && _documents.Count > 0 ? _documents[^1].Doc : null;
        var hash = located is null ? null : ReviewLayerDrift.DocHash(located);
        return new ReviewLayerItemState(patch.Layer, patch.File, ReviewLockItem.PromptKind,
            ReviewLayerDrift.StateOf(item is not null || parts.Any(p => p.Locked is not null), parts, item?.BaseHash, hash))
        {
            Target = Target, BaseLayer = layer ?? item?.BaseLayer, LockedHash = item?.BaseHash, Hash = hash, Parts = parts,
        };
    }

    private static IEnumerable<ReviewPromptPatchOp> Ops(ReviewPromptPatch patch) =>
        patch.Extends ? [new ReviewPromptPatchOp("extends", "", "")] : patch.Ops;

    private static (int Document, int Section) Locate(List<(string Name, ReviewPromptDocument Doc)> documents, string anchor)
    {
        for (var d = documents.Count - 1; d >= 0; d--)
        {
            if (documents[d].Doc.Find(anchor) is >= 0 and var s)
                return (d, s);
        }

        return (-1, -1);
    }

    /// <summary>Point 4: every anchored or patched section of the resolved prompt, with the layer that wrote it and who patched it.</summary>
    public IReadOnlyList<ReviewPromptSectionProvenance> Provenance() => _documents
        .SelectMany(d => d.Doc.Sections.Where(s => s.Anchor is not null || s.PatchedBy.Count > 0))
        .Select(s => new ReviewPromptSectionProvenance(s.Anchor, s.Layer, s.PatchedBy, ReviewPromptAnchors.Hash(s.Text)))
        .ToList();

    public ReviewPromptStampEntry Entry() => new(Target, Provenance(), [.. Records]) { Conflict = Conflicted, Items = Items };
}

/// <summary>GitHub #176: the anchors of the built-in reviewer brief, in order (the empty ones are insertion points for patches).</summary>
public static class ReviewBriefAnchors
{
    public const string Task = "task";
    public const string ReadOnly = "read-only";
    public const string HowToReview = "how-to-review";
    public const string DoNotFlag = "do-not-flag";
    public const string SeverityRubric = "severity-rubric";
    public const string AnswerFormat = "answer-format";

    public static readonly IReadOnlyList<string> All = [Task, ReadOnly, HowToReview, DoNotFlag, SeverityRubric, AnswerFormat];
}

/// <summary>
/// GitHub #176 point 5: the per-anchor hashes Antiphon records in a layer's <c>sources.lock</c> (<c>anchors</c>): for each anchor the
/// layer's patches name, the hash of that section in the parent it was merged onto. A later upstream change to another section leaves
/// these hashes alone, so only a change to a patched section (or its removal) reads as drift.
/// </summary>
public static class ReviewPromptLockHashes
{
    /// <param name="layerFiles">The layer's files (its <c>prompts/*.patch.md</c> are read).</param>
    /// <param name="parentFiles">The parent bundle's files at the commit the layer is merged onto.</param>
    public static IReadOnlyDictionary<string, string> Of(IReadOnlyDictionary<string, string> layerFiles, IReadOnlyDictionary<string, string> parentFiles)
    {
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (relative, text) in layerFiles.Where(f => ReviewPromptPatchFile.IsPatch(f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var patch = ReviewPromptPatchFile.Parse(text, "layer", 0, relative);
            if (patch.Problem is not null || patch.Extends || Upstream(patch.Target, parentFiles) is not { } upstream)
                continue;
            foreach (var op in patch.Ops)
            {
                if (upstream.Find(op.Anchor) is >= 0 and var index)
                    hashes[$"{patch.Target}#{op.Anchor}"] = upstream.Sections[index].UpstreamHash;
            }
        }

        return hashes;
    }

    /// <summary>The upstream text of <paramref name="target"/> in a parent bundle (the built-in brief for <c>reviewer-brief</c>).</summary>
    internal static ReviewPromptDocument? Upstream(string target, IReadOnlyDictionary<string, string> parentFiles)
    {
        if (target == ReviewPromptTargets.ReviewerBrief)
            return DelegationReviewAgentRunner.CanonicalBrief();
        if (ReviewDeckPrompts.IsDeckTarget(target))
            return ReviewDeckPrompts.UpstreamDocument(target, parentFiles);
        if (target == ReviewPromptTargets.Reviewer)
            return parentFiles.GetValueOrDefault(ReviewBundleLayout.ReviewerPrompt) is { } reviewer ? ReviewPromptAnchors.Parse(reviewer, "parent") : null;
        if (target.StartsWith(ReviewPromptTargets.TemplatePrefix, StringComparison.Ordinal))
            return parentFiles.GetValueOrDefault($"{ReviewBundleLayout.PromptsFolder}{target[ReviewPromptTargets.TemplatePrefix.Length..]}.tpl") is { } template
                ? ReviewPromptAnchors.Parse(template, "parent") : null;
        var id = target[ReviewPromptTargets.CheckPrefix.Length..];
        foreach (var (relative, text) in parentFiles.Where(f => f.Key.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal)))
        {
            if (string.Equals(ReviewCheckParser.Parse(text, relative).Check?.Id, id, StringComparison.OrdinalIgnoreCase))
                return ReviewPromptAnchors.Parse(text, "parent", ReviewPromptAnchors.CheckHeading);
        }

        return null;
    }
}

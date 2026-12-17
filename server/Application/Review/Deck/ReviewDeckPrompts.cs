using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #220: one part of the deck prompt as the deck records it: the part (<c>style</c> or <c>slide</c>), the file, the layer that
/// supplied it (its label and kind), the hash of the text the model was given and whether a patch changed it.
/// </summary>
public sealed record ReviewDeckPromptPart(string Part, string File, string Layer, string LayerKind, string Hash, bool Patched);

/// <summary>GitHub #220: the deck prompt version and the layer that supplied each part, stored on the story.</summary>
public sealed record ReviewDeckPromptStamp(string Version, IReadOnlyList<ReviewDeckPromptPart> Parts);

/// <summary>
/// GitHub #220: the deck prompt for one kind after the layers resolve. With no layer file and no patch, <see cref="Instructions"/> and
/// <see cref="Version"/> are the built-in ones (<see cref="ReviewDeckKinds.PromptVersionOf"/>), so a stored deck stays fresh.
/// </summary>
public sealed record ReviewDeckPrompt(string Kind, string Instructions, string Version, bool StyleChanged, bool SlideChanged, string StyleText,
    ReviewDeckPromptStamp Stamp)
{
    public bool Changed => StyleChanged || SlideChanged || Outline is not null || QuestionMode != ReviewDeckQuestions.Both || !FindingsChip;

    /// <summary>GitHub #316: what the deck seeds as questions (<c>deck.questions</c>; a reviewer outline without questions seeds none).</summary>
    public string QuestionMode { get; init; } = ReviewDeckQuestions.Both;

    /// <summary>GitHub #316: whether the deck's PR block shows the verified-findings chip (<c>deck.findingsChip</c>).</summary>
    public bool FindingsChip { get; init; } = true;

    /// <summary>GitHub #314: the layer's slide set and order for this kind (<c>deck.outlines</c>); null keeps the built-in slides.</summary>
    public IReadOnlyList<ReviewDeckOutlineSlide>? Outline { get; init; }

    internal int DiffChars { get; init; } = ReviewDeckPolicySettings.DefaultDiffChars;

    internal ReviewPromptStampEntry? StyleEntry { get; init; }

    internal ReviewPromptStampEntry? SlideEntry { get; init; }

    /// <summary>
    /// GitHub #313: when a layer changed the slide file, its per-call sections by anchor (<c>outline</c>, <c>slide-summary</c>,
    /// <c>slide-flows</c>, ...); empty otherwise.
    /// </summary>
    internal IReadOnlyDictionary<string, string> CallSections { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>GitHub #313: the rest of a changed slide file (its sections that name no call); null when the slide is built in.</summary>
    internal string? SlideGuidance { get; init; }

    /// <summary>GitHub #313: the layer that supplied the slide file.</summary>
    internal string SlideLayer { get; init; } = ReviewPromptAnchors.BuiltIn;

    /// <summary>Records the resolved style and slide on the run's config stamp when a layer file or a patch supplied them.</summary>
    public void Record(ReviewWalk walk)
    {
        if (StyleEntry is not null)
            walk.RecordPrompt(StyleEntry);
        if (SlideEntry is not null)
            walk.RecordPrompt(SlideEntry);
    }
}

/// <summary>
/// GitHub #220: deck prompt and style guide, resolved through the same layers as the other prompts. Files, lowest first (later wins):
/// the instance folder (<see cref="ReviewLayerSettings.DeckPromptsPath"/>), then org (company), team, facet and the repo's
/// <c>.antiphon/review</c> at the base SHA. A whole file replaces the layers below it; <c>*.patch.md</c> patches the result by anchor
/// (<c>claims</c> on the style, <c>task</c> on the slide). The built-in text is today's deck instructions, so an empty stack leaves them
/// byte for byte.
/// </summary>
public static class ReviewDeckPrompts
{
    public const string Folder = "prompts/pr-deck/";
    public const string StyleTarget = "pr-deck/style";
    public const string SlidePrefix = "pr-deck/slide-";
    public const string StylePart = "style";
    public const string SlidePart = "slide";
    public const string ClaimsAnchor = "claims";
    public const string TaskAnchor = "task";

    /// <summary>GitHub #313: the slide file's section for the outline call of an outline-first deck.</summary>
    public const string OutlineSection = "outline";

    /// <summary>GitHub #313: the prefix of the slide file's section for writing or regenerating one slide (<c>slide-summary</c>, <c>slide-flows</c>).</summary>
    public const string CallSectionPrefix = "slide-";

    // Only the outline and model-written sections in ReviewDeckBuilder.SectionOf have their own calls.
    // Other anchors, including names like slide-guidance, remain part of the shared instructions.
    private static bool IsCallSection(string anchor) => anchor is OutlineSection
        or "slide-summary" or "slide-flows" or "slide-questions" or "slide-rollout"
        or "slide-config" or "slide-rollback" or "slide-watch" or "slide-story";

    /// <summary>
    /// GitHub #313: an outline, write or regenerate call's instructions. <paramref name="builtIn"/> keeps its marker and its answer shape
    /// (the engine parses that shape), with the resolved style as before. When a layer changed the slide file, its guidance follows: the
    /// section named for <paramref name="call"/> (<see cref="OutlineSection"/> or <c>slide-&lt;section&gt;</c>), or else the rest of the
    /// slide file. An unchanged slide leaves the instructions byte for byte.
    /// </summary>
    public static string ForCall(string builtIn, ReviewDeckPrompt? prompt, string call)
    {
        var text = WithStyle(builtIn, prompt);
        // GitHub #314: the layer's outline: the slides and which fields stay empty (outline call), or the slide's word limit.
        if (prompt?.Outline is { } outline && ReviewDeckOutline.CallNote(outline, prompt.Kind, call) is { } note)
            text = $"{text.TrimEnd()}\n{note}\n";
        if (prompt is not { SlideChanged: true })
            return text;
        var guidance = prompt.CallSections.GetValueOrDefault(call) ?? prompt.SlideGuidance;
        if (string.IsNullOrWhiteSpace(guidance))
            return text;
        return $"{text.TrimEnd()}\n\nThe deck's own instructions follow ({FileOf(SlidePrefix + prompt.Kind)} from {prompt.SlideLayer}). Follow what they say "
            + "about this deck's content, emphasis and wording; answer only in the shape given above, not a shape they give for the whole deck.\n"
            + guidance.Trim() + "\n";
    }

    private const string InstanceKind = "instance";

    /// <summary>A whole deck prompt file (<c>prompts/pr-deck/style.md</c> or <c>slide-&lt;kind&gt;.md</c>), not a patch.</summary>
    public static bool IsDeckPromptFile(string? relative)
    {
        if (string.IsNullOrEmpty(relative) || !relative.StartsWith(Folder, StringComparison.Ordinal)
            || !relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || relative.EndsWith(".patch.md", StringComparison.OrdinalIgnoreCase))
            return false;
        var name = relative[Folder.Length..];
        if (name.Length == 0 || name.Contains('/') || name.Contains('\\'))
            return false;
        if (name.Equals("style.md", StringComparison.OrdinalIgnoreCase))
            return true;
        return name.StartsWith("slide-", StringComparison.OrdinalIgnoreCase) && KindOfSlideFile(name) is not null;
    }

    /// <summary>The canonical target a deck prompt file names, or null when <paramref name="relative"/> is not one.</summary>
    public static string? TargetOf(string relative) => IsDeckPromptFile(relative) ? TargetOfName(relative[Folder.Length..]) : null;

    /// <summary><c>prompts/&lt;target&gt;.md</c> for a canonical deck target.</summary>
    public static string FileOf(string target) => ReviewBundleLayout.PromptsFolder + target + ".md";

    /// <summary>A deck prompt target (<c>pr-deck/style</c> or <c>pr-deck/slide-&lt;kind&gt;</c> for a known kind).</summary>
    public static bool IsDeckTarget(string? target) => CanonicalTarget(target) is not null;

    /// <summary>The canonical deck target <paramref name="target"/> names, or null.</summary>
    public static string? CanonicalTarget(string? target)
    {
        if (string.Equals(target, StyleTarget, StringComparison.OrdinalIgnoreCase))
            return StyleTarget;
        if (target is not null && target.StartsWith(SlidePrefix, StringComparison.OrdinalIgnoreCase)
            && ReviewDeckKinds.Find(target[SlidePrefix.Length..]) is { } kind)
            return SlidePrefix + kind.Id;
        return null;
    }

    /// <summary>The built-in document of a deck target (one anchor), or null when it names none.</summary>
    public static ReviewPromptDocument? BuiltInDocument(string target) => CanonicalTarget(target) switch
    {
        StyleTarget => Document(ClaimsAnchor, ReviewDeckBuilder.Rules),
        { } slide when slide.StartsWith(SlidePrefix, StringComparison.Ordinal) => Document(TaskAnchor, BuiltInInstructions(slide[SlidePrefix.Length..])),
        _ => null,
    };

    /// <summary>The parent's file for <paramref name="target"/>, else the built-in document.</summary>
    public static ReviewPromptDocument? UpstreamDocument(string target, IReadOnlyDictionary<string, string> parentFiles)
    {
        if (CanonicalTarget(target) is not { } canonical)
            return null;
        var file = FileOf(canonical);
        return parentFiles.TryGetValue(file, out var text) && !string.IsNullOrWhiteSpace(text)
            ? ReviewPromptAnchors.Parse(text, "parent")
            : BuiltInDocument(canonical);
    }

    /// <summary>Today's instructions for <paramref name="kind"/> (the text a deck sends when no layer changes it).</summary>
    public static string BuiltInInstructions(string kind) =>
        ReviewDeckKinds.IsMulti(kind) ? ReviewDeckMulti.BuiltInText(kind) : ReviewDeckBuilder.BuiltInText(kind);

    /// <summary>
    /// Resolves <paramref name="kind"/> over <paramref name="bundles"/> (later wins) under optional instance files. Empty inputs return
    /// the built-in prompt and its version.
    /// </summary>
    public static ReviewDeckPrompt Resolve(string kind, IReadOnlyList<ReviewBundle>? bundles = null, IReadOnlyDictionary<string, string>? instanceFiles = null,
        int? diffChars = null, ReviewDeckPolicySettings? deck = null)
    {
        var id = ReviewDeckKinds.Find(kind)?.Id ?? (string.IsNullOrWhiteSpace(kind) ? ReviewDeckKinds.Reviewer : kind);
        var ordered = new List<ReviewBundle>();
        if (instanceFiles is { Count: > 0 })
            ordered.Add(InstanceBundle(instanceFiles));
        if (bundles is { Count: > 0 })
            ordered.AddRange(bundles);

        var patches = ReviewPromptPatchSet.From(ordered);
        var style = ResolvePart(StyleTarget, FileOf(StyleTarget), Document(ClaimsAnchor, ReviewDeckBuilder.Rules), ReviewDeckBuilder.Rules, ordered, patches);
        var slideFile = FileOf(SlidePrefix + id);
        var builtInSlide = BuiltInInstructions(id);
        var slide = ResolvePart(SlidePrefix + id, slideFile, Document(TaskAnchor, builtInSlide), builtInSlide, ordered, patches);
        var styleChanged = style.Text != ReviewDeckBuilder.Rules;
        var slideChanged = slide.Text != builtInSlide;
        var instructions = styleChanged || slideChanged ? Compose(id, slide.Text, style.Text) : builtInSlide;
        // GitHub #314: a layer's outline follows the instructions, so the model knows the slides, and changes the version (the cache key).
        var outline = ReviewDeckOutline.Of(deck, id);
        if (outline is not null)
            instructions = $"{instructions.TrimEnd()}\n{ReviewDeckOutline.Note(outline, id)}\n";
        // GitHub #316: what a reviewer deck seeds as questions, and whether its PR block shows the findings chip. Both change the version.
        var questions = id == ReviewDeckKinds.Reviewer ? ReviewDeckQuestions.Parse(deck?.Questions) ?? ReviewDeckQuestions.Both : ReviewDeckQuestions.Both;
        var noQuestionsSlide = outline is not null && id == ReviewDeckKinds.Reviewer && outline.All(s => s.Slide != ReviewDeckOutline.Questions);
        if (noQuestionsSlide)
            questions = ReviewDeckQuestions.None;
        else if (ReviewDeckQuestions.Note(questions) is { } questionsNote)
            instructions = $"{instructions.TrimEnd()}\n{questionsNote}\n";
        var findingsChip = deck?.FindingsChip != false;
        var versionInput = findingsChip ? instructions : instructions + "\nfindings-chip: off";
        // GitHub #313: the changed slide file's per-call sections, and the rest of it, for the outline, write and regenerate calls.
        var callSections = new Dictionary<string, string>(StringComparer.Ordinal);
        string? guidance = null;
        if (slideChanged)
        {
            var shared = new StringBuilder();
            foreach (var section in slide.Sections)
            {
                if (section.Anchor is { } anchor && IsCallSection(anchor))
                    callSections[anchor] = section.Text;
                else
                    shared.Append(section.Text);
            }
            guidance = shared.ToString();
            // Rendering strips the anchors. Moving identical text between calls must still invalidate the cached deck.
            if (!ReviewDeckKinds.IsMulti(id))
                versionInput += "\n" + JsonSerializer.Serialize(new { guidance, callSections, style = style.Text });
        }

        var version = styleChanged || slideChanged || outline is not null || questions != ReviewDeckQuestions.Both || !findingsChip
            ? VersionOf(id, versionInput, diffChars)
            : ReviewDeckKinds.PromptVersionWithBudget(id, diffChars);
        return new ReviewDeckPrompt(id, instructions, version, styleChanged, slideChanged, style.Text,
            new ReviewDeckPromptStamp(version, [style.Part, slide.Part]))
        {
            DiffChars = diffChars ?? ReviewDeckPolicySettings.DefaultDiffChars,
            StyleEntry = style.Entry,
            SlideEntry = slide.Entry,
            CallSections = callSections,
            SlideGuidance = guidance,
            SlideLayer = slide.Part.Layer,
            Outline = outline,
            QuestionMode = questions,
            FindingsChip = findingsChip,
        };
    }

    /// <summary>The run's deck prompt: instance folder, then the bundles stamped on the run. A host failure is the caller's to catch.</summary>
    public static async Task<ReviewDeckPrompt> ForWalkAsync(ReviewWalk walk, string kind, CancellationToken ct)
    {
        var files = InstanceFiles(walk.Services);
        var bundles = await walk.BundlesAsync(ct);
        var deck = ReviewDeckSteps.DeckPolicy(walk);
        return Resolve(kind, bundles, files, deck?.DiffChars, deck);
    }

    /// <summary>The instance deck-prompt folder (<see cref="ReviewLayerSettings.DeckPromptsPath"/>); empty when it is unset or unreadable.</summary>
    public static IReadOnlyDictionary<string, string> InstanceFiles(IServiceProvider services) =>
        ReadInstanceFolder((services.GetService<IOptions<ReviewSettings>>()?.Value.Layers)?.DeckPromptsPath);

    /// <summary>
    /// Reads <paramref name="folder"/> as deck prompt files. A folder that itself holds <c>style.md</c> is the <c>prompts/pr-deck</c> directory;
    /// otherwise <c>prompts/pr-deck</c> under it is. A missing or unreadable folder is empty, and a path that escapes the folder is left out.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReadInstanceFolder(string? folder)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(folder))
            return files;
        try
        {
            var root = Path.GetFullPath(folder);
            if (!Directory.Exists(root))
                return files;
            var nested = Path.Combine(root, "prompts", "pr-deck");
            var direct = File.Exists(Path.Combine(root, "style.md")) || Directory.EnumerateFiles(root, "slide-*.md").Any()
                || Directory.EnumerateFiles(root, "*.patch.md").Any();
            if (direct)
                ReadDirectory(root, root, files);
            else if (Directory.Exists(nested))
                ReadDirectory(nested, nested, files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new SortedDictionary<string, string>(StringComparer.Ordinal);
        }

        return files;
    }

    /// <summary>
    /// The instructions with the resolved style in place of the built-in rules, when the style changed. Unchanged, or a null prompt,
    /// returns <paramref name="instructions"/> itself (the incremental and slide prompts stay byte for byte).
    /// </summary>
    public static string WithStyle(string instructions, ReviewDeckPrompt? prompt) =>
        prompt is not { StyleChanged: true } ? instructions : Compose(prompt.Kind, instructions, prompt.StyleText);

    /// <summary>Puts <paramref name="styleText"/> where the built-in rules sit, or appends it when the slide names none.</summary>
    public static string Compose(string kind, string slideText, string styleText)
    {
        var builtIn = BuiltInInstructions(kind);
        if (slideText == builtIn && (styleText == ReviewDeckBuilder.Rules || styleText == ReviewDeckMulti.MultiRules))
            return builtIn;
        if (styleText == ReviewDeckBuilder.Rules)
            return slideText;
        if (slideText.Contains(ReviewDeckBuilder.Rules, StringComparison.Ordinal))
            return slideText.Replace(ReviewDeckBuilder.Rules, styleText, StringComparison.Ordinal);
        if (slideText.Contains(ReviewDeckMulti.MultiRules, StringComparison.Ordinal))
            return slideText.Replace(ReviewDeckMulti.MultiRules, styleText, StringComparison.Ordinal);
        if (styleText.Length > 0 && !slideText.Contains(styleText, StringComparison.Ordinal))
            return slideText.TrimEnd() + "\n\n" + styleText.Trim() + "\n";
        return slideText;
    }

    private static void ReadDirectory(string directory, string root, IDictionary<string, string> files)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = Folder + Path.GetFileName(full);
            if (!IsDeckPromptFile(relative) && !ReviewPromptPatchFile.IsPatch(relative))
                continue;
            var text = File.ReadAllText(full);
            if (text.Length <= ReviewBundleReader.MaxFileChars)
                files[relative] = text;
        }
    }

    private static ReviewBundle InstanceBundle(IReadOnlyDictionary<string, string> files) =>
        new(InstanceKind, "local", ReviewHost.Local, "", "", "local", true, null, files, []);

    private sealed record PartResolution(ReviewDeckPromptPart Part, string Text, ReviewPromptStampEntry? Entry, IReadOnlyList<ReviewPromptSection> Sections);

    private static PartResolution ResolvePart(string target, string file, ReviewPromptDocument builtIn, string builtInText,
        IReadOnlyList<ReviewBundle> ordered, ReviewPromptPatchSet patches)
    {
        var resolution = new ReviewPromptResolution(target, patches);
        resolution.Add(ReviewPromptAnchors.BuiltIn, builtIn);
        var layer = ReviewPromptAnchors.BuiltIn;
        var layerKind = "system";
        var replaced = false;
        foreach (var bundle in ordered)
        {
            if (bundle.File(file) is { } text)
            {
                resolution.Replace(bundle.Label, ReviewPromptAnchors.Parse(text, bundle.Label));
                layer = bundle.Label;
                layerKind = bundle.Kind;
                replaced = true;
            }

            resolution.ApplyLayer(bundle.Label);
        }

        if (!replaced && resolution.Patched)
        {
            var last = resolution.Records.LastOrDefault(r => r.Outcome == ReviewPromptPatchRecord.Applied);
            if (last is not null)
            {
                layer = last.Layer;
                layerKind = ordered.FirstOrDefault(b => b.Label == last.Layer)?.Kind ?? layerKind;
            }
        }

        var rendered = resolution.Documents.Count == 0 ? builtInText : resolution.Documents[^1].Doc.Render();
        var part = new ReviewDeckPromptPart(target == StyleTarget ? StylePart : SlidePart, file, layer, layerKind,
            ReviewPromptAnchors.Hash(rendered), resolution.Patched);
        return new PartResolution(part, rendered, replaced || resolution.Patched ? resolution.Entry() : null,
            resolution.Documents.Count == 0 ? builtIn.Sections : resolution.Documents[^1].Doc.Sections);
    }

    private static ReviewPromptDocument Document(string anchor, string body) =>
        ReviewPromptAnchors.Parse($"<!-- @section: {anchor} -->\n{body}", ReviewPromptAnchors.BuiltIn);

    private static string? KindOfSlideFile(string name)
    {
        var id = name["slide-".Length..^".md".Length];
        return ReviewDeckKinds.Find(id)?.Id;
    }

    private static string? TargetOfName(string name) =>
        name.Equals("style.md", StringComparison.OrdinalIgnoreCase) ? StyleTarget
        : KindOfSlideFile(name) is { } kind ? SlidePrefix + kind : null;

    // The selection and context contracts affect per-PR decks even when a layer replaces all the instructions.
    internal static string VersionOf(string kind, string instructions, int? diffChars, bool builtIn = false)
    {
        var prefix = builtIn && kind == ReviewDeckKinds.Reviewer ? "" : kind + "-";
        var input = ReviewDeckKinds.IsMulti(kind) ? instructions
            : FormattableString.Invariant($"ranked-diff-v1:{diffChars ?? ReviewDeckPolicySettings.DefaultDiffChars}\ndeck-context-v2\n{instructions}");
        return $"v{ReviewDeckSchema.Version}-{prefix}{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..12]}";
    }
}

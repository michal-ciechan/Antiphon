using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #181: where one piece of a final prompt came from.</summary>
public static class ReviewFinalPromptKinds
{
    public const string BuiltIn = "built-in";
    public const string Instance = "instance";
    public const string Run = "run";
    public const string Patch = "patch";
    public const string TemplateVariable = "template-variable";
    public const string Generated = "generated";

    /// <summary>The kind of the layer <paramref name="label"/> names: built-in, instance, org, team, facet, repo or run.</summary>
    public static string OfLayer(string? label) => ReviewEffectiveConfig.KindOf(label) switch
    {
        ReviewEffectiveConfig.SystemLayer => BuiltIn,
        var kind => kind,
    };
}

/// <summary>GitHub #181: the parts of a final prompt as a model call carries them.</summary>
public static class ReviewFinalPromptParts
{
    public const string System = "system";
    public const string SharedPrefix = "shared-prefix";
    public const string GroupTail = "group-tail";
    public const string UserMessage = "user-message";
    public const string Turns = "turns";

    /// <summary>GitHub #181 follow-up: a System One decision call's state (its <c>state</c> field, decoded).</summary>
    public const string State = "state";

    /// <summary>GitHub #181 follow-up: one System One question's instructions (<c>questions.&lt;name&gt;.instructions</c>, decoded).</summary>
    public const string Question = "question";

    /// <summary>GitHub #181 follow-up: one System One question's allowed values or levels (<c>questions.&lt;name&gt;.criteria</c>), one per line.</summary>
    public const string Criteria = "criteria";
}

/// <summary>
/// GitHub #181: one piece of a final prompt and its source: <see cref="Kind"/> is <c>built-in</c>, <c>instance</c>, <c>org</c>, <c>team</c>,
/// <c>facet</c>, <c>repo</c>, <c>run</c>, <c>patch</c> (an anchored patch, #176), <c>template-variable</c> (built-in text with the run's values) or
/// <c>generated</c> (the pull request, the pack diff, the context plan); <see cref="Layer"/> is the layer that wrote it and <see cref="SetBy"/> the
/// one whose text the call carries (the last patcher, else the writer), with the file and commit it came from. <see cref="Target"/> and
/// <see cref="Anchor"/> name the prompt section a change request on this piece changes; <see cref="Guard"/> is the guard that locks it.
/// </summary>
public sealed record ReviewFinalPromptSection(string Text, string Kind, string Source)
{
    public string? Layer { get; init; }
    public string? SetBy { get; init; }
    public string? Anchor { get; init; }
    public IReadOnlyList<string> PatchedBy { get; init; } = [];
    public string? Target { get; init; }
    public string? File { get; init; }
    public string? Link { get; init; }
    public string? Commit { get; init; }
    public string? CommitLink { get; init; }
    public int Tokens { get; init; }
    public string? Guard { get; init; }
}

/// <summary>
/// GitHub #181: one part of a final prompt (<c>system</c>, <c>shared-prefix</c>, <c>group-tail</c>, <c>user-message</c>, <c>turns</c>): its text as
/// sent, whether it ends at a cache breakpoint (#162, #173), its token estimate, where it sits in the stored request (<see cref="RequestPath"/>)
/// and its sections, which join to <see cref="Text"/> byte for byte.
/// </summary>
public sealed record ReviewFinalPromptPart(string Part, string Text, IReadOnlyList<ReviewFinalPromptSection> Sections)
{
    public bool CacheBreakpoint { get; init; }
    public int Tokens { get; init; }

    /// <summary>
    /// Where the part sits in the stored request: a field path (<c>system[0].text</c>, <c>messages[0].content</c>), or a JSON pointer
    /// (<c>/questions/reach/instructions</c>) for a System One body's decoded fields.
    /// </summary>
    public string? RequestPath { get; init; }

    /// <summary>GitHub #181 follow-up: the question a <c>question</c> or <c>criteria</c> part belongs to.</summary>
    public string? Name { get; init; }
}

/// <summary>
/// GitHub #181 follow-up: where the answer of an execution served from the model cache (#118) was first made, so whose prompt is shown:
/// the entry's key and date, and the run, execution and call that made it (null when that run is gone or the viewer may not read it).
/// <see cref="PromptFrom"/> is <c>origin-call</c> (the parts are that call's stored request), <c>reconstructed</c> (rebuilt from this
/// execution's stored pack) or <c>none</c> (no prompt could be read; the execution is still listed).
/// </summary>
public sealed record ReviewFinalPromptCacheOrigin(string? Key, string PromptFrom)
{
    public const string OriginCall = "origin-call";
    public const string Reconstructed = "reconstructed";
    public const string None = "none";

    public DateTime? CachedAt { get; init; }
    public Guid? RunId { get; init; }
    public Guid? ExecutionId { get; init; }
    public Guid? CallId { get; init; }
    public string? NodeId { get; init; }
    public string? ItemKey { get; init; }
    public int? Iteration { get; init; }
}

/// <summary>GitHub #181: another model call of the same node execution (a later turn of a tool loop, a fallback).</summary>
public sealed record ReviewFinalPromptCall(Guid CallId, int Sequence, string? Kind, string? Model, string? RequestUrl);

/// <summary>
/// GitHub #181: the final prompt of one node (a reviewer group, a decision or completion call): its parts down to the text sent.
/// <see cref="Source"/> says what it was read from: <c>call-request</c> (the stored request body, #171), <c>input</c> (the stored prompt of a
/// transport that keeps no call record), <c>reconstructed</c> (rebuilt from the stored pack, as the transport builds it), <c>cache-hit</c>
/// (answered from the model cache: the prompt of the call that first made the answer, see <see cref="CacheOrigin"/>) or <c>preview</c>
/// (what a run would send now). <see cref="MatchesRequest"/> is true when every part's sections join to the request's text byte for byte.
/// </summary>
public sealed record ReviewFinalPrompt(string Key, string NodeId, string Source, IReadOnlyList<ReviewFinalPromptPart> Parts)
{
    public const string CacheHitSource = "cache-hit";

    /// <summary>GitHub #181 follow-up: for a <c>cache-hit</c>, where the answer and the prompt shown came from.</summary>
    public ReviewFinalPromptCacheOrigin? CacheOrigin { get; init; }

    public string? Group { get; init; }
    public Guid? ExecutionId { get; init; }
    public int? Iteration { get; init; }
    public int? Attempt { get; init; }
    public Guid? CallId { get; init; }
    public string? CallKind { get; init; }
    public string? Transport { get; init; }
    public string? Dialect { get; init; }
    public string? Model { get; init; }
    public IReadOnlyList<string> CheckIds { get; init; } = [];
    public int Tokens { get; init; }
    public string Hash { get; init; } = "";
    public bool? MatchesRequest { get; init; }
    public string? RequestUrl { get; init; }
    public ReviewModelCallUsage? Usage { get; init; }
    public IReadOnlyList<ReviewFinalPromptCall> OtherCalls { get; init; } = [];
    public IReadOnlyList<string> Problems { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public string Text => string.Concat(Parts.Select(p => p.Text));
}

/// <summary>
/// GitHub #181: the final prompts of a run (<see cref="Mode"/> <c>run</c>, from its stored calls) or of a preview (<c>preview</c>: what a run
/// would send now), with the layer stack they were labelled from (#178) and the prompt change requests recorded for the run or repo.
/// </summary>
public sealed class ReviewFinalPromptsDto
{
    public required string Mode { get; init; }
    public Guid? RunId { get; init; }
    public required ReviewHost Host { get; init; }
    public required string Repo { get; init; }
    public string? BaseSha { get; init; }
    public string? ConfigHash { get; init; }
    public required IReadOnlyList<ReviewEffectiveLayer> Layers { get; init; }
    public required IReadOnlyList<ReviewFinalPrompt> Prompts { get; init; }
    public IReadOnlyList<ReviewPromptChangeDto> ChangeRequests { get; init; } = [];
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>GitHub #181: a reviewer group to preview (its key and checks); the run's groups, or the active checks grouped, when none is given.</summary>
public sealed record ReviewFinalPromptGroup(string Key, IReadOnlyList<string> CheckIds, string? Tier = null);

/// <summary>
/// GitHub #181: <c>POST /api/review-config/prompts</c>: the final prompts a run of <see cref="Preview"/>'s repo would send now. <see cref="Groups"/>
/// names the reviewer groups; with <see cref="RunId"/> and no groups, that run's latest groups.
/// </summary>
public sealed record ReviewFinalPromptPreviewRequest(ReviewConfigPreviewRequest? Preview, IReadOnlyList<ReviewFinalPromptGroup>? Groups = null,
    Guid? RunId = null);

/// <summary>GitHub #181: one side of a final prompt diff: a run's stored prompts, or a preview (optionally a candidate) with its groups.</summary>
public sealed record ReviewFinalPromptSide(Guid? RunId = null, ReviewConfigPreviewRequest? Preview = null, IReadOnlyList<ReviewFinalPromptGroup>? Groups = null,
    Guid? GroupsFromRun = null);

/// <summary>GitHub #181: <c>POST /api/review-config/prompts/diff</c>.</summary>
public sealed record ReviewFinalPromptDiffRequest(ReviewFinalPromptSide? Left, ReviewFinalPromptSide? Right);

/// <summary>GitHub #181: one section that differs between two final prompts (generated text and run values are left out).</summary>
public sealed record ReviewFinalPromptChange(string Prompt, string Key, string Change, string? Left, string? Right, string? LeftSetBy, string? RightSetBy);

/// <summary>GitHub #181: one prompt's line diff (generated pieces and run values shown as placeholders on both sides).</summary>
public sealed record ReviewFinalPromptTextDiff(string Prompt, string? LeftKey, string? RightKey, string Diff, int Added, int Removed);

/// <summary>GitHub #181: what differs between two sets of final prompts, section by section and line by line.</summary>
public sealed record ReviewFinalPromptDiffDto(string Left, string Right, bool Same, IReadOnlyList<ReviewFinalPromptChange> Changes,
    IReadOnlyList<ReviewFinalPromptTextDiff> Texts);

/// <summary>GitHub #181: a known piece of text a final prompt may hold (any of <see cref="Texts"/>), with its label.</summary>
internal sealed record ReviewPromptSource(IReadOnlyList<string> Texts, ReviewFinalPromptSection Label, bool ToEnd = false);

/// <summary>
/// GitHub #181: a stored request split as a model call carries it. GitHub #181 follow-up: a System One decision body (the litellm and
/// Jev dialects: <c>{model, state, questions}</c>) has no messages; its string fields are <see cref="Fields"/>, decoded.
/// </summary>
internal sealed record ReviewParsedRequest(string Dialect, string? System, string? SystemPath, IReadOnlyList<(string Text, bool Breakpoint, string Path)> User,
    string? Turns, IReadOnlyList<ReviewDecisionField>? Fields = null);

/// <summary>
/// GitHub #181 follow-up: one decoded field of a System One decision body: its part (<c>state</c>, <c>question</c>, <c>criteria</c>), the
/// question's name and type, the text and its JSON pointer in the body.
/// </summary>
internal sealed record ReviewDecisionField(string Part, string? Name, string? Type, string Text, string Path);

/// <summary>
/// GitHub #181 follow-up: what labels a decision call's pieces: the state template the step rendered (when it did; else the step's
/// built-in state) and each question's source (a check's selector, a categorise question of the built-in, instance or repo policy).
/// </summary>
internal sealed class ReviewDecisionLabels(string nodeId, ReviewFinalPromptSection? template, string? rendered,
    Func<string, string, ReviewFinalPromptSection> question)
{
    /// <summary>The state's label: the rendered state template when the state is its text, else the step's built-in state.</summary>
    public ReviewFinalPromptSection State(string state) =>
        template is not null && rendered is not null && Same(rendered, state)
            ? template
            : new("", ReviewFinalPromptKinds.TemplateVariable, $"{nodeId} state (built in, filled with the run's values)") { Layer = ReviewPromptAnchors.BuiltIn };

    public ReviewFinalPromptSection Question(string name, string text) => question(name, text);

    private static bool Same(string a, string b) => a.ReplaceLineEndings("\n").TrimEnd() == b.ReplaceLineEndings("\n").TrimEnd();
}

/// <summary>
/// GitHub #181: the pure parts of the final prompt view: reading a stored request (#171) into its parts, labelling each piece of text
/// with its source (the layers' prompt pieces found in it, the rest by the stored prompt spans), and diffing two sets of prompts.
/// </summary>
public static class ReviewFinalPrompts
{
    public const string RunMode = "run";
    public const string PreviewMode = "preview";

    /// <summary>What stands in for the text a run generates (the PR, the diff, the context plan) in a preview.</summary>
    public const string GeneratedPlaceholder =
        "[generated at run time: the pull request, its description, the diff and its file ledger, the context plan, shipped changes and analyzer output]\n\n";

    private const string FooterMarker = "\nYou are reviewer group ";

    /// <summary>A token estimate (four characters a token, as the packs count).</summary>
    public static int Tokens(string text) => (text.Length + 3) / 4;

    internal static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// A stored request read into its parts: the Messages API body (<c>system</c> blocks, the first user message's blocks with their
    /// <c>cache_control</c>), a chat completions body (system and user messages), a one-shot CLI request (<c>systemPrompt</c>, <c>prompt</c>),
    /// or plain text (a delegate's brief, a decision input). The rest of a tool loop's conversation is <see cref="ReviewParsedRequest.Turns"/>.
    /// </summary>
    internal static ReviewParsedRequest Parse(string body)
    {
        var trimmed = body.TrimStart();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(body) is JsonObject root)
                {
                    // GitHub #162 follow-up: a shared prefix the call appended to the CLI's system prompt is the prompt's first part.
                    if (Text(root["transport"]) == "cli" && Text(root["prompt"]) is { } prompt)
                        return new("cli", Text(root["systemPrompt"]), Text(root["systemPrompt"]) is null ? null : "systemPrompt",
                            Text(root["appendSystemPrompt"]) is { } appended
                                ? [(appended, true, "appendSystemPrompt"), (prompt, false, "prompt")]
                                : [(prompt, false, "prompt")], null);
                    if (root["messages"] is JsonArray messages)
                        return root["system"] is not null || messages.OfType<JsonObject>().FirstOrDefault()?["content"] is JsonArray
                            ? Anthropic(root, messages)
                            : OpenAi(messages);
                    // GitHub #181 follow-up: a System One decision body (litellm and Jev dialects): its string fields, decoded.
                    if (Text(root["state"]) is not null && root["questions"] is JsonObject)
                        return SystemOne(root);
                }
            }
            catch (JsonException)
            {
            }
        }

        return new("text", null, null, [(body, false, "")], null);
    }

    private static ReviewParsedRequest Anthropic(JsonObject root, JsonArray messages)
    {
        string? system = null;
        string? systemPath = null;
        var user = new List<(string, bool, string)>();
        if (root["system"] is JsonArray blocks && blocks.Count > 0)
        {
            // GitHub #162 follow-up: an api reviewer's shared prefix is a second system block with a cache breakpoint (the first carries
            // none); it is the prompt's first part, as it was when it led the user message.
            if (blocks.Count == 2 && blocks[0] is JsonObject lead && lead["cache_control"] is null && Text(lead["text"]) is { } leadText
                && blocks[1] is JsonObject prefix && prefix["cache_control"] is not null && Text(prefix["text"]) is { } prefixText)
            {
                (system, systemPath) = (leadText, "system[0].text");
                user.Add((prefixText, true, "system[1].text"));
            }
            else
            {
                system = string.Concat(blocks.OfType<JsonObject>().Select(b => Text(b["text"]) ?? ""));
                systemPath = blocks.Count == 1 ? "system[0].text" : "system[*].text";
            }
        }
        else if (Text(root["system"]) is { } text)
        {
            (system, systemPath) = (text, "system");
        }

        var first = messages.OfType<JsonObject>().Select((m, i) => (m, i)).FirstOrDefault(x => Text(x.m["role"]) == "user");
        if (first.m is not null)
        {
            if (first.m["content"] is JsonArray content)
            {
                for (var i = 0; i < content.Count; i++)
                {
                    if (content[i] is JsonObject block && Text(block["text"]) is { } blockText)
                        user.Add((blockText, block["cache_control"] is not null, $"messages[{first.i}].content[{i}].text"));
                }
            }
            else if (Text(first.m["content"]) is { } plain)
            {
                user.Add((plain, false, $"messages[{first.i}].content"));
            }
        }

        var rest = first.m is null ? null : new JsonArray(messages.Skip(first.i + 1).Select(m => m?.DeepClone()).ToArray());
        return new("anthropic-messages", system, systemPath, user, rest is { Count: > 0 } ? rest.ToJsonString() : null);
    }

    /// <summary>
    /// GitHub #181 follow-up: a System One body as readable fields: the state, then each question's instructions and its allowed values
    /// or levels (<see cref="CriteriaText"/>), each with its JSON pointer, so each part is the body's decoded field byte for byte.
    /// </summary>
    private static ReviewParsedRequest SystemOne(JsonObject root)
    {
        var fields = new List<ReviewDecisionField> { new(ReviewFinalPromptParts.State, null, null, Text(root["state"])!, "/state") };
        foreach (var (name, node) in (JsonObject)root["questions"]!)
        {
            if (node is not JsonObject question)
                continue;
            var type = Text(question["type"]);
            var at = "/questions/" + Pointer(name);
            if (Text(question["instructions"]) is { } instructions)
                fields.Add(new(ReviewFinalPromptParts.Question, name, type, instructions, at + "/instructions"));
            if (CriteriaText(question["criteria"]) is { Length: > 0 } criteria)
                fields.Add(new(ReviewFinalPromptParts.Criteria, name, type, criteria, at + "/criteria"));
        }

        return new("system-one", null, null, [], null, fields);
    }

    /// <summary>
    /// A System One question's criteria as lines: a choice's <c>- "value": description</c> (as the CLI decision prompt lists options), a
    /// score's levels numbered from 1. Null for anything else.
    /// </summary>
    internal static string? CriteriaText(JsonNode? criteria)
    {
        var text = new StringBuilder();
        switch (criteria)
        {
            case JsonObject choice:
                foreach (var (value, description) in choice)
                {
                    text.Append("- \"").Append(value).Append('"');
                    if (Text(description) is { Length: > 0 } said)
                        text.Append(": ").Append(said);
                    text.Append('\n');
                }

                return text.ToString();
            case JsonArray levels:
                for (var i = 0; i < levels.Count; i++)
                    text.Append(i + 1).Append(". ").Append(Text(levels[i]) ?? levels[i]?.ToJsonString() ?? "").Append('\n');
                return text.ToString();
            default:
                return null;
        }
    }

    private static string Pointer(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static ReviewParsedRequest OpenAi(JsonArray messages)
    {
        string? system = null;
        string? systemPath = null;
        var user = new List<(string, bool, string)>();
        var last = -1;
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject message)
                continue;
            var role = Text(message["role"]);
            if (role == "system" && system is null && Text(message["content"]) is { } text)
                (system, systemPath) = (text, $"messages[{i}].content");
            else if (role == "user" && user.Count == 0 && Text(message["content"]) is { } content)
            {
                user.Add((content, false, $"messages[{i}].content"));
                last = i;
            }
        }

        var rest = last < 0 ? null : new JsonArray(messages.Skip(last + 1).Select(m => m?.DeepClone()).ToArray());
        return new("openai-chat", system, systemPath, user, rest is { Count: > 0 } ? rest.ToJsonString() : null);
    }

    /// <summary>The string at <paramref name="path"/> (as <see cref="Parse"/> names it) in a stored request, or null.</summary>
    internal static string? At(string body, string? path)
    {
        if (path is null)
            return null;
        if (path.Length == 0)
            return body;
        try
        {
            JsonNode? node = JsonNode.Parse(body);
            // GitHub #181 follow-up: a JSON pointer names a System One field: a string decoded, a question's criteria as its lines.
            if (path.StartsWith('/'))
            {
                foreach (var step in path[1..].Split('/'))
                    node = node is JsonObject map ? map[step.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)] : null;
                return Text(node) ?? CriteriaText(node);
            }

            if (path == "system[*].text")
                return node?["system"] is JsonArray blocks ? string.Concat(blocks.OfType<JsonObject>().Select(b => Text(b["text"]) ?? "")) : null;
            foreach (var step in path.Split('.'))
            {
                var bracket = step.IndexOf('[');
                var name = bracket < 0 ? step : step[..bracket];
                node = node?[name];
                if (bracket >= 0)
                    node = node is JsonArray array && int.TryParse(step[(bracket + 1)..^1], out var index) && index < array.Count ? array[index] : null;
            }

            return Text(node);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The parts of one prompt: the system text (labelled <paramref name="systemLabel"/>), then the user text cut at <paramref name="user"/>'s
    /// block ends and labelled once over its whole length (<see cref="Label"/>), so a section never crosses a part. Part names follow the
    /// reviewer cut (#162, #173): three blocks are the shared prefix, the group's tail and the rest; two are the prefix and the rest.
    /// </summary>
    internal static IReadOnlyList<ReviewFinalPromptPart> Parts(string? system, string? systemPath, ReviewFinalPromptSection systemLabel,
        IReadOnlyList<(string Text, bool Breakpoint, string? Path)> user, IReadOnlyList<ReviewPromptSource> sources, IReadOnlyList<ReviewPromptSpan>? spans,
        string? turns = null)
    {
        var parts = new List<ReviewFinalPromptPart>();
        if (!string.IsNullOrEmpty(system))
            parts.Add(new ReviewFinalPromptPart(ReviewFinalPromptParts.System, system, [Sized(systemLabel with { Text = system })])
            {
                Tokens = Tokens(system), RequestPath = systemPath,
            });

        var whole = string.Concat(user.Select(u => u.Text));
        var labelled = Label(whole, sources, spans);
        var offset = 0;
        for (var i = 0; i < user.Count; i++)
        {
            var (text, breakpoint, path) = user[i];
            var end = offset + text.Length;
            var sections = new List<ReviewFinalPromptSection>();
            foreach (var (start, stop, label) in labelled)
            {
                var from = Math.Max(start, offset);
                var to = Math.Min(stop, end);
                if (to > from)
                    sections.Add(Sized(label with { Text = whole[from..to] }));
            }

            var name = user.Count == 1 ? ReviewFinalPromptParts.UserMessage
                : i == 0 ? ReviewFinalPromptParts.SharedPrefix
                : i == 1 && user.Count >= 3 ? ReviewFinalPromptParts.GroupTail
                : ReviewFinalPromptParts.UserMessage;
            parts.Add(new ReviewFinalPromptPart(name, text, sections) { CacheBreakpoint = breakpoint, Tokens = Tokens(text), RequestPath = path });
            offset = end;
        }

        if (!string.IsNullOrEmpty(turns))
            parts.Add(new ReviewFinalPromptPart(ReviewFinalPromptParts.Turns, turns,
                [Sized(new ReviewFinalPromptSection(turns, ReviewFinalPromptKinds.Generated, "tool loop turns (the model's answers and the tool results)"))])
            {
                Tokens = Tokens(turns), RequestPath = "messages[1..]",
            });
        return parts;
    }

    private static ReviewFinalPromptSection Sized(ReviewFinalPromptSection section) => section with { Tokens = Tokens(section.Text) };

    /// <summary>The first line of the typed-question prompt the one-shot CLI and chat decision transports send.</summary>
    internal const string DecisionPromptHeader = "Answer typed questions about the state below for the Antiphon review engine.";

    /// <summary>
    /// GitHub #181 follow-up: a System One decision body's parts, each the body's decoded field (no JSON escapes): the state, then each
    /// question's instructions and its allowed values or levels, labelled by <paramref name="labels"/>.
    /// </summary>
    internal static IReadOnlyList<ReviewFinalPromptPart> DecisionParts(IReadOnlyList<ReviewDecisionField> fields, ReviewDecisionLabels labels)
    {
        var parts = new List<ReviewFinalPromptPart>();
        foreach (var field in fields)
        {
            ReviewFinalPromptSection label;
            if (field.Part == ReviewFinalPromptParts.State)
                label = labels.State(field.Text);
            else
            {
                var instructions = fields.FirstOrDefault(f => f.Part == ReviewFinalPromptParts.Question && f.Name == field.Name)?.Text ?? "";
                label = labels.Question(field.Name ?? "", instructions);
                label = label with
                {
                    Source = $"{label.Source} ({field.Type ?? "question"}{(field.Part == ReviewFinalPromptParts.Criteria ? ": allowed values" : "")})",
                };
            }

            parts.Add(new ReviewFinalPromptPart(field.Part, field.Text, [Sized(label with { Text = field.Text })])
            {
                Tokens = Tokens(field.Text), RequestPath = field.Path, Name = field.Name,
            });
        }

        return parts;
    }

    /// <summary>
    /// GitHub #181 follow-up: the typed-question prompt of the one-shot CLI and chat decision transports (<c>ClaudeCliDecisionModel.Prompt</c>)
    /// cut into labelled sections that join to it: the built-in header, the state (inside its fence), each question block and the answer
    /// format. Null when <paramref name="text"/> is not that prompt.
    /// </summary>
    internal static IReadOnlyList<ReviewFinalPromptSection>? DecisionPromptSections(string text, ReviewDecisionLabels labels)
    {
        const string stateHeading = "\n# State\n";
        const string questionsHeading = "\n\n# Questions\n";
        if (!text.StartsWith(DecisionPromptHeader, StringComparison.Ordinal))
            return null;
        var heading = text.IndexOf(stateHeading, StringComparison.Ordinal);
        if (heading < 0)
            return null;
        var fenceStart = heading + stateHeading.Length;
        var fenceEnd = text.IndexOf('\n', fenceStart);
        if (fenceEnd < 0 || text[fenceStart..fenceEnd] is not { Length: >= 3 } fence || fence.Any(c => c != '`'))
            return null;
        var stateStart = fenceEnd + 1;
        var stateEnd = text.IndexOf("\n" + fence + questionsHeading, stateStart, StringComparison.Ordinal);
        if (stateEnd < 0)
            return null;
        var questionsStart = stateEnd + fence.Length + 1 + questionsHeading.Length;
        var answer = text.IndexOf("\n# Answer\n", questionsStart - 1, StringComparison.Ordinal);
        if (answer < 0)
            return null;

        var builtIn = new ReviewFinalPromptSection("", ReviewFinalPromptKinds.BuiltIn, "decision prompt (one-shot CLI and chat transports)")
        {
            Layer = ReviewPromptAnchors.BuiltIn,
        };
        var sections = new List<ReviewFinalPromptSection>();
        void Add(int from, int to, ReviewFinalPromptSection label)
        {
            if (to > from)
                sections.Add(Sized(label with { Text = text[from..to] }));
        }

        Add(0, stateStart, builtIn);
        Add(stateStart, stateEnd, labels.State(text[stateStart..stateEnd]));
        Add(stateEnd, questionsStart, builtIn);

        // Question blocks start at an unindented "N. name: <name>" line; their kind, options and instructions lines are indented.
        var starts = new List<(int At, string Name)>();
        for (var at = questionsStart; at < answer;)
        {
            var end = text.IndexOf('\n', at);
            end = end < 0 || end > answer ? answer : end;
            var line = text[at..end];
            var dot = line.IndexOf(". name: ", StringComparison.Ordinal);
            if (dot > 0 && line[..dot].All(char.IsAsciiDigit))
                starts.Add((at, line[(dot + ". name: ".Length)..]));
            at = end + 1;
        }

        Add(questionsStart, starts.Count > 0 ? starts[0].At : answer, builtIn);
        for (var i = 0; i < starts.Count; i++)
        {
            var (at, name) = starts[i];
            var end = i + 1 < starts.Count ? starts[i + 1].At : answer;
            var block = text[at..end];
            var asked = block.IndexOf("\n   question:\n", StringComparison.Ordinal);
            var instructions = asked < 0 ? "" : string.Join("\n", block[(asked + "\n   question:\n".Length)..].TrimEnd('\n').Split('\n')
                .Select(l => l.StartsWith("     ", StringComparison.Ordinal) ? l[5..] : l));
            var label = labels.Question(name, instructions);
            Add(at, end, label with { Source = $"{label.Source} (question)" });
        }

        Add(answer, text.Length, builtIn with { Source = "decision prompt answer format (one-shot CLI and chat transports)" });
        return sections;
    }

    /// <summary>
    /// GitHub #181 follow-up: a decision call's parts with the typed-question prompt (one-shot CLI, chat) labelled section by section;
    /// other parts as they are.
    /// </summary>
    internal static IReadOnlyList<ReviewFinalPromptPart> LabelDecisionPrompt(IReadOnlyList<ReviewFinalPromptPart> parts, ReviewDecisionLabels labels) =>
        parts.Select(p => p.Part == ReviewFinalPromptParts.UserMessage && DecisionPromptSections(p.Text, labels) is { } sections
            ? p with { Sections = sections }
            : p).ToList();

    /// <summary>
    /// GitHub #181 follow-up: a decision step's labels: its state template as rendered (the step's <c>template-render</c> artifact, when it
    /// rendered one) with the layer and file it came from, and each question's source: a check's selector (the select step's
    /// <c>applies_*</c> questions) with its layer, file and commit; a categorise question from the built-in set, the instance's
    /// <c>Review:Decisions:Categorise</c> or the repo's <c>.antiphon/review/categorise.json</c>; else the step's built-in wording.
    /// </summary>
    internal static ReviewDecisionLabels DecisionLabels(ReviewEffectiveConfigDto view, string nodeId, string? templateRender, ReviewCategoriseSettings? instance)
    {
        ReviewFinalPromptSection? template = null;
        string? rendered = null;
        if (templateRender is not null)
        {
            try
            {
                if (JsonSerializer.Deserialize<Execution.ReviewTemplateRender>(templateRender, Execution.ReviewWalk.Json) is { Rendered: { } text } render)
                {
                    rendered = text;
                    var setBy = (render.Source ?? "").Split(", patched by ")[0];
                    var layer = setBy == ReviewLayerKinds.Repo
                        ? view.Layers.FirstOrDefault(l => l.Kind == ReviewLayerKinds.Repo)
                        : view.Layers.FirstOrDefault(l => l.Label == setBy);
                    var (file, link) = layer is { Kind: not (ReviewEffectiveConfig.SystemLayer or ReviewEffectiveConfig.InstanceLayer) }
                        ? FileIn(view, layer, $"{ReviewBundleLayout.PromptsFolder}{render.Template}.tpl")
                        : (null, null);
                    template = new ReviewFinalPromptSection("", ReviewFinalPromptKinds.TemplateVariable,
                        $"{render.Template} state template ({render.Source}), rendered with the run's values")
                    {
                        Layer = layer?.Label ?? setBy, SetBy = layer?.Label ?? setBy, File = file, Link = link, Commit = layer?.Sha, CommitLink = layer?.Link,
                    };
                }
            }
            catch (JsonException)
            {
            }
        }

        var checks = (view.PromptInputs?.Checks ?? []).GroupBy(c => Execution.ReviewSelectionSteps.AppliesName(c.Id), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var rows = view.Checks.GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        return new ReviewDecisionLabels(nodeId, template, rendered, (name, text) =>
        {
            if (checks.TryGetValue(name, out var check))
                return CheckLabel(view, check, rows.GetValueOrDefault(check.Id), $"check {check.Id}: when it applies (its selector)");
            if (ReviewCategorisation.Questions.FirstOrDefault(q => q.Name == name) is { } builtIn)
            {
                var said = text.Trim();
                if (said == builtIn.Instructions.Trim())
                    return new("", ReviewFinalPromptKinds.BuiltIn, $"categorise question {name}") { Layer = ReviewPromptAnchors.BuiltIn };
                if (instance?.Questions.TryGetValue(name, out var configured) == true && configured.Instructions?.Trim() == said)
                    return new("", ReviewFinalPromptKinds.Instance, $"categorise question {name} (Review:Decisions:Categorise)")
                    {
                        Layer = ReviewEffectiveConfig.InstanceLayer, SetBy = ReviewEffectiveConfig.InstanceLayer,
                    };
                var repo = view.Layers.FirstOrDefault(l => l.Kind == ReviewLayerKinds.Repo);
                var (file, link) = FileIn(view, repo, "categorise.json");
                return new("", ReviewLayerKinds.Repo, $"categorise question {name} (the repo's categorise policy)")
                {
                    Layer = repo?.Label ?? ReviewLayerKinds.Repo, SetBy = repo?.Label ?? ReviewLayerKinds.Repo, File = file, Link = link,
                    Commit = repo?.Sha, CommitLink = repo?.Link,
                };
            }

            return new("", ReviewFinalPromptKinds.TemplateVariable, $"{nodeId} question {name} (the step's built-in wording with the run's values)")
            {
                Layer = ReviewPromptAnchors.BuiltIn,
            };
        });
    }

    /// <summary>A check's label as a final prompt section: the layer that set it, its patches, file, commit and guard.</summary>
    private static ReviewFinalPromptSection CheckLabel(ReviewEffectiveConfigDto view, ReviewCheck check, ReviewEffectiveCheck? row, string source)
    {
        var layer = row?.Layer ?? check.Layer;
        var patchedBy = row?.PatchedBy ?? check.PatchedBy ?? [];
        var setBy = patchedBy.Count > 0 ? ReviewEffectiveConfig.PatcherLayer(patchedBy[^1]) : layer;
        var stack = view.Layers.FirstOrDefault(l => l.Label == setBy) ?? view.Layers.FirstOrDefault(l => l.Label == layer);
        return new ReviewFinalPromptSection("", patchedBy.Count > 0 ? ReviewFinalPromptKinds.Patch : ReviewFinalPromptKinds.OfLayer(layer), source)
        {
            Layer = layer, SetBy = setBy, PatchedBy = patchedBy, Target = ReviewPromptTargets.Check(check.Id), File = row?.File, Link = row?.Link,
            Commit = stack?.Sha, CommitLink = stack?.Link, Guard = row?.Guard,
        };
    }

    /// <summary>
    /// <paramref name="text"/> cut into labelled pieces that join to it: each source (in prompt order) is found at or after the end of the
    /// last one found (the earliest of its texts; a <see cref="ReviewPromptSource.ToEnd"/> source runs from its last marker to the end), and
    /// the text between is labelled by the prompt spans that cover it (the pack's generated and template pieces), else as generated.
    /// </summary>
    internal static IReadOnlyList<(int Start, int End, ReviewFinalPromptSection Label)> Label(string text, IReadOnlyList<ReviewPromptSource> sources,
        IReadOnlyList<ReviewPromptSpan>? spans)
    {
        var pieces = new List<(int Start, int End, ReviewFinalPromptSection Label)>();
        var cursor = 0;
        foreach (var source in sources)
        {
            if (cursor >= text.Length)
                break;
            if (source.ToEnd)
            {
                var marker = source.Texts.FirstOrDefault() ?? "";
                var at = marker.Length == 0 ? -1 : text.LastIndexOf(marker, StringComparison.Ordinal);
                if (at < cursor)
                    continue;
                Gap(cursor, at);
                pieces.Add((at, text.Length, source.Label));
                cursor = text.Length;
                continue;
            }

            var best = -1;
            var length = 0;
            foreach (var candidate in source.Texts.Where(t => t.Trim().Length >= 3))
            {
                var at = text.IndexOf(candidate, cursor, StringComparison.Ordinal);
                if (at >= 0 && (best < 0 || at < best || (at == best && candidate.Length > length)))
                    (best, length) = (at, candidate.Length);
            }

            if (best < 0)
                continue;
            Gap(cursor, best);
            pieces.Add((best, best + length, source.Label));
            cursor = best + length;
        }

        Gap(cursor, text.Length);
        return pieces;

        void Gap(int from, int to)
        {
            if (to <= from)
                return;
            var covered = (spans ?? []).Where(s => s.Length > 0 && s.Start < to && s.Start + s.Length > from).OrderBy(s => s.Start).ToList();
            var at = from;
            foreach (var span in covered)
            {
                var start = Math.Max(from, span.Start);
                var end = Math.Min(to, span.Start + span.Length);
                if (start > at)
                    Add(at, start, GapLabel(null));
                if (end > Math.Max(start, at))
                    Add(Math.Max(start, at), end, GapLabel(span.Source));
                at = Math.Max(at, end);
            }

            if (to > at)
                Add(at, to, GapLabel(covered.Count == 0 && spans is null ? "" : null));
        }

        void Add(int from, int to, ReviewFinalPromptSection label)
        {
            if (pieces.Count > 0 && pieces[^1].End == from && pieces[^1].Label == label)
                pieces[^1] = (pieces[^1].Start, to, label);
            else
                pieces.Add((from, to, label));
        }
    }

    /// <summary>The label of text no layer piece matched, by the prompt span over it (null: template text between spans).</summary>
    internal static ReviewFinalPromptSection GapLabel(string? span) => span switch
    {
        null or "template" or "pack-template" => new("", ReviewFinalPromptKinds.BuiltIn, "pack template") { Layer = ReviewPromptAnchors.BuiltIn },
        "" => new("", ReviewFinalPromptKinds.Generated, "run-time text (no prompt spans were stored)"),
        "brief-template" => new("", ReviewFinalPromptKinds.BuiltIn, "reviewer brief") { Layer = ReviewPromptAnchors.BuiltIn },
        "checks" => new("", ReviewFinalPromptKinds.BuiltIn, "reviewer group header and output contract") { Layer = ReviewPromptAnchors.BuiltIn },
        "policy" => new("", ReviewFinalPromptKinds.BuiltIn, "reviewer instructions") { Layer = ReviewPromptAnchors.BuiltIn },
        "template-context" => new("", ReviewFinalPromptKinds.TemplateVariable, "state template (packs), rendered with the run's values"),
        "context-plan" => new("", ReviewFinalPromptKinds.Generated, "context plan (#172)"),
        "generated-at-run-time" => new("", ReviewFinalPromptKinds.Generated, "generated at run time"),
        "redacted-prompt" or "truncation-marker" => new("", ReviewFinalPromptKinds.Generated, $"retained prompt ({span})"),
        _ when span.StartsWith("policy#", StringComparison.Ordinal) => new("", ReviewFinalPromptKinds.Patch, $"reviewer instructions {span}"),
        _ => new("", ReviewFinalPromptKinds.Generated, span),
    };

    /// <summary>
    /// The known pieces of a reviewer's prompt, in prompt order: the brief's sections (the run identity's and both checkout variants), each
    /// assigned check as the pack holds it, the reviewer instructions' segments, and the group footer; each labelled with the layer that set
    /// it, its file, commit and guard.
    /// </summary>
    internal static IReadOnlyList<ReviewPromptSource> ReviewerSources(ReviewEffectiveConfigDto view, ReviewAgentRequest identity, IReadOnlyList<string> checkIds)
    {
        var sources = new List<ReviewPromptSource>();
        var inputs = view.PromptInputs;
        var locks = inputs?.PatchSet ?? ReviewPromptPatchSet.Empty;
        var withCheckout = DelegationReviewAgentRunner.BriefDocument(identity with { BriefPatches = null }, hasCheckout: true);
        var without = DelegationReviewAgentRunner.BriefDocument(identity with { BriefPatches = null }, hasCheckout: false);
        if (view.Prompts.FirstOrDefault(p => p.Target == ReviewPromptTargets.ReviewerBrief) is { } brief)
        {
            foreach (var segment in brief.Segments)
            {
                var texts = new List<string> { segment.Text };
                if (segment.Anchor is ReviewBriefAnchors.Task or ReviewBriefAnchors.ReadOnly or ReviewBriefAnchors.HowToReview && segment.PatchedBy.Count == 0)
                    texts = [Rendered(withCheckout, segment.Anchor!), Rendered(without, segment.Anchor!)];
                var label = SegmentLabel(view, brief, segment, locks);
                if (segment.Anchor == ReviewBriefAnchors.Task)
                    label = label with { Kind = ReviewFinalPromptKinds.TemplateVariable, Source = "reviewer brief#task (the run's identity: repo, PR, head, run, iteration, round)" };
                sources.Add(Source(texts, label));
            }
        }

        var rows = view.Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var checks = (inputs?.Checks ?? []).ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var id in checkIds)
        {
            if (!checks.TryGetValue(id, out var check))
                continue;
            sources.Add(Source([Execution.ReviewSelectionSteps.CheckBlock(check)],
                CheckLabel(view, check, rows.GetValueOrDefault(id), $"check {check.Id}: {check.Title}")));
        }

        if (view.Prompts.FirstOrDefault(p => p.Target == ReviewPromptTargets.Reviewer) is { } reviewer)
        {
            foreach (var segment in reviewer.Segments)
                sources.Add(Source([segment.Text], SegmentLabel(view, reviewer, segment, locks)));
        }

        sources.Add(new ReviewPromptSource([FooterMarker], new ReviewFinalPromptSection("", ReviewFinalPromptKinds.TemplateVariable,
            "reviewer group footer (the group, attempt, pack hash and assigned checks)") { Layer = ReviewPromptAnchors.BuiltIn }, ToEnd: true));
        return sources;

        static string Rendered(ReviewPromptDocument document, string anchor) =>
            document.Sections.FirstOrDefault(s => s.Anchor == anchor)?.Rendered ?? "";
    }

    /// <summary>A source matched by its text, its text without trailing white space (the pack's end is trimmed), line endings as sent.</summary>
    private static ReviewPromptSource Source(IEnumerable<string> texts, ReviewFinalPromptSection label)
    {
        var normalized = texts.Select(t => t.ReplaceLineEndings("\n")).Where(t => t.Length > 0).ToList();
        return new ReviewPromptSource(normalized.Concat(normalized.Select(t => t.TrimEnd())).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList(), label);
    }

    /// <summary>A #178 prompt segment as a final prompt section label: its layers, the patch file that set it, the commit, and its guard.</summary>
    internal static ReviewFinalPromptSection SegmentLabel(ReviewEffectiveConfigDto view, ReviewEffectivePrompt prompt, ReviewPromptSegment segment,
        ReviewPromptPatchSet locks)
    {
        var setBy = segment.SetBy;
        var layer = view.Layers.FirstOrDefault(l => l.Label == setBy);
        string? file = null;
        string? link = null;
        if (segment.PatchedBy.Count > 0 && prompt.Patches.LastOrDefault(r => r.Layer == setBy && r.Anchor == segment.Anchor
                && r.Outcome == ReviewPromptPatchRecord.Applied) is { } record)
            (file, link) = FileIn(view, layer, record.File);
        else if (prompt.Target == ReviewPromptTargets.Reviewer && layer is { Kind: not (ReviewEffectiveConfig.SystemLayer or ReviewEffectiveConfig.InstanceLayer) })
            (file, link) = FileIn(view, layer, ReviewBundleLayout.ReviewerPrompt);
        var guard = segment.Anchor is { } anchor && locks.LockOf(prompt.Target, anchor, ReviewGuardSet.RunIndex) is { } locked
            ? locked.Guard is { } named ? $"{named} by {locked.Layer}" : $"built-in lock {prompt.Target}#{anchor}"
            : null;
        return new ReviewFinalPromptSection("", segment.PatchedBy.Count > 0 ? ReviewFinalPromptKinds.Patch : ReviewFinalPromptKinds.OfLayer(setBy),
            prompt.Title + (segment.Anchor is null ? "" : $"#{segment.Anchor}"))
        {
            Layer = segment.Layer, SetBy = setBy, Anchor = segment.Anchor, PatchedBy = segment.PatchedBy, Target = prompt.Target,
            File = file, Link = link, Commit = layer?.Sha, CommitLink = layer?.Link, Guard = guard,
        };
    }

    /// <summary>A file of a layer (its bundle folder, or the repo's <c>.antiphon/review</c>) as <c>repo:path</c>, with its link at the layer's commit.</summary>
    private static (string? File, string? Link) FileIn(ReviewEffectiveConfigDto view, ReviewEffectiveLayer? layer, string relative)
    {
        if (layer?.Repo is not { Length: > 0 } repo)
            return (null, null);
        var root = (layer.Path ?? "").Trim('/');
        var path = root.Length == 0 || root == "." ? relative : $"{root}/{relative}";
        return ($"{repo}:{path}", ReviewEffectiveConfig.FileLink(view.Host, repo, layer.Sha, path));
    }

    /// <summary>
    /// A reviewer's prompt as its transport builds it (<see cref="ReviewAgentSettings.TransportFor"/>): the api reviewer's system text and
    /// blocks with their cache breakpoints (#173), a one-shot CLI's prompt with the pack inline, or a delegated seat's brief; the user text
    /// cut at the shared prefix and the group's checks either way, and the prompt spans over it.
    /// </summary>
    internal static (string? System, IReadOnlyList<(string Text, bool Breakpoint, string? Path)> User, string Transport, IReadOnlyList<ReviewPromptSpan> Spans)
        RenderReviewer(ReviewAgentRequest request, ReviewAgentSettings agents)
    {
        var transport = request.Chain is not null ? "chain" : agents.TransportFor(request.Transport, request.SettingsGroupKey, request.Repo, request.Tier).Transport;
        if (ReviewAgentTransports.IsApi(transport))
        {
            // GitHub #173 follow-up: the tool loop the call runs (the context plan's coverage of the pack may turn it on).
            var prompt = ApiReviewAgentRunner.Prompt(request, agents, agents.Api.ToolLoopFor(request.ToolLoop, request.PackCoverage).On);
            // GitHub #162 follow-up: the shared prefix rides as the second system block; the user blocks are numbered after it.
            var inSystem = prompt.Segments.Count(s => s.System);
            return (prompt.System, prompt.Segments.Select((s, i) => (s.Text, s.CacheBreakpoint,
                    (string?)(s.System ? $"system[{i + 1}].text" : $"messages[0].content[{i - inSystem}].text"))).ToList(), transport,
                CliReviewAgentRunner.PromptSpans(request, prompt.Text, prompt.PackStart));
        }

        var inline = transport is ReviewAgentTransports.Cli or "chain" ? int.MaxValue : (int?)null;
        var (text, _, packStart) = DelegationReviewAgentRunner.FormatBrief(request, agents, inline, hasCheckout: transport != "chain");
        return (null, ApiReviewAgentRunner.Cut(request, text, packStart).Select(s => (s.Text, false, (string?)null)).ToList(), transport,
            CliReviewAgentRunner.PromptSpans(request, text, packStart));
    }

    /// <summary>Where the pack starts in a reviewer prompt (after its <c>--- context pack ---</c> line), or null when it is not inline.</summary>
    internal static int? PackStart(string text)
    {
        const string marker = "--- context pack ---\n";
        var at = text.IndexOf(marker, StringComparison.Ordinal);
        return at < 0 ? null : at + marker.Length;
    }

    /// <summary>The system text's label: the api reviewer's, else a built-in instruction text.</summary>
    internal static ReviewFinalPromptSection SystemLabel(string? system) =>
        new("", ReviewFinalPromptKinds.BuiltIn, system?.StartsWith(ApiReviewAgentRunner.SystemPrompt, StringComparison.Ordinal) == true
            ? "api reviewer system prompt" : "system prompt") { Layer = ReviewPromptAnchors.BuiltIn };

    /// <summary>True when every part's sections join to its text and each part is the text at its place in <paramref name="request"/>.</summary>
    internal static bool Matches(string request, IReadOnlyList<ReviewFinalPromptPart> parts) =>
        parts.Where(p => p.Part != ReviewFinalPromptParts.Turns).All(p =>
            string.Concat(p.Sections.Select(s => s.Text)) == p.Text && (p.RequestPath is null || At(request, p.RequestPath) == p.Text));

    /// <summary>
    /// What differs between two sets of final prompts. Prompts pair by key (a reviewer group's <c>reviewer/&lt;group&gt;</c>), else in order;
    /// within a pair the layers' sections compare by prompt and anchor (text hash and the layer that set it), and the whole texts are diffed
    /// line by line with the generated pieces and run values as placeholders, so a run and a preview compare on what the layers set.
    /// </summary>
    public static ReviewFinalPromptDiffDto Diff(ReviewFinalPromptsDto left, ReviewFinalPromptsDto right)
    {
        var pairs = Pair(left.Prompts, right.Prompts);
        var changes = new List<ReviewFinalPromptChange>();
        var texts = new List<ReviewFinalPromptTextDiff>();
        foreach (var (a, b) in pairs)
        {
            var name = a?.Key ?? b!.Key;
            if (a is null || b is null)
            {
                changes.Add(new ReviewFinalPromptChange(name, "(prompt)", a is null ? "added" : "removed", Short(a?.Hash), Short(b?.Hash), null, null));
                continue;
            }

            var sa = Comparable(a);
            var sb = Comparable(b);
            foreach (var key in sa.Keys.Union(sb.Keys).Order(StringComparer.Ordinal))
            {
                var hasA = sa.TryGetValue(key, out var x);
                var hasB = sb.TryGetValue(key, out var y);
                if (hasA && hasB && x.Hash == y.Hash && x.SetBy == y.SetBy)
                    continue;
                changes.Add(new ReviewFinalPromptChange(name, key, !hasA ? "added" : !hasB ? "removed" : "changed", hasA ? x.Hash : null, hasB ? y.Hash : null,
                    hasA ? x.SetBy : null, hasB ? y.SetBy : null));
            }

            var diff = LineDiff(Masked(a), Masked(b));
            if (diff.Added + diff.Removed > 0)
                texts.Add(new ReviewFinalPromptTextDiff(name, a.Key, b.Key, diff.Text, diff.Added, diff.Removed));
        }

        return new ReviewFinalPromptDiffDto(Describe(left), Describe(right), changes.Count == 0 && texts.Count == 0, changes, texts);
    }

    /// <summary>The line diff of one prompt before and after (a change request's proposal), with generated pieces as placeholders.</summary>
    public static (string Text, int Added, int Removed) PromptDiff(ReviewFinalPrompt before, ReviewFinalPrompt after) => LineDiff(Masked(before), Masked(after));

    private static List<(ReviewFinalPrompt? A, ReviewFinalPrompt? B)> Pair(IReadOnlyList<ReviewFinalPrompt> left, IReadOnlyList<ReviewFinalPrompt> right)
    {
        var pairs = new List<(ReviewFinalPrompt?, ReviewFinalPrompt?)>();
        var restB = right.ToList();
        var unpaired = new List<ReviewFinalPrompt>();
        foreach (var a in left)
        {
            var b = restB.FirstOrDefault(p => p.Key == a.Key);
            if (b is null)
            {
                unpaired.Add(a);
                continue;
            }

            restB.Remove(b);
            pairs.Add((a, b));
        }

        foreach (var a in unpaired)
        {
            var b = restB.FirstOrDefault(p => p.NodeId == a.NodeId);
            if (b is not null)
                restB.Remove(b);
            pairs.Add((a, b));
        }

        pairs.AddRange(restB.Select(b => ((ReviewFinalPrompt?)null, (ReviewFinalPrompt?)b)));
        return pairs;
    }

    /// <summary>The layers' sections of a prompt by prompt and anchor (or source), each with its text hash and the layer that set it.</summary>
    private static Dictionary<string, (string Hash, string? SetBy)> Comparable(ReviewFinalPrompt prompt)
    {
        var map = new Dictionary<string, (string Hash, string? SetBy)>(StringComparer.Ordinal);
        // The pieces the layers set (a prompt's sections, checks, instruction segments); the built-in template text between them is the same
        // code on both sides and is compared in the text diff.
        foreach (var group in prompt.Parts.SelectMany(p => p.Sections)
                     .Where(s => s.Target is not null && s.Kind is not (ReviewFinalPromptKinds.Generated or ReviewFinalPromptKinds.TemplateVariable))
                     .GroupBy(s => $"{s.Target}{(s.Anchor is null ? $" {s.Source}" : $"#{s.Anchor}")}", StringComparer.Ordinal))
        {
            var text = string.Concat(group.Select(s => s.Text));
            map[group.Key] = (Sha(text)[..12], group.Last().SetBy ?? group.Last().Layer);
        }

        return map;
    }

    /// <summary>The prompt's text with every generated piece and run value as one placeholder line.</summary>
    private static string Masked(ReviewFinalPrompt prompt)
    {
        var text = new StringBuilder();
        foreach (var section in prompt.Parts.SelectMany(p => p.Sections))
        {
            if (section.Kind is ReviewFinalPromptKinds.Generated or ReviewFinalPromptKinds.TemplateVariable)
                text.Append("\n[").Append(section.Kind).Append(": ").Append(section.Source).Append("]\n");
            else
                text.Append(section.Text);
        }

        return text.ToString();
    }

    /// <summary>A unified-style line diff (<c>-</c> removed, <c>+</c> added, two lines of context), and the counts.</summary>
    internal static (string Text, int Added, int Removed) LineDiff(string before, string after)
    {
        var a = before.ReplaceLineEndings("\n").Split('\n');
        var b = after.ReplaceLineEndings("\n").Split('\n');
        var head = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head])
            head++;
        var tail = 0;
        while (tail < a.Length - head && tail < b.Length - head && a[^(tail + 1)] == b[^(tail + 1)])
            tail++;
        var midA = a[head..(a.Length - tail)];
        var midB = b[head..(b.Length - tail)];
        if (midA.Length == 0 && midB.Length == 0)
            return ("", 0, 0);

        var ops = new List<(char Op, string Line)>();
        if ((long)midA.Length * midB.Length > 4_000_000)
        {
            ops.AddRange(midA.Select(l => ('-', l)));
            ops.AddRange(midB.Select(l => ('+', l)));
        }
        else
        {
            var lcs = new int[midA.Length + 1, midB.Length + 1];
            for (var i = midA.Length - 1; i >= 0; i--)
            {
                for (var j = midB.Length - 1; j >= 0; j--)
                    lcs[i, j] = midA[i] == midB[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }

            int x = 0, y = 0;
            while (x < midA.Length || y < midB.Length)
            {
                if (x < midA.Length && y < midB.Length && midA[x] == midB[y])
                {
                    ops.Add((' ', midA[x]));
                    x++;
                    y++;
                }
                else if (y < midB.Length && (x >= midA.Length || lcs[x, y + 1] >= lcs[x + 1, y]))
                    ops.Add(('+', midB[y++]));
                else
                    ops.Add(('-', midA[x++]));
            }
        }

        var text = new StringBuilder().Append("@@ line ").Append(head + 1).AppendLine(" @@");
        foreach (var line in a[Math.Max(0, head - 2)..head])
            text.Append(' ').AppendLine(line);
        foreach (var (op, line) in ops)
            text.Append(op).AppendLine(line);
        foreach (var line in a[(a.Length - tail)..Math.Min(a.Length, a.Length - tail + 2)])
            text.Append(' ').AppendLine(line);
        return (text.ToString().ReplaceLineEndings("\n"), ops.Count(o => o.Op == '+'), ops.Count(o => o.Op == '-'));
    }

    private static string Describe(ReviewFinalPromptsDto view) => view.Mode == RunMode
        ? $"run {view.RunId}"
        : $"preview {view.Repo}{(view.BaseSha is { Length: > 12 } sha ? "@" + sha[..12] : view.BaseSha is { Length: > 0 } s ? "@" + s : "")}";

    private static string? Short(string? hash) => hash is { Length: > 12 } ? hash[..12] : hash;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

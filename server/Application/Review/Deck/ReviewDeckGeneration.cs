using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #218: the deck generation setting in force and who set it. <see cref="Mode"/> is what applies (<c>never</c>, <c>lazy</c> or
/// <c>auto</c>); <see cref="Source"/> is the layer that set it (<c>default</c>, <c>instance</c>, <c>org</c>, <c>team</c>, <c>repo</c>, ...
/// or <c>user</c> when the viewer's own preference lowered it). <see cref="PolicyMode"/> and <see cref="PolicySource"/> are the policy's
/// value before the viewer's preference; <see cref="Set"/> is false when no layer set it (the default, <c>lazy</c>).
/// </summary>
public sealed record ReviewDeckGenerationSetting(string Mode, string Source, bool Set, string PolicyMode, string PolicySource, string? UserPreference)
{
    public bool Disabled => Mode == ReviewDeckGenerationMode.Never;
}

/// <summary>
/// GitHub #218: resolves <c>deck.generation</c> (and <c>deck.kinds.&lt;kind&gt;</c>) for a run. The policy layers resolve it like any
/// other policy value (system default, instance, org, team, graph, repo file, with guards able to pin it); a viewer's preference sits on
/// top and may only lower it: <c>never</c> hides decks for that viewer, <c>lazy</c> allows on-demand generation when the policy does. A
/// preference never raises a layer's <c>never</c>, because that would spend that layer's budget against its choice.
/// </summary>
public static class ReviewDeckGeneration
{
    public const string UserLayer = "user";
    public const string GenerationPath = "deck.generation";

    public static ReviewDeckGenerationSetting Resolve(ReviewPolicySettings policy, string? stampJson, string kind, string? userPreference)
    {
        string? mode = null;
        string? path = null;
        if (policy.Deck?.Kinds is { } kinds && kinds.TryGetValue(kind, out var byKind) && ReviewDeckGenerationMode.Parse(byKind) is { } forKind)
            (mode, path) = (forKind, $"deck.kinds.{kind}");
        else if (ReviewDeckGenerationMode.Parse(policy.Deck?.Generation) is { } general)
            // GitHub #219: deck.generation auto writes the reviewer deck at publish; another kind is written at publish only by its own
            // deck.kinds entry (auto spends a call per kind per run), so the general auto reads as lazy for it. never and lazy apply to all.
            (mode, path) = (general == ReviewDeckGenerationMode.Auto && kind != ReviewDeckKinds.Reviewer ? ReviewDeckGenerationMode.Lazy : general,
                GenerationPath);

        var set = mode is not null;
        var source = set ? SourceOf(stampJson, path!) ?? policy.LayeredSource ?? ReviewPolicyLayering.InstanceLayer : ReviewPolicyLayering.DefaultLayer;
        mode ??= ReviewDeckGenerationMode.Lazy;
        var user = ReviewDeckGenerationMode.Parse(userPreference);
        return user is not null && ReviewDeckGenerationMode.Rank(user) < ReviewDeckGenerationMode.Rank(mode)
            ? new(user, UserLayer, set, mode, source, user)
            : new(mode, source, set, mode, source, user);
    }

    /// <summary>
    /// The policy preview with the effective deck generation always listed: a layer's value as resolved, else <c>lazy</c> from the
    /// built-in default (the setting is left out of the tree while unset, so no policy hash moves).
    /// </summary>
    public static ReviewResolvedPolicy WithDefault(ReviewResolvedPolicy resolved) =>
        resolved.Values.Any(v => v.Path.StartsWith("deck.", StringComparison.Ordinal))
            ? resolved
            : resolved with
            {
                Values = [.. resolved.Values, new ReviewPolicyValue(GenerationPath, JsonValue.Create(ReviewDeckGenerationMode.Lazy), ReviewPolicyLayering.DefaultLayer)],
            };

    private static string? SourceOf(string? stampJson, string path)
    {
        try
        {
            return ReviewPolicyLayering.ReadStamp(stampJson)?.Values.FirstOrDefault(v => v.Path == path)?.Source;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

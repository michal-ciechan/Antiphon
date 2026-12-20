using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #335: one reaction a person left on Antiphon's finding comment: who, its content (GitHub's REST name), what it meant when it was
/// read (<see cref="ReviewReactions.Positive"/>, <see cref="ReviewReactions.Negative"/> or <see cref="ReviewReactions.Ignored"/>), when it
/// was left and first seen, and when a later read no longer found it.
/// </summary>
public sealed record ReviewFindingReaction(string Login, string Content, string Meaning, DateTime ReactedAt, DateTime SeenAt)
{
    public DateTime? RemovedAt { get; init; }
}

/// <summary>
/// GitHub #335: the reactions on a finding's comment, as <c>ReviewFinding.ReactionsJson</c> keeps them: <see cref="Total"/> is how many the
/// last read found (Antiphon's own included), so a sync reads them again only when the comment's count changes.
/// </summary>
public sealed record ReviewFindingReactions(int Total, IReadOnlyList<ReviewFindingReaction> Items)
{
    public int Positive => Items.Count(i => i.RemovedAt is null && i.Meaning == ReviewReactions.Positive);

    public int Negative => Items.Count(i => i.RemovedAt is null && i.Meaning == ReviewReactions.Negative);
}

/// <summary>
/// GitHub #335: people's reactions on Antiphon's inline finding comments, read as feedback. A positive one (by default 👍 ❤️ 🚀 🎉) says
/// the finding was useful, a negative one (👎 😕) that it may be noise or a false positive; others (👀, which Antiphon uses for command
/// acks, and 😄) are ignored, as are Antiphon's own. Each counted reaction writes one learn signal, the PR author's weighing
/// <see cref="ReviewReactionSettings.AuthorWeight"/>. A reaction never closes or dismisses a finding: replies, resolving the thread and
/// commands still do that.
/// </summary>
public static class ReviewReactions
{
    public const string Positive = "positive";
    public const string Negative = "negative";
    public const string Ignored = "ignored";

    /// <summary>The learn signal kind (beside <see cref="ReviewReplyIntents.SignalKind"/>) and its classifier.</summary>
    public const string SignalKind = "reaction";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The problems of <c>Review:Policy:Reactions</c>: GitHub reaction names, none in both lists, a weight in 0 to 1.</summary>
    public static IEnumerable<string> Problems(string root, ReviewReactionSettings? settings)
    {
        if (settings is null)
            yield break;
        foreach (var (key, names) in new[] { ("Positive", settings.Positive), ("Negative", settings.Negative) })
        {
            foreach (var name in names ?? [])
            {
                if (!ReviewReactionSettings.Names.Contains(name, StringComparer.Ordinal))
                    yield return $"{root}:{key}: '{name}' is not a GitHub reaction ({string.Join(", ", ReviewReactionSettings.Names)}).";
            }
        }

        foreach (var both in (settings.Positive ?? []).Intersect(settings.Negative ?? [], StringComparer.Ordinal))
            yield return $"{root}: '{both}' is in both Positive and Negative.";
        if (double.IsNaN(settings.AuthorWeight) || settings.AuthorWeight is < 0 or > 1)
            yield return $"{root}:AuthorWeight {settings.AuthorWeight} is not between 0 and 1.";
        if (settings.MaxReadsPerSync is < 0 or > 200)
            yield return $"{root}:MaxReadsPerSync {settings.MaxReadsPerSync} is outside 0 to 200.";
    }

    /// <summary>What <paramref name="content"/> means under <paramref name="settings"/>.</summary>
    public static string Meaning(string content, ReviewReactionSettings settings) =>
        (settings.Positive ?? ReviewReactionSettings.DefaultPositive).Contains(content, StringComparer.Ordinal) ? Positive
        : (settings.Negative ?? ReviewReactionSettings.DefaultNegative).Contains(content, StringComparer.Ordinal) ? Negative
        : Ignored;

    public static ReviewFindingReactions? Read(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewFindingReactions>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Write(ReviewFindingReactions reactions) => JsonSerializer.Serialize(reactions, Json);

    /// <summary>Whether a comment with <paramref name="count"/> reactions (null: not read) needs its reactions read again.</summary>
    public static bool Due(string? json, int? count) => count is { } n && (Read(json)?.Total ?? 0) != n;

    /// <summary>
    /// A fresh read of the comment's reactions applied to what the finding kept: a reaction seen for the first time is added (and returned,
    /// for its learn signal), one no longer there is marked removed, one back again is no longer removed (and returned too: its signal
    /// replaces the withdrawal its removal may have written). Antiphon's own reactions
    /// (<paramref name="postingLogin"/>, else the default bot login) count toward the total and are not kept.
    /// </summary>
    public static (ReviewFindingReactions Reactions, IReadOnlyList<ReviewFindingReaction> Added) Apply(string? json, IReadOnlyList<CodeHostReaction> read,
        string? postingLogin, ReviewReactionSettings settings, DateTime now)
    {
        var (reactions, added, _) = ApplyAll(json, read, postingLogin, settings, now);
        return (reactions, added);
    }

    /// <summary><see cref="Apply"/>, with the reactions this read found removed.</summary>
    public static (ReviewFindingReactions Reactions, IReadOnlyList<ReviewFindingReaction> Added, IReadOnlyList<ReviewFindingReaction> Removed) ApplyAll(
        string? json, IReadOnlyList<CodeHostReaction> read, string? postingLogin, ReviewReactionSettings settings, DateTime now)
    {
        var items = (Read(json)?.Items ?? []).ToList();
        var current = read.Where(r => !ReviewThreadSync.IsPostingIdentity(r.Login, postingLogin))
            .DistinctBy(r => (Login: r.Login.ToLowerInvariant(), r.Content)).ToList();
        var added = new List<ReviewFindingReaction>();
        foreach (var reaction in current)
        {
            var at = items.FindIndex(i => Same(i, reaction));
            if (at < 0)
            {
                var item = new ReviewFindingReaction(reaction.Login, reaction.Content, Meaning(reaction.Content, settings),
                    reaction.CreatedAt == DateTime.MinValue ? now : reaction.CreatedAt, now);
                items.Add(item);
                added.Add(item);
            }
            else if (items[at].RemovedAt is not null)
            {
                items[at] = items[at] with { RemovedAt = null };
                added.Add(items[at]);
            }
        }

        var removed = new List<ReviewFindingReaction>();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].RemovedAt is null && !current.Any(r => Same(items[i], r)))
            {
                items[i] = items[i] with { RemovedAt = now };
                removed.Add(items[i]);
            }
        }

        return (new ReviewFindingReactions(read.Count, items), added, removed);
    }

    /// <summary>
    /// The learn signals of one read: a counted reaction seen for the first time writes its signal; a person whose counted reactions on the
    /// finding are all gone writes a withdrawal (<see cref="ReviewReplyIntent.Other"/>), which replaces their earlier one (the learn loop
    /// keeps a person's latest reaction signal per finding). <paramref name="isAuthor"/> says whether a login is the PR author.
    /// </summary>
    public static IReadOnlyList<ReviewLearnSignal> Signals(ReviewRun run, ReviewFinding finding, ReviewFindingReactions reactions,
        IReadOnlyList<ReviewFindingReaction> added, IReadOnlyList<ReviewFindingReaction> removed, Func<string, bool> isAuthor,
        ReviewReactionSettings settings, DateTime now)
    {
        var signals = added.Select(r => Signal(run, finding, r, isAuthor(r.Login), settings, now)).OfType<ReviewLearnSignal>().ToList();
        foreach (var gone in removed.Where(r => r.Meaning is Positive or Negative).DistinctBy(r => r.Login.ToLowerInvariant()))
        {
            if (reactions.Items.Any(i => i.RemovedAt is null && i.Meaning is Positive or Negative
                                         && string.Equals(i.Login, gone.Login, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (Signal(run, finding, gone, isAuthor(gone.Login), settings, now) is { } withdrawn)
            {
                withdrawn.Outcome = ReviewReplyIntent.Other;
                signals.Add(withdrawn);
            }
        }

        return signals;
    }

    /// <summary>
    /// The learn signal of a counted reaction: positive is <see cref="ReviewReplyIntent.Accepted"/> (confirmed useful), negative is
    /// <see cref="ReviewReplyIntent.FalsePositive"/> (a possible false positive). <see cref="ReviewLearnSignal.Confidence"/> carries how much it
    /// counts toward a proposal: the PR author's <see cref="ReviewReactionSettings.AuthorWeight"/>, anyone else's 1. Null for an ignored one.
    /// </summary>
    public static ReviewLearnSignal? Signal(ReviewRun run, ReviewFinding finding, ReviewFindingReaction reaction, bool byAuthor,
        ReviewReactionSettings settings, DateTime now)
    {
        if (reaction.Meaning is not (Positive or Negative))
            return null;
        return new ReviewLearnSignal
        {
            Id = Guid.NewGuid(), Kind = SignalKind, RunId = run.Id, FindingId = finding.Id, FindingKey = finding.Key, Repo = run.Subject.Repo,
            PrNumber = run.Subject.PrNumber, CheckId = finding.CheckId,
            Outcome = reaction.Meaning == Positive ? ReviewReplyIntent.Accepted : ReviewReplyIntent.FalsePositive,
            Confidence = byAuthor ? settings.AuthorWeight : 1, SourceUrl = finding.ExternalThreadUrl, SourceCommentId = finding.ExternalCommentId,
            ActorLogin = reaction.Login, Classifier = SignalKind, CreatedAt = now,
        };
    }

    /// <summary>The positive and negative reactions still on the findings whose kept reactions are <paramref name="jsons"/>.</summary>
    public static (int Positive, int Negative) Count(IEnumerable<string?> jsons)
    {
        int positive = 0, negative = 0;
        foreach (var json in jsons)
        {
            if (Read(json) is not { } reactions)
                continue;
            positive += reactions.Positive;
            negative += reactions.Negative;
        }

        return (positive, negative);
    }

    /// <summary>Positive over positive and negative, to three places; null without any.</summary>
    public static double? Precision(int positive, int negative) =>
        positive + negative == 0 ? null : Math.Round((double)positive / (positive + negative), 3);

    /// <summary>How much a learn signal counts toward a proposal: a reaction's weight, 1 for anything else.</summary>
    public static double Weight(ReviewLearnSignal signal) => signal.Kind == SignalKind ? signal.Confidence ?? 1 : 1;

    private static bool Same(ReviewFindingReaction item, CodeHostReaction reaction) =>
        string.Equals(item.Login, reaction.Login, StringComparison.OrdinalIgnoreCase) && item.Content == reaction.Content;
}

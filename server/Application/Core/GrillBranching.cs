using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Core;

/// <summary>GitHub #182: a question the viewer is not asked, and why (shown so it can be reopened).</summary>
public sealed record GrillSkippedQuestion(string Id, string Title, string Reason);

/// <summary>
/// GitHub #182, Wanted 5: branching on answers, on top of upstream's <c>deps</c> and frontier. A question may carry Antiphon's
/// additive <c>showIf</c> (every condition must hold) and <c>skipIf</c> (any condition rules it out), each a condition on an earlier
/// answer: <c>{"q":"q2","in":["B"]}</c>, <c>{"q":"q2","notIn":["A"]}</c> or <c>{"q":"q2","answered":true}</c>. A question the agent
/// withdrew carries <c>removed</c> (the reason). Conditions read the viewer's own answer first, then the settled decision, so a
/// question an answer ruled out is never shown to that person; one they reopened is shown anyway.
/// </summary>
public static class GrillBranching
{
    /// <summary>
    /// The state as one viewer's page sees it: questions out of scope for them are left out (with the reasons), and every
    /// question they answered shows their own answer. <paramref name="viewerAnswer"/> returns the viewer's current answer
    /// (upstream's answer shape) for a question id, or null.
    /// </summary>
    public static (JsonObject State, IReadOnlyList<GrillSkippedQuestion> Skipped) ForViewer(
        JsonObject state, Func<string, JsonObject?> viewerAnswer, IReadOnlySet<string> reopened)
    {
        var view = (JsonObject)state.DeepClone();
        if (view["questions"] is not JsonArray questions)
            return (view, []);

        var visible = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var skipped = new List<GrillSkippedQuestion>();
        var kept = new List<JsonNode?>();
        foreach (var node in questions)
        {
            if (node is not JsonObject q || GrillPatch.Str(q["id"]) is not { } id)
            {
                kept.Add(node?.DeepClone());
                continue;
            }

            var reason = SkipReason(q, cid => visible.TryGetValue(cid, out var c) ? EffectiveAnswer(c, viewerAnswer(cid)) : null);
            if (reason is not null && !reopened.Contains(id))
            {
                skipped.Add(new GrillSkippedQuestion(id, GrillPatch.Str(q["title"]) ?? id, reason));
                continue;
            }

            var copy = (JsonObject)q.DeepClone();
            if (viewerAnswer(id) is { } own)
            {
                copy["status"] = "answered";
                copy["answer"] = own.DeepClone();
                copy["updated"] = false;
            }

            visible[id] = q;
            kept.Add(copy);
        }

        view["questions"] = new JsonArray(kept.ToArray());
        if (skipped.Count > 0)
        {
            var line = "Not asked here: " + string.Join("; ", skipped.Select(s => $"{s.Id} ({s.Reason})"))
                + ". Reopen one from the card's Grill tab if it still matters.";
            view["note"] = GrillPatch.Str(view["note"]) is { Length: > 0 } note ? note + " " + line : line;
        }

        return (view, skipped);
    }

    /// <summary>Why <paramref name="q"/> is out of scope given the answers <paramref name="answerOf"/> reads, or null when it is asked.</summary>
    public static string? SkipReason(JsonObject q, Func<string, (JsonObject Answer, JsonObject Question)?> answerOf)
    {
        if (GrillPatch.Str(q["removed"]) is { } removed)
            return "removed: " + removed;
        var show = Conditions(q["showIf"]);
        var unmet = show.FirstOrDefault(c => !Holds(c, answerOf));
        if (unmet is not null)
            return "shown only if " + Describe(unmet);
        var met = Conditions(q["skipIf"]).FirstOrDefault(c => Holds(c, answerOf));
        return met is null ? null : "skipped because " + Describe(met);
    }

    /// <summary>The answer conditions read for one question: the viewer's own, else the settled one.</summary>
    public static (JsonObject Answer, JsonObject Question)? EffectiveAnswer(JsonObject question, JsonObject? own)
    {
        if (own is not null)
            return (own, question);
        return GrillPatch.Str(question["status"]) == "answered" && question["answer"] is JsonObject settled ? (settled, question) : null;
    }

    /// <summary>The option letters an answer picks: its options, its option, or for an accept the recommendation's.</summary>
    public static IReadOnlyList<string> Keys(JsonObject answer, JsonObject question)
    {
        static IReadOnlyList<string> Of(JsonObject? x) =>
            x?["options"] is JsonArray list ? list.Select(GrillPatch.Str).OfType<string>().ToList()
            : GrillPatch.Str(x?["option"]) is { } one ? [one] : [];
        var keys = Of(answer);
        return keys.Count == 0 && GrillPatch.Str(answer["kind"]) == "accept" ? Of(question["rec"] as JsonObject) : keys;
    }

    private static IReadOnlyList<JsonObject> Conditions(JsonNode? node) => node switch
    {
        JsonArray list => list.OfType<JsonObject>().ToList(),
        JsonObject one => [one],
        _ => [],
    };

    private static bool Holds(JsonObject condition, Func<string, (JsonObject Answer, JsonObject Question)?> answerOf)
    {
        var id = GrillPatch.Str(condition["q"]) ?? "";
        var answer = answerOf(id);
        if (condition["answered"] is JsonValue answered && answered.TryGetValue<bool>(out var wanted))
            return (answer is not null) == wanted;
        if (answer is not { } found)
            return false;
        var keys = Keys(found.Answer, found.Question);
        if (condition["in"] is JsonArray any)
            return any.Select(GrillPatch.Str).Any(k => k is not null && keys.Contains(k));
        if (condition["notIn"] is JsonArray none)
            return !none.Select(GrillPatch.Str).Any(k => k is not null && keys.Contains(k));
        return false;
    }

    private static string Describe(JsonObject condition)
    {
        var id = GrillPatch.Str(condition["q"]) ?? "?";
        if (condition["answered"] is JsonValue answered && answered.TryGetValue<bool>(out var wanted))
            return wanted ? $"{id} is answered" : $"{id} is unanswered";
        if (condition["in"] is JsonArray any)
            return $"{id} is {string.Join(" or ", any.Select(GrillPatch.Str))}";
        if (condition["notIn"] is JsonArray none)
            return $"{id} is not {string.Join(" or ", none.Select(GrillPatch.Str))}";
        return id;
    }
}

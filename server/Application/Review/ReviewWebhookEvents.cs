using System.Text.Json;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>A decoded webhook event (GitHub #100): its type, action, payload and delivery id.</summary>
public sealed record ReviewWebhookEvent(string EventType, string? Action, JsonElement Payload, string? DeliveryId, bool Redacted);

public enum ReviewTriggerKind
{
    Ignore,

    /// <summary>Run a poll pass for the repository now: new and changed PRs, closes and merges, comment commands.</summary>
    PollRepository,

    /// <summary>Refresh the PR's open run now: thread and reply sync (#64), a moved head, a close (#65).</summary>
    RefreshPullRequest,

    /// <summary>A branch moved: refresh the open runs whose base it is.</summary>
    BaseMoved,
}

/// <summary>What an event asks for (GitHub #100). Events are hints: every action re-reads the code host.</summary>
public sealed record ReviewTriggerAction(ReviewTriggerKind Kind, string EventType, string? Repo, long? RepositoryId, int? PrNumber, string? Branch,
    string Reason, string DedupeKey);

/// <summary>
/// GitHub #100: decodes a Kafka message into a webhook event, using <c>Review:Triggers:Kafka:Envelope</c>, and maps it to a
/// trigger action. Pure: no I/O.
/// </summary>
public static class ReviewWebhookEvents
{
    public static readonly IReadOnlySet<string> OpenActions = new HashSet<string>(["opened", "reopened", "ready_for_review"], StringComparer.Ordinal);
    public static readonly IReadOnlySet<string> FilterActions =
        new HashSet<string>(["labeled", "unlabeled", "converted_to_draft", "edited"], StringComparer.Ordinal);

    /// <summary>The event, or null with a reason when the message cannot be read.</summary>
    public static (ReviewWebhookEvent? Event, string? Error) Decode(string? key, IReadOnlyDictionary<string, string> headers, string? value,
        ReviewKafkaEnvelopeSettings envelope)
    {
        if (string.IsNullOrWhiteSpace(value))
            return (null, "empty message");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(value);
        }
        catch (JsonException ex)
        {
            return (null, $"not JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            // A producer may serialise the envelope as a JSON string inside the value.
            if (root.ValueKind == JsonValueKind.String && root.GetString() is { } inner)
                return Decode(key, headers, inner, envelope);

            var type = Locate(envelope.EventType, key, headers, root)?.ToString() ?? key;
            if (string.IsNullOrWhiteSpace(type))
                return (null, "no event type in the message");
            var payloadLocation = string.Equals(envelope.Kind, "Wrapped", StringComparison.OrdinalIgnoreCase) && envelope.Payload == "value"
                ? "field:payload"
                : envelope.Payload;
            if (Locate(payloadLocation, key, headers, root) is not JsonElement { ValueKind: JsonValueKind.Object } payload)
                return (null, "no payload object in the message");
            var redacted = Locate(envelope.Redacted, key, headers, root) is JsonElement { ValueKind: JsonValueKind.True };
            var delivery = Locate(envelope.DeliveryId, key, headers, root)?.ToString();
            var action = payload.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            return (new ReviewWebhookEvent(type.Trim(), action, payload.Clone(), string.IsNullOrWhiteSpace(delivery) ? null : delivery, redacted), null);
        }
    }

    /// <summary>A location's value: a JSON element for a field or the value, a string for a header or the key.</summary>
    private static object? Locate(string location, string? key, IReadOnlyDictionary<string, string> headers, JsonElement root)
    {
        if (string.IsNullOrWhiteSpace(location) || location.Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;
        if (location.Equals("key", StringComparison.OrdinalIgnoreCase))
            return key;
        if (location.Equals("value", StringComparison.OrdinalIgnoreCase))
            return root;
        if (location.StartsWith("header:", StringComparison.OrdinalIgnoreCase))
        {
            var name = location[7..];
            return headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        }

        if (!location.StartsWith("field:", StringComparison.OrdinalIgnoreCase))
            return null;
        var current = root;
        foreach (var part in location[6..].Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
                return null;
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : current;
    }

    /// <summary>The action an event asks for. Unknown, redacted or irrelevant events are ignored.</summary>
    public static ReviewTriggerAction Map(ReviewWebhookEvent evt, string commandPrefix)
    {
        var p = evt.Payload;
        var repo = Str(p, "repository", "full_name");
        long? repoId = p.TryGetProperty("repository", out var r) && r.TryGetProperty("id", out var id) && id.TryGetInt64(out var n) ? n : null;
        ReviewTriggerAction Act(ReviewTriggerKind kind, int? pr, string? branch, string reason, string detail) =>
            new(kind, evt.EventType, repo, repoId, pr, branch, reason,
                evt.DeliveryId ?? $"{evt.EventType}|{evt.Action}|{repoId?.ToString() ?? repo}|{pr}|{branch}|{detail}");
        ReviewTriggerAction Ignore(string reason) => Act(ReviewTriggerKind.Ignore, null, null, reason, "");

        if (evt.Redacted)
            return Ignore("redacted event");
        if (repo is null && repoId is null)
            return Ignore("no repository");

        switch (evt.EventType)
        {
            case "pull_request":
            {
                var pr = Int(p, "number") ?? Int(p, "pull_request", "number");
                var head = Str(p, "pull_request", "head", "sha") ?? "";
                var updated = Str(p, "pull_request", "updated_at") ?? "";
                if (evt.Action is "synchronize")
                    return Act(ReviewTriggerKind.RefreshPullRequest, pr, null, "head moved", head);
                if (evt.Action is "closed")
                    return Act(ReviewTriggerKind.PollRepository, pr, null, Bool(p, "pull_request", "merged") ? "merged" : "closed", head);
                if (evt.Action is { } open && OpenActions.Contains(open))
                    return Act(ReviewTriggerKind.PollRepository, pr, null, $"pull request {open}", head);
                if (evt.Action is { } filter && FilterActions.Contains(filter))
                    return Act(ReviewTriggerKind.PollRepository, pr, null, $"pull request {filter}: filters re-evaluated", updated + head);
                return Ignore($"pull_request {evt.Action}");
            }
            case "issue_comment":
            {
                if (evt.Action != "created" || !p.TryGetProperty("issue", out var issue) || !issue.TryGetProperty("pull_request", out _))
                    return Ignore("not a new PR comment");
                var body = Str(p, "comment", "body") ?? "";
                if (!body.TrimStart().StartsWith(commandPrefix, StringComparison.OrdinalIgnoreCase))
                    return Ignore("not a command");
                return Act(ReviewTriggerKind.PollRepository, Int(issue, "number"), null, "PR comment command", Str(p, "comment", "id") ?? "");
            }
            case "pull_request_review_comment" or "pull_request_review" or "pull_request_review_thread":
            {
                var pr = Int(p, "pull_request", "number");
                var subject = Str(p, "comment", "id") ?? Str(p, "review", "id") ?? Str(p, "thread", "node_id") ?? evt.Action ?? "";
                // CARD-2213: a second edit of one comment, or a thread resolved again, is a new hint. A thread carries no
                // timestamp of its own, so the PR's updated_at stands in; a true redelivery repeats every field.
                var changed = Str(p, "comment", "updated_at") ?? Str(p, "review", "updated_at") ?? Str(p, "review", "submitted_at") ?? "";
                var detail = $"{subject}|{changed}|{Str(p, "pull_request", "updated_at")}";
                return pr is null ? Ignore("no pull request") : Act(ReviewTriggerKind.RefreshPullRequest, pr, null, $"{evt.EventType} {evt.Action}", detail);
            }
            case "push":
            {
                var reference = Str(p, "ref") ?? "";
                if (!reference.StartsWith("refs/heads/", StringComparison.Ordinal) || Bool(p, "deleted"))
                    return Ignore("not a branch update");
                return Act(ReviewTriggerKind.BaseMoved, null, reference["refs/heads/".Length..], "branch moved", Str(p, "after") ?? "");
            }
            default:
                return Ignore($"{evt.EventType} is not used");
        }
    }

    private static string? Str(JsonElement e, params string[] path)
    {
        foreach (var part in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(part, out e))
                return null;
        }

        return e.ValueKind switch { JsonValueKind.String => e.GetString(), JsonValueKind.Number => e.GetRawText(), _ => null };
    }

    private static int? Int(JsonElement e, params string[] path) => int.TryParse(Str(e, path), out var n) ? n : null;

    private static bool Bool(JsonElement e, params string[] path)
    {
        foreach (var part in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(part, out e))
                return false;
        }

        return e.ValueKind == JsonValueKind.True;
    }
}

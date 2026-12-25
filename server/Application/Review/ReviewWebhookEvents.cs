using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>A decoded webhook event (GitHub #100): its type, action, payload and delivery id.</summary>
public sealed record ReviewWebhookEvent(string EventType, string? Action, JsonElement Payload, string? DeliveryId, bool Redacted, DateTimeOffset? ProducedAt = null);

public enum ReviewTriggerKind
{
    Ignore,
    Unrecognised,

    /// <summary>Process a PR conversation command or a native review request.</summary>
    Command,

    /// <summary>Resolve and apply a single PR hint.</summary>
    RefreshPullRequest,

    /// <summary>A branch moved: refresh the open runs whose base it is.</summary>
    BaseMoved,
    TeamMembershipChanged,
    RepositoryMetadataChanged,
}

/// <summary>What an event asks for (GitHub #100). Events are hints: every action re-reads the code host.</summary>
/// <param name="HeadSha">GitHub #282: a check event's commit; with no PR number it finds the tracked runs at that head.</param>
public sealed record ReviewTriggerAction(ReviewTriggerKind Kind, string EventType, string? Repo, long? RepositoryId, int? PrNumber, string? Branch,
    string Reason, string DedupeKey, string? Action = null, string? DeliveryId = null, string? HeadSha = null)
{
    public CodeHostReviewRequest? Request { get; init; }

    /// <summary>GitHub #334: a review that approved a head, or a dismissed review: a gate input as well as a thread refresh.</summary>
    public ReviewHostReviewHint? HostReview { get; init; }
}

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
        ReviewKafkaEnvelopeSettings envelope) => Decode(key, headers, value, envelope, 0, out _);

    internal static (ReviewWebhookEvent? Event, string? Error) Decode(string? key, IReadOnlyDictionary<string, string> headers, string? value,
        ReviewKafkaEnvelopeSettings envelope, out ReviewWebhookEvent? partial) => Decode(key, headers, value, envelope, 0, out partial);

    private static (ReviewWebhookEvent? Event, string? Error) Decode(string? key, IReadOnlyDictionary<string, string> headers, string? value,
        ReviewKafkaEnvelopeSettings envelope, int unwrapDepth, out ReviewWebhookEvent? partial)
    {
        var headerType = Locate(envelope.EventType, key, headers, default) as string ?? key;
        var headerDelivery = Locate(envelope.DeliveryId, key, headers, default) as string;
        partial = new(string.IsNullOrWhiteSpace(headerType) ? "undecodable" : headerType.Trim(),
            null, default, headerDelivery, false);
        if (string.IsNullOrWhiteSpace(value))
            return (null, "empty message");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(value);
        }
        catch (JsonException)
        {
            return (null, "not JSON");
        }

        using (doc)
        {
            var root = doc.RootElement;
            // A producer may serialise the envelope as a JSON string inside the value.
            if (root.ValueKind == JsonValueKind.String && root.GetString() is { } inner)
                return unwrapDepth < 4 ? Decode(key, headers, inner, envelope, unwrapDepth + 1, out partial) : (null, "too many envelope layers");

            var type = Locate(envelope.EventType, key, headers, root) as string ?? key;
            var payloadLocation = string.Equals(envelope.Kind, "Wrapped", StringComparison.OrdinalIgnoreCase) && envelope.Payload == "value"
                ? "field:payload"
                : envelope.Payload;
            var delivery = Locate(envelope.DeliveryId, key, headers, root) as string;
            if (Locate(payloadLocation, key, headers, root) is not JsonElement { ValueKind: JsonValueKind.Object } payload)
            {
                partial = new(string.IsNullOrWhiteSpace(type) ? "undecodable" : type.Trim(),
                    null, root.Clone(), delivery, false);
                return (null, "no payload object in the message");
            }
            var redacted = Locate(envelope.Redacted, key, headers, root) is JsonElement { ValueKind: JsonValueKind.True };
            var action = payload.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var evt = new ReviewWebhookEvent(string.IsNullOrWhiteSpace(type) ? "undecodable" : type.Trim(),
                action, payload.Clone(), string.IsNullOrWhiteSpace(delivery) ? null : delivery, redacted);
            if (!string.IsNullOrWhiteSpace(type))
                return (evt, null);
            partial = evt;
            return (null, "no event type in the message");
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

    private static readonly IReadOnlyDictionary<string, string[]> IrrelevantActions = new Dictionary<string, string[]>
    {
        ["pull_request"] = ["assigned", "unassigned", "review_request_removed", "locked", "unlocked",
            "milestoned", "demilestoned", "auto_merge_enabled", "auto_merge_disabled", "enqueued", "dequeued"],
        ["issue_comment"] = ["edited", "deleted"],
        ["pull_request_review"] = [],
        ["pull_request_review_comment"] = [],
        ["pull_request_review_thread"] = [],
        ["push"] = [],
        // GitHub #282: a finished check moves on a run waiting for the checks.
        ["check_run"] = ["created", "requested_action", "rerequested"],
        ["check_suite"] = ["requested", "rerequested"],
        ["status"] = [],
        ["repository"] = [],
        ["custom_property_values"] = [],
    };

    // Event names can come from arbitrary Kafka keys. Only mapped names are suitable for diagnostics.
    internal static string KnownEventType(string? type) =>
        type is "organization" or "membership" or "team" || type is not null && IrrelevantActions.ContainsKey(type) ? type : "other";

    /// <summary>The action an event asks for, including deliberate ignores and unrecognised messages.</summary>
    public static ReviewTriggerAction Map(ReviewWebhookEvent evt, string commandPrefix)
    {
        var p = evt.Payload;
        var repo = Str(p, "repository", "full_name");
        long? repoId = long.TryParse(Str(p, "repository", "id"), out var id) ? id : null;
        var number = evt.EventType == "issue_comment"
            ? PrIssueNumber(p)
            : Int(p, "number") ?? Int(p, "pull_request", "number");
        ReviewTriggerAction Act(ReviewTriggerKind kind, int? pr, string? branch, string reason, string detail) =>
            new(kind, evt.EventType, repo, repoId, pr, branch, reason,
                evt.DeliveryId ?? $"{evt.EventType}|{evt.Action}|{repoId?.ToString() ?? repo}|{pr}|{branch}|{detail}", evt.Action, evt.DeliveryId);
        ReviewTriggerAction Ignore(string reason) => Act(ReviewTriggerKind.Ignore, number, null, reason, "");

        if (evt.Redacted)
            return Ignore("redacted event");
        ReviewTriggerAction Unknown(string reason) => Act(ReviewTriggerKind.Unrecognised, number, null, reason, "");
        // GitHub #235: an organization member leaving (or joining) changes every team of theirs: invalidate the org's cached
        // memberships for that login and resync the teams.
        if (evt.EventType == "organization")
        {
            if (evt.Action is not ("member_added" or "member_removed" or "renamed"))
                return Ignore("action is not used");
            var org = Str(p, "organization", "login");
            if (org is null)
                return Unknown("no organization");
            return Act(ReviewTriggerKind.TeamMembershipChanged, null, null, "organization membership changed",
                $"{org}/*|{Str(p, "membership", "user", "login")}|");
        }
        if (evt.EventType is "membership" or "team")
        {
            if (evt.EventType == "membership" && evt.Action is not ("added" or "removed")
                || evt.EventType == "team" && evt.Action is not ("created" or "edited" or "deleted"))
                return Ignore("action is not used");
            var org = Str(p, "organization", "login") ?? Str(p, "team", "organization", "login");
            var team = Str(p, "team", "slug");
            if (org is null || team is null)
                return Unknown("no team");
            return Act(ReviewTriggerKind.TeamMembershipChanged, null, null, "team membership cache changed",
                $"{org}/{team}|{Str(p, "member", "login")}|{Str(p, "team", "id")}");
        }
        if (!IrrelevantActions.TryGetValue(evt.EventType, out var irrelevant))
            return Ignore("event type is not used");
        if (irrelevant.Contains(evt.Action, StringComparer.Ordinal))
            return Ignore("action is not used");
        if (repo is null && repoId is null)
            return Unknown("no repository");

        switch (evt.EventType)
        {
            case "pull_request":
            {
                var pr = number;
                if (evt.Action == "review_requested")
                {
                    if (pr is null)
                        return Unknown("no pull request");
                    var at = DateTimeOffset.TryParse(Str(p, "pull_request", "updated_at"), out var timestamp)
                        ? timestamp.UtcDateTime : evt.ProducedAt?.UtcDateTime;
                    if (ReviewRequest(p, "sender", at) is not { } request)
                        return Ignore("no human review request");
                    return Act(ReviewTriggerKind.Command, pr, null, "Re-request review", request.ClaimId(pr.Value))
                        with { Request = request };
                }
                var head = Str(p, "pull_request", "head", "sha") ?? "";
                if (evt.Action is not ("closed" or "synchronize") && !OpenActions.Contains(evt.Action ?? "") && !FilterActions.Contains(evt.Action ?? ""))
                    return Unknown("unknown action");
                if (pr is null)
                    return Unknown("no pull request");
                if (evt.Action is not "closed" && string.IsNullOrWhiteSpace(head))
                    return Unknown("no head SHA");
                var updated = Str(p, "pull_request", "updated_at") ?? "";
                if (evt.Action is "synchronize")
                    return Act(ReviewTriggerKind.RefreshPullRequest, pr, null, "head moved", head);
                if (evt.Action is "closed")
                    return Act(ReviewTriggerKind.RefreshPullRequest, pr, null, Bool(p, "pull_request", "merged") ? "merged" : "closed", head);
                if (evt.Action is { } open && OpenActions.Contains(open))
                    return Act(ReviewTriggerKind.RefreshPullRequest, pr, null, $"pull request {open}", head);
                if (evt.Action is { } filter && FilterActions.Contains(filter))
                    return Act(ReviewTriggerKind.RefreshPullRequest, pr, null, $"pull request {filter}: filters re-evaluated", updated + head);
                return Unknown("unknown action");
            }
            case "issue_comment":
            {
                if (evt.Action != "created")
                    return Unknown("unknown action");
                if (!p.TryGetProperty("issue", out var issue) || issue.ValueKind != JsonValueKind.Object)
                    return Unknown("no issue object");
                if (!issue.TryGetProperty("pull_request", out _))
                    return Ignore("not a PR comment");
                var body = Str(p, "comment", "body");
                if (body is null)
                    return Unknown("no comment body");
                var comment = Str(p, "comment", "id");
                if (number is not { } pr || string.IsNullOrWhiteSpace(comment))
                    return Unknown("no pull request or comment id");
                return commandPrefix.Length > 0 && body.TrimStart().StartsWith(commandPrefix, StringComparison.OrdinalIgnoreCase)
                    ? Act(ReviewTriggerKind.Command, pr, null, "PR comment command", comment)
                    : Act(ReviewTriggerKind.RefreshPullRequest, pr, null, "PR comment", comment);
            }
            case "pull_request_review_comment" or "pull_request_review" or "pull_request_review_thread":
            {
                var known = evt.EventType switch
                {
                    "pull_request_review" => evt.Action is "submitted" or "edited" or "dismissed",
                    "pull_request_review_comment" => evt.Action is "created" or "edited" or "deleted",
                    _ => evt.Action is "resolved" or "unresolved",
                };
                if (!known)
                    return Unknown("unknown action");
                var pr = Int(p, "pull_request", "number");
                var subject = Str(p, "comment", "id") ?? Str(p, "review", "id") ?? Str(p, "thread", "node_id") ?? evt.Action ?? "";
                // CARD-2213: a second edit of one comment, or a thread resolved again, is a new hint. A thread carries no
                // timestamp of its own, so the PR's updated_at stands in; a true redelivery repeats every field.
                var changed = Str(p, "comment", "updated_at") ?? Str(p, "review", "updated_at") ?? Str(p, "review", "submitted_at") ?? "";
                var detail = $"{subject}|{changed}|{Str(p, "pull_request", "updated_at")}";
                return pr is null
                    ? Unknown("no pull request")
                    : Act(ReviewTriggerKind.RefreshPullRequest, pr, null, $"{evt.EventType} {evt.Action}", detail) with { HostReview = HostReview(evt) };
            }
            case "check_run" or "check_suite" or "status":
            {
                // GitHub #282: a check finished: the tracked runs at that head read their checks again. Antiphon's own statuses and a
                // status still pending change nothing.
                var name = evt.EventType switch
                {
                    "status" => Str(p, "context"),
                    "check_run" => Str(p, "check_run", "name"),
                    _ => Str(p, "check_suite", "app", "slug"),
                };
                if (name is { } own && own.StartsWith(Execution.ReviewChecksWait.OwnPrefix, StringComparison.OrdinalIgnoreCase))
                    return Ignore("Antiphon's own status");
                if (evt.EventType == "status" ? Str(p, "state") == "pending" : evt.Action != "completed")
                    return evt.EventType == "status" ? Ignore("a pending status") : Unknown("unknown action");
                var head = evt.EventType == "status" ? Str(p, "sha") : Str(p, evt.EventType, "head_sha");
                if (string.IsNullOrWhiteSpace(head))
                    return Unknown("no head SHA");
                var pr = evt.EventType == "status" ? null : FirstPullRequest(p, evt.EventType);
                var state = Str(p, "state") ?? Str(p, evt.EventType, "conclusion");
                return Act(ReviewTriggerKind.RefreshPullRequest, pr, null, $"{evt.EventType} {name} {state}", $"{name}|{head}|{state}|{Str(p, "id") ?? Str(p, evt.EventType, "id")}")
                    with { HeadSha = head };
            }
            case "repository" when evt.Action == "edited":
            case "custom_property_values":
                return Act(ReviewTriggerKind.RepositoryMetadataChanged, null, null, "repository selectors refreshed",
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(p.GetRawText()))));
            case "push":
            {
                if (evt.Action is not null)
                    return Unknown("unknown action");
                if (Str(p, "ref") is not { Length: > 0 } reference)
                    return Unknown("no ref");
                if (!reference.StartsWith("refs/heads/", StringComparison.Ordinal) || Bool(p, "deleted"))
                    return Ignore("not a branch update");
                if (Str(p, "after") is not { Length: > 0 } after || reference.Length == "refs/heads/".Length)
                    return Unknown("no branch or head SHA");
                return Act(ReviewTriggerKind.BaseMoved, null, reference["refs/heads/".Length..], "branch moved", after);
            }
            default:
                return Ignore($"{evt.EventType} is not used");
        }
    }

    /// <summary>GitHub #351: <see cref="Map(ReviewWebhookEvent, string)"/>, with a comment that mentions one of the handles as a command.</summary>
    public static ReviewTriggerAction Map(ReviewWebhookEvent evt, string commandPrefix, IReadOnlyCollection<string> mentions)
    {
        var action = Map(evt, commandPrefix);
        return MayMention(action, evt) ? AsMention(action, evt, mentions) : action;
    }

    /// <summary>GitHub #351: a plain PR comment that could address the bot (it holds an <c>@</c>).</summary>
    internal static bool MayMention(ReviewTriggerAction action, ReviewWebhookEvent evt) =>
        action is { Kind: ReviewTriggerKind.RefreshPullRequest, EventType: "issue_comment", Reason: "PR comment" }
        && Str(evt.Payload, "comment", "body")?.Contains('@') == true;

    /// <summary>GitHub #351: the action as a <c>PR mention</c> command when the comment addresses one of the handles.</summary>
    internal static ReviewTriggerAction AsMention(ReviewTriggerAction action, ReviewWebhookEvent evt, IReadOnlyCollection<string> mentions)
    {
        if (!MayMention(action, evt) || mentions.Count == 0)
            return action;
        var body = Str(evt.Payload, "comment", "body") ?? "";
        return ReviewCommand.Parse(body, "", mentions, Str(evt.Payload, "comment", "user", "login")) is { IsMention: true }
            ? action with { Kind = ReviewTriggerKind.Command, Reason = "PR mention" }
            : action;
    }

    /// <summary>
    /// GitHub #334: a submitted review whose state is <c>approved</c>, or a dismissed review, with its id, author and the head it was for;
    /// null for any other review event.
    /// </summary>
    internal static ReviewHostReviewHint? HostReview(ReviewWebhookEvent evt)
    {
        if (evt.EventType != "pull_request_review" || evt.Action is not ("submitted" or "dismissed"))
            return null;
        var p = evt.Payload;
        var state = Str(p, "review", "state") ?? "";
        if (evt.Action == "submitted" && !string.Equals(state, "approved", StringComparison.OrdinalIgnoreCase))
            return null;
        var id = Str(p, "review", "id");
        var login = Str(p, "review", "user", "login");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(login))
            return null;
        return new ReviewHostReviewHint(id, login, state, Str(p, "review", "commit_id"), evt.Action, Str(p, "review", "author_association"));
    }

    /// <summary>GitHub #282: the first PR a check run or suite names (GitHub lists those of the same repository only).</summary>
    private static int? FirstPullRequest(JsonElement payload, string type) =>
        payload.TryGetProperty(type, out var check) && check.ValueKind == JsonValueKind.Object && check.TryGetProperty("pull_requests", out var prs)
            && prs.ValueKind == JsonValueKind.Array
            ? prs.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("number", out var n)
                && n.TryGetInt32(out var number) ? number : (int?)null).FirstOrDefault(n => n is not null)
            : null;

    internal static ReviewTriggerEvent Trigger(ReviewTriggerAction action) => action.EventType switch
    {
        "push" => ReviewTriggerEvent.BaseMoved,
        "pull_request" => action.Action switch
        {
            "opened" => ReviewTriggerEvent.Opened,
            "reopened" => ReviewTriggerEvent.Reopened,
            "ready_for_review" => ReviewTriggerEvent.ReadyForReview,
            "labeled" => ReviewTriggerEvent.Labeled,
            "unlabeled" => ReviewTriggerEvent.Unlabeled,
            "edited" => ReviewTriggerEvent.Edited,
            "synchronize" => ReviewTriggerEvent.Synchronize,
            "closed" => ReviewTriggerEvent.Closed,
            _ => ReviewTriggerEvent.Other,
        },
        _ => ReviewTriggerEvent.Other,
    };

    internal static bool CanStart(ReviewTriggerEvent trigger) =>
        trigger is ReviewTriggerEvent.Opened or ReviewTriggerEvent.Reopened or ReviewTriggerEvent.ReadyForReview
            or ReviewTriggerEvent.Labeled or ReviewTriggerEvent.Unlabeled or ReviewTriggerEvent.Edited or ReviewTriggerEvent.Synchronize;

    internal static bool HasStartFacts(ReviewWebhookEvent? evt)
    {
        var payload = evt?.Payload ?? default;
        return payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("pull_request", out var pr)
            && pr.ValueKind == JsonValueKind.Object && pr.TryGetProperty("draft", out _)
            && pr.TryGetProperty("labels", out _) && Str(pr, "user", "login") is not null && Str(pr, "base", "ref") is not null;
    }

    internal static ReviewTriggerFacts Facts(ReviewWebhookEvent? evt)
    {
        var payload = evt?.Payload ?? default;
        var labels = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("pull_request", out var pr)
            && pr.ValueKind == JsonValueKind.Object && pr.TryGetProperty("labels", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(label => Str(label, "name")).OfType<string>().ToArray() : [];
        return new(Str(payload, "pull_request", "user", "login") ?? "", Bool(payload, "pull_request", "draft"),
            Str(payload, "pull_request", "base", "ref") ?? "", labels, Str(payload, "pull_request", "head", "sha") ?? "",
            AuthorAssociation: Str(payload, "pull_request", "author_association"));
    }

    // The timeline and the webhook name the same actor and target in slightly different envelopes.
    internal static CodeHostReviewRequest? ReviewRequest(JsonElement payload, string actorField, DateTime? at)
    {
        var actor = Str(payload, actorField, "login");
        if (at is null || string.IsNullOrWhiteSpace(actor) || ReviewCostReport.IsBot(actor)
            || Str(payload, actorField, "type") is not (null or "User"))
            return null;
        var login = Str(payload, "requested_reviewer", "login");
        var team = Str(payload, "requested_team", "slug");
        return string.IsNullOrWhiteSpace(login) && string.IsNullOrWhiteSpace(team)
            ? null : new(new(login, team), actor, at.Value);
    }

    internal static CodeHostConversationComment? Comment(ReviewWebhookEvent? evt, int number)
    {
        if (evt is not { EventType: "issue_comment", Action: "created" } || Str(evt.Payload, "comment", "id") is not { } id
            || Str(evt.Payload, "comment", "body") is not { } body)
            return null;

        DateTimeOffset.TryParse(Str(evt.Payload, "comment", "created_at"), out var created);
        return new(id, number, Str(evt.Payload, "comment", "user", "login") ?? "",
            Str(evt.Payload, "comment", "author_association") ?? "", body, created.UtcDateTime);
    }

    internal static ReviewRepositoryMetadata Metadata(ReviewWebhookEvent evt)
    {
        if (evt.Payload.ValueKind != JsonValueKind.Object)
            return new(null, null);
        evt.Payload.TryGetProperty("repository", out var repository);
        var metadata = ReviewRepositoryMetadataJson.Read(repository);
        if (evt.EventType != "custom_property_values" || !evt.Payload.TryGetProperty("new_property_values", out var values)
            || values.ValueKind != JsonValueKind.Array)
            return metadata;
        var properties = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var item in values.EnumerateArray())
            if (Str(item, "property_name") is { } name && item.TryGetProperty("value", out var value))
                properties[name] = ReviewRepositoryMetadataJson.Values(value);
        return metadata with { CustomProperties = properties };
    }

    internal static bool TouchesCodeOwners(JsonElement payload) =>
        TouchesPath(payload, path => ReviewCodeOwners.Locations.Contains(path));

    /// <summary>CARD-2575: what a push payload shows about CODEOWNERS.</summary>
    internal enum CodeOwnersEvidence { Untouched, Touched, Uncertain }

    /// <summary>GitHub lists at most 2,048 commits in a push payload.</summary>
    internal const int PushCommitLimit = 2048;

    /// <summary>
    /// CARD-2575: a listed commit (or <c>head_commit</c>) that adds, modifies or removes a CODEOWNERS path is <c>Touched</c>. Otherwise the
    /// list is complete, so <c>Untouched</c>, unless it is missing or malformed, shorter than the reported <c>size</c>, or, with no count,
    /// at GitHub's commit limit: then <c>Uncertain</c>.
    /// </summary>
    internal static CodeOwnersEvidence CodeOwnersPushEvidence(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return CodeOwnersEvidence.Uncertain;
        if (TouchesCodeOwners(payload))
            return CodeOwnersEvidence.Touched;
        if (!payload.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array
            || commits.EnumerateArray().Any(commit => commit.ValueKind != JsonValueKind.Object))
            return CodeOwnersEvidence.Uncertain;
        var listed = commits.GetArrayLength();
        var omitted = Int(payload, "size") is { } size and >= 0 ? size > listed : listed >= PushCommitLimit;
        return omitted ? CodeOwnersEvidence.Uncertain : CodeOwnersEvidence.Untouched;
    }

    internal static bool TouchesAntiphon(JsonElement payload) =>
        TouchesPath(payload, path => path.StartsWith(".antiphon/", StringComparison.Ordinal));

    private static bool TouchesPath(JsonElement payload, Func<string, bool> matches)
    {
        return (payload.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Array
                && commits.EnumerateArray().Any(Touches))
            || (payload.TryGetProperty("head_commit", out var head) && Touches(head));

        bool Touches(JsonElement commit) => commit.ValueKind == JsonValueKind.Object
            && new[] { "added", "modified", "removed" }.Any(kind => commit.TryGetProperty(kind, out var paths)
                && paths.ValueKind == JsonValueKind.Array && paths.EnumerateArray().Any(path =>
                    path.ValueKind == JsonValueKind.String && matches(path.GetString()!)));
    }

    internal static string? Str(JsonElement e, params string[] path)
    {
        foreach (var part in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(part, out e))
                return null;
        }

        return e.ValueKind switch { JsonValueKind.String => e.GetString(), JsonValueKind.Number => e.GetRawText(), _ => null };
    }

    private static int? PrIssueNumber(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("issue", out var issue)
        && issue.ValueKind == JsonValueKind.Object && issue.TryGetProperty("pull_request", out _)
            ? Int(issue, "number") : null;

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

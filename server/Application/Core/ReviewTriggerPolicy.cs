using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Core;

public enum ReviewTriggerScope { Instance, Org, Team, Repo, User }
public enum ReviewStartMode { Auto, Label, Command, Off }
public enum ReviewUpdateMode { Auto, Command, Off }
public enum ReviewBaseMovedMode { Auto, Off }
public enum ReviewTriggerEvent { Opened, Reopened, ReadyForReview, Labeled, Unlabeled, Edited, Synchronize, Closed, Review, Recheck, BaseMoved, Other, Skip, Unskip, Pause, Resume, Approval }
public enum ReviewTrackedState { None, Open, ClosedWithPr }
public enum ReviewTriggerResult { StartRun, NewRound, UpdateRun, Refuse, Ignore }

public sealed record ReviewTriggerRuleSettings
{
    public ReviewRepositorySelector? Selector { get; init; }
    public bool? EnrollBySelector { get; init; }
    public int? MaxRunsPerDay { get; init; }

    /// <summary>
    /// GitHub #273: the scope's daily (UTC) spend budget in USD. Once the model cost recorded today in the scope reaches it, new
    /// automatic runs and rounds wait for a command; runs already working finish.
    /// </summary>
    public decimal? MaxUsdPerDay { get; init; }

    /// <summary>GitHub #273: the scope's daily cap on automatic rounds, a new run's first round included.</summary>
    public int? MaxRoundsPerDay { get; init; }

    /// <summary>
    /// GitHub #303: a <c>review.cap.warning</c> once per UTC day when today's runs, rounds or spend in the scope reach each of these
    /// percentages (1 to 100) of the scope's <see cref="MaxRunsPerDay"/>, <see cref="MaxRoundsPerDay"/> or <see cref="MaxUsdPerDay"/>.
    /// </summary>
    public IReadOnlyList<int>? NotifyAtPercent { get; init; }

    /// <summary>GitHub #303: a <c>review.cap.warning</c> once per UTC day when the scope's spend today reaches this many USD.</summary>
    public decimal? NotifyAtUsd { get; init; }

    /// <summary>GitHub #303: a chat channel and people told of the scope's cap notices, besides the events.</summary>
    public ReviewCapNotifyTargets? Notify { get; init; }
    [JsonConverter(typeof(ReviewTriggerAppliesToConverter))]
    public IReadOnlyList<string>? AppliesTo { get; init; }

    /// <summary>
    /// GitHub #271: how <c>appliesTo: [owners]</c> matches a file's code owners: <c>any</c> (the default) when the team or user is anywhere
    /// in the owner list of the file's last matching CODEOWNERS line, <c>first</c> only when it is the first-listed (primary) owner.
    /// </summary>
    public string? OwnerPosition { get; init; }
    public IReadOnlyList<ReviewTriggerPathRule>? Paths { get; init; }
    public IReadOnlyList<string>? LockedFields { get; init; }
    public string? Reason { get; init; }
    public ReviewStartMode? Start { get; init; }
    public ReviewUpdateMode? Updates { get; init; }
    public int? UpdateDebounceSeconds { get; init; }

    /// <summary>
    /// GitHub #308: the longest a round waits after the first unreviewed push, however often pushes reset the debounce (null or 0: no
    /// maximum). A PR pushed every few hours is still reviewed this long after its first unreviewed push.
    /// </summary>
    public int? UpdateDebounceMaxSeconds { get; init; }
    public bool? IncludeDrafts { get; init; }
    public IReadOnlyList<string>? BaseBranches { get; init; }
    public IReadOnlyList<string>? SkipLabels { get; init; }

    /// <summary>
    /// GitHub #272: PR authors that never get an automatic review (logins; <c>*</c> and <c>?</c> are wildcards, so
    /// <c>*[bot]</c> covers bot accounts). Read from the webhook payload; a command still starts a review.
    /// </summary>
    public IReadOnlyList<string>? SkipAuthors { get; init; }

    /// <summary>GitHub #272: when set, only these PR authors get an automatic review (same patterns as <see cref="SkipAuthors"/>).</summary>
    public IReadOnlyList<string>? OnlyAuthors { get; init; }
    public string? RequireLabel { get; init; }
    public string? OptInLabel { get; init; }
    public IReadOnlyList<string>? IncludePaths { get; init; }
    public IReadOnlyList<string>? ExcludePaths { get; init; }
    public string? PathMatch { get; init; }
    public ReviewBaseMovedMode? BaseMoved { get; init; }
    public bool? AllowSkipLabel { get; init; }
    public bool? CommandsOnUnenrolledRepos { get; init; }

    /// <summary>
    /// GitHub #307: what GitHub's Re-request review does on a head the run already reviewed: <c>nothing</c> (the default; one
    /// "Already reviewed" reply) or <c>rerun</c> (another iteration on that commit). A moved head always starts the round.
    /// </summary>
    public string? ReRequest { get; init; }

    /// <summary>
    /// GitHub #307 (instance rule only): <c>org/team</c> names whose GitHub review requests count as a request of the bot, when the
    /// code host confirms the posting login belongs to the team. Empty: only a request naming the posting login counts.
    /// </summary>
    public IReadOnlyList<string>? ReviewRequestTeams { get; init; }

    /// <summary>
    /// GitHub #351 (instance rule only): <c>required</c> (the default) counts a request for a listed team only when the posting login is
    /// a member of it; <c>not-required</c> counts it from a person with write access whether or not the bot is in the team.
    /// </summary>
    public string? ReviewRequestTeamsMembership { get; init; }

    /// <summary>
    /// GitHub #397: whether a review request for a listed team counts here: <c>on</c> (the default) or <c>off</c>, which ignores it without
    /// a run or a reply. A request naming the bot, a mention and a comment command follow their own settings.
    /// </summary>
    public string? ReviewRequests { get; init; }

    /// <summary>
    /// GitHub #397: which review requests count: <c>any</c> (the default), or <c>manual</c>, which ignores the ones GitHub makes from
    /// CODEOWNERS when a PR opens or is marked ready, so only a request a person adds starts a review.
    /// </summary>
    public string? ReviewRequestSource { get; init; }

    /// <summary>GitHub #273: a PR with more changed files than this gets no automatic start (see <see cref="SizeAction"/>).</summary>
    public int? MaxChangedFiles { get; init; }

    /// <summary>GitHub #273: a PR with more changed lines (additions plus deletions) than this gets no automatic start.</summary>
    public int? MaxChangedLines { get; init; }

    /// <summary>
    /// GitHub #273: what an oversized PR needs to start: <c>command</c> (the default; a <c>/antiphon review</c> comment) or
    /// <c>label</c> (the opt-in label).
    /// </summary>
    public string? SizeAction { get; init; }
}

/// <summary>GitHub #307: what Re-request review does on a head the run already reviewed.</summary>
public static class ReviewReRequestModes
{
    public const string Nothing = "nothing";
    public const string Rerun = "rerun";

    public static bool IsKnown(string? value) => value is null or Nothing or Rerun;
}

/// <summary>GitHub #351: whether a review request for a listed team needs the posting login in that team.</summary>
public static class ReviewRequestTeamsMembershipModes
{
    public const string Required = "required";
    public const string NotRequired = "not-required";

    public static bool IsKnown(string? value) => value is null or Required or NotRequired;
}

/// <summary>GitHub #397: whether a listed team's review requests count in a rule's scope.</summary>
public static class ReviewRequestModes
{
    public const string On = "on";
    public const string Off = "off";

    public static bool IsKnown(string? value) => value is null or On or Off;
}

/// <summary>GitHub #397: which review requests count: every one, or only those a person adds.</summary>
public static class ReviewRequestSources
{
    public const string Any = "any";
    public const string Manual = "manual";

    public static bool IsKnown(string? value) => value is null or Any or Manual;
}

/// <summary>GitHub #273: what an oversized PR needs before it starts.</summary>
public static class ReviewSizeActions
{
    public const string Command = "command";
    public const string Label = "label";

    public static bool IsKnown(string? value) => value is null or Command or Label;
}

public sealed record ReviewTriggerPathRule
{
    public IReadOnlyList<string>? Match { get; init; }
    public IReadOnlyList<string>? Owners { get; init; }

    /// <summary>GitHub #271: <c>any</c> (the default) or <c>first</c>: how <see cref="Owners"/> matches a file's code owners (see <see cref="ReviewOwnerPositions"/>).</summary>
    public string? OwnerPosition { get; init; }

    public ReviewStartMode? Start { get; init; }
    public ReviewUpdateMode? Updates { get; init; }
    public int? UpdateDebounceSeconds { get; init; }
    public ReviewBaseMovedMode? BaseMoved { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }
}

internal sealed class ReviewTriggerAppliesToConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? [reader.GetString()!] : JsonSerializer.Deserialize<string[]>(ref reader, options);

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        if (value is ["authors"])
            writer.WriteStringValue("authors");
        else
            JsonSerializer.Serialize(writer, value.ToArray(), options);
    }
}

public sealed record ReviewCustomPropertySelector(string Name, string Value);
/// <summary>
/// Which repos a rule applies to (or, with <c>enrollBySelector</c> on an org rule, enrolls): a topic, a custom property value, and (GitHub
/// #271) a layer team (<c>org/team</c>, the first owner on the repo's last <c>*</c> CODEOWNERS line, or the team set on the repo). Every
/// part given must match.
/// </summary>
public sealed record ReviewRepositorySelector(string? Topic = null, ReviewCustomPropertySelector? CustomProperty = null, string? LayerTeam = null)
{
    /// <param name="layerTeam">The repo's layer team (<c>org/team</c>, lower case), or null when it has none or it is not known.</param>
    public bool Matches(ReviewTriggerRepository? repo, string? layerTeam = null) => repo is not null
        && (Topic is not null || CustomProperty is not null || LayerTeam is not null)
        && (Topic is null || repo.Metadata?.Topics?.Contains(Topic, StringComparer.OrdinalIgnoreCase) == true)
        && (CustomProperty is null || repo.Metadata?.CustomProperties?.GetValueOrDefault(CustomProperty.Name)
            ?.Contains(CustomProperty.Value, StringComparer.Ordinal) == true)
        && (LayerTeam is null || layerTeam is not null && string.Equals(LayerTeam.Trim().TrimStart('@'), layerTeam, StringComparison.OrdinalIgnoreCase));

    /// <summary>GitHub #271: what the selector matches, for explain (<c>layer team acme/payments</c>, <c>topic reviewed</c>).</summary>
    public string Describe() => string.Join(" and ", new[]
    {
        LayerTeam is null ? null : $"layer team {LayerTeam.Trim().TrimStart('@')}",
        Topic is null ? null : $"topic {Topic}",
        CustomProperty is null ? null : $"custom property {CustomProperty.Name}={CustomProperty.Value}",
    }.OfType<string>());
}

/// <summary>GitHub #271: how an owner rule matches a file's code owners.</summary>
public static class ReviewOwnerPositions
{
    /// <summary>The team or user is anywhere in the owner list of the file's last matching CODEOWNERS line (the default).</summary>
    public const string Any = "any";

    /// <summary>The team or user is the first-listed (primary) owner on that line.</summary>
    public const string First = "first";

    public static bool IsKnown(string? value) => value is null or Any or First;

    public static bool IsFirst(string? value) => value == First;
}

public sealed record ReviewRepositoryMetadata(IReadOnlyList<string>? Topics,
    IReadOnlyDictionary<string, string[]>? CustomProperties);

public sealed record ReviewRepoTriggerFile(DateTimeOffset CheckedAt, string HeadSha, string? FileSha,
    ReviewTriggerRuleSettings? Triggers, string? Error, IReadOnlyList<string> Warnings, string? AppliedFileSha = null);

/// <summary>
/// One scope's daily budgets: <see cref="Limit"/> runs, and (GitHub #273) <see cref="RoundLimit"/> automatic rounds and
/// <see cref="UsdLimit"/> USD of model cost. A budget that was reached says which (<see cref="ReachedBy"/>: <c>rounds</c> or
/// <c>spend</c>; null for runs) and, for spend, what was spent.
/// </summary>
/// <summary>
/// GitHub #303: where a cap's notices go besides the <c>review.cap.*</c> events: a chat channel (<c>provider:conversationId</c>, as the
/// chasers use) and logins whose linked chat accounts get a direct message.
/// </summary>
public sealed record ReviewCapNotifyTargets
{
    public string? Channel { get; init; }
    public IReadOnlyList<string>? Users { get; init; }

    /// <summary>The problem with these targets, or null.</summary>
    public string? Problem() =>
        Channel is { } channel && (channel.IndexOf(':') is <= 0 || channel.Trim().EndsWith(':'))
            ? "notify.channel is provider:conversationId."
            : Users is { } users && (users.Count > 20 || users.Any(string.IsNullOrWhiteSpace))
                ? "notify.users lists at most 20 logins, none blank."
                : null;
}

public sealed record ReviewTriggerBudget(string Scope, string Key, int? Limit, ReviewRuleOrigin Origin)
{
    public int? RoundLimit { get; init; }
    public decimal? UsdLimit { get; init; }
    public string? ReachedBy { get; init; }
    public decimal? Spent { get; init; }

    /// <summary>GitHub #303: the cap kind a reached budget is notified as: <c>runs</c>, <c>rounds</c> or <c>usd</c>.</summary>
    [JsonIgnore]
    public string CapKind => ReachedBy switch
    {
        "spend" => "usd",
        "rounds" => "rounds",
        _ => "runs",
    };
}

public sealed record ReviewRuleOrigin(ReviewTriggerScope Scope, string Key, string Source, int? Revision = null, string? DisplayName = null);
public sealed record ReviewTriggerRule(Guid Id, ReviewRuleOrigin Origin, ReviewTriggerRuleSettings Settings,
    string? UpdatedBy = null, DateTimeOffset? UpdatedAt = null, bool Deleted = false, bool IsLayerTeam = false, int? RunsToday = null,
    [property: JsonIgnore] bool OwnerOnly = false, [property: JsonIgnore] string? ContentVersion = null)
{
    /// <summary>GitHub #273: automatic rounds started today (UTC) in the rule's scope, when it has budgets.</summary>
    public int? RoundsToday { get; init; }

    /// <summary>GitHub #273: model cost recorded today (UTC) in the rule's scope, when it has budgets.</summary>
    public decimal? SpentTodayUsd { get; init; }
}

public sealed record ReviewTriggerRepository(ReviewHost Host, string RepositoryId, string FullName, string Owner,
    bool Enrolled, string? EnrolledBy = null, DateTimeOffset? EnrolledAt = null, string? LayerTeam = null,
    DateTimeOffset? LastEventAt = null, int PrEvents7d = 0, string Source = "database", string? LayerTeamSource = null,
    ReviewRepositoryMetadata? Metadata = null, ReviewRepoTriggerFile? RepoFile = null);

public sealed record ReviewTriggerFacts(string AuthorLogin, bool IsDraft, string BaseRef, IReadOnlyList<string> Labels,
    string HeadSha, IReadOnlyList<string>? ChangedPaths = null, string? AuthorAssociation = null,
    IReadOnlyDictionary<string, ReviewTriggerFileOwners>? FileOwners = null, int? ChangedFileCount = null,
    bool FilesCutShort = false, [property: JsonIgnore] IReadOnlyList<string>? FilePolicyPaths = null, int? ChangedLineCount = null);

/// <summary>
/// A file's code owners: teams (<c>@org/team</c>) and users (logins), where they came from, and (GitHub #271) the primary owner: the
/// first owner listed on the file's last matching CODEOWNERS line (a team or a login; null when that owner is an e-mail address, or none).
/// </summary>
public sealed record ReviewTriggerFileOwners(IReadOnlyList<string> Teams, IReadOnlyList<string> Users, string Source, string? Primary = null);

/// <summary>
/// One explain row. GitHub #271: <see cref="OwnerPosition"/> is how the matched path rule's <c>owners</c> matched (<c>first</c> or
/// <c>any</c>; null when it has no owners), and <see cref="OwnerRules"/> the <c>appliesTo: [owners]</c> rules that applied to the file.
/// </summary>
public sealed record ReviewTriggerFileDecision(string File, ReviewTriggerFileOwners? Owners, int? MatchedPathRuleIndex,
    ReviewRuleOrigin? PathRule, ReviewStartMode? Start, ReviewUpdateMode? Updates, string? OwnerPosition = null,
    IReadOnlyList<ReviewTriggerOwnerMatch>? OwnerRules = null);

/// <summary>GitHub #271: an owner rule that applied to a file, and whether it matched the primary owner (<c>first</c>) or any owner.</summary>
public sealed record ReviewTriggerOwnerMatch(ReviewRuleOrigin Rule, string Position);

public sealed record ReviewTriggerOutcome(ReviewTriggerResult Result, string Reason, ReviewRuleOrigin? DecidingRule,
    ReviewTriggerRuleSettings Effective, IReadOnlyDictionary<string, ReviewRuleOrigin> Provenance,
    IReadOnlyList<ReviewTriggerRule> Contributions, bool NeedsChangedPaths = false,
    IReadOnlyDictionary<string, ReviewRuleOrigin>? Locks = null, IReadOnlyList<ReviewTriggerConflict>? Conflicts = null,
    IReadOnlyList<ReviewTriggerBlockedField>? Blocked = null, IReadOnlyList<ReviewTriggerOverride>? Overrides = null,
    bool NeedsSkipReason = false, ReviewRepoTriggerFile? RepoFile = null, bool BudgetReached = false,
    IReadOnlyList<ReviewTriggerFileDecision>? Files = null, int? ChangedFileCount = null, bool FilesCutShort = false,
    IReadOnlyDictionary<string, string>? DecidingFiles = null, string? DecidingFile = null, bool NeedsFilePolicyFacts = false,
    int? EvaluatedPathCount = null, [property: JsonIgnore] bool PathFiltered = false, string? Enrollment = null,
    [property: JsonIgnore] ReviewTriggerBudget? Budget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReviewTriggerPendingRound? PendingRound = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ReviewTriggerDecisionSummary>? ApprovalEvents = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReviewTriggerRequestOutcomes? Requests = null);

/// <summary>
/// GitHub #397: explain for the ways people ask for a review, each as a person with write access: a listed team's review request added by
/// hand, one GitHub makes from CODEOWNERS, and a comment that mentions the bot. <see cref="StartLock"/> says when a lock makes a narrower
/// rule's <c>start</c> count for nothing.
/// </summary>
public sealed record ReviewTriggerRequestOutcomes(ReviewTriggerRequestOutcome TeamRequest, ReviewTriggerRequestOutcome CodeOwnersRequest,
    ReviewTriggerRequestOutcome Mention, string? StartLock = null);

public sealed record ReviewTriggerRequestOutcome(ReviewTriggerResult Result, string Reason, ReviewRuleOrigin? DecidingRule = null);

/// <summary>
/// GitHub #308: explain for a tracked PR whose run waits for a debounced round: the head it will review, when it starts, the maximum
/// wait's time (null without one) and the debounce it was held with.
/// </summary>
public sealed record ReviewTriggerPendingRound(string LatestHead, DateTime DueAt, DateTime? MaxDueAt, int DebounceSeconds);

public sealed record ReviewTriggerConflict(string Field, string FirstTeam, string SecondTeam, string Winner);
public sealed record ReviewTriggerBlockedField(string Field, ReviewRuleOrigin Lock, ReviewRuleOrigin? Attempt);
public sealed record ReviewTriggerOverride(Guid Id, string RepositoryId, string Repo, int? Pr, string? UserLogin,
    ReviewRuleOrigin Rule, IReadOnlyList<string> Fields, string Reason, string Actor, DateTimeOffset CreatedAt,
    DateTimeOffset? RemovedAt = null, string? RemovedBy = null, DateTimeOffset? ExpiresAt = null);

/// <summary>GitHub #297: a pause whose auto-resume time has come, and its PR's latest live run (null when it has none).</summary>
public sealed record ExpiredReviewPause(ReviewTriggerOverride Pause, Guid? RunId);

/// <summary>
/// CARD-2540 (GitHub #297): a PR's pause of automatic rounds is its active <c>updates</c> override (<c>/antiphon pause</c>, or Pause on
/// the run page). How it is worded wherever it shows: the trigger decision, the run's policy reason, the run JSON and the PR comment.
/// </summary>
public static class ReviewPause
{
    /// <summary>The overridden field a pause sets.</summary>
    public const string Field = "updates";

    /// <summary>The fallback stored for a bare <c>/antiphon pause</c>. It is never shown as a supplied reason.</summary>
    public const string CommandReason = "Updates paused by PR command";

    /// <summary>How <see cref="Describe"/> begins.</summary>
    public const string DescribedAs = "Automatic rounds paused by ";

    /// <summary>GitHub #297: the latest auto-resume time a pause may set, from now.</summary>
    public static readonly TimeSpan MaxUntil = TimeSpan.FromDays(30);

    /// <summary>GitHub #297: who removes a pause whose auto-resume time came.</summary>
    public const string AutoResumeActor = "antiphon (auto-resume)";

    /// <summary>GitHub #297: "Tue 17 Dec 09:00 UTC", how an auto-resume time is shown in PR text.</summary>
    public static string When(DateTimeOffset at) =>
        at.ToUniversalTime().ToString("ddd d MMM HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// GitHub #297: the <c>antiphon/approval</c> status on a new head of a paused PR: "paused", not the plain "behind" text. Statuses are
    /// plain text of at most 140 characters, so it names who paused and not the reason.
    /// </summary>
    public static string StatusDescription(string actor, string? gateAdvice = null)
    {
        var text = $"Automatic review paused by {actor}; {gateAdvice ?? "Review latest changes or /antiphon recheck"}";
        return text.Length <= 140 ? text : text[..139] + "…";
    }

    /// <summary>GitHub #297: <see cref="StatusDescription"/> when a refusal is a pause (<see cref="Describe"/>), else null.</summary>
    public static string? StatusDescriptionOf(string? refusal, string? gateAdvice = null)
    {
        if (refusal is null || !refusal.StartsWith(DescribedAs, StringComparison.Ordinal))
            return null;
        var rest = refusal[DescribedAs.Length..];
        var end = rest.IndexOfAny([':', ' ']);
        return StatusDescription(end < 0 ? rest : rest[..end], gateAdvice);
    }

    /// <summary>The PR's pause among its active overrides (the latest), or null.</summary>
    public static ReviewTriggerOverride? Of(IEnumerable<ReviewTriggerOverride> active) =>
        active.LastOrDefault(item => item.Pr is not null && item.RemovedAt is null && item.Fields.Contains(Field));

    /// <summary>Why the pause was set, when someone said; null for the command's own text or an empty reason.</summary>
    public static string? ReasonOf(ReviewTriggerOverride pause) =>
        string.IsNullOrWhiteSpace(pause.Reason) || pause.Reason == CommandReason ? null : pause.Reason.Trim();

    /// <summary>
    /// "Automatic rounds paused by bob: `pairing on it`": the reason a push or base move on a paused PR starts no round. The bot posts
    /// it in the "behind" notice, so the reason is <see cref="Inert"/>.
    /// </summary>
    public static string Describe(ReviewTriggerOverride pause) =>
        $"{DescribedAs}{pause.Actor}" + (ReasonOf(pause) is { } reason ? $": {Inert(reason)}" : "")
        + (pause.ExpiresAt is { } until ? $" (until {When(until)})" : "");

    /// <summary>
    /// CARD-2540 review D-1: a reason someone typed (on the run page or through the API) as the bot posts it in a PR comment, made
    /// inert. Whitespace runs (line breaks included) collapse to one space; a zero-width joiner follows every <c>@</c>, so no one is
    /// mentioned; a zero-width space follows the <c>&lt;</c> of every <c>&lt;!--</c>, so no hidden marker (an answer tag) is forged;
    /// and the text sits in a code span fenced with one backtick more than its longest backtick run, so headings, links, bold and HTML
    /// stay text. The stored reason keeps what was typed.
    /// </summary>
    public static string Inert(string reason)
    {
        var flat = string.Join(' ', reason.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Replace("@", "@" + ZeroWidthJoiner, StringComparison.Ordinal)
            .Replace("<!--", "<" + ZeroWidthSpace + "!--", StringComparison.Ordinal);
        int longest = 0, run = 0;
        foreach (var c in flat)
            longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
        var fence = new string('`', longest + 1);
        // A span that starts or ends with a backtick needs a space inside each fence (CommonMark strips one from each side).
        var pad = flat.StartsWith('`') || flat.EndsWith('`') ? " " : "";
        return fence + pad + flat + pad + fence;
    }

    private const string ZeroWidthJoiner = "\u200D";
    private const string ZeroWidthSpace = "\u200B";
}

public sealed record ReviewTriggerDecision(Guid Id, DateTimeOffset CreatedAt, ReviewHost Host, string RepositoryId,
    string Repo, int Pr, string HeadSha, ReviewTriggerEvent Event, ReviewTriggerOutcome Outcome);

public sealed record ReviewTriggerDecisionSummary(Guid Id, DateTimeOffset CreatedAt, string RepositoryId, string Repo,
    int Pr, string HeadSha, string Event, string Result, string Reason, string? DecidingScope, string? DecidingKey,
    string? DecidingSource, int? DecidingRevision, IReadOnlyList<ReviewTriggerOverride>? Overrides = null,
    string? DecidingFile = null, bool FilesCutShort = false);

public sealed record ReviewTrackedPr(string RepositoryId, int Pr, ReviewTrackedState State, Guid RunId, string Repo, string BaseRef, string HeadSha, string AuthorLogin);

public sealed record ReviewSeenRepository(string RepositoryId, string FullName, string Owner,
    DateTimeOffset LastEventAt, DateTimeOffset Bucket, int PrEvents);

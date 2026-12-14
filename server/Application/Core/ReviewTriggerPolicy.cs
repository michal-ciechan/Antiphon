using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Core;

public enum ReviewTriggerScope { Instance, Org, Team, Repo, User }
public enum ReviewStartMode { Auto, Label, Command, Off }
public enum ReviewUpdateMode { Auto, Command, Off }
public enum ReviewBaseMovedMode { Auto, Off }
public enum ReviewTriggerEvent { Opened, Reopened, ReadyForReview, Labeled, Unlabeled, Edited, Synchronize, Closed, Review, Recheck, BaseMoved, Other, Skip, Unskip, Pause, Resume }
public enum ReviewTrackedState { None, Open, ClosedWithPr }
public enum ReviewTriggerResult { StartRun, NewRound, UpdateRun, Refuse, Ignore }

public sealed record ReviewTriggerRuleSettings
{
    public ReviewRepositorySelector? Selector { get; init; }
    public bool? EnrollBySelector { get; init; }
    public int? MaxRunsPerDay { get; init; }
    [JsonConverter(typeof(ReviewTriggerAppliesToConverter))]
    public IReadOnlyList<string>? AppliesTo { get; init; }
    public IReadOnlyList<ReviewTriggerPathRule>? Paths { get; init; }
    public IReadOnlyList<string>? LockedFields { get; init; }
    public string? Reason { get; init; }
    public ReviewStartMode? Start { get; init; }
    public ReviewUpdateMode? Updates { get; init; }
    public int? UpdateDebounceSeconds { get; init; }
    public bool? IncludeDrafts { get; init; }
    public IReadOnlyList<string>? BaseBranches { get; init; }
    public IReadOnlyList<string>? SkipLabels { get; init; }
    public IReadOnlyList<string>? SkipAuthors { get; init; }
    public string? RequireLabel { get; init; }
    public string? OptInLabel { get; init; }
    public IReadOnlyList<string>? IncludePaths { get; init; }
    public IReadOnlyList<string>? ExcludePaths { get; init; }
    public string? PathMatch { get; init; }
    public ReviewBaseMovedMode? BaseMoved { get; init; }
    public bool? AllowSkipLabel { get; init; }
    public bool? CommandsOnUnenrolledRepos { get; init; }
}

public sealed record ReviewTriggerPathRule
{
    public IReadOnlyList<string>? Match { get; init; }
    public IReadOnlyList<string>? Owners { get; init; }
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
public sealed record ReviewRepositorySelector(string? Topic = null, ReviewCustomPropertySelector? CustomProperty = null)
{
    public bool Matches(ReviewTriggerRepository? repo) => repo is not null
        && (Topic is not null || CustomProperty is not null)
        && (Topic is null || repo.Metadata?.Topics?.Contains(Topic, StringComparer.OrdinalIgnoreCase) == true)
        && (CustomProperty is null || repo.Metadata?.CustomProperties?.GetValueOrDefault(CustomProperty.Name)
            ?.Contains(CustomProperty.Value, StringComparer.Ordinal) == true);
}

public sealed record ReviewRepositoryMetadata(IReadOnlyList<string>? Topics,
    IReadOnlyDictionary<string, string[]>? CustomProperties);

public sealed record ReviewRepoTriggerFile(DateTimeOffset CheckedAt, string HeadSha, string? FileSha,
    ReviewTriggerRuleSettings? Triggers, string? Error, IReadOnlyList<string> Warnings, string? AppliedFileSha = null);

public sealed record ReviewTriggerBudget(string Scope, string Key, int? Limit, ReviewRuleOrigin Origin);

public sealed record ReviewRuleOrigin(ReviewTriggerScope Scope, string Key, string Source, int? Revision = null, string? DisplayName = null);
public sealed record ReviewTriggerRule(Guid Id, ReviewRuleOrigin Origin, ReviewTriggerRuleSettings Settings,
    string? UpdatedBy = null, DateTimeOffset? UpdatedAt = null, bool Deleted = false, bool IsLayerTeam = false, int? RunsToday = null,
    [property: JsonIgnore] bool OwnerOnly = false, [property: JsonIgnore] string? ContentVersion = null);

public sealed record ReviewTriggerRepository(ReviewHost Host, string RepositoryId, string FullName, string Owner,
    bool Enrolled, string? EnrolledBy = null, DateTimeOffset? EnrolledAt = null, string? LayerTeam = null,
    DateTimeOffset? LastEventAt = null, int PrEvents7d = 0, string Source = "database", string? LayerTeamSource = null,
    ReviewRepositoryMetadata? Metadata = null, ReviewRepoTriggerFile? RepoFile = null);

public sealed record ReviewTriggerFacts(string AuthorLogin, bool IsDraft, string BaseRef, IReadOnlyList<string> Labels,
    string HeadSha, IReadOnlyList<string>? ChangedPaths = null, string? AuthorAssociation = null,
    IReadOnlyDictionary<string, ReviewTriggerFileOwners>? FileOwners = null, int? ChangedFileCount = null,
    bool FilesCutShort = false, [property: JsonIgnore] IReadOnlyList<string>? FilePolicyPaths = null);

public sealed record ReviewTriggerFileOwners(IReadOnlyList<string> Teams, IReadOnlyList<string> Users, string Source);
public sealed record ReviewTriggerFileDecision(string File, ReviewTriggerFileOwners? Owners, int? MatchedPathRuleIndex,
    ReviewRuleOrigin? PathRule, ReviewStartMode? Start, ReviewUpdateMode? Updates);

public sealed record ReviewTriggerOutcome(ReviewTriggerResult Result, string Reason, ReviewRuleOrigin? DecidingRule,
    ReviewTriggerRuleSettings Effective, IReadOnlyDictionary<string, ReviewRuleOrigin> Provenance,
    IReadOnlyList<ReviewTriggerRule> Contributions, bool NeedsChangedPaths = false,
    IReadOnlyDictionary<string, ReviewRuleOrigin>? Locks = null, IReadOnlyList<ReviewTriggerConflict>? Conflicts = null,
    IReadOnlyList<ReviewTriggerBlockedField>? Blocked = null, IReadOnlyList<ReviewTriggerOverride>? Overrides = null,
    bool NeedsSkipReason = false, ReviewRepoTriggerFile? RepoFile = null, bool BudgetReached = false,
    IReadOnlyList<ReviewTriggerFileDecision>? Files = null, int? ChangedFileCount = null, bool FilesCutShort = false,
    IReadOnlyDictionary<string, string>? DecidingFiles = null, string? DecidingFile = null, bool NeedsFilePolicyFacts = false,
    int? EvaluatedPathCount = null, [property: JsonIgnore] bool PathFiltered = false);

public sealed record ReviewTriggerConflict(string Field, string FirstTeam, string SecondTeam, string Winner);
public sealed record ReviewTriggerBlockedField(string Field, ReviewRuleOrigin Lock, ReviewRuleOrigin? Attempt);
public sealed record ReviewTriggerOverride(Guid Id, string RepositoryId, string Repo, int? Pr, string? UserLogin,
    ReviewRuleOrigin Rule, IReadOnlyList<string> Fields, string Reason, string Actor, DateTimeOffset CreatedAt,
    DateTimeOffset? RemovedAt = null, string? RemovedBy = null);

public sealed record ReviewTriggerDecision(Guid Id, DateTimeOffset CreatedAt, ReviewHost Host, string RepositoryId,
    string Repo, int Pr, string HeadSha, ReviewTriggerEvent Event, ReviewTriggerOutcome Outcome);

public sealed record ReviewTriggerDecisionSummary(Guid Id, DateTimeOffset CreatedAt, string RepositoryId, string Repo,
    int Pr, string HeadSha, string Event, string Result, string Reason, string? DecidingScope, string? DecidingKey,
    string? DecidingSource, int? DecidingRevision, IReadOnlyList<ReviewTriggerOverride>? Overrides = null,
    string? DecidingFile = null, bool FilesCutShort = false);

public sealed record ReviewTrackedPr(string RepositoryId, int Pr, ReviewTrackedState State, Guid RunId, string Repo, string BaseRef, string HeadSha, string AuthorLogin);

public sealed record ReviewSeenRepository(string RepositoryId, string FullName, string Owner,
    DateTimeOffset LastEventAt, DateTimeOffset Bucket, int PrEvents);

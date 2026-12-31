using System.Collections.ObjectModel;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// A code host (review engine design 8.1): GitHub over REST with a personal access token, or a local
/// git repository holding a commit pair. Reads: the PR, its changed files, its unified diff, a
/// comparison of two refs, the branch state and files at a commit, and for polling the open PRs and
/// the PR conversation comments. Writes: a review with inline comments, thread replies and
/// resolution, commit statuses, an approval, a branch update, and a PR conversation comment or a
/// reaction. A
/// caller checks <see cref="Capabilities"/> before a write; an adapter without one throws
/// <see cref="CodeHostException"/> with <see cref="CodeHostFailureKind.Unsupported"/>. Teams,
/// webhooks and events come later. <c>CodeHostRouter</c> picks the adapter and builds the
/// <see cref="CodeHostTarget"/> from <c>Review:CodeHosts</c>; callers never pick an adapter themselves.
/// </summary>
public interface ICodeHost
{
    /// <summary>True when this adapter serves subjects on <paramref name="kind"/>.</summary>
    bool Serves(ReviewHost kind);

    CodeHostCapabilities Capabilities { get; }

    Task<bool> IsTeamMemberAsync(CodeHostTarget target, string organization, string team, string login, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>GitHub #235: the organisation's teams (slug, name, parent), or null when the adapter cannot list them.</summary>
    Task<IReadOnlyList<CodeHostTeam>?> ListTeamsAsync(CodeHostTarget target, string organization, int maxTeams, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostTeam>?>(null);

    /// <summary>GitHub #235: one team's members with their role (member or maintainer), or null when unsupported.</summary>
    Task<IReadOnlyList<CodeHostTeamMember>?> ListTeamMembersAsync(CodeHostTarget target, string organization, string teamSlug,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostTeamMember>?>(null);

    /// <summary>
    /// The PR, or on a local host the commit pair, with its base and head resolved to SHAs. Throws
    /// <see cref="CodeHostException"/> for every failure.
    /// </summary>
    Task<CodeHostPullRequest> GetPullRequestAsync(CodeHostTarget target, CancellationToken ct);

    /// <summary>The provider's immutable repository identity and selector metadata, when supported.</summary>
    Task<(CodeHostRepositoryIdentity Identity, ReviewRepositoryMetadata Metadata)?> GetRepositoryMetadataAsync(
        CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<(CodeHostRepositoryIdentity, ReviewRepositoryMetadata)?>(null);

    Task<CodeHostRepositoryIdentity?> GetRepositoryIdentityAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<CodeHostRepositoryIdentity?>(null);

    /// <summary>Optional, bounded evidence for review templates.</summary>
    Task<IReadOnlyList<string>?> ReadTemplateEvidenceAsync(CodeHostTarget target, CodeHostTemplateEvidence kind,
        string sha, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>?>(null);

    /// <summary>The changed files with line stats over <paramref name="range"/>.</summary>
    Task<IReadOnlyList<CodeHostChangedFile>> ListChangedFilesAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct);

    /// <summary>The unified diff over <paramref name="range"/>.</summary>
    Task<string> GetDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct);

    /// <summary>
    /// GitHub #296: the diff over <paramref name="range"/> rebuilt from the changed-file list's per-file patches, for when the host refuses
    /// the whole diff as too large; null for a host that has no such list.
    /// </summary>
    Task<CodeHostPatchDiff?> GetPatchDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) =>
        Task.FromResult<CodeHostPatchDiff?>(null);

    /// <summary>
    /// Compares two refs or commits like <c>from...to</c>: the merge base, how far <paramref name="toRef"/>
    /// is ahead and behind, and the files changed from the merge base to <paramref name="toRef"/>.
    /// </summary>
    Task<CodeHostComparison> CompareAsync(CodeHostTarget target, string fromRef, string toRef, CancellationToken ct);

    /// <summary>The base branch's tip, the head's merge base with it, and how many base commits the head lacks.</summary>
    Task<CodeHostBranchState> GetBranchStateAsync(CodeHostTarget target, string baseRef, string headSha, CancellationToken ct);

    /// <summary>Recursive repo-relative file paths at <paramref name="sha"/>. An empty directory lists the repository root.</summary>
    Task<IReadOnlyList<string>> ListFilesAsync(CodeHostTarget target, string sha, string directory, CancellationToken ct);

    /// <summary>A file's text at <paramref name="sha"/>, or null when it does not exist there.</summary>
    Task<string?> ReadFileAsync(CodeHostTarget target, string sha, string path, CancellationToken ct);

    /// <summary>
    /// GitHub #315: a file's bytes at <paramref name="sha"/> (a deck's screenshot), or null when it does not exist there, is larger than
    /// <paramref name="maxBytes"/>, or the host cannot read bytes.
    /// </summary>
    Task<byte[]?> ReadFileBytesAsync(CodeHostTarget target, string sha, string path, int maxBytes, CancellationToken ct) =>
        Task.FromResult<byte[]?>(null);

    /// <summary>
    /// CARD-2308: a file's text at <paramref name="sha"/> when it is at most <paramref name="maxChars"/> characters; a file over the
    /// cap is <see cref="CodeHostBoundedFile.Over"/> and a file that does not exist there is <see cref="CodeHostBoundedFile.Missing"/>.
    /// A host checks the size before it buffers the body (at most <see cref="CodeHostBoundedFile.MaxUtf8BytesPerChar"/> bytes per
    /// character); this default reads the whole file and only then applies the cap. Throws <see cref="CodeHostException"/> like
    /// <see cref="ReadFileAsync"/>.
    /// </summary>
    async Task<CodeHostBoundedFile> ReadBoundedFileAsync(CodeHostTarget target, string sha, string path, int maxChars, CancellationToken ct) =>
        CodeHostBoundedFile.Of(await ReadFileAsync(target, sha, path, ct), maxChars);

    /// <summary>
    /// CARD-2575 (GitHub #323): a file on the repository's current default branch, read conditionally with <paramref name="prior"/> (the text
    /// and ETag this same read returned before): an unchanged file returns that text with the host's current ETag. A file that does not
    /// exist there is a version with no text. Null: the host has no such read, so the caller reads the branch tip instead.
    /// </summary>
    Task<CodeHostFileVersion?> ReadDefaultBranchFileAsync(CodeHostTarget target, string path, CodeHostFileVersion? prior,
        CancellationToken ct) => Task.FromResult<CodeHostFileVersion?>(null);

    /// <summary>GitHub #80: code scanning results for the commit as SARIF, or null when the host has none.</summary>
    Task<string?> GetCodeScanningSarifAsync(CodeHostTarget target, string sha, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// GitHub #217: the check runs on <paramref name="sha"/> and the PR's review states, for the explainer deck's status chips; null when
    /// the host cannot read them. Read only; a failure is the caller's to ignore.
    /// </summary>
    Task<CodeHostPullRequestSignals?> GetPullRequestSignalsAsync(CodeHostTarget target, string sha, CancellationToken ct) =>
        Task.FromResult<CodeHostPullRequestSignals?>(null);

    /// <summary>
    /// GitHub #282: the check runs and commit statuses on <paramref name="sha"/>, and the checks <paramref name="baseRef"/>'s protection
    /// and rulesets require; null when the host has no checks (a local repository). CARD-2534: a host that has checks but cannot read
    /// them throws <see cref="CodeHostException"/>, never null. Read only.
    /// </summary>
    Task<CodeHostChecks?> GetChecksAsync(CodeHostTarget target, string baseRef, string sha, CancellationToken ct) =>
        Task.FromResult<CodeHostChecks?>(null);

    /// <summary>Posts one review on the PR: a summary body plus inline comments, returning each comment's ids and link.</summary>
    Task<CodeHostPostedReview> PostReviewAsync(CodeHostTarget target, CodeHostReview review, CancellationToken ct);

    /// <summary>Replies in the thread that <paramref name="commentId"/> started.</summary>
    Task<CodeHostThreadReply> ReplyToThreadAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct);

    /// <summary>
    /// GitHub #64: every review thread on the PR, with its resolved and outdated state, place and comments. A host that
    /// cannot list threads returns none.
    /// </summary>
    Task<IReadOnlyList<CodeHostReviewThread>> ListReviewThreadsAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostReviewThread>>([]);

    /// <summary>
    /// GitHub #115: the commits reachable from <paramref name="headSha"/> and not from <paramref name="baseSha"/> (git's
    /// <c>base..head</c>), oldest first, each with its parents and message, so the fix check can tell the author's own commits
    /// from a merged-in base. Null when the host cannot list commits; the caller then falls back to a range diff.
    /// </summary>
    Task<IReadOnlyList<CodeHostCommit>?> ListCommitsAsync(CodeHostTarget target, string baseSha, string headSha, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostCommit>?>(null);

    /// <summary>
    /// GitHub #232: the repository's tags and the commit each names, newest first as the host lists them (at most
    /// <c>300</c>), so a first-party package's resolved version maps to its source. Null when the host cannot list tags.
    /// </summary>
    Task<IReadOnlyList<CodeHostTag>?> ListTagsAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostTag>?>(null);

    /// <summary>
    /// GitHub #232: the repository's published releases (tag, title and notes), newest first, at most <c>30</c>. Null when the
    /// host has no releases.
    /// </summary>
    Task<IReadOnlyList<CodeHostRelease>?> ListReleasesAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostRelease>?>(null);

    /// <summary>
    /// GitHub #239: the newest deployments to one environment (at most <paramref name="max"/>), each with its latest status, so a CI
    /// environment's deployments show up in Antiphon. Null when the host has no deployments API.
    /// </summary>
    Task<IReadOnlyList<CodeHostDeployment>?> ListDeploymentsAsync(CodeHostTarget target, string environment, int max, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostDeployment>?>(null);

    /// <summary>
    /// CARD-2418 (D-6): the commit the CI workflow <paramref name="workflow"/> (one file name such as <c>release.yml</c>, or a numeric
    /// id, from configuration) built <paramref name="version"/> from: the head SHA of the first of its newest runs whose title or name
    /// is <paramref name="version"/>, or whose branch is <paramref name="refName"/>. Null when no listed run matches, or the host has no
    /// workflow runs. Read only; no artifact or log is fetched.
    /// </summary>
    Task<string?> WorkflowHeadShaAsync(CodeHostTarget target, string workflow, string version, string refName, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// CARD-2219: the login reviews are posted as on this host (a GitHub App's <c>&lt;slug&gt;[bot]</c> or the token owner), so a
    /// thread Antiphon opened is never taken for another reviewer's. Null when the host cannot tell.
    /// </summary>
    Task<string?> GetPostingLoginAsync(CodeHostTarget target, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// Resolves a thread by its host thread id (<see cref="CodeHostPostedComment.ThreadId"/>). When no
    /// thread id was recorded, callers pass the id of the comment that started the thread; GitHub maps
    /// it to the thread itself.
    /// </summary>
    Task ResolveThreadAsync(CodeHostTarget target, string threadId, CancellationToken ct);

    /// <summary>
    /// GitHub #356: why commit status writes to this repository are skipped, or null. A host that saw a status write refused and found
    /// that its reviewer account cannot write to the repository remembers it for a while (Review:CodeHostCalls:StatusRefusedHours).
    /// </summary>
    Task<string?> StatusWritesRefusedAsync(CodeHostTarget target, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// GitHub #356/#363: why resolving review threads in this repository is skipped, or null. The same remembered refusal as
    /// <see cref="StatusWritesRefusedAsync"/>: an account below write access can reply in a thread but not resolve it.
    /// </summary>
    Task<string?> ThreadResolvesRefusedAsync(CodeHostTarget target, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>Sets a commit status on <paramref name="sha"/> (design 4.11).</summary>
    Task SetCommitStatusAsync(CodeHostTarget target, string sha, CodeHostCommitStatus status, CancellationToken ct);

    /// <summary>Approves the PR at <paramref name="headSha"/>.</summary>
    Task ApproveAsync(CodeHostTarget target, string headSha, string body, CancellationToken ct);

    /// <summary>
    /// GitHub #337: dismisses the posting identity's approval at <paramref name="headSha"/> with <paramref name="message"/>. False when there
    /// is none to dismiss, or the host cannot dismiss one.
    /// </summary>
    Task<bool> DismissApprovalAsync(CodeHostTarget target, string headSha, string message, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// GitHub #209: the approval the posting identity (<see cref="GetPostingLoginAsync"/>) already left on the PR at
    /// <paramref name="headSha"/>, so a second run never approves the same head again; null when there is none or the host cannot tell.
    /// </summary>
    Task<CodeHostExistingApproval?> FindApprovalAsync(CodeHostTarget target, string headSha, CancellationToken ct) =>
        Task.FromResult<CodeHostExistingApproval?>(null);

    /// <summary>
    /// GitHub #343: whether the PR's base branch requires approving reviews before a merge (branch protection or a ruleset), how many,
    /// whether code owners must approve, and whether the PR's current reviews satisfy it. Null when nothing requires a review, or the
    /// host cannot tell. Read only.
    /// </summary>
    Task<CodeHostReviewRequirement?> GetReviewRequirementAsync(CodeHostTarget target, string baseRef, CancellationToken ct) =>
        Task.FromResult<CodeHostReviewRequirement?>(null);

    /// <summary>
    /// Brings the PR branch up to date with its base. <see cref="CodeHostBranchUpdate.NewHeadSha"/> is the
    /// new head when the host reports it at once, or null when the update is asynchronous (GitHub).
    /// </summary>
    Task<CodeHostBranchUpdate> UpdateBranchAsync(CodeHostTarget target, string expectedHeadSha, CancellationToken ct);

    /// <summary>
    /// Merges the PR with <paramref name="method"/> (<c>rebase</c>, <c>squash</c> or <c>merge</c>), only
    /// while its head is still <paramref name="expectedHeadSha"/>: the host refuses when the head moved
    /// since the approval. Throws <see cref="CodeHostException"/> when the host will not merge. Needs
    /// <see cref="CodeHostCapabilities.CanMerge"/>.
    /// </summary>
    Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CancellationToken ct);

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): <see cref="MergeAsync(CodeHostTarget, string, string, CancellationToken)"/> with the merge (or squash)
    /// commit's title and message, so the commit in the repo carries its own justification. A host that cannot set them merges without.
    /// </summary>
    Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CodeHostMergeCommit? commit, CancellationToken ct) =>
        MergeAsync(target, expectedHeadSha, method, ct);

    /// <summary>
    /// The repo's open pull requests, for polling (design 8.5); <see cref="CodeHostTarget.PrNumber"/> is
    /// ignored. Needs <see cref="CodeHostCapabilities.CanListPullRequests"/>.
    /// </summary>
    Task<IReadOnlyList<CodeHostOpenPullRequest>> ListOpenPullRequestsAsync(CodeHostTarget target, CancellationToken ct);

    /// <summary>Review requests on a PR's timeline, for reconciliation after a missed webhook.</summary>
    Task<IReadOnlyList<CodeHostReviewRequest>> ListReviewRequestsAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostReviewRequest>>([]);

    /// <summary>GitHub #397: when, and by whom, the PR was marked ready for review, from its timeline.</summary>
    Task<IReadOnlyList<CodeHostReadyForReview>> ListReadyForReviewAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostReadyForReview>>([]);

    /// <summary>
    /// The repo's PR conversation comments (not inline review comments) created or edited at or after
    /// <paramref name="since"/>, oldest first. Comments on issues are left out. Needs
    /// <see cref="CodeHostCapabilities.CanListPullRequests"/>.
    /// </summary>
    Task<IReadOnlyList<CodeHostConversationComment>> ListConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct);

    /// <summary>
    /// GitHub #321: the conversation comments of the target's PR only, created or edited at or after <paramref name="since"/>, oldest
    /// first. A run's refresh reads these, not the repository's listing (on a busy repository every page of it, from the run's oldest
    /// finding). A host with no per-PR listing filters the repository's. A page limit leaves the comments
    /// available and sets <see cref="CodeHostConversationListing.Capped"/>.
    /// </summary>
    async Task<CodeHostConversationListing> ListPrConversationCommentsAsync(CodeHostTarget target, DateTime since,
        CancellationToken ct) =>
        new([.. (await ListConversationCommentsAsync(target, since, ct)).Where(comment => comment.PrNumber == target.PrNumber)], capped: false);

    /// <summary>
    /// Complete conversation evidence for a pending delivery on one repository-bound PR. Throw
    /// when coverage is incomplete. The capped repository polling feed cannot prove absence.
    /// </summary>
    Task<IReadOnlyList<CodeHostConversationComment>> ListPullRequestCommentsAsync(CodeHostTarget target, CancellationToken ct) =>
        throw new CodeHostException(CodeHostFailureKind.Unsupported, "The host cannot reconcile a conversation delivery.");

    /// <summary>
    /// CARD-2412: submitted pull-request reviews on this PR (<c>COMMENTED</c>, <c>CHANGES_REQUESTED</c>, <c>APPROVED</c>).
    /// Pending reviews and empty bodies are left out. A host that cannot list them returns none.
    /// </summary>
    Task<IReadOnlyList<CodeHostSubmittedReview>> ListSubmittedReviewsAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostSubmittedReview>>([]);

    /// <summary>
    /// CARD-2154 (D-7): the <c>APPROVED</c> reviews on this PR, empty bodies included, with who approved and when. A host that
    /// cannot list them returns none, and a wrapper that holds an inner host forwards it.
    /// </summary>
    Task<IReadOnlyList<CodeHostApproval>> ListApprovalsAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostApproval>>([]);

    /// <summary>
    /// Posts a comment on the conversation of the PR <see cref="CodeHostTarget.PrNumber"/>. Needs
    /// <see cref="CodeHostCapabilities.CanPostConversation"/>.
    /// </summary>
    Task<CodeHostThreadReply> PostConversationCommentAsync(CodeHostTarget target, string body, CancellationToken ct);

    /// <summary>GitHub #277: replaces the body of a PR conversation comment the bot posted; false when the host cannot edit comments.</summary>
    Task<bool> EditConversationCommentAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>
    /// Adds a reaction (<c>eyes</c>, <c>+1</c>, …) to a conversation comment. Needs
    /// <see cref="CodeHostCapabilities.CanPostConversation"/>.
    /// </summary>
    Task AddCommentReactionAsync(CodeHostTarget target, string commentId, string reaction, CancellationToken ct);

    /// <summary>
    /// GitHub #335: the reactions people left on an inline review comment (<c>+1</c>, <c>-1</c>, <c>laugh</c>, <c>hooray</c>, <c>confused</c>,
    /// <c>heart</c>, <c>rocket</c>, <c>eyes</c>), each with who and when. A host that cannot read reactions returns none.
    /// </summary>
    Task<IReadOnlyList<CodeHostReaction>> ListReviewCommentReactionsAsync(CodeHostTarget target, string commentId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CodeHostReaction>>([]);

    /// <summary>Finds evidence of a previously attempted write without repeating it.</summary>
    Task<CodeHostWriteEvidence?> FindWriteAsync(CodeHostTarget target, CodeHostWriteIntent intent, CancellationToken ct) =>
        Task.FromResult<CodeHostWriteEvidence?>(null);

    /// <summary>
    /// GitHub #181: opens a pull request on <see cref="CodeHostTarget.Repo"/>: a new branch <see cref="CodeHostPullRequestDraft.Branch"/> from
    /// <see cref="CodeHostPullRequestDraft.BaseRef"/> (the default branch when null) with the draft's files written in one commit each, and the
    /// pull request from it. Needs <see cref="CodeHostCapabilities.CanOpenPullRequests"/>.
    /// </summary>
    Task<CodeHostOpenedPullRequest> OpenPullRequestAsync(CodeHostTarget target, CodeHostPullRequestDraft draft, CancellationToken ct) =>
        throw new CodeHostException(CodeHostFailureKind.Unsupported, "This code host cannot open pull requests.");
}

/// <summary>
/// GitHub #181: a pull request to open: its branch and base, title and body, the files it writes (repo path to full text) and the commit message.
/// GitHub #68: <see cref="Labels"/> are added to the pull request once it is open (best effort: a label the host refuses leaves it unlabelled).
/// </summary>
public sealed record CodeHostPullRequestDraft(string Branch, string? BaseRef, string Title, string Body, IReadOnlyDictionary<string, string> Files,
    string CommitMessage, IReadOnlyList<string>? Labels = null);

/// <summary>GitHub #235: an organisation team as the code host lists it.</summary>
public sealed record CodeHostTeam(string Slug, string Name, string? ParentSlug);

/// <summary>GitHub #235: a team member; <see cref="Role"/> is "member" or "maintainer".</summary>
public sealed record CodeHostTeamMember(string Login, string Role);

/// <summary>GitHub #181: an opened pull request: its number and link, its branch and base, and the head commit when known.</summary>
public sealed record CodeHostOpenedPullRequest(int Number, string? Url, string Branch, string BaseRef, string? HeadSha);

/// <summary>
/// Where a subject lives: the configured host id, the repo (<c>owner/name</c>), and either a PR
/// number (GitHub) or a local path with the two refs to compare (local git). It holds no credential:
/// an adapter reads its host's token from settings by <see cref="HostId"/>.
/// </summary>
/// <param name="PinnedRange">
/// GitHub #259: the reads review a pinned range (an eval case's <c>baseSha</c>/<c>headSha</c>, GitHub #212), not the pull request's current
/// one. A host whose pull request endpoints answer for the PR's current head (GitHub's <c>pulls/{n}/files</c> and its diff) reads a
/// pinned range's changed files and diff by comparing the range's SHAs instead.
/// </param>
public sealed record CodeHostTarget(
    string HostId,
    ReviewHost Kind,
    string Repo,
    int? PrNumber = null,
    string? LocalPath = null,
    string? BaseRef = null,
    string? HeadRef = null,
    CodeHostRepositoryIdentity? Repository = null,
    bool PinnedRange = false);

public sealed record CodeHostWriteIntent(Guid IdempotencyKey, Guid OutcomeId, string Operation, string? Sha,
    string HostId, ReviewHost Host, string Repo, int? Pr, string? RepositoryKey, string? ResourceId, string? Value, CodeHostFindingWrite? Finding = null)
{
    public const string EventType = "review.codehost.write_intended";
    [System.Text.Json.Serialization.JsonIgnore]
    public string OutcomeType => "review.codehost." + Operation;
    [System.Text.Json.Serialization.JsonIgnore]
    public string Marker => $"antiphon-write:{IdempotencyKey:N}";
    public string MarkBody(string body) => $"{body}\n\n<!-- {Marker} -->";
}

public sealed record CodeHostFindingWrite(Guid FindingId, Guid ResponseId, string? ExternalThreadId,
    string? ExternalCommentId, string? ExternalThreadUrl);

public sealed record CodeHostWriteEvidence(string? Id, string? Url);

public sealed record CodeHostRepositoryIdentity(Uri Issuer, long Id)
{
    public string Key => FormattableString.Invariant($"{Issuer.AbsoluteUri}|{Id}");

    internal static CodeHostRepositoryIdentity? Parse(string? key)
    {
        if (key is null)
            return null;
        var delimiter = key.LastIndexOf('|');
        if (delimiter < 0 || !Uri.TryCreate(key[..delimiter], UriKind.Absolute, out var issuer)
            || !long.TryParse(key.AsSpan(delimiter + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new CodeHostException(CodeHostFailureKind.InvalidRequest, "The stored repository identity is invalid.");
        return new CodeHostRepositoryIdentity(issuer, id);
    }
}

/// <summary>
/// The commits a file list or diff covers. With <see cref="SinceSha"/> null it is the whole change:
/// the PR, or <c>base...head</c> on a local host. With it set, it is the change since that earlier
/// head, <c>since...head</c> (a recheck, design 4.2).
/// </summary>
public sealed record CodeHostRange(string BaseSha, string HeadSha, string? SinceSha = null)
{
    public bool IsIncremental => SinceSha is not null;
}

public enum CodeHostTemplateEvidence
{
    Languages,
    DefaultBranch,
    LinkedIssues,
    Checks,
    Reviews,
    CommentsSince,
    FilesViewed,
}

public enum CodeHostPullRequestState
{
    Open,
    Closed,
    Merged,
}

/// <summary>A PR as intake needs it. On a local host the title and description come from the head commit.</summary>
/// <summary>GitHub #217: a check run on the head; <see cref="Conclusion"/> is null while it runs (GitHub's lower-case conclusions).</summary>
public sealed record CodeHostCheckRun(string Name, string Status, string? Conclusion);

/// <summary>GitHub #217: a submitted review's state (<c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, <c>COMMENTED</c>, ...), oldest first.</summary>
public sealed record CodeHostReviewState(string Login, string State);

/// <summary>GitHub #282: where a check stands: running or queued, passed (success, neutral, skipped) or failed.</summary>
public enum CodeHostCheckState
{
    Pending,
    Passed,
    Failed,
}

/// <summary>
/// GitHub #282: one check on a commit (a check run or a commit status), with its details link and the host's own result word. GitHub #337:
/// <see cref="Description"/> is the host's line about it (a status's description, a check run's output title), such as
/// <c>requires 2 approvals (1 so far)</c>.
/// </summary>
public sealed record CodeHostCheck(string Name, CodeHostCheckState State, string? Url = null, string? Result = null, string? Description = null);

/// <summary>
/// GitHub #282: the checks on a commit, newest per name, and the names the base branch requires. <see cref="Required"/> is null when the
/// host could read neither the branch's protection nor its rulesets, empty when nothing is required. CARD-2534:
/// <see cref="RequiredIncomplete"/> says why the list may leave out required checks (the protection could not be read, or a 404 did not
/// prove the branch unprotected); null when the list is complete.
/// </summary>
public sealed record CodeHostChecks(IReadOnlyList<CodeHostCheck> Checks, IReadOnlyList<string>? Required, string? RequiredIncomplete = null);

public sealed record CodeHostPullRequestSignals(IReadOnlyList<CodeHostCheckRun> CheckRuns, IReadOnlyList<CodeHostReviewState> Reviews);

public sealed record CodeHostPullRequest(
    int? Number,
    string Title,
    string? Description,
    string AuthorLogin,
    string? AuthorDisplayName,
    string BaseRef,
    string BaseSha,
    string HeadRef,
    string HeadSha,
    string? Url,
    CodeHostPullRequestState State,
    bool IsDraft,
    CodeHostRepositoryIdentity? Repository = null,
    IReadOnlyList<string>? Labels = null,
    DateTime? UpdatedAt = null,
    DateTime? ClosedAt = null)
{
    public int? ChangedFileCount { get; init; }
    public IReadOnlyList<CodeHostReviewTarget> RequestedReviewers { get; init; } = [];
    public string? AuthorAssociation { get; init; }

    /// <summary>GitHub #397: when the PR was opened, where the code host says so.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>GitHub #239: the commit the merge made on the base branch (merged PRs only): what environments are reached by.</summary>
    public string? MergeCommitSha { get; init; }

    /// <summary>The login of who merged it (merged PRs only, and only where the code host says so).</summary>
    public string? MergedByLogin { get; init; }
}

public enum CodeHostFileStatus
{
    Added,
    Modified,
    Deleted,
    Renamed,
    Copied,
    Other,
}

/// <param name="GitLinkFromSha">
/// CARD-2418 (D-4): for a submodule gitlink, the commit it pointed at before, read from the host's patch
/// (<c>-Subproject commit {sha}</c>). Null when the host sent no such line or does not read patches.
/// </param>
/// <param name="GitLinkToSha">CARD-2418 (D-4): the gitlink's new commit (<c>+Subproject commit {sha}</c>), or null.</param>
/// <summary>
/// GitHub #296: a diff rebuilt from per-file patches (<see cref="ICodeHost.GetPatchDiffAsync"/>): one section per file the host sent a
/// patch for, and the changed files (with additions or deletions) whose patch it left out, such as very large files.
/// </summary>
public sealed record CodeHostPatchDiff(string Diff, IReadOnlyList<string> Missing);

public sealed record CodeHostChangedFile(
    string Path,
    CodeHostFileStatus Status,
    int Additions,
    int Deletions,
    string? PreviousPath = null,
    string? GitLinkFromSha = null,
    string? GitLinkToSha = null);

/// <summary>
/// Capability flags (design 8.1). The first four are the design's; the rest say which reads and
/// writes the adapter implements, so the executor skips a write a host cannot make instead of failing.
/// <see cref="CanListPullRequests"/> covers the two polling listings (open PRs and conversation
/// comments); <see cref="CanPostConversation"/> covers a PR conversation comment and a reaction.
/// </summary>
public sealed record CodeHostCapabilities(
    bool SupportsCheckRuns,
    bool CanResolveThreads,
    bool ApprovalCountsForMerge,
    bool SupportsAutoMerge,
    bool CanPostReviews = false,
    bool CanReplyToThreads = false,
    bool SupportsCommitStatuses = false,
    bool CanApprove = false,
    bool CanUpdateBranch = false,
    bool CanReadFiles = false,
    bool CanListPullRequests = false,
    bool CanPostConversation = false,
    bool CanMerge = false,
    bool CanReadTeamMembership = false,
    bool CanOpenPullRequests = false);

public sealed record CodeHostReviewTarget(string? Login, string? TeamSlug = null);
public sealed record CodeHostReviewRequest(CodeHostReviewTarget Reviewer, string Actor, DateTime CreatedAt)
{
    // The webhook has no timeline id. Both sources supply GitHub's UTC timestamp, login and target.
    public string ClaimId(int number) => FormattableString.Invariant(
        $"review-request:{number}:{CreatedAt.Ticks}:{Actor.ToLowerInvariant()}:{Reviewer.Login?.ToLowerInvariant()}:{Reviewer.TeamSlug?.ToLowerInvariant()}");
}

/// <summary>GitHub #397: a draft PR marked ready for review.</summary>
public sealed record CodeHostReadyForReview(string Actor, DateTime At);

/// <summary>An open PR as a polling listing returns it (design 8.5). Labels are names.</summary>
public sealed record CodeHostOpenPullRequest(
    int Number,
    string Title,
    string AuthorLogin,
    bool IsDraft,
    string BaseRef,
    string HeadSha,
    IReadOnlyList<string> Labels,
    DateTime UpdatedAt,
    DateTime? CreatedAt = null)
{
    public IReadOnlyList<CodeHostReviewTarget> RequestedReviewers { get; init; } = [];
    public string? AuthorAssociation { get; init; }
}

/// <summary>
/// A comment on a PR's conversation. <see cref="AuthorAssociation"/> is GitHub's
/// <c>author_association</c>: <c>OWNER</c>, <c>MEMBER</c>, <c>COLLABORATOR</c>, <c>CONTRIBUTOR</c>,
/// <c>NONE</c> and so on.
/// </summary>
public sealed record CodeHostConversationComment(
    string Id,
    int PrNumber,
    string AuthorLogin,
    string AuthorAssociation,
    string Body,
    DateTime CreatedAt);

/// <summary>Incremental conversation evidence. A full final page at the limit may leave later comments unread.</summary>
public sealed class CodeHostConversationListing(IList<CodeHostConversationComment> comments, bool capped)
    : ReadOnlyCollection<CodeHostConversationComment>(comments)
{
    public bool Capped { get; } = capped;
}

/// <summary>
/// CARD-2412: one submitted pull-request review (<c>COMMENTED</c>, <c>CHANGES_REQUESTED</c> or <c>APPROVED</c>).
/// Pending reviews and empty bodies are not listed.
/// </summary>
public sealed record CodeHostSubmittedReview(
    string Id,
    int PrNumber,
    string AuthorLogin,
    string AuthorAssociation,
    string Body,
    string State,
    DateTime SubmittedAt,
    string? Url = null);

/// <summary>CARD-2154 (D-7): one <c>APPROVED</c> review: who approved, and when it was submitted.</summary>
/// <param name="CommitSha">GitHub #334: the head the review approved (<c>commit_id</c>), when the host says.</param>
/// <param name="ReviewId">GitHub #334: the host's review id.</param>
/// <param name="AuthorAssociation">GitHub #334: the approver's association with the repository (<c>MEMBER</c>, <c>OWNER</c>, ...).</param>
/// <param name="Current">
/// GitHub #334: false when the same person's later review requested changes, so the host no longer counts this approval.
/// </param>
public sealed record CodeHostApproval(string Login, DateTime SubmittedAt, string? CommitSha = null, string? ReviewId = null,
    string? AuthorAssociation = null, bool Current = true);

/// <summary><c>from...to</c>: the resolved ends, their merge base, the ahead and behind counts, and the changed files.</summary>
public sealed record CodeHostComparison(
    string FromSha,
    string ToSha,
    string MergeBaseSha,
    int AheadBy,
    int BehindBy,
    IReadOnlyList<CodeHostChangedFile> Files)
{
    /// <summary>False when the host omitted the file list or may have cut it short.</summary>
    public bool FilesComplete { get; init; } = true;
}

/// <summary>CARD-2575: a file's text (null: there is no such file) and the ETag that validates it (null: none).</summary>
public sealed record CodeHostFileVersion(string? Text, string? ETag);

/// <summary>
/// CARD-2308: a bounded read's answer (<see cref="ICodeHost.ReadBoundedFileAsync"/>): the text, or no text because the file is
/// missing or over the cap (<see cref="TooLarge"/>).
/// </summary>
public sealed record CodeHostBoundedFile(string? Text, bool TooLarge)
{
    /// <summary>The most UTF-8 bytes one UTF-16 character takes, so a body over cap times this many bytes is over the cap.</summary>
    public const int MaxUtf8BytesPerChar = 3;

    public static CodeHostBoundedFile Missing { get; } = new(null, false);

    public static CodeHostBoundedFile Over { get; } = new(null, true);

    /// <summary>The byte budget for <paramref name="maxChars"/> characters, at most <see cref="int.MaxValue"/>.</summary>
    public static int MaxBytes(int maxChars) => (int)Math.Min(int.MaxValue, (long)Math.Max(0, maxChars) * MaxUtf8BytesPerChar);

    /// <summary>A read text (null: missing) with the cap applied.</summary>
    public static CodeHostBoundedFile Of(string? text, int maxChars) =>
        text is null ? Missing : text.Length > maxChars ? Over : new(text, false);
}

/// <summary>The base branch tip, the head's merge base with it, and how many base commits the head lacks.</summary>
public sealed record CodeHostBranchState(string BaseTipSha, string MergeBaseSha, int BehindBy, int AheadBy);

/// <summary>An inline comment on the new side of the diff, at <see cref="Line"/> of <see cref="Path"/>.</summary>
public sealed record CodeHostReviewComment(string Path, int Line, string Body);

/// <summary>One review: a summary body and inline comments, at <see cref="CommitSha"/>.</summary>
public sealed record CodeHostReview(string CommitSha, string Body, IReadOnlyList<CodeHostReviewComment> Comments);

/// <summary>
/// A posted inline comment. <see cref="CommentId"/> takes replies; <see cref="ThreadId"/> resolves the
/// thread and is null when the host needs another call to find it (GitHub REST).
/// </summary>
public sealed record CodeHostPostedComment(string Path, int Line, string CommentId, string? ThreadId, string? Url);

public sealed record CodeHostPostedReview(string ReviewId, string? Url, IReadOnlyList<CodeHostPostedComment> Comments);

public sealed record CodeHostThreadReply(string CommentId, string? Url);

/// <summary>GitHub #232: a tag and the commit it names.</summary>
public sealed record CodeHostTag(string Name, string Sha);

/// <summary>
/// GitHub #239: one deployment and its latest status: <c>queued</c>, <c>in_progress</c>, <c>pending</c>, <c>success</c>,
/// <c>failure</c>, <c>error</c> or <c>inactive</c> (null when it has no status yet).
/// </summary>
public sealed record CodeHostDeployment(
    string Id,
    string Sha,
    string? Ref,
    string Environment,
    string? Creator,
    DateTime CreatedAt,
    string? State,
    DateTime? StateAt,
    string? EnvironmentUrl,
    string? LogUrl,
    string? Description);

/// <summary>GitHub #239: reading GitHub deployment JSON (the REST list and the <c>deployment</c> / <c>deployment_status</c> webhooks).</summary>
public static class CodeHostDeployments
{
    /// <summary>A deployment object, no status yet; null without an id, sha or environment.</summary>
    public static CodeHostDeployment? Parse(System.Text.Json.JsonElement d)
    {
        if (d.ValueKind != System.Text.Json.JsonValueKind.Object)
            return null;
        var id = d.TryGetProperty("id", out var idValue)
            ? idValue.ValueKind == System.Text.Json.JsonValueKind.Number ? idValue.GetRawText() : Text(d, "id")
            : null;
        var sha = Text(d, "sha");
        var environment = Text(d, "environment");
        if (id is not { Length: > 0 } || sha is not { Length: > 0 } || environment is not { Length: > 0 })
            return null;
        return new CodeHostDeployment(id, sha, Text(d, "ref"), environment,
            d.TryGetProperty("creator", out var creator) && creator.ValueKind == System.Text.Json.JsonValueKind.Object ? Text(creator, "login") : null,
            Time(d, "created_at") ?? DateTime.MinValue, null, null, null, null, Text(d, "description"));
    }

    /// <summary>The deployment with a status object's state, time and URLs.</summary>
    public static CodeHostDeployment WithStatus(CodeHostDeployment deployment, System.Text.Json.JsonElement status) => deployment with
    {
        State = Text(status, "state"),
        StateAt = Time(status, "created_at") ?? Time(status, "updated_at"),
        EnvironmentUrl = Text(status, "environment_url"),
        LogUrl = Text(status, "log_url") ?? Text(status, "target_url"),
    };

    private static string? Text(System.Text.Json.JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;

    private static DateTime? Time(System.Text.Json.JsonElement e, string name) =>
        Text(e, name) is { } text && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;
}

/// <summary>GitHub #232: a published release: its tag, title and notes (markdown, as written).</summary>
public sealed record CodeHostRelease(string TagName, string? Name, string? Body, DateTime? PublishedAt);

/// <summary>GitHub #115: one commit of a range: its SHA, its parents (the first is the branch it was made on) and its message.</summary>
public sealed record CodeHostCommit(string Sha, IReadOnlyList<string> Parents, string Message)
{
    public bool IsMerge => Parents.Count > 1;

    /// <summary>GitHub #346: who wrote the commit (git's author, with the host account it maps to when the host knows one).</summary>
    public CodeHostCommitPerson? Author { get; init; }

    /// <summary>GitHub #346: who committed it (git's committer, with the host account when known).</summary>
    public CodeHostCommitPerson? Committer { get; init; }

    /// <summary>The message's first line.</summary>
    public string Subject => Message.ReplaceLineEndings("\n").Split('\n')[0].Trim();
}

/// <summary>One comment in a PR review thread (GitHub #64).</summary>
/// <param name="AuthorAssociation">GitHub #254: the author's association with the repository (<c>OWNER</c>, <c>MEMBER</c>,
/// <c>COLLABORATOR</c>, ...), when the host reports it; null when it does not.</param>
public sealed record CodeHostThreadComment(string CommentId, string AuthorLogin, string Body, DateTime CreatedAt, string? Url,
    string? AuthorAssociation = null)
{
    /// <summary>GitHub #335: how many reactions the comment has (read for a thread's opening comment); null when not read.</summary>
    public int? Reactions { get; init; }
}

/// <summary>GitHub #335: one reaction on a comment: who left it, its content (GitHub's REST name, <c>+1</c>) and when.</summary>
public sealed record CodeHostReaction(string Login, string Content, DateTime CreatedAt);

/// <summary>A PR review thread (GitHub #64): its node id, state, place and comments, the first one opening it.</summary>
public sealed record CodeHostReviewThread(string ThreadId, bool IsResolved, bool IsOutdated, string? Path, int? Line,
    IReadOnlyList<CodeHostThreadComment> Comments)
{
    /// <summary>GitHub #336: the login that resolved the thread, when it is resolved and the code host says who.</summary>
    public string? ResolvedBy { get; init; }

    /// <summary>A missing comment in a partial listing cannot prove a previous write failed.</summary>
    public bool CommentsIncomplete { get; init; }
}

public enum CodeHostStatusState
{
    Pending,
    Success,
    Failure,
    Error,
}

/// <summary>A commit status: <c>antiphon/review</c> or <c>antiphon/approval</c> (design 4.11).</summary>
/// <summary>GitHub #346: a commit's author or committer: git's name and email, and the code host account (login) when it maps to one.</summary>
public sealed record CodeHostCommitPerson(string? Name, string? Email, string? Login);

public sealed record CodeHostCommitStatus(string Context, CodeHostStatusState State, string Description, string? TargetUrl);

/// <summary>GitHub #209: an approval already on the PR at a head: the host's review id, who left it and its link.</summary>
public sealed record CodeHostExistingApproval(string? ReviewId, string? Login, string? Url);

/// <summary>
/// GitHub #343: the approving reviews a PR's base branch requires before a merge. <see cref="RequiredApprovals"/> is 0 when the host says
/// a review is required but not how many; <see cref="Satisfied"/> is whether the PR's current reviews meet it; <see cref="Url"/> is the
/// PR's page.
/// </summary>
public sealed record CodeHostReviewRequirement(int RequiredApprovals, bool CodeOwners, bool Satisfied, string? Url);

/// <summary>A branch update: whether it was made, the new head when known at once, and the host's message.</summary>
public sealed record CodeHostBranchUpdate(bool Updated, string? NewHeadSha, string? Message);

/// <summary>A merge: whether the host merged, the commit it made on the base (the last one for a rebase), and its message.</summary>
public sealed record CodeHostMerge(bool Merged, string? MergeSha, string? Message);

/// <summary>GitHub #68: the title and message of the commit a merge writes (GitHub <c>commit_title</c>, <c>commit_message</c>).</summary>
public sealed record CodeHostMergeCommit(string Title, string Message);

/// <summary>What went wrong with a code host call; the caller maps it to an HTTP error or a failed node.</summary>
public enum CodeHostFailureKind
{
    /// <summary>No host, adapter, path or setting for this subject.</summary>
    NotConfigured,

    /// <summary>The request itself is malformed: a bad repo name or ref.</summary>
    InvalidRequest,

    /// <summary>The repo, PR, commit or range does not exist (or the token cannot see it).</summary>
    NotFound,

    /// <summary>401 or 403: the token is missing, wrong or lacks a permission.</summary>
    Rejected,

    /// <summary>429, or 403 with the rate limit spent.</summary>
    RateLimited,

    /// <summary>A 5xx, a timeout, a transport failure or a failed git process.</summary>
    Unavailable,

    /// <summary>The host will not render this diff (GitHub 406 for a very large PR).</summary>
    TooLarge,

    /// <summary>The adapter does not implement this operation (see <see cref="CodeHostCapabilities"/>).</summary>
    Unsupported,
}

public sealed class CodeHostException(CodeHostFailureKind kind, string message, int? statusCode = null)
    : Exception(message)
{
    public CodeHostFailureKind Kind { get; } = kind;
    public int? StatusCode { get; } = statusCode;
}

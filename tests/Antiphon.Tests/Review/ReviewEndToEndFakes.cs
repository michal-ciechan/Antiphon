using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.Review;

/// <summary>
/// An in-memory GitHub for the review engine's end-to-end tests: PRs whose head and base the test
/// moves, and a record of every review, status, approval, reply, resolution and branch update.
/// </summary>
public sealed class ScriptedCodeHost : ICodeHost
{
    private readonly ConcurrentDictionary<int, ScriptedPr> _prs = new();
    private readonly List<CodeHostConversationComment> _comments = [];

    public bool Serves(ReviewHost kind) => kind == ReviewHost.GitHub;

    public CodeHostCapabilities Capabilities { get; set; } = new(
        SupportsCheckRuns: false, CanResolveThreads: true, ApprovalCountsForMerge: true, SupportsAutoMerge: true,
        CanPostReviews: true, CanReplyToThreads: true, SupportsCommitStatuses: true, CanApprove: true, CanUpdateBranch: true,
        CanReadFiles: false, CanListPullRequests: true, CanPostConversation: true, CanMerge: true);

    /// <summary>
    /// CARD-2211: scripted PRs are keyed by number only, so a host shared by a whole test class must not let two cases
    /// open the same number, or a run still walking from an earlier case reads the later case's files, diff and head.
    /// When set, <see cref="Open"/> refuses a number this host has already opened.
    /// </summary>
    public bool RefuseReusedNumbers { get; init; }

    public ScriptedPr Open(int number, string title, string author, string baseSha, string headSha, IReadOnlyList<CodeHostChangedFile> files, string diff)
    {
        var pr = new ScriptedPr(number, title, author, baseSha, headSha, files, diff);
        if (!RefuseReusedNumbers)
            return _prs[number] = pr;
        if (!_prs.TryAdd(number, pr))
            throw new InvalidOperationException(
                $"PR {number} is already open on this scripted host (\"{_prs[number].Title}\"). PRs are keyed by number only and the "
                + "host is shared by the whole test class, so give this case its own PR number (CARD-2211).");
        return pr;
    }

    public ScriptedPr Pr(int number) => _prs[number];

    public ConcurrentQueue<CodeHostTarget> ReviewPostAttempts { get; } = new();

    public Func<CodeHostTarget, CodeHostRepositoryIdentity?>? RepositoryIdentity { get; set; }
    public Func<CodeHostTarget, int, bool>? ContainsPullRequest { get; set; }
    public Func<string, string, string, bool>? TeamMembership { get; set; }
    public Func<CodeHostTarget, string, CodeHostBranchState>? RepositoryBranch { get; set; }

    public Task<bool> IsTeamMemberAsync(CodeHostTarget target, string organization, string team, string login, CancellationToken ct) =>
        Task.FromResult(TeamMembership?.Invoke(organization, team, login) == true);

    /// <summary>CARD-2170: how many times assignment asked for a team's members (<see cref="ListTeamMembersAsync"/>).</summary>
    public int TeamListCalls => Volatile.Read(ref _teamListCalls);

    private int _teamListCalls;

    /// <summary>CARD-2170: thrown by <see cref="ListTeamMembersAsync"/> when set (a refused or failed teams call).</summary>
    public Exception? TeamListFailure { get; set; }

    /// <summary>CARD-2170: the members returned for (organization, team slug); null (the default) is "cannot list".</summary>
    public Func<string, string, IReadOnlyList<CodeHostTeamMember>?>? TeamList { get; set; }

    public void ResetTeamList()
    {
        Interlocked.Exchange(ref _teamListCalls, 0);
        TeamListFailure = null;
        TeamList = null;
    }

    public Task<IReadOnlyList<CodeHostTeamMember>?> ListTeamMembersAsync(CodeHostTarget target, string organization, string teamSlug,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _teamListCalls);
        if (TeamListFailure is { } failure)
            throw failure;
        return Task.FromResult(TeamList?.Invoke(organization, teamSlug));
    }

    /// <summary>GitHub #181: every pull request opened (a prompt change), in order; numbered from 9001.</summary>
    public ConcurrentQueue<(CodeHostTarget Target, CodeHostPullRequestDraft Draft)> OpenedPullRequests { get; } = new();

    public Task<CodeHostOpenedPullRequest> OpenPullRequestAsync(CodeHostTarget target, CodeHostPullRequestDraft draft, CancellationToken ct)
    {
        if (!Capabilities.CanOpenPullRequests)
            throw new CodeHostException(CodeHostFailureKind.Unsupported, "The scripted host does not open pull requests.");
        OpenedPullRequests.Enqueue((target, draft));
        var number = 9000 + OpenedPullRequests.Count;
        // GitHub #192: the opened pull request can be read, commented on and merged (it is not listed for polling).
        _opened[number] = new ScriptedPr(number, draft.Title, "antiphon-bot", new string('8', 40), new string('9', 40), [], "");
        // GitHub #68: with its labels.
        _opened[number].Labels.AddRange(draft.Labels ?? []);
        return Task.FromResult(new CodeHostOpenedPullRequest(number, $"https://github.com/{target.Repo}/pull/{number}", draft.Branch,
            draft.BaseRef ?? "main", new string('9', 40)));
    }

    private readonly ConcurrentDictionary<int, ScriptedPr> _opened = new();

    /// <summary>GitHub #192: a pull request Antiphon opened (<see cref="OpenPullRequestAsync"/>): its comments and merges.</summary>
    public ScriptedPr Opened(int number) => _opened[number];

    public Task<CodeHostRepositoryIdentity?> GetRepositoryIdentityAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult(RepositoryIdentity?.Invoke(target));

    /// <summary>A conversation comment on PR <paramref name="pr"/>, created now unless <paramref name="createdAt"/> is set; the polling listing returns it.</summary>
    public CodeHostConversationComment Comment(int pr, string id, string author, string association, string body, DateTime? createdAt = null)
    {
        var comment = new CodeHostConversationComment(id, pr, author, association, body, createdAt ?? DateTime.UtcNow);
        lock (_comments)
            _comments.Add(comment);
        return comment;
    }

    /// <summary>CARD-2412: a submitted review body the listing returns. Unset failure hooks keep today's answer.</summary>
    public CodeHostSubmittedReview SubmittedReview(int pr, string id, string author, string association, string body, string state, DateTime? submittedAt = null)
    {
        var review = new CodeHostSubmittedReview(id, pr, author, association, body, state, submittedAt ?? DateTime.UtcNow);
        lock (_reviews)
            _reviews.Add(review);
        return review;
    }

    private readonly List<CodeHostSubmittedReview> _reviews = [];

    /// <summary>
    /// CARD-2154 (D-7): an <c>APPROVED</c> review the approval listing returns. GitHub #334: with <paramref name="pr"/>, only that PR's
    /// listing returns it, with the head it approved, its review id and the approver's association.
    /// </summary>
    public CodeHostApproval Approval(string login, DateTime submittedAt, string? commitSha = null, string? reviewId = null,
        string? association = null, int? pr = null, bool current = true)
    {
        var approval = new CodeHostApproval(login, submittedAt, commitSha, reviewId, association, current);
        lock (_approvals)
            _approvals.Add((pr, approval));
        return approval;
    }

    /// <summary>GitHub #334: the review is dismissed (or replaced): the listing no longer returns it.</summary>
    public void RemoveApproval(string reviewId)
    {
        lock (_approvals)
            _approvals.RemoveAll(a => a.Approval.ReviewId == reviewId);
    }

    private readonly List<(int? Pr, CodeHostApproval Approval)> _approvals = [];

    /// <summary>CARD-2154: thrown by the approval listing when set.</summary>
    public CodeHostException? ListApprovalsFailure { get; set; }

    /// <summary>CARD-2412: thrown by the thread listing when set.</summary>
    public CodeHostException? ListReviewThreadsFailure { get; set; }

    /// <summary>CARD-2412: thrown by the posting-login read when set.</summary>
    public CodeHostException? PostingLoginFailure { get; set; }

    /// <summary>CARD-2412: thrown by the pull-request read when set, before <see cref="BeforeGetPullRequest"/>.</summary>
    public CodeHostException? PullRequestFailure { get; set; }

    /// <summary>CARD-2412: thrown by the conversation-comment listing when set.</summary>
    public CodeHostException? ListConversationCommentsFailure { get; set; }
    public CodeHostException? RepositoryFeedFailure { get; set; }

    /// <summary>CARD-2412: thrown by the submitted-review listing when set.</summary>
    public CodeHostException? ListSubmittedReviewsFailure { get; set; }

    /// <summary>Every listing call's <c>since</c>, in order.</summary>
    public List<DateTime> CommentListings { get; } = [];

    private ScriptedPr Of(CodeHostTarget target) =>
        target.PrNumber is { } n && (_prs.TryGetValue(n, out var pr) || _opened.TryGetValue(n, out pr))
            ? pr
            : throw new CodeHostException(CodeHostFailureKind.NotFound, $"No PR {target.PrNumber}.");

    /// <summary>GitHub #350: the repository behind the target's PR (<see cref="ScriptedPr.Git"/>), or null.</summary>
    private ScriptedGitBacking? GitOf(CodeHostTarget target) =>
        target.PrNumber is { } n && _prs.TryGetValue(n, out var pr) ? pr.Git : null;

    /// <summary>GitHub #350: the target as the Local git adapter reads it.</summary>
    private static CodeHostTarget Local(CodeHostTarget target, ScriptedGitBacking git) => target with { LocalPath = git.Path };

    /// <summary>
    /// GitHub #350: a whole-PR read of a git-backed PR, like GitHub's <c>pulls/{n}/files</c>: from the PR's current base (the range's own for
    /// a pinned target) to <see cref="WholeHead"/>, three-dot, so the merge base is git's.
    /// </summary>
    private static CodeHostRange GitRange(ScriptedPr pr, CodeHostTarget target, CodeHostRange range) => range.SinceSha is null
        ? new CodeHostRange(target.PinnedRange ? range.BaseSha : pr.BaseSha, WholeHead(pr, target, range))
        : range;

    /// <summary>Runs before a pull request read, so a test can hold a review write in flight.</summary>
    public Func<CodeHostTarget, CancellationToken, Task>? BeforeGetPullRequest { get; set; }

    public async Task<CodeHostPullRequest> GetPullRequestAsync(CodeHostTarget target, CancellationToken ct)
    {
        if (PullRequestFailure is { } failure)
            throw failure;
        if (BeforeGetPullRequest is { } before)
            await before(target, ct);
        var pr = Of(target);
        lock (pr)
        {
            return new CodeHostPullRequest(pr.Number, pr.Title, pr.Description, pr.Author, pr.AuthorDisplayName,
                "main", pr.BaseSha, $"fix/pr-{pr.Number}", pr.HeadSha, $"https://github.example/acme/widgets/pull/{pr.Number}", pr.State, false,
                RepositoryIdentity?.Invoke(target), pr.Labels.ToList())
            {
                AuthorAssociation = pr.AuthorAssociation, MergeCommitSha = pr.MergeCommitSha, MergedByLogin = pr.MergedBy, RequestedReviewers = pr.RequestedReviewers,
                CreatedAt = pr.CreatedAt,
            };
        }
    }

    /// <summary>
    /// GitHub #259: the head a whole-PR read answers for. Like GitHub's <c>pulls/{n}/files</c> and diff, it is the PR's current head, whatever
    /// head the range names, unless the target reads a pinned range (an eval case's), which is read for its own head.
    /// </summary>
    private static string WholeHead(ScriptedPr pr, CodeHostTarget target, CodeHostRange range) => target.PinnedRange ? range.HeadSha : pr.HeadSha;

    /// <summary>How many times each PR's changed files were listed.</summary>
    public ConcurrentDictionary<int, int> ChangedFileListings { get; } = new();

    /// <summary>A failure to throw for a PR's changed-files listing instead of answering it (null: none).</summary>
    public Func<int, CodeHostException?>? ListChangedFilesFailure { get; set; }

    public Task<IReadOnlyList<CodeHostChangedFile>> ListChangedFilesAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct)
    {
        var pr = Of(target);
        ChangedFileListings.AddOrUpdate(pr.Number, 1, (_, count) => count + 1);
        if (ListChangedFilesFailure?.Invoke(pr.Number) is { } failure)
            throw failure;
        if (pr.Git is { } git)
            return git.Host.ListChangedFilesAsync(Local(target, git), GitRange(pr, target, range), ct);
        lock (pr)
        {
            if (range.SinceSha is { } from && pr.Ranges.TryGetValue((from, range.HeadSha), out var scripted))
                return Task.FromResult(scripted.Files);
            if (range.SinceSha is null && pr.Heads.TryGetValue(WholeHead(pr, target, range), out var atHead))
                return Task.FromResult(atHead.Files);
            return Task.FromResult(range.SinceSha is { } since && pr.Increments.TryGetValue(since, out var step) ? step.Files : pr.Files);
        }
    }

    /// <summary>
    /// GitHub #115: the scripted commit graph's <c>base..head</c> (reachable from head, not from base), in scripted order; null when
    /// the PR has no scripted commits, like a host that cannot list them.
    /// </summary>
    public Task<IReadOnlyList<CodeHostCommit>?> ListCommitsAsync(CodeHostTarget target, string baseSha, string headSha, CancellationToken ct)
    {
        if (ListCommitsFailure?.Invoke(new CodeHostRange(baseSha, headSha)) is { } failure)
            throw failure;
        // GitHub #68: a repo's commit range with no PR (an upstream move), when scripted.
        if (target.PrNumber is null)
            return Task.FromResult(RangeCommits.TryGetValue((target.Repo, baseSha, headSha), out var range) ? range : null);
        var pr = Of(target);
        if (pr.Git is { } git)
            return git.Host.ListCommitsAsync(Local(target, git), baseSha, headSha, ct);
        lock (pr)
        {
            if (pr.Commits.Count == 0)
                return Task.FromResult<IReadOnlyList<CodeHostCommit>?>(null);
            var excluded = pr.Ancestors(baseSha);
            var included = pr.Ancestors(headSha);
            return Task.FromResult<IReadOnlyList<CodeHostCommit>?>(pr.Commits.Where(c => included.Contains(c.Sha) && !excluded.Contains(c.Sha)).ToList());
        }
    }

    /// <summary>Code scanning SARIF per head SHA (GitHub #80); none when not scripted.</summary>
    public ConcurrentDictionary<string, string> CodeScanning { get; } = new();

    public Task<string?> GetCodeScanningSarifAsync(CodeHostTarget target, string sha, CancellationToken ct) =>
        Task.FromResult(CodeScanning.TryGetValue(sha, out var sarif) ? sarif : null);

    /// <summary>Review threads per PR number (GitHub #64); none when not scripted.</summary>
    public ConcurrentDictionary<int, IReadOnlyList<CodeHostReviewThread>> Threads { get; } = new();

    public Task<IReadOnlyList<CodeHostReviewThread>> ListReviewThreadsAsync(CodeHostTarget target, CancellationToken ct)
    {
        if (ListReviewThreadsFailure is { } failure)
            throw failure;
        return Task.FromResult(target.PrNumber is { } n && Threads.TryGetValue(n, out var threads) ? threads : (IReadOnlyList<CodeHostReviewThread>)[]);
    }

    /// <summary>GitHub #335: the reactions on an inline review comment, by comment id; none when not scripted. Each read is counted.</summary>
    public ConcurrentDictionary<string, IReadOnlyList<CodeHostReaction>> Reactions { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, int> ReactionReads { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<CodeHostReaction>> ListReviewCommentReactionsAsync(CodeHostTarget target, string commentId, CancellationToken ct)
    {
        ReactionReads.AddOrUpdate(commentId, 1, (_, n) => n + 1);
        return Task.FromResult(Reactions.TryGetValue(commentId, out var reactions) ? reactions : (IReadOnlyList<CodeHostReaction>)[]);
    }

    /// <summary>Comparisons of a repo's refs with no PR (GitHub #68), keyed by (repo, from, to).</summary>
    public ConcurrentDictionary<(string Repo, string From, string To), CodeHostComparison> RefComparisons { get; } = new();

    /// <summary>GitHub #297: comparisons of two heads of a PR, keyed by (repo, from, to), before the PR's own answer.</summary>
    public ConcurrentDictionary<(string Repo, string From, string To), CodeHostComparison> PrComparisons { get; } = new();
    public Func<string, string, CodeHostException?>? PrComparisonFailure { get; set; }

    /// <summary>Diffs of a repo's commit range with no PR (GitHub #68), keyed by (repo, base, head).</summary>
    public ConcurrentDictionary<(string Repo, string Base, string Head), string> RangeDiffs { get; } = new();

    /// <summary>GitHub #68: the commits of a repo's range with no PR, keyed by (repo, base, head); a missing one lists none.</summary>
    public ConcurrentDictionary<(string Repo, string Base, string Head), IReadOnlyList<CodeHostCommit>?> RangeCommits { get; } = new();

    /// <summary>
    /// GitHub #95: source-repo comparisons by (repo, from, to), for a target with no PR; a missing one is not found. Every
    /// such compare and diff read is recorded in <see cref="SourceReads"/>.
    /// </summary>
    public ConcurrentDictionary<(string Repo, string From, string To), CodeHostComparison> SourceComparisons { get; } = new();

    /// <summary>GitHub #95: source-repo diffs by (repo, from, to); a missing one is not found.</summary>
    public ConcurrentDictionary<(string Repo, string From, string To), string> SourceDiffs { get; } = new();

    public ConcurrentQueue<(string Kind, string Repo, string From, string To)> SourceReads { get; } = new();

    /// <summary>GitHub #163: a failure to throw for a diff read of the given range instead of answering it (null: none).</summary>
    public Func<CodeHostRange, CodeHostException?>? DiffFailure { get; set; }

    /// <summary>CARD-2418: a failure to throw for a commit list of the given range instead of answering it (null: none).</summary>
    public Func<CodeHostRange, CodeHostException?>? ListCommitsFailure { get; set; }

    /// <summary>GitHub #295: a failure to throw for a diff read by target and range (a pull request diff refused, its compare not).</summary>
    public Func<CodeHostTarget, CodeHostRange, CodeHostException?>? TargetDiffFailure { get; set; }

    /// <summary>GitHub #296: the diff rebuilt from file patches for a target and range (null: the host has none, the default).</summary>
    public Func<CodeHostTarget, CodeHostRange, CodeHostPatchDiff?>? PatchDiff { get; set; }

    public Task<CodeHostPatchDiff?> GetPatchDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) =>
        Task.FromResult(PatchDiff?.Invoke(target, range));

    public Task<string> GetDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct)
    {
        if (DiffFailure?.Invoke(range) is { } failure)
            throw failure;
        if (TargetDiffFailure?.Invoke(target, range) is { } targetFailure)
            throw targetFailure;
        if (target.PrNumber is null)
        {
            SourceReads.Enqueue(("diff", target.Repo, range.BaseSha, range.HeadSha));
            if (RangeDiffs.TryGetValue((target.Repo, range.BaseSha, range.HeadSha), out var rangeDiff))
                return Task.FromResult(rangeDiff);
            return SourceDiffs.TryGetValue((target.Repo, range.BaseSha, range.HeadSha), out var diff)
                ? Task.FromResult(diff)
                : throw new CodeHostException(CodeHostFailureKind.NotFound, "Not Found");
        }

        var pr = Of(target);
        if (pr.Git is { } git)
            return git.Host.GetDiffAsync(Local(target, git), GitRange(pr, target, range), ct);
        lock (pr)
        {
            if (range.SinceSha is { } from && pr.Ranges.TryGetValue((from, range.HeadSha), out var scripted))
                return Task.FromResult(scripted.Diff);
            if (range.SinceSha is null && pr.Heads.TryGetValue(WholeHead(pr, target, range), out var atHead))
                return Task.FromResult(atHead.Diff);
            return Task.FromResult(range.SinceSha is { } since && pr.Increments.TryGetValue(since, out var step) ? step.Diff : pr.Diff);
        }
    }

    public Task<CodeHostComparison> CompareAsync(CodeHostTarget target, string fromRef, string toRef, CancellationToken ct)
    {
        if (target.PrNumber is null)
        {
            SourceReads.Enqueue(("compare", target.Repo, fromRef, toRef));
            if (RefComparisons.TryGetValue((target.Repo, fromRef, toRef), out var scripted))
                return Task.FromResult(scripted);
            if (CompareRefs?.Invoke(target.Repo, fromRef, toRef) is { } computed)
                return Task.FromResult(computed);
            return SourceComparisons.TryGetValue((target.Repo, fromRef, toRef), out var comparison)
                ? Task.FromResult(comparison)
                : throw new CodeHostException(CodeHostFailureKind.NotFound, "Not Found");
        }

        if (PrComparisonFailure?.Invoke(fromRef, toRef) is { } failure)
            throw failure;
        if (PrComparisons.TryGetValue((target.Repo, fromRef, toRef), out var heads))
            return Task.FromResult(heads);
        var pr = Of(target);
        if (pr.Git is { } git)
            return git.Host.CompareAsync(Local(target, git), fromRef, toRef, ct);
        lock (pr)
        {
            if (toRef == pr.BaseTip)
            {
                var drift = pr.BaseMoveFiles.Select(p => new CodeHostChangedFile(p, CodeHostFileStatus.Modified, 3, 1)).ToList();
                return Task.FromResult(new CodeHostComparison(fromRef, toRef, pr.MergeBase, drift.Count > 0 ? 1 : 0, 0, drift));
            }

            if (fromRef == pr.BaseSha || fromRef == pr.BaseTip)
            {
                var files = pr.Heads.TryGetValue(toRef, out var head) ? head.Files : pr.Files;
                return Task.FromResult(new CodeHostComparison(fromRef, toRef, pr.MergeBase, 1, pr.BaseTip == pr.MergeBase ? 0 : 1, files));
            }

            if (pr.Ranges.TryGetValue((fromRef, toRef), out var push)
                || (toRef == pr.HeadSha && pr.Increments.TryGetValue(fromRef, out push)))
                return Task.FromResult(new CodeHostComparison(fromRef, toRef, fromRef, 1, 0, push.Files));
            return Task.FromResult(new CodeHostComparison(fromRef, toRef, pr.MergeBase, 0, 0, []));
        }
    }

    public Task<CodeHostBranchState> GetBranchStateAsync(CodeHostTarget target, string baseRef, string headSha, CancellationToken ct)
    {
        if (target.PrNumber is null && RepositoryBranch is { } branch)
            return Task.FromResult(branch(target, baseRef));
        var pr = Of(target);
        if (pr.Git is { } git)
            return git.Host.GetBranchStateAsync(Local(target, git), baseRef, headSha, ct);
        lock (pr)
            return Task.FromResult(new CodeHostBranchState(pr.BaseTip, pr.MergeBase, pr.BaseTip == pr.MergeBase ? 0 : 1, 1));
    }

    /// <summary>
    /// With <see cref="CodeHostCapabilities.CanReadFiles"/> on, the scripted files under the folder (GitHub #350: the repository's, for a
    /// git-backed PR); otherwise refused.
    /// </summary>
    public Task<IReadOnlyList<string>> ListFilesAsync(CodeHostTarget target, string sha, string directory, CancellationToken ct)
    {
        if (!Capabilities.CanReadFiles)
            throw new CodeHostException(CodeHostFailureKind.Unsupported, "The scripted host reads no files.");
        if (GitOf(target) is { } git)
            return git.Host.ListFilesAsync(Local(target, git), sha, directory, ct);
        return Task.FromResult<IReadOnlyList<string>>(FileContents.Keys
            .Where(k => k.Sha == sha && (directory.Length == 0 || k.Path.StartsWith(directory.TrimEnd('/') + "/", StringComparison.Ordinal)))
            .Select(k => k.Path).ToList());
    }

    /// <summary>GitHub #232: a repo's tags (newest first); a repo with none scripted lists none (null, like a host that cannot).</summary>
    public ConcurrentDictionary<string, IReadOnlyList<CodeHostTag>> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>GitHub #232: a repo's releases (newest first); null when none are scripted.</summary>
    public ConcurrentDictionary<string, IReadOnlyList<CodeHostRelease>> Releases { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<CodeHostTag>?> ListTagsAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult(Tags.TryGetValue(target.Repo, out var tags) ? tags : null);

    /// <summary>GitHub #239: a comparison of two refs (no PR) worked out by the test, after <see cref="RefComparisons"/>.</summary>
    public Func<string, string, string, CodeHostComparison?>? CompareRefs { get; set; }

    /// <summary>GitHub #239: the GitHub deployments per repo and environment name, as <c>ListDeploymentsAsync</c> answers them.</summary>
    public ConcurrentDictionary<(string Repo, string Environment), List<CodeHostDeployment>> Deployments { get; } = new();

    public Task<IReadOnlyList<CodeHostDeployment>?> ListDeploymentsAsync(CodeHostTarget target, string environment, int max, CancellationToken ct)
    {
        if (!Deployments.TryGetValue((target.Repo, environment), out var list))
            return Task.FromResult<IReadOnlyList<CodeHostDeployment>?>([]);
        lock (list)
            return Task.FromResult<IReadOnlyList<CodeHostDeployment>?>(list.OrderByDescending(d => d.CreatedAt).Take(max).ToList());
    }

    public Task<IReadOnlyList<CodeHostRelease>?> ListReleasesAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult(Releases.TryGetValue(target.Repo, out var releases) ? releases : null);

    /// <summary>CARD-2418 (D-6): the head SHA a workflow's run built each version from, by (repo, workflow, version); a missing one has no run.</summary>
    public ConcurrentDictionary<(string Repo, string Workflow, string Version), string> WorkflowRuns { get; } = new();

    /// <summary>CARD-2418 (D-6): every workflow run lookup, as (repo, workflow, version, ref), in call order.</summary>
    public ConcurrentQueue<(string Repo, string Workflow, string Version, string Ref)> WorkflowReads { get; } = new();

    /// <summary>CARD-2418 (D-6): a failure to throw for a workflow run lookup instead of answering it (null: none).</summary>
    public Func<string, CodeHostException?>? WorkflowFailure { get; set; }

    public Task<string?> WorkflowHeadShaAsync(CodeHostTarget target, string workflow, string version, string refName, CancellationToken ct)
    {
        WorkflowReads.Enqueue((target.Repo, workflow, version, refName));
        if (WorkflowFailure?.Invoke(version) is { } failure)
            throw failure;
        return Task.FromResult(WorkflowRuns.TryGetValue((target.Repo, workflow, version), out var sha) ? sha : null);
    }

    /// <summary>File contents by (sha, path); any other read is refused as unsupported.</summary>
    public ConcurrentDictionary<(string Sha, string Path), string> FileContents { get; } = new();

    /// <summary>A failure to throw for a read of the given path instead of answering it (null: none).</summary>
    public Func<string, CodeHostException?>? ReadFailure { get; set; }

    /// <summary>Test gate in front of a scripted read. Null keeps the synchronous answer.</summary>
    public Func<string, CancellationToken, Task>? BeforeRead { get; set; }

    public Task<CodeHostPullRequestSignals?> GetPullRequestSignalsAsync(CodeHostTarget target, string sha, CancellationToken ct) =>
        Task.FromResult(Of(target).Signals);

    /// <summary>GitHub #282: the checks on a head SHA (a host that reads none when unset) and the names the base branch requires.</summary>
    public ConcurrentDictionary<string, IReadOnlyList<CodeHostCheck>> Checks { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>GitHub #282: the base branch's required check names (null: the protection could not be read).</summary>
    public IReadOnlyList<string>? RequiredChecks { get; set; }

    /// <summary>CARD-2534: why the required list may leave out required checks (null: it is complete).</summary>
    public string? RequiredIncomplete { get; set; }

    /// <summary>CARD-2534: a failure to throw for a checks read of the given head SHA instead of answering it (null: none).</summary>
    public Func<string, CodeHostException?>? ChecksFailure { get; set; }

    /// <summary>GitHub #282: how many times the checks were read.</summary>
    public int ChecksReads;

    public Task<CodeHostChecks?> GetChecksAsync(CodeHostTarget target, string baseRef, string sha, CancellationToken ct)
    {
        Interlocked.Increment(ref ChecksReads);
        if (ChecksFailure?.Invoke(sha) is { } failure)
            return Task.FromException<CodeHostChecks?>(failure);
        return Task.FromResult(Checks.TryGetValue(sha, out var checks) ? new CodeHostChecks(checks, RequiredChecks, RequiredIncomplete) : null);
    }

    /// <summary>GitHub #238: a file not in <see cref="FileContents"/> reads as null (missing), like a real host, instead of refusing.</summary>
    public bool MissingFilesReadAsNull { get; set; }

    public Task<string?> ReadFileAsync(CodeHostTarget target, string sha, string path, CancellationToken ct) =>
        BeforeRead is { } before
            ? ReadAfterBeforeAsync(before, sha, path, ct)
            : ReadFailure?.Invoke(path) is { } failure
                ? throw failure
                : FileContents.TryGetValue((sha, path), out var text)
                    ? Task.FromResult<string?>(text)
                    : GitOf(target) is { } git
                        ? git.Host.ReadFileAsync(Local(target, git), sha, path, ct)
                        : MissingFilesReadAsNull
                            ? Task.FromResult<string?>(null)
                            : throw new CodeHostException(CodeHostFailureKind.Unsupported, "The scripted host reads no files.");

    /// <summary>CARD-2308: every bounded read as (sha, path, cap), in order.</summary>
    public ConcurrentQueue<(string Sha, string Path, int MaxChars)> BoundedReads { get; } = new();

    /// <summary>
    /// CARD-2308: answers like <see cref="ReadFileAsync"/> (<see cref="ReadFailure"/>, <see cref="FileContents"/>,
    /// <see cref="MissingFilesReadAsNull"/>) but never through <see cref="BeforeRead"/>, so a test can tell the two reads apart; a
    /// scripted text over <paramref name="maxChars"/> is too large.
    /// </summary>
    public Task<CodeHostBoundedFile> ReadBoundedFileAsync(CodeHostTarget target, string sha, string path, int maxChars, CancellationToken ct)
    {
        BoundedReads.Enqueue((sha, path, maxChars));
        if (ReadFailure?.Invoke(path) is { } failure)
            throw failure;
        if (FileContents.TryGetValue((sha, path), out var text))
            return Task.FromResult(CodeHostBoundedFile.Of(text, maxChars));
        if (GitOf(target) is { } git)
            return git.Host.ReadBoundedFileAsync(Local(target, git), sha, path, maxChars, ct);
        return MissingFilesReadAsNull
            ? Task.FromResult(CodeHostBoundedFile.Missing)
            : throw new CodeHostException(CodeHostFailureKind.Unsupported, "The scripted host reads no files.");
    }

    private async Task<string?> ReadAfterBeforeAsync(Func<string, CancellationToken, Task> before, string sha, string path,
        CancellationToken ct)
    {
        await before(path, ct);
        if (ReadFailure?.Invoke(path) is { } failure)
            throw failure;
        return FileContents.TryGetValue((sha, path), out var text)
            ? text
            : throw new CodeHostException(CodeHostFailureKind.Unsupported, "The scripted host reads no files.");
    }

    /// <summary>CARD-2219: the login reviews post as, per target (null: the host cannot tell).</summary>
    public Func<CodeHostTarget, string?>? PostingLogin { get; set; }

    public Func<CodeHostTarget, CodeHostTemplateEvidence, string, IReadOnlyList<string>?>? TemplateEvidence { get; set; }

    public Task<IReadOnlyList<string>?> ReadTemplateEvidenceAsync(CodeHostTarget target, CodeHostTemplateEvidence kind,
        string sha, CancellationToken ct) => Task.FromResult(TemplateEvidence?.Invoke(target, kind, sha));

    public Task<string?> GetPostingLoginAsync(CodeHostTarget target, CancellationToken ct)
    {
        if (PostingLoginFailure is { } failure)
            throw failure;
        return Task.FromResult(PostingLogin?.Invoke(target));
    }

    public async Task<CodeHostPostedReview> PostReviewAsync(CodeHostTarget target, CodeHostReview review, CancellationToken ct)
    {
        ReviewPostAttempts.Enqueue(target);
        var pr = Of(target);
        if (pr.BeforePostReview is { } before)
            await before();
        lock (pr)
        {
            pr.Reviews.Add(review);
            var posted = review.Comments.Select(c =>
            {
                var n = Interlocked.Increment(ref pr.CommentCounter);
                return new CodeHostPostedComment(c.Path, c.Line, $"c{n}", $"t{n}", $"https://github.example/acme/widgets/pull/{pr.Number}#discussion_r{n}");
            }).ToList();
            var receipt = new CodeHostPostedReview($"r{pr.Reviews.Count}", $"https://github.example/acme/widgets/pull/{pr.Number}#review-{pr.Reviews.Count}", posted);
            pr.AcceptedReviews.Add(receipt.ReviewId, new ScriptedReviewReceipt(target, review, receipt));
            return receipt;
        }
    }

    public Task<CodeHostThreadReply> ReplyToThreadAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct)
    {
        var pr = Of(target);
        lock (pr)
        {
            pr.Replies.Add((commentId, body));
            pr.AfterReplyAccepted?.Invoke(commentId, body);
            return Task.FromResult(new CodeHostThreadReply($"reply{pr.Replies.Count}", null));
        }
    }

    public Task ResolveThreadAsync(CodeHostTarget target, string threadId, CancellationToken ct)
    {
        var pr = Of(target);
        Interlocked.Increment(ref pr.ResolveAttempts);
        if (pr.ResolveFailure?.Invoke() is { } failure)
            throw failure;
        lock (pr)
            pr.Resolved.Add(threadId);
        return Task.CompletedTask;
    }

    /// <summary>Refuses every commit status, as GitHub does for a token without statuses permission.</summary>
    public bool RefuseStatuses { get; set; }

    /// <summary>CARD-2309: awaited before a commit status is recorded (a test holds a status write on it); null records at once.</summary>
    public Func<CodeHostTarget, CodeHostCommitStatus, CancellationToken, Task>? BeforeStatus { get; set; }

    /// <summary>GitHub #356: the remembered reason status writes are skipped (a read-only reviewer account); null when none.</summary>
    public string? StatusesRefusedReason { get; set; }

    public int StatusWriteAttempts;

    public Task<string?> StatusWritesRefusedAsync(CodeHostTarget target, CancellationToken ct) => Task.FromResult(StatusesRefusedReason);

    /// <summary>GitHub #356/#363: the remembered reason thread resolves are skipped (a read-only reviewer account); null when none.</summary>
    public string? ThreadResolvesRefusedReason { get; set; }

    public Task<string?> ThreadResolvesRefusedAsync(CodeHostTarget target, CancellationToken ct) => Task.FromResult(ThreadResolvesRefusedReason);

    public async Task SetCommitStatusAsync(CodeHostTarget target, string sha, CodeHostCommitStatus status, CancellationToken ct)
    {
        Interlocked.Increment(ref StatusWriteAttempts);
        if (RefuseStatuses)
            throw new CodeHostException(CodeHostFailureKind.Rejected, "GitHub POST statuses: HTTP 403: Resource not accessible by integration", 403);
        if (BeforeStatus is { } before)
            await before(target, status, ct);
        var pr = Of(target);
        lock (pr)
            pr.Statuses.Add((sha, status));
    }

    public Task ApproveAsync(CodeHostTarget target, string headSha, string body, CancellationToken ct)
    {
        var pr = Of(target);
        lock (pr)
        {
            if (pr.ApproveFailure?.Invoke() is { } failure)
                throw failure;
            pr.Approvals.Add(headSha);
            pr.ApprovalBodies.Add(body);
        }
        return Task.CompletedTask;
    }

    /// <summary>GitHub #209: every approval on the scripted PR is the bot's.</summary>
    public Task<CodeHostExistingApproval?> FindApprovalAsync(CodeHostTarget target, string headSha, CancellationToken ct)
    {
        var pr = Of(target);
        lock (pr)
        {
            var index = pr.Approvals.FindIndex(sha => string.Equals(sha, headSha, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(index < 0 ? null
                : new CodeHostExistingApproval($"approval{index + 1}", PostingLogin?.Invoke(target) ?? "antiphon-bot", null));
        }
    }

    /// <summary>
    /// GitHub #343: the PR's base requires <see cref="ScriptedPr.RequiredApprovals"/> approving reviews (none when 0); the PR's approvals of
    /// its head count towards it.
    /// </summary>
    public Task<CodeHostReviewRequirement?> GetReviewRequirementAsync(CodeHostTarget target, string baseRef, CancellationToken ct)
    {
        var pr = Of(target);
        lock (pr)
            return Task.FromResult(pr.RequiredApprovals <= 0 ? null : new CodeHostReviewRequirement(pr.RequiredApprovals, false,
                pr.Approvals.Count(sha => string.Equals(sha, pr.HeadSha, StringComparison.OrdinalIgnoreCase)) >= pr.RequiredApprovals,
                $"https://github.test/{target.Repo}/pull/{pr.Number}"));
    }

    /// <summary>GitHub #337: dismisses the bot's approval at the head: it moves from the PR's approvals to its dismissals.</summary>
    public Task<bool> DismissApprovalAsync(CodeHostTarget target, string headSha, string message, CancellationToken ct)
    {
        var pr = Of(target);
        lock (pr)
        {
            var index = pr.Approvals.FindIndex(sha => string.Equals(sha, headSha, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return Task.FromResult(false);
            pr.Approvals.RemoveAt(index);
            pr.Dismissals.Add((headSha, message));
            return Task.FromResult(true);
        }
    }

    /// <summary>Merges the base in at once: a new head whose merge base is the base tip.</summary>
    public Task<CodeHostBranchUpdate> UpdateBranchAsync(CodeHostTarget target, string expectedHeadSha, CancellationToken ct)
    {
        var pr = Of(target);
        lock (pr)
        {
            pr.BranchUpdates.Add(expectedHeadSha);
            pr.HeadSha = pr.UpdatedHead;
            pr.MergeBase = pr.BaseTip;
            return Task.FromResult(new CodeHostBranchUpdate(true, pr.HeadSha, "Updating pull request branch."));
        }
    }

    /// <summary>Merges at once when the head is still the expected one, else refuses as GitHub does (409).</summary>
    public Action<CodeHostTarget, string>? BeforeMerge { get; set; }

    public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CancellationToken ct)
    {
        BeforeMerge?.Invoke(target, expectedHeadSha);
        var pr = Of(target);
        lock (pr)
        {
            if (!string.IsNullOrEmpty(expectedHeadSha) && pr.HeadSha != expectedHeadSha)
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub PUT merge: HTTP 409: Head branch was modified.", 409);
            // GitHub #343: branch protection that requires approving reviews refuses the merge as GitHub does.
            if (pr.RequiredApprovals > 0
                && pr.Approvals.Count(sha => string.Equals(sha, pr.HeadSha, StringComparison.OrdinalIgnoreCase)) < pr.RequiredApprovals)
                throw new CodeHostException(CodeHostFailureKind.Rejected, $"GitHub PUT repos/{target.Repo}/pulls/{pr.Number}/merge: HTTP 405: "
                    + $"At least {pr.RequiredApprovals} approving review is required by reviewers with write access.", 405);
            pr.Merges.Add((expectedHeadSha, method));
            pr.State = CodeHostPullRequestState.Merged;
            return Task.FromResult(new CodeHostMerge(true, new string('a', 40), "Pull Request successfully merged"));
        }
    }

    /// <summary>GitHub #68: a merge with its commit title and message, recorded on the pull request.</summary>
    public async Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CodeHostMergeCommit? commit, CancellationToken ct)
    {
        var merge = await MergeAsync(target, expectedHeadSha, method, ct);
        if (commit is not null)
        {
            var pr = Of(target);
            lock (pr)
                pr.MergeCommits.Add(commit);
        }

        return merge;
    }

    public Func<CodeHostTarget, CancellationToken, Task>? BeforeListOpen { get; set; }

    public Task<IReadOnlyList<CodeHostReviewRequest>> ListReviewRequestsAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult(Of(target).ReviewRequests);

    public Task<IReadOnlyList<CodeHostReadyForReview>> ListReadyForReviewAsync(CodeHostTarget target, CancellationToken ct) =>
        Task.FromResult(Of(target).ReadyForReview);

    public async Task<IReadOnlyList<CodeHostOpenPullRequest>> ListOpenPullRequestsAsync(CodeHostTarget target, CancellationToken ct)
    {
        if (BeforeListOpen is { } before)
            await before(target, ct);
        return _prs.Values
            .Where(pr => ContainsPullRequest?.Invoke(target, pr.Number) != false)
            .Select(pr => pr.Read(p => p.State == CodeHostPullRequestState.Open
                ? new CodeHostOpenPullRequest(p.Number, p.Title, p.Author, p.IsDraft, "main", p.HeadSha, p.Labels.ToList(), DateTime.UtcNow)
                    { RequestedReviewers = p.RequestedReviewers }
                : null))
            .OfType<CodeHostOpenPullRequest>()
            .OrderBy(p => p.Number)
            .ToList();
    }

    /// <summary>Exercise the real host's conversation pagination with the rest of the PR scripted.</summary>
    public ICodeHost? ConversationReader { get; set; }

    public async Task<CodeHostConversationListing> ListPrConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct) =>
        ConversationReader is { } reader ? await reader.ListPrConversationCommentsAsync(target, since, ct)
            : new([.. (await ListConversationCommentsAsync(target, since, ct)).Where(c => c.PrNumber == target.PrNumber)], capped: false);

    /// <summary>Comments created at or after <paramref name="since"/> (they are never edited), oldest first.</summary>
    public Task<IReadOnlyList<CodeHostConversationComment>> ListConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct)
    {
        if (ConversationReader is { } reader)
            return reader.ListConversationCommentsAsync(target, since, ct);
        if (target.PrNumber is null && RepositoryFeedFailure is { } outage)
            throw outage;
        if (ListConversationCommentsFailure is { } failure)
            throw failure;
        lock (_comments)
        {
            CommentListings.Add(since);
            return Task.FromResult<IReadOnlyList<CodeHostConversationComment>>(_comments
                .Where(c => c.CreatedAt >= since && ContainsPullRequest?.Invoke(target, c.PrNumber) != false)
                .OrderBy(c => c.CreatedAt).ToList());
        }
    }

    public async Task<IReadOnlyList<CodeHostConversationComment>> ListPullRequestCommentsAsync(CodeHostTarget target, CancellationToken ct) =>
        ConversationReader is { } reader ? await reader.ListPullRequestCommentsAsync(target, ct)
            : (await ListConversationCommentsAsync(target, DateTime.UnixEpoch, ct)).Where(c => c.PrNumber == target.PrNumber).ToList();

    /// <summary>CARD-2412: submitted review bodies, in the order they were scripted.</summary>
    public Task<IReadOnlyList<CodeHostSubmittedReview>> ListSubmittedReviewsAsync(CodeHostTarget target, CancellationToken ct)
    {
        if (ConversationReader is { } reader)
            return reader.ListSubmittedReviewsAsync(target, ct);
        if (ListSubmittedReviewsFailure is { } failure)
            throw failure;
        // GitHub lists one pull request's reviews (pulls/{n}/reviews); listing every PR's let a test that ran earlier on the same host
        // add its reviews to another PR's sync, so ReviewConversationReplySyncTests failed whenever its tests ran in the other order.
        lock (_reviews)
            return Task.FromResult<IReadOnlyList<CodeHostSubmittedReview>>(
                _reviews.Where(r => target.PrNumber is not { } number || r.PrNumber == number).ToList());
    }

    /// <summary>CARD-2154 (D-7): the scripted approvals, in the order they were scripted.</summary>
    public Task<IReadOnlyList<CodeHostApproval>> ListApprovalsAsync(CodeHostTarget target, CancellationToken ct)
    {
        _ = (target, ct);
        if (ListApprovalsFailure is { } failure)
            throw failure;
        lock (_approvals)
            return Task.FromResult<IReadOnlyList<CodeHostApproval>>(_approvals
                .Where(a => a.Pr is null || target.PrNumber is not { } number || a.Pr == number).Select(a => a.Approval).ToList());
    }

    /// <summary>Runs before a conversation reply is recorded; throwing loses the reply.</summary>
    public Func<CodeHostTarget, CancellationToken, Task>? BeforeConversationReply { get; set; }
    public Action<CodeHostTarget, string, string>? AfterConversationReply { get; set; }

    /// <summary>Every recorded conversation reply with the repository identity its target carried.</summary>
    public ConcurrentQueue<(int Pr, CodeHostRepositoryIdentity? Repository, string Body)> ConversationReplyTargets { get; } = new();

    public async Task<CodeHostThreadReply> PostConversationCommentAsync(CodeHostTarget target, string body, CancellationToken ct)
    {
        if (BeforeConversationReply is { } before)
            await before(target, ct);
        var pr = Of(target);
        string id;
        lock (pr)
        {
            pr.ConversationReplies.Add(body);
            ConversationReplyTargets.Enqueue((pr.Number, target.Repository, body));
            id = $"conversation{pr.ConversationReplies.Count}";
        }
        AfterConversationReply?.Invoke(target, id, body);
        return new CodeHostThreadReply(id, null);
    }

    /// <summary>Hold an edit in flight without blocking other writes to the same PR.</summary>
    public Func<string, CancellationToken, Task>? BeforeConversationEdit { get; set; }

    /// <summary>GitHub #277: an edit replaces the body of a conversation comment this host posted (<c>conversationN</c>).</summary>
    public async Task<bool> EditConversationCommentAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct)
    {
        if (BeforeConversationEdit is { } before)
            await before(body, ct);
        var pr = Of(target);
        lock (pr)
        {
            pr.ConversationEdits.Add((commentId, body));
            if (commentId.StartsWith("conversation", StringComparison.Ordinal) && int.TryParse(commentId["conversation".Length..], out var n)
                && n >= 1 && n <= pr.ConversationReplies.Count)
                pr.ConversationReplies[n - 1] = body;
        }
        return true;
    }

    public Func<CodeHostTarget, CancellationToken, Task>? BeforeReaction { get; set; }

    public async Task AddCommentReactionAsync(CodeHostTarget target, string commentId, string reaction, CancellationToken ct)
    {
        if (BeforeReaction is { } before)
            await before(target, ct);
        var pr = Of(target);
        lock (pr)
            pr.Reactions.Add((commentId, reaction));
    }
}

/// <summary>One scripted PR. The test moves its head and base and reads what the engine wrote.</summary>
public sealed class ScriptedPr(int number, string title, string author, string baseSha, string headSha, IReadOnlyList<CodeHostChangedFile> files, string diff)
{
    public int CommentCounter;

    public int Number { get; } = number;
    public string Title { get; } = title;
    public string Author { get; } = author;

    /// <summary>CARD-2577: the author display name the host returns; null reads as none.</summary>
    public string? AuthorDisplayName { get; set; }

    /// <summary>GitHub #217: the PR body the host returns.</summary>
    public string Description { get; set; } = "Keeps the lease until the save completes.";

    /// <summary>GitHub #238: the author's association the host returns (MEMBER, OWNER, CONTRIBUTOR...); null reads as none.</summary>
    public string? AuthorAssociation { get; set; }

    /// <summary>GitHub #217: the check runs and review states the host returns for the deck's chips; null reads as none.</summary>
    public CodeHostPullRequestSignals? Signals { get; set; }
    public string BaseSha { get; set; } = baseSha;
    public string BaseTip { get; set; } = baseSha;
    public string MergeBase { get; set; } = baseSha;
    public string HeadSha { get; set; } = headSha;
    public string UpdatedHead { get; set; } = new('e', 40);

    /// <summary>
    /// GitHub #350: a real repository answers this PR's files, diffs, comparisons, commits, branch state and file text through the Local git
    /// adapter, so every range the engine asks for has git's merge base and history; reviews, threads and replies stay scripted. Null: the
    /// scripted ranges answer.
    /// </summary>
    public ScriptedGitBacking? Git { get; set; }

    public CodeHostPullRequestState State { get; set; } = CodeHostPullRequestState.Open;

    /// <summary>GitHub #239: the merge commit a merged PR reports.</summary>
    public string? MergeCommitSha { get; set; }

    /// <summary>The login a merged PR reports as who merged it.</summary>
    public string? MergedBy { get; set; }
    public IReadOnlyList<CodeHostChangedFile> Files { get; set; } = files;
    /// <summary>The PR's whole diff (base to head); a test sets it when a push changes it.</summary>
    public string Diff { get; set; } = diff;
    public Dictionary<string, (IReadOnlyList<CodeHostChangedFile> Files, string Diff)> Increments { get; } = new(StringComparer.Ordinal);
    public List<string> BaseMoveFiles { get; set; } = [];

    /// <summary>GitHub #115: the commit graph (any order; parents by SHA) that <c>ListCommitsAsync</c> walks; empty lists none.</summary>
    public List<CodeHostCommit> Commits { get; } = [];

    /// <summary>GitHub #115: files and diff of <c>from...to</c> (a range with a since SHA), checked before <see cref="Increments"/>.</summary>
    public Dictionary<(string From, string To), (IReadOnlyList<CodeHostChangedFile> Files, string Diff)> Ranges { get; } = new();

    /// <summary>
    /// GitHub #212: files and diff of <c>base...head</c> (no since SHA) for a head the PR has moved from, as a pinned eval case reads it;
    /// checked before the PR's current <see cref="Files"/> and <see cref="Diff"/>.
    /// </summary>
    public Dictionary<string, (IReadOnlyList<CodeHostChangedFile> Files, string Diff)> Heads { get; } = new(StringComparer.Ordinal);

    /// <summary><paramref name="sha"/> and every scripted ancestor of it.</summary>
    public HashSet<string> Ancestors(string sha)
    {
        var parents = Commits.ToDictionary(c => c.Sha, c => c.Parents, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>([sha]);
        while (stack.TryPop(out var at))
        {
            if (!seen.Add(at) || !parents.TryGetValue(at, out var up))
                continue;
            foreach (var parent in up)
                stack.Push(parent);
        }

        return seen;
    }

    /// <summary>GitHub #115: the base branch merged into the PR at <paramref name="mergeHead"/>; the PR's base is now <paramref name="tip"/>.</summary>
    public void MergeBaseIn(string tip, string mergeHead)
    {
        lock (this)
        {
            BaseSha = tip;
            BaseTip = tip;
            MergeBase = tip;
            HeadSha = mergeHead;
        }
    }

    public List<CodeHostReview> Reviews { get; } = [];
    public IReadOnlyList<CodeHostReviewTarget> RequestedReviewers { get; set; } = [];
    public IReadOnlyList<CodeHostReviewRequest> ReviewRequests { get; set; } = [];

    /// <summary>GitHub #397: when the PR opened (null reads as unknown), and when it was marked ready for review.</summary>
    public DateTime? CreatedAt { get; set; }
    public IReadOnlyList<CodeHostReadyForReview> ReadyForReview { get; set; } = [];
    public Dictionary<string, ScriptedReviewReceipt> AcceptedReviews { get; } = new(StringComparer.Ordinal);
    public List<(string Sha, CodeHostCommitStatus Status)> Statuses { get; } = [];
    public List<string> Approvals { get; } = [];

    /// <summary>GitHub #343: the approving reviews the base branch requires before a merge (0: none).</summary>
    public int RequiredApprovals { get; set; }

    /// <summary>GitHub #337: the approvals dismissed, with the head and the dismissal message.</summary>
    public List<(string Sha, string Message)> Dismissals { get; } = [];

    /// <summary>GitHub #88: a failure the next approval throws instead of approving (null approves).</summary>
    public Func<CodeHostException?>? ApproveFailure { get; set; }

    /// <summary>GitHub #88: runs before a review post lands, so a test can hold one in flight.</summary>
    public Func<Task>? BeforePostReview { get; set; }

    public List<string> ApprovalBodies { get; } = [];
    public List<(string CommentId, string Body)> Replies { get; } = [];
    public Action<string, string>? AfterReplyAccepted { get; set; }
    public Func<CodeHostException?>? ResolveFailure { get; set; }

    /// <summary>GitHub #363: every resolve call, failed or not.</summary>
    public int ResolveAttempts;
    public List<string> Resolved { get; } = [];
    public List<string> BranchUpdates { get; } = [];
    public List<(string HeadSha, string Method)> Merges { get; } = [];

    /// <summary>GitHub #68: the title and message of each merge commit Antiphon asked for.</summary>
    public List<CodeHostMergeCommit> MergeCommits { get; } = [];
    public bool IsDraft { get; set; }
    public List<string> Labels { get; } = [];
    public List<string> ConversationReplies { get; } = [];
    public List<(string CommentId, string Body)> ConversationEdits { get; } = [];
    public List<(string CommentId, string Reaction)> Reactions { get; } = [];

    public void Push(string newHead, IReadOnlyList<CodeHostChangedFile> changed, string changedDiff)
    {
        lock (this)
        {
            Increments[HeadSha] = (changed, changedDiff);
            HeadSha = newHead;
        }
    }

    public void MoveBase(string tip, params string[] touched)
    {
        lock (this)
        {
            BaseTip = tip;
            BaseMoveFiles = touched.ToList();
        }
    }

    public void Merge()
    {
        lock (this)
            State = CodeHostPullRequestState.Merged;
    }

    public void Close()
    {
        lock (this)
            State = CodeHostPullRequestState.Closed;
    }

    public T Read<T>(Func<ScriptedPr, T> read)
    {
        lock (this)
            return read(this);
    }

    /// <summary>The last status of <paramref name="context"/> on <paramref name="sha"/>.</summary>
    public CodeHostCommitStatus? Status(string context, string sha) =>
        Read(p => p.Statuses.LastOrDefault(s => s.Sha == sha && s.Status.Context == context).Status);
}

public sealed record ScriptedReviewReceipt(CodeHostTarget Target, CodeHostReview Review, CodeHostPostedReview Posted);

/// <summary>GitHub #350: the repository behind a <see cref="ScriptedPr"/>: the Local git adapter and the checkout (its <c>main</c> is the PR's base ref).</summary>
public sealed record ScriptedGitBacking(ICodeHost Host, string Path);

/// <summary>A decision model with scripted answers per question name; an unscripted question is refused (no answer).</summary>
public sealed class ScriptedDecisions : IDecisionModel
{
    public const string Model = "jev-scripted-1";

    private readonly ConcurrentDictionary<string, DecisionAnswer> _answers = new(StringComparer.Ordinal);

    public ConcurrentQueue<DecisionRequest> Requests { get; } = new();
    private readonly AsyncLocal<ConcurrentQueue<DecisionRequest>?> _localRequests = new();

    // Explicit executor passes inherit the calling test's execution context. The shared hosted poller has its own.
    internal ConcurrentQueue<DecisionRequest> CaptureCurrentFlow() => _localRequests.Value = new();

    public Action<DecisionOptions>? BeforeDecision { get; set; }

    /// <summary>GitHub #387: answers that depend on what is asked (an option's wording, the state), before the fixed ones; null falls back to those.</summary>
    public Func<DecisionRequest, DecisionQuestion, DecisionAnswer?>? Answering { get; set; }

    /// <summary>Serves no dialect, like an instance with no Jev key and no seats: every decision chain fails.</summary>
    public bool Offline { get; set; }

    public bool Serves(string dialect) => !Offline;

    /// <summary>
    /// GitHub #355: every decision chain but categorise fails, as offline; categorise answers a low-risk bugfix. For a clean round that
    /// reaches bot approval without a decision model: a round with no categorisation now needs a person.
    /// </summary>
    public bool CategoriseOnly { get; private set; }

    private static readonly HashSet<string> CategoriseQuestions =
        ["change_kind", "external_contract", "persistent_data", "reach", "rollback_at_release", "reversal_after_months", "exposure"];

    public ScriptedDecisions OfflineButCategorise()
    {
        CategoriseOnly = true;
        return Categorise(externalContract: 0.1);
    }

    public void Reset()
    {
        _answers.Clear();
        Requests.Clear();
        Offline = false;
        CategoriseOnly = false;
        BeforeDecision = null;
        Answering = null;
    }

    public ScriptedDecisions Yes(string name, double probability)
    {
        _answers[name] = new DecisionAnswer(name, DecisionQuestionKind.Noul, probability >= 0.5 ? "yes" : "no", Math.Max(probability, 1 - probability),
            new Dictionary<string, double> { ["yes"] = probability, ["no"] = 1 - probability }, false);
        return this;
    }

    public ScriptedDecisions Pick(string name, string value, DecisionQuestionKind kind = DecisionQuestionKind.Score, double confidence = 0.9)
    {
        _answers[name] = new DecisionAnswer(name, kind, value, confidence, null, false);
        return this;
    }

    /// <summary>The categorise answers (design 4.3).</summary>
    public ScriptedDecisions Categorise(double externalContract, double persistentData = 0.1, string reach = "A few", string reversal = "Easy")
    {
        Pick("change_kind", "bugfix", DecisionQuestionKind.Choice);
        Yes("external_contract", externalContract);
        Yes("persistent_data", persistentData);
        Pick("reach", reach);
        Pick("rollback_at_release", "Easy");
        Pick("reversal_after_months", reversal);
        Pick("exposure", "Low");
        return this;
    }

    public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
    {
        BeforeDecision?.Invoke(options);
        if (CategoriseOnly && !request.Questions.Any(q => CategoriseQuestions.Contains(q.Name)))
            throw new DecisionProviderException(DecisionFailureKind.NotConfigured, "No decision model serves this chain (scripted offline but categorise).");
        Requests.Enqueue(request);
        _localRequests.Value?.Enqueue(request);
        var answers = request.Questions.Select(q => (q.Name, Answer: Answering?.Invoke(request, q) ?? _answers.GetValueOrDefault(q.Name)))
            .Where(a => a.Answer is not null).ToDictionary(a => a.Name, a => a.Answer!);
        return Task.FromResult(new DecisionResult(answers, new DecisionUsage(100 * request.Questions.Count, 0), 0.0001m * request.Questions.Count,
            "actual", new DecisionServedBy(options.ProviderId, "Http", Model)));
    }
}

/// <summary>A finding a scripted reviewer reports.</summary>
public sealed record ScriptedFinding(string Check, string Severity, double Confidence, string File, string Anchor, string Title, string Body,
    string? Suggestion = null)
{
    /// <summary>GitHub #375: the finding's separate <c>harm</c> text.</summary>
    public string? Harm { get; init; }
}

/// <summary>
/// The reviewer agents: a scripted review-findings/1 document per PR, round and group (a group with no
/// script passes every assigned check). Every request is recorded.
/// </summary>
public sealed class ScriptedReviewer : IReviewAgentRunner
{
    private readonly ConcurrentDictionary<(int Pr, int Round, string Group), ScriptedFinding[]> _scripts = new();

    public ConcurrentQueue<ReviewAgentRequest> Requests { get; } = new();

    public void Reset()
    {
        _scripts.Clear();
        Requests.Clear();
        BeforeRun = null;
        Answer = null;
        Respond = null;
        Stop = null;
        Stopped.Clear();
        Inner = null;
        InnerFor = null;
        AfterRun = null;
        StopResults.Clear();
        ReachHead = null;
        HeadProbes.Clear();
    }

    /// <summary>GitHub #368: why a probed head cannot be checked out (null: it can); every probe is in <see cref="HeadProbes"/>.</summary>
    public Func<ReviewAgentRequest, string?>? ReachHead { get; set; }

    public ConcurrentQueue<ReviewAgentRequest> HeadProbes { get; } = new();

    public Task<string?> TryReachHeadAsync(ReviewAgentRequest probe, CancellationToken ct)
    {
        HeadProbes.Enqueue(probe);
        return Task.FromResult(ReachHead?.Invoke(probe));
    }

    /// <summary>
    /// CARD-2316: a real runner that takes the requests <see cref="InnerFor"/> matches (reservations, launches, polls and stops of its
    /// handles); every other request keeps the scripted answer, and reserves nothing.
    /// </summary>
    public IReviewAgentRunner? Inner { get; set; }

    public Func<ReviewAgentRequest, bool>? InnerFor { get; set; }

    /// <summary>CARD-2316: runs after <see cref="Inner"/> answered a request, with its result (a test arms a commit cut here).</summary>
    public Action<ReviewAgentRequest, ReviewAgentResult>? AfterRun { get; set; }

    /// <summary>CARD-2316: what each stop <see cref="Inner"/> handled returned.</summary>
    public ConcurrentQueue<(string Handle, ReviewAgentUsage? Usage)> StopResults { get; } = new();

    private IReviewAgentRunner? InnerOf(ReviewAgentRequest request) => Inner is { } inner && InnerFor?.Invoke(request) == true ? inner : null;

    public string? ReserveHandle(ReviewAgentRequest request) => InnerOf(request)?.ReserveHandle(request);

    public Task<ReviewAgentUsage?> StopAsync(Guid runId, string handle, CancellationToken ct) =>
        StopAsync(handle, inner => inner.StopAsync(runId, handle, ct));

    /// <summary>A stop of an <see cref="Inner"/> (cli) handle goes to it, unless a test scripted <see cref="Stop"/>.</summary>
    private async Task<ReviewAgentUsage?> StopAsync(string handle, Func<IReviewAgentRunner, Task<ReviewAgentUsage?>> stop)
    {
        Stopped.Enqueue(handle);
        if (Inner is not { } inner || Stop is not null
            || !handle.StartsWith(Antiphon.Server.Application.Review.CliReviewAgentRunner.HandlePrefix, StringComparison.Ordinal))
            return Stop?.Invoke(handle);
        var usage = await stop(inner);
        StopResults.Enqueue((handle, usage));
        return usage;
    }

    public void Script(int pr, int round, string group, params ScriptedFinding[] findings) => _scripts[(pr, round, group)] = findings;

    /// <summary>Runs before a reviewer answers, so a test can hold a reviewer in flight.</summary>
    public Func<ReviewAgentRequest, CancellationToken, Task>? BeforeRun { get; set; }

    /// <summary>GitHub #192: answers a request from what it was sent (its pack) when it returns non-null; else the script for its PR, round and group.</summary>
    public Func<ReviewAgentRequest, ScriptedFinding[]?>? Answer { get; set; }

    /// <summary>GitHub #247: the whole result for a request when it returns non-null (a pending handle, or a throw); else the scripted answer.</summary>
    public Func<ReviewAgentRequest, ReviewAgentResult?>? Respond { get; set; }

    /// <summary>GitHub #279: what a stopped handle spent (null: nothing); every handle asked to stop is in <see cref="Stopped"/>.</summary>
    public Func<string, ReviewAgentUsage?>? Stop { get; set; }

    public ConcurrentQueue<string> Stopped { get; } = new();

    public Task<ReviewAgentUsage?> StopAsync(string handle, CancellationToken ct) => StopAsync(handle, inner => inner.StopAsync(handle, ct));

    public async Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
    {
        Requests.Enqueue(request);
        if (BeforeRun is { } before)
            await before(request, ct);
        if (InnerOf(request) is { } inner)
        {
            var result = await inner.RunAsync(request, ct);
            AfterRun?.Invoke(request, result);
            return result;
        }
        if (Respond?.Invoke(request) is { } responded)
            return responded;
        var findings = Answer?.Invoke(request) ?? _scripts.GetValueOrDefault((request.PrNumber ?? 0, request.Round, request.GroupKey)) ?? [];
        return ReviewAgentResult.Completed(Document(request.AssignedChecks, findings),
            new ReviewAgentUsage("scripted-reviewer", "claude-scripted", ReviewTransport.Seat, 2000, 300, 0.02m, "api-equivalent"));
    }

    public static string Document(IReadOnlyList<string> assigned, IReadOnlyList<ScriptedFinding> findings)
    {
        var text = new StringBuilder("@abf 1 review-findings/1.0\n");
        for (var i = 0; i < findings.Count; i++)
        {
            var f = findings[i];
            text.Append("=== finding F").Append(i + 1).Append('\n')
                .Append("check: ").Append(f.Check).Append('\n')
                .Append("severity: ").Append(f.Severity).Append('\n')
                .Append("confidence: ").Append(f.Confidence.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n')
                .Append("file: ").Append(f.File).Append('\n')
                .Append("anchor: ").Append(f.Anchor).Append('\n')
                .Append("title: ").Append(f.Title).Append('\n')
                .Append(f.Harm is null ? "" : $"harm: {f.Harm}\n")
                .Append("body: ").Append(f.Body).Append('\n');
            if (f.Suggestion is { } suggestion)
                text.Append("suggestion: ").Append(suggestion).Append('\n');
        }

        text.Append("=== checks\n");
        foreach (var check in assigned)
        {
            var ids = findings.Select((f, i) => (f, i)).Where(x => x.f.Check == check).Select(x => $"F{x.i + 1}").ToList();
            text.Append(check).Append(ids.Count > 0 ? $" finding {string.Join(",", ids)}" : " pass").Append('\n');
        }

        return text.Append("=== end\n").ToString();
    }
}

/// <summary>The verifier: holds every finding (p 0.9), answering the request it was sent.</summary>
public sealed partial class ScriptedCompletions : ICompletionModel
{
    public const string Model = "verify-scripted-1";

    public ConcurrentQueue<CompletionRequest> Requests { get; } = new();

    /// <summary>The probability each <c>facts_cN or worth_cN</c> answer gives; 0.9 (every finding holds) unless a test sets it.</summary>
    public Func<string, double> Probability { get; set; } = _ => 0.9;

    /// <summary>GH-63: answers a Prompt-node request when it returns non-null; verify requests keep the scripted ABF answer.</summary>
    public Func<CompletionRequest, CompletionOptions, CancellationToken, Task<CompletionResult?>>? Prompted { get; set; }

    public bool Serves(string dialect) => dialect == "scripted";

    // GitHub #150: the verify request id carries no run identity.
    [GeneratedRegex("request (?<id>verify[\\w-]*)")]
    private static partial Regex RequestId();

    [GeneratedRegex("(?:facts|worth)_c\\d+")]
    private static partial Regex VerifyQuestions();

    public async Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct)
    {
        Requests.Enqueue(request);
        if (Prompted is { } prompted && await prompted(request, options, ct) is { } answer)
            return answer;
        return VerifyAnswer(request, options, Probability);
    }

    /// <summary>
    /// The scripted ABF answer to a verify request: each <c>facts_cN</c> or <c>worth_cN</c> question at <paramref name="probability"/>.
    /// CARD-2309: only the questions <paramref name="only"/> admits (all when null), at <paramref name="costUsd"/>.
    /// </summary>
    public static CompletionResult VerifyAnswer(CompletionRequest request, CompletionOptions options, Func<string, double> probability,
        Func<string, bool>? only = null, decimal costUsd = 0.001m)
    {
        var text = new StringBuilder("@abf 1 decision-response/1.0\n=== response ").Append(RequestId().Match(request.Instructions).Groups["id"].Value).Append('\n');
        foreach (var name in VerifyQuestions().Matches(request.Instructions).Select(m => m.Value).Distinct().Where(name => only?.Invoke(name) ?? true))
            text.Append("=== answer ").Append(name).Append("\nvalue: ")
                .Append(probability(name).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).Append("\nconfidence: 0.8\nreason: scripted evidence\n");
        text.Append("=== end\n");
        return new CompletionResult(text.ToString(), new DecisionUsage(500, 50), costUsd, "actual",
            new DecisionServedBy(options.ProviderId, "Http", Model));
    }
}

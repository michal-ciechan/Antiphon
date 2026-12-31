using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>Commits an intent before each host write and records the observed result.</summary>
internal sealed class ReviewAuditedCodeHost(
    ICodeHost inner, string? headSha,
    Func<CodeHostWriteIntent, CancellationToken, Task> begin, Func<CodeHostWriteIntent, object, Task> finish,
    CodeHostFindingWrite? finding = null) : ICodeHost
{
    public bool Serves(ReviewHost kind) => inner.Serves(kind);

    public Task<bool> IsTeamMemberAsync(CodeHostTarget target, string organization, string team, string login, CancellationToken ct) =>
        inner.IsTeamMemberAsync(target, organization, team, login, ct);
    public CodeHostCapabilities Capabilities => inner.Capabilities;

    public Task<CodeHostPullRequest> GetPullRequestAsync(CodeHostTarget target, CancellationToken ct) => inner.GetPullRequestAsync(target, ct);

    public Task<CodeHostOpenedPullRequest> OpenPullRequestAsync(CodeHostTarget target, CodeHostPullRequestDraft draft, CancellationToken ct) =>
        inner.OpenPullRequestAsync(target, draft, ct);

    public Task<(CodeHostRepositoryIdentity Identity, ReviewRepositoryMetadata Metadata)?> GetRepositoryMetadataAsync(
        CodeHostTarget target, CancellationToken ct) => inner.GetRepositoryMetadataAsync(target, ct);

    public Task<CodeHostRepositoryIdentity?> GetRepositoryIdentityAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.GetRepositoryIdentityAsync(target, ct);

    public Task<IReadOnlyList<CodeHostChangedFile>> ListChangedFilesAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) =>
        inner.ListChangedFilesAsync(target, range, ct);

    public Task<string> GetDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) => inner.GetDiffAsync(target, range, ct);

    public Task<CodeHostComparison> CompareAsync(CodeHostTarget target, string fromRef, string toRef, CancellationToken ct) =>
        inner.CompareAsync(target, fromRef, toRef, ct);

    public Task<CodeHostBranchState> GetBranchStateAsync(CodeHostTarget target, string baseRef, string headSha, CancellationToken ct) =>
        inner.GetBranchStateAsync(target, baseRef, headSha, ct);

    public Task<IReadOnlyList<string>> ListFilesAsync(CodeHostTarget target, string sha, string directory, CancellationToken ct) =>
        inner.ListFilesAsync(target, sha, directory, ct);

    public Task<string?> ReadFileAsync(CodeHostTarget target, string sha, string path, CancellationToken ct) => inner.ReadFileAsync(target, sha, path, ct);

    public Task<byte[]?> ReadFileBytesAsync(CodeHostTarget target, string sha, string path, int maxBytes, CancellationToken ct) =>
        inner.ReadFileBytesAsync(target, sha, path, maxBytes, ct);

    public Task<CodeHostBoundedFile> ReadBoundedFileAsync(CodeHostTarget target, string sha, string path, int maxChars, CancellationToken ct) =>
        inner.ReadBoundedFileAsync(target, sha, path, maxChars, ct);

    public Task<CodeHostFileVersion?> ReadDefaultBranchFileAsync(CodeHostTarget target, string path, CodeHostFileVersion? prior,
        CancellationToken ct) => inner.ReadDefaultBranchFileAsync(target, path, prior, ct);

    public Task<IReadOnlyList<CodeHostOpenPullRequest>> ListOpenPullRequestsAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListOpenPullRequestsAsync(target, ct);

    public Task<IReadOnlyList<CodeHostReviewRequest>> ListReviewRequestsAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListReviewRequestsAsync(target, ct);

    public Task<IReadOnlyList<CodeHostReadyForReview>> ListReadyForReviewAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListReadyForReviewAsync(target, ct);

    public Task<string?> GetCodeScanningSarifAsync(CodeHostTarget target, string sha, CancellationToken ct) =>
        inner.GetCodeScanningSarifAsync(target, sha, ct);

    public Task<CodeHostPullRequestSignals?> GetPullRequestSignalsAsync(CodeHostTarget target, string sha, CancellationToken ct) =>
        inner.GetPullRequestSignalsAsync(target, sha, ct);

    public Task<CodeHostChecks?> GetChecksAsync(CodeHostTarget target, string baseRef, string sha, CancellationToken ct) =>
        inner.GetChecksAsync(target, baseRef, sha, ct);

    public Task<IReadOnlyList<CodeHostReviewThread>> ListReviewThreadsAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListReviewThreadsAsync(target, ct);

    /// <summary>GitHub #335: a read, passed through.</summary>
    public Task<IReadOnlyList<CodeHostReaction>> ListReviewCommentReactionsAsync(CodeHostTarget target, string commentId, CancellationToken ct) =>
        inner.ListReviewCommentReactionsAsync(target, commentId, ct);

    public Task<IReadOnlyList<CodeHostCommit>?> ListCommitsAsync(CodeHostTarget target, string baseSha, string headSha, CancellationToken ct) =>
        inner.ListCommitsAsync(target, baseSha, headSha, ct);

    public Task<IReadOnlyList<CodeHostTag>?> ListTagsAsync(CodeHostTarget target, CancellationToken ct) => inner.ListTagsAsync(target, ct);

    public Task<IReadOnlyList<CodeHostRelease>?> ListReleasesAsync(CodeHostTarget target, CancellationToken ct) => inner.ListReleasesAsync(target, ct);
    public Task<IReadOnlyList<CodeHostDeployment>?> ListDeploymentsAsync(CodeHostTarget target, string environment, int max, CancellationToken ct) =>
        inner.ListDeploymentsAsync(target, environment, max, ct);

    public Task<string?> WorkflowHeadShaAsync(CodeHostTarget target, string workflow, string version, string refName, CancellationToken ct) =>
        inner.WorkflowHeadShaAsync(target, workflow, version, refName, ct);

    public Task<IReadOnlyList<CodeHostConversationComment>> ListConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct) =>
        inner.ListConversationCommentsAsync(target, since, ct);

    public Task<CodeHostConversationListing> ListPrConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct) =>
        inner.ListPrConversationCommentsAsync(target, since, ct);

    public Task<IReadOnlyList<CodeHostSubmittedReview>> ListSubmittedReviewsAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListSubmittedReviewsAsync(target, ct);

    /// <summary>CARD-2154 (D-7): forwarded; a default empty list here would hide the inner host's approvals.</summary>
    public Task<IReadOnlyList<CodeHostApproval>> ListApprovalsAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListApprovalsAsync(target, ct);

    public Task<IReadOnlyList<string>?> ReadTemplateEvidenceAsync(CodeHostTarget target, CodeHostTemplateEvidence kind,
        string sha, CancellationToken ct) => inner.ReadTemplateEvidenceAsync(target, kind, sha, ct);

    public Task<string?> GetPostingLoginAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.GetPostingLoginAsync(target, ct);

    public Task<CodeHostPostedReview> PostReviewAsync(CodeHostTarget target, CodeHostReview review, CancellationToken ct) =>
        WriteAsync(target, "review_posted", review.CommitSha, intent => inner.PostReviewAsync(target, review with { Body = intent.MarkBody(review.Body) }, ct),
            posted => new { posted.ReviewId, posted.Url }, ct);

    public Task<CodeHostThreadReply> ReplyToThreadAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct) =>
        WriteAsync(target, "thread_reply_posted", headSha, intent => inner.ReplyToThreadAsync(target, commentId, intent.MarkBody(body), ct),
            reply => new { parentCommentId = commentId, reply.CommentId, reply.Url }, ct, resourceId: commentId);

    public Task ResolveThreadAsync(CodeHostTarget target, string threadId, CancellationToken ct) =>
        WriteAsync(target, "thread_resolved", headSha, _ => inner.ResolveThreadAsync(target, threadId, ct), ct, new { threadId }, resourceId: threadId);

    public Task<string?> StatusWritesRefusedAsync(CodeHostTarget target, CancellationToken ct) => inner.StatusWritesRefusedAsync(target, ct);

    public Task<string?> ThreadResolvesRefusedAsync(CodeHostTarget target, CancellationToken ct) => inner.ThreadResolvesRefusedAsync(target, ct);

    public Task SetCommitStatusAsync(CodeHostTarget target, string sha, CodeHostCommitStatus status, CancellationToken ct) =>
        WriteAsync(target, "status_set", sha, intent => inner.SetCommitStatusAsync(target, sha,
            status with { Description = $"{intent.Marker} {status.Description}" }, ct), ct,
            new { status.Context, state = status.State.ToString(), status.TargetUrl }, resourceId: status.Context);

    public Task ApproveAsync(CodeHostTarget target, string sha, string body, CancellationToken ct) =>
        WriteAsync(target, "approved", sha, intent => inner.ApproveAsync(target, sha, intent.MarkBody(body), ct), ct);

    public Task<bool> DismissApprovalAsync(CodeHostTarget target, string sha, string message, CancellationToken ct) =>
        WriteAsync(target, "approval_dismissed", sha, _ => inner.DismissApprovalAsync(target, sha, message, ct), dismissed => new { dismissed }, ct,
            dismissed => dismissed);

    public Task<CodeHostBranchUpdate> UpdateBranchAsync(CodeHostTarget target, string expectedHeadSha, CancellationToken ct) =>
        WriteAsync(target, "branch_updated", expectedHeadSha, _ => inner.UpdateBranchAsync(target, expectedHeadSha, ct),
            update => new { update.Updated, update.NewHeadSha }, ct, update => update.Updated);

    public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CancellationToken ct) =>
        WriteAsync(target, "merged", expectedHeadSha, _ => inner.MergeAsync(target, expectedHeadSha, method, ct),
            merge => new { method, merge.Merged, merge.MergeSha }, ct, merge => merge.Merged);

    public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CodeHostMergeCommit? commit, CancellationToken ct) =>
        WriteAsync(target, "merged", expectedHeadSha, _ => inner.MergeAsync(target, expectedHeadSha, method, commit, ct),
            merge => new { method, merge.Merged, merge.MergeSha }, ct, merge => merge.Merged);

    public Task<CodeHostThreadReply> PostConversationCommentAsync(CodeHostTarget target, string body, CancellationToken ct) =>
        WriteAsync(target, "comment_posted", headSha ?? target.HeadRef, intent => inner.PostConversationCommentAsync(target, intent.MarkBody(body), ct),
            comment => new { comment.CommentId, comment.Url }, ct);

    public Task<bool> EditConversationCommentAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct) =>
        WriteAsync(target, "comment_edited", headSha ?? target.HeadRef,
            intent => inner.EditConversationCommentAsync(target, commentId, intent.MarkBody(body), ct),
            edited => new { commentId, edited }, ct, accepted: edited => edited, resourceId: commentId);

    public Task AddCommentReactionAsync(CodeHostTarget target, string commentId, string reaction, CancellationToken ct) =>
        WriteAsync(target, "reaction_added", headSha ?? target.HeadRef, _ => inner.AddCommentReactionAsync(target, commentId, reaction, ct), ct,
            new { commentId, reaction }, resourceId: commentId, matchValue: reaction);

    public Task<IReadOnlyList<CodeHostConversationComment>> ListPullRequestCommentsAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListPullRequestCommentsAsync(target, ct);

    public Task<CodeHostWriteEvidence?> FindWriteAsync(CodeHostTarget target, CodeHostWriteIntent intent, CancellationToken ct) =>
        inner.FindWriteAsync(target, intent, ct);

    public Task<CodeHostExistingApproval?> FindApprovalAsync(CodeHostTarget target, string headSha, CancellationToken ct) =>
        inner.FindApprovalAsync(target, headSha, ct);

    /// <summary>GitHub #343: a read, passed through.</summary>
    public Task<CodeHostReviewRequirement?> GetReviewRequirementAsync(CodeHostTarget target, string baseRef, CancellationToken ct) =>
        inner.GetReviewRequirementAsync(target, baseRef, ct);

    private Task WriteAsync(CodeHostTarget target, string operation, string? sha, Func<CodeHostWriteIntent, Task> write,
        CancellationToken ct, object? details = null, string? resourceId = null, string? matchValue = null) =>
        WriteAsync(target, operation, sha, async intent =>
        {
            await write(intent);
            return true;
        }, _ => details, ct, resourceId: resourceId, matchValue: matchValue);

    private async Task<T> WriteAsync<T>(CodeHostTarget target, string operation, string? sha, Func<CodeHostWriteIntent, Task<T>> write,
        Func<T, object?> details, CancellationToken ct, Func<T, bool>? accepted = null, string? resourceId = null, string? matchValue = null)
    {
        var intent = new CodeHostWriteIntent(Guid.NewGuid(), Guid.NewGuid(), operation, sha, target.HostId, target.Kind,
            target.Repo, target.PrNumber, target.Repository?.Key, resourceId, matchValue, finding);
        await begin(intent, ct);
        T value;
        try
        {
            value = await write(intent);
        }
        catch (CodeHostException ex) when (ex.Kind is not CodeHostFailureKind.Unavailable && ex.StatusCode is not >= 500)
        {
            await finish(intent, new
            {
                target.Repo, pr = target.PrNumber, sha, result = "refused", httpStatus = ex.StatusCode,
                failureKind = ex.Kind.ToString(),
            });
            throw;
        }

        await finish(intent, new
        {
            target.Repo, pr = target.PrNumber, sha,
            result = accepted?.Invoke(value) == false ? "refused" : "ok", details = details(value),
        });
        return value;
    }
}

using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>Records the result of each logical code-host write without copying request bodies.</summary>
internal sealed class ReviewAuditedCodeHost(
    ICodeHost inner, string? headSha,
    Func<CodeHostTarget, string, object, Task> record) : ICodeHost
{
    public bool Serves(ReviewHost kind) => inner.Serves(kind);
    public CodeHostCapabilities Capabilities => inner.Capabilities;

    public Task<CodeHostPullRequest> GetPullRequestAsync(CodeHostTarget target, CancellationToken ct) => inner.GetPullRequestAsync(target, ct);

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

    public Task<IReadOnlyList<CodeHostOpenPullRequest>> ListOpenPullRequestsAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListOpenPullRequestsAsync(target, ct);

    public Task<string?> GetCodeScanningSarifAsync(CodeHostTarget target, string sha, CancellationToken ct) =>
        inner.GetCodeScanningSarifAsync(target, sha, ct);

    public Task<IReadOnlyList<CodeHostReviewThread>> ListReviewThreadsAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.ListReviewThreadsAsync(target, ct);

    public Task<IReadOnlyList<CodeHostCommit>?> ListCommitsAsync(CodeHostTarget target, string baseSha, string headSha, CancellationToken ct) =>
        inner.ListCommitsAsync(target, baseSha, headSha, ct);

    public Task<IReadOnlyList<CodeHostConversationComment>> ListConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct) =>
        inner.ListConversationCommentsAsync(target, since, ct);

    public Task<IReadOnlyList<string>?> ReadTemplateEvidenceAsync(CodeHostTarget target, CodeHostTemplateEvidence kind,
        string sha, CancellationToken ct) => inner.ReadTemplateEvidenceAsync(target, kind, sha, ct);

    public Task<string?> GetPostingLoginAsync(CodeHostTarget target, CancellationToken ct) =>
        inner.GetPostingLoginAsync(target, ct);

    public Task<CodeHostPostedReview> PostReviewAsync(CodeHostTarget target, CodeHostReview review, CancellationToken ct) =>
        WriteAsync(target, "review_posted", review.CommitSha, () => inner.PostReviewAsync(target, review, ct),
            posted => new { posted.ReviewId, posted.Url });

    public Task<CodeHostThreadReply> ReplyToThreadAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct) =>
        WriteAsync(target, "thread_reply_posted", headSha, () => inner.ReplyToThreadAsync(target, commentId, body, ct),
            reply => new { parentCommentId = commentId, reply.CommentId, reply.Url });

    public Task ResolveThreadAsync(CodeHostTarget target, string threadId, CancellationToken ct) =>
        WriteAsync(target, "thread_resolved", headSha, () => inner.ResolveThreadAsync(target, threadId, ct), new { threadId });

    public Task SetCommitStatusAsync(CodeHostTarget target, string sha, CodeHostCommitStatus status, CancellationToken ct) =>
        WriteAsync(target, "status_set", sha, () => inner.SetCommitStatusAsync(target, sha, status, ct),
            new { status.Context, state = status.State.ToString(), status.TargetUrl });

    public Task ApproveAsync(CodeHostTarget target, string sha, string body, CancellationToken ct) =>
        WriteAsync(target, "approved", sha, () => inner.ApproveAsync(target, sha, body, ct));

    public Task<CodeHostBranchUpdate> UpdateBranchAsync(CodeHostTarget target, string expectedHeadSha, CancellationToken ct) =>
        WriteAsync(target, "branch_updated", expectedHeadSha, () => inner.UpdateBranchAsync(target, expectedHeadSha, ct),
            update => new { update.Updated, update.NewHeadSha }, update => update.Updated);

    public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CancellationToken ct) =>
        WriteAsync(target, "merged", expectedHeadSha, () => inner.MergeAsync(target, expectedHeadSha, method, ct),
            merge => new { method, merge.Merged, merge.MergeSha }, merge => merge.Merged);

    public Task<CodeHostThreadReply> PostConversationCommentAsync(CodeHostTarget target, string body, CancellationToken ct) =>
        WriteAsync(target, "comment_posted", headSha ?? target.HeadRef, () => inner.PostConversationCommentAsync(target, body, ct),
            comment => new { comment.CommentId, comment.Url });

    public Task AddCommentReactionAsync(CodeHostTarget target, string commentId, string reaction, CancellationToken ct) =>
        WriteAsync(target, "reaction_added", headSha ?? target.HeadRef, () => inner.AddCommentReactionAsync(target, commentId, reaction, ct),
            new { commentId, reaction });

    private Task WriteAsync(CodeHostTarget target, string operation, string? sha, Func<Task> write, object? details = null) =>
        WriteAsync(target, operation, sha, async () =>
        {
            await write();
            return true;
        }, _ => details);

    private async Task<T> WriteAsync<T>(CodeHostTarget target, string operation, string? sha, Func<Task<T>> write,
        Func<T, object?> details, Func<T, bool>? accepted = null)
    {
        var type = "review.codehost." + operation;
        T value;
        try
        {
            value = await write();
        }
        catch (Exception ex)
        {
            var failure = ex as CodeHostException;
            await record(target, type, new
            {
                target.Repo, pr = target.PrNumber, sha, result = "refused", httpStatus = failure?.StatusCode,
                failureKind = failure?.Kind.ToString() ?? ex.GetType().Name,
            });
            throw;
        }

        await record(target, type, new
        {
            target.Repo, pr = target.PrNumber, sha,
            result = accepted?.Invoke(value) == false ? "refused" : "ok", details = details(value),
        });
        return value;
    }
}

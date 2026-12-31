using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>One write a dry run would have sent to the code host (GitHub #88).</summary>
public sealed record DryRunWriteDto(
    DateTime At,
    string Kind,
    string? Sha,
    string Summary,
    string? Body = null,
    IReadOnlyList<CodeHostReviewComment>? Comments = null);

/// <summary>
/// GitHub #88: the code host of a dry run. Reads go to the real host; every write is recorded on the run
/// (<see cref="ReviewRun.DryRunWrites"/>) and answered as if it had been accepted, without ids, so nothing
/// later tries to reply to or resolve a thread that does not exist. Capabilities are the real host's, so the
/// run takes the same path it would live.
/// </summary>
public sealed class ReviewDryRunCodeHost(ICodeHost inner, ReviewRun run, Func<DateTime> now) : ICodeHost
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool Serves(ReviewHost kind) => inner.Serves(kind);

    public CodeHostCapabilities Capabilities => inner.Capabilities;

    public static IReadOnlyList<DryRunWriteDto> Read(ReviewRun run) =>
        run.DryRunWrites.Select(w => JsonSerializer.Deserialize<DryRunWriteDto>(w, Json)).OfType<DryRunWriteDto>().ToList();

    private void Record(DryRunWriteDto write) => run.DryRunWrites = [.. run.DryRunWrites, JsonSerializer.Serialize(write, Json)];

    public Task<CodeHostPullRequest> GetPullRequestAsync(CodeHostTarget target, CancellationToken ct) => inner.GetPullRequestAsync(target, ct);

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

    public Task<IReadOnlyList<string>?> ReadTemplateEvidenceAsync(CodeHostTarget target, CodeHostTemplateEvidence kind,
        string sha, CancellationToken ct) => inner.ReadTemplateEvidenceAsync(target, kind, sha, ct);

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

    public Task<CodeHostPostedReview> PostReviewAsync(CodeHostTarget target, CodeHostReview review, CancellationToken ct)
    {
        Record(new(now(), "review", review.CommitSha, $"review with {review.Comments.Count} inline comments", review.Body, review.Comments));
        return Task.FromResult(new CodeHostPostedReview("dry-run", null, []));
    }

    public Task<CodeHostThreadReply> ReplyToThreadAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct)
    {
        Record(new(now(), "reply", null, $"reply to comment {commentId}", body));
        return Task.FromResult(new CodeHostThreadReply("dry-run", null));
    }

    public Task ResolveThreadAsync(CodeHostTarget target, string threadId, CancellationToken ct)
    {
        Record(new(now(), "resolve", null, $"resolve thread {threadId}"));
        return Task.CompletedTask;
    }

    public Task SetCommitStatusAsync(CodeHostTarget target, string sha, CodeHostCommitStatus status, CancellationToken ct)
    {
        Record(new(now(), "status", sha, $"{status.Context}: {status.State.ToString().ToLowerInvariant()} ({status.Description})"));
        return Task.CompletedTask;
    }

    /// <summary>
    /// GitHub #145: a recorded <c>status</c> write's summary (<c>context: state (description)</c>, as
    /// <see cref="SetCommitStatusAsync"/> writes it) read back, or null when it is not in that form.
    /// </summary>
    public static (string Context, CodeHostStatusState State, string Description)? ParseStatus(string? summary)
    {
        if (string.IsNullOrEmpty(summary) || !summary.EndsWith(')'))
            return null;
        var colon = summary.IndexOf(": ", StringComparison.Ordinal);
        if (colon <= 0)
            return null;
        var rest = summary[(colon + 2)..];
        var open = rest.IndexOf(" (", StringComparison.Ordinal);
        if (open <= 0 || !Enum.TryParse<CodeHostStatusState>(rest[..open], ignoreCase: true, out var state) || !Enum.IsDefined(state))
            return null;
        return (summary[..colon], state, rest[(open + 2)..^1]);
    }

    public Task<CodeHostExistingApproval?> FindApprovalAsync(CodeHostTarget target, string headSha, CancellationToken ct) =>
        inner.FindApprovalAsync(target, headSha, ct);

    /// <summary>GitHub #343: a read, passed through.</summary>
    public Task<CodeHostReviewRequirement?> GetReviewRequirementAsync(CodeHostTarget target, string baseRef, CancellationToken ct) =>
        inner.GetReviewRequirementAsync(target, baseRef, ct);

    public Task ApproveAsync(CodeHostTarget target, string headSha, string body, CancellationToken ct)
    {
        Record(new(now(), "approve", headSha, "approval review", body));
        return Task.CompletedTask;
    }

    public Task<bool> DismissApprovalAsync(CodeHostTarget target, string headSha, string message, CancellationToken ct)
    {
        Record(new(now(), "dismiss-approval", headSha, "dismiss the approval", message));
        return Task.FromResult(false);
    }

    public Task<CodeHostBranchUpdate> UpdateBranchAsync(CodeHostTarget target, string expectedHeadSha, CancellationToken ct)
    {
        Record(new(now(), "update-branch", expectedHeadSha, "bring the branch up to date with the base"));
        return Task.FromResult(new CodeHostBranchUpdate(false, expectedHeadSha, "dry run: not sent"));
    }

    public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CancellationToken ct)
    {
        Record(new(now(), "merge", expectedHeadSha, $"merge by {method}"));
        return Task.FromResult(new CodeHostMerge(false, null, "dry run: not merged"));
    }

    public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CodeHostMergeCommit? commit, CancellationToken ct) =>
        MergeAsync(target, expectedHeadSha, method, ct);

    public Task<CodeHostThreadReply> PostConversationCommentAsync(CodeHostTarget target, string body, CancellationToken ct)
    {
        Record(new(now(), "comment", null, "PR conversation comment", body));
        return Task.FromResult(new CodeHostThreadReply("dry-run", null));
    }

    public Task<bool> EditConversationCommentAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct)
    {
        Record(new(now(), "comment", null, $"Edit of PR conversation comment {commentId}", body));
        return Task.FromResult(true);
    }

    public Task AddCommentReactionAsync(CodeHostTarget target, string commentId, string reaction, CancellationToken ct)
    {
        Record(new(now(), "reaction", null, $"{reaction} on comment {commentId}"));
        return Task.CompletedTask;
    }
}

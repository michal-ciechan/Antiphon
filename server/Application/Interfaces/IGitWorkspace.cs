using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Git workspace reads and narrowly scoped index and commit operations.</summary>
public interface IGitWorkspace
{
    Task<string?> ObserveRefReadOnlyAsync(string repository, string fullRef, string? fingerprint, CancellationToken ct);

    Task<IReadOnlyList<GitChange>?> GetCommittedChangesAsync(string repository, string baseline,
        string sha, CancellationToken ct);

    Task<string?> GetCommittedModeAsync(string repository, string relative, string sha, CancellationToken ct);

    Task<bool> IsRepositoryAsync(string workingDirectory, CancellationToken ct);

    Task<bool> DiscoverGitRepositoryAsync(string directory, CancellationToken ct);

    Task<string?> DiscoverGitRootAsync(string directory, CancellationToken ct);

    Task<WorkspaceGitInfoDto> DiscoverWorkspaceGitInfoAsync(string directory, CancellationToken ct);

    Task<RepositoryInspection> InspectRepositoryAsync(string workingDirectory, CancellationToken ct);

    Task<string?> GetRepoToplevelAsync(string workingDirectory, CancellationToken ct);

    Task<string?> GetOriginUrlAsync(string workingDirectory, CancellationToken ct);

    Task<IReadOnlyList<GitChange>> GetChangesAsync(string workingDirectory, CancellationToken ct);

    Task<GitStrictList<GitChange>> TryGetChangesAsync(string workingDirectory, CancellationToken ct);

    Task<IReadOnlyList<GitChange>> GetChangesSinceAsync(
        string workingDirectory, string baseCommit, CancellationToken ct);

    Task<string?> GetHeadContentAsync(string workingDirectory, string relativePath, CancellationToken ct);

    Task<string?> GetContentAtAsync(
        string workingDirectory, string relativePath, string gitRef, CancellationToken ct);

    Task<long?> GetContentLengthAtAsync(
        string workingDirectory, string relativePath, string gitRef, CancellationToken ct);

    Task<byte[]?> GetContentBytesAtAsync(
        string workingDirectory, string relativePath, string gitRef, long maxBytes, CancellationToken ct);

    Task<string?> GetDiffAsync(
        string workingDirectory, string relativePath, CancellationToken ct, string baseRef = "HEAD");

    Task<string?> GetHeadShaAsync(string workingDirectory, CancellationToken ct);

    Task<string?> ResolveCommitAsync(string workingDirectory, string gitRef, CancellationToken ct);

    Task<bool> IsInHistoryAsync(string workingDirectory, string sha, CancellationToken ct);

    Task<string?> GetLastCommitBeforeAsync(
        string workingDirectory, DateTime utcTimestamp, CancellationToken ct);

    Task<DateTime?> GetCommitDateAsync(string workingDirectory, string sha, CancellationToken ct);

    Task<IReadOnlyList<GitCommit>> GetRecentCommitsAsync(
        string workingDirectory, int limit, CancellationToken ct);

    Task<GitStrictList<GitCommit>> TryGetRecentCommitsAsync(
        string workingDirectory, int limit, CancellationToken ct);

    Task<IReadOnlyList<GitCommit>?> ListCommitsByGrepAsync(
        string workingDirectory, string needle, int limit, CancellationToken ct);

    Task<IReadOnlyList<string>?> LogOnelineAsync(
        string workingDirectory, string? from, string to, int limit, DateTime? since, CancellationToken ct);

    Task<int?> CountCommitsAsync(string workingDirectory, string from, string to, CancellationToken ct);

    Task<(int? Commits, int? Files)> CountRangeAsync(
        string workingDirectory, string from, string to, CancellationToken ct);

    Task<WorkingTreeCounts?> GetWorkingTreeCountsAsync(
        string workingDirectory, CancellationToken ct);

    Task<IReadOnlyList<string>?> GetDirtyPathsAsync(
        string workingDirectory, IReadOnlyList<string> relativePaths, CancellationToken ct);

    Task<(int Code, string Stdout, string Stderr)> RunReadOnlyAsync(
        string workingDirectory, CancellationToken ct, params string[] args);

    Task<IReadOnlyList<string>> ListFilesAsync(string workingDirectory, CancellationToken ct);

    Task<IgnoreMatchSets> PreviewIgnoreAsync(
        string workingDirectory, string pattern, CancellationToken ct);

    Task<string?> AppendIgnoreAsync(
        string workingDirectory, string pattern, CancellationToken ct);

    Task<WorkspaceGitInfoDto> GetWorkspaceInfoAsync(string workingDirectory, CancellationToken ct);

    Task<IReadOnlyList<WorktreeEntryDto>> ListWorktreesAsync(
        string workingDirectory, CancellationToken ct);

    Task<GitStrictList<GitIgnoreMatch>> CheckIgnoredAsync(
        string workingDirectory, IReadOnlyList<string> paths, CancellationToken ct);

    Task<(int Code, string Stderr)> StageAsync(
        string workingDirectory, IReadOnlyList<string>? pathspec, CancellationToken ct);

    Task<GitStrictList<string>> StagedPathsAsync(string workingDirectory, CancellationToken ct);

    Task<GitStrictList<string>> ListIndexedPathsAsync(
        string workingDirectory, IReadOnlyList<string> pathspecs, CancellationToken ct);

    Task<(int Code, string Stdout, string Stderr)> CaptureIndexAsync(string repo, CancellationToken ct);

    Task<(int Code, string Stdout, string Stderr)> RestoreIndexAsync(string repo, string tree, CancellationToken ct);

    Task<GitStrictList<string>> ChangedIndexPathsAsync(string repo, string tree, CancellationToken ct);

    Task<(int Code, string Stderr)> CommitOnlyAsync(
        string workingDirectory,
        IReadOnlyList<string>? pathspec,
        string message,
        IReadOnlyList<(string Key, string Value)> trailers,
        CancellationToken ct);

    Task<(int Code, string Stdout, string Stderr)> ApprovedCommitPathsAsync(
        string repo, string sha, CancellationToken ct);

    Task<string?> HeadShaAsync(string workingDirectory, CancellationToken ct);

    Task<GitStrictList<string>> TryDiffTreePathsAsync(
        string workingDirectory, string sha, CancellationToken ct);

    Task<string?> RevParseAsync(string workingDirectory, string rev, CancellationToken ct);

    Task<GitStrictList<string>> TryListShasBetweenAsync(
        string workingDirectory, string fromInclusive, string toInclusive, CancellationToken ct);

    Task<UpstreamSnapshot> InspectUpstreamAsync(string repo, CancellationToken ct);

    Task<GitStrictList<string>> FindSettlementCommitsAsync(
        string repo, Guid taskId, string settlement, CancellationToken ct);

    Task<GitStrictList<string>> FindCommitOperationAsync(
        string repo, Guid taskId, Guid operationId, CancellationToken ct);

    Task<GitStrictList<GitTrailer>> ReadTrailersAsync(string repo, string sha, CancellationToken ct);
}

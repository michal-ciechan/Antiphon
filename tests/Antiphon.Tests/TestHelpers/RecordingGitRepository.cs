using Antiphon.GitApi;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// An <see cref="IGitRepository"/> that reports each question (its name, then its arguments) before the real one answers
/// it, in process or by git. A recording runner returns it from <c>Open</c>.
/// </summary>
internal sealed class RecordingGitRepository(IGitRepository inner, Action<string[]> record) : IGitRepository
{
    public string Path => inner.Path;

    public Task<string> CommonDirectoryAsync(CancellationToken ct)
    {
        record(["common-directory"]);
        return inner.CommonDirectoryAsync(ct);
    }

    public Task<string?> ResolveCommitAsync(string reference, CancellationToken ct)
    {
        record(["resolve-commit", reference]);
        return inner.ResolveCommitAsync(reference, ct);
    }

    public Task<bool> IsAncestorAsync(string ancestor, string descendant, CancellationToken ct)
    {
        record(["is-ancestor", ancestor, descendant]);
        return inner.IsAncestorAsync(ancestor, descendant, ct);
    }

    public Task<IReadOnlyDictionary<string, string>> RefTipsAsync(IReadOnlyCollection<string> fullRefNames, string? mergedInto,
        CancellationToken ct)
    {
        record(["ref-tips", mergedInto ?? "", .. fullRefNames.Order(StringComparer.Ordinal)]);
        return inner.RefTipsAsync(fullRefNames, mergedInto, ct);
    }

    public Task<bool> IsCleanAsync(CancellationToken ct)
    {
        record(["is-clean"]);
        return inner.IsCleanAsync(ct);
    }

    public Task<IReadOnlyList<GitWorktree>> WorktreesAsync(CancellationToken ct)
    {
        record(["worktrees"]);
        return inner.WorktreesAsync(ct);
    }

    public Task<GitContainment> ContainsUnmergedAsync(string target, string source, CancellationToken ct)
    {
        record(["contains-unmerged", target, source]);
        return inner.ContainsUnmergedAsync(target, source, ct);
    }

    public Task<bool> OperationInProgressAsync(CancellationToken ct)
    {
        record(["operation-in-progress"]);
        return inner.OperationInProgressAsync(ct);
    }
}

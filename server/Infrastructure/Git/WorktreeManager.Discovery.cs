using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Infrastructure.Git;

public sealed partial class WorktreeManager
{
    private readonly GitRepositoryProbeCache _healthProbes;

    public Task<IReadOnlyList<DelegateWorktreeScanEntry>> ScanDelegateWorktreesAsync(string repoPath, CancellationToken ct) =>
        ScanDelegateWorktreesCoreAsync(repoPath, ListWorktreesForHealthAsync, ct);

    private async Task<GitCommandResult?> ListWorktreesForHealthAsync(string repository, CancellationToken ct)
    {
        var observed = await _healthProbes.ObserveAsync(repository, ct);
        if (_healthProbes.IsKnownAbsent(observed))
            return null;

        var result = await RunGitAsync(repository, ["worktree", "list", "--porcelain"], ct, throwOnError: false,
            useInProcess: GitRepositoryProbeCache.MayOpenDirectly(repository), forceEnglish: true);
        if (!GitRepositoryProbeCache.IsAbsent(result.ExitCode, result.Stderr))
            return result;

        _healthProbes.Record(observed);
        return null;
    }
}

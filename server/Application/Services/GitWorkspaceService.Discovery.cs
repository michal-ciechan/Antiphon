using Antiphon.Server.Application.Dtos;

namespace Antiphon.Server.Application.Services;

public partial class GitWorkspaceService
{
    private readonly GitRepositoryProbeCache _discoveryProbes;

    internal Func<string, string?> WindowsProbeIdentityResolver
    {
        set => _discoveryProbes.WindowsIdentityResolver = value;
    }

    /// <summary>
    /// Distinguishes Git's explicit negative from a failed prerequisite inspection. Always a fresh, uncached
    /// probe; it shares only the discovery rule for Git's absence verdict, which also accepts the wording Git
    /// uses when discovery stops at a mount point (a container bind mount, CARD-2732).
    /// </summary>
    public async Task<RepositoryInspection> InspectRepositoryAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(workingDirectory, ct, "rev-parse", "--is-inside-work-tree");
        if (code == 0 && stdout.Trim() == "true") return RepositoryInspection.Worktree;
        if (code == 0 && stdout.Trim() == "false") return RepositoryInspection.NotWorktree;
        return GitRepositoryProbeCache.IsAbsent(code, stderr) ? RepositoryInspection.NotWorktree : RepositoryInspection.Unavailable;
    }

    public async Task<bool> DiscoverGitRepositoryAsync(string directory, CancellationToken ct)
    {
        var (code, stdout, _) = await ProbeDiscoveryAsync(directory, refresh: false, ct,
            "rev-parse", "--is-inside-work-tree");
        return code == 0 && stdout.Trim() == "true";
    }

    public Task<string?> DiscoverGitRootAsync(string directory, CancellationToken ct) =>
        DiscoverGitRootAsync(directory, refresh: false, ct);

    internal async Task<string?> DiscoverGitRootAsync(string directory, bool refresh, CancellationToken ct)
    {
        var (code, stdout, _) = await ProbeDiscoveryAsync(directory, refresh, ct, "rev-parse", "--show-toplevel");
        var root = stdout.Trim();
        return code == 0 && root.Length > 0 ? Path.GetFullPath(root) : null;
    }

    public async Task<WorkspaceGitInfoDto> DiscoverWorkspaceGitInfoAsync(string directory, CancellationToken ct)
    {
        var (code, stdout, _) = await ProbeDiscoveryAsync(directory, refresh: false, ct,
            "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir");
        return await ReadWorkspaceInfoAsync(directory, code, stdout, ct);
    }

    private async Task<(int Code, string Stdout, string Stderr)> ProbeDiscoveryAsync(
        string directory, bool refresh, CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        if (refresh)
        {
            _discoveryProbes.Invalidate(directory);
            return await RunDiscoveryGitAsync(directory, ct, args);
        }

        var observed = await _discoveryProbes.ObserveAsync(directory, ct);
        if (_discoveryProbes.IsKnownAbsent(observed))
            return (128, "", GitRepositoryProbeCache.AbsentMessage);

        var result = await RunDiscoveryGitAsync(directory, ct, args);
        if (GitRepositoryProbeCache.IsAbsent(result.Code, result.Stderr))
            _discoveryProbes.Record(observed);
        return result;
    }

    internal virtual Task<(int Code, string Stdout, string Stderr)> RunDiscoveryGitAsync(
        string directory, CancellationToken ct, params string[] args)
    {
        if (directory.Length != 0 && !Directory.Exists(directory))
            return Task.FromResult((-1, "", "Git working directory is unavailable."));

        return RunCoreAsync(directory, stdin: null, ct, args,
            useInProcess: GitRepositoryProbeCache.MayOpenDirectly(directory), forceEnglish: true);
    }
}

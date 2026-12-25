using System.Diagnostics;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Resolves and AUTHORISES the directory a delegated task runs in. A task's working directory is a
/// property of the task, not inherited from its parent — that is what makes cross-repo orchestration
/// (an agent per repo) work — which is exactly why it needs a boundary: without one, an agent that
/// can delegate could point a task at any path the server user can read and run a fresh Claude there.
///
/// Pure path logic is static and side-effect free (<see cref="IsWithinRoot"/>,
/// <see cref="NormalizeSeparators"/>) so it can be unit-tested without a filesystem.
/// </summary>
public sealed class DelegationWorkspaceResolver
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);
    private readonly ILogger<DelegationWorkspaceResolver> _logger;

    public DelegationWorkspaceResolver(ILogger<DelegationWorkspaceResolver> logger) => _logger = logger;

    private readonly Func<string, CancellationToken, Task<string?>>? _rootProbe;

    internal DelegationWorkspaceResolver(ILogger<DelegationWorkspaceResolver> logger,
        Func<string, CancellationToken, Task<string?>> rootProbe) : this(logger) => _rootProbe = rootProbe;

    public sealed record Resolution(string WorkingDirectory, string? RepoPath);

    public sealed class RejectedException(string message) : Exception(message);

    /// <summary>
    /// Appended whenever <c>parentDirectory</c> is empty — which is exactly the token-less caller
    /// (CARD-0020 S1). A request with no <c>X-Antiphon-Task-Token</c> has no parent task and no
    /// parent session, so it has no directory to inherit and no implicit permission. It used to
    /// inherit the SERVER PROCESS's own cwd instead, which silently authorised a folder nobody
    /// named and refused that folder's parent — the repo root — as "outside the allowed roots".
    /// </summary>
    internal const string NothingToInherit =
        "A request with no delegation token (X-Antiphon-Task-Token) has no parent to inherit a "
        + "working directory from, so it inherits NOTHING: workingDirectory is required and must "
        + "name a directory that Delegation:AllowedRoots already permits. Sending the request with "
        + "a task or session token instead makes that task's own directory the implicit root.";

    /// <summary>
    /// Resolve the requested directory (or fall back to the parent's), verify it exists and sits
    /// under an allowed root, and derive the git toplevel.
    /// <paramref name="projectRoots"/> (CARD-0440) are the local repository paths of registered,
    /// unarchived projects; null means this caller does not get them (a Delegation Capability).
    /// </summary>
    public async Task<Resolution> ResolveAsync(
        string? requestedDirectory,
        string parentDirectory,
        IReadOnlyList<string> allowedRoots,
        CancellationToken ct,
        IReadOnlyList<string>? projectRoots = null)
    {
        var target = string.IsNullOrWhiteSpace(requestedDirectory) ? parentDirectory : requestedDirectory.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new RejectedException(
                "No working directory was given and the caller has none to inherit. " + NothingToInherit);
        }

        string full;
        try
        {
            full = Path.GetFullPath(target);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new RejectedException($"'{target}' is not a usable directory path.");
        }

        if (!Directory.Exists(full))
            throw new RejectedException($"Directory does not exist: {full}");

        // The parent's OWN tree is always allowed — that's the inherit case, and it must keep
        // working even when no roots are configured. Anything else must be explicitly permitted.
        var roots = new List<string>(allowedRoots.Where(r => !string.IsNullOrWhiteSpace(r)));
        if (!string.IsNullOrWhiteSpace(parentDirectory))
            roots.Add(parentDirectory);

        if (!roots.Any(root => IsWithinRoot(full, root))
            && !UsableProjectRoots(projectRoots).Any(root => IsWithinRoot(full, root) && !HasLinkBelow(full, root)))
        {
            // WHY the caller has no root of its own matters more than the rule it broke. With a
            // parent directory the ordinary fix is Delegation:AllowedRoots. WITHOUT one — the
            // token-less path since CARD-0020 S1 — the caller has no tree of its own to fall back
            // on, so "add it to AllowedRoots" alone reads as "your path is wrong" and sends an
            // agent to edit a security boundary it may not need to touch.
            var why = string.IsNullOrWhiteSpace(parentDirectory)
                ? " " + NothingToInherit
                : string.Empty;
            var ways = projectRoots is null
                ? "Add it to Delegation:AllowedRoots to permit it."
                : "Add it to Delegation:AllowedRoots, or register an unarchived project whose local "
                    + "repository path contains it, to permit it.";
            throw new RejectedException($"Directory '{full}' is outside the allowed roots. {ways}{why}");
        }

        return new Resolution(full, await GetRepoToplevelAsync(full, ct));
    }

    /// <summary>
    /// CARD-0440. The project paths that may act as roots: full, existing directories only. An
    /// empty, relative or missing path adds nothing.
    /// </summary>
    public static IEnumerable<string> UsableProjectRoots(IReadOnlyList<string>? projectRoots) =>
        (projectRoots ?? []).Where(root => !string.IsNullOrWhiteSpace(root)
            && Path.IsPathFullyQualified(root) && Directory.Exists(root));

    /// <summary>
    /// CARD-0440. True when any directory from <paramref name="full"/> up to, but not including,
    /// <paramref name="root"/> is a link or junction, so a project path cannot admit a folder
    /// elsewhere through a link inside it. An unreadable entry counts as a link (fail closed).
    /// </summary>
    internal static bool HasLinkBelow(string full, string root)
    {
        var stop = NormalizeSeparators(Path.GetFullPath(root));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var dir = NormalizeSeparators(full); !string.Equals(dir, stop, comparison);
             dir = NormalizeSeparators(Path.GetDirectoryName(dir) ?? stop))
        {
            try
            {
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsWithinRoot(string candidate, string root) =>
        WorkspacePath.IsWithinRoot(candidate, root);

    public static string NormalizeSeparators(string path) =>
        WorkspacePath.NormalizeSeparators(path);

    /// <summary>The repo toplevel for a directory, or null when it isn't inside a git repo.</summary>
    public async Task<string?> GetRepoToplevelAsync(string directory, CancellationToken ct)
    {
        if (_rootProbe is not null)
            return await _rootProbe(directory, ct);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("rev-parse");
            psi.ArgumentList.Add("--show-toplevel");
            ServerGitProcess.DisableAutoMaintenance(psi);

            using var process = Process.Start(psi);
            if (process is null)
                return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(GitTimeout);
            var stdout = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            var top = stdout.Trim();
            return process.ExitCode == 0 && top.Length > 0 ? Path.GetFullPath(top) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A non-repo directory is legal in Shared mode — never surface this as an error.
            _logger.LogDebug(ex, "git rev-parse --show-toplevel failed in {Dir}", directory);
            return null;
        }
    }
}

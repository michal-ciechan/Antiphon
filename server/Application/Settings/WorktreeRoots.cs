using Antiphon.Server.Application.Exceptions;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// The managed worktree root (<c>Git:WorktreeBasePath</c>), resolved one way for every site that creates, lands in,
/// cleans up, retires, retains evidence beside or diagnoses locks under managed worktrees (CARD-0688 D-3, CARD-2244).
/// An absolute value is only normalised by <see cref="Path.GetFullPath(string)"/>. A relative value resolves under
/// <see cref="AppContext.BaseDirectory"/> (the server's application directory), never the process working directory.
/// </summary>
public static class WorktreeRoots
{
    private static readonly AsyncLocal<string?> BaseDirectoryOverride = new();

    public static string Resolve(GitSettings settings, bool create = false)
    {
        if (string.IsNullOrWhiteSpace(settings.WorktreeBasePath))
            throw new ValidationException("Git:WorktreeBasePath", "Worktree base path must be configured.");

        var root = Path.IsPathRooted(settings.WorktreeBasePath)
            ? settings.WorktreeBasePath
            : Path.Combine(BaseDirectoryOverride.Value ?? AppContext.BaseDirectory, settings.WorktreeBasePath);
        root = Path.GetFullPath(root);

        if (create)
            Directory.CreateDirectory(root);

        return root;
    }

    /// <summary>As <see cref="Resolve"/>, but an unconfigured base path is "" (no managed root) instead of a refusal.</summary>
    public static string ResolveOrEmpty(GitSettings settings) =>
        string.IsNullOrWhiteSpace(settings.WorktreeBasePath) ? "" : Resolve(settings);

    /// <summary>Test-only (CARD-2244): a different application base for the current async flow until disposed.</summary>
    internal static IDisposable UseBaseDirectoryForTests(string baseDirectory)
    {
        var prior = BaseDirectoryOverride.Value;
        BaseDirectoryOverride.Value = baseDirectory;
        return new Restore(prior);
    }

    private sealed class Restore(string? prior) : IDisposable
    {
        public void Dispose() => BaseDirectoryOverride.Value = prior;
    }
}

using LibGit2Sharp;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Test-side index mode edits through LibGit2Sharp instead of a git child (about half a second per start on Windows).
/// </summary>
internal static class GitIndexModes
{
    /// <summary>
    /// <c>git update-index --chmod=+x|-x -- &lt;paths&gt;</c>: each staged entry keeps its blob and becomes an executable or
    /// regular file in the index only; the working tree and core.fileMode are untouched, as with git.
    /// </summary>
    public static void SetExecutable(string checkout, bool executable, params IEnumerable<string> paths)
    {
        using var repo = new Repository(checkout);
        foreach (var path in paths)
        {
            var entry = repo.Index[path] ?? throw new IOException("no index entry " + path);
            repo.Index.Add(repo.Lookup<Blob>(entry.Id), path, executable ? Mode.ExecutableFile : Mode.NonExecutableFile);
        }
        repo.Index.Write();
    }
}
